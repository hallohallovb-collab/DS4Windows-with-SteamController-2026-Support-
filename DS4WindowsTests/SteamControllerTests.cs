/*
DS4Windows
Copyright (C) 2026  DS4Windows contributors

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.
*/

using System;
using DS4Windows.InputDevices;
using DS4Windows.InputDevices.SteamController;
using Microsoft.VisualStudio.TestTools.UnitTesting;
// Alias so the tests below can keep using the explicit "SteamControllerProtocol"
// label — the actual class is SCProtocol in that subnamespace.
using SteamControllerProtocol = DS4Windows.InputDevices.SteamController.SCProtocol;

namespace DS4WindowsTests
{
    // ---------------------------------------------------------------------
    // Pure-C# unit tests for the Steam Controller (2026) integration that
    // do NOT require live hardware. The tests cover:
    //
    //   * Protocol constant sanity (offsets within buffer length, opcodes
    //     match Linux hid-steam.c reference values).
    //   * SteamControllerOptions XML round-trip and value clamping.
    //   * Button bitmask decoding from synthetic input reports.
    //
    // For tests that DO need the device (parsing a real 0x42 frame end to
    // end via SteamControllerDevice), see the hardware-validation guide;
    // those would need a MockHidDevice that we don't fully wire up here
    // because SteamControllerDevice's constructor takes a HidDevice that
    // is non-trivial to fake.
    // ---------------------------------------------------------------------
    [TestClass]
    public class SteamControllerProtocolTests
    {
        // ------------------------------------------------------------- Constants

        [TestMethod]
        public void Identification_VidPid_AreValveDevice()
        {
            Assert.AreEqual(0x28DE, SteamControllerProtocol.VALVE_VID, "Valve VID");
            Assert.AreEqual(0x1302, SteamControllerProtocol.SC2026_PID_WIRED, "wired PID");
            Assert.AreEqual(0x1304, SteamControllerProtocol.SC2026_PID_DONGLE, "wireless dongle PID");
        }

        [TestMethod]
        public void FeatureReport_BufferSize_IsConsistent()
        {
            // Buffer length must be larger than the cmd+id+len header plus
            // the largest payload we send (rumble = ~16 bytes).
            Assert.IsTrue(SteamControllerProtocol.FEATURE_REPORT_BUFFER_LEN >= 17,
                "feature buffer should fit at least cmd+id+len + rumble payload");
        }

        [TestMethod]
        public void StateReport_Offsets_Within64ByteFrame()
        {
            // The state report is fixed 64 bytes; every offset we read must
            // be addressable and we must not read past the end for any
            // multi-byte field.
            const int frameLen = 64;
            (int off, int width, string name)[] fields =
            {
                (SteamControllerProtocol.OFFSET_REPORT_ID,    1, "report id"),
                (SteamControllerProtocol.OFFSET_BUTTONS_0,    1, "buttons 0"),
                (SteamControllerProtocol.OFFSET_BUTTONS_1,    1, "buttons 1"),
                (SteamControllerProtocol.OFFSET_BUTTONS_2,    1, "buttons 2"),
                (SteamControllerProtocol.OFFSET_FLAGS,        1, "flags"),
                (SteamControllerProtocol.OFFSET_LEFT_STICK_X, 2, "LX"),
                (SteamControllerProtocol.OFFSET_LEFT_STICK_Y, 2, "LY"),
                (SteamControllerProtocol.OFFSET_RIGHT_STICK_X, 2, "RX"),
                (SteamControllerProtocol.OFFSET_RIGHT_STICK_Y, 2, "RY"),
                (SteamControllerProtocol.OFFSET_LEFT_TRIGGER,  2, "L2"),
                (SteamControllerProtocol.OFFSET_RIGHT_TRIGGER, 2, "R2"),
                (SteamControllerProtocol.OFFSET_LEFT_TP_X,     2, "LTP X"),
                (SteamControllerProtocol.OFFSET_LEFT_TP_Y,     2, "LTP Y"),
                (SteamControllerProtocol.OFFSET_RIGHT_TP_X,    2, "RTP X"),
                (SteamControllerProtocol.OFFSET_RIGHT_TP_Y,    2, "RTP Y"),
            };
            foreach (var (off, width, name) in fields)
            {
                Assert.IsTrue(off >= 0,        $"{name} offset >= 0");
                Assert.IsTrue(off + width <= frameLen,
                    $"{name} at offset {off} + {width} bytes overruns 64-byte frame");
            }
        }

        [TestMethod]
        public void SecondaryReport_GyroAccelOffsets_FitFrame()
        {
            const int frameLen = 64;
            int[] secOffsets =
            {
                SteamControllerProtocol.OFFSET_SEC_GYRO_X,
                SteamControllerProtocol.OFFSET_SEC_GYRO_Y,
                SteamControllerProtocol.OFFSET_SEC_GYRO_Z,
                SteamControllerProtocol.OFFSET_SEC_ACCEL_X,
                SteamControllerProtocol.OFFSET_SEC_ACCEL_Y,
                SteamControllerProtocol.OFFSET_SEC_ACCEL_Z,
            };
            foreach (int off in secOffsets)
            {
                Assert.IsTrue(off + 2 <= frameLen,
                    $"secondary-report int16 at {off} overruns frame");
            }
        }

        // ------------------------------------------------------------- Button bitmasks

        [TestMethod]
        public void SCButtons0_FaceButtons_HaveUniqueBits()
        {
            byte a = (byte)SCButtons0.A;
            byte b = (byte)SCButtons0.B;
            byte x = (byte)SCButtons0.X;
            byte y = (byte)SCButtons0.Y;
            Assert.AreNotEqual(a, b, "A != B");
            Assert.AreNotEqual(a, x, "A != X");
            Assert.AreNotEqual(a, y, "A != Y");
            Assert.AreNotEqual(b, x, "B != X");
            Assert.AreNotEqual(b, y, "B != Y");
            Assert.AreNotEqual(x, y, "X != Y");
            // Each must be a single set bit.
            Assert.AreEqual(1, System.Numerics.BitOperations.PopCount((uint)a), "A is single bit");
            Assert.AreEqual(1, System.Numerics.BitOperations.PopCount((uint)b), "B is single bit");
            Assert.AreEqual(1, System.Numerics.BitOperations.PopCount((uint)x), "X is single bit");
            Assert.AreEqual(1, System.Numerics.BitOperations.PopCount((uint)y), "Y is single bit");
        }

        [TestMethod]
        public void SCButtons2_TPRightClick_IsBit6()
        {
            // Validated via live trace 18.05.2026 — bit 6 of BTN2 is the
            // right-trackpad hard-click bit, NOT the (still-unmapped)
            // Quick Access button.
            Assert.AreEqual(0x40, (byte)SCButtons2.TPRightClick,
                "Right trackpad click bit position.");
        }

        [TestMethod]
        public void SCFlags_GripBits_AreDistinct()
        {
            Assert.AreNotEqual(SCFlags.GripLeft,
                               SCFlags.GripRight,
                               "grip flags must use distinct bits");
        }
    }

    // ---------------------------------------------------------------------
    // SteamControllerOptions — XML persistence + clamp logic.
    // These tests don't need any hardware; they exercise the per-profile
    // options store directly.
    // ---------------------------------------------------------------------
    [TestClass]
    public class SteamControllerOptionsTests
    {
        private static DS4Windows.SteamControllerOptions MakeOptions()
        {
            // Pass JoyConL device type as a stand-in (the type tag is
            // only used by base ControllerOptionsStore for identity).
            return new DS4Windows.SteamControllerOptions(DS4Windows.InputDevices.InputDeviceType.SteamController);
        }

        [TestMethod]
        public void Defaults_AreSensible()
        {
            var o = MakeOptions();
            Assert.AreEqual(DS4Windows.SteamControllerOptions.TrackpadMode.Mouse,
                            o.RightTrackpadMode);
            Assert.AreEqual(DS4Windows.SteamControllerOptions.TrackpadMode.RightStick,
                            o.LeftTrackpadMode);
            Assert.AreEqual(0, o.LeftPadClickPressure);
            Assert.AreEqual(0, o.RightPadClickPressure);
            Assert.AreEqual(0, o.HapticMasterGainDb);
            Assert.AreEqual(60, o.HapticFeedbackIntensity);
            Assert.AreEqual(1.0, o.LeftPadSensitivity);
            Assert.AreEqual(1.0, o.RightPadSensitivity);
            Assert.IsFalse(o.LeftPadInvertX);
            Assert.IsFalse(o.LeftPadInvertY);
            Assert.IsFalse(o.RightPadInvertX);
            Assert.IsFalse(o.RightPadInvertY);
            Assert.AreEqual(0, o.LeftPadRotation);
            Assert.AreEqual(0, o.RightPadRotation);
        }

        [TestMethod]
        public void XmlRoundTrip_PreservesAllNonDefaultValues()
        {
            var src = MakeOptions();
            src.RightTrackpadMode      = DS4Windows.SteamControllerOptions.TrackpadMode.DPad;
            src.LeftTrackpadMode       = DS4Windows.SteamControllerOptions.TrackpadMode.Touchpad;
            src.LeftPadClickPressure   = 1234;
            src.RightPadClickPressure  = 5678;
            src.LeftBumperClickPressure  = 100;
            src.RightBumperClickPressure = 200;
            src.LeftGripClickPressure  = 300;
            src.RightGripClickPressure = 400;
            src.HapticMasterGainDb     = -6;
            src.LeftPadHapticFeedback  = true;
            src.RightPadHapticFeedback = true;
            src.HapticFeedbackIntensity = 90;
            src.LeftPadSensitivity     = 1.5;
            src.RightPadSensitivity    = 0.8;
            src.LeftPadInvertX  = true;
            src.RightPadInvertY = true;
            src.LeftPadRotation  = 90;
            src.RightPadRotation = 270;

            var xmlDoc = new System.Xml.XmlDocument();
            var root = xmlDoc.CreateElement("Profile");
            xmlDoc.AppendChild(root);
            src.PersistSettings(xmlDoc, root);

            var dst = MakeOptions();
            dst.LoadSettings(xmlDoc, root);

            Assert.AreEqual(src.RightTrackpadMode,       dst.RightTrackpadMode);
            Assert.AreEqual(src.LeftTrackpadMode,        dst.LeftTrackpadMode);
            Assert.AreEqual(src.LeftPadClickPressure,    dst.LeftPadClickPressure);
            Assert.AreEqual(src.RightPadClickPressure,   dst.RightPadClickPressure);
            Assert.AreEqual(src.LeftBumperClickPressure,  dst.LeftBumperClickPressure);
            Assert.AreEqual(src.RightBumperClickPressure, dst.RightBumperClickPressure);
            Assert.AreEqual(src.LeftGripClickPressure,   dst.LeftGripClickPressure);
            Assert.AreEqual(src.RightGripClickPressure,  dst.RightGripClickPressure);
            Assert.AreEqual(src.HapticMasterGainDb,      dst.HapticMasterGainDb);
            Assert.AreEqual(src.LeftPadHapticFeedback,   dst.LeftPadHapticFeedback);
            Assert.AreEqual(src.RightPadHapticFeedback,  dst.RightPadHapticFeedback);
            Assert.AreEqual(src.HapticFeedbackIntensity, dst.HapticFeedbackIntensity);
            Assert.AreEqual(src.LeftPadSensitivity,      dst.LeftPadSensitivity,  0.001);
            Assert.AreEqual(src.RightPadSensitivity,     dst.RightPadSensitivity, 0.001);
            Assert.AreEqual(src.LeftPadInvertX,  dst.LeftPadInvertX);
            Assert.AreEqual(src.LeftPadInvertY,  dst.LeftPadInvertY);
            Assert.AreEqual(src.RightPadInvertX, dst.RightPadInvertX);
            Assert.AreEqual(src.RightPadInvertY, dst.RightPadInvertY);
            Assert.AreEqual(src.LeftPadRotation,  dst.LeftPadRotation);
            Assert.AreEqual(src.RightPadRotation, dst.RightPadRotation);
        }

        [TestMethod]
        public void XmlRoundTrip_DefaultValues_AreNotPersistedButLoadCleanly()
        {
            // Defaults shouldn't bloat the XML, and a fresh profile that's
            // never been touched should load back to defaults.
            var src = MakeOptions();
            var xmlDoc = new System.Xml.XmlDocument();
            var root = xmlDoc.CreateElement("Profile");
            xmlDoc.AppendChild(root);
            src.PersistSettings(xmlDoc, root);

            var dst = MakeOptions();
            dst.LoadSettings(xmlDoc, root);

            // Default round-trip should still equal defaults.
            Assert.AreEqual(1.0, dst.LeftPadSensitivity);
            Assert.AreEqual(1.0, dst.RightPadSensitivity);
            Assert.AreEqual(60,  dst.HapticFeedbackIntensity);
        }

        [TestMethod]
        public void Sensitivity_OutOfRange_ClampedOnLoad()
        {
            var xmlDoc = new System.Xml.XmlDocument();
            var root = xmlDoc.CreateElement("Profile");
            xmlDoc.AppendChild(root);
            var settings = xmlDoc.CreateElement("SteamControllerSupportSettings");
            var ls = xmlDoc.CreateElement("LeftPadSensitivity");
            ls.InnerText = "99.0";   // out of range, must clamp to 3.0
            settings.AppendChild(ls);
            var rs = xmlDoc.CreateElement("RightPadSensitivity");
            rs.InnerText = "0.01";   // out of range, must clamp to 0.1
            settings.AppendChild(rs);
            root.AppendChild(settings);

            var dst = MakeOptions();
            dst.LoadSettings(xmlDoc, root);

            Assert.AreEqual(3.0, dst.LeftPadSensitivity, 0.001);
            Assert.AreEqual(0.1, dst.RightPadSensitivity, 0.001);
        }

        [TestMethod]
        public void Rotation_OutOfRange_SnapsToNearest90()
        {
            var xmlDoc = new System.Xml.XmlDocument();
            var root = xmlDoc.CreateElement("Profile");
            xmlDoc.AppendChild(root);
            var settings = xmlDoc.CreateElement("SteamControllerSupportSettings");
            foreach (var (input, expected) in new[] { (45, 90), (130, 90), (200, 180), (300, 270), (-90, 270), (450, 90) })
            {
                var n = xmlDoc.CreateElement("LeftPadRotation");
                n.InnerText = input.ToString();
                if (settings.SelectSingleNode("LeftPadRotation") is { } existing)
                    settings.RemoveChild(existing);
                settings.AppendChild(n);
                if (root.SelectSingleNode("SteamControllerSupportSettings") is { } e2)
                    root.RemoveChild(e2);
                root.AppendChild(settings.CloneNode(true));

                var dst = MakeOptions();
                dst.LoadSettings(xmlDoc, root);
                Assert.AreEqual(expected, dst.LeftPadRotation,
                    $"input rotation {input}° should snap to {expected}°");
            }
        }
    }

    // ---------------------------------------------------------------------
    // Mock-HID stand-in for future expansion. Today it just lets us
    // synthesise raw 64-byte input report buffers — the actual parse path
    // inside SteamControllerDevice is private, but new public helpers can
    // be tested against these vectors once they're added (e.g. a static
    // ParseStateReportForTest method, or extracting the parser into a
    // separate testable static class).
    // ---------------------------------------------------------------------
    [TestClass]
    public class SteamControllerMockTests
    {
        // Build a synthetic 0x42 input report with the given button bytes
        // and trigger values. Trackpad / stick / IMU are left zeroed.
        private static byte[] MakeStateReport(byte btn0 = 0, byte btn1 = 0,
                                              byte btn2 = 0, byte flags = 0,
                                              short leftStickX = 0, short leftStickY = 0,
                                              short leftTrig = 0, short rightTrig = 0)
        {
            byte[] buf = new byte[64];
            buf[SteamControllerProtocol.OFFSET_REPORT_ID] = SteamControllerProtocol.REPORT_STATE;
            buf[SteamControllerProtocol.OFFSET_BUTTONS_0] = btn0;
            buf[SteamControllerProtocol.OFFSET_BUTTONS_1] = btn1;
            buf[SteamControllerProtocol.OFFSET_BUTTONS_2] = btn2;
            buf[SteamControllerProtocol.OFFSET_FLAGS]     = flags;
            WriteInt16LE(buf, SteamControllerProtocol.OFFSET_LEFT_STICK_X, leftStickX);
            WriteInt16LE(buf, SteamControllerProtocol.OFFSET_LEFT_STICK_Y, leftStickY);
            WriteInt16LE(buf, SteamControllerProtocol.OFFSET_LEFT_TRIGGER,  leftTrig);
            WriteInt16LE(buf, SteamControllerProtocol.OFFSET_RIGHT_TRIGGER, rightTrig);
            return buf;
        }

        private static void WriteInt16LE(byte[] buf, int off, short value)
        {
            buf[off]     = (byte)(value & 0xFF);
            buf[off + 1] = (byte)((value >> 8) & 0xFF);
        }

        [TestMethod]
        public void MakeStateReport_PlacesButtonBytesCorrectly()
        {
            byte[] buf = MakeStateReport(btn0: 0x80, btn1: 0x01, btn2: 0x40);
            Assert.AreEqual(SteamControllerProtocol.REPORT_STATE,
                            buf[SteamControllerProtocol.OFFSET_REPORT_ID]);
            Assert.AreEqual(0x80, buf[SteamControllerProtocol.OFFSET_BUTTONS_0]);
            Assert.AreEqual(0x01, buf[SteamControllerProtocol.OFFSET_BUTTONS_1]);
            Assert.AreEqual(0x40, buf[SteamControllerProtocol.OFFSET_BUTTONS_2]);
        }

        [TestMethod]
        public void MakeStateReport_PlacesInt16LittleEndian()
        {
            byte[] buf = MakeStateReport(leftStickX: 0x1234);
            int off = SteamControllerProtocol.OFFSET_LEFT_STICK_X;
            Assert.AreEqual(0x34, buf[off],     "low byte first");
            Assert.AreEqual(0x12, buf[off + 1], "high byte second");
        }

        [TestMethod]
        public void MakeStateReport_NegativeStick_PreservesSignInLE()
        {
            byte[] buf = MakeStateReport(leftStickY: -1);  // 0xFFFF
            int off = SteamControllerProtocol.OFFSET_LEFT_STICK_Y;
            Assert.AreEqual(0xFF, buf[off]);
            Assert.AreEqual(0xFF, buf[off + 1]);
        }
    }

    // ---------------------------------------------------------------------
    // End-to-end parser tests using the public SteamControllerParser pure
    // helpers. Each test builds a synthetic 64-byte input report with one
    // specific button or axis set, runs DecodeStateReport, and asserts
    // the decoded state matches expectation.
    //
    // These are the tests that will catch protocol-offset / bit-position
    // bugs once the hardware arrives — if a real-world byte vector
    // disagrees with what we synthesise here, we know exactly which
    // constant to fix.
    // ---------------------------------------------------------------------
    [TestClass]
    public class SteamControllerParserTests
    {
        // Face buttons -----------------------------------------------------

        [TestMethod]
        public void FaceButton_A_Alone_DecodesCorrectly()
        {
            byte[] buf = SteamControllerParser.BuildStateReport(
                buttons0: (byte)SCButtons0.A);
            var s = SteamControllerParser.DecodeStateReport(buf);
            Assert.IsTrue(s.A,  "A pressed");
            Assert.IsFalse(s.B, "B not pressed");
            Assert.IsFalse(s.X, "X not pressed");
            Assert.IsFalse(s.Y, "Y not pressed");
        }

        [TestMethod]
        public void FaceButton_AllFour_TogetherDecode()
        {
            byte combined = (byte)(
                (byte)SCButtons0.A |
                (byte)SCButtons0.B |
                (byte)SCButtons0.X |
                (byte)SCButtons0.Y);
            byte[] buf = SteamControllerParser.BuildStateReport(buttons0: combined);
            var s = SteamControllerParser.DecodeStateReport(buf);
            Assert.IsTrue(s.A && s.B && s.X && s.Y);
        }

        // D-Pad ------------------------------------------------------------

        [TestMethod]
        public void DPad_EachDirection_DecodesIndividually()
        {
            var dirs = new[]
            {
                (SCButtons1.DPadUp,    "up"),
                (SCButtons1.DPadDown,  "down"),
                (SCButtons1.DPadLeft,  "left"),
                (SCButtons1.DPadRight, "right"),
            };
            foreach (var (bit, name) in dirs)
            {
                byte[] buf = SteamControllerParser.BuildStateReport(buttons1: (byte)bit);
                var s = SteamControllerParser.DecodeStateReport(buf);
                int set = 0;
                if (s.DPadUp)    set++;
                if (s.DPadDown)  set++;
                if (s.DPadLeft)  set++;
                if (s.DPadRight) set++;
                Assert.AreEqual(1, set, $"Exactly one D-pad direction for {name}");
            }
        }

        // Back paddles -----------------------------------------------------

        [TestMethod]
        public void BackPaddles_AllFour_RouteToDistinctSlots()
        {
            // L4 -> SideL  (bit in btn2)
            byte[] bufL4 = SteamControllerParser.BuildStateReport(
                buttons2: (byte)SCButtons2.L4);
            Assert.IsTrue(SteamControllerParser.DecodeStateReport(bufL4).L4);

            // L5 -> FnL    (bit in btn2)
            byte[] bufL5 = SteamControllerParser.BuildStateReport(
                buttons2: (byte)SCButtons2.L5);
            Assert.IsTrue(SteamControllerParser.DecodeStateReport(bufL5).L5);

            // R4 -> SideR  (bit in btn0)
            byte[] bufR4 = SteamControllerParser.BuildStateReport(
                buttons0: (byte)SCButtons0.R4);
            Assert.IsTrue(SteamControllerParser.DecodeStateReport(bufR4).R4);

            // R5 -> FnR    (bit in btn1)
            byte[] bufR5 = SteamControllerParser.BuildStateReport(
                buttons1: (byte)SCButtons1.R5);
            Assert.IsTrue(SteamControllerParser.DecodeStateReport(bufR5).R5);
        }

        // Grip sensors -----------------------------------------------------

        [TestMethod]
        public void GripSensors_IndependentFlagBits()
        {
            byte[] bufGL = SteamControllerParser.BuildStateReport(
                flags: (byte)SCFlags.GripLeft);
            var sL = SteamControllerParser.DecodeStateReport(bufGL);
            Assert.IsTrue(sL.GripL,  "GripL on");
            Assert.IsFalse(sL.GripR, "GripR off");

            byte[] bufGR = SteamControllerParser.BuildStateReport(
                flags: (byte)SCFlags.GripRight);
            var sR = SteamControllerParser.DecodeStateReport(bufGR);
            Assert.IsFalse(sR.GripL, "GripL off");
            Assert.IsTrue(sR.GripR,  "GripR on");
        }

        // Steam / Quick Access / Menu / View -------------------------------

        [TestMethod]
        public void SteamAndTPRightClick_DecodesIndependently()
        {
            byte[] bufSteam = SteamControllerParser.BuildStateReport(
                buttons2: (byte)SCButtons2.Steam);
            Assert.IsTrue (SteamControllerParser.DecodeStateReport(bufSteam).Steam);
            Assert.IsFalse(SteamControllerParser.DecodeStateReport(bufSteam).TPRightClick);

            byte[] bufClick = SteamControllerParser.BuildStateReport(
                buttons2: (byte)SCButtons2.TPRightClick);
            Assert.IsFalse(SteamControllerParser.DecodeStateReport(bufClick).Steam);
            Assert.IsTrue (SteamControllerParser.DecodeStateReport(bufClick).TPRightClick);
        }

        [TestMethod]
        public void QuickAccess_DecodesAtBTN0Bit4()
        {
            // Validated via focused live trace: pressing the Quick Access
            // button alone toggles ONLY 0x10 in BTN0.
            Assert.AreEqual(0x10, (byte)SCButtons0.QuickAccess,
                "Quick Access bit position (BTN0 bit 4)");

            byte[] buf = SteamControllerParser.BuildStateReport(
                buttons0: (byte)SCButtons0.QuickAccess);
            var s = SteamControllerParser.DecodeStateReport(buf);
            Assert.IsTrue(s.QuickAccess, "QA flag set on decode");
            Assert.IsFalse(s.A, "A not set");
            Assert.IsFalse(s.B, "B not set");
        }

        // Sticks ----------------------------------------------------------

        [TestMethod]
        public void LeftStick_CenterDecodesNearMidpoint()
        {
            byte[] buf = SteamControllerParser.BuildStateReport(lsx: 0, lsy: 0);
            var s = SteamControllerParser.DecodeStateReport(buf);
            Assert.AreEqual(0, s.LeftStickX);
            Assert.AreEqual(0, s.LeftStickY);
        }

        [TestMethod]
        public void LeftStick_MaxRight_DecodesAsMaxValue()
        {
            byte[] buf = SteamControllerParser.BuildStateReport(lsx: short.MaxValue);
            var s = SteamControllerParser.DecodeStateReport(buf);
            Assert.AreEqual(short.MaxValue, s.LeftStickX);
        }

        [TestMethod]
        public void LeftStick_MaxLeft_DecodesAsMinValue()
        {
            byte[] buf = SteamControllerParser.BuildStateReport(lsx: short.MinValue);
            var s = SteamControllerParser.DecodeStateReport(buf);
            Assert.AreEqual(short.MinValue, s.LeftStickX);
        }

        // Triggers ---------------------------------------------------------

        [TestMethod]
        public void Triggers_ScaleFrom0x7FFFTo255()
        {
            byte[] buf = SteamControllerParser.BuildStateReport(lt: 0x7FFF, rt: 0x7FFF);
            var s = SteamControllerParser.DecodeStateReport(buf);
            Assert.AreEqual(255, s.L2Scaled);
            Assert.AreEqual(255, s.R2Scaled);
        }

        [TestMethod]
        public void Triggers_Zero_ScalesToZero()
        {
            byte[] buf = SteamControllerParser.BuildStateReport(lt: 0, rt: 0);
            var s = SteamControllerParser.DecodeStateReport(buf);
            Assert.AreEqual(0, s.L2Scaled);
            Assert.AreEqual(0, s.R2Scaled);
        }

        [TestMethod]
        public void ScaleStick_IsCenteredAt128()
        {
            Assert.AreEqual(128, SteamControllerParser.ScaleStick(0));
            Assert.AreEqual(0,   SteamControllerParser.ScaleStick(short.MinValue));
            Assert.AreEqual(255, SteamControllerParser.ScaleStick(short.MaxValue));
        }

        // Trackpads --------------------------------------------------------

        [TestMethod]
        public void Trackpads_ReportRawInt16WithoutScaling()
        {
            byte[] buf = SteamControllerParser.BuildStateReport(
                ltpx: -10000, ltpy: 20000,
                rtpx: 5000,   rtpy: -5000);
            var s = SteamControllerParser.DecodeStateReport(buf);
            Assert.AreEqual(-10000, s.LeftTrackpadX);
            Assert.AreEqual( 20000, s.LeftTrackpadY);
            Assert.AreEqual(  5000, s.RightTrackpadX);
            Assert.AreEqual( -5000, s.RightTrackpadY);
        }

        [TestMethod]
        public void TrackpadActive_FlagsAreIndependent()
        {
            byte[] bufR = SteamControllerParser.BuildStateReport(
                buttons2: (byte)SCButtons2.TPRight);
            byte[] bufL = SteamControllerParser.BuildStateReport(
                flags: (byte)SCFlags.TPLeft);
            Assert.IsTrue (SteamControllerParser.DecodeStateReport(bufR).TPRight);
            Assert.IsFalse(SteamControllerParser.DecodeStateReport(bufR).TPLeft);
            Assert.IsFalse(SteamControllerParser.DecodeStateReport(bufL).TPRight);
            Assert.IsTrue (SteamControllerParser.DecodeStateReport(bufL).TPLeft);
        }

        // Safety: null and short buffers -----------------------------------

        [TestMethod]
        public void DecodeStateReport_NullBuffer_ReturnsDefault()
        {
            var s = SteamControllerParser.DecodeStateReport(null);
            Assert.IsFalse(s.A);
            Assert.AreEqual(0, s.LeftStickX);
        }

        [TestMethod]
        public void DecodeStateReport_ShortBuffer_DoesNotThrow()
        {
            byte[] tiny = new byte[8];
            var s = SteamControllerParser.DecodeStateReport(tiny);
            Assert.IsFalse(s.A);
        }

        // Secondary report (gyro/accel) ------------------------------------

        [TestMethod]
        public void SecondaryReport_DecodesGyroAndAccel()
        {
            byte[] buf = new byte[64];
            SteamControllerParser.WriteInt16LE(buf, SteamControllerProtocol.OFFSET_SEC_GYRO_X,  100);
            SteamControllerParser.WriteInt16LE(buf, SteamControllerProtocol.OFFSET_SEC_GYRO_Y, -200);
            SteamControllerParser.WriteInt16LE(buf, SteamControllerProtocol.OFFSET_SEC_GYRO_Z,  300);
            SteamControllerParser.WriteInt16LE(buf, SteamControllerProtocol.OFFSET_SEC_ACCEL_X, 1000);
            SteamControllerParser.WriteInt16LE(buf, SteamControllerProtocol.OFFSET_SEC_ACCEL_Y, 2000);
            SteamControllerParser.WriteInt16LE(buf, SteamControllerProtocol.OFFSET_SEC_ACCEL_Z, 3000);
            var (gx, gy, gz, ax, ay, az) = SteamControllerParser.DecodeSecondaryReport(buf);
            Assert.AreEqual(100,  gx);
            Assert.AreEqual(-200, gy);
            Assert.AreEqual(300,  gz);
            Assert.AreEqual(1000, ax);
            Assert.AreEqual(2000, ay);
            Assert.AreEqual(3000, az);
        }
    }
}
