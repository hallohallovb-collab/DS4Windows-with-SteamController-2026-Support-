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

namespace DS4Windows.InputDevices.SteamController
{
    // -------------------------------------------------------------------------
    // Steam Controller (2026) protocol constants.
    //
    // Every name and value below maps 1:1 to the upstream reference header at
    // references/SteamController.h (mirror of
    // https://github.com/ddeverill/SteamlessController, MIT). Keep them in sync.
    // -------------------------------------------------------------------------
    public static class SCProtocol
    {
        // VID / PID
        public const ushort VALVE_VID         = 0x28DE;
        public const ushort SC2026_PID_WIRED  = 0x1302; // USB cable
        public const ushort SC2026_PID_DONGLE = 0x1304; // wireless "Puck" dongle

        // HID Usage Page for the vendor collection that carries game input.
        // The same VID/PID also expose KB / Mouse interfaces — those must be
        // ignored and only the 0xFF00 interface opened.
        public const ushort VENDOR_USAGE_PAGE = 0xFF00;

        // Input report IDs (device -> host)
        public const byte REPORT_STATE      = 0x42; // main controller state (buttons/sticks/pads/IMU)
        // ON TRITON 2026: report 0x43 is ID_TRITON_BATTERY_STATUS — battery
        // percent + EChargeState push frame, NOT secondary IMU. The legacy
        // SC1 used 0x43 for a 14-byte gyro+accel frame, but Triton firmware
        // embeds IMU into the main 0x42 state and repurposes 0x43.
        public const byte REPORT_SECONDARY  = 0x43; // Triton: battery / charge state push
        // ON TRITON 2026: report 0x44 is a secondary INPUT state frame
        // (TritonMTUNoQuat_t-style), NOT a status/battery report as
        // legacy docs suggest. Length varies with stick motion. We ignore
        // it — the main 0x42 state report covers everything we need.
        public const byte REPORT_STATUS     = 0x44; // Triton: alternate input state (unused)
        public const byte REPORT_EXTENDED   = 0x45; // 45 bytes: extended sensor state
        public const byte REPORT_UNKNOWN_7B = 0x7B; // 12 bytes: TBD
        public const byte REPORT_UNKNOWN_79 = 0x79; // 1 byte:   TBD

        // Feature reports - command channel to the firmware.
        // Payload layout: [feature_id | cmd | payload_size | payload...]
        public const byte FEATURE_REPORT_CMD  = 0x01;
        public const byte FEATURE_REPORT_CMD2 = 0x02; // fallback

        // Command bytes — cross-referenced against the Linux hid-steam.c enum
        // (GPLv2 source; read for layout / numbering only, not copied).
        public const byte CMD_SET_DIGITAL_MAPPINGS   = 0x80;
        public const byte CMD_CLEAR_DIGITAL_MAPPINGS = 0x81; // lizard off
        public const byte CMD_GET_DIGITAL_MAPPINGS   = 0x82;
        public const byte CMD_SET_DEFAULT_MAPPINGS   = 0x85; // lizard on
        public const byte CMD_FACTORY_RESET          = 0x86;
        public const byte CMD_SET_SETTINGS           = 0x87;
        public const byte CMD_GET_SETTINGS           = 0x89;
        public const byte CMD_LOAD_DEFAULT_SETTINGS  = 0x8E;
        public const byte CMD_TURN_OFF_CONTROLLER    = 0x9F;
        public const byte CMD_CALIBRATE_GYRO         = 0xB5;
        public const byte CMD_CALIBRATE_JOYSTICK     = 0xBF;
        public const byte CMD_CALIBRATE_TRIGGERS     = 0xC0;
        public const byte CMD_RESET_IMU              = 0xCE;
        public const byte CMD_ENABLE_PAIRING         = 0xAD;

        // Setting keys (first payload byte after CMD_SET_SETTINGS).
        // Numbers match the Linux SETTING_* enum order.
        public const byte SETTING_RIGHT_TRACKPAD_MODE       = 0x07;
        public const byte SETTING_LEFT_TRACKPAD_MODE        = 0x08;
        // 2026-specific settings discovered by Frida-hooking Steam's
        // DeviceIoControl(IOCTL_HID_SET_FEATURE) calls during init.
        // Steam writes these in a specific order at every connect; the
        // semantic meaning is firmware-internal but verbatim replay works.
        public const byte SETTING_SECONDARY_HEARTBEAT       = 0x09;  // keepalive key — write 0 every 3s
        public const byte SETTING_UNK_18                    = 0x18;  // 24 — sleep / power
        public const byte SETTING_UNK_2D                    = 0x2D;  // 45 — written =100 at init
        public const byte SETTING_UNK_2E                    = 0x2E;  // 46 — written =0 (twice)
        public const byte SETTING_IMU_MODE                  = 0x30;  // 48 — gyro/orient/accel mask
        public const byte SETTING_UNK_31                    = 0x31;  // 49 — written =2 at init
        public const byte SETTING_SLEEP_INACTIVITY_TIMEOUT  = 0x32;  // 50
        public const byte SETTING_LEFT_TRACKPAD_CLICK_PRESSURE  = 0x34; // 52
        public const byte SETTING_RIGHT_TRACKPAD_CLICK_PRESSURE = 0x35; // 53
        public const byte SETTING_UNK_52                    = 0x52;  // 82 — written =3 at init
        public const byte SETTING_LEFT_BUMPER_CLICK_PRESSURE    = 0x36; // 54
        public const byte SETTING_RIGHT_BUMPER_CLICK_PRESSURE   = 0x37; // 55
        public const byte SETTING_LEFT_GRIP_CLICK_PRESSURE      = 0x38; // 56
        public const byte SETTING_RIGHT_GRIP_CLICK_PRESSURE     = 0x39; // 57
        public const byte SETTING_LEFT_GRIP2_CLICK_PRESSURE     = 0x3A; // 58
        public const byte SETTING_RIGHT_GRIP2_CLICK_PRESSURE    = 0x3B; // 59
        public const byte SETTING_STEAM_WATCHDOG_ENABLE     = 0x47;  // 71
        public const byte SETTING_HAPTIC_MASTER_GAIN_DB     = 0x4C;  // 76
        public const byte SETTING_HAPTIC_INTENSITY          = 0x4F;  // 79

        // GYRO_MODE bitmask values (Linux SETTING_GYRO_MODE_*)
        public const byte GYRO_MODE_OFF               = 0x00;
        public const byte GYRO_MODE_STEERING          = 0x01;
        public const byte GYRO_MODE_TILT              = 0x02;
        public const byte GYRO_MODE_SEND_ORIENTATION  = 0x04;
        public const byte GYRO_MODE_SEND_RAW_ACCEL    = 0x08;
        public const byte GYRO_MODE_SEND_RAW_GYRO     = 0x10;

        // Trackpad modes (Linux: TRACKPAD_ABSOLUTE_MOUSE=0 ... TRACKPAD_NONE=7)
        public const byte TRACKPAD_ABSOLUTE_MOUSE      = 0x00;
        public const byte TRACKPAD_RELATIVE_MOUSE      = 0x01;
        public const byte TRACKPAD_DPAD_FOUR_WAY_DISC  = 0x02;
        public const byte TRACKPAD_DPAD_FOUR_WAY_OVER  = 0x03;
        public const byte TRACKPAD_DPAD_EIGHT_WAY      = 0x04;
        public const byte TRACKPAD_RADIAL              = 0x05;
        public const byte TRACKPAD_ABSOLUTE_DPAD       = 0x06;
        public const byte TRACKPAD_NONE                = 0x07;

        // CMD_TRIGGER_HAPTIC_PULSE pad identifiers.
        // Note: on the wire these are XORed with 1 (legacy swap), the
        // SteamControllerDevice's HapticPulse() applies that automatically.
        public const byte HAPTIC_PAD_LEFT  = 0x00;
        public const byte HAPTIC_PAD_RIGHT = 0x01;
        public const byte HAPTIC_PAD_BOTH  = 0x02;

        // Heartbeat / feature-report robustness.
        // Match Steam EXACTLY now that we replicate its full init batch
        // (the magic settings 0x31/0x52/0x18/0x2D/0x2E lock the firmware
        // into a stable state that doesn't drift). Steam sends ONLY the
        // 0x87 0x03 0x09 0x00 0x00 keepalive every 3000ms — no periodic
        // 0x81 re-clear. Sending 0x81 too often appears to reset the
        // autonomous haptic engine which we want to keep alive.
        public const int HEARTBEAT_INTERVAL_MS      = 3000;
        public const int FEATURE_REPORT_RETRY_MAX   = 50;
        public const int FEATURE_REPORT_RETRY_DELAY_MS = 20;

        // The wire buffer the firmware writes feature reports into.
        // 65 = 1 (report id) + 64 (payload). Matches Valve HID buffer width.
        public const int FEATURE_REPORT_BUFFER_LEN = 65;

        // The wire size of an input report. 64 bytes (incl. report id at [0]).
        public const int INPUT_REPORT_BUFFER_LEN = 64;

        // ---------------------------------------------------------------------
        // Haptics / Rumble
        // ---------------------------------------------------------------------
        // Cross-checked against the Linux kernel driver
        //   drivers/hid/hid-steam.c  (GPLv2; we read it for the layout only)
        // which exposes three haptic commands:
        //
        //   CMD_TRIGGER_HAPTIC_PULSE (0x8F)   — legacy single-pad haptic pulse
        //   CMD_TRIGGER_HAPTIC_CMD   (0xEA)   — new HD-haptic effect
        //   CMD_TRIGGER_RUMBLE       (0xEB)   — dual-motor rumble (Deck / 2026)
        //
        // Rumble is sent as a *feature report* (the same channel used by the
        // lizard-mode disable). Layout for the 0xEB command:
        //
        //   buf[0] = FEATURE_REPORT_CMD (0x01)   — HID feature report id
        //   buf[1] = 0xEB                        — command id
        //   buf[2] = 9                           — payload length
        //   buf[3] = 0                           — reserved
        //   buf[4..5] = intensity   (uint16 LE)  — global gain; 0 = profile default
        //   buf[6..7] = left_speed  (uint16 LE)  — low-frequency / heavy motor
        //   buf[8..9] = right_speed (uint16 LE)  — high-frequency / light motor
        //   buf[10]   = left_gain   (signed byte, -24..+6 dB; Linux uses 2)
        //   buf[11]   = right_gain  (signed byte; Linux uses 0)
        //
        // We resend at <= 40 ms (firmware safety-stops rumble after ~50 ms).
        // ---------------------------------------------------------------------
        public const byte CMD_TRIGGER_HAPTIC_PULSE = 0x8F;
        public const byte CMD_TRIGGER_HAPTIC_CMD   = 0xEA;
        public const byte CMD_TRIGGER_RUMBLE       = 0xEB;

        public const int RUMBLE_PAYLOAD_LENGTH      = 9;
        public const int RUMBLE_OFFSET_RESERVED     = 3;
        public const int RUMBLE_OFFSET_INTENSITY    = 4;
        public const int RUMBLE_OFFSET_LEFT_SPEED   = 6;
        public const int RUMBLE_OFFSET_RIGHT_SPEED  = 8;
        public const int RUMBLE_OFFSET_LEFT_GAIN    = 10;
        public const int RUMBLE_OFFSET_RIGHT_GAIN   = 11;

        // Hardware auto-stops rumble after ~50 ms. Resend at <= 40 ms.
        public const int RUMBLE_RESEND_INTERVAL_MS  = 40;
        public const int RUMBLE_SAFETY_TIMEOUT_MS   = 50;
        public const sbyte RUMBLE_DEFAULT_LEFT_GAIN  = 2;
        public const sbyte RUMBLE_DEFAULT_RIGHT_GAIN = 0;

        // ---------------------------------------------------------------------
        // Secondary report (0x43) — live IMU (gyro + accel)
        // ---------------------------------------------------------------------
        // 14 bytes total. The SteamlessController header annotates this as
        // "gyro / secondary state" but doesn't document the byte layout.
        // Best-effort layout (verify with SteamProbe):
        //   buf[0]     = 0x43         (report id)
        //   buf[1]     = sequence counter
        //   buf[2..3]  = gyro X       (int16 LE, raw angular velocity)
        //   buf[4..5]  = gyro Y
        //   buf[6..7]  = gyro Z
        //   buf[8..9]  = accel X      (int16 LE, raw linear acceleration)
        //   buf[10..11]= accel Y
        //   buf[12..13]= accel Z
        // ---------------------------------------------------------------------
        public const int SECONDARY_REPORT_LENGTH    = 14;
        public const int OFFSET_SEC_SEQUENCE        = 1;
        public const int OFFSET_SEC_GYRO_X          = 2;
        public const int OFFSET_SEC_GYRO_Y          = 4;
        public const int OFFSET_SEC_GYRO_Z          = 6;
        public const int OFFSET_SEC_ACCEL_X         = 8;
        public const int OFFSET_SEC_ACCEL_Y         = 10;
        public const int OFFSET_SEC_ACCEL_Z         = 12;

        // ---------------------------------------------------------------------
        // Byte offsets into the 0x42 STATE report.
        // buf[0] = 0x42 (report id).
        // ---------------------------------------------------------------------
        public const int OFFSET_REPORT_ID         = 0;
        public const int OFFSET_SEQUENCE          = 1;
        public const int OFFSET_BUTTONS_0         = 2;
        public const int OFFSET_BUTTONS_1         = 3;
        public const int OFFSET_BUTTONS_2         = 4;
        public const int OFFSET_FLAGS             = 5;
        public const int OFFSET_LEFT_TRIGGER      = 6;   // int16 LE, 0..0x7FFF
        public const int OFFSET_RIGHT_TRIGGER     = 8;   // int16 LE, 0..0x7FFF
        public const int OFFSET_LEFT_STICK_X      = 10;  // int16 LE, center ~0
        public const int OFFSET_LEFT_STICK_Y      = 12;  // int16 LE, center ~0
        public const int OFFSET_RIGHT_STICK_X     = 14;  // int16 LE, center ~0
        public const int OFFSET_RIGHT_STICK_Y     = 16;  // int16 LE, center ~0
        public const int OFFSET_LEFT_TP_X         = 18;  // int16 LE
        public const int OFFSET_LEFT_TP_Y         = 20;  // int16 LE
        public const int OFFSET_LEFT_TP_AREA      = 22;  // uint16 LE contact area
        public const int OFFSET_RIGHT_TP_X        = 24;  // int16 LE
        public const int OFFSET_RIGHT_TP_Y        = 26;  // int16 LE
        public const int OFFSET_RIGHT_TP_AREA     = 28;  // uint16 LE contact area
        // -----------------------------------------------------------------
        // IMU block on Triton 2026 firmware. VERIFIED via SDL commit
        // 2e7bd89 ("Use the correct report format for BLE Steam Controller
        // reports") which switched the active driver from TritonMTUFull_t
        // (with quaternion) to TritonMTUNoQuat_t. The quaternion field
        // that used to live at buf[32..39] on the OLD Steam Controller
        // (PID 0x1102/0x1142) is GONE on Triton. In its place: an IMU
        // timestamp followed by raw 6-axis sensor data.
        //   buf[30..33] : timestamp uint32 LE microseconds (~4032µs/tick)
        //   buf[34..35] : accel X (int16 LE, ±32768 = ±2 g)
        //   buf[36..37] : accel Y (int16 LE)  // SDL flips sign on Y/Z
        //   buf[38..39] : accel Z (int16 LE)
        //   buf[40..41] : gyro X  (int16 LE, ±32768 = ±2000 dps)
        //   buf[42..43] : gyro Y  (int16 LE)  // SDL flips sign on Y/Z
        //   buf[44..45] : gyro Z  (int16 LE)
        //   buf[46]     : battery percentage uint8
        // -----------------------------------------------------------------
        public const int OFFSET_IMU_TIMESTAMP_US  = 30;  // uint32 LE microseconds
        public const int OFFSET_ACCEL_X           = 34;  // int16 LE
        public const int OFFSET_ACCEL_Y           = 36;  // int16 LE (flip sign)
        public const int OFFSET_ACCEL_Z           = 38;  // int16 LE (flip sign)
        public const int OFFSET_GYRO_X            = 40;  // int16 LE
        public const int OFFSET_GYRO_Y            = 42;  // int16 LE (flip sign)
        public const int OFFSET_GYRO_Z            = 44;  // int16 LE
        // Kept for grep history; previously thought to be quaternion.
        public const int OFFSET_QUATERNION_LEGACY = 32;  // OBSOLETE on Triton

        public const int OFFSET_BATTERY_2026      = 46;  // uint8 percent (0..100)
        public const int STATE_REPORT_LENGTH      = 54;  // 0..53 inclusive
    }

    // ---------------------------------------------------------------------
    // Button bitmask byte 0  (buf[OFFSET_BUTTONS_0])
    // ---------------------------------------------------------------------
    [Flags]
    public enum SCButtons0 : byte
    {
        None = 0,
        A           = 0x01, // bit 0
        B           = 0x02, // bit 1
        X           = 0x04, // bit 2
        Y           = 0x08, // bit 3
        QuickAccess = 0x10, // bit 4 - Quick-Access button between trackpads
                            //          (validated via live trace 18.05.2026:
                            //          pressing QA alone toggles ONLY this bit)
        RSClick     = 0x20, // bit 5 - right stick click
        Menu        = 0x40, // bit 6 - Menu / Start
        R4          = 0x80, // bit 7 - back paddle R4
    }

    // ---------------------------------------------------------------------
    // Button bitmask byte 1  (buf[OFFSET_BUTTONS_1])
    // ---------------------------------------------------------------------
    [Flags]
    public enum SCButtons1 : byte
    {
        None = 0,
        R5        = 0x01, // bit 0 - back paddle R5
        RB        = 0x02, // bit 1 - right bumper
        DPadDown  = 0x04, // bit 2
        DPadRight = 0x08, // bit 3
        DPadLeft  = 0x10, // bit 4
        DPadUp    = 0x20, // bit 5
        View      = 0x40, // bit 6 - View / Back / Share
        LSClick   = 0x80, // bit 7 - left stick click
    }

    // ---------------------------------------------------------------------
    // Button bitmask byte 2  (buf[OFFSET_BUTTONS_2])
    // ---------------------------------------------------------------------
    [Flags]
    public enum SCButtons2 : byte
    {
        None = 0,
        Steam       = 0x01, // bit 0 - Steam / Guide
        L4          = 0x02, // bit 1 - back paddle L4
        L5          = 0x04, // bit 2 - back paddle L5
        LB          = 0x08, // bit 3 - left bumper
        RSTouch     = 0x10, // bit 4 - right stick capacitive touch
        TPRight     = 0x20, // bit 5 - right trackpad touch/click active
        TPRightClick= 0x40, // bit 6 - right trackpad HARD press (validated
                            //          via live trace: always toggles with
                            //          TPRight bit 5 = pressing the pad in)
        RTFull      = 0x80, // bit 7 - right trigger fully pressed (digital threshold)
    }

    // ---------------------------------------------------------------------
    // Flags byte  (buf[OFFSET_FLAGS])
    // ---------------------------------------------------------------------
    [Flags]
    public enum SCFlags : byte
    {
        None = 0,
        LSTouch     = 0x01, // bit 0 - left stick capacitive touch
        TPLeft      = 0x02, // bit 1 - left trackpad active
        TPLeftClick = 0x04, // bit 2 - left trackpad hard press
        // bit 3 (0x08): TBD
        GripRight   = 0x10, // bit 4 - right grip sensor
        GripLeft    = 0x20, // bit 5 - left grip sensor
    }
}
