/*
DS4Windows
Copyright (C) 2023  Travis Nickles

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
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Serialization;
using DS4Windows.InputDevices;
using DS4WinWPF.DS4Control.DTOXml;

namespace DS4Windows
{
    public class ControlServiceDeviceOptions
    {
        private DS4DeviceOptions dS4DeviceOpts = new DS4DeviceOptions();
        public DS4DeviceOptions DS4DeviceOpts { get => dS4DeviceOpts; }

        private DualSenseDeviceOptions dualSenseOpts = new DualSenseDeviceOptions();
        public DualSenseDeviceOptions DualSenseOpts { get => dualSenseOpts; }

        private SwitchProDeviceOptions switchProDeviceOpts = new SwitchProDeviceOptions();
        public SwitchProDeviceOptions SwitchProDeviceOpts { get => switchProDeviceOpts; }

        private JoyConDeviceOptions joyConDeviceOpts = new JoyConDeviceOptions();
        public JoyConDeviceOptions JoyConDeviceOpts { get => joyConDeviceOpts; }

        private DS3DeviceOptions dS3DeviceOpts = new DS3DeviceOptions();
        public DS3DeviceOptions DS3DeviceOpts { get => dS3DeviceOpts; }

        private SteamControllerDeviceOptions steamControllerDeviceOpts = new SteamControllerDeviceOptions();
        public SteamControllerDeviceOptions SteamControllerDeviceOpts { get => steamControllerDeviceOpts; }

        private bool verboseLogMessages;
        public bool VerboseLogMessages { get => verboseLogMessages; set => verboseLogMessages = value; }

        public ControlServiceDeviceOptions()
        {
            // If enabled then DS4Windows shows additional log messages when a gamepad is connected (may be useful to diagnose connection problems).
            // This option is not persistent (ie. not saved into config files), so if enabled then it is reset back to FALSE when DS4Windows is restarted.
            verboseLogMessages = false;
        }
    }

    public abstract class ControllerOptionsStore
    {
        protected InputDeviceType deviceType;
        public InputDeviceType DeviceType { get => deviceType; }

        public ControllerOptionsStore(InputDeviceType deviceType)
        {
            this.deviceType = deviceType;
        }

        public virtual void PersistSettings(XmlDocument xmlDoc, XmlNode node)
        {
        }

        public virtual void LoadSettings(XmlDocument xmlDoc, XmlNode node)
        {
        }
    }

    public class DS4DeviceOptions
    {
        public const bool DEFAULT_ENABLE = true;
        private bool enabled = DEFAULT_ENABLE;
        public bool Enabled
        {
            get => enabled;
            set
            {
                if (enabled == value) return;
                enabled = value;
                EnabledChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler EnabledChanged;
    }

    public class DS3DeviceOptions
    {
        public const bool DEFAULT_ENABLE = false;
        private bool enabled = DEFAULT_ENABLE;
        public bool Enabled
        {
            get => enabled;
            set
            {
                if (enabled == value) return;
                enabled = value;
                EnabledChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler EnabledChanged;
    }

    public class DS4ControllerOptions : ControllerOptionsStore
    {
        public const string XML_ELEMENT_NAME = "DS4SupportSettings";
        private bool copyCatController;
        public bool IsCopyCat
        {
            get => copyCatController;
            set
            {
                if (copyCatController == value) return;
                copyCatController = value;
                IsCopyCatChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler IsCopyCatChanged;

        public DS4ControllerOptions(InputDeviceType deviceType) : base(deviceType)
        {
        }

        public override void PersistSettings(XmlDocument xmlDoc, XmlNode node)
        {
            string testStr = string.Empty;
            XmlSerializer serializer = new XmlSerializer(typeof(DS4ControllerOptsDTO));

            using (Utf8StringWriter strWriter = new Utf8StringWriter())
            {
                using XmlWriter xmlWriter = XmlWriter.Create(strWriter,
                    new XmlWriterSettings()
                    {
                        Encoding = Encoding.UTF8,
                        Indent = false,
                        OmitXmlDeclaration = true, // only partial XML with no declaration
                    });

                // Write root element and children
                DS4ControllerOptsDTO dto = new DS4ControllerOptsDTO();
                dto.MapFrom(this);
                // Omit xmlns:xsi and xmlns:xsd from output
                serializer.Serialize(xmlWriter, dto,
                    new XmlSerializerNamespaces(new[] { XmlQualifiedName.Empty }));
                xmlWriter.Flush();
                xmlWriter.Close();

                testStr = strWriter.ToString();
                //Trace.WriteLine("TEST OUTPUT");
                //Trace.WriteLine(testStr);
            }

            XmlNode tempDS4Node = xmlDoc.CreateDocumentFragment();
            tempDS4Node.InnerXml = testStr;

            XmlNode tempOptsNode = node.SelectSingleNode(XML_ELEMENT_NAME);
            if (tempOptsNode != null)
            {
                node.RemoveChild(tempOptsNode);
            }

            tempOptsNode = tempDS4Node;
            node.AppendChild(tempOptsNode);
        }

        public override void LoadSettings(XmlDocument xmlDoc, XmlNode node)
        {
            XmlSerializer serializer = new XmlSerializer(typeof(DS4ControllerOptsDTO));
            XmlNode baseNode = node.SelectSingleNode(XML_ELEMENT_NAME);
            if (baseNode == null)
                return;

            try
            {
                using var stringReader = new StringReader(baseNode.OuterXml);
                using var xmlReader = XmlReader.Create(stringReader);
                DS4ControllerOptsDTO dto = serializer.Deserialize(xmlReader) as DS4ControllerOptsDTO;
                dto.MapTo(this);
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    public class DualSenseDeviceOptions
    {
        public const bool DEFAULT_ENABLE = false;
        private bool enabled = DEFAULT_ENABLE;
        public bool Enabled
        {
            get => enabled;
            set
            {
                if (enabled == value) return;
                enabled = value;
                EnabledChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler EnabledChanged;
    }

    public class DualSenseControllerOptions : ControllerOptionsStore
    {
        public const string XML_ELEMENT_NAME = "DualSenseSupportSettings";

        public enum LEDBarMode : ushort
        {
            Off,
            MultipleControllers,
            BatteryPercentage,
            On,
        }

        public enum MuteLEDMode : ushort
        {
            Off,
            On,
            Pulse
        }

        private LEDBarMode ledMode = LEDBarMode.MultipleControllers;
        public LEDBarMode LedMode
        {
            get => ledMode;
            set
            {
                if (ledMode == value) return;
                ledMode = value;
                LedModeChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler LedModeChanged;

        private MuteLEDMode muteLedMode = MuteLEDMode.Off;
        public MuteLEDMode MuteLedMode
        {
            get => muteLedMode;
            set
            {
                if (muteLedMode == value) return;
                muteLedMode = value;
                MuteLedModeChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler MuteLedModeChanged;

        public DualSenseControllerOptions(InputDeviceType deviceType) :
            base(deviceType)
        {
        }

        public override void PersistSettings(XmlDocument xmlDoc, XmlNode node)
        {
            string testStr = string.Empty;
            XmlSerializer serializer = new XmlSerializer(typeof(DualSenseControllerOptsDTO));

            using (Utf8StringWriter strWriter = new Utf8StringWriter())
            {
                using XmlWriter xmlWriter = XmlWriter.Create(strWriter,
                    new XmlWriterSettings()
                    {
                        Encoding = Encoding.UTF8,
                        Indent = false,
                        OmitXmlDeclaration = true, // only partial XML with no declaration
                    });

                // Write root element and children
                DualSenseControllerOptsDTO dto = new DualSenseControllerOptsDTO();
                dto.MapFrom(this);
                // Omit xmlns:xsi and xmlns:xsd from output
                serializer.Serialize(xmlWriter, dto,
                    new XmlSerializerNamespaces(new[] { XmlQualifiedName.Empty }));
                xmlWriter.Flush();
                xmlWriter.Close();

                testStr = strWriter.ToString();
                //Trace.WriteLine("TEST OUTPUT");
                //Trace.WriteLine(testStr);
            }

            XmlNode tempDSNode = xmlDoc.CreateDocumentFragment();
            tempDSNode.InnerXml = testStr;

            XmlNode tempOptsNode = node.SelectSingleNode(XML_ELEMENT_NAME);
            if (tempOptsNode != null)
            {
                node.RemoveChild(tempOptsNode);
            }

            tempOptsNode = tempDSNode;
            node.AppendChild(tempOptsNode);
        }

        public override void LoadSettings(XmlDocument xmlDoc, XmlNode node)
        {
            XmlSerializer serializer = new XmlSerializer(typeof(DualSenseControllerOptsDTO));
            XmlNode baseNode = node.SelectSingleNode(XML_ELEMENT_NAME);
            if (baseNode == null)
                return;

            try
            {
                using var stringReader = new StringReader(baseNode.OuterXml);
                using var xmlReader = XmlReader.Create(stringReader);
                DualSenseControllerOptsDTO dto = serializer.Deserialize(xmlReader) as DualSenseControllerOptsDTO;
                dto.MapTo(this);
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    public class SwitchProDeviceOptions
    {
        public const bool DEFAULT_ENABLE = false;
        private bool enabled = DEFAULT_ENABLE;
        public bool Enabled
        {
            get => enabled;
            set
            {
                if (enabled == value) return;
                enabled = value;
                EnabledChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler EnabledChanged;
    }

    public class SwitchProControllerOptions : ControllerOptionsStore
    {
        public const string XML_ELEMENT_NAME = "SwitchProSupportSettings";

        private bool enableHomeLED = true;
        public bool EnableHomeLED
        {
            get => enableHomeLED;
            set
            {
                if (enableHomeLED == value) return;
                enableHomeLED = value;
                EnableHomeLEDChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler EnableHomeLEDChanged;

        public SwitchProControllerOptions(InputDeviceType deviceType) : base(deviceType)
        {
        }

        public override void PersistSettings(XmlDocument xmlDoc, XmlNode node)
        {
            string testStr = string.Empty;
            XmlSerializer serializer = new XmlSerializer(typeof(SwitchProControllerOptsDTO));

            using (Utf8StringWriter strWriter = new Utf8StringWriter())
            {
                using XmlWriter xmlWriter = XmlWriter.Create(strWriter,
                    new XmlWriterSettings()
                    {
                        Encoding = Encoding.UTF8,
                        Indent = false,
                        OmitXmlDeclaration = true, // only partial XML with no declaration
                    });

                // Write root element and children
                SwitchProControllerOptsDTO dto = new SwitchProControllerOptsDTO();
                dto.MapFrom(this);
                // Omit xmlns:xsi and xmlns:xsd from output
                serializer.Serialize(xmlWriter, dto,
                    new XmlSerializerNamespaces(new[] { XmlQualifiedName.Empty }));
                xmlWriter.Flush();
                xmlWriter.Close();

                testStr = strWriter.ToString();
                //Trace.WriteLine("TEST OUTPUT");
                //Trace.WriteLine(testStr);
            }

            XmlNode tempSwitchProNode = xmlDoc.CreateDocumentFragment();
            tempSwitchProNode.InnerXml = testStr;

            XmlNode tempOptsNode = node.SelectSingleNode(XML_ELEMENT_NAME);
            if (tempOptsNode != null)
            {
                node.RemoveChild(tempOptsNode);
            }

            tempOptsNode = tempSwitchProNode;
            node.AppendChild(tempOptsNode);
        }

        public override void LoadSettings(XmlDocument xmlDoc, XmlNode node)
        {
            XmlSerializer serializer = new XmlSerializer(typeof(SwitchProControllerOptsDTO));
            XmlNode baseNode = node.SelectSingleNode(XML_ELEMENT_NAME);
            if (baseNode == null)
                return;

            try
            {
                using var stringReader = new StringReader(baseNode.OuterXml);
                using var xmlReader = XmlReader.Create(stringReader);
                SwitchProControllerOptsDTO dto = serializer.Deserialize(xmlReader) as SwitchProControllerOptsDTO;
                dto.MapTo(this);
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    public class JoyConDeviceOptions
    {
        public const bool DEFAULT_ENABLE = false;
        private bool enabled = DEFAULT_ENABLE;
        public bool Enabled
        {
            get => enabled;
            set
            {
                if (enabled == value) return;
                enabled = value;
                EnabledChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler EnabledChanged;

        public enum LinkMode : ushort
        {
            Split,
            Joined,
        }

        public const LinkMode LINK_MODE_DEFAULT = LinkMode.Joined;
        private LinkMode linkedMode = LINK_MODE_DEFAULT;
        public LinkMode LinkedMode
        {
            get => linkedMode;
            set
            {
                if (linkedMode == value) return;
                linkedMode = value;
            }
        }

        public enum JoinedGyroProvider : ushort
        {
            JoyConL,
            JoyConR,
        }

        private JoinedGyroProvider joinGyroProv = JoinedGyroProvider.JoyConR;
        public JoinedGyroProvider JoinGyroProv
        {
            get => joinGyroProv;
            set
            {
                if (joinGyroProv == value) return;
                joinGyroProv = value;
            }
        }
    }

    public class JoyConControllerOptions : ControllerOptionsStore
    {
        public const string XML_ELEMENT_NAME = "JoyConSupportSettings";

        private bool enableHomeLED = true;
        public bool EnableHomeLED
        {
            get => enableHomeLED;
            set
            {
                if (enableHomeLED == value) return;
                enableHomeLED = value;
                EnableHomeLEDChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler EnableHomeLEDChanged;

        public JoyConControllerOptions(InputDeviceType deviceType) :
            base(deviceType)
        {
        }

        public override void PersistSettings(XmlDocument xmlDoc, XmlNode node)
        {
            string testStr = string.Empty;
            XmlSerializer serializer = new XmlSerializer(typeof(JoyConControllerOptsDTO));

            using (Utf8StringWriter strWriter = new Utf8StringWriter())
            {
                using XmlWriter xmlWriter = XmlWriter.Create(strWriter,
                    new XmlWriterSettings()
                    {
                        Encoding = Encoding.UTF8,
                        Indent = false,
                        OmitXmlDeclaration = true, // only partial XML with no declaration
                    });

                // Write root element and children
                JoyConControllerOptsDTO dto = new JoyConControllerOptsDTO();
                dto.MapFrom(this);
                // Omit xmlns:xsi and xmlns:xsd from output
                serializer.Serialize(xmlWriter, dto,
                    new XmlSerializerNamespaces(new[] { XmlQualifiedName.Empty }));
                xmlWriter.Flush();
                xmlWriter.Close();

                testStr = strWriter.ToString();
                //Trace.WriteLine("TEST OUTPUT");
                //Trace.WriteLine(testStr);
            }

            XmlNode tempJoyConNode = xmlDoc.CreateDocumentFragment();
            tempJoyConNode.InnerXml = testStr;

            XmlNode tempOptsNode = node.SelectSingleNode(XML_ELEMENT_NAME);
            if (tempOptsNode != null)
            {
                node.RemoveChild(tempOptsNode);
            }

            tempOptsNode = tempJoyConNode;
            node.AppendChild(tempOptsNode);
        }

        public override void LoadSettings(XmlDocument xmlDoc, XmlNode node)
        {
            XmlSerializer serializer = new XmlSerializer(typeof(JoyConControllerOptsDTO));
            XmlNode baseNode = node.SelectSingleNode(XML_ELEMENT_NAME);
            if (baseNode == null)
                return;

            try
            {
                using var stringReader = new StringReader(baseNode.OuterXml);
                using var xmlReader = XmlReader.Create(stringReader);
                JoyConControllerOptsDTO dto = serializer.Deserialize(xmlReader) as JoyConControllerOptsDTO;
                dto.MapTo(this);
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    public class SteamControllerDeviceOptions
    {
        // Steam Controller support is opt-in by default. The vendor HID
        // interface (usage page 0xFF00) on a Valve VID device should not be
        // touched unless the user has explicitly turned on this support.
        public const bool DEFAULT_ENABLE = false;
        private bool enabled = DEFAULT_ENABLE;
        public bool Enabled
        {
            get => enabled;
            set
            {
                if (enabled == value) return;
                enabled = value;
                EnabledChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler EnabledChanged;
    }

    public class SteamControllerOptions : ControllerOptionsStore
    {
        public const string XML_ELEMENT_NAME = "SteamControllerSupportSettings";

        // -----------------------------------------------------------------
        // Per-profile trackpad behavior. Mode applies to each pad separately.
        //   Mouse           — pad acts as a mouse (relative cursor delta)
        //   RightStick      — pad maps to the right analog stick
        //   DPad            — pad acts as a digital 4-way Dpad
        //   Touchpad        — pad is exposed via the existing DS4 touchpad
        //                     pipeline (use this if you want to forward to
        //                     a DualSense-style virtual touchpad).
        // -----------------------------------------------------------------
        public enum TrackpadMode : ushort
        {
            Mouse,
            RightStick,
            DPad,
            Touchpad,
            ScrollWheel,   // swipe = scroll, hard-click = middle mouse button
        }

        public const TrackpadMode DEFAULT_RIGHT_TRACKPAD_MODE = TrackpadMode.Mouse;
        public const TrackpadMode DEFAULT_LEFT_TRACKPAD_MODE  = TrackpadMode.RightStick;

        private TrackpadMode rightTrackpadMode = DEFAULT_RIGHT_TRACKPAD_MODE;
        public TrackpadMode RightTrackpadMode
        {
            get => rightTrackpadMode;
            set
            {
                if (rightTrackpadMode == value) return;
                rightTrackpadMode = value;
                RightTrackpadModeChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler RightTrackpadModeChanged;

        private TrackpadMode leftTrackpadMode = DEFAULT_LEFT_TRACKPAD_MODE;
        public TrackpadMode LeftTrackpadMode
        {
            get => leftTrackpadMode;
            set
            {
                if (leftTrackpadMode == value) return;
                leftTrackpadMode = value;
                LeftTrackpadModeChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler LeftTrackpadModeChanged;

        // -----------------------------------------------------------------
        // Click-pressure thresholds (per-pad / per-bumper / per-grip).
        // uint16 0..65535. The default 0 means "use firmware default" —
        // setting these forwards to SETTING_*_CLICK_PRESSURE in the device.
        // -----------------------------------------------------------------
        public ushort LeftPadClickPressure  { get; set; } = 0;
        public ushort RightPadClickPressure { get; set; } = 0;
        public ushort LeftBumperClickPressure  { get; set; } = 0;
        public ushort RightBumperClickPressure { get; set; } = 0;
        public ushort LeftGripClickPressure  { get; set; } = 0;
        public ushort RightGripClickPressure { get; set; } = 0;

        // Haptic master gain in dB (signed; range -24..+6 per Linux driver).
        // 0 = neutral.
        public sbyte HapticMasterGainDb { get; set; } = 0;

        // Trackpad-as-mouse "scroll-wheel click" haptic feedback toggles.
        // When the pad is in Mouse mode and the toggle is on, the device
        // emits short haptic pulses at fixed movement intervals so the
        // user feels a tactile "tick" while scrolling.
        // Default ON — Steam Input fires HapticPulse ticks on touchpad
        // motion, which is what makes the pads "feel" tactile under your
        // thumb. Most users expect this behaviour out of the box.
        public bool LeftPadHapticFeedback  { get; set; } = true;
        public bool RightPadHapticFeedback { get; set; } = true;
        public byte HapticFeedbackIntensity { get; set; } = 60;  // 0..127 (-24 dB..+0)

        // Verified-path haptic intensity for the 2026 Triton trackpad LRAs.
        // Drives the 0x81 MsgHapticPulse gain field (0..100 → 0..0xFFFF).
        // The legacy HapticFeedbackIntensity above is a no-op on Triton
        // hardware (firmware ignores 0x8F gain) so this is the value that
        // actually controls how hard the trackpads thunk for clicks +
        // scroll detents. 100 = max LRA excursion.
        public byte TrackpadHapticIntensity { get; set; } = 90; // 0..100
        // Separate intensity for scroll-detent ticks on the left pad
        // (and any other scroll-haptic surface). 0..100, drives the same
        // 0x81 gain field but only for scroll-tick events.
        public byte ScrollHapticIntensity { get; set; } = 60;  // 0..100

        // Faked "trigger haptic": the Triton has NO dedicated trigger
        // motors (verified by iFixit teardowns + SDL source). The trigger
        // buzz the user perceives in Steam Big Picture is grip-rumble
        // bleeding through the rigid plastic chassis into the trigger
        // finger. We can replicate that effect by firing short grip pulses
        // on trigger threshold crossings (25/50/75/100 %). Default OFF so
        // it's opt-in.
        public bool TriggerThresholdHaptic { get; set; } = false;
        public byte TriggerHapticIntensity { get; set; } = 60;  // 0..100
        // Also gates the touch-begin "tactile click illusion" pulse and
        // the click release pulse. Default on; toggles for users who find
        // the constant micro-pulses on first contact distracting.
        public bool TrackpadTouchBeginHaptic { get; set; } = true;
        public bool TrackpadClickReleaseHaptic { get; set; } = true;

        // Long-press Quick Access (>=3s) to toggle both trackpads OFF.
        // Another 3s long-press re-enables. Useful to prevent accidental
        // palm/grip touches from moving cursor or firing virtual touchpad
        // events while playing. Default ON — set false to disable the
        // binding entirely (user can still bind Quick Access manually).
        public bool QuickAccessLongPressDisablesPads { get; set; } = true;
        public ushort QuickAccessLongPressMs { get; set; } = 3000;
        // If true, the runtime "pads disabled" state survives DS4Windows
        // restarts: the toggle is written back to the profile XML every
        // time the user long-presses Quick Access. Default false so a
        // restart always gives you working pads.
        public bool RememberTrackpadsDisabledState { get; set; } = false;
        public bool TrackpadsDisabledRuntimeState { get; set; } = false;

        // Auto-Pause: when BOTH grip sensors transition from held→released
        // (user put the controller down), fire a configured button — typical
        // setup is Options/Start so the game pauses. When user picks the
        // controller back up (released→held), fire it again to unpause.
        // TriggerMode chooses which transition direction fires.
        public enum AutoPauseTriggerMode : byte
        {
            Disabled       = 0,
            OnReleaseOnly  = 1,   // only when controller is put down
            OnGrabOnly     = 2,   // only when picked up
            OnBoth         = 3,   // toggle on either direction
        }
        public AutoPauseTriggerMode AutoPauseMode { get; set; } = AutoPauseTriggerMode.Disabled;
        // Which DS4Controls slot to "tap" when the trigger fires. Default
        // Options (Start) — the universal Pause button on most games.
        public DS4Controls AutoPauseButton { get; set; } = DS4Controls.Options;
        // Debounce: minimum ms both grips must stay in the new state before
        // we fire. Prevents finger re-adjustments from spamming pauses.
        public ushort AutoPauseDebounceMs { get; set; } = 400;
        // How long to hold the virtual button press (ms).
        public ushort AutoPauseHoldMs { get; set; } = 80;

        // -----------------------------------------------------------------
        // Per-trackpad fine-tuning. Applied INSIDE ApplyTrackpad — the raw
        // int16 sample is rotated, optionally inverted on each axis, then
        // scaled by sensitivity before being fed into the chosen output
        // mode (Mouse / RightStick / DPad / Touchpad).
        //
        // Sensitivity defaults to 1.0 (= unchanged). Range 0.1..3.0.
        // Rotation: 0/90/180/270 degrees, integer for clean persistence.
        // -----------------------------------------------------------------
        public double LeftPadSensitivity  { get; set; } = 1.0;
        public double RightPadSensitivity { get; set; } = 1.0;
        public bool LeftPadInvertX  { get; set; } = false;
        public bool LeftPadInvertY  { get; set; } = false;
        public bool RightPadInvertX { get; set; } = false;
        public bool RightPadInvertY { get; set; } = false;
        public int LeftPadRotation  { get; set; } = 0;    // 0 / 90 / 180 / 270
        public int RightPadRotation { get; set; } = 0;

        // -----------------------------------------------------------------
        // Trackpad gestures. Recognised on top of the chosen trackpad mode.
        // All optional; off by default to preserve the original Lizard /
        // SteamlessController feel for users who don't want gestures.
        //
        //   TapToClick: a short touch-then-release within TAP_MAX_MS that
        //               didn't move more than TAP_MAX_MOVE counts is
        //               reported as a touchpad-button press.
        //   DoubleTap : two TapToClick in <DOUBLE_TAP_MAX_MS = sustained
        //               TouchButton hold (drag-style).
        //   SwipeTo*  : edge-to-edge swipe in 350 ms or less fires the
        //               existing DS4 SwipeUp/Down/Left/Right virtual
        //               buttons, so the user can bind them to anything.
        //   ClickOutlineOnly: hard click only registers when finger is
        //                     near the trackpad rim (>= 80% radius). Cuts
        //                     accidental clicks for users who rest a
        //                     finger in the middle.
        //   BothPadsTrigger: when both pads are touched simultaneously
        //                    for >= 100 ms, fires the Mute control as an
        //                    extra special-action trigger.
        // -----------------------------------------------------------------
        public bool RightPadTapToClick  { get; set; } = false;
        public bool RightPadSwipeEnabled { get; set; } = false;
        public bool LeftPadTapToClick   { get; set; } = false;
        public bool LeftPadSwipeEnabled  { get; set; } = false;
        public bool RightPadClickOutlineOnly { get; set; } = false;
        public bool LeftPadClickOutlineOnly  { get; set; } = false;
        public bool BothPadsTrigger { get; set; } = false;

        // Diagnostic verbose-log toggle. When true, SteamControllerDevice
        // dumps a one-line summary of every Nth input report to the log —
        // useful for protocol validation against live hardware without
        // having to open the diagnostics panel.
        public bool VerboseLog { get; set; } = false;

        // -----------------------------------------------------------------
        // Power management — mirrors Linux SETTING_SLEEP_INACTIVITY_TIMEOUT
        // and SETTING_STEAM_WATCHDOG_ENABLE. Both stored on-device, applied
        // via the existing settings batch.
        //   SleepInactivitySec: minutes of no input before the wireless
        //     controller powers off. 0 = use firmware default. 1..60.
        //   SteamWatchdog: when true, long-pressing Steam (~10s) resets
        //     the controller. Set false if you've bound Steam to a hold
        //     action and don't want accidental resets.
        // -----------------------------------------------------------------
        public ushort SleepInactivityTimeoutSec { get; set; } = 0;       // 0 = firmware default
        public bool   SteamWatchdogEnabled      { get; set; } = true;    // firmware default ON

        /// <summary>
        /// Reset every Steam-Controller-specific option to its default
        /// value. Profile bindings and other controllers' settings are
        /// untouched. Used by the "Reset Steam Controller section" UI
        /// button in the device-options dialog.
        /// </summary>
        public void ResetToDefaults()
        {
            rightTrackpadMode = DEFAULT_RIGHT_TRACKPAD_MODE;
            leftTrackpadMode  = DEFAULT_LEFT_TRACKPAD_MODE;
            LeftPadClickPressure   = 0;
            RightPadClickPressure  = 0;
            LeftBumperClickPressure  = 0;
            RightBumperClickPressure = 0;
            LeftGripClickPressure  = 0;
            RightGripClickPressure = 0;
            HapticMasterGainDb = 0;
            LeftPadHapticFeedback  = true;
            RightPadHapticFeedback = true;
            HapticFeedbackIntensity = 60;
            TrackpadHapticIntensity = 90;
            ScrollHapticIntensity = 60;
            TriggerThresholdHaptic = false;
            TriggerHapticIntensity = 60;
            TrackpadTouchBeginHaptic = true;
            TrackpadClickReleaseHaptic = true;
            QuickAccessLongPressDisablesPads = true;
            QuickAccessLongPressMs = 3000;
            RememberTrackpadsDisabledState = false;
            TrackpadsDisabledRuntimeState  = false;
            AutoPauseMode = AutoPauseTriggerMode.Disabled;
            AutoPauseButton = DS4Controls.Options;
            AutoPauseDebounceMs = 400;
            AutoPauseHoldMs = 80;
            LeftPadSensitivity  = 1.0;
            RightPadSensitivity = 1.0;
            LeftPadInvertX  = false;
            LeftPadInvertY  = false;
            RightPadInvertX = false;
            RightPadInvertY = false;
            LeftPadRotation  = 0;
            RightPadRotation = 0;
            RightPadTapToClick  = false;
            LeftPadTapToClick   = false;
            RightPadSwipeEnabled = false;
            LeftPadSwipeEnabled  = false;
            RightPadClickOutlineOnly = false;
            LeftPadClickOutlineOnly  = false;
            BothPadsTrigger = false;
            VerboseLog = false;
            SleepInactivityTimeoutSec = 0;
            SteamWatchdogEnabled = true;
            RightTrackpadModeChanged?.Invoke(this, EventArgs.Empty);
            LeftTrackpadModeChanged?.Invoke(this, EventArgs.Empty);
        }

        public SteamControllerOptions(InputDeviceType deviceType) : base(deviceType)
        {
        }

        public override void PersistSettings(XmlDocument xmlDoc, XmlNode node)
        {
            XmlNode existing = node.SelectSingleNode(XML_ELEMENT_NAME);
            if (existing != null) node.RemoveChild(existing);

            XmlElement root = xmlDoc.CreateElement(XML_ELEMENT_NAME);
            AppendChild(xmlDoc, root, "RightTrackpadMode", rightTrackpadMode.ToString());
            AppendChild(xmlDoc, root, "LeftTrackpadMode",  leftTrackpadMode.ToString());

            // Click pressures (only persist when non-zero so we don't bloat
            // existing profiles that never touched them).
            if (LeftPadClickPressure    != 0) AppendChild(xmlDoc, root, "LeftPadClickPressure",    LeftPadClickPressure.ToString());
            if (RightPadClickPressure   != 0) AppendChild(xmlDoc, root, "RightPadClickPressure",   RightPadClickPressure.ToString());
            if (LeftBumperClickPressure != 0) AppendChild(xmlDoc, root, "LeftBumperClickPressure", LeftBumperClickPressure.ToString());
            if (RightBumperClickPressure!= 0) AppendChild(xmlDoc, root, "RightBumperClickPressure",RightBumperClickPressure.ToString());
            if (LeftGripClickPressure   != 0) AppendChild(xmlDoc, root, "LeftGripClickPressure",   LeftGripClickPressure.ToString());
            if (RightGripClickPressure  != 0) AppendChild(xmlDoc, root, "RightGripClickPressure",  RightGripClickPressure.ToString());

            if (HapticMasterGainDb != 0)
                AppendChild(xmlDoc, root, "HapticMasterGainDb", HapticMasterGainDb.ToString());

            if (LeftPadHapticFeedback)
                AppendChild(xmlDoc, root, "LeftPadHapticFeedback", "true");
            if (RightPadHapticFeedback)
                AppendChild(xmlDoc, root, "RightPadHapticFeedback", "true");
            if (HapticFeedbackIntensity != 60)
                AppendChild(xmlDoc, root, "HapticFeedbackIntensity", HapticFeedbackIntensity.ToString());
            if (TrackpadHapticIntensity != 90)
                AppendChild(xmlDoc, root, "TrackpadHapticIntensity", TrackpadHapticIntensity.ToString());
            if (ScrollHapticIntensity != 60)
                AppendChild(xmlDoc, root, "ScrollHapticIntensity", ScrollHapticIntensity.ToString());
            if (TriggerThresholdHaptic)
                AppendChild(xmlDoc, root, "TriggerThresholdHaptic", "true");
            if (TriggerHapticIntensity != 60)
                AppendChild(xmlDoc, root, "TriggerHapticIntensity", TriggerHapticIntensity.ToString());
            if (!TrackpadTouchBeginHaptic)
                AppendChild(xmlDoc, root, "TrackpadTouchBeginHaptic", "false");
            if (!TrackpadClickReleaseHaptic)
                AppendChild(xmlDoc, root, "TrackpadClickReleaseHaptic", "false");
            if (!QuickAccessLongPressDisablesPads)
                AppendChild(xmlDoc, root, "QuickAccessLongPressDisablesPads", "false");
            if (QuickAccessLongPressMs != 3000)
                AppendChild(xmlDoc, root, "QuickAccessLongPressMs", QuickAccessLongPressMs.ToString());
            if (RememberTrackpadsDisabledState)
                AppendChild(xmlDoc, root, "RememberTrackpadsDisabledState", "true");
            if (TrackpadsDisabledRuntimeState)
                AppendChild(xmlDoc, root, "TrackpadsDisabledRuntimeState", "true");
            if (AutoPauseMode != AutoPauseTriggerMode.Disabled)
                AppendChild(xmlDoc, root, "AutoPauseMode", AutoPauseMode.ToString());
            if (AutoPauseButton != DS4Controls.Options)
                AppendChild(xmlDoc, root, "AutoPauseButton", AutoPauseButton.ToString());
            if (AutoPauseDebounceMs != 400)
                AppendChild(xmlDoc, root, "AutoPauseDebounceMs", AutoPauseDebounceMs.ToString());
            if (AutoPauseHoldMs != 80)
                AppendChild(xmlDoc, root, "AutoPauseHoldMs", AutoPauseHoldMs.ToString());

            // Per-trackpad fine-tuning. Only persist non-default values.
            if (LeftPadSensitivity  != 1.0) AppendChild(xmlDoc, root, "LeftPadSensitivity",  LeftPadSensitivity.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (RightPadSensitivity != 1.0) AppendChild(xmlDoc, root, "RightPadSensitivity", RightPadSensitivity.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (LeftPadInvertX)  AppendChild(xmlDoc, root, "LeftPadInvertX",  "true");
            if (LeftPadInvertY)  AppendChild(xmlDoc, root, "LeftPadInvertY",  "true");
            if (RightPadInvertX) AppendChild(xmlDoc, root, "RightPadInvertX", "true");
            if (RightPadInvertY) AppendChild(xmlDoc, root, "RightPadInvertY", "true");
            if (LeftPadRotation  != 0) AppendChild(xmlDoc, root, "LeftPadRotation",  LeftPadRotation.ToString());
            if (RightPadRotation != 0) AppendChild(xmlDoc, root, "RightPadRotation", RightPadRotation.ToString());

            // Gesture toggles — only persist when enabled.
            if (RightPadTapToClick)        AppendChild(xmlDoc, root, "RightPadTapToClick",  "true");
            if (LeftPadTapToClick)         AppendChild(xmlDoc, root, "LeftPadTapToClick",   "true");
            if (RightPadSwipeEnabled)      AppendChild(xmlDoc, root, "RightPadSwipeEnabled", "true");
            if (LeftPadSwipeEnabled)       AppendChild(xmlDoc, root, "LeftPadSwipeEnabled",  "true");
            if (RightPadClickOutlineOnly)  AppendChild(xmlDoc, root, "RightPadClickOutlineOnly", "true");
            if (LeftPadClickOutlineOnly)   AppendChild(xmlDoc, root, "LeftPadClickOutlineOnly",  "true");
            if (BothPadsTrigger)           AppendChild(xmlDoc, root, "BothPadsTrigger", "true");
            if (VerboseLog)                AppendChild(xmlDoc, root, "VerboseLog", "true");

            if (SleepInactivityTimeoutSec != 0)
                AppendChild(xmlDoc, root, "SleepInactivityTimeoutSec", SleepInactivityTimeoutSec.ToString());
            if (!SteamWatchdogEnabled)
                AppendChild(xmlDoc, root, "SteamWatchdogEnabled", "false");

            node.AppendChild(root);
        }

        public override void LoadSettings(XmlDocument xmlDoc, XmlNode node)
        {
            XmlNode baseNode = node.SelectSingleNode(XML_ELEMENT_NAME);
            if (baseNode == null) return;

            string raw;
            if (TryRead(baseNode, "RightTrackpadMode", out raw) && Enum.TryParse(raw, out TrackpadMode rm)) rightTrackpadMode = rm;
            if (TryRead(baseNode, "LeftTrackpadMode",  out raw) && Enum.TryParse(raw, out TrackpadMode lm)) leftTrackpadMode  = lm;

            if (TryRead(baseNode, "LeftPadClickPressure",     out raw) && ushort.TryParse(raw, out ushort u)) LeftPadClickPressure     = u;
            if (TryRead(baseNode, "RightPadClickPressure",    out raw) && ushort.TryParse(raw, out u))        RightPadClickPressure    = u;
            if (TryRead(baseNode, "LeftBumperClickPressure",  out raw) && ushort.TryParse(raw, out u))        LeftBumperClickPressure  = u;
            if (TryRead(baseNode, "RightBumperClickPressure", out raw) && ushort.TryParse(raw, out u))        RightBumperClickPressure = u;
            if (TryRead(baseNode, "LeftGripClickPressure",    out raw) && ushort.TryParse(raw, out u))        LeftGripClickPressure    = u;
            if (TryRead(baseNode, "RightGripClickPressure",   out raw) && ushort.TryParse(raw, out u))        RightGripClickPressure   = u;

            if (TryRead(baseNode, "HapticMasterGainDb", out raw) && sbyte.TryParse(raw, out sbyte s)) HapticMasterGainDb = s;

            if (TryRead(baseNode, "LeftPadHapticFeedback",  out raw) && bool.TryParse(raw, out bool b)) LeftPadHapticFeedback  = b;
            if (TryRead(baseNode, "RightPadHapticFeedback", out raw) && bool.TryParse(raw, out b))      RightPadHapticFeedback = b;
            if (TryRead(baseNode, "HapticFeedbackIntensity", out raw) && byte.TryParse(raw, out byte bt)) HapticFeedbackIntensity = bt;
            if (TryRead(baseNode, "TrackpadHapticIntensity", out raw) && byte.TryParse(raw, out byte tpInt))
            {
                if (tpInt > 100) tpInt = 100;
                TrackpadHapticIntensity = tpInt;
            }
            if (TryRead(baseNode, "ScrollHapticIntensity", out raw) && byte.TryParse(raw, out byte scInt))
            {
                if (scInt > 100) scInt = 100;
                ScrollHapticIntensity = scInt;
            }
            if (TryRead(baseNode, "TriggerThresholdHaptic", out raw) && bool.TryParse(raw, out bool tth))
                TriggerThresholdHaptic = tth;
            if (TryRead(baseNode, "TriggerHapticIntensity", out raw) && byte.TryParse(raw, out byte trInt))
            {
                if (trInt > 100) trInt = 100;
                TriggerHapticIntensity = trInt;
            }
            if (TryRead(baseNode, "TrackpadTouchBeginHaptic", out raw) && bool.TryParse(raw, out bool tbHap))
                TrackpadTouchBeginHaptic = tbHap;
            if (TryRead(baseNode, "TrackpadClickReleaseHaptic", out raw) && bool.TryParse(raw, out bool crHap))
                TrackpadClickReleaseHaptic = crHap;
            if (TryRead(baseNode, "QuickAccessLongPressDisablesPads", out raw) && bool.TryParse(raw, out b)) QuickAccessLongPressDisablesPads = b;
            if (TryRead(baseNode, "QuickAccessLongPressMs", out raw) && ushort.TryParse(raw, out ushort us)) QuickAccessLongPressMs = us;
            if (TryRead(baseNode, "RememberTrackpadsDisabledState", out raw) && bool.TryParse(raw, out b)) RememberTrackpadsDisabledState = b;
            if (TryRead(baseNode, "TrackpadsDisabledRuntimeState", out raw) && bool.TryParse(raw, out b)) TrackpadsDisabledRuntimeState = b;
            if (TryRead(baseNode, "AutoPauseMode", out raw)
                && Enum.TryParse(raw, out AutoPauseTriggerMode apm)) AutoPauseMode = apm;
            if (TryRead(baseNode, "AutoPauseButton", out raw)
                && Enum.TryParse(raw, out DS4Controls apb)) AutoPauseButton = apb;
            if (TryRead(baseNode, "AutoPauseDebounceMs", out raw)
                && ushort.TryParse(raw, out us)) AutoPauseDebounceMs = us;
            if (TryRead(baseNode, "AutoPauseHoldMs", out raw)
                && ushort.TryParse(raw, out us)) AutoPauseHoldMs = us;

            // Per-trackpad fine-tuning. Parsed with InvariantCulture so a
            // German user's "1,5" doesn't collide with the en-US "1.5"
            // we write — XML is locale-neutral.
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (TryRead(baseNode, "LeftPadSensitivity",  out raw)
                && double.TryParse(raw, System.Globalization.NumberStyles.Float, inv, out double d)) LeftPadSensitivity  = ClampSens(d);
            if (TryRead(baseNode, "RightPadSensitivity", out raw)
                && double.TryParse(raw, System.Globalization.NumberStyles.Float, inv, out d))        RightPadSensitivity = ClampSens(d);
            if (TryRead(baseNode, "LeftPadInvertX",  out raw) && bool.TryParse(raw, out b)) LeftPadInvertX  = b;
            if (TryRead(baseNode, "LeftPadInvertY",  out raw) && bool.TryParse(raw, out b)) LeftPadInvertY  = b;
            if (TryRead(baseNode, "RightPadInvertX", out raw) && bool.TryParse(raw, out b)) RightPadInvertX = b;
            if (TryRead(baseNode, "RightPadInvertY", out raw) && bool.TryParse(raw, out b)) RightPadInvertY = b;
            if (TryRead(baseNode, "LeftPadRotation",  out raw) && int.TryParse(raw, out int ir)) LeftPadRotation  = NormalizeRotation(ir);
            if (TryRead(baseNode, "RightPadRotation", out raw) && int.TryParse(raw, out ir))     RightPadRotation = NormalizeRotation(ir);

            if (TryRead(baseNode, "RightPadTapToClick",       out raw) && bool.TryParse(raw, out b)) RightPadTapToClick       = b;
            if (TryRead(baseNode, "LeftPadTapToClick",        out raw) && bool.TryParse(raw, out b)) LeftPadTapToClick        = b;
            if (TryRead(baseNode, "RightPadSwipeEnabled",     out raw) && bool.TryParse(raw, out b)) RightPadSwipeEnabled     = b;
            if (TryRead(baseNode, "LeftPadSwipeEnabled",      out raw) && bool.TryParse(raw, out b)) LeftPadSwipeEnabled      = b;
            if (TryRead(baseNode, "RightPadClickOutlineOnly", out raw) && bool.TryParse(raw, out b)) RightPadClickOutlineOnly = b;
            if (TryRead(baseNode, "LeftPadClickOutlineOnly",  out raw) && bool.TryParse(raw, out b)) LeftPadClickOutlineOnly  = b;
            if (TryRead(baseNode, "BothPadsTrigger",          out raw) && bool.TryParse(raw, out b)) BothPadsTrigger          = b;
            if (TryRead(baseNode, "VerboseLog",               out raw) && bool.TryParse(raw, out b)) VerboseLog               = b;

            if (TryRead(baseNode, "SleepInactivityTimeoutSec", out raw) && ushort.TryParse(raw, out ushort sleepU)) SleepInactivityTimeoutSec = sleepU;
            if (TryRead(baseNode, "SteamWatchdogEnabled",      out raw) && bool.TryParse(raw, out b))                SteamWatchdogEnabled      = b;
        }

        private static double ClampSens(double v) => v < 0.1 ? 0.1 : (v > 3.0 ? 3.0 : v);
        private static int NormalizeRotation(int deg)
        {
            // Snap to nearest 90° step.
            int r = ((deg % 360) + 360) % 360;
            if (r < 45 || r >= 315) return 0;
            if (r < 135) return 90;
            if (r < 225) return 180;
            return 270;
        }

        private static void AppendChild(XmlDocument doc, XmlElement parent, string name, string value)
        {
            XmlElement el = doc.CreateElement(name);
            el.InnerText = value;
            parent.AppendChild(el);
        }

        private static bool TryRead(XmlNode parent, string name, out string value)
        {
            XmlNode n = parent.SelectSingleNode(name);
            value = n?.InnerText;
            return value != null;
        }
    }
}
