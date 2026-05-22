/*
DS4Windows
Copyright (C) 2026  DS4Windows contributors

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.
*/

using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DS4Windows;
using DS4WinWPF.DS4Forms.ViewModels;

namespace DS4WinWPF.DS4Forms
{
    public partial class SteamControllerTab : UserControl
    {
        private SteamControllerTabViewModel viewModel;

        public SteamControllerTab()
        {
            InitializeComponent();
        }

        public void Bind(ControlService service)
        {
            if (viewModel != null)
            {
                viewModel.Shutdown();
            }
            viewModel = new SteamControllerTabViewModel(service);
            DataContext = viewModel;
        }

        public void Shutdown()
        {
            if (viewModel != null)
            {
                viewModel.Shutdown();
                viewModel = null;
            }
            DataContext = null;
        }

        // Toggle continuous recording. Click 1 → SaveFileDialog → recording starts,
        // each diag tick (5 Hz) appends a line with timestamp + buttons + hex
        // dump to the chosen file. Click 2 → recording stops, file flushed.
        // DiagEnabled must also be true for ticks to fire.
        private void RecordToggleBtn_Click(object sender, RoutedEventArgs e)
        {
            if (viewModel == null) return;

            if (viewModel.IsRecording)
            {
                viewModel.StopRecording();
                return;
            }

            if (!viewModel.DeviceConnected)
            {
                MessageBox.Show(Window.GetWindow(this),
                    "No Steam Controller is currently connected.",
                    "Live Recording",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!viewModel.DiagEnabled)
            {
                MessageBox.Show(Window.GetWindow(this),
                    "Live Diagnostics must be enabled (top-right checkbox) so the 5 Hz tick fires and writes lines to the file.",
                    "Live Recording",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Start Steam Controller live recording",
                Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*",
                FileName = $"steamcontroller-trace-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
                DefaultExt = ".txt",
            };
            if (dlg.ShowDialog() != true) return;

            if (viewModel.StartRecording(dlg.FileName))
            {
                MessageBox.Show(Window.GetWindow(this),
                    $"Recording started — every 200ms a line is appended to:\n{dlg.FileName}\n\nPress every button on the controller (one at a time, with short pauses). When done, click 'Stop Recording'.",
                    "Live Recording",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show(Window.GetWindow(this),
                    "Could not open file for writing. Check the path and try again.",
                    "Live Recording",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // Saves the current diagnostic snapshot to a .txt file the user can
        // attach to a bug report. Default filename is timestamped.
        private void ExportDiagBtn_Click(object sender, RoutedEventArgs e)
        {
            if (viewModel == null) return;
            string report = viewModel.BuildDiagnosticReport();
            if (string.IsNullOrEmpty(report))
            {
                MessageBox.Show(Window.GetWindow(this),
                    "No Steam Controller is currently connected.",
                    "Diagnostic Export",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Save Steam Controller diagnostic snapshot",
                Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*",
                FileName = $"steamcontroller-diag-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
                DefaultExt = ".txt",
            };
            if (dlg.ShowDialog() == true)
            {
                try
                {
                    File.WriteAllText(dlg.FileName, report);
                    MessageBox.Show(Window.GetWindow(this),
                        $"Diagnostic saved to:\n{dlg.FileName}",
                        "Diagnostic Export",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(Window.GetWindow(this),
                        $"Failed to save: {ex.Message}",
                        "Diagnostic Export",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        // -----------------------------------------------------------------
        // Vibration / haptic test buttons.
        // -----------------------------------------------------------------
        private DS4Windows.InputDevices.SteamControllerDevice GetSteamDevice()
        {
            if (Program.rootHub == null) return null;
            for (int i = 0; i < Program.rootHub.DS4Controllers.Length; i++)
            {
                if (Program.rootHub.DS4Controllers[i]
                    is DS4Windows.InputDevices.SteamControllerDevice sc) return sc;
            }
            return null;
        }

        private void TestPadHapticLeft_Click(object sender, RoutedEventArgs e)
            => RunPadHapticBurst(side: 0, label: "L");

        private void TestPadHapticRight_Click(object sender, RoutedEventArgs e)
            => RunPadHapticBurst(side: 1, label: "R");

        private void TestPadHapticBoth_Click(object sender, RoutedEventArgs e)
            => RunPadHapticProbe();

        // Probe-Sweep: SDL's source has NO trackpad-haptic path for Triton.
        // The opcode the firmware accepts is publicly unknown. This test
        // fires a sequence of candidate output reports for ~1s each with
        // 300ms silent gaps so the user can feel which phase produces a
        // physical pulse on the trackpads. A log line announces every
        // phase so feel-time can be matched to opcode.
        private void RunPadHapticProbe()
        {
            var dev = GetSteamDevice();
            if (dev == null) return;

            AppLogger.LogToGui(
                "Steam Controller test: trackpad-haptic OPCODE PROBE — 6 phases × 1s, " +
                "watch the log to see which phase produced a felt pulse on the touchpads.",
                false);

            System.Threading.Tasks.Task.Run(async () =>
            {
                async System.Threading.Tasks.Task RunPhase(string desc, Func<int, bool> fire)
                {
                    AppLogger.LogToGui($"Pad probe ▶ {desc}", false);
                    int calls = 0, ok = 0;
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 1000)
                    {
                        calls++;
                        try { if (fire(calls)) ok++; } catch { }
                        await System.Threading.Tasks.Task.Delay(30);
                    }
                    AppLogger.LogToGui($"Pad probe ⏹ {desc} — {ok}/{calls} writes OK", false);
                    await System.Threading.Tasks.Task.Delay(300);
                }

                try
                {
                    // Phase 1: 0x81 MsgHapticPulse, side=2 (both pads), max gain.
                    await RunPhase("0x81 MsgHapticPulse side=2 30ms gain=0xFFFF",
                        _ => dev.TritonPadPulse(2, 30000, 0, 1, 0xFFFF));

                    // Phase 2: 0x80 rumble opcode with type=1 (speculative
                    // trackpad route — both speed words maxed).
                    await RunPhase("0x80 rumble type=1 heavy=255 light=255",
                        _ => dev.TritonRumbleTyped(1, 255, 255));

                    // Phase 3: 0x80 type=2.
                    await RunPhase("0x80 rumble type=2 heavy=255 light=255",
                        _ => dev.TritonRumbleTyped(2, 255, 255));

                    // Phase 4: 0x80 type=3.
                    await RunPhase("0x80 rumble type=3 heavy=255 light=255",
                        _ => dev.TritonRumbleTyped(3, 255, 255));

                    // Phase 5: 0x82 with same byte layout as rumble. Pure
                    // probe — SDL doesn't define this opcode.
                    await RunPhase("0x82 raw payload (rumble-layout, speeds maxed)",
                        _ => dev.TritonRawOutputReport(
                            0x82, 0, 0, 0, 0xFF, 0xFF, 0, 0xFF, 0xFF, 0));

                    // Phase 6: 0x83 with same layout.
                    await RunPhase("0x83 raw payload (rumble-layout, speeds maxed)",
                        _ => dev.TritonRawOutputReport(
                            0x83, 0, 0, 0, 0xFF, 0xFF, 0, 0xFF, 0xFF, 0));

                    AppLogger.LogToGui(
                        "Pad probe DONE. If you felt vibration in a specific phase, that's the opcode we need to wire up.",
                        false);
                }
                catch (Exception ex)
                {
                    AppLogger.LogToGui($"Pad probe failed: {ex.Message}", true);
                }
            });
        }

        // Trackpad-haptic burst. Single pulses on a trackpad LRA are sub-ms
        // clicks that are easy to miss; a sustained burst is unambiguous.
        // Drives BOTH known haptic transports in parallel and logs which
        // succeeded:
        //   A) Output report 0x81 (MsgHapticPulse) via dedicated handle.
        //   B) Output report 0x80 with a "type=1" experiment — some Valve
        //      firmwares route trackpad haptics through the same rumble
        //      opcode with a different sub-type.
        //   C) Legacy feature report 0x8F (CMD_TRIGGER_HAPTIC_PULSE) — fired
        //      ONCE up front (blocking) so a baseline pulse is sent even if
        //      the firmware ignores the new opcodes.
        private void RunPadHapticBurst(byte side, string label)
        {
            var dev = GetSteamDevice();
            if (dev == null) return;

            // (C) Baseline legacy pulse, on a background task so the up-to-1s
            // retry loop doesn't freeze the UI.
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    byte legacyPad =
                        side == 0 ? DS4Windows.InputDevices.SteamController.SCProtocol.HAPTIC_PAD_LEFT
                      : side == 1 ? DS4Windows.InputDevices.SteamController.SCProtocol.HAPTIC_PAD_RIGHT
                      : DS4Windows.InputDevices.SteamController.SCProtocol.HAPTIC_PAD_BOTH;
                    dev.HapticPulse(legacyPad, durationUs: 8000, intervalUs: 1000, count: 1, gainDb: 6);
                }
                catch (Exception ex) { AppLogger.LogToGui($"Pad legacy haptic failed: {ex.Message}", true); }
            });

            AppLogger.LogToGui(
                $"Steam Controller test: 1s pad-haptic burst (side={label}, 0x81 + 0x80-type1 via dedicated handle)",
                false);
            System.Threading.Tasks.Task.Run(async () =>
            {
                int calls = 0;
                int okA = 0;   // 0x81 MsgHapticPulse
                int okB = 0;   // 0x80 with type=1 experimental
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 1000)
                    {
                        calls++;
                        // (A) Output report 0x81 — full 30ms pulse so they chain.
                        try { if (dev.TritonPadPulse(side, 30000, 0, 1, 0xFFFF)) okA++; } catch { }

                        // (B) Output report 0x80 with type=1 — speculative
                        // trackpad-haptic route via the rumble opcode. If
                        // firmware ignores type!=0 nothing happens but it
                        // also won't break anything.
                        try { if (dev.TritonRumbleTyped(type: 1,
                            heavy: (byte)(side == 1 ? 0   : 255),
                            light: (byte)(side == 0 ? 0   : 255))) okB++; } catch { }

                        await System.Threading.Tasks.Task.Delay(30);
                    }
                    AppLogger.LogToGui(
                        $"Steam Controller test: pad burst done — pulse0x81={okA}/{calls}, rumble0x80-type1={okB}/{calls}",
                        false);
                }
                catch (Exception ex) { AppLogger.LogToGui($"Test pad burst failed: {ex.Message}", true); }
            });
        }

        private void TestRumbleStrong_Click(object sender, RoutedEventArgs e)
        {
            var dev = GetSteamDevice();
            if (dev == null) return;

            // Bypass SetRumble (which races with the 40ms timer that
            // resets to 0). Call the Triton output-report directly every
            // 30ms — firmware's safety timeout is ~50ms so this keeps
            // the grips spinning continuously. 1.5 second burst.
            AppLogger.LogToGui($"Steam Controller test: 1.5s grip rumble burst (direct Triton 0x80 output report, no timer race)", false);
            System.Threading.Tasks.Task.Run(async () =>
            {
                int callsThisBurst = 0;
                int successesThisBurst = 0;
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 1500)
                    {
                        callsThisBurst++;
                        // CRITICAL: only fire NON-BLOCKING output-report
                        // calls in this fast loop. HapticPulse via feature
                        // report retries up to 50× 20ms = 1 second BLOCKING
                        // on failure, which would slow our loop from 30ms
                        // to >1s and explain the brief-burst symptom.

                        // Grip rumble (verified working, output-report 0x80)
                        try { if (dev.TestGripRumble(255, 255)) successesThisBurst++; } catch { }

                        // Trackpad pulse via output-report 0x81. Send
                        // separately for left + right side (some firmwares
                        // may not honour the "both" side value of 2).
                        try { dev.TritonPadPulse(0, 30000, 0, 1, 0xFFFF); } catch { }
                        try { dev.TritonPadPulse(1, 30000, 0, 1, 0xFFFF); } catch { }
                        await System.Threading.Tasks.Task.Delay(30);
                    }
                    // Send a final stop frame so the firmware safety timer
                    // doesn't have to kick in.
                    try { dev.TestGripRumble(0, 0); } catch { }
                    AppLogger.LogToGui($"Steam Controller test: burst done — {successesThisBurst}/{callsThisBurst} TritonRumble writes succeeded", false);
                }
                catch (Exception ex) { AppLogger.LogToGui($"Test rumble loop failed: {ex.Message}", true); }
            });
        }

        private void TestRumbleStop_Click(object sender, RoutedEventArgs e)
        {
            var dev = GetSteamDevice();
            if (dev == null) return;
            try { dev.SetRumble(0, 0); }
            catch (Exception ex) { AppLogger.LogToGui($"Test stop failed: {ex.Message}", true); }
        }

        // -----------------------------------------------------------------
        // Per-opcode probe buttons — one HID opcode per button, 1s burst.
        // Click each individually and watch what vibrates so we can
        // pinpoint exactly which opcode drives which motor.
        // -----------------------------------------------------------------
        private void ProbeTest1_Click(object sender, RoutedEventArgs e)
            => RunSingleOpcodeProbe("Test 1 · 0x81 MsgHapticPulse side=2",
                _ => GetSteamDevice()?.TritonPadPulse(2, 30000, 0, 1, 0xFFFF) ?? false);

        private void ProbeTest2_Click(object sender, RoutedEventArgs e)
            => RunSingleOpcodeProbe("Test 2 · 0x80 type=1 h=255 l=255",
                _ => GetSteamDevice()?.TritonRumbleTyped(1, 255, 255) ?? false);

        private void ProbeTest3_Click(object sender, RoutedEventArgs e)
            => RunSingleOpcodeProbe("Test 3 · 0x80 type=2 h=255 l=255",
                _ => GetSteamDevice()?.TritonRumbleTyped(2, 255, 255) ?? false);

        private void ProbeTest4_Click(object sender, RoutedEventArgs e)
            => RunSingleOpcodeProbe("Test 4 · 0x80 type=3 h=255 l=255",
                _ => GetSteamDevice()?.TritonRumbleTyped(3, 255, 255) ?? false);

        private void ProbeTest5_Click(object sender, RoutedEventArgs e)
            => RunSingleOpcodeProbe("Test 5 · 0x82 raw rumble-layout",
                _ => GetSteamDevice()?.TritonRawOutputReport(
                    0x82, 0, 0, 0, 0xFF, 0xFF, 0, 0xFF, 0xFF, 0) ?? false);

        private void ProbeTest6_Click(object sender, RoutedEventArgs e)
            => RunSingleOpcodeProbe("Test 6 · 0x83 raw rumble-layout",
                _ => GetSteamDevice()?.TritonRawOutputReport(
                    0x83, 0, 0, 0, 0xFF, 0xFF, 0, 0xFF, 0xFF, 0) ?? false);

        // Helper: fires one opcode for 1 second at 30ms cadence, with a
        // log marker before+after so the user can match feel-time to opcode.
        private void RunSingleOpcodeProbe(string label, Func<int, bool> fire)
        {
            var dev = GetSteamDevice();
            if (dev == null) return;

            AppLogger.LogToGui($"▶▶▶ {label} starting", false);
            System.Threading.Tasks.Task.Run(async () =>
            {
                int calls = 0, ok = 0;
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 1000)
                    {
                        calls++;
                        try { if (fire(calls)) ok++; } catch { }
                        await System.Threading.Tasks.Task.Delay(30);
                    }
                    AppLogger.LogToGui($"⏹⏹⏹ {label} done — {ok}/{calls} writes OK", false);
                }
                catch (Exception ex) { AppLogger.LogToGui($"{label} failed: {ex.Message}", true); }
            });
        }
    }
}
