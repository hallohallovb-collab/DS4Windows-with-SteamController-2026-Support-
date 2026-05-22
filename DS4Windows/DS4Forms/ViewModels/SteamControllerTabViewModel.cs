/*
DS4Windows
Copyright (C) 2026  DS4Windows contributors

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.
*/

using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using DS4Windows;
using DS4Windows.InputDevices;

namespace DS4WinWPF.DS4Forms.ViewModels
{
    // -------------------------------------------------------------------------
    // Status view-model for the dedicated Steam Controller tab.
    //
    // Polling-only: every second we walk ControlService.DS4Controllers,
    // look for a SteamControllerDevice, and mirror its public state
    // (Battery, Charging, ConnectionType, WirelessLinkUp, trackpad modes
    // from the per-controller options store).
    //
    // We deliberately do NOT subscribe to the Report event for live
    // per-frame button/trackpad mirroring — the input thread runs at
    // ~60 Hz and feeding that into the WPF dispatcher would just add
    // jitter without adding value over what the existing controller
    // readings view in the profile editor already provides.
    // -------------------------------------------------------------------------
    public class SteamControllerTabViewModel : INotifyPropertyChanged
    {
        private readonly ControlService service;
        private readonly Dispatcher dispatcher;
        private readonly DispatcherTimer pollTimer;
        private SteamControllerDevice attachedDevice;

        public event PropertyChangedEventHandler PropertyChanged;

        public SteamControllerTabViewModel(ControlService service)
        {
            this.service = service;
            this.dispatcher = Dispatcher.CurrentDispatcher;

            pollTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            pollTimer.Tick += (_, __) => Refresh();
            pollTimer.Start();

            // Faster diagnostic poll only runs when the user expanded the
            // panel (DiagEnabled = true). 200 ms keeps UI updates smooth
            // without hammering the dispatcher.
            diagTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(200),
                IsEnabled = false,
            };
            diagTimer.Tick += (_, __) => RefreshDiag();

            Refresh();
        }

        public void Shutdown()
        {
            StopRecording();
            pollTimer.Stop();
            if (diagTimer != null)
            {
                diagTimer.Stop();
                diagTimer = null;
            }
            attachedDevice = null;
        }

        // -------- Bindable properties --------

        private bool deviceConnected;
        public bool DeviceConnected
        {
            get => deviceConnected;
            private set { deviceConnected = value; Raise(); Raise(nameof(StatusText)); Raise(nameof(BatteryText)); }
        }

        public string StatusText =>
            DeviceConnected
                ? $"Connected: {DisplayName}  ({MacAddress})"
                : "No Steam Controller detected. Enable Steam Controller support in Settings → Controllers, close Steam, and plug the controller in.";

        private string displayName = "—";
        public string DisplayName
        {
            get => displayName;
            private set { displayName = value; Raise(); Raise(nameof(StatusText)); }
        }

        private string macAddress = "—";
        public string MacAddress
        {
            get => macAddress;
            private set { macAddress = value; Raise(); Raise(nameof(StatusText)); }
        }

        private string connectionType = "—";
        public string ConnectionType
        {
            get => connectionType;
            private set { connectionType = value; Raise(); }
        }

        private int battery;
        public int Battery
        {
            get => battery;
            private set { battery = value; Raise(); Raise(nameof(BatteryText)); }
        }

        private bool charging;
        public bool Charging
        {
            get => charging;
            private set { charging = value; Raise(); Raise(nameof(BatteryText)); }
        }

        public string BatteryText
        {
            get
            {
                if (!DeviceConnected) return "—";
                return Charging ? $"{Battery}%  (charging)" : $"{Battery}%";
            }
        }

        private bool wirelessLinkUp = true;
        public bool WirelessLinkUp
        {
            get => wirelessLinkUp;
            private set { wirelessLinkUp = value; Raise(); Raise(nameof(LinkStateText)); }
        }

        public string LinkStateText
        {
            get
            {
                if (!DeviceConnected) return "—";
                if (ConnectionType == "USB") return "Wired (USB)";
                return WirelessLinkUp ? "Wireless — link up" : "Wireless — link down";
            }
        }

        private string rightTrackpadMode = "—";
        public string RightTrackpadMode
        {
            get => rightTrackpadMode;
            private set { rightTrackpadMode = value; Raise(); }
        }

        private string leftTrackpadMode = "—";
        public string LeftTrackpadMode
        {
            get => leftTrackpadMode;
            private set { leftTrackpadMode = value; Raise(); }
        }

        // -------- Diagnostic live state (5 Hz when DiagEnabled) --------

        private bool diagEnabled;
        public bool DiagEnabled
        {
            get => diagEnabled;
            set
            {
                if (diagEnabled == value) return;
                diagEnabled = value;
                if (diagTimer != null)
                {
                    diagTimer.IsEnabled = value;
                }
                Raise();
            }
        }

        // Pre-computed Canvas.Left/Top values for the trackpad-dot Ellipses.
        // Visualiser uses a 96x96 background circle with a 10x10 dot, so
        // valid range is roughly 0..86 with the dot centred at the
        // touched position.
        public double DiagRightTrackpadDotLeft { get; private set; } = 43;
        public double DiagRightTrackpadDotTop  { get; private set; } = 43;
        public double DiagLeftTrackpadDotLeft  { get; private set; } = 43;
        public double DiagLeftTrackpadDotTop   { get; private set; } = 43;

        public int DiagRightTriggerPct { get; private set; }
        public int DiagLeftTriggerPct  { get; private set; }

        public string DiagGyroText  { get; private set; } = "—";
        public string DiagAccelText { get; private set; } = "—";

        public string DiagButtonsHex { get; private set; } = "—";
        public string DiagRawBytesHex { get; private set; } = "—";

        public string DiagReportRateText { get; private set; } = "—";
        public bool DiagGripLActive { get; private set; }
        public bool DiagGripRActive { get; private set; }
        public string DiagParseLatencyText { get; private set; } = "—";
        public string DiagLastSwipeText { get; private set; } = "—";

        // Continuous recording — writes one line per diag tick to the chosen
        // file. Started/stopped via StartRecording/StopRecording. Independent
        // of the export-snapshot mechanism so users can do either or both.
        private System.IO.StreamWriter recordWriter;
        private string recordingPath;
        private uint recordLineCount;
        public bool IsRecording => recordWriter != null;
        public string RecordingStatus =>
            recordWriter == null
                ? "Recording: off"
                : $"Recording → {System.IO.Path.GetFileName(recordingPath)}  ({recordLineCount} lines)";

        private DispatcherTimer diagTimer;
        private uint diagLastCounter;
        private DateTime diagLastSampleTime;

        // -------- Internals --------

        private void Refresh()
        {
            SteamControllerDevice found = null;
            DS4Device[] devices = service?.DS4Controllers;
            if (devices != null)
            {
                for (int i = 0; i < devices.Length; i++)
                {
                    if (devices[i] is SteamControllerDevice sc
                        && !sc.IsRemoved
                        && !sc.IsDisconnecting)
                    {
                        found = sc;
                        break;
                    }
                }
            }

            attachedDevice = found;

            if (found == null)
            {
                DeviceConnected = false;
                DisplayName = "—";
                MacAddress = "—";
                ConnectionType = "—";
                Battery = 0;
                Charging = false;
                WirelessLinkUp = false;
                RightTrackpadMode = "—";
                LeftTrackpadMode = "—";
                return;
            }

            DeviceConnected = true;
            DisplayName = found.DisplayName ?? "Steam Controller";
            MacAddress = found.MacAddress ?? "—";
            ConnectionType = found.ConnectionType == DS4Windows.ConnectionType.SONYWA
                ? "Wireless"
                : "USB";

            Battery = found.Battery;
            Charging = found.Charging;
            WirelessLinkUp = found.WirelessLinkUp;

            SteamControllerOptions opts = found.NativeOptionsStore;
            if (opts != null)
            {
                RightTrackpadMode = opts.RightTrackpadMode.ToString();
                LeftTrackpadMode = opts.LeftTrackpadMode.ToString();
            }
        }

        // Fast-poll loop for diagnostics. Only ticks when DiagEnabled.
        private void RefreshDiag()
        {
            SteamControllerDevice dev = attachedDevice;
            if (dev == null) return;

            // Trackpad ranges are roughly int16 full-range; normalise to [-1..1]
            // and place the 10x10 dot inside a 96x96 circle.
            const double TP_SCALE = 1.0 / 32767.0;
            const double CANVAS = 96.0;
            const double DOT = 10.0;
            const double HALF = (CANVAS - DOT) * 0.5;  // 43

            double rNx =  dev.DiagRightTrackpadX * TP_SCALE;
            double rNy = -dev.DiagRightTrackpadY * TP_SCALE;
            double lNx =  dev.DiagLeftTrackpadX  * TP_SCALE;
            double lNy = -dev.DiagLeftTrackpadY  * TP_SCALE;

            DiagRightTrackpadDotLeft = HALF + rNx * HALF;
            DiagRightTrackpadDotTop  = HALF + rNy * HALF;
            DiagLeftTrackpadDotLeft  = HALF + lNx * HALF;
            DiagLeftTrackpadDotTop   = HALF + lNy * HALF;
            Raise(nameof(DiagRightTrackpadDotLeft));
            Raise(nameof(DiagRightTrackpadDotTop));
            Raise(nameof(DiagLeftTrackpadDotLeft));
            Raise(nameof(DiagLeftTrackpadDotTop));

            DiagRightTriggerPct = (int)(dev.DiagRightTriggerRaw * 100 / 255);
            DiagLeftTriggerPct  = (int)(dev.DiagLeftTriggerRaw  * 100 / 255);
            Raise(nameof(DiagRightTriggerPct));
            Raise(nameof(DiagLeftTriggerPct));

            DiagGyroText  = $"X={dev.DiagGyroX,6}  Y={dev.DiagGyroY,6}  Z={dev.DiagGyroZ,6}";
            DiagAccelText = $"X={dev.DiagAccelX,6}  Y={dev.DiagAccelY,6}  Z={dev.DiagAccelZ,6}";
            Raise(nameof(DiagGyroText));
            Raise(nameof(DiagAccelText));

            DiagButtonsHex = "0x" + dev.DiagButtonsRaw.ToString("X8");
            Raise(nameof(DiagButtonsHex));

            DiagGripLActive = dev.DiagGripL != 0;
            DiagGripRActive = dev.DiagGripR != 0;
            Raise(nameof(DiagGripLActive));
            Raise(nameof(DiagGripRActive));

            // Compact 16-byte hex dump of the input report header.
            byte[] snap = dev.GetLastReportSnapshot();
            int dumpLen = snap.Length > 64 ? 64 : snap.Length;
            var sb = new System.Text.StringBuilder(dumpLen * 3 + dumpLen / 16 * 2);
            for (int i = 0; i < dumpLen; i++)
            {
                if (i > 0 && i % 16 == 0) sb.Append('\n');
                else if (i > 0 && i % 4 == 0) sb.Append(' ');
                sb.AppendFormat("{0:X2} ", snap[i]);
            }
            DiagRawBytesHex = sb.ToString().TrimEnd();
            Raise(nameof(DiagRawBytesHex));

            // Report rate: counter delta over elapsed time.
            DateTime now = DateTime.UtcNow;
            uint counter = dev.DiagReportCounter;
            if (diagLastSampleTime != DateTime.MinValue)
            {
                double secs = (now - diagLastSampleTime).TotalSeconds;
                if (secs > 0.05)
                {
                    uint delta = counter - diagLastCounter;
                    int hz = (int)(delta / secs);
                    DiagReportRateText = hz > 0 ? $"{hz} Hz" : "stalled";
                    Raise(nameof(DiagReportRateText));
                }
            }
            diagLastCounter = counter;
            diagLastSampleTime = now;

            // Parse latency (device-side, micros).
            DiagParseLatencyText = dev.DiagParseAvgUs > 0
                ? $"{dev.DiagParseAvgUs:F1} µs"
                : "—";
            Raise(nameof(DiagParseLatencyText));

            // Last gesture/swipe.
            DiagLastSwipeText = dev.DiagLastSwipe;
            Raise(nameof(DiagLastSwipeText));

            // Continuous recording: one line per tick.
            if (recordWriter != null)
            {
                WriteRecordingLine(dev);
                Raise(nameof(RecordingStatus));
            }
        }

        /// <summary>
        /// Start continuous recording — every diag tick (5 Hz) writes one line
        /// to the chosen file: timestamp + buttons-hex + 64-byte hex dump.
        /// Call StopRecording to finish. DiagEnabled must also be true for
        /// the diag timer to fire and produce lines.
        /// </summary>
        public bool StartRecording(string path)
        {
            try
            {
                StopRecording();
                recordingPath = path;
                recordWriter = new System.IO.StreamWriter(
                    new System.IO.FileStream(path,
                        System.IO.FileMode.Create,
                        System.IO.FileAccess.Write,
                        System.IO.FileShare.Read));
                recordLineCount = 0;
                recordWriter.WriteLine("# DS4Windows Steam Controller live trace");
                recordWriter.WriteLine($"# Started: {DateTime.Now:O}");
                recordWriter.WriteLine("# Format: timestamp | buttons_hex (BTN0 BTN1 BTN2 FLAG) | LX LY RX RY | LT RT | LTPX LTPY RTPX RTPY | full 64-byte hex");
                recordWriter.Flush();
                Raise(nameof(IsRecording));
                Raise(nameof(RecordingStatus));
                return true;
            }
            catch (Exception ex)
            {
                StopRecording();
                System.Diagnostics.Debug.WriteLine($"Recording start failed: {ex.Message}");
                return false;
            }
        }

        public void StopRecording()
        {
            if (recordWriter == null) return;
            try
            {
                recordWriter.WriteLine($"# Stopped: {DateTime.Now:O}  ({recordLineCount} lines)");
                recordWriter.Flush();
                recordWriter.Dispose();
            }
            catch { }
            recordWriter = null;
            recordingPath = null;
            Raise(nameof(IsRecording));
            Raise(nameof(RecordingStatus));
        }

        // Called from RefreshDiag if recording is active. Writes one CSV-ish
        // line per tick. Compact format so the file stays manageable.
        private void WriteRecordingLine(SteamControllerDevice dev)
        {
            var w = recordWriter;
            if (w == null) return;
            try
            {
                byte[] snap = dev.GetLastReportSnapshot();
                int dumpLen = snap.Length > 64 ? 64 : snap.Length;

                // Pre-extracted convenience fields, then full hex.
                w.Write($"{DateTime.UtcNow:HH:mm:ss.fff} | ");
                w.Write($"0x{dev.DiagButtonsRaw:X8} | ");
                w.Write($"LS=({dev.DiagLeftTrackpadX,6},{dev.DiagLeftTrackpadY,6}) ");
                w.Write($"RS=({dev.DiagRightTrackpadX,6},{dev.DiagRightTrackpadY,6}) | ");
                w.Write($"T={dev.DiagLeftTriggerRaw,3}/{dev.DiagRightTriggerRaw,3} | ");
                for (int i = 0; i < dumpLen; i++)
                {
                    w.Write(snap[i].ToString("X2"));
                    if (i < dumpLen - 1) w.Write(' ');
                }
                w.WriteLine();
                recordLineCount++;
                // Flush every 25 lines (~5s) so an unexpected exit still
                // leaves something useful on disk.
                if ((recordLineCount % 25) == 0) w.Flush();
            }
            catch { /* swallow — failed write should not break diag loop */ }
        }

        /// <summary>
        /// Build a human-readable snapshot of the current Steam Controller
        /// state suitable for pasting into a bug report. Includes status,
        /// last input report hex dump, diagnostic counters, and the
        /// per-profile options. Returns null if no device is attached.
        /// </summary>
        public string BuildDiagnosticReport()
        {
            SteamControllerDevice dev = attachedDevice;
            if (dev == null) return null;

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"=== DS4Windows Steam Controller Diagnostic ===");
            sb.AppendLine($"Generated: {DateTime.Now:O}");
            sb.AppendLine();
            sb.AppendLine($"Display name:    {dev.DisplayName}");
            sb.AppendLine($"MAC / ID:        {dev.MacAddress}");
            sb.AppendLine($"Connection:     {(dev.ConnectionType == DS4Windows.ConnectionType.SONYWA ? "Wireless" : "USB")}");
            sb.AppendLine($"Link state:      {(dev.WirelessLinkUp ? "up" : "down")}");
            sb.AppendLine($"Battery:        {dev.Battery}%  charging={dev.Charging}");
            sb.AppendLine();

            sb.AppendLine($"--- Live diagnostic state ---");
            sb.AppendLine($"Report counter:  {dev.DiagReportCounter}");
            sb.AppendLine($"Last report:     {dev.DiagLastReportTime:O}");
            sb.AppendLine($"Buttons (raw):   0x{dev.DiagButtonsRaw:X8}");
            sb.AppendLine($"R-Trackpad:      X={dev.DiagRightTrackpadX,6}  Y={dev.DiagRightTrackpadY,6}");
            sb.AppendLine($"L-Trackpad:      X={dev.DiagLeftTrackpadX,6}  Y={dev.DiagLeftTrackpadY,6}");
            sb.AppendLine($"Trigger L/R:    {dev.DiagLeftTriggerRaw}/{dev.DiagRightTriggerRaw}");
            sb.AppendLine($"Grip L/R:        {dev.DiagGripL}/{dev.DiagGripR}");
            sb.AppendLine($"Gyro X/Y/Z:      {dev.DiagGyroX,6}/{dev.DiagGyroY,6}/{dev.DiagGyroZ,6}");
            sb.AppendLine($"Accel X/Y/Z:     {dev.DiagAccelX,6}/{dev.DiagAccelY,6}/{dev.DiagAccelZ,6}");
            sb.AppendLine($"Last swipe:      {dev.DiagLastSwipe}");
            sb.AppendLine();

            // Hex dump
            sb.AppendLine($"--- Last input report (64 bytes) ---");
            byte[] snap = dev.GetLastReportSnapshot();
            for (int i = 0; i < snap.Length; i++)
            {
                if (i > 0 && i % 16 == 0) sb.AppendLine();
                else if (i > 0 && i % 4 == 0) sb.Append(' ');
                sb.AppendFormat("{0:X2} ", snap[i]);
            }
            sb.AppendLine();
            sb.AppendLine();

            // Per-profile options snapshot
            DS4Windows.SteamControllerOptions opts = dev.NativeOptionsStore;
            if (opts != null)
            {
                sb.AppendLine($"--- Per-profile options ---");
                sb.AppendLine($"RightTrackpadMode:    {opts.RightTrackpadMode}");
                sb.AppendLine($"LeftTrackpadMode:     {opts.LeftTrackpadMode}");
                sb.AppendLine($"RightPadSensitivity:  {opts.RightPadSensitivity}");
                sb.AppendLine($"LeftPadSensitivity:   {opts.LeftPadSensitivity}");
                sb.AppendLine($"RightPadInvert X/Y:   {opts.RightPadInvertX}/{opts.RightPadInvertY}");
                sb.AppendLine($"LeftPadInvert X/Y:    {opts.LeftPadInvertX}/{opts.LeftPadInvertY}");
                sb.AppendLine($"Rotation R/L:         {opts.RightPadRotation}°/{opts.LeftPadRotation}°");
                sb.AppendLine($"Click pressures R/L:  {opts.RightPadClickPressure}/{opts.LeftPadClickPressure}");
                sb.AppendLine($"Bumper press R/L:     {opts.RightBumperClickPressure}/{opts.LeftBumperClickPressure}");
                sb.AppendLine($"Grip press R/L:       {opts.RightGripClickPressure}/{opts.LeftGripClickPressure}");
                sb.AppendLine($"HapticMasterGainDb:   {opts.HapticMasterGainDb}");
                sb.AppendLine($"Haptic feedback R/L:  {opts.RightPadHapticFeedback}/{opts.LeftPadHapticFeedback}");
                sb.AppendLine($"Haptic intensity:     {opts.HapticFeedbackIntensity}");
                sb.AppendLine($"TapToClick R/L:       {opts.RightPadTapToClick}/{opts.LeftPadTapToClick}");
                sb.AppendLine($"Swipe enabled R/L:    {opts.RightPadSwipeEnabled}/{opts.LeftPadSwipeEnabled}");
                sb.AppendLine($"OutlineOnly R/L:      {opts.RightPadClickOutlineOnly}/{opts.LeftPadClickOutlineOnly}");
                sb.AppendLine($"BothPadsTrigger:     {opts.BothPadsTrigger}");
            }

            sb.AppendLine();
            sb.AppendLine($"--- Environment ---");
            sb.AppendLine($"OS:               {Environment.OSVersion}");
            sb.AppendLine($"64-bit process:   {Environment.Is64BitProcess}");
            sb.AppendLine($"Steam running:    {DS4Windows.InputDevices.SteamControllerDevice.IsSteamRunning()}");

            return sb.ToString();
        }

        private void Raise([CallerMemberName] string name = null)
        {
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(new Action(() => Raise(name)));
                return;
            }
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
