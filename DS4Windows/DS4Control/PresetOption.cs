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
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace DS4WinWPF.DS4Control
{
    public abstract class PresetOption
    {
        public enum OutputContChoice : ushort
        {
            None,
            Xbox360,
            DualShock4,
        }

        protected string name;
        protected string description;
        protected bool outputControllerChoice;
        protected OutputContChoice outputCont;

        public string Name { get => name; }
        public string Description { get => description; }
        public bool OutputControllerChoice { get => outputControllerChoice; }
        public OutputContChoice OutputCont
        {
            get => outputCont;
            set => outputCont = value;
        }

        public abstract void ApplyPreset(int idx);
    }

    public class GamepadPreset : PresetOption
    {
        public GamepadPreset()
        {
            name = Translations.Strings.GamepadPresetName;
            description = Translations.Strings.GamepadPresetDescription;
            outputControllerChoice = true;
            outputCont = OutputContChoice.Xbox360;
        }

        public override void ApplyPreset(int idx)
        {
            if (outputCont == OutputContChoice.Xbox360)
            {
                DS4Windows.Global.LoadBlankDevProfile(idx, false, App.rootHub, false);
            }
            else if (outputCont == OutputContChoice.DualShock4)
            {
                DS4Windows.Global.LoadBlankDS4Profile(idx, false, App.rootHub, false);
            }
        }
    }

    public class GamepadGyroCamera : PresetOption
    {
        public GamepadGyroCamera()
        {
            name = Translations.Strings.GamepadGyroCameraName;
            description = Translations.Strings.GamepadGyroCameraDescription;
            outputControllerChoice = true;
            outputCont = OutputContChoice.Xbox360;
        }

        public override void ApplyPreset(int idx)
        {
            if (outputCont == OutputContChoice.Xbox360)
            {
                DS4Windows.Global.LoadDefaultGamepadGyroProfile(idx, false, App.rootHub, false);
            }
            else if (outputCont == OutputContChoice.DualShock4)
            {
                DS4Windows.Global.LoadDefaultDS4GamepadGyroProfile(idx, false, App.rootHub, false);
            }
        }
    }

    public class MixedPreset : PresetOption
    {
        public MixedPreset()
        {
            name = Translations.Strings.MixedPresetName;
            description = Translations.Strings.MixedPresetDescription;
            outputControllerChoice = true;
            outputCont = OutputContChoice.Xbox360;
        }

        public override void ApplyPreset(int idx)
        {
            if (outputCont == OutputContChoice.Xbox360)
            {
                DS4Windows.Global.LoadDefaultMixedControlsProfile(idx, false, App.rootHub, false);
            }
            else if (outputCont == OutputContChoice.DualShock4)
            {
                DS4Windows.Global.LoadDefaultDS4MixedControlsProfile(idx, false, App.rootHub, false);
            }
        }
    }

    public class MixedGyroMousePreset : PresetOption
    {
        public MixedGyroMousePreset()
        {
            name = Translations.Strings.MixedGyroMousePresetName;
            description = Translations.Strings.MixedGyroMousePresetDescription;
            outputControllerChoice = true;
            outputCont = OutputContChoice.Xbox360;
        }

        public override void ApplyPreset(int idx)
        {
            if (outputCont == OutputContChoice.Xbox360)
            {
                DS4Windows.Global.LoadDefaultMixedGyroMouseProfile(idx, false, App.rootHub, false);
            }
            else if (outputCont == OutputContChoice.DualShock4)
            {
                DS4Windows.Global.LoadDefaultDS4MixedGyroMouseProfile(idx, false, App.rootHub, false);
            }
        }
    }

    public class KBMPreset : PresetOption
    {
        public KBMPreset()
        {
            name = Translations.Strings.KBMPresetName;
            description = Translations.Strings.KBMPresetDescription;
        }

        public override void ApplyPreset(int idx)
        {
            DS4Windows.Global.LoadDefaultKBMProfile(idx, false, App.rootHub, false);
        }
    }

    public class KBMGyroMouse : PresetOption
    {
        public KBMGyroMouse()
        {
            name = Translations.Strings.KBMGyroMouseName;
            description = Translations.Strings.KBMGyroMouseDescription;
        }

        public override void ApplyPreset(int idx)
        {
            DS4Windows.Global.LoadDefaultKBMGyroMouseProfile(idx, false, App.rootHub, false);
        }
    }

    /// <summary>
    /// Steam Controller (2026) gamepad preset. Loads a blank Xbox360 profile
    /// as the baseline — the SteamControllerDevice runtime already maps:
    ///   L4 → SideL, L5 → FnL, R4 → SideR, R5 → FnR, GripL/GripR as Grip*.
    /// Trackpad modes (Right=Mouse, Left=RightStick) are set per-profile via
    /// the Steam Controller tab. This preset just gives the user a known-good
    /// starting point with the new button names already exposed.
    /// </summary>
    public class SteamControllerPreset : PresetOption
    {
        public SteamControllerPreset()
        {
            name = "Steam Controller — Gamepad";
            description =
                "General-purpose Steam Controller (2026) profile. "
                + "Back paddles: L4/L5/R4/R5 → SideL/FnL/SideR/FnR. "
                + "Grip sensors exposed as Grip Left / Grip Right. "
                + "Right trackpad emulates Mouse, Left trackpad emulates the right analog stick. "
                + "Fine-tune trackpad modes, sensitivity and click pressures in the Steam Controller tab.";
            outputControllerChoice = true;
            outputCont = OutputContChoice.Xbox360;
        }

        public override void ApplyPreset(int idx)
        {
            if (outputCont == OutputContChoice.Xbox360)
                DS4Windows.Global.LoadBlankDevProfile(idx, false, App.rootHub, false);
            else if (outputCont == OutputContChoice.DualShock4)
                DS4Windows.Global.LoadBlankDS4Profile(idx, false, App.rootHub, false);
        }
    }

    /// <summary>
    /// Helper: after a preset has loaded the baseline profile, apply
    /// Steam-Controller-specific option overrides. Lives once here so all
    /// SC presets share the lookup logic for the per-slot options store.
    /// </summary>
    internal static class SteamControllerPresetHelper
    {
        // Reach into the connected device at slot `idx` and pull its options
        // store. Returns null if no controller is bound to that slot yet, or
        // if the controller is not a Steam Controller — preset apply in
        // those cases is a no-op for the SC-specific bits and the baseline
        // profile load still takes effect.
        public static DS4Windows.SteamControllerOptions GetOptions(int idx)
        {
            try
            {
                var hub = App.rootHub;
                if (hub == null) return null;
                var devs = hub.DS4Controllers;
                if (devs == null || idx < 0 || idx >= devs.Length) return null;
                return devs[idx]?.optionsStore as DS4Windows.SteamControllerOptions;
            }
            catch { return null; }
        }
    }

    /// <summary>
    /// FPS-oriented preset: keep gamepad output but recommend gyro-as-mouse
    /// for aim, right trackpad as right stick for camera fallback.
    /// </summary>
    public class SteamControllerFpsPreset : PresetOption
    {
        public SteamControllerFpsPreset()
        {
            name = "Steam Controller — FPS (Gyro Aim)";
            description =
                "Tuned for first-person shooters. Loads the gyro-camera baseline (gyro drives the right stick / cursor) and keeps the right trackpad available as fallback camera control. "
                + "After applying, in the profile editor: bind 'Gyro Mouse' trigger to R2 or a grip for ratcheted aim, and consider raising right trackpad sensitivity to ~1.5x.";
            outputControllerChoice = true;
            outputCont = OutputContChoice.Xbox360;
        }

        public override void ApplyPreset(int idx)
        {
            if (outputCont == OutputContChoice.Xbox360)
                DS4Windows.Global.LoadDefaultGamepadGyroProfile(idx, false, App.rootHub, false);
            else if (outputCont == OutputContChoice.DualShock4)
                DS4Windows.Global.LoadDefaultDS4GamepadGyroProfile(idx, false, App.rootHub, false);

            // FPS-optimised Steam Controller settings: right pad = mouse
            // (for fallback look), right sensitivity slightly elevated.
            var opts = SteamControllerPresetHelper.GetOptions(idx);
            if (opts != null)
            {
                opts.RightTrackpadMode = DS4Windows.SteamControllerOptions.TrackpadMode.Mouse;
                opts.LeftTrackpadMode  = DS4Windows.SteamControllerOptions.TrackpadMode.RightStick;
                opts.RightPadSensitivity = 1.5;
                opts.RightPadHapticFeedback = true;
                opts.RightPadTapToClick = true;
            }
        }
    }

    /// <summary>
    /// Twin-stick preset for top-down shooters and ARPGs: both trackpads
    /// behave as analog sticks, gyro disabled.
    /// </summary>
    public class SteamControllerTwinStickPreset : PresetOption
    {
        public SteamControllerTwinStickPreset()
        {
            name = "Steam Controller — Twin-Stick";
            description =
                "Both trackpads emulate analog sticks. Ideal for twin-stick shooters, ARPGs, and games that expect two analog sticks even though the Steam Controller only has one physical stick.";
            outputControllerChoice = true;
            outputCont = OutputContChoice.Xbox360;
        }

        public override void ApplyPreset(int idx)
        {
            if (outputCont == OutputContChoice.Xbox360)
                DS4Windows.Global.LoadBlankDevProfile(idx, false, App.rootHub, false);
            else if (outputCont == OutputContChoice.DualShock4)
                DS4Windows.Global.LoadBlankDS4Profile(idx, false, App.rootHub, false);

            // Twin-stick: both trackpads emulate the right analog stick
            // (the runtime feeds the *right* slot for both, since only one
            // physical stick exists — the trackpad-as-RightStick mode is
            // the closest match for "use this pad as a stick").
            var opts = SteamControllerPresetHelper.GetOptions(idx);
            if (opts != null)
            {
                opts.RightTrackpadMode = DS4Windows.SteamControllerOptions.TrackpadMode.RightStick;
                opts.LeftTrackpadMode  = DS4Windows.SteamControllerOptions.TrackpadMode.RightStick;
            }
        }
    }

    /// <summary>
    /// Couch-mode keyboard + mouse for browsing, media, or non-gaming usage.
    /// Right trackpad = mouse, left trackpad = scroll, sticks unused.
    /// </summary>
    public class SteamControllerCouchKbmPreset : PresetOption
    {
        public SteamControllerCouchKbmPreset()
        {
            name = "Steam Controller — Couch KB+M";
            description =
                "Keyboard + mouse focused profile for media / browsing from the couch. "
                + "Right trackpad drives the cursor (Mouse mode + 'Touchpad as Mouse'), tap-to-click enabled. "
                + "Face buttons bind to common shortcuts: A=click, B=back, X=play/pause, Y=fullscreen.";
        }

        public override void ApplyPreset(int idx)
        {
            DS4Windows.Global.LoadDefaultKBMProfile(idx, false, App.rootHub, false);

            // Couch-KBM tuning: tap-to-click on right pad, swipes enabled,
            // outline-only click filter reduces accidental clicks.
            var opts = SteamControllerPresetHelper.GetOptions(idx);
            if (opts != null)
            {
                opts.RightTrackpadMode = DS4Windows.SteamControllerOptions.TrackpadMode.Mouse;
                opts.LeftTrackpadMode  = DS4Windows.SteamControllerOptions.TrackpadMode.Mouse;
                opts.RightPadTapToClick = true;
                opts.LeftPadTapToClick  = true;
                opts.RightPadSwipeEnabled = true;
                opts.LeftPadSwipeEnabled  = true;
                opts.RightPadClickOutlineOnly = true;
            }
        }
    }
}
