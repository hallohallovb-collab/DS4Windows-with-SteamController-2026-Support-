/*
DS4Windows
Copyright (C) 2026  DS4Windows contributors

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.
*/

using System;
using DS4Windows.InputDevices.SteamController;

namespace DS4Windows.InputDevices
{
    /// <summary>
    /// Pure-functional decoders for the Steam Controller wire protocol.
    /// Lives in its own file so unit tests can validate every offset and
    /// bit-position against synthetic byte vectors WITHOUT having to
    /// construct a full SteamControllerDevice (which needs a HidDevice
    /// and an HID handle, neither of which exist without hardware).
    ///
    /// Production: SteamControllerDevice.ParseStateReport calls these
    /// helpers so the runtime code path is the SAME as the unit-test
    /// code path — no drift between test and production.
    /// </summary>
    public static class SteamControllerParser
    {
        // -------- Decoded state struct (mirrors the subset of fields we
        //          extract from a 64-byte 0x42 state report). Tests assert
        //          against this. ------------------------------------------
        public struct DecodedState
        {
            public bool A, B, X, Y;
            public bool DPadUp, DPadDown, DPadLeft, DPadRight;
            public bool L1, R1, L3, R3;
            public bool L4, L5, R4, R5;
            public bool GripL, GripR;
            public bool Steam, Menu, View, TPRightClick, QuickAccess;
            public bool TPLeft, TPRight, TPLeftClick;
            public bool RTFull;
            public short LeftStickX, LeftStickY;
            public short RightStickX, RightStickY;
            public short LeftTrigger, RightTrigger;
            public short LeftTrackpadX, LeftTrackpadY;
            public short RightTrackpadX, RightTrackpadY;
            public byte L2Scaled, R2Scaled;
        }

        // -------- Public API ----------------------------------------------

        /// <summary>
        /// Decode a 64-byte 0x42 state report into a DecodedState struct.
        /// Returns default if buf is null or too short — no exceptions.
        /// </summary>
        public static DecodedState DecodeStateReport(byte[] buf)
        {
            var s = default(DecodedState);
            if (buf == null || buf.Length < 30) return s;

            byte b0 = buf[SCProtocol.OFFSET_BUTTONS_0];
            byte b1 = buf[SCProtocol.OFFSET_BUTTONS_1];
            byte b2 = buf[SCProtocol.OFFSET_BUTTONS_2];
            byte fl = buf[SCProtocol.OFFSET_FLAGS];

            // Face
            s.A = (b0 & (byte)SCButtons0.A) != 0;
            s.B = (b0 & (byte)SCButtons0.B) != 0;
            s.X = (b0 & (byte)SCButtons0.X) != 0;
            s.Y = (b0 & (byte)SCButtons0.Y) != 0;
            s.R4          = (b0 & (byte)SCButtons0.R4)          != 0;
            s.R3          = (b0 & (byte)SCButtons0.RSClick)     != 0;
            s.Menu        = (b0 & (byte)SCButtons0.Menu)        != 0;
            s.QuickAccess = (b0 & (byte)SCButtons0.QuickAccess) != 0;

            // D-Pad / bumpers / paddles
            s.DPadUp    = (b1 & (byte)SCButtons1.DPadUp)    != 0;
            s.DPadDown  = (b1 & (byte)SCButtons1.DPadDown)  != 0;
            s.DPadLeft  = (b1 & (byte)SCButtons1.DPadLeft)  != 0;
            s.DPadRight = (b1 & (byte)SCButtons1.DPadRight) != 0;
            s.R1   = (b1 & (byte)SCButtons1.RB)      != 0;
            s.R5   = (b1 & (byte)SCButtons1.R5)      != 0;
            s.L3   = (b1 & (byte)SCButtons1.LSClick) != 0;
            s.View = (b1 & (byte)SCButtons1.View)    != 0;

            // Buttons2 / Steam / paddles / trackpad-right / triggers
            s.Steam       = (b2 & (byte)SCButtons2.Steam)       != 0;
            s.L4          = (b2 & (byte)SCButtons2.L4)          != 0;
            s.L5          = (b2 & (byte)SCButtons2.L5)          != 0;
            s.L1          = (b2 & (byte)SCButtons2.LB)          != 0;
            s.TPRight     = (b2 & (byte)SCButtons2.TPRight)     != 0;
            s.TPRightClick = (b2 & (byte)SCButtons2.TPRightClick) != 0;
            s.RTFull      = (b2 & (byte)SCButtons2.RTFull)      != 0;

            // Flag byte
            s.TPLeft      = (fl & (byte)SCFlags.TPLeft)      != 0;
            s.TPLeftClick = (fl & (byte)SCFlags.TPLeftClick) != 0;
            s.GripL       = (fl & (byte)SCFlags.GripLeft)    != 0;
            s.GripR       = (fl & (byte)SCFlags.GripRight)   != 0;

            // Sticks / triggers / trackpads
            s.LeftStickX   = ReadInt16LE(buf, SCProtocol.OFFSET_LEFT_STICK_X);
            s.LeftStickY   = ReadInt16LE(buf, SCProtocol.OFFSET_LEFT_STICK_Y);
            s.RightStickX  = ReadInt16LE(buf, SCProtocol.OFFSET_RIGHT_STICK_X);
            s.RightStickY  = ReadInt16LE(buf, SCProtocol.OFFSET_RIGHT_STICK_Y);
            s.LeftTrigger  = ReadInt16LE(buf, SCProtocol.OFFSET_LEFT_TRIGGER);
            s.RightTrigger = ReadInt16LE(buf, SCProtocol.OFFSET_RIGHT_TRIGGER);
            s.LeftTrackpadX  = ReadInt16LE(buf, SCProtocol.OFFSET_LEFT_TP_X);
            s.LeftTrackpadY  = ReadInt16LE(buf, SCProtocol.OFFSET_LEFT_TP_Y);
            s.RightTrackpadX = ReadInt16LE(buf, SCProtocol.OFFSET_RIGHT_TP_X);
            s.RightTrackpadY = ReadInt16LE(buf, SCProtocol.OFFSET_RIGHT_TP_Y);
            s.L2Scaled = ScaleTrigger(s.LeftTrigger);
            s.R2Scaled = ScaleTrigger(s.RightTrigger);

            return s;
        }

        /// <summary>
        /// Decode a 64-byte 0x43 secondary-IMU report into raw gyro+accel.
        /// </summary>
        public static (short gx, short gy, short gz, short ax, short ay, short az)
            DecodeSecondaryReport(byte[] buf)
        {
            if (buf == null || buf.Length < SCProtocol.SECONDARY_REPORT_LENGTH)
                return (0, 0, 0, 0, 0, 0);
            short gx = ReadInt16LE(buf, SCProtocol.OFFSET_SEC_GYRO_X);
            short gy = ReadInt16LE(buf, SCProtocol.OFFSET_SEC_GYRO_Y);
            short gz = ReadInt16LE(buf, SCProtocol.OFFSET_SEC_GYRO_Z);
            short ax = ReadInt16LE(buf, SCProtocol.OFFSET_SEC_ACCEL_X);
            short ay = ReadInt16LE(buf, SCProtocol.OFFSET_SEC_ACCEL_Y);
            short az = ReadInt16LE(buf, SCProtocol.OFFSET_SEC_ACCEL_Z);
            return (gx, gy, gz, ax, ay, az);
        }

        /// <summary>
        /// Build a 64-byte synthetic state report for testing. Caller
        /// supplies button bytes + axis values; everything else is zero.
        /// </summary>
        public static byte[] BuildStateReport(
            byte buttons0 = 0, byte buttons1 = 0, byte buttons2 = 0, byte flags = 0,
            short lsx = 0, short lsy = 0, short rsx = 0, short rsy = 0,
            short lt = 0, short rt = 0,
            short ltpx = 0, short ltpy = 0, short rtpx = 0, short rtpy = 0)
        {
            byte[] buf = new byte[64];
            buf[SCProtocol.OFFSET_REPORT_ID] = SCProtocol.REPORT_STATE;
            buf[SCProtocol.OFFSET_BUTTONS_0] = buttons0;
            buf[SCProtocol.OFFSET_BUTTONS_1] = buttons1;
            buf[SCProtocol.OFFSET_BUTTONS_2] = buttons2;
            buf[SCProtocol.OFFSET_FLAGS]     = flags;
            WriteInt16LE(buf, SCProtocol.OFFSET_LEFT_STICK_X,  lsx);
            WriteInt16LE(buf, SCProtocol.OFFSET_LEFT_STICK_Y,  lsy);
            WriteInt16LE(buf, SCProtocol.OFFSET_RIGHT_STICK_X, rsx);
            WriteInt16LE(buf, SCProtocol.OFFSET_RIGHT_STICK_Y, rsy);
            WriteInt16LE(buf, SCProtocol.OFFSET_LEFT_TRIGGER,  lt);
            WriteInt16LE(buf, SCProtocol.OFFSET_RIGHT_TRIGGER, rt);
            WriteInt16LE(buf, SCProtocol.OFFSET_LEFT_TP_X,  ltpx);
            WriteInt16LE(buf, SCProtocol.OFFSET_LEFT_TP_Y,  ltpy);
            WriteInt16LE(buf, SCProtocol.OFFSET_RIGHT_TP_X, rtpx);
            WriteInt16LE(buf, SCProtocol.OFFSET_RIGHT_TP_Y, rtpy);
            return buf;
        }

        // -------- Internal helpers (re-implementations matching the
        //          SteamControllerDevice private versions, so this file
        //          can be tested without referencing the private ones). -

        public static short ReadInt16LE(byte[] buf, int offset)
        {
            if (offset < 0 || offset + 1 >= buf.Length) return 0;
            return (short)((buf[offset + 1] << 8) | buf[offset]);
        }

        public static void WriteInt16LE(byte[] buf, int offset, short value)
        {
            buf[offset]     = (byte)(value & 0xFF);
            buf[offset + 1] = (byte)((value >> 8) & 0xFF);
        }

        public static byte ScaleTrigger(short raw)
        {
            // 0..0x7FFF -> 0..255
            if (raw <= 0) return 0;
            if (raw >= 0x7FFF) return 255;
            return (byte)(raw / 128);
        }

        public static byte ScaleStick(short raw)
        {
            // int16 centered at 0 -> uint8 centered at 128.
            int v = (raw / 256) + 128;
            if (v < 0)   v = 0;
            if (v > 255) v = 255;
            return (byte)v;
        }
    }
}
