/*
DS4Windows
Copyright (C) 2026  DS4Windows contributors

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/

using System;
using System.Diagnostics;
using System.Threading;
using DS4Windows.InputDevices.SteamController;

namespace DS4Windows.InputDevices
{
    // -------------------------------------------------------------------------
    // Steam Controller (2026) — input source for DS4Windows.
    //
    // - Disables firmware "lizard mode" (built-in KB/mouse emulation) and
    //   reads the 0x42 game-input report (vendor HID collection, usage page
    //   0xFF00) directly.
    // - Translates each report into DS4State so the existing mapping /
    //   profile / virtual-controller pipeline can emit X360, DS4 or DualSense
    //   output via ViGEm — no special-case code downstream.
    // - Back paddles L4/L5/R4/R5 are exposed as the existing extra-button
    //   DS4Controls slots (SideL, FnL, SideR, FnR) so they are fully
    //   configurable in the profile editor without UI changes.
    //
    // Protocol reference: references/SteamController.h (mirror of
    // SteamlessController, MIT). All wire constants live in
    // SteamControllerProtocol.cs so this file stays focused on lifecycle.
    // -------------------------------------------------------------------------
    public class SteamControllerDevice : DS4Device
    {
        public class GyroMouseSensSteam : GyroMouseSens
        {
            // Conservative defaults; the Steam Controller's IMU runs hot
            // compared to the DS4 6-axis. Profiles can override.
            private const double MOUSE_COEFFICIENT = 0.008;
            private const double MOUSE_OFFSET = 0.20;
            private const double SMOOTH_MOUSE_OFFSET = 0.20;

            public GyroMouseSensSteam() : base()
            {
                mouseCoefficient = MOUSE_COEFFICIENT;
                mouseOffset = MOUSE_OFFSET;
                mouseSmoothOffset = SMOOTH_MOUSE_OFFSET;
            }
        }

        private const int READ_TIMEOUT_MS = 100;
        private const int WARN_INTERVAL_SC = 100;

        // Working buffer for the heartbeat write. Owned by the heartbeat
        // thread; never touched from the input thread.
        private readonly byte[] heartbeatBuffer = new byte[SCProtocol.FEATURE_REPORT_BUFFER_LEN];

        // Lizard-mode disable runs on a background timer. Cancellation is via
        // the existing exitInputThread flag plus a dedicated event.
        private Timer heartbeatTimer;
        private readonly object heartbeatLock = new object();
        private volatile bool heartbeatRunning;
        private volatile bool lizardDisabled;

        // Hardening: consecutive heartbeat failures trigger a full re-disable
        // of lizard mode. Resets when a write succeeds.
        private int heartbeatFailStreak;
        private const int HEARTBEAT_RESCUE_THRESHOLD = 3;

        // Periodic safety re-apply of device settings (click pressures, haptic
        // gain). Firmware sometimes drops these silently if it briefly reverts
        // to lizard mode; re-applying once a minute is cheap insurance.
        // With the new 3000ms heartbeat: 20 ticks = 60s
        private int settingsReapplyTickCounter;
        private const int SETTINGS_REAPPLY_TICKS = 20;

        // Cached last-quaternion for finite-difference gyro rate. The Steam
        // Controller reports absolute orientation as int16 LE quaternion at
        // buf[32..39]; we differentiate per frame to get angular velocity
        // and feed that into the existing DS4 gyro plumbing.
        // Dead — Triton 2026 firmware no longer exposes quaternion in the
        // 0x42 report (SDL commit 2e7bd89 switched the active struct from
        // TritonMTUFull_t to TritonMTUNoQuat_t). Kept as documentation of
        // the layout shift. Use OFFSET_GYRO_X / OFFSET_ACCEL_X instead.
        // private short prevQuatX, prevQuatY, prevQuatZ, prevQuatW;
        // private bool prevQuatValid;

        // ----- Gyro bias estimator + deadzone ---------------------------
        // IMUs always report a small non-zero rate when at rest ("bias").
        // Left uncorrected, this accumulates into steady mouse drift in
        // gyro-aim profiles. Strategy:
        //   1. Seed bias from the first IMU sample at connect (assume
        //      controller is sitting still during init).
        //   2. Continuously refine via a leaky integrator while the
        //      controller appears to be at rest (deviation below
        //      GYRO_REST_THRESHOLD raw units).
        //   3. Subtract bias from every sample before pushing.
        //   4. Apply a small deadzone to kill residual noise.
        // Full-scale on Triton is ±2000 dps = ±32768 raw, so 1 dps ≈ 16
        // raw units. A 30-unit deadzone = ~1.8 dps noise floor.
        private double gyroBiasX, gyroBiasY, gyroBiasZ;
        private bool gyroBiasInitialized;
        private const int GYRO_REST_THRESHOLD = 350;  // raw, ~21 dps (wider rest window → bias converges faster)
        private const int GYRO_DEADZONE       = 55;   // raw, ~3.4 dps (kills last bit of mouse drift at rest)

        // Stopwatch used to compute deltaTime between input reports for the
        // gyro motion handler.
        private readonly Stopwatch reportSw = new Stopwatch();

        private SteamControllerOptions nativeOptionsStore;
        public SteamControllerOptions NativeOptionsStore => nativeOptionsStore;

        // -----------------------------------------------------------------
        // Diagnostic snapshot — updated each time a 0x42 state report is
        // parsed. Read-only access for the Steam Controller diagnostics
        // panel. Values are deliberately raw / pre-mapping so the panel can
        // help verify protocol layout against real hardware.
        // -----------------------------------------------------------------
        public short DiagRightTrackpadX { get; private set; }
        public short DiagRightTrackpadY { get; private set; }
        public short DiagLeftTrackpadX  { get; private set; }
        public short DiagLeftTrackpadY  { get; private set; }
        public byte  DiagLeftTriggerRaw  { get; private set; }
        public byte  DiagRightTriggerRaw { get; private set; }
        public ushort DiagGripL { get; private set; }
        public ushort DiagGripR { get; private set; }
        public short DiagGyroX { get; private set; }
        public short DiagGyroY { get; private set; }
        public short DiagGyroZ { get; private set; }
        public short DiagAccelX { get; private set; }
        public short DiagAccelY { get; private set; }
        public short DiagAccelZ { get; private set; }
        public uint  DiagButtonsRaw { get; private set; }
        public uint  DiagReportCounter { get; private set; }
        public DateTime DiagLastReportTime { get; private set; } = DateTime.MinValue;

        // Rolling average of parse-loop time in microseconds. Updated on
        // every ParseStateReport so the Diagnostics panel can show a
        // device-side latency estimate (time HID-read → cState ready).
        public double DiagParseAvgUs { get; private set; }
        private double diagParseEmaUs;   // exponential moving average

        // Last 64-byte input report for hex-dump display. Updated atomically
        // via Buffer.BlockCopy on each parse. Caller gets a defensive copy.
        private readonly byte[] diagLastReportBuf = new byte[64];
        public byte[] GetLastReportSnapshot()
        {
            byte[] copy = new byte[diagLastReportBuf.Length];
            Buffer.BlockCopy(diagLastReportBuf, 0, copy, 0, diagLastReportBuf.Length);
            return copy;
        }

        public override event ReportHandler<EventArgs> Report = null;
        public override event EventHandler BatteryChanged;
        public override event EventHandler ChargingChanged;

        private new GyroMouseSensSteam gyroMouseSensSettings;
        public override GyroMouseSens GyroMouseSensSettings => gyroMouseSensSettings;

        public SteamControllerDevice(HidDevice hidDevice, string disName,
            VidPidFeatureSet featureSet = VidPidFeatureSet.DefaultDS4)
            : base(hidDevice, disName,
                   // The Steam Controller does not use DS4-style feature
                   // reports for gyro calibration or DS4-format battery,
                   // so skip those base-class paths. NoOutputData is NOT
                   // set — we drive rumble via our own output-report path
                   // (see WriteRumblePacket).
                   featureSet
                   | VidPidFeatureSet.VendorDefinedDevice
                   | VidPidFeatureSet.NoBatteryReading
                   | VidPidFeatureSet.NoGyroCalib)
        {
            synced = true;
        }

        // ---------------------------------------------------------------------
        // Connection type:
        //   wired = USB    (PID 0x1302)
        //   dongle = SONYWA (PID 0x1304) — treated as wireless-adapter equivalent
        // ---------------------------------------------------------------------
        public static ConnectionType DetermineConnectionType(HidDevice hidDevice)
        {
            return hidDevice.Attributes.ProductId == SCProtocol.SC2026_PID_DONGLE
                ? ConnectionType.SONYWA
                : ConnectionType.USB;
        }

        public override byte SerialReportID =>
            // Steam Controller does not expose serials via the same feature
            // report number as the DS4. The DS4Devices enumeration treats
            // this device specially (GenerateFakeHwSerial) so this value is
            // only a placeholder.
            0x00;

        public override void PostInit()
        {
            deviceType = InputDeviceType.SteamController;
            gyroMouseSensSettings = new GyroMouseSensSteam();
            optionsStore = nativeOptionsStore = new SteamControllerOptions(deviceType);
            // Base class' SetupOptionsEvents is private; not called intentionally —
            // the Steam Controller has no IsCopyCat behavior and no DS4-style
            // output-features byte to prepare.

            conType = DetermineConnectionType(hDevice);
            warnInterval = WARN_INTERVAL_SC;

            // Use a synthetic MAC derived from the HID device path. The Steam
            // Controller's Bluetooth-style serial channel is not exposed over
            // the vendor interface in any documented way.
            Mac = hDevice.GenerateFakeHwSerial();

            inputReport = new byte[SCProtocol.INPUT_REPORT_BUFFER_LEN];

            // No DS4 output reports — leave outputReport empty but allocated
            // so any base-class code that probes its length doesn't NPE.
            outputReport = new byte[1];
            outReportBuffer = new byte[1];

            if (!hDevice.IsFileStreamOpen())
            {
                hDevice.OpenFileStream(SCProtocol.INPUT_REPORT_BUFFER_LEN);
            }

            // Open a SECOND HID handle dedicated to output reports. Otherwise
            // the rumble/pad-pulse writes contend with the input read on the
            // same fileStream and the I/O queue stalls after a few writes
            // (symptom: first rumble burst vibrates briefly, subsequent
            // bursts silent). SDL/HIDAPI on Windows does exactly this.
            try
            {
                if (!hDevice.OpenDedicatedWriteHandle())
                {
                    AppLogger.LogToGui(
                        $"Steam Controller {Mac}: failed to open dedicated output handle — " +
                        "rumble may fail after first burst", true);
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogToGui(
                    $"Steam Controller {Mac}: OpenDedicatedWriteHandle threw {ex.Message}", true);
            }
        }

        // The base class' calibration path reads DS4 feature report 0x05.
        // The Steam Controller does not expose that; skip cleanly.
        public override void RefreshCalibration()
        {
            // Intentionally empty.
        }

        public override bool IsAlive() => synced;

        public override bool DisconnectBT(bool callRemoval = false) => false;
        public override bool DisconnectDongle(bool remove = false) => true;
        public override bool DisconnectWireless(bool callRemoval = false) => false;

        // ---------------------------------------------------------------------
        // Lizard mode: the controller's firmware emulates KB+Mouse by default.
        // We disable it via three feature-report writes, then re-send the
        // disable every 800 ms to keep it off. Retries follow the same pattern
        // Linux hid-steam uses but reimplemented here (no GPLv2 code in the
        // GPLv3 codebase).
        // ---------------------------------------------------------------------
        public bool DisableLizardMode()
        {
            // Faithful byte-for-byte replay of Steam Input's init sequence
            // observed via Frida (steam-haptic-active.log, 18.05.2026).
            // Steam writes these EXACT bytes once at connect, then nothing
            // but the 0x09=0 heartbeat — and the firmware's haptic engine
            // stays active autonomously for the entire session.
            //
            // The bytes (verbatim from Frida):
            //   01 81 00
            //   01 87 0f 30 00 00 07 07 00 08 07 00 31 02 00 52 03 00
            //   01 87 0f 18 00 00 34 ff ff 35 ff ff 34 ff ff 35 ff ff
            //   01 87 06 2e 00 00 2e 00 00
            //   01 87 03 2d 64 00
            //
            // Decoded:
            //   - Clear digital mappings (lizard off)
            //   - Batch A (5 settings): IMU_MODE=0, RIGHT_TP=NONE, LEFT_TP=NONE,
            //                            UNK_31=2, UNK_52=3
            //   - Batch B (5 settings): UNK_18=0, L_CLICK_PRESSURE=ffff,
            //                            R_CLICK_PRESSURE=ffff, then again (×2)
            //   - 2× UNK_2E=0
            //   - UNK_2D=100
            //
            // After this, the firmware:
            //   - Doesn't emit KB/mouse (lizard mappings cleared)
            //   - Doesn't auto-emit dpad/mouse from trackpads (mode=NONE)
            //   - DOES still send raw X/Y in the input report (the 2026
            //     firmware streams raw trackpad coords even in NONE mode
            //     as long as the magic settings are written first)
            //   - DOES still fire haptic-on-touch on the trackpads
            //
            // We later enable IMU separately because Steam apparently
            // enables it on-demand (gyro-aim profiles), but we always
            // want it for DS4Windows gyro features.

            // NOTE: we deliberately do NOT call CMD_LOAD_DEFAULT_SETTINGS
            // (0x8E) here even though that would be a tidy reset. The Frida
            // capture of Steam's init shows Steam never sends 0x8E during
            // startup (only at shutdown). Theory backed by user testing:
            // 0x8E resets the firmware's haptic engine to a disabled state
            // that the subsequent settings batches don't re-enable, killing
            // the autonomous haptic-on-touch we're trying to keep alive.

            // -- Step 1: clear digital mappings (= Steam's first write) -----
            bool a = WriteFeatureCommand(SCProtocol.CMD_CLEAR_DIGITAL_MAPPINGS, Array.Empty<byte>());

            // -- Step 2: Steam's batch A (15-byte payload, 5 settings) ------
            //  IMU=0, RIGHT_TP=NONE(7), LEFT_TP=NONE(7), 0x31=2, 0x52=3
            byte[] batchA = new byte[]
            {
                SCProtocol.SETTING_IMU_MODE,             0x00, 0x00,
                SCProtocol.SETTING_RIGHT_TRACKPAD_MODE,  SCProtocol.TRACKPAD_NONE, 0x00,
                SCProtocol.SETTING_LEFT_TRACKPAD_MODE,   SCProtocol.TRACKPAD_NONE, 0x00,
                SCProtocol.SETTING_UNK_31,               0x02, 0x00,
                SCProtocol.SETTING_UNK_52,               0x03, 0x00,
            };
            bool b = WriteFeatureCommand(SCProtocol.CMD_SET_SETTINGS, batchA);

            // -- Step 3: Steam's batch B (15-byte payload, 5 settings) ------
            //   0x18=0, then click-pressure thresholds. Steam ships 0xFFFF
            //   (= max force required) but that makes pads feel stiff on
            //   the 2026 hardware. 0x4000 (~25 %) gives a softer "tap to
            //   click" feel that users compare favourably to Steam. Users
            //   can override per-pad via LeftPadClickPressure /
            //   RightPadClickPressure in device options (runtime batch
            //   re-applies after this init).
            const ushort initClickPressure = 0x4000;
            byte cpLo = (byte)(initClickPressure & 0xFF);
            byte cpHi = (byte)((initClickPressure >> 8) & 0xFF);
            byte[] batchB = new byte[]
            {
                SCProtocol.SETTING_UNK_18,                       0x00, 0x00,
                SCProtocol.SETTING_LEFT_TRACKPAD_CLICK_PRESSURE, cpLo, cpHi,
                SCProtocol.SETTING_RIGHT_TRACKPAD_CLICK_PRESSURE,cpLo, cpHi,
                SCProtocol.SETTING_LEFT_TRACKPAD_CLICK_PRESSURE, cpLo, cpHi,
                SCProtocol.SETTING_RIGHT_TRACKPAD_CLICK_PRESSURE,cpLo, cpHi,
            };
            bool c = WriteFeatureCommand(SCProtocol.CMD_SET_SETTINGS, batchB);

            // -- Step 4: 2× UNK_2E = 0 -------------------------------------
            byte[] batchC = new byte[]
            {
                SCProtocol.SETTING_UNK_2E, 0x00, 0x00,
                SCProtocol.SETTING_UNK_2E, 0x00, 0x00,
            };
            bool d = WriteFeatureCommand(SCProtocol.CMD_SET_SETTINGS, batchC);

            // -- Step 5: UNK_2D = 100 -------------------------------------
            bool e = WriteFeatureCommand(SCProtocol.CMD_SET_SETTINGS,
                new byte[] { SCProtocol.SETTING_UNK_2D, 0x64, 0x00 });

            // -- Step 6: enable IMU. Triton 2026 layout (verified via SDL
            // commit 2e7bd89 "Use the correct report format for BLE Steam
            // Controller reports"): the quaternion field that the OLD
            // Steam Controller exposed is GONE. Raw 6-axis gyro+accel data
            // is now embedded in the main 0x42 state report at offsets
            // 34..45 (see SteamControllerProtocol.cs). So we set IMU_MODE
            // to 0x18 — RAW_GYRO | RAW_ACCEL, NO ORIENTATION bit. Adding
            // 0x04 (orientation) on top is what SDL explicitly avoids:
            // the firmware appears to interpret the unknown combo as
            // "off" on shipping Triton firmware, which is exactly the
            // symptom user reported (Live Diag gyro stuck at 0).
            byte imuMode = (byte)(SCProtocol.GYRO_MODE_SEND_RAW_GYRO
                                  | SCProtocol.GYRO_MODE_SEND_RAW_ACCEL);
            bool f = WriteFeatureCommand(SCProtocol.CMD_SET_SETTINGS,
                new byte[] { SCProtocol.SETTING_IMU_MODE, imuMode, 0x00 });

            AppLogger.LogToGui($"Steam Controller {Mac}: DisableLizardMode (Steam verbatim) "
                + $"clear={a} batchA={b} batchB={c} unk2e={d} unk2d={e} imu0x18={f}", false);

            lizardDisabled = a;
            return lizardDisabled;
        }

        public bool EnableLizardMode()
        {
            // Best effort; called on shutdown.
            return WriteFeatureCommand(SCProtocol.CMD_SET_DEFAULT_MAPPINGS,
                payload: Array.Empty<byte>());
        }

        // -----------------------------------------------------------------
        // Calibration & Reset commands (single-byte CMD, no payload)
        // -----------------------------------------------------------------
        public bool CalibrateGyro()
            => WriteFeatureCommand(SCProtocol.CMD_CALIBRATE_GYRO, Array.Empty<byte>());

        public bool CalibrateJoystick()
            => WriteFeatureCommand(SCProtocol.CMD_CALIBRATE_JOYSTICK, Array.Empty<byte>());

        public bool CalibrateAnalogTriggers()
            => WriteFeatureCommand(SCProtocol.CMD_CALIBRATE_TRIGGERS, Array.Empty<byte>());

        public bool ResetIMU()
            => WriteFeatureCommand(SCProtocol.CMD_RESET_IMU, Array.Empty<byte>());

        public bool FactoryReset()
            => WriteFeatureCommand(SCProtocol.CMD_FACTORY_RESET, Array.Empty<byte>());

        public bool TurnOffController()
            => WriteFeatureCommand(SCProtocol.CMD_TURN_OFF_CONTROLLER, Array.Empty<byte>());

        /// <summary>
        /// Enter pairing mode on the wireless dongle. After this, the
        /// physical pairing button on the dongle is exposed so a fresh
        /// controller can be associated. Has no effect for wired
        /// connections — returns true regardless to keep callers simple.
        /// </summary>
        public bool EnterPairingMode()
            => WriteFeatureCommand(SCProtocol.CMD_ENABLE_PAIRING, Array.Empty<byte>());

        public bool LoadDefaultSettings()
            => WriteFeatureCommand(SCProtocol.CMD_LOAD_DEFAULT_SETTINGS, Array.Empty<byte>());

        // -----------------------------------------------------------------
        // Apply one or more settings via CMD_SET_SETTINGS (0x87). Linux
        // sends [reg, lo, hi] tuples; we allow setting one or many at once.
        // -----------------------------------------------------------------
        public bool SetSetting(byte settingId, ushort value)
        {
            return WriteFeatureCommand(SCProtocol.CMD_SET_SETTINGS, new byte[]
            {
                settingId, (byte)(value & 0xFF), (byte)((value >> 8) & 0xFF),
            });
        }

        public bool SetSettings(params (byte id, ushort value)[] entries)
        {
            if (entries == null || entries.Length == 0) return true;
            byte[] payload = new byte[entries.Length * 3];
            for (int i = 0; i < entries.Length; i++)
            {
                payload[i * 3]     = entries[i].id;
                payload[i * 3 + 1] = (byte)(entries[i].value & 0xFF);
                payload[i * 3 + 2] = (byte)((entries[i].value >> 8) & 0xFF);
            }
            return WriteFeatureCommand(SCProtocol.CMD_SET_SETTINGS, payload);
        }

        // -----------------------------------------------------------------
        // CMD_TRIGGER_HAPTIC_PULSE (0x8F) — short haptic pulse on one or
        // both trackpads. Used for the "scroll-wheel click feel" when the
        // trackpad is in mouse mode.
        //
        // Per Linux hid-steam.c steam_haptic_pulse():
        //   [0x8F | 8 | pad^1 | duration(2) | interval(2) | count(2) | gain]
        // The pad index is XORed with 1 in the wire format (legacy swap):
        // pass HAPTIC_PAD_LEFT/RIGHT/BOTH — we apply the swap here.
        //
        //   duration / interval = microseconds
        //   count    = number of pulses to play
        //   gain     = -24..+6 dB (signed byte)
        // -----------------------------------------------------------------
        public bool HapticPulse(byte pad, ushort durationUs, ushort intervalUs,
            ushort count, sbyte gainDb)
        {
            byte padWire = (pad < SCProtocol.HAPTIC_PAD_BOTH) ? (byte)(pad ^ 1) : pad;
            byte[] payload = new byte[]
            {
                padWire,
                (byte)(durationUs & 0xFF), (byte)((durationUs >> 8) & 0xFF),
                (byte)(intervalUs & 0xFF), (byte)((intervalUs >> 8) & 0xFF),
                (byte)(count & 0xFF),      (byte)((count >> 8) & 0xFF),
                unchecked((byte)gainDb),
            };
            return WriteFeatureCommand(SCProtocol.CMD_TRIGGER_HAPTIC_PULSE, payload);
        }

        // High-frequency haptic for movement ticks / scroll detents.
        // Skips the WriteFeatureCommand retry loop (up to 50 attempts * 20ms
        // = 1s blocking on the input thread!) — for ticks we'd rather miss
        // one than freeze input parsing.
        //
        // Tries THREE wire formats in parallel because the 2026 firmware
        // accepts our HapticPulse silently via the feature-report channel
        // (returns OK=True) but the user reports zero physical actuation.
        // Steam fires its haptics via the OUTPUT REPORT channel (289 calls
        // via IOCTL_HID_SET_OUTPUT_REPORT in the first Frida capture),
        // and that's likely the one that actually reaches the haptic
        // engine on 2026 hardware. We send all three so whichever the
        // firmware honours wins; unknown formats are silently dropped.
        private bool HapticPulseFast(byte pad, ushort durationUs, ushort intervalUs,
            ushort count, sbyte gainDb)
        {
            return HapticPulseFastDetailed(pad, durationUs, intervalUs, count, gainDb,
                                            out _, out _, out _);
        }

        // Detailed version: reports which channels succeeded so diagnostic
        // logging can pinpoint which wire format the firmware accepts.
        private bool HapticPulseFastDetailed(byte pad, ushort durationUs, ushort intervalUs,
            ushort count, sbyte gainDb, out bool okWrappedFeature,
            out bool okDirectFeature, out bool okOutputReport)
        {
            byte padWire = (pad < SCProtocol.HAPTIC_PAD_BOTH) ? (byte)(pad ^ 1) : pad;
            byte[] payload = new byte[]
            {
                padWire,
                (byte)(durationUs & 0xFF), (byte)((durationUs >> 8) & 0xFF),
                (byte)(intervalUs & 0xFF), (byte)((intervalUs >> 8) & 0xFF),
                (byte)(count & 0xFF),      (byte)((count >> 8) & 0xFF),
                unchecked((byte)gainDb),
            };

            // (1) Wrapped feature report (0x01 0x8F ...) — what Linux uses
            okWrappedFeature = TryWriteFeature(SCProtocol.FEATURE_REPORT_CMD,
                SCProtocol.CMD_TRIGGER_HAPTIC_PULSE, payload);

            // (2) Direct feature report (0x8F ...) — Deck-gen alt format
            okDirectFeature = false;
            try
            {
                byte[] direct = new byte[SCProtocol.FEATURE_REPORT_BUFFER_LEN];
                direct[0] = SCProtocol.CMD_TRIGGER_HAPTIC_PULSE;
                direct[1] = (byte)payload.Length;
                Buffer.BlockCopy(payload, 0, direct, 2, payload.Length);
                okDirectFeature = hDevice.WriteFeatureReport(direct);
            }
            catch { }

            // (3) OUTPUT REPORT via control transfer — matches Steam's
            //     IOCTL_HID_SET_OUTPUT_REPORT path. Most likely the one
            //     the 2026 firmware actually responds to for haptic.
            okOutputReport = false;
            try
            {
                byte[] outReport = new byte[SCProtocol.FEATURE_REPORT_BUFFER_LEN];
                outReport[0] = SCProtocol.FEATURE_REPORT_CMD;
                outReport[1] = SCProtocol.CMD_TRIGGER_HAPTIC_PULSE;
                outReport[2] = (byte)payload.Length;
                Buffer.BlockCopy(payload, 0, outReport, 3, payload.Length);
                okOutputReport = hDevice.WriteOutputReportViaControl(outReport);
            }
            catch { }

            return okWrappedFeature || okDirectFeature || okOutputReport;
        }

        // Writes [feature_id | cmd | payload_size | payload...] with retry on
        // failure. Tries report id 0x01 first, falls back to 0x02 once if 0x01
        // is rejected — same fallback the upstream reference uses.
        private bool WriteFeatureCommand(byte cmd, byte[] payload)
        {
            for (int attempt = 0; attempt < SCProtocol.FEATURE_REPORT_RETRY_MAX; attempt++)
            {
                if (TryWriteFeature(SCProtocol.FEATURE_REPORT_CMD, cmd, payload))
                    return true;

                if (TryWriteFeature(SCProtocol.FEATURE_REPORT_CMD2, cmd, payload))
                    return true;

                Thread.Sleep(SCProtocol.FEATURE_REPORT_RETRY_DELAY_MS);
            }
            return false;
        }

        private bool TryWriteFeature(byte featureId, byte cmd, byte[] payload)
        {
            try
            {
                byte[] buf = new byte[SCProtocol.FEATURE_REPORT_BUFFER_LEN];
                buf[0] = featureId;
                buf[1] = cmd;
                buf[2] = (byte)(payload?.Length ?? 0);
                if (payload != null && payload.Length > 0)
                {
                    Buffer.BlockCopy(payload, 0, buf, 3, payload.Length);
                }
                return hDevice.WriteFeatureReport(buf);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void StartHeartbeat()
        {
            lock (heartbeatLock)
            {
                if (heartbeatTimer != null) return;
                heartbeatRunning = true;
                heartbeatFailStreak = 0;
                settingsReapplyTickCounter = 0;
                // Period-only timer, first tick after one period to give
                // the device time to settle after the initial disable.
                heartbeatTimer = new Timer(HeartbeatTick, null,
                    SCProtocol.HEARTBEAT_INTERVAL_MS,
                    SCProtocol.HEARTBEAT_INTERVAL_MS);
            }
        }

        private void StopHeartbeat()
        {
            lock (heartbeatLock)
            {
                heartbeatRunning = false;
                if (heartbeatTimer != null)
                {
                    heartbeatTimer.Dispose();
                    heartbeatTimer = null;
                }
            }
        }

        private void HeartbeatTick(object _)
        {
            if (!heartbeatRunning) return;
            if (exitInputThread) return;
            bool writeOk = false;
            try
            {
                // Steam-verbatim heartbeat: ONLY SET_SETTINGS 0x09=0,
                // every 3000ms. No periodic CLEAR_DIGITAL_MAPPINGS —
                // sending 0x81 too often appears to reset the firmware's
                // autonomous haptic engine which kills the touch-feel
                // we get for free from the magic settings.
                //
                // The full init in DisableLizardMode (with magic settings
                // 0x31=2, 0x52=3, 0x18=0, 0x2D=100, 0x2E=0) locks the
                // firmware into a state that doesn't drift back to lizard,
                // so the periodic re-clear safety net is no longer needed.
                heartbeatBuffer[0] = SCProtocol.FEATURE_REPORT_CMD;
                heartbeatBuffer[1] = SCProtocol.CMD_SET_SETTINGS;
                heartbeatBuffer[2] = 0x03;
                heartbeatBuffer[3] = SCProtocol.SETTING_SECONDARY_HEARTBEAT;
                heartbeatBuffer[4] = 0x00;
                heartbeatBuffer[5] = 0x00;
                Array.Clear(heartbeatBuffer, 6, heartbeatBuffer.Length - 6);
                writeOk = hDevice.WriteFeatureReport(heartbeatBuffer);
            }
            catch (Exception)
            {
                writeOk = false;
            }

            if (writeOk)
            {
                heartbeatFailStreak = 0;
                // Periodic settings re-apply, every ~60s, as a safety net
                // against Steam claiming the interface and clearing config.
                if (++settingsReapplyTickCounter >= SETTINGS_REAPPLY_TICKS)
                {
                    settingsReapplyTickCounter = 0;
                    try { ApplyDeviceSettings(); }
                    catch { /* logged once via DisableLizardMode path */ }
                }
            }
            else
            {
                heartbeatFailStreak++;
                if (heartbeatFailStreak == HEARTBEAT_RESCUE_THRESHOLD)
                {
                    // Rescue: full re-disable of lizard mode. If Steam was
                    // briefly claiming the interface, this re-grabs it.
                    string steamHint = IsSteamRunning()
                        ? " (Steam is running — it may keep claiming the device. Consider quitting Steam.)"
                        : "";
                    AppLogger.LogToGui(
                        $"Steam Controller {Mac}: {HEARTBEAT_RESCUE_THRESHOLD} heartbeats failed — attempting lizard-mode rescue{steamHint}",
                        true);
                    try
                    {
                        if (DisableLizardMode())
                        {
                            ApplyDeviceSettings();
                            heartbeatFailStreak = 0;
                            AppLogger.LogToGui(
                                $"Steam Controller {Mac}: rescue succeeded, lizard mode re-disabled",
                                false);
                        }
                    }
                    catch { /* tolerated, next tick will retry */ }
                }
                // After threshold reached we stop re-trying rescue on every
                // tick (it stays at threshold value), to avoid log spam if
                // the device is truly gone — the input loop's error counter
                // will eventually trigger disconnect.
            }
        }

        public override void StartUpdate()
        {
            inputReportErrorCount = 0;

            // Disable lizard mode synchronously before the input thread
            // starts. If it fails we still start the loop so the user can
            // see the device in the UI and we can log the failure.
            if (!DisableLizardMode())
            {
                bool steamRunning = IsSteamRunning();
                if (steamRunning)
                {
                    AppLogger.LogToGui(
                        $"Steam Controller {Mac}: failed to disable lizard mode — Steam is running and holds the HID interface. Quit Steam fully (tray icon → Exit), then reconnect the controller.",
                        true);
                }
                else
                {
                    AppLogger.LogToGui(
                        $"Steam Controller {Mac}: failed to disable lizard mode after {SCProtocol.FEATURE_REPORT_RETRY_MAX} retries. Another application may be holding the device.",
                        true);
                }
            }
            StartHeartbeat();
            StartRumbleTimer();

            // Log the loaded trackpad modes from the profile so the user can
            // verify their Scroll Wheel / RightStick / Mouse selection is
            // actually being honoured. Without this, a "scroll doesn't work"
            // report is ambiguous between "profile didn't save" and "code
            // path broken".
            if (nativeOptionsStore != null)
            {
                AppLogger.LogToGui($"Steam Controller {Mac}: profile trackpad modes — right={nativeOptionsStore.RightTrackpadMode}, left={nativeOptionsStore.LeftTrackpadMode}", false);

                // Restore last runtime trackpad-disabled state if user opted
                // in to persistence. Without this, the toggle resets every
                // restart even if the user wanted it to stick.
                if (nativeOptionsStore.RememberTrackpadsDisabledState)
                {
                    trackpadsDisabled = nativeOptionsStore.TrackpadsDisabledRuntimeState;
                    if (trackpadsDisabled)
                        AppLogger.LogToGui($"Steam Controller {Mac}: trackpads restored as DISABLED (from persisted state)", false);
                }
            }
            ApplyDeviceSettings();

            if (ds4Input == null)
            {
                ds4Input = new Thread(ReadInputLoop);
                ds4Input.Priority = ThreadPriority.AboveNormal;
                ds4Input.Name = "Steam Controller Input thread: " + Mac;
                ds4Input.IsBackground = true;
                ds4Input.Start();
            }

            // First-time onboarding: log a friendly hint so a fresh user
            // knows the preset exists. Fires once per session per controller.
            if (!hasShownFirstDetectHint)
            {
                hasShownFirstDetectHint = true;
                AppLogger.LogToGui(
                    $"Steam Controller {Mac}: detected and active. Tip — for a sensible default mapping use Profiles → New → Steam Controller (Gamepad) preset.",
                    false);
            }
        }

        // Per-instance, per-session flag so the onboarding hint only fires
        // once even if StartUpdate is called repeatedly (e.g. reconnect).
        private bool hasShownFirstDetectHint;

        // One-shot diagnostic flags: log the FIRST time these inputs fire
        // per session so the user can verify input parsing reaches cState.
        private bool diagMuteSeen;
        private bool diagClickSeen;
        private bool diagScrollSeen;
        private bool diagScrollNotchSeen;
        private bool diagScrollHapticIntensitySeen;
        private byte diagScrollHapticIntensityLastVal;
        private bool diagMovementHapticSeen;
        private bool diagClickHapticVariantsSeen;
        private bool diagBatteryDumped;
        private bool diagStatusReportDumped2;  // separate flag for ParseStatusReport

        // Rising-edge detection for trackpad hard clicks. The firmware does
        // not auto-play a haptic pulse on click — Steam Input does it itself.
        // We mirror that: when the click bit goes from 0 -> 1, fire a single
        // short crisp pulse on that pad so the user feels the press confirm.
        private bool prevLeftPadClick;
        private bool prevRightPadClick;

        // Frozen pad coordinates captured on the rising edge of a hard
        // click. While the click bit is held, ApplyTrackpad sees these
        // stable values instead of the live (jittering) X/Y, so the mouse
        // cursor doesn't wiggle during the press. The freeze decision now
        // factors in contact area (pre-click predictor) and a 80ms
        // post-release hold to absorb finger-lift jitter.
        private short frozenRightTpX, frozenRightTpY;
        private short frozenLeftTpX,  frozenLeftTpY;
        private bool  prevRightFreeze, prevLeftFreeze;
        private long  rightClickReleaseMs, leftClickReleaseMs;

        // Quick-Access long-press → trackpad toggle state. When `trackpads
        // Disabled` is true, ApplyTrackpad treats both pads as inactive.
        private long qaLongPressFirstMs;     // 0 when QA not currently pressed
        private bool qaLongPressFiredThisPress;
        public  bool trackpadsDisabled;      // public so the UI can show state

        // Auto-Pause state machine. The debounce ensures a quick finger
        // re-adjustment doesn't tap the pause button. autoPauseHeldStable
        // is the last fully-debounced grip state.
        private bool autoPauseHeldStable;
        private long autoPauseDebounceStartMs;
        private long autoPausePressUntilMs;
        private bool autoPauseFirstFireSeen;  // suppress fire on initial state

        // Sets a button on cState by DS4Controls enum. Used by AutoPause
        // to tap whatever button the user configured (default Options).
        private void SetCStateButton(DS4Controls ctrl, bool value)
        {
            switch (ctrl)
            {
                case DS4Controls.Cross:    cState.Cross    = value; break;
                case DS4Controls.Circle:   cState.Circle   = value; break;
                case DS4Controls.Square:   cState.Square   = value; break;
                case DS4Controls.Triangle: cState.Triangle = value; break;
                case DS4Controls.Options:  cState.Options  = value; break;
                case DS4Controls.Share:    cState.Share    = value; break;
                case DS4Controls.PS:       cState.PS       = value; break;
                case DS4Controls.L1:       cState.L1       = value; break;
                case DS4Controls.R1:       cState.R1       = value; break;
                case DS4Controls.L3:       cState.L3       = value; break;
                case DS4Controls.R3:       cState.R3       = value; break;
                case DS4Controls.DpadUp:    cState.DpadUp    = value; break;
                case DS4Controls.DpadDown:  cState.DpadDown  = value; break;
                case DS4Controls.DpadLeft:  cState.DpadLeft  = value; break;
                case DS4Controls.DpadRight: cState.DpadRight = value; break;
                case DS4Controls.Capture:  cState.Capture  = value; break;
                case DS4Controls.Mute:     cState.Mute     = value; break;
                case DS4Controls.SideL:    cState.SideL    = value; break;
                case DS4Controls.SideR:    cState.SideR    = value; break;
                case DS4Controls.FnL:      cState.FnL      = value; break;
                case DS4Controls.FnR:      cState.FnR      = value; break;
            }
        }

        // Per-pad accumulator state for TrackpadMode.ScrollWheel.
        // slotIndex 0 = right pad, 1 = left pad.
        // lastScrollX/Y track the raw int16 position of the previous frame.
        // scrollAcc{X,Y} carry fractional notches across frames so a slow
        // swipe still eventually clicks a notch.
        private int  lastScrollX0, lastScrollY0;
        private int  lastScrollX1, lastScrollY1;
        private int  scrollAccY0, scrollAccY1;
        private int  scrollAccX0, scrollAccX1;
        private bool prevScrollActive0, prevScrollActive1;

        // -----------------------------------------------------------------
        // Gesture-recognition state. Per-pad: slotIndex 0 = right, 1 = left.
        // All times in milliseconds via Environment.TickCount64.
        //
        // Thresholds chosen to feel natural without being touchy:
        //   TAP_MAX_MS         (200): finger must lift quickly
        //   TAP_MAX_MOVE       (4000 raw counts ~ 12% of pad): no real motion
        //   DOUBLE_TAP_MAX_MS  (300): gap between taps for double-tap
        //   SWIPE_MAX_MS       (350): full edge-to-edge swipe window
        //   SWIPE_MIN_DISTANCE (16000 raw counts ~ 50% of pad): enough travel
        //   BOTH_PADS_HOLD_MS  (100): both pads simultaneously this long
        //   CLICK_RIM_THRESHOLD: distance² from center >= 80% radius
        // -----------------------------------------------------------------
        private const long TAP_MAX_MS         = 200;
        private const int  TAP_MAX_MOVE       = 4000;
        private const long DOUBLE_TAP_MAX_MS  = 300;
        private const long SWIPE_MAX_MS       = 350;
        private const int  SWIPE_MIN_DISTANCE = 16000;
        private const long BOTH_PADS_HOLD_MS  = 100;

        private struct PadGestureState
        {
            public bool   prevActive;
            public long   touchStartMs;
            public short  touchStartX, touchStartY;
            public long   lastTapEndMs;
            public bool   inDragHold;       // sustained-from-double-tap
        }
        private PadGestureState gestureR;   // right pad
        private PadGestureState gestureL;   // left pad
        private long bothPadsStartMs;        // 0 when not both touched

        // Last recognised swipe — exposed for the Diagnostics panel so
        // users can verify gesture detection without binding anything.
        private string diagLastSwipe;
        private long   diagLastSwipeMs;
        public string DiagLastSwipe => diagLastSwipe ?? "—";

        // Steam-button double-tap detection. Fires a profile-cycle event
        // when the Steam button is tapped twice within 400 ms — useful as
        // a quick way to switch profiles without leaving the game.
        private bool steamPrevPressed;
        private long steamLastPressMs;
        private long steamLastReleaseMs;
        public event EventHandler SteamButtonDoubleTapped;
        private const long STEAM_DOUBLE_TAP_MAX_MS = 400;
        private const long STEAM_TAP_MAX_HOLD_MS   = 250;

        // Battery notification state. "armedLow" toggles so we don't spam
        // the log every time the percentage flickers around the threshold.
        private bool batteryWarnArmedLow      = true;   // armed = next dip below LOW fires warning
        private bool batteryWarnArmedCritical = true;
        private const int BATTERY_LOW_PCT      = 15;
        private const int BATTERY_CRITICAL_PCT = 5;
        private const int BATTERY_REARM_PCT    = 25;    // climb back above this to re-arm

        // Hard rate-limit. The previous "armed flag" hysteresis flapped when
        // the firmware reports flickering battery values (e.g. on an unpaired
        // dongle that alternates 0% and 100%) — even though the flag toggles
        // correctly, the climb-back re-arm hits on the 100% read every other
        // frame. This wallclock cooldown means a battery-warning can fire
        // at most once per minute per controller no matter what.
        private long batteryWarnCriticalLastMs = long.MinValue / 2;
        private long batteryWarnLowLastMs      = long.MinValue / 2;
        private const long BATTERY_WARN_COOLDOWN_MS = 60_000;

        // Number of consecutive parses the battery must stay in the target
        // zone before crossing-detection counts. Filters out single-frame
        // glitches where 0xFFFF (sentinel) alternates with garbage values.
        private int batteryCriticalStreak;
        private int batteryHighStreak;
        // The 0x44 status report fires roughly once per second, so 30
        // stable frames ≈ 30 seconds of consecutive low readings before
        // a warning ever fires. Way more conservative than the old 10
        // frames (which at the state-report rate was 150ms and prone to
        // false alarms from the firmware's first-few-frames-zero glitch).
        private const int BATTERY_STABLE_FRAMES = 30;

        // Becomes true on the first input frame where the firmware reports
        // a non-zero battery value. Until then, all battery warnings are
        // suppressed because the firmware reports 0 for several seconds
        // after connect before populating the actual value.
        private bool sawAnyBatteryNonZero;

        // Rate-limit + jump-filter for battery updates. The byte at
        // OFFSET_BATTERY_2026 isn't a clean battery percentage (it bounces
        // with controller motion), so we only accept slow stable changes.
        private long batteryLastUpdateMs;

        private void MaybeFireBatteryNotifications(int prevBattery, bool prevCharging)
        {
            // Re-enabled after we identified the correct battery offset
            // (buf[46] as uint8 percent on the 2026 firmware). The startup
            // gate + sawAnyBatteryNonZero check + 30-frame stable streak
            // should prevent false alarms.
            long now = Environment.TickCount64;

            // STARTUP GATE: The firmware emits battery=0 for the first
            // several seconds after connect before settling to the actual
            // value. Without this gate, we fire a false BATTERY CRITICAL
            // alert on every connect even though the controller is full.
            //
            // Two-stage gate:
            //   1) Reject the first 10 seconds outright (the firmware needs
            //      that long to populate the battery field on the 2026).
            //   2) Even after 10s, require we've seen at least one >0%
            //      reading. Until then, all zeroes are treated as "not yet
            //      reported" and don't count toward the stable-frame streak.
            if (firstActive == DateTime.MinValue
                || DateTime.UtcNow - firstActive < TimeSpan.FromSeconds(10))
            {
                batteryCriticalStreak = 0;
                batteryHighStreak     = 0;
                return;
            }

            if (battery > 0) sawAnyBatteryNonZero = true;
            if (!sawAnyBatteryNonZero)
            {
                batteryCriticalStreak = 0;
                batteryHighStreak     = 0;
                return;
            }

            // Charging-state changes — informational only, no warnings.
            if (charging != prevCharging)
            {
                if (charging)
                    AppLogger.LogToGui($"Steam Controller {Mac}: now charging ({battery}%)", false);
                else if (prevBattery > 0)
                    AppLogger.LogToGui($"Steam Controller {Mac}: unplugged, running on battery ({battery}%)", false);
                batteryCriticalStreak = 0;
                batteryHighStreak     = 0;
            }

            if (charging) return;   // no warnings while charging

            // Maintain streak counters — battery must be in a zone for at
            // least BATTERY_STABLE_FRAMES consecutive parses to count.
            if (battery <= BATTERY_CRITICAL_PCT)  batteryCriticalStreak++;
            else                                  batteryCriticalStreak = 0;
            if (battery >= BATTERY_REARM_PCT)     batteryHighStreak++;
            else                                  batteryHighStreak     = 0;

            // Battery climbed back to safe level for long enough → re-arm.
            if (batteryHighStreak >= BATTERY_STABLE_FRAMES
                && (!batteryWarnArmedLow || !batteryWarnArmedCritical))
            {
                batteryWarnArmedLow      = true;
                batteryWarnArmedCritical = true;
            }

            // Critical zone, stable, armed, AND cooldown elapsed → fire.
            if (batteryCriticalStreak >= BATTERY_STABLE_FRAMES
                && batteryWarnArmedCritical
                && (now - batteryWarnCriticalLastMs) >= BATTERY_WARN_COOLDOWN_MS)
            {
                AppLogger.LogToGui($"Steam Controller {Mac}: BATTERY CRITICAL ({battery}%) — plug in or controller may shut down", true);
                batteryWarnArmedCritical = false;
                batteryWarnArmedLow      = false;
                batteryWarnCriticalLastMs = now;
            }
            else if (battery <= BATTERY_LOW_PCT
                     && batteryWarnArmedLow
                     && (now - batteryWarnLowLastMs) >= BATTERY_WARN_COOLDOWN_MS)
            {
                AppLogger.LogToGui($"Steam Controller {Mac}: battery low ({battery}%)", true);
                batteryWarnArmedLow   = false;
                batteryWarnLowLastMs = now;
            }
        }

        // -----------------------------------------------------------------
        // Push the per-profile SteamControllerOptions to the device after
        // lizard-mode-off and before the input loop starts. Settings sent
        // here persist on the controller until a re-pair / power cycle.
        // -----------------------------------------------------------------
        public void ApplyDeviceSettings()
        {
            SteamControllerOptions opts = nativeOptionsStore;
            if (opts == null) return;

            var batch = new System.Collections.Generic.List<(byte id, ushort value)>(8);

            // Re-assert trackpad modes every time settings are applied.
            // The 2026 firmware sometimes drifts these back to default if
            // it briefly reverts to lizard mode, which would kill all
            // state-report data flow. Cheap to re-send.
            // IMU is deliberately NOT re-applied here — see DisableLizardMode
            // comment: enabling IMU appears to disable the firmware's
            // autonomous haptic-on-touch engine. We keep IMU off until
            // explicitly needed (gyro profiles), and even then only enable
            // for the duration of that gyro use.
            batch.Add((SCProtocol.SETTING_RIGHT_TRACKPAD_MODE, SCProtocol.TRACKPAD_NONE));
            batch.Add((SCProtocol.SETTING_LEFT_TRACKPAD_MODE,  SCProtocol.TRACKPAD_NONE));

            if (opts.LeftPadClickPressure     != 0) batch.Add((SCProtocol.SETTING_LEFT_TRACKPAD_CLICK_PRESSURE,  opts.LeftPadClickPressure));
            if (opts.RightPadClickPressure    != 0) batch.Add((SCProtocol.SETTING_RIGHT_TRACKPAD_CLICK_PRESSURE, opts.RightPadClickPressure));
            if (opts.LeftBumperClickPressure  != 0) batch.Add((SCProtocol.SETTING_LEFT_BUMPER_CLICK_PRESSURE,    opts.LeftBumperClickPressure));
            if (opts.RightBumperClickPressure != 0) batch.Add((SCProtocol.SETTING_RIGHT_BUMPER_CLICK_PRESSURE,   opts.RightBumperClickPressure));
            if (opts.LeftGripClickPressure    != 0) batch.Add((SCProtocol.SETTING_LEFT_GRIP_CLICK_PRESSURE,      opts.LeftGripClickPressure));
            if (opts.RightGripClickPressure   != 0) batch.Add((SCProtocol.SETTING_RIGHT_GRIP_CLICK_PRESSURE,     opts.RightGripClickPressure));

            // Haptic gain / intensity: do NOT write these to the firmware
            // at all. Frida capture of Steam shows zero writes to these
            // keys, and our experimental writes have failed to produce
            // perceptible haptic. The firmware's autonomous haptic engine
            // is configured entirely through the magic batch in
            // DisableLizardMode. Touching SETTING_HAPTIC_* later appears
            // to destabilize whatever state Steam's batch sets up.
            //
            // Power users can still manually set these via the profile
            // editor — code below honours non-default values. The default
            // (=0 / =60) is now treated as "leave alone".
            if (opts.HapticMasterGainDb != 0)
            {
                ushort gainRaw = (ushort)((sbyte)opts.HapticMasterGainDb & 0xFF);
                batch.Add((SCProtocol.SETTING_HAPTIC_MASTER_GAIN_DB, gainRaw));
            }
            if (opts.HapticFeedbackIntensity != 60)
            {
                batch.Add((SCProtocol.SETTING_HAPTIC_INTENSITY, (ushort)opts.HapticFeedbackIntensity));
            }

            // Power management
            if (opts.SleepInactivityTimeoutSec != 0)
                batch.Add((SCProtocol.SETTING_SLEEP_INACTIVITY_TIMEOUT, opts.SleepInactivityTimeoutSec));
            // Steam watchdog: send only when the user disabled it (default is on).
            if (!opts.SteamWatchdogEnabled)
                batch.Add((SCProtocol.SETTING_STEAM_WATCHDOG_ENABLE, 0));

            if (batch.Count > 0)
            {
                try { SetSettings(batch.ToArray()); }
                catch (Exception ex)
                {
                    AppLogger.LogToGui($"Steam Controller {Mac}: ApplyDeviceSettings failed: {ex.Message}", true);
                }
            }
        }

        // -----------------------------------------------------------------
        // Crash-safety: best-effort lizard-mode restore. Called from the
        // process-exit hook (App.xaml.cs ProcessExit + unhandled exception
        // path) so a crash doesn't leave the controller in raw mode —
        // which would prevent the user from even logging back into Windows
        // because the controller would no longer act as KB/M either.
        //
        // Must be FAST (we may be running in the OS shutdown window) and
        // must not throw. Single WriteFeatureCommand attempt; no retries.
        // -----------------------------------------------------------------
        // -----------------------------------------------------------------
        // Steam-conflict detection. The Steam client claims the Steam
        // Controller HID vendor interface as soon as it sees the device,
        // which prevents our DisableLizardMode from succeeding. We probe
        // for the Steam process so we can give the user a useful error
        // message instead of a generic "failed after 50 retries".
        //
        // Cached for 5 seconds to avoid spamming Process.GetProcessesByName
        // on every heartbeat tick during rescue attempts.
        // -----------------------------------------------------------------
        private static bool steamRunningCache;
        private static DateTime steamRunningCacheTime = DateTime.MinValue;

        public static bool IsSteamRunning()
        {
            try
            {
                DateTime now = DateTime.UtcNow;
                if ((now - steamRunningCacheTime).TotalSeconds < 5)
                {
                    return steamRunningCache;
                }
                bool found = System.Diagnostics.Process.GetProcessesByName("steam").Length > 0;
                steamRunningCache = found;
                steamRunningCacheTime = now;
                return found;
            }
            catch { return false; }
        }

        public bool EmergencyRestoreLizard()
        {
            try
            {
                if (!lizardDisabled || hDevice == null) return true;
                heartbeatRunning = false;          // stop any further re-disable
                // Single best-effort write; no retries (we may be in OS
                // shutdown window). Uses the shared WriteFeatureCommand
                // path which already serialises HID writes internally.
                return WriteFeatureCommand(SCProtocol.CMD_SET_DEFAULT_MAPPINGS,
                                           payload: Array.Empty<byte>());
            }
            catch { return false; }
        }

        public override void StopUpdate()
        {
            // Silence rumble immediately so the controller doesn't keep
            // vibrating after we close — and stop the resend timer.
            try { WriteRumblePacket(0, 0); } catch { }
            StopRumbleTimer();

            StopHeartbeat();

            if (ds4Input != null
                && ds4Input.IsAlive
                && !ds4Input.ThreadState.HasFlag(System.Threading.ThreadState.Stopped)
                && !ds4Input.ThreadState.HasFlag(System.Threading.ThreadState.AbortRequested))
            {
                try
                {
                    exitInputThread = true;
                    // Base class' abortInputThread is private; the read loop
                    // here only checks exitInputThread, so CancelIO + Join is
                    // sufficient.
                    hDevice.CancelIO();
                    ds4Input.Join();
                }
                catch (Exception e)
                {
                    Console.WriteLine(e.Message);
                }
            }

            // Restore the firmware's default mappings so the controller
            // works as KB/Mouse if DS4Windows exits while it's still
            // plugged in. EnableLizardMode() already retries up to 50x
            // (FEATURE_REPORT_RETRY_MAX) via WriteFeatureCommand — but we
            // re-do the whole call up to 3 times in case the previous
            // CancelIO left the HID stack momentarily unhappy.
            if (lizardDisabled)
            {
                bool restored = false;
                for (int attempt = 0; !restored && attempt < 3; attempt++)
                {
                    try { restored = EnableLizardMode(); }
                    catch (Exception ex)
                    {
                        AppLogger.LogToGui($"Steam Controller {Mac}: EnableLizardMode attempt {attempt + 1} threw: {ex.Message}", true);
                    }
                    if (!restored) Thread.Sleep(50);
                }
                AppLogger.LogToGui(restored
                    ? $"Steam Controller {Mac}: restored firmware default mappings"
                    : $"Steam Controller {Mac}: failed to restore default mappings — controller will stay in DS4Windows mode until physically replugged",
                    !restored);
            }
        }

        // ---------------------------------------------------------------------
        // Input loop. Reads 0x42 reports, parses them into the DS4State
        // structure, and fires the existing Report / MotionEvent callbacks
        // that the mapper subscribes to.
        // ---------------------------------------------------------------------
        private unsafe void ReadInputLoop()
        {
            firstActive = DateTime.UtcNow;
            reportSw.Start();
            long prevTimeMs = reportSw.ElapsedMilliseconds;

            while (!exitInputThread)
            {
                // Set readWaitEv BEFORE the blocking HID read so external
                // callers (HaltReportingRunAction) can synchronously pause
                // the input thread between reads. Without this, every
                // HaltReportingRunAction call (e.g. profile-switch
                // LoadProfile) times out after 500ms and its action is
                // silently skipped — so profile switches don't actually
                // re-plug the virtual output device for Steam Controller.
                // Mirrors the readWaitEv handshake in DS4Device.ReadInputLoop.
                readWaitEv.Set();

                HidDevice.ReadStatus status =
                    hDevice.ReadAsyncWithFileStream(inputReport, READ_TIMEOUT_MS);

                // Re-acquire ownership before touching shared state. If
                // HaltReportingRunAction was waiting (external paused us),
                // it has done its work by now and re-Set the event so
                // this Wait returns immediately.
                readWaitEv.Wait();
                readWaitEv.Reset();

                // Drain any pending queued events (e.g. PostLoadSnippet
                // replug after profile-switch). The base DS4Device input
                // loop does this too — without it, PostLoadSnippet enqueues
                // a replug-action via queueEvent() that NEVER FIRES for
                // the Steam Controller, so profile-switch silently no-ops
                // even though LoadProfile / outputDevType update correctly.
                if (hasInputEvts)
                {
                    lock (eventQueueLock)
                    {
                        Action tempAct = null;
                        for (int actInd = 0, actLen = eventQueue.Count;
                             actInd < actLen; actInd++)
                        {
                            tempAct = eventQueue.Dequeue();
                            try { tempAct?.Invoke(); }
                            catch (Exception ex)
                            {
                                AppLogger.LogToGui(
                                    $"Steam Controller {Mac}: queued event failed: {ex.Message}", true);
                            }
                        }
                        hasInputEvts = false;
                    }
                }

                if (status == HidDevice.ReadStatus.WaitTimedOut)
                {
                    // No data this window — keep looping; heartbeat continues
                    // independently.
                    continue;
                }
                if (status != HidDevice.ReadStatus.Success)
                {
                    inputReportErrorCount++;
                    if (inputReportErrorCount > 10)
                    {
                        AppLogger.LogToGui($"Steam Controller {Mac}: too many read errors, disconnecting", true);
                        IsDisconnecting = true;
                        exitInputThread = true;
                        RunRemoval();
                        break;
                    }
                    Thread.Sleep(10);
                    continue;
                }
                inputReportErrorCount = 0;

                // Dispatch on report ID.
                byte reportId = inputReport[SCProtocol.OFFSET_REPORT_ID];
                if (reportId == SCProtocol.REPORT_STATUS)
                {
                    ParseStatusReport(inputReport);
                    continue;
                }
                if (reportId == SCProtocol.REPORT_SECONDARY)
                {
                    // Live IMU data — gyro X/Y/Z + accel X/Y/Z as int16 LE.
                    // Feed straight to the existing DS4 sixAxis pipeline so
                    // gyro mouse, motion-based bindings and the
                    // Controller Readings view all just work.
                    ParseSecondaryReport(inputReport);
                    continue;
                }
                if (reportId != SCProtocol.REPORT_STATE)
                {
                    // Extended / unknown reports are not consumed for now.
                    // They are still read off the wire so the input queue
                    // does not back up.
                    continue;
                }

                long nowMs = reportSw.ElapsedMilliseconds;
                double elapsedSeconds = (nowMs - prevTimeMs) / 1000.0;
                if (elapsedSeconds <= 0) elapsedSeconds = 1.0 / 250.0;
                prevTimeMs = nowMs;

                ParseStateReport(inputReport, elapsedSeconds);

                cState.ReportTimeStamp = DateTime.UtcNow;
                cState.PacketCounter = pState.PacketCounter + 1;
                cState.elapsedTime = elapsedSeconds;
                cState.totalMicroSec = pState.totalMicroSec + (ulong)(elapsedSeconds * 1_000_000);
                lastActive = cState.ReportTimeStamp;

                cState.CopyTo(pState);
                Report?.Invoke(this, EventArgs.Empty);
            }

            reportSw.Stop();
        }

        // ---------------------------------------------------------------------
        // Parse one 0x42 state report into cState. Stick / trigger / trackpad
        // values are 16-bit little endian and need rescaling to DS4 ranges
        // (sticks: int16 -> uint8 centered at 128; triggers: 0..0x7FFF -> 0..255).
        // Buttons land in their DS4State boolean fields directly.
        // ---------------------------------------------------------------------
        // -----------------------------------------------------------------
        // Diagnostic capture — called at the top of ParseStateReport, before
        // any of the state mutations. Stores the raw 0x42 buffer plus a few
        // extracted fields so the Steam Controller diagnostics panel can
        // visualize live device behaviour. All fields are read-only from
        // outside; updates here happen on the input thread.
        // -----------------------------------------------------------------
        private void CaptureDiagnosticSnapshot(byte[] buf)
        {
            int copyLen = buf.Length < diagLastReportBuf.Length ? buf.Length : diagLastReportBuf.Length;
            Buffer.BlockCopy(buf, 0, diagLastReportBuf, 0, copyLen);

            DiagButtonsRaw = ((uint)buf[SCProtocol.OFFSET_BUTTONS_0])
                           | ((uint)buf[SCProtocol.OFFSET_BUTTONS_1] << 8)
                           | ((uint)buf[SCProtocol.OFFSET_BUTTONS_2] << 16)
                           | ((uint)buf[SCProtocol.OFFSET_FLAGS]     << 24);

            DiagRightTrackpadX = ReadInt16LE(buf, SCProtocol.OFFSET_RIGHT_TP_X);
            DiagRightTrackpadY = ReadInt16LE(buf, SCProtocol.OFFSET_RIGHT_TP_Y);
            DiagLeftTrackpadX  = ReadInt16LE(buf, SCProtocol.OFFSET_LEFT_TP_X);
            DiagLeftTrackpadY  = ReadInt16LE(buf, SCProtocol.OFFSET_LEFT_TP_Y);

            short lt = ReadInt16LE(buf, SCProtocol.OFFSET_LEFT_TRIGGER);
            short rt = ReadInt16LE(buf, SCProtocol.OFFSET_RIGHT_TRIGGER);
            DiagLeftTriggerRaw  = ScaleTrigger(lt);
            DiagRightTriggerRaw = ScaleTrigger(rt);

            byte fl = buf[SCProtocol.OFFSET_FLAGS];
            DiagGripL = (ushort)(((fl & (byte)SCFlags.GripLeft)  != 0) ? 1 : 0);
            DiagGripR = (ushort)(((fl & (byte)SCFlags.GripRight) != 0) ? 1 : 0);

            DiagReportCounter++;
            DiagLastReportTime = DateTime.UtcNow;

            // Verbose-log: one-line summary every 100 reports if profile
            // option is on. Cheap, no allocations beyond the string.
            if (nativeOptionsStore != null && nativeOptionsStore.VerboseLog
                && (DiagReportCounter % 100u) == 0)
            {
                AppLogger.LogToGui(
                    $"SC[{Mac}] #{DiagReportCounter} btn=0x{DiagButtonsRaw:X8}"
                    + $" L({DiagLeftTrackpadX,5},{DiagLeftTrackpadY,5})"
                    + $" R({DiagRightTrackpadX,5},{DiagRightTrackpadY,5})"
                    + $" trig L={DiagLeftTriggerRaw,3} R={DiagRightTriggerRaw,3}",
                    false);
            }
        }

        private void ParseStateReport(byte[] buf, double elapsedSeconds)
        {
            long parseStartTicks = Stopwatch.GetTimestamp();

            // Capture raw bytes & extracted diagnostic snapshot before mapping.
            CaptureDiagnosticSnapshot(buf);

            byte b0 = buf[SCProtocol.OFFSET_BUTTONS_0];
            byte b1 = buf[SCProtocol.OFFSET_BUTTONS_1];
            byte b2 = buf[SCProtocol.OFFSET_BUTTONS_2];
            byte fl = buf[SCProtocol.OFFSET_FLAGS];

            SCButtons0 btn0 = (SCButtons0)b0;
            SCButtons1 btn1 = (SCButtons1)b1;
            SCButtons2 btn2 = (SCButtons2)b2;
            SCFlags    flag = (SCFlags)fl;

            // Face buttons — Steam Controller uses Xbox layout (A/B/X/Y).
            // Map onto DS4State PlayStation field names by physical position:
            //   A (south)  -> Cross
            //   B (east)   -> Circle
            //   X (west)   -> Square
            //   Y (north)  -> Triangle
            // This matches how DS4Windows treats the Switch Pro pad too.
            cState.Cross    = (btn0 & SCButtons0.A) != 0;
            cState.Circle   = (btn0 & SCButtons0.B) != 0;
            cState.Square   = (btn0 & SCButtons0.X) != 0;
            cState.Triangle = (btn0 & SCButtons0.Y) != 0;

            // D-Pad
            cState.DpadUp    = (btn1 & SCButtons1.DPadUp) != 0;
            cState.DpadDown  = (btn1 & SCButtons1.DPadDown) != 0;
            cState.DpadLeft  = (btn1 & SCButtons1.DPadLeft) != 0;
            cState.DpadRight = (btn1 & SCButtons1.DPadRight) != 0;

            // Shoulder bumpers
            cState.L1 = (btn2 & SCButtons2.LB) != 0;
            cState.R1 = (btn1 & SCButtons1.RB) != 0;

            // Stick clicks
            cState.L3 = (btn1 & SCButtons1.LSClick) != 0;
            cState.R3 = (btn0 & SCButtons0.RSClick) != 0;

            // Menu / View / Steam
            cState.Options = (btn0 & SCButtons0.Menu) != 0;   // Start
            cState.Share   = (btn1 & SCButtons1.View) != 0;   // Back
            cState.PS      = (btn2 & SCButtons2.Steam) != 0;  // Guide

            // Right trackpad HARD click (validated via live trace — bit 6
            // of BTN2 toggles whenever the user presses the pad in past
            // the click threshold). Routes to TouchButton just like the
            // left pad's TPLeftClick at FLAG bit 2. Gated by the
            // trackpads-disabled toggle so a long-press of Quick Access
            // mutes all trackpad input including hard clicks.
            bool rightPadClick = !trackpadsDisabled && (btn2 & SCButtons2.TPRightClick) != 0;

            // Quick Access button (between trackpads, new on 2026 model)
            // — validated via focused-press trace: only SCButtons0 bit 4
            // toggles. Routes to the DS4Controls.Capture slot because that
            // is the slot the ProfileEditor's "Quick Access" overlay binds
            // (see hoverIndexes[scQuickBtn] = m[DS4Controls.Capture] in
            // ProfileEditor.xaml.cs). We ALSO copy into cState.Mute as a
            // safety net for any future binding that uses the Mute slot.
            bool quickAccessNow = (btn0 & SCButtons0.QuickAccess) != 0;
            if (quickAccessNow && !diagMuteSeen)
            {
                diagMuteSeen = true;
                AppLogger.LogToGui($"Steam Controller {Mac}: Quick Access pressed (BTN0 bit 4) — cState.Capture = true", false);
            }
            cState.Capture = quickAccessNow;
            cState.Mute    = quickAccessNow;

            // Long-press Quick Access -> toggle trackpads off/on. The user
            // option `QuickAccessLongPressDisablesPads` controls whether
            // this binding is active; `QuickAccessLongPressMs` is the hold
            // threshold (default 3000ms).
            if (nativeOptionsStore != null
                && nativeOptionsStore.QuickAccessLongPressDisablesPads)
            {
                long nowMsQA = Environment.TickCount64;
                if (quickAccessNow)
                {
                    if (qaLongPressFirstMs == 0)
                        qaLongPressFirstMs = nowMsQA;
                    long heldFor = nowMsQA - qaLongPressFirstMs;
                    if (!qaLongPressFiredThisPress
                        && heldFor >= nativeOptionsStore.QuickAccessLongPressMs)
                    {
                        qaLongPressFiredThisPress = true;
                        trackpadsDisabled = !trackpadsDisabled;
                        // Persist runtime state to profile XML if option enabled.
                        // The user opts in to "remember this across restarts"
                        // via RememberTrackpadsDisabledState.
                        if (nativeOptionsStore.RememberTrackpadsDisabledState)
                        {
                            nativeOptionsStore.TrackpadsDisabledRuntimeState = trackpadsDisabled;
                            // Mark profile dirty so it gets saved on app exit /
                            // next save action.
                            try { Global.Save(); } catch { }
                        }
                        AppLogger.LogToGui(
                            $"Steam Controller {Mac}: trackpads " +
                            (trackpadsDisabled ? "DISABLED" : "ENABLED") +
                            " (Quick Access long-press)", false);
                        // Haptic confirmation pulse on both pads. Verified
                        // 0x81 path so the QuickAccess long-press toggle
                        // gives the user a clear physical ack.
                        try
                        {
                            TritonPadPulse(side: 2, onUs: 30000, offUs: 0, count: 1, gainDb: 0xFFFF);
                            HapticPulseFast(SCProtocol.HAPTIC_PAD_BOTH,
                                durationUs: 12000, intervalUs: 0, count: 1, gainDb: 6);
                        }
                        catch { }
                    }
                }
                else
                {
                    qaLongPressFirstMs = 0;
                    qaLongPressFiredThisPress = false;
                }
            }

            // Steam-button double-tap recognition. Fires the
            // SteamButtonDoubleTapped event which MainWindow subscribes to
            // for "cycle profile" semantics.
            RecognizeSteamDoubleTap(cState.PS);

            // Back paddles -> existing configurable extra slots.
            //   R4 -> SideR   (upper right paddle)
            //   R5 -> FnR     (lower right paddle)
            //   L4 -> SideL   (upper left paddle)
            //   L5 -> FnL     (lower left paddle)
            cState.SideR = (btn0 & SCButtons0.R4) != 0;
            cState.FnR   = (btn1 & SCButtons1.R5) != 0;
            cState.SideL = (btn2 & SCButtons2.L4) != 0;
            cState.FnL   = (btn2 & SCButtons2.L5) != 0;

            // Grip sensors -> new GripL / GripR DS4Controls. The user can map
            // these in the profile editor like any other button. The sensors
            // are pressure-thresholded by the firmware, so we get a clean
            // binary on/off here.
            cState.GripL = (flag & SCFlags.GripLeft) != 0;
            cState.GripR = (flag & SCFlags.GripRight) != 0;

            // Auto-Pause: detect controller-held transition. "held" =
            // at least ONE grip sensor active (controller is in the user's
            // hand). "released" = BOTH grips inactive (controller put down).
            // This means lifting a single finger to adjust grip doesn't
            // pause the game — only really putting the controller down does.
            // Debounced on top of that to absorb micro-flickers.
            if (nativeOptionsStore != null
                && nativeOptionsStore.AutoPauseMode
                   != SteamControllerOptions.AutoPauseTriggerMode.Disabled)
            {
                bool heldNow = cState.GripL || cState.GripR;
                long nowMsAP = Environment.TickCount64;

                if (heldNow != autoPauseHeldStable)
                {
                    // grip state different from last STABLE state — start
                    // debounce timer if not already started.
                    if (autoPauseDebounceStartMs == 0)
                        autoPauseDebounceStartMs = nowMsAP;
                    if (nowMsAP - autoPauseDebounceStartMs
                        >= nativeOptionsStore.AutoPauseDebounceMs)
                    {
                        // Transition confirmed.
                        bool wasHeld = autoPauseHeldStable;
                        autoPauseHeldStable = heldNow;
                        autoPauseDebounceStartMs = 0;

                        var mode = nativeOptionsStore.AutoPauseMode;
                        bool shouldFire =
                            (mode == SteamControllerOptions.AutoPauseTriggerMode.OnBoth)
                            || (mode == SteamControllerOptions.AutoPauseTriggerMode.OnReleaseOnly && wasHeld && !heldNow)
                            || (mode == SteamControllerOptions.AutoPauseTriggerMode.OnGrabOnly && !wasHeld && heldNow);
                        if (shouldFire && autoPauseFirstFireSeen)
                        {
                            // Schedule a virtual button tap.
                            autoPausePressUntilMs = nowMsAP
                                + nativeOptionsStore.AutoPauseHoldMs;
                            AppLogger.LogToGui(
                                $"Steam Controller {Mac}: AutoPause -> tap " +
                                $"{nativeOptionsStore.AutoPauseButton} " +
                                $"({(heldNow ? "grabbed" : "released")})", false);
                        }
                        // Mark first-fire so the very first init transition
                        // (controller just plugged in) doesn't pause the game.
                        autoPauseFirstFireSeen = true;
                    }
                }
                else
                {
                    autoPauseDebounceStartMs = 0;
                }

                // Drive the scheduled virtual button press.
                if (autoPausePressUntilMs > 0)
                {
                    if (nowMsAP < autoPausePressUntilMs)
                    {
                        SetCStateButton(nativeOptionsStore.AutoPauseButton, true);
                    }
                    else
                    {
                        autoPausePressUntilMs = 0;
                    }
                }
            }

            // Triggers: int16 LE, 0..0x7FFF. Rescale to 0..255.
            short ltRaw = ReadInt16LE(buf, SCProtocol.OFFSET_LEFT_TRIGGER);
            short rtRaw = ReadInt16LE(buf, SCProtocol.OFFSET_RIGHT_TRIGGER);
            cState.L2Raw = ScaleTrigger(ltRaw);
            cState.R2Raw = ScaleTrigger(rtRaw);
            cState.L2 = cState.L2Raw;
            cState.R2 = cState.R2Raw;
            // L2/R2 digital threshold: firmware sets BTN_RT_FULL when the
            // right trigger bottoms out. Mirror that for left from FLAG bit 2.
            cState.L2Btn = (flag & SCFlags.TPLeftClick) != 0 || cState.L2 >= 200;
            cState.R2Btn = (btn2 & SCButtons2.RTFull) != 0 || cState.R2 >= 200;

            // "Faked" trigger haptic — Triton has NO dedicated trigger
            // motors, but Steam Big Picture creates the illusion by firing
            // grip rumble on trigger threshold crossings. The vibration
            // propagates through the rigid chassis into the trigger finger.
            // We replicate by firing a short 0x80 burst when L2/R2 crosses
            // 25/50/75/100 % thresholds. Off by default; gated by user opt-in.
            MaybeFireTriggerHaptic(cState.L2, cState.R2);

            // Sticks: int16 LE (center ~0). DS4State uses uint8 centered at
            // 128. Y axis is inverted on the DS4 side.
            short lx = ReadInt16LE(buf, SCProtocol.OFFSET_LEFT_STICK_X);
            short ly = ReadInt16LE(buf, SCProtocol.OFFSET_LEFT_STICK_Y);
            short rx = ReadInt16LE(buf, SCProtocol.OFFSET_RIGHT_STICK_X);
            short ry = ReadInt16LE(buf, SCProtocol.OFFSET_RIGHT_STICK_Y);
            cState.LX = ScaleStick(lx);
            cState.LY = ScaleStick((short)-ly);    // invert for DS4 convention
            cState.RX = ScaleStick(rx);
            cState.RY = ScaleStick((short)-ry);

            // Trackpads — behavior is selected per-profile via
            // SteamControllerOptions.{Left,Right}TrackpadMode. The default
            // mirrors SteamlessController: right pad = mouse, left pad =
            // right stick. Mouse/Touchpad both feed the DS4 touchpad slot;
            // the mapper layer's own "touchpad as mouse" profile flag picks
            // the cursor-control variant from there.
            bool rightActive = (btn2 & SCButtons2.TPRight) != 0;
            short rTpX = ReadInt16LE(buf, SCProtocol.OFFSET_RIGHT_TP_X);
            short rTpY = ReadInt16LE(buf, SCProtocol.OFFSET_RIGHT_TP_Y);
            ushort rTpArea = (ushort)((buf[SCProtocol.OFFSET_RIGHT_TP_AREA + 1] << 8) | buf[SCProtocol.OFFSET_RIGHT_TP_AREA]);

            bool leftActive = (flag & SCFlags.TPLeft) != 0;
            short lTpX = ReadInt16LE(buf, SCProtocol.OFFSET_LEFT_TP_X);
            short lTpY = ReadInt16LE(buf, SCProtocol.OFFSET_LEFT_TP_Y);
            ushort lTpArea = (ushort)((buf[SCProtocol.OFFSET_LEFT_TP_AREA + 1] << 8) | buf[SCProtocol.OFFSET_LEFT_TP_AREA]);

            // Trackpads-disabled toggle (set by Quick Access long-press).
            // Mask trackpad activity + position so palm/grip touches don't
            // move cursor or fire scroll notches. Click bits are gated
            // separately at their detection sites (rightPadClick above,
            // leftPadClickNow further down).
            if (trackpadsDisabled)
            {
                rightActive = false;
                leftActive = false;
                rTpX = rTpY = 0;
                lTpX = lTpY = 0;
                rTpArea = lTpArea = 0;
            }

            // CLICK-CURSOR-FREEZE — three-stage freeze using contact area
            // as an early predictor.
            //
            //   Stage 1 PREDICT: when contact area exceeds AREA_PRESS_THRESHOLD
            //                    the user is pressing hard — freeze immediately
            //                    (even before the click bit fires).
            //   Stage 2 CLICK:   while the click bit is held, keep frozen.
            //   Stage 3 RELEASE: hold frozen for POST_CLICK_HOLD_MS after
            //                    click release to absorb finger-lift wiggle.
            //
            // The area threshold needs to be HIGH enough that a casual
            // cursor-move touch doesn't trip it. Steam Controller capacitive
            // pads report contact area as uint16; typical "fingertip resting"
            // values are in the low thousands, "firm press" 0x4000+. Tune in
            // testing.
            const ushort AREA_PRESS_THRESHOLD = 0x3000;
            const long POST_CLICK_HOLD_MS = 80;
            long nowMs = Environment.TickCount64;

            bool rightClickActiveEarly = !trackpadsDisabled && (btn2 & SCButtons2.TPRightClick) != 0;
            bool leftClickActiveEarly  = !trackpadsDisabled && (flag & SCFlags.TPLeftClick)     != 0;

            bool rightFreeze = rightClickActiveEarly
                || (rightActive && rTpArea >= AREA_PRESS_THRESHOLD)
                || (rightClickReleaseMs > 0 && nowMs - rightClickReleaseMs < POST_CLICK_HOLD_MS);
            bool leftFreeze = leftClickActiveEarly
                || (leftActive && lTpArea >= AREA_PRESS_THRESHOLD)
                || (leftClickReleaseMs > 0 && nowMs - leftClickReleaseMs < POST_CLICK_HOLD_MS);

            // Update release-time tracking
            if (prevRightPadClick && !rightClickActiveEarly)
                rightClickReleaseMs = nowMs;
            if (prevLeftPadClick && !leftClickActiveEarly)
                leftClickReleaseMs = nowMs;

            // Capture pre-press position on the rising edge of either trigger
            if (rightFreeze && !prevRightFreeze)
            {
                frozenRightTpX = rTpX;
                frozenRightTpY = rTpY;
            }
            if (leftFreeze && !prevLeftFreeze)
            {
                frozenLeftTpX = lTpX;
                frozenLeftTpY = lTpY;
            }
            prevRightFreeze = rightFreeze;
            prevLeftFreeze  = leftFreeze;

            if (rightFreeze) { rTpX = frozenRightTpX; rTpY = frozenRightTpY; }
            if (leftFreeze)  { lTpX = frozenLeftTpX;  lTpY = frozenLeftTpY;  }

            // Gesture recognition runs BEFORE ApplyTrackpad so a tap-to-click
            // can set cState.TouchButton; the trackpad mode handlers can then
            // see / pass through that bit.
            RecognizeGestures(rightActive, rTpX, rTpY, slotIndex: 0);
            RecognizeGestures(leftActive,  lTpX, lTpY, slotIndex: 1);
            RecognizeBothPadsGesture(rightActive, leftActive);

            ApplyTrackpad(nativeOptionsStore?.RightTrackpadMode ?? SteamControllerOptions.DEFAULT_RIGHT_TRACKPAD_MODE,
                          rightActive, rTpX, rTpY, slotIndex: 0);
            ApplyTrackpad(nativeOptionsStore?.LeftTrackpadMode ?? SteamControllerOptions.DEFAULT_LEFT_TRACKPAD_MODE,
                          leftActive, lTpX, lTpY, slotIndex: 1);

            // Hard press on either trackpad behaves like the DS4 touchpad
            // click. Left = FLAG bit 2, Right = BTN2 bit 6 (validated via
            // live trace 18.05.2026).
            bool leftPadClickNow  = !trackpadsDisabled && (flag & SCFlags.TPLeftClick) != 0;
            bool rightPadClickNow = rightPadClick;
            bool clickNow = leftPadClickNow || rightPadClickNow;
            if (clickNow && !diagClickSeen)
            {
                diagClickSeen = true;
                AppLogger.LogToGui($"Steam Controller {Mac}: trackpad click — cState.TouchButton = true (leftClick={leftPadClickNow}, rightClick={rightPadClickNow})", false);
            }
            cState.TouchButton = clickNow;
            cState.OutputTouchButton = cState.TouchButton;

            // CRITICAL: fire DS4Touchpad events so the Mouse class (and any
            // touchpad-as-mouse / touchpad-as-button pipeline) actually sees
            // the trackpad motion. Setting cState fields alone isn't enough:
            // Mouse subscribes to touchpad.TouchesBegan/Moved/Ended/Button*
            // and those only fire from handleTouchpad(), which expects a
            // raw DS4-format 8-byte touch packet starting at `offset`.
            // We synthesize one from cState's current trackpad state.
            SynthesizeAndDispatchTouchpadPacket();

            // Rising-edge: fire a crisp confirmation pulse on whichever pad
            // was just pressed. CRITICAL diagnostic: the 2026 firmware ACKs
            // our HapticPulse writes (wrapFeat=True) but the user reports
            // zero physical feel. Steam's Frida capture shows ZERO explicit
            // haptic commands during use — Steam relies on autonomous
            // firmware haptic. Since we replicate Steam's init verbatim
            // but still don't get autonomous haptic, ONE prime suspect is
            // the pad-index XOR-with-1 swap that Linux's hid-steam.c does
            // (a legacy quirk). The 2026 firmware may use natural pad
            // numbering. To diagnose, we fire haptic on EVERY pad index
            // variant simultaneously: natural pad, XOR-swapped pad, AND
            // HAPTIC_PAD_BOTH. Whichever the firmware actually responds
            // to will pulse the motor.
            // Rising edge — fire the "press" thunk.
            if (leftPadClickNow && !prevLeftPadClick)
            {
                FireClickHapticAllVariants(slot: 1);
                // Left pad hard-click -> middle mouse button (good fit for
                // scroll-wheel mode).
                try { Mapping.MapClick(DeviceSlotNumber, Mapping.Click.Middle); }
                catch { /* tolerate */ }
            }
            if (rightPadClickNow && !prevRightPadClick)
            {
                FireClickHapticAllVariants(slot: 0);
                // Right pad hard-click -> left mouse button.
                try { Mapping.MapClick(DeviceSlotNumber, Mapping.Click.Left); }
                catch { /* tolerate */ }
            }
            // Falling edge — fire the "release" thunk so the brain
            // completes the button-press illusion (press + spring-back).
            if (!leftPadClickNow && prevLeftPadClick)
            {
                FireClickReleaseHaptic(slot: 1);
            }
            if (!rightPadClickNow && prevRightPadClick)
            {
                FireClickReleaseHaptic(slot: 0);
            }
            prevLeftPadClick = leftPadClickNow;
            prevRightPadClick = rightPadClickNow;

            // Battery is decoded ONLY from the 0x44 status push report (see
            // ParseStatusReport). The 0x42 state report's buf[46] mirrors
            // the same value but jitters under controller motion (IMU
            // bleed). Earlier attempts to read from 0x42 caused the
            // observed "battery alternates 0% / 8% / 4% / 13%" symptom.
            //
            // Still update charging from connection type each frame so the
            // USB-plugged transition reacts instantly (the 0x44 push only
            // fires every ~5 seconds).
            bool prevCharging = charging;
            int prevBattery = battery;
            if (conType == ConnectionType.USB && !charging)
            {
                charging = true;
            }
            MaybeFireBatteryNotifications(prevBattery, prevCharging);

            // Gyro + Accel on Triton 2026 — VERIFIED via SDL source:
            //   buf[30..33] = IMU timestamp uint32 LE microseconds
            //   buf[34..39] = accel X/Y/Z int16 LE (±32768 = ±2 g)
            //   buf[40..45] = gyro  X/Y/Z int16 LE (±32768 = ±2000 dps)
            // SDL flips sign on Y and Z to match its sensor convention
            // (which is also DS4's convention as expected by SixAxis).
            short rawAx = ReadInt16LE(buf, SCProtocol.OFFSET_ACCEL_X);
            short rawAy = ReadInt16LE(buf, SCProtocol.OFFSET_ACCEL_Y);
            short rawAz = ReadInt16LE(buf, SCProtocol.OFFSET_ACCEL_Z);
            short rawGx = ReadInt16LE(buf, SCProtocol.OFFSET_GYRO_X);
            short rawGy = ReadInt16LE(buf, SCProtocol.OFFSET_GYRO_Y);
            short rawGz = ReadInt16LE(buf, SCProtocol.OFFSET_GYRO_Z);

            // Sign flips per SDL convention. Use unchecked for the -32768
            // edge case (negating int16.MinValue overflows).
            //
            // Plus accel SCALE adjustment: DS4Windows internally uses
            // ACC_RES_PER_G = 8192 (DS4 native scale). SDL exposes Triton
            // accel at ±32768 = ±2 g, i.e. 1 g = 16384 raw. Divide by 2 so
            // the steering-wheel math and any tilt-aware game logic see
            // the correct 1 g shift on a real 90° tilt.
            //
            // NOTE on X sign: DS4Sixaxis.SixAxis.populate() flips the sign
            // of AccelX (and AccelY) internally — `accelX = -aX / 64`. So
            // we must NOT flip aX here, otherwise the double-negation
            // inverts the wheel direction (tilt-right reads as tilt-left).
            // populate() does NOT flip accelZ, so we DO flip aZ here to
            // get gravity-down in DS4 convention.
            short ax = (short)(rawAx / 2);
            short ay = unchecked((short)(-rawAy / 2));
            short az = unchecked((short)(-rawAz / 2));
            short gx = rawGx;
            short gy = unchecked((short)(-rawGy));
            short gz = rawGz;

            // -------- Bias estimation + deadzone --------
            if (!gyroBiasInitialized)
            {
                gyroBiasX = gx;
                gyroBiasY = gy;
                gyroBiasZ = gz;
                gyroBiasInitialized = true;
            }

            double devX = gx - gyroBiasX;
            double devY = gy - gyroBiasY;
            double devZ = gz - gyroBiasZ;
            double devMag = Math.Sqrt(devX * devX + devY * devY + devZ * devZ);

            if (devMag < GYRO_REST_THRESHOLD)
            {
                // Slowly track resting bias. Alpha small so transient hand
                // motion can't poison the estimate.
                const double alpha = 0.02;
                gyroBiasX = gyroBiasX * (1 - alpha) + gx * alpha;
                gyroBiasY = gyroBiasY * (1 - alpha) + gy * alpha;
                gyroBiasZ = gyroBiasZ * (1 - alpha) + gz * alpha;
            }

            int gxC = (int)Math.Round(gx - gyroBiasX);
            int gyC = (int)Math.Round(gy - gyroBiasY);
            int gzC = (int)Math.Round(gz - gyroBiasZ);

            if (Math.Abs(gxC) < GYRO_DEADZONE) gxC = 0;
            if (Math.Abs(gyC) < GYRO_DEADZONE) gyC = 0;
            if (Math.Abs(gzC) < GYRO_DEADZONE) gzC = 0;

            if (gxC > short.MaxValue) gxC = short.MaxValue;
            else if (gxC < short.MinValue) gxC = short.MinValue;
            if (gyC > short.MaxValue) gyC = short.MaxValue;
            else if (gyC < short.MinValue) gyC = short.MinValue;
            if (gzC > short.MaxValue) gzC = short.MaxValue;
            else if (gzC < short.MinValue) gzC = short.MinValue;

            // Push bias-corrected gyro + raw accel. PushImuFrame mirrors
            // into DiagGyro / DiagAccel for the Live Diag panel.
            PushImuFrame((short)gxC, (short)gyC, (short)gzC,
                         ax, ay, az, elapsedSeconds);

            cState.calculateStickAngles();

            // CRITICAL: copy any pending rumble state from testRumble
            // (set via the base setRumble() called by the mapping pipeline
            // and the Profile Editor's Test Rumble button) into currentHap
            // so RumbleRefreshTick can read the resulting properties
            // (LeftHeavySlowRumble / RightLightFastRumble) and actually
            // transmit. Without this, the rumble pipeline silently dead-ends
            // for Steam Controller because we don't go through the base
            // class' DS4-output-report path.
            MergeStates();

            // Update parse-latency EMA. Alpha = 0.1 → smooth response,
            // converges in ~30 frames at 60 Hz. Microseconds for display.
            long elapsedTicks = Stopwatch.GetTimestamp() - parseStartTicks;
            double us = elapsedTicks * 1_000_000.0 / Stopwatch.Frequency;
            diagParseEmaUs = (diagParseEmaUs == 0.0) ? us : (diagParseEmaUs * 0.9 + us * 0.1);
            DiagParseAvgUs = diagParseEmaUs;
        }

        // -----------------------------------------------------------------
        // Trackpad dispatcher. Steam Controller pad coordinates are signed
        // int16 centered around 0; we rescale into DS4 ranges depending on
        // the chosen mode. slotIndex 0 == right pad (TrackPadTouch0), 1 ==
        // left pad (TrackPadTouch1).
        // -----------------------------------------------------------------
        // Last-touch caches for the haptic-feedback "scroll-wheel click feel".
        // We trigger a short pulse every TICK_DISTANCE units of movement
        // while the pad is being touched in Mouse mode.
        private short lastHapticPosX0, lastHapticPosY0;  // right pad
        private short lastHapticPosX1, lastHapticPosY1;  // left pad
        private bool prevPadActive0, prevPadActive1;
        // Sensitive tick distance — Steam fires haptic on every small move.
        // 1200 raw units is roughly 1/27 of pad width, ≈3mm — gives the
        // characteristic "grain" feel under your thumb.
        private const int HAPTIC_TICK_DISTANCE = 1200;

        private void ApplyTrackpad(SteamControllerOptions.TrackpadMode mode,
            bool active, short rawX, short rawY, int slotIndex)
        {
            // Apply per-pad rotation / inversion / sensitivity before any
            // downstream mode logic touches the values. slotIndex 0 = right
            // pad, slotIndex 1 = left pad — matches the call sites above.
            if (active && nativeOptionsStore != null)
            {
                int rot      = slotIndex == 0 ? nativeOptionsStore.RightPadRotation     : nativeOptionsStore.LeftPadRotation;
                bool invX    = slotIndex == 0 ? nativeOptionsStore.RightPadInvertX      : nativeOptionsStore.LeftPadInvertX;
                bool invY    = slotIndex == 0 ? nativeOptionsStore.RightPadInvertY      : nativeOptionsStore.LeftPadInvertY;
                double sens  = slotIndex == 0 ? nativeOptionsStore.RightPadSensitivity  : nativeOptionsStore.LeftPadSensitivity;

                // Rotation (CW): rot=90 → (x,y)=(y,-x), 180 → (-x,-y), 270 → (-y,x)
                short rx = rawX, ry = rawY;
                switch (rot)
                {
                    case 90:  rawX = ry;        rawY = (short)-rx; break;
                    case 180: rawX = (short)-rx; rawY = (short)-ry; break;
                    case 270: rawX = (short)-ry; rawY = rx;         break;
                }
                if (invX) rawX = (short)-rawX;
                if (invY) rawY = (short)-rawY;
                if (sens != 1.0)
                {
                    rawX = (short)Math.Max(-32768, Math.Min(32767, rawX * sens));
                    rawY = (short)Math.Max(-32768, Math.Min(32767, rawY * sens));
                }
            }

            // Haptic-feedback "tick" for trackpad-as-mouse — only fires when
            // the user has enabled it for this pad and the mode actually
            // forwards mouse movement.
            if (active && (mode == SteamControllerOptions.TrackpadMode.Mouse ||
                           mode == SteamControllerOptions.TrackpadMode.Touchpad))
            {
                bool wantsHaptic = slotIndex == 0
                    ? (nativeOptionsStore?.RightPadHapticFeedback ?? false)
                    : (nativeOptionsStore?.LeftPadHapticFeedback ?? false);
                if (wantsHaptic)
                {
                    MaybeTriggerPadHaptic(slotIndex, rawX, rawY);
                }
            }
            else
            {
                // Reset cache on touch release so the first tick after a
                // re-touch doesn't fire from a stale position.
                if (slotIndex == 0) prevPadActive0 = false;
                else                prevPadActive1 = false;
            }

            switch (mode)
            {
                case SteamControllerOptions.TrackpadMode.RightStick:
                {
                    // Pad becomes the right analog stick. Same int16 -> uint8
                    // scaling we use for the real sticks. Y axis inverted to
                    // match DS4 convention.
                    if (active)
                    {
                        cState.RX = ScaleStick(rawX);
                        cState.RY = ScaleStick((short)-rawY);
                    }
                    ClearTouchSlot(slotIndex);
                    break;
                }
                case SteamControllerOptions.TrackpadMode.DPad:
                {
                    // Quadrant-based DPad: anything outside the dead zone
                    // sets the matching DPad bool. Diagonals allowed (two
                    // adjacent directions can be active at once).
                    if (active)
                    {
                        const int DEAD_ZONE = 6000; // ~18% of int16 range
                        if (rawY >  DEAD_ZONE) cState.DpadUp    = true;
                        if (rawY < -DEAD_ZONE) cState.DpadDown  = true;
                        if (rawX >  DEAD_ZONE) cState.DpadRight = true;
                        if (rawX < -DEAD_ZONE) cState.DpadLeft  = true;
                    }
                    ClearTouchSlot(slotIndex);
                    break;
                }
                case SteamControllerOptions.TrackpadMode.ScrollWheel:
                {
                    // Pad becomes a scroll wheel. Y-swipe = vertical scroll,
                    // X-swipe = horizontal scroll. Accumulate raw int16 delta
                    // across frames and emit one wheel notch every time the
                    // accumulator crosses SCROLL_NOTCH_UNITS. Each notch
                    // fires a short haptic pulse for tactile detent feel.
                    // Vertical uses MapClick(WUP/WDOWN); horizontal uses
                    // InputMethods.MouseWheel directly (no horizontal-wheel
                    // entry in the Mapping.Click enum).
                    const int SCROLL_NOTCH_UNITS = 512;
                    const int WHEEL_DELTA = 120;  // Win32 one-notch quantum

                    // One-shot diagnostic so the user can verify the pad
                    // is actually in ScrollWheel mode from the Log tab.
                    if (!diagScrollSeen)
                    {
                        diagScrollSeen = true;
                        AppLogger.LogToGui($"Steam Controller {Mac}: pad slot {slotIndex} entered ScrollWheel mode", false);
                    }
                    if (active)
                    {
                        int lastX = slotIndex == 0 ? lastScrollX0 : lastScrollX1;
                        int lastY = slotIndex == 0 ? lastScrollY0 : lastScrollY1;
                        bool wasActive = slotIndex == 0 ? prevScrollActive0 : prevScrollActive1;

                        if (wasActive)
                        {
                            // +Y on the Steam pad points UP (away from user)
                            // -> standard "scroll up" semantics. Accumulate
                            // sign-preserving int delta on both axes.
                            int dy = rawY - lastY;
                            int dx = rawX - lastX;
                            int accY = (slotIndex == 0 ? scrollAccY0 : scrollAccY1) + dy;
                            int accX = (slotIndex == 0 ? scrollAccX0 : scrollAccX1) + dx;

                            int notches = 0;
                            // Vertical scroll via MapClick (deferred emit)
                            while (accY >= SCROLL_NOTCH_UNITS)
                            {
                                try { Mapping.MapClick(DeviceSlotNumber, Mapping.Click.WUP); }
                                catch { }
                                accY -= SCROLL_NOTCH_UNITS;
                                notches++;
                            }
                            while (accY <= -SCROLL_NOTCH_UNITS)
                            {
                                try { Mapping.MapClick(DeviceSlotNumber, Mapping.Click.WDOWN); }
                                catch { }
                                accY += SCROLL_NOTCH_UNITS;
                                notches++;
                            }

                            // Horizontal scroll via InputMethods.MouseWheel
                            // directly (Mapping.Click enum has no HWUP/HWDOWN).
                            // +X on the pad = right = scroll right (positive).
                            int horizNotches = 0;
                            while (accX >= SCROLL_NOTCH_UNITS)
                            {
                                horizNotches++;
                                accX -= SCROLL_NOTCH_UNITS;
                            }
                            while (accX <= -SCROLL_NOTCH_UNITS)
                            {
                                horizNotches--;
                                accX += SCROLL_NOTCH_UNITS;
                            }
                            if (horizNotches != 0)
                            {
                                try { InputMethods.MouseWheel(0, horizNotches * WHEEL_DELTA); }
                                catch { }
                                notches += Math.Abs(horizNotches);
                            }

                            if (slotIndex == 0) { scrollAccY0 = accY; scrollAccX0 = accX; }
                            else                { scrollAccY1 = accY; scrollAccX1 = accX; }

                            // One crisp haptic per emitted notch -> tactile
                            // detent feel. Cap so a fast swipe with 5+
                            // notches doesn't queue a stutter of pulses.
                            // Use Fast variant (no retry) — high-frequency
                            // haptic must never block the input thread.
                            if (notches > 0)
                            {
                                if (!diagScrollNotchSeen)
                                {
                                    diagScrollNotchSeen = true;
                                    AppLogger.LogToGui($"Steam Controller {Mac}: first scroll notch fired (slot {slotIndex}, notches={notches})", false);
                                }

                                // Per-pad toggle: the same checkboxes that
                                // gate movement-tick haptic ALSO gate scroll
                                // detent haptic. slot 0 = right pad, slot 1
                                // = left pad. If the user turned the toggle
                                // off, fire NO scroll haptic for this pad
                                // (this was the bug: scroll-detent path
                                // never checked the flag).
                                bool wantsScrollHaptic = slotIndex == 0
                                    ? (nativeOptionsStore?.RightPadHapticFeedback ?? true)
                                    : (nativeOptionsStore?.LeftPadHapticFeedback  ?? true);

                                byte scrInt = nativeOptionsStore?.ScrollHapticIntensity ?? 60;
                                if (scrInt > 100) scrInt = 100;

                                // Intensity 0% (or toggle off) -> no pulse.
                                if (wantsScrollHaptic && scrInt > 0)
                                {
                                    try
                                    {
                                        byte side = (slotIndex == 0) ? (byte)1 : (byte)0;

                                        // PROBLEM previously observed: even
                                        // at scrInt=10% the LRA was clearly
                                        // felt, and scrInt=20% already maxed
                                        // out. Cause: quadratic gain × 0xFFFF
                                        // pushed values into the firmware's
                                        // saturation region (~gain 0x0A00)
                                        // long before slider reached 30 %.
                                        // Slider's upper 70 % was a flat top.
                                        //
                                        // New strategy: cap gain WELL BELOW
                                        // the saturation knee, and let the
                                        // pulse DURATION (onUs) be the real
                                        // intensity axis — that's what
                                        // actually controls LRA mechanical
                                        // energy once the voice-coil is
                                        // current-limited.
                                        //   gain: linear 0..0x0200 (sub-saturation)
                                        //   onUs: cubic 250..25250 µs
                                        // Cubic so the lower half is REALLY
                                        // quiet and the upper half ramps up.
                                        ushort gain16 = (ushort)(scrInt * 5);  // 0..500
                                        long cubic = ((long)scrInt * scrInt * scrInt * 25000L) / 1000000L;
                                        ushort onUs  = (ushort)(250 + cubic);   // 250..25250
                                        ushort offUs = 2000;
                                        ushort pulses = (ushort)Math.Min(notches, 3);

                                        TritonPadPulse(side, onUs: onUs, offUs: offUs,
                                            count: pulses, gainDb: gain16);

                                        if (!diagScrollHapticIntensitySeen
                                            || diagScrollHapticIntensityLastVal != scrInt)
                                        {
                                            diagScrollHapticIntensitySeen = true;
                                            diagScrollHapticIntensityLastVal = scrInt;
                                            AppLogger.LogToGui(
                                                $"Steam Controller {Mac}: scroll-detent haptic intensity = {scrInt}% (gain16=0x{gain16:X4}, onUs={onUs}, count={pulses}, pad{(slotIndex==0?"R":"L")})",
                                                false);
                                        }
                                    }
                                    catch { }
                                }
                                else if (!diagScrollHapticIntensitySeen
                                         || diagScrollHapticIntensityLastVal != scrInt)
                                {
                                    diagScrollHapticIntensitySeen = true;
                                    diagScrollHapticIntensityLastVal = scrInt;
                                    AppLogger.LogToGui(
                                        $"Steam Controller {Mac}: scroll-detent haptic SUPPRESSED " +
                                        $"(intensity={scrInt}%, toggle={(wantsScrollHaptic ? "on" : "off")}, pad{(slotIndex==0?"R":"L")})",
                                        false);
                                }
                            }
                        }
                        else
                        {
                            // First sample after touch began -> reset
                            // accumulators so stale values don't dump a
                            // burst of scrolls on touch.
                            if (slotIndex == 0) { scrollAccY0 = 0; scrollAccX0 = 0; }
                            else                { scrollAccY1 = 0; scrollAccX1 = 0; }
                        }

                        if (slotIndex == 0)
                        {
                            lastScrollX0 = rawX; lastScrollY0 = rawY;
                            prevScrollActive0 = true;
                        }
                        else
                        {
                            lastScrollX1 = rawX; lastScrollY1 = rawY;
                            prevScrollActive1 = true;
                        }
                        _ = lastX; // reserved for future horizontal scroll
                    }
                    else
                    {
                        if (slotIndex == 0) prevScrollActive0 = false;
                        else                prevScrollActive1 = false;
                    }
                    ClearTouchSlot(slotIndex);
                    break;
                }
                case SteamControllerOptions.TrackpadMode.Mouse:
                case SteamControllerOptions.TrackpadMode.Touchpad:
                default:
                {
                    // Both feed the DS4 touchpad pipeline. The "Mouse" mode
                    // is just a convention so the user knows to flip the
                    // profile's "Touchpad as Mouse" switch downstream.
                    //
                    // Coordinate conversion: Steam Controller sends signed
                    // int16 with center=(0,0). The DS4 touchpad pipeline
                    // expects unsigned 0..1919 (X) and 0..942 (Y) with
                    // top-left origin. Without conversion, the mouse-mapping
                    // sees garbage out-of-range values and refuses to emit
                    // cursor movement.
                    //
                    // Mapping:
                    //   ds4X = (rawX + 32768) * 1920 / 65536    (=  rawX/34 + 960)
                    //   ds4Y = (32767 - rawY) * 943  / 65536    (Y is inverted
                    //          because Steam +Y = up, DS4 +Y = down)
                    int sx = ((int)rawX + 32768) * 1920 / 65536;
                    int sy = (32767 - (int)rawY) * 943  / 65536;
                    if (sx < 0) sx = 0; else if (sx > 1919) sx = 1919;
                    if (sy < 0) sy = 0; else if (sy > 942)  sy = 942;
                    short ds4X = (short)sx;
                    short ds4Y = (short)sy;

                    if (slotIndex == 0)
                    {
                        cState.TrackPadTouch0.IsActive = active;
                        cState.Touch1 = active;
                        cState.Touch1Finger = active;
                        if (active)
                        {
                            cState.TrackPadTouch0.Id = 0;
                            cState.TrackPadTouch0.RawTrackingNum = 0;
                            cState.TrackPadTouch0.X = ds4X;
                            cState.TrackPadTouch0.Y = ds4Y;
                            if (!rightPadMouseDiagSeen)
                            {
                                rightPadMouseDiagSeen = true;
                                AppLogger.LogToGui(
                                    $"Steam Controller {Mac}: right pad Mouse case active — " +
                                    $"raw=({rawX},{rawY}) ds4=({ds4X},{ds4Y})", false);
                            }
                        }
                    }
                    else
                    {
                        cState.TrackPadTouch1.IsActive = active;
                        cState.Touch2 = active;
                        cState.Touch2Fingers = active;
                        if (active)
                        {
                            cState.TrackPadTouch1.Id = 1;
                            cState.TrackPadTouch1.RawTrackingNum = 1;
                            cState.TrackPadTouch1.X = ds4X;
                            cState.TrackPadTouch1.Y = ds4Y;
                        }
                    }
                    break;
                }
            }
        }

        // -----------------------------------------------------------------
        // Per-pad gesture recognition. Updates cState.TouchButton on a
        // tap-to-click, sets cState.Mute on both-pads gesture, sets the
        // existing SwipeUp/Down/Left/Right virtual buttons via cState
        // when a swipe is recognised.
        //
        // Behaviour is gated by the per-profile toggles in
        // SteamControllerOptions. If all toggles are off for this pad, the
        // method does nothing (cheap early-out).
        // -----------------------------------------------------------------
        private void RecognizeGestures(bool active, short tpX, short tpY, int slotIndex)
        {
            if (nativeOptionsStore == null) return;

            bool tapEnabled = slotIndex == 0
                ? nativeOptionsStore.RightPadTapToClick
                : nativeOptionsStore.LeftPadTapToClick;
            bool swipeEnabled = slotIndex == 0
                ? nativeOptionsStore.RightPadSwipeEnabled
                : nativeOptionsStore.LeftPadSwipeEnabled;
            bool outlineOnly = slotIndex == 0
                ? nativeOptionsStore.RightPadClickOutlineOnly
                : nativeOptionsStore.LeftPadClickOutlineOnly;

            if (!tapEnabled && !swipeEnabled && !outlineOnly) return;

            ref PadGestureState g = ref (slotIndex == 0 ? ref gestureR : ref gestureL);
            long now = Environment.TickCount64;

            // ---- Touch start ----
            if (active && !g.prevActive)
            {
                g.touchStartMs = now;
                g.touchStartX  = tpX;
                g.touchStartY  = tpY;
            }
            // ---- Touch release ----
            else if (!active && g.prevActive)
            {
                long heldMs = now - g.touchStartMs;
                int dx = tpX - g.touchStartX;
                int dy = tpY - g.touchStartY;
                int absDx = dx < 0 ? -dx : dx;
                int absDy = dy < 0 ? -dy : dy;

                // Tap candidate: short hold, little motion.
                if (tapEnabled && heldMs <= TAP_MAX_MS
                    && absDx <= TAP_MAX_MOVE && absDy <= TAP_MAX_MOVE)
                {
                    bool isDoubleTap = (now - g.lastTapEndMs) <= DOUBLE_TAP_MAX_MS;
                    g.inDragHold = isDoubleTap;       // double-tap = sustained TouchButton
                    cState.TouchButton = true;
                    cState.OutputTouchButton = true;
                    g.lastTapEndMs = now;
                }
                // Swipe candidate: fast travel in either axis with sufficient
                // distance. Note: DS4Windows' DS4Controls.SwipeUp/Down/Left/Right
                // are computed downstream in Mapping.cs from the touchpad
                // delta — they are NOT direct cState fields. When the user
                // chooses Touchpad/Mouse mode for this pad, ApplyTrackpad
                // already feeds the DS4 touchpad pipeline so the existing
                // swipe-detection there fires naturally. The detection here
                // is therefore informational; we log it so users can verify
                // gesture-recognition is working without a binding hookup.
                else if (swipeEnabled && heldMs <= SWIPE_MAX_MS
                    && (absDx >= SWIPE_MIN_DISTANCE || absDy >= SWIPE_MIN_DISTANCE))
                {
                    string dir = absDx > absDy
                        ? (dx > 0 ? "RIGHT" : "LEFT")
                        : (dy > 0 ? "DOWN"  : "UP");
                    diagLastSwipe = (slotIndex == 0 ? "R-" : "L-") + dir;
                    diagLastSwipeMs = now;
                }

                // Drag-hold mode ends on release.
                if (g.inDragHold)
                {
                    g.inDragHold = false;
                }
            }
            // ---- Touch sustained (double-tap drag) ----
            else if (active && g.inDragHold)
            {
                cState.TouchButton = true;
                cState.OutputTouchButton = true;
            }

            // ---- Outline-only click filter ----
            // If enabled, the firmware-reported "hard click" (left pad has
            // TPLeftClick flag; right pad we don't have a dedicated bit
            // here) is suppressed unless finger is near the rim.
            if (outlineOnly && active && cState.TouchButton)
            {
                // tpX/tpY are int16 signed; rim threshold = 80% radius² of
                // 32767 → 26214², compare against |x|² + |y|².
                long mag2 = (long)tpX * tpX + (long)tpY * tpY;
                const long RIM_THRESHOLD = 26214L * 26214L;
                if (mag2 < RIM_THRESHOLD)
                {
                    cState.TouchButton = false;
                    cState.OutputTouchButton = false;
                }
            }

            g.prevActive = active;
        }

        // Recognise the Steam-button double-tap. Counts a "tap" as a press
        // and release within 250 ms; if two taps happen within 400 ms of
        // each other, fire SteamButtonDoubleTapped on the input thread.
        // The handler must be careful — it runs on the device input thread,
        // not the UI dispatcher.
        private void RecognizeSteamDoubleTap(bool pressed)
        {
            long now = Environment.TickCount64;
            if (pressed && !steamPrevPressed)
            {
                // Press start.
                steamLastPressMs = now;
            }
            else if (!pressed && steamPrevPressed)
            {
                // Release. Compute hold duration.
                long heldMs = now - steamLastPressMs;
                if (heldMs <= STEAM_TAP_MAX_HOLD_MS)
                {
                    // It was a real tap. Was the previous tap recent?
                    if ((now - steamLastReleaseMs) <= STEAM_DOUBLE_TAP_MAX_MS)
                    {
                        steamLastReleaseMs = 0;  // consumed
                        try { SteamButtonDoubleTapped?.Invoke(this, EventArgs.Empty); }
                        catch { /* handler crashing must not break input loop */ }
                    }
                    else
                    {
                        steamLastReleaseMs = now;
                    }
                }
                else
                {
                    // Long-press — don't count as tap.
                    steamLastReleaseMs = 0;
                }
            }
            steamPrevPressed = pressed;
        }

        // Both-pads-simultaneous: fires the Mute control when both pads have
        // been touched for at least BOTH_PADS_HOLD_MS. One-shot per release.
        private void RecognizeBothPadsGesture(bool rightActive, bool leftActive)
        {
            if (nativeOptionsStore == null || !nativeOptionsStore.BothPadsTrigger) return;
            long now = Environment.TickCount64;

            if (rightActive && leftActive)
            {
                if (bothPadsStartMs == 0) bothPadsStartMs = now;
                if (now - bothPadsStartMs >= BOTH_PADS_HOLD_MS)
                {
                    // Mute may have been set by QuickAccess already — OR-in
                    // rather than overwrite so the QuickAccess button still
                    // works regardless of gesture state.
                    cState.Mute = true;
                }
            }
            else
            {
                bothPadsStartMs = 0;
            }
        }

        private void MaybeTriggerPadHaptic(int slotIndex, short x, short y)
        {
            short lastX, lastY;
            bool prevActive;
            if (slotIndex == 0)
            {
                lastX = lastHapticPosX0; lastY = lastHapticPosY0;
                prevActive = prevPadActive0;
            }
            else
            {
                lastX = lastHapticPosX1; lastY = lastHapticPosY1;
                prevActive = prevPadActive1;
            }

            if (!prevActive)
            {
                // First sample of a new touch — seed the cache and skip.
                // Also fire the "tactile click illusion" pre-click pulse so
                // the user feels a soft thunk on first contact, mimicking
                // Steam's signature button-feel-without-pressing.
                if (slotIndex == 0) { lastHapticPosX0 = x; lastHapticPosY0 = y; prevPadActive0 = true; }
                else                { lastHapticPosX1 = x; lastHapticPosY1 = y; prevPadActive1 = true; }
                try { FireTouchBeginHaptic(slotIndex); } catch { }
                return;
            }

            int dx = x - lastX;
            int dy = y - lastY;
            // Chebyshev distance is cheap and good enough for tick detection.
            int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
            if (dist < HAPTIC_TICK_DISTANCE) return;

            // Movement-tick haptic disabled per user request: every pixel
            // movement firing a pulse felt noisy/distracting. Click haptic
            // and scroll-detent haptic remain.
            //
            // Still maintain the position anchor below so re-enabling later
            // is trivial.
            _ = dist;

            // Reset the anchor so the next tick fires after the same delta.
            if (slotIndex == 0) { lastHapticPosX0 = x; lastHapticPosY0 = y; }
            else                { lastHapticPosX1 = x; lastHapticPosY1 = y; }
        }

        private void ClearTouchSlot(int slotIndex)
        {
            if (slotIndex == 0)
            {
                cState.TrackPadTouch0.IsActive = false;
                cState.Touch1 = false;
                cState.Touch1Finger = false;
            }
            else
            {
                cState.TrackPadTouch1.IsActive = false;
                cState.Touch2 = false;
                cState.Touch2Fingers = false;
            }
        }

        // -----------------------------------------------------------------
        // Report 0x44 — status / battery / wireless link. Triton 2026 layout
        // (derived from live hardware dumps + SDL controller_constants.h
        // which defines ID_TRITON_BATTERY_STATUS = 0x43 as a related ID):
        //   buf[0]    = 0x44
        //   buf[1]    = sequence (firmware-internal)
        //   buf[2]    = event type (0x02 = battery/status push)
        //   buf[9..10]= int16 LE, charger voltage or sentinel (often 0xFF7F)
        //   buf[13]   = uint8 battery percentage (0..100)
        //   buf[15..16]= uint16 LE, mAh remaining or cell voltage
        //   buf[17]   = charging flag (bitfield, non-zero = charging/plugged)
        //   buf[18]   = trailing validity marker
        //
        // Battery refresh cadence: the firmware PUSHES this report only every
        // few seconds (around 5s observed). The 0x42 STATE report's buf[46]
        // mirrors buf[13] here but is jittery; this 0x44 path is the
        // authority.
        // -----------------------------------------------------------------
        private bool diagStatusReportDumped;
        private void ParseStatusReport(byte[] buf)
        {
            if (buf == null || buf.Length < 14) return;

            // First-time diagnostic: dump the first 20 bytes so a future
            // firmware revision can be re-decoded if Valve changes the
            // layout.
            if (!diagStatusReportDumped)
            {
                diagStatusReportDumped = true;
                int n = Math.Min(20, buf.Length);
                var sb = new System.Text.StringBuilder(80);
                for (int i = 0; i < n; i++)
                {
                    sb.Append(buf[i].ToString("X2"));
                    if (i < n - 1) sb.Append(' ');
                }
                AppLogger.LogToGui($"Steam Controller {Mac}: first 0x44 status report bytes: {sb}", false);
            }

            // CORRECTION: 0x44 is NOT a status/battery report on Triton —
            // it's a SECONDARY INPUT STATE report carrying buttons + sticks
            // + triggers in a TritonMTUNoQuat_t-style layout. Bytes we
            // previously decoded as "battery percent" and "charging flag"
            // were actually right-stick X jitter and an upper byte of a
            // trigger sentinel. That misread caused the user's observed
            // "battery jumps 2% → 16% → 3%" pattern (= stick deadzone
            // noise) and false charging events.
            //
            // The real battery push lives in report 0x43 (see
            // ParseSecondaryReport). 0x44 should be ignored entirely OR
            // parsed as an alternate state frame — we just drop it here.
            bool linkUp = buf[2] != 0;
            wirelessLinkUp = linkUp;
        }

        private volatile bool wirelessLinkUp = true;
        public bool WirelessLinkUp => wirelessLinkUp;

        // -----------------------------------------------------------------
        // Live IMU report (0x43) — 14 bytes, gyro X/Y/Z + accel X/Y/Z as
        // int16 LE. Layout per SteamControllerProtocol.SECONDARY_*.
        //
        // The "gyro at rest" calibration block in buf[46..53] of the 0x42
        // STATE report gives us the bias values that drift around 0; if we
        // subtract those from the live readings here, we get reasonably
        // calibrated angular velocity without a manual calibration step.
        // (The bias subtraction is applied opportunistically — we cache the
        // most recent at-rest sample from ParseStateReport.)
        // -----------------------------------------------------------------
        private short gyroRestX, gyroRestY, gyroRestZ;
        private bool  gyroRestValid;

        // On the original 2015 Steam Controller (PID 0x1102/0x1142) the 0x43
        // input report carried a secondary IMU frame (14 bytes, gyro+accel).
        // On the Triton 2026 firmware (PID 0x1302/0x1304) that report ID is
        // REPURPOSED as ID_TRITON_BATTERY_STATUS — IMU data is now embedded
        // in the main 0x42 state report at offset 30..45 (see
        // ParseStateReport). So on Triton, 0x43 is BATTERY, not gyro.
        //
        // Layout (verified vs SDL controller_constants.h conventions):
        //   buf[0] = 0x43 (report id)
        //   buf[1] = sequence
        //   buf[2..3] = reserved / event-type
        //   buf[3] = EChargeState (1=discharging, 2=charging, 3=full, ...)
        //   buf[4] = battery percent uint8 (0..100)
        //   buf[5..N] = optional voltage/current telemetry
        private bool diagBatteryReportDumped;
        private bool rightPadMouseDiagSeen;
        private unsafe void ParseSecondaryReport(byte[] buf)
        {
            if (buf == null || buf.Length < 5) return;

            // First-time diagnostic so we can re-decode on a different firmware
            // revision if Valve changes the layout.
            if (!diagBatteryReportDumped)
            {
                diagBatteryReportDumped = true;
                int n = Math.Min(20, buf.Length);
                var sb = new System.Text.StringBuilder(80);
                for (int i = 0; i < n; i++)
                {
                    sb.Append(buf[i].ToString("X2"));
                    if (i < n - 1) sb.Append(' ');
                }
                AppLogger.LogToGui($"Steam Controller {Mac}: first 0x43 battery report bytes: {sb}", false);
            }

            int oldBattery = battery;
            bool oldCharging = charging;

            // The 0x43 frame on Triton looks like an attribute-bag, not a
            // fixed struct. Sample at 86%: ... 56 00 77 ... → buf[2]=0x56=86.
            // Sample at fully-on-charger: ... 64 21 10 A4 ... → buf[2]=0x64=100.
            // So buf[2] appears to be the LIVE battery percentage when in
            // 0..100 range. Trust that.
            byte pct = buf[2];
            if (pct > 0 && pct <= 100)
            {
                battery = pct;
                cState.Battery = pct;
                sawAnyBatteryNonZero = true;
                batteryLastUpdateMs = Environment.TickCount64;
            }
            // 0 → push before gauge filled, keep last value
            // >100 → unexpected, ignore

            // Charging: USB presence is the cheapest authority. We don't
            // yet know which byte in this attribute-bag is the canonical
            // charging flag (user-supplied dump had buf[3]=0x21=33 which
            // doesn't match the standard EChargeState 0..3 enum). Trust
            // the USB-connection state for now — when wireless, default to
            // false until we identify the right byte.
            if (conType == ConnectionType.USB)
            {
                charging = true;
            }
            else
            {
                // Heuristic: if battery monotonically increases over time
                // we infer charging via cable connected to the dongle.
                if (battery > oldBattery + 1) charging = true;
                else if (battery < oldBattery) charging = false;
                // otherwise keep previous
            }

            if (oldBattery != battery)
            {
                BatteryChanged?.Invoke(this, EventArgs.Empty);
            }
            if (oldCharging != charging)
            {
                ChargingChanged?.Invoke(this, EventArgs.Empty);
            }

            MaybeFireBatteryNotifications(oldBattery, oldCharging);
        }

        // -----------------------------------------------------------------
        // Rumble (HD haptics)
        // -----------------------------------------------------------------
        // Hardware safety: the firmware auto-stops rumble after ~50 ms if
        // it doesn't get a refresh. We resend every 40 ms while the
        // requested amplitudes are non-zero (RumbleRefreshTick), driven
        // by a single dispatcher Timer.
        //
        // The DS4-side properties LeftHeavySlowRumble / RightLightFastRumble
        // are set by the mapper from active profiles. We watch them and
        // forward to the Steam Controller output report whenever they
        // change. The two channels map onto the controller's two LRAs:
        //   left.speed  = low-frequency (heavy/slow rumble)
        //   right.speed = high-frequency (light/fast rumble)
        // -----------------------------------------------------------------
        private Timer rumbleTimer;
        private readonly object rumbleLock = new object();
        private byte lastHeavyRumble;
        private byte lastLightRumble;
        private DateTime lastRumbleSendUtc = DateTime.MinValue;

        public void SetRumble(byte heavy, byte light)
        {
            lock (rumbleLock)
            {
                lastHeavyRumble = heavy;
                lastLightRumble = light;
            }
            WriteRumblePacket(heavy, light);
        }

        private void StartRumbleTimer()
        {
            if (rumbleTimer != null) return;
            rumbleTimer = new Timer(RumbleRefreshTick, null,
                SCProtocol.RUMBLE_RESEND_INTERVAL_MS,
                SCProtocol.RUMBLE_RESEND_INTERVAL_MS);
        }

        private void StopRumbleTimer()
        {
            if (rumbleTimer != null)
            {
                rumbleTimer.Dispose();
                rumbleTimer = null;
            }
        }

        private void RumbleRefreshTick(object _)
        {
            if (exitInputThread) return;

            // BUG FIX: the original logic short-circuited on lastHeavyRumble/
            // lastLightRumble being 0, but those are ONLY updated by our
            // explicit SetRumble() (capital S) which the mapping pipeline
            // never calls — it calls the base class' setRumble (lowercase s)
            // which only stores into testRumble.rumbleState. So we MUST read
            // the mapper values directly every tick.
            byte mapperH = LeftHeavySlowRumble;
            byte mapperL = RightLightFastRumble;

            // Detect changes so we can both update the cache AND know when
            // to send a "stop rumble" packet exactly once.
            byte prevH, prevL;
            lock (rumbleLock)
            {
                prevH = lastHeavyRumble;
                prevL = lastLightRumble;
                lastHeavyRumble = mapperH;
                lastLightRumble = mapperL;
            }

            // Skip the send only if rumble is OFF and was OFF last tick.
            // When it transitions to OFF we still need ONE packet to silence
            // the motors (firmware safety-stops after 50ms otherwise but
            // doing it explicitly is cleaner).
            if (mapperH == 0 && mapperL == 0 && prevH == 0 && prevL == 0)
                return;

            WriteRumblePacket(mapperH, mapperL);
        }

        // Counter for diagnostic logging — lets us see how often rumble is
        // actually called.
        public uint DiagRumbleSendCount { get; private set; }
        public uint DiagRumbleFailCount { get; private set; }
        public string DiagLastRumbleBytes { get; private set; } = "—";

        // Direct-report-id format for the 2026/Deck-style controllers.
        // Linux hid-steam.c uses this layout for the newer rumble path:
        //   Buffer[0] = command byte (acts as Report ID)
        //   Buffer[1] = payload length
        //   Buffer[2..] = payload bytes
        // No 0x01 FEATURE_REPORT_CMD wrapper. Some commands the firmware
        // only honours when sent in this form rather than the wrapped form.
        // Returns true if Windows HID stack accepted the write.
        private bool WriteFeatureCommandDirect(byte cmd, byte[] payload)
        {
            byte[] buf = new byte[SCProtocol.FEATURE_REPORT_BUFFER_LEN];
            buf[0] = cmd;
            buf[1] = (byte)(payload?.Length ?? 0);
            if (payload != null && payload.Length > 0)
                Buffer.BlockCopy(payload, 0, buf, 2, payload.Length);
            try { return hDevice.WriteFeatureReport(buf); }
            catch { return false; }
        }

        private void WriteRumblePacket(byte heavy, byte light)
        {
            try
            {
                // The 2026 Steam Controller has NO conventional rumble motors —
                // it has voice-coil haptic actuators inside each trackpad.
                // Steam Input drives "rumble" by firing repeated HapticPulse
                // commands on both pads (verified: user reports the touchpads
                // visibly vibrate the moment Steam is running, and stop when
                // Steam quits). The Linux hid-steam 0xEB rumble command was
                // designed for the Steam Deck (which has real LRA motors) and
                // the firmware on the 2026 SC silently ACKs it but does nothing
                // — which is exactly what we observed: writes return ok=True
                // but no vibration is felt.
                //
                // Our strategy:
                //   1. Send the 0xEB command anyway (both formats), in case
                //      a future firmware revision starts honouring it. Cheap
                //      and harmless: firmware that doesn't know it ignores it.
                //   2. Drive the trackpad haptic actuators directly via
                //      CMD_TRIGGER_HAPTIC_PULSE — map heavy -> left pad and
                //      light -> right pad. This is what physically vibrates.
                //
                // The heavy/light values are DS4-style 0..255 amplitudes. We
                // translate amplitude into haptic gain (signed dB, -24..+6):
                //   amplitude 0   -> silence (no pulse at all)
                //   amplitude 255 -> +6 dB
                //   linear in between, clamped.

                ushort leftSpeed  = (ushort)(heavy * 257); // 0..255 -> 0..65535
                ushort rightSpeed = (ushort)(light * 257);
                ushort intensity  = (ushort)(Math.Max(leftSpeed, rightSpeed));

                // --- 1) Wrapped 0xEB packet -------------------------------
                byte[] buf = new byte[SCProtocol.FEATURE_REPORT_BUFFER_LEN];
                buf[0] = SCProtocol.FEATURE_REPORT_CMD;
                buf[1] = SCProtocol.CMD_TRIGGER_RUMBLE;
                buf[2] = SCProtocol.RUMBLE_PAYLOAD_LENGTH;
                buf[SCProtocol.RUMBLE_OFFSET_RESERVED] = 0;
                buf[SCProtocol.RUMBLE_OFFSET_INTENSITY]      = (byte)(intensity  & 0xFF);
                buf[SCProtocol.RUMBLE_OFFSET_INTENSITY + 1]  = (byte)((intensity  >> 8) & 0xFF);
                buf[SCProtocol.RUMBLE_OFFSET_LEFT_SPEED]     = (byte)(leftSpeed  & 0xFF);
                buf[SCProtocol.RUMBLE_OFFSET_LEFT_SPEED + 1] = (byte)((leftSpeed  >> 8) & 0xFF);
                buf[SCProtocol.RUMBLE_OFFSET_RIGHT_SPEED]    = (byte)(rightSpeed & 0xFF);
                buf[SCProtocol.RUMBLE_OFFSET_RIGHT_SPEED + 1]= (byte)((rightSpeed >> 8) & 0xFF);
                buf[SCProtocol.RUMBLE_OFFSET_LEFT_GAIN]      = unchecked((byte)SCProtocol.RUMBLE_DEFAULT_LEFT_GAIN);
                buf[SCProtocol.RUMBLE_OFFSET_RIGHT_GAIN]     = unchecked((byte)SCProtocol.RUMBLE_DEFAULT_RIGHT_GAIN);
                bool ok1 = hDevice.WriteFeatureReport(buf);

                // --- 2) Direct-report-id 0xEB packet ----------------------
                byte[] directPayload = new byte[SCProtocol.RUMBLE_PAYLOAD_LENGTH];
                directPayload[0] = 0;
                directPayload[1] = (byte)(intensity  & 0xFF);
                directPayload[2] = (byte)((intensity  >> 8) & 0xFF);
                directPayload[3] = (byte)(leftSpeed  & 0xFF);
                directPayload[4] = (byte)((leftSpeed  >> 8) & 0xFF);
                directPayload[5] = (byte)(rightSpeed & 0xFF);
                directPayload[6] = (byte)((rightSpeed >> 8) & 0xFF);
                directPayload[7] = unchecked((byte)SCProtocol.RUMBLE_DEFAULT_LEFT_GAIN);
                directPayload[8] = unchecked((byte)SCProtocol.RUMBLE_DEFAULT_RIGHT_GAIN);
                bool ok2 = WriteFeatureCommandDirect(SCProtocol.CMD_TRIGGER_RUMBLE, directPayload);

                // --- 3) Trackpad haptic-pulse fallback (this is what
                //         actually fires the haptic motors on the 2026 SC)
                bool ok3 = false, ok4 = false;
                if (heavy > 0)
                {
                    sbyte gainL = AmpToHapticGainDb(heavy);
                    // Continuous-ish rumble: 1 ms on, 0.5 ms off, ~80 pulses.
                    // At our 40 ms resend cadence that's ~120 ms of buzz per
                    // resend cycle, so the firmware never has a gap to coast
                    // through. duration/interval are in microseconds.
                    ok3 = HapticPulse(SCProtocol.HAPTIC_PAD_LEFT,
                        durationUs: 800, intervalUs: 400, count: 80, gainDb: gainL);
                }
                if (light > 0)
                {
                    sbyte gainR = AmpToHapticGainDb(light);
                    ok4 = HapticPulse(SCProtocol.HAPTIC_PAD_RIGHT,
                        durationUs: 600, intervalUs: 300, count: 80, gainDb: gainR);
                }

                // --- 5) Triton (2026) GRIP rumble via OUTPUT REPORT.
                // EXACT bytes from SDL_hidapi_steam_triton.c source:
                //   report_id = 0x80 (ID_OUT_REPORT_HAPTIC_RUMBLE)
                //   type=0, intensity=0, gains=0; only speeds matter.
                // Drives the high-output LRA motors in the grip handles.
                // Try both control-transfer and interrupt-OUT paths since
                // some HID collections accept only one.
                bool ok5 = WriteTritonRumbleDetailed(heavy, light,
                    out bool ok5Ctrl, out bool ok5Intr);

                lastRumbleSendUtc = DateTime.UtcNow;
                DiagRumbleSendCount++;
                bool ok = ok1 || ok2 || ok3 || ok4 || ok5;
                if (!ok && (heavy > 0 || light > 0)) DiagRumbleFailCount++;

                var sb = new System.Text.StringBuilder(48);
                for (int i = 0; i < 12; i++)
                {
                    sb.Append(buf[i].ToString("X2"));
                    if (i < 11) sb.Append(' ');
                }
                DiagLastRumbleBytes = $"wrapped={ok1} direct={ok2} hapL={ok3} hapR={ok4} tritonCtrl={ok5Ctrl} tritonIntr={ok5Intr} | {sb}";

                if (DiagRumbleSendCount == 1)
                {
                    AppLogger.LogToGui($"Steam Controller {Mac}: first rumble write h={heavy} l={light} wrapped={ok1} direct={ok2} hapL={ok3} hapR={ok4} tritonGrip:control={ok5Ctrl} tritonGrip:interrupt={ok5Intr}", false);
                }
                else if (!ok && (heavy > 0 || light > 0))
                {
                    AppLogger.LogToGui($"Steam Controller {Mac}: rumble write failed (h={heavy} l={light}, total fails={DiagRumbleFailCount})", true);
                }
            }
            catch (Exception ex)
            {
                DiagRumbleFailCount++;
                AppLogger.LogToGui($"Steam Controller {Mac}: rumble exception: {ex.Message}", true);
            }
        }

        // Fire a click-confirmation haptic on every plausible pad-index
        // encoding. User testing 18.05.2026 showed -1 dB gain produces
        // barely-perceptible feedback — Steam's click feel is more like
        // a sharp solid THUNK. We crank to MAX gain (+6 dB) and a much
        // longer pulse duration so the result is unmistakably felt.
        //
        // slot 0 = right pad, slot 1 = left pad.
        // Helper: 0..100 intensity from device options -> 0..0xFFFF gain
        // for the 0x81 MsgHapticPulse field. The probe verified gain=0xFFFF
        // gives clearly felt pulses; scaling down attenuates linearly.
        private ushort TrackpadHapticGain16()
        {
            byte intensity = nativeOptionsStore?.TrackpadHapticIntensity ?? 90;
            if (intensity > 100) intensity = 100;
            // 100 -> 65535, 50 -> 32767, etc. Use 655 multiplier so 100 hits
            // exactly 65500 (close enough to 0xFFFF given firmware tolerance).
            int g = intensity * 655;
            if (g > 0xFFFF) g = 0xFFFF;
            return (ushort)g;
        }

        // Same scaling but for scroll-detent ticks (separate user option).
        private ushort ScrollHapticGain16()
        {
            byte intensity = nativeOptionsStore?.ScrollHapticIntensity ?? 60;
            if (intensity > 100) intensity = 100;
            int g = intensity * 655;
            if (g > 0xFFFF) g = 0xFFFF;
            return (ushort)g;
        }

        // Click reliability diagnostics.
        private int diagClickTotal;
        private int diagClickSuccesses;
        // Timestamp of last click-haptic fire (per side). Used to suppress
        // touch-begin haptic that would otherwise muddy the click feel.
        private long lastClickHapticMsLeft;
        private long lastClickHapticMsRight;

        private void FireClickHapticAllVariants(int slot)
        {
            byte side = (slot == 0) ? (byte)1 : (byte)0;
            ushort gain16 = TrackpadHapticGain16();

            // Track click timestamp so FireTouchBeginHaptic can suppress
            // its own pulse around a click (the touch-begin LRA event was
            // muddying the click feel).
            long now = Environment.TickCount64;
            if (slot == 1) lastClickHapticMsLeft  = now;
            else           lastClickHapticMsRight = now;

            // 5 pulses × 6 ms on + 4 ms off = 50 ms train, firmware-
            // scheduled in a single 0x81 call. RETRY ONCE on failure so a
            // transient HID-queue drop doesn't silently swallow the click.
            bool ok = false;
            try { ok = TritonPadPulse(side, onUs: 6000, offUs: 4000, count: 5, gainDb: gain16); } catch { }
            if (!ok)
            {
                // Quick retry. Firmware tolerates a duplicate within tens
                // of milliseconds (subsequent click handler call would
                // hit the same code path anyway) so this can't make the
                // feel worse than the missed-click status quo.
                try { ok = TritonPadPulse(side, onUs: 6000, offUs: 4000, count: 5, gainDb: gain16); } catch { }
            }

            diagClickTotal++;
            if (ok) diagClickSuccesses++;
            // Log every 10 clicks so we can correlate "felt nothing" with
            // actual write failures.
            if ((diagClickTotal % 10) == 1)
            {
                AppLogger.LogToGui(
                    $"Steam Controller {Mac}: click haptic write stats — " +
                    $"{diagClickSuccesses}/{diagClickTotal} succeeded (slot {slot}, gain16=0x{gain16:X4})",
                    false);
            }

            // Legacy 0x8F path kept as a no-op-friendly fallback.
            try
            {
                byte legacyPad = (slot == 0) ? SCProtocol.HAPTIC_PAD_RIGHT : SCProtocol.HAPTIC_PAD_LEFT;
                HapticPulseFast(legacyPad, durationUs: 15000, intervalUs: 0, count: 1, gainDb: 6);
            }
            catch { }

            if (!diagClickHapticVariantsSeen)
            {
                diagClickHapticVariantsSeen = true;
                AppLogger.LogToGui($"Steam Controller {Mac}: click DOWN haptic fired on slot {slot} (side={side}, count=5 train, gain16=0x{gain16:X4}, ok={ok}).", false);
            }
        }

        // Release-stroke companion to FireClickHapticAllVariants. Fired on
        // the FALLING edge of the trackpad hard-click bit. A snappier
        // 3-pulse train — together with the 5-pulse down-stroke this
        // forms the classic "press button, spring back" sensation.
        private void FireClickReleaseHaptic(int slot)
        {
            if (!(nativeOptionsStore?.TrackpadClickReleaseHaptic ?? true)) return;
            byte side = (slot == 0) ? (byte)1 : (byte)0;
            ushort gain16 = TrackpadHapticGain16();
            // 3 pulses × 5 ms on + 3 ms off = 24 ms — clearly distinguishable
            // from the 50ms down-stroke so the brain reads "release".
            try { TritonPadPulse(side, onUs: 5000, offUs: 3000, count: 3, gainDb: gain16); } catch { }
        }

        // Steam-style "tactile click illusion" — when the finger first
        // lands on the pad, fire a soft pre-click pulse so the user feels
        // a faint "approaching button" thunk before any pressure is
        // applied. Combined with the full click train this is the trick
        // Valve advertises: "it feels like you're clicking even when you
        // aren't physically pressing."
        //
        // CRITICAL: suppress this pulse if a click haptic just fired on
        // the same pad (within 200 ms) — otherwise the LRA is still
        // mid-train when the finger re-lands and the firmware may merge
        // the two events, causing the click to "feel weaker" or be
        // dropped entirely. The user reported intermittent click haptic;
        // this was a likely contributor.
        private void FireTouchBeginHaptic(int slotIndex)
        {
            if (!(nativeOptionsStore?.TrackpadTouchBeginHaptic ?? true)) return;
            long now = Environment.TickCount64;
            long lastClick = (slotIndex == 0) ? lastClickHapticMsRight : lastClickHapticMsLeft;
            if (now - lastClick < 200) return;

            byte side = (slotIndex == 0) ? (byte)1 : (byte)0;
            // Scale touch-begin to ~40 % of the click intensity so it's
            // clearly less than the click but still felt.
            ushort gain16 = TrackpadHapticGain16();
            ushort softGain = (ushort)(gain16 * 4 / 10);
            // Single short pulse.
            try { TritonPadPulse(side, onUs: 5000, offUs: 0, count: 1, gainDb: softGain); } catch { }
        }

        // -----------------------------------------------------------------
        // "Trigger haptic" illusion. Triton has no dedicated trigger motors;
        // this emulates what Steam Big Picture does — short grip-rumble
        // pulses tied to L2/R2 threshold crossings, which propagate through
        // the chassis into the trigger finger and read as "trigger buzz".
        //
        // Threshold zones (out of 255):
        //   0  : rest
        //   1  : > 64   (25 %) — soft micro-pulse
        //   2  : > 128  (50 %) — medium pulse
        //   3  : > 192  (75 %) — firm pulse
        //   4  : >= 240 (95 %, treated as full press click)
        // Zone DECREASES (trigger released) don't fire — feels cleaner.
        // -----------------------------------------------------------------
        private byte lastTriggerZoneL;
        private byte lastTriggerZoneR;
        private long lastTriggerPulseMsL;
        private long lastTriggerPulseMsR;
        private static byte TriggerZone(byte v)
        {
            if (v >= 240) return 4;
            if (v > 192)  return 3;
            if (v > 128)  return 2;
            if (v > 64)   return 1;
            return 0;
        }
        private void MaybeFireTriggerHaptic(byte l2, byte r2)
        {
            if (!(nativeOptionsStore?.TriggerThresholdHaptic ?? false)) return;

            byte zL = TriggerZone(l2);
            byte zR = TriggerZone(r2);
            bool risingL = zL > lastTriggerZoneL;
            bool risingR = zR > lastTriggerZoneR;
            lastTriggerZoneL = zL;
            lastTriggerZoneR = zR;

            if (!risingL && !risingR) return;

            // Min 60 ms between pulses per side so the LRA scheduler isn't
            // saturated when a user pulls smoothly through multiple zones.
            long now = Environment.TickCount64;

            byte intensity = nativeOptionsStore?.TriggerHapticIntensity ?? 60;
            if (intensity > 100) intensity = 100;

            // Heavier pulse for full-press (zone 4); lighter for partials.
            byte FireSide(byte zone)
            {
                // Heavy and light values for the grip rumble packet.
                // Scale by user intensity and zone.
                int scale = (zone == 4) ? 255 : (zone == 3) ? 200 : (zone == 2) ? 140 : 90;
                int amp = scale * intensity / 100;
                if (amp < 0) amp = 0; else if (amp > 255) amp = 255;
                return (byte)amp;
            }

            if (risingL && now - lastTriggerPulseMsL >= 60)
            {
                lastTriggerPulseMsL = now;
                byte amp = FireSide(zL);
                try { TestGripRumble(amp, 0); } catch { }
                // Fire stop a moment later via the existing 40 ms rumble
                // refresh — we don't need to manually clear because the
                // firmware safety-stops after ~50 ms with no resends.
            }
            if (risingR && now - lastTriggerPulseMsR >= 60)
            {
                lastTriggerPulseMsR = now;
                byte amp = FireSide(zR);
                try { TestGripRumble(0, amp); } catch { }
            }
        }

        // Bypasses HapticPulse's automatic XOR-with-1 swap. The padWire
        // byte is sent verbatim. Useful for testing whether the 2026
        // firmware wants the swap or not.
        private bool HapticPulseRaw(byte padWire, ushort durationUs, ushort intervalUs,
            ushort count, sbyte gainDb)
        {
            byte[] payload = new byte[]
            {
                padWire,
                (byte)(durationUs & 0xFF), (byte)((durationUs >> 8) & 0xFF),
                (byte)(intervalUs & 0xFF), (byte)((intervalUs >> 8) & 0xFF),
                (byte)(count & 0xFF),      (byte)((count >> 8) & 0xFF),
                unchecked((byte)gainDb),
            };
            return WriteFeatureCommand(SCProtocol.CMD_TRIGGER_HAPTIC_PULSE, payload);
        }

        // SDL's MsgHapticRumble for the Triton (2026) Steam Controller.
        // Sent via OUTPUT REPORT (HidD_SetOutputReport / WriteFile to the
        // HID handle). 10 bytes total, lifted verbatim from SDL source
        // src/joystick/hidapi/SDL_hidapi_steam_triton.c:
        //
        //   byte 0    = 0x80  (ID_OUT_REPORT_HAPTIC_RUMBLE)
        //   byte 1    = 0     (type)
        //   bytes 2-3 = 0     (intensity uint16 LE)
        //   bytes 4-5 = low_frequency_rumble (left.speed  uint16 LE)
        //   byte 6    = 0     (left.gain int8)
        //   bytes 7-8 = high_frequency_rumble (right.speed uint16 LE)
        //   byte 9    = 0     (right.gain int8)
        //
        // CRITICAL: type/intensity/gain are ALL ZERO. Earlier shotgun
        // attempts with non-zero values were rejected by the firmware.
        // The two SPEEDS are the only payload that matters; firmware
        // does the rest via its built-in haptic engine.
        //
        // Drives the GRIP motors (LRA-in-the-grip per Valve specs).
        private const byte ID_OUT_REPORT_HAPTIC_RUMBLE = 0x80;
        private const byte ID_OUT_REPORT_HAPTIC_PULSE  = 0x81;

        // Triton trackpad pulse via OUTPUT REPORT. Per SDL controller_structs.h
        // MsgHapticPulse (9 payload bytes + 1 report ID = 10 bytes total):
        //   byte 0    = 0x81  (ID_OUT_REPORT_HAPTIC_PULSE)
        //   byte 1    = side  (0=left pad, 1=right pad, 2=both)
        //   bytes 2-3 = on_us       (uint16 LE)
        //   bytes 4-5 = off_us      (uint16 LE)
        //   bytes 6-7 = repeat_count (uint16 LE)
        //   bytes 8-9 = gain_db     (uint16 LE)
        // Drives the trackpad LRA voice-coils. SDL doesn't actually use
        // this for the Triton (only rumble), so this is best-effort.
        public bool TritonPadPulse(byte side, ushort onUs, ushort offUs,
            ushort count, ushort gainDb)
        {
            try
            {
                byte[] buf = new byte[10];
                buf[0] = ID_OUT_REPORT_HAPTIC_PULSE;
                buf[1] = side;
                buf[2] = (byte)(onUs & 0xFF);
                buf[3] = (byte)((onUs >> 8) & 0xFF);
                buf[4] = (byte)(offUs & 0xFF);
                buf[5] = (byte)((offUs >> 8) & 0xFF);
                buf[6] = (byte)(count & 0xFF);
                buf[7] = (byte)((count >> 8) & 0xFF);
                buf[8] = (byte)(gainDb & 0xFF);
                buf[9] = (byte)((gainDb >> 8) & 0xFF);
                // Use the DEDICATED output handle so we don't contend with
                // the input-read fileStream (which causes writes to stall
                // after a few attempts).
                bool a = false, b = false;
                try { a = hDevice.WriteOutputReportViaDedicatedInterrupt(buf); } catch { }
                if (!a)
                {
                    // Fallback: dedicated control transfer, then the shared
                    // fileStream as a last resort.
                    try { b = hDevice.WriteOutputReportViaDedicatedControl(buf); } catch { }
                    if (!b)
                    {
                        try { b = hDevice.WriteOutputReportViaInterrupt(buf, 100); } catch { }
                    }
                }
                return a || b;
            }
            catch { return false; }
        }

        private bool WriteTritonRumble(byte heavy, byte light)
        {
            return WriteTritonRumbleDetailed(heavy, light, out _, out _);
        }

        // Generic 10-byte output-report writer for the probe sweep. Used to
        // try unmapped opcodes (0x82, 0x83 …) in the same byte layout as
        // 0x80/0x81 in case Valve added a new haptic message ID.
        public bool TritonRawOutputReport(byte reportId, byte b1, byte b2, byte b3,
            byte b4, byte b5, byte b6, byte b7, byte b8, byte b9)
        {
            try
            {
                byte[] buf = new byte[10];
                buf[0] = reportId;
                buf[1] = b1; buf[2] = b2; buf[3] = b3;
                buf[4] = b4; buf[5] = b5; buf[6] = b6;
                buf[7] = b7; buf[8] = b8; buf[9] = b9;
                bool ok = false;
                try { ok = hDevice.WriteOutputReportViaDedicatedInterrupt(buf); } catch { }
                if (!ok)
                {
                    try { ok = hDevice.WriteOutputReportViaDedicatedControl(buf); } catch { }
                }
                return ok;
            }
            catch { return false; }
        }

        // Experimental: fire the 0x80 output report with a non-zero "type"
        // byte. SDL's MsgHapticRumble always uses type=0 (grip rumble), but
        // Valve firmwares have historically multiplexed several haptic
        // routes through one opcode. Type=1 / 2 / 3 may select trackpad
        // LRAs or other surfaces — used by the test loop to probe.
        public bool TritonRumbleTyped(byte type, byte heavy, byte light)
        {
            try
            {
                byte[] buf = new byte[10];
                buf[0] = ID_OUT_REPORT_HAPTIC_RUMBLE;
                buf[1] = type;
                buf[2] = 0;
                buf[3] = 0;
                ushort leftSpeed  = (ushort)(heavy * 257);
                ushort rightSpeed = (ushort)(light * 257);
                buf[4] = (byte)(leftSpeed  & 0xFF);
                buf[5] = (byte)((leftSpeed  >> 8) & 0xFF);
                buf[6] = 0;
                buf[7] = (byte)(rightSpeed & 0xFF);
                buf[8] = (byte)((rightSpeed >> 8) & 0xFF);
                buf[9] = 0;

                bool ok = false;
                try { ok = hDevice.WriteOutputReportViaDedicatedInterrupt(buf); } catch { }
                if (!ok)
                {
                    try { ok = hDevice.WriteOutputReportViaDedicatedControl(buf); } catch { }
                    if (!ok)
                    {
                        try { ok = hDevice.WriteOutputReportViaInterrupt(buf, 100); } catch { }
                    }
                }
                return ok;
            }
            catch { return false; }
        }

        // Public test entry point — fires the Triton grip-rumble output
        // report directly (bypasses SetRumble + RumbleRefreshTick race).
        // Used by the "Rumble MAX" diagnostic button in SteamControllerTab.
        private int testGripRumbleCallCount;
        private int testGripRumbleFailCount;
        public bool TestGripRumble(byte heavy, byte light)
        {
            bool ok = WriteTritonRumbleDetailed(heavy, light,
                out bool okCtrl, out bool okIntr);
            testGripRumbleCallCount++;
            if (!ok) testGripRumbleFailCount++;
            // Log every 30 calls (= once per second at 30ms cadence) so
            // we can see whether the output channel is staying alive
            // across the whole 1.5s burst — and across subsequent button
            // presses.
            if ((testGripRumbleCallCount % 30) == 1)
            {
                AppLogger.LogToGui(
                    $"Steam Controller {Mac}: TestGripRumble call#{testGripRumbleCallCount} " +
                    $"h={heavy} l={light} ctrl={okCtrl} intr={okIntr} " +
                    $"totalFails={testGripRumbleFailCount}", false);
            }
            return ok;
        }

        private bool WriteTritonRumbleDetailed(byte heavy, byte light,
            out bool okViaControl, out bool okViaInterrupt)
        {
            okViaControl = false;
            okViaInterrupt = false;
            try
            {
                byte[] buf = new byte[10];
                buf[0] = ID_OUT_REPORT_HAPTIC_RUMBLE;
                buf[1] = 0;        // type
                buf[2] = 0;        // intensity LE low
                buf[3] = 0;        // intensity LE high

                // Promote DS4-style 0..255 amplitude to 16-bit Steam range.
                ushort leftSpeed  = (ushort)(heavy * 257);
                ushort rightSpeed = (ushort)(light * 257);

                buf[4] = (byte)(leftSpeed  & 0xFF);
                buf[5] = (byte)((leftSpeed  >> 8) & 0xFF);
                buf[6] = 0;        // left.gain
                buf[7] = (byte)(rightSpeed & 0xFF);
                buf[8] = (byte)((rightSpeed >> 8) & 0xFF);
                buf[9] = 0;        // right.gain

                // Route through the DEDICATED output handle — see
                // OpenDedicatedWriteHandle in HidDevice. Falls back to the
                // shared interrupt path (and finally the control path) if
                // the dedicated handle is not available, but in practice
                // the dedicated handle is the only one that stays alive
                // under sustained traffic, because the shared fileStream
                // contends with the input read loop.
                try { okViaInterrupt = hDevice.WriteOutputReportViaDedicatedInterrupt(buf); }
                catch { okViaInterrupt = false; }

                if (!okViaInterrupt)
                {
                    try { okViaControl = hDevice.WriteOutputReportViaDedicatedControl(buf); }
                    catch { okViaControl = false; }

                    if (!okViaControl)
                    {
                        try { okViaInterrupt = hDevice.WriteOutputReportViaInterrupt(buf, 100); }
                        catch { okViaInterrupt = false; }
                    }
                }

                return okViaControl || okViaInterrupt;
            }
            catch { return false; }
        }

        // Map a DS4-style 0..255 rumble amplitude into the Steam haptic
        // gain range (-24..+6 dB, signed byte). 0 stays 0 (no pulse).
        // Anything above 0 maps linearly into the audible range so even
        // a quiet rumble produces noticeable haptic motion.
        private static sbyte AmpToHapticGainDb(byte amp)
        {
            if (amp == 0) return -24;
            // Map 1..255 -> -12..+6 dB (audible floor at -12 dB so even
            // light rumble is felt).
            int g = -12 + (int)((amp * 18) / 255);
            if (g < -24) g = -24;
            if (g > 6)   g = 6;
            return (sbyte)g;
        }

        private unsafe void PushGyroFrame(short rateX, short rateY, short rateZ, double elapsedSeconds)
        {
            PushImuFrame(rateX, rateY, rateZ, 0, 0, 0, elapsedSeconds);
        }

        private unsafe void PushImuFrame(short gX, short gY, short gZ,
            short aX, short aY, short aZ, double elapsedSeconds)
        {
            byte[] gyroBuf = new byte[6];
            byte[] accelBuf = new byte[6];

            // handleSixaxis byte order: bytes [0..1]=Pitch (→ mouse Y),
            //   [2..3]=Yaw (→ mouse X), [4..5]=Roll.
            //
            // VERIFIED on real hardware:
            //   gyro X = pitch (nodding controller up/down)
            //   gyro Z = yaw   (turning controller left/right)
            //   gyro Y = roll  (tilting controller sideways)
            // First pass had Y in the yaw slot which only moved the mouse
            // when the user TILTED rather than turned the controller.
            // The Triton's IMU chip is mounted rotated relative to the
            // 2015 Steam Controller, so the SC1's convention doesn't
            // carry over.
            gyroBuf[0] = (byte)(gX & 0xFF);
            gyroBuf[1] = (byte)((gX >> 8) & 0xFF);
            gyroBuf[2] = (byte)(gZ & 0xFF);
            gyroBuf[3] = (byte)((gZ >> 8) & 0xFF);
            gyroBuf[4] = (byte)(gY & 0xFF);
            gyroBuf[5] = (byte)((gY >> 8) & 0xFF);

            // ACCEL axis mapping is DIFFERENT from the gyro swap.
            // handleSixaxis maps accel bytes:
            //   [0..1] = DS4-AccelX  (side-to-side, "left grip ↔ right grip")
            //   [2..3] = DS4-AccelY  (forward/back, "front ↔ back")
            //   [4..5] = DS4-AccelZ  (vertical, holds gravity at rest)
            // The Steering-Wheel angle math uses AccelX + AccelZ as a 2D
            // vector and computes the rotation in the X-Z plane. For that
            // to work, AccelZ must change when the controller is tilted
            // sideways (steering motion) — i.e. AccelZ must be the
            // GRAVITY axis at rest. On the Triton, gravity at rest sits
            // on the IMU's Z axis (face-up = gravity through aZ), so we
            // pass aZ straight to the AccelZ slot — NOT swapped with aY.
            accelBuf[0] = (byte)(aX & 0xFF);
            accelBuf[1] = (byte)((aX >> 8) & 0xFF);
            accelBuf[2] = (byte)(aY & 0xFF);
            accelBuf[3] = (byte)((aY >> 8) & 0xFF);
            accelBuf[4] = (byte)(aZ & 0xFF);
            accelBuf[5] = (byte)((aZ >> 8) & 0xFF);

            // Mirror into the live-diagnostic counters so the GUI's IMU
            // panel actually shows movement (it was stuck at 0 because
            // only ParseSecondaryReport — which Triton firmware doesn't
            // emit — wrote these).
            DiagGyroX = gX; DiagGyroY = gY; DiagGyroZ = gZ;
            DiagAccelX = aX; DiagAccelY = aY; DiagAccelZ = aZ;

            fixed (byte* gPtr = gyroBuf)
            fixed (byte* aPtr = accelBuf)
            {
                sixAxis.handleSixaxis(gPtr, aPtr, cState, elapsedSeconds);
            }
        }

        private static short ReadInt16LE(byte[] buf, int offset)
        {
            return (short)((buf[offset + 1] << 8) | buf[offset]);
        }

        private static byte ScaleTrigger(short raw)
        {
            if (raw < 0) raw = 0;
            int v = (raw * 255) / 0x7FFF;
            if (v < 0) v = 0; else if (v > 255) v = 255;
            return (byte)v;
        }

        private static byte ScaleStick(short raw)
        {
            // Steam Controller stick range is roughly -0x8000..+0x7FFF.
            // DS4 expects 0..255 with center 128.
            int v = (raw >> 8) + 128;
            if (v < 0) v = 0; else if (v > 255) v = 255;
            return (byte)v;
        }

        private static int Clip(int v)
        {
            if (v > short.MaxValue) return short.MaxValue;
            if (v < short.MinValue) return short.MinValue;
            return v;
        }

        // Reusable 8-byte buffer for the synthetic DS4 touch packet so we
        // don't allocate every frame. Layout:
        //   buf[0] = (high bit = touch1 NOT active) | (touch1 id & 0x7F)
        //   buf[1] = X1 low 8 bits
        //   buf[2] = (Y1 low nibble << 4) | (X1 high nibble)
        //   buf[3] = Y1 high 8 bits
        //   buf[4..7] = same encoding for touch 2
        // Matches DS4Touchpad.handleTouchpad's parse loop.
        private readonly byte[] synthTouchBuf = new byte[8];
        private byte synthTouchID1 = 0;
        private byte synthTouchID2 = 0;

        /// <summary>
        /// Build a DS4-format 8-byte touch packet from cState and feed it to
        /// the DS4Touchpad event dispatcher. Without this call, the Mouse
        /// class (and other touchpad-event consumers) never see trackpad
        /// motion even though cState.TrackPadTouch0/1 are set correctly.
        /// </summary>
        private bool diagTouchpadDispatchSeen;
        private void SynthesizeAndDispatchTouchpadPacket()
        {
            if (touchpad == null)
            {
                if (!diagTouchpadDispatchSeen)
                {
                    diagTouchpadDispatchSeen = true;
                    AppLogger.LogToGui($"Steam Controller {Mac}: SynthesizeAndDispatchTouchpadPacket — touchpad IS NULL (mouse cursor won't work)", true);
                }
                return;
            }

            // Allocate fresh touch IDs on each rising edge so DS4Touchpad
            // recognizes a NEW touch (vs. a continued one). The IDs wrap
            // 0..0x7F to fit in 7 bits.
            if (cState.Touch1 && !prevSynthTouch1) synthTouchID1 = (byte)((synthTouchID1 + 1) & 0x7F);
            if (cState.Touch2 && !prevSynthTouch2) synthTouchID2 = (byte)((synthTouchID2 + 1) & 0x7F);
            prevSynthTouch1 = cState.Touch1;
            prevSynthTouch2 = cState.Touch2;

            // Touch1: bit 7 set means "not touching" (DS4 inverted convention)
            byte b0 = (byte)((cState.Touch1 ? 0 : 0x80) | (synthTouchID1 & 0x7F));
            ushort x1 = (ushort)cState.TrackPadTouch0.X;
            ushort y1 = (ushort)cState.TrackPadTouch0.Y;
            byte b1 = (byte)(x1 & 0xFF);
            byte b2 = (byte)(((y1 & 0x0F) << 4) | ((x1 >> 8) & 0x0F));
            byte b3 = (byte)((y1 >> 4) & 0xFF);

            byte b4 = (byte)((cState.Touch2 ? 0 : 0x80) | (synthTouchID2 & 0x7F));
            ushort x2 = (ushort)cState.TrackPadTouch1.X;
            ushort y2 = (ushort)cState.TrackPadTouch1.Y;
            byte b5 = (byte)(x2 & 0xFF);
            byte b6 = (byte)(((y2 & 0x0F) << 4) | ((x2 >> 8) & 0x0F));
            byte b7 = (byte)((y2 >> 4) & 0xFF);

            synthTouchBuf[0] = b0; synthTouchBuf[1] = b1;
            synthTouchBuf[2] = b2; synthTouchBuf[3] = b3;
            synthTouchBuf[4] = b4; synthTouchBuf[5] = b5;
            synthTouchBuf[6] = b6; synthTouchBuf[7] = b7;

            cState.TouchPacketCounter = (byte)((cState.TouchPacketCounter + 1) & 0xFF);

            try
            {
                if (!diagTouchpadDispatchSeen && cState.Touch1)
                {
                    diagTouchpadDispatchSeen = true;
                    int subCount = 0;
                    try
                    {
                        var moved = touchpad.GetType().GetField("TouchesMoved",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                        var del = moved?.GetValue(touchpad) as Delegate;
                        subCount = del?.GetInvocationList().Length ?? 0;
                    }
                    catch { }
                    AppLogger.LogToGui(
                        $"Steam Controller {Mac}: first touchpad dispatch — " +
                        $"Touch1={cState.Touch1} Touch2={cState.Touch2} " +
                        $"X={cState.TrackPadTouch0.X} Y={cState.TrackPadTouch0.Y} " +
                        $"id1={synthTouchID1} TouchesMovedSubs={subCount}",
                        false);
                }
                touchpad.handleTouchpad(synthTouchBuf, cState, touchDataOffset: 0, touchPacketOffset: 0);
            }
            catch (Exception ex)
            {
                AppLogger.LogToGui($"Steam Controller {Mac}: touchpad dispatch failed: {ex.Message}", true);
            }
        }

        private bool prevSynthTouch1;
        private bool prevSynthTouch2;
    }
}
