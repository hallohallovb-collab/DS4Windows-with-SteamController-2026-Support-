# Steam Controller (2026) — User Guide

This guide walks through getting the Valve Steam Controller (2026, VID `0x28DE`,
PID `0x1302` wired / `0x1304` wireless dongle) working with DS4Windows.

---

## 1. Before you plug the controller in

> **Important: close Steam first.**
> Steam claims the Steam Controller's HID vendor interface as soon as it sees
> the device. If Steam is running when you connect the controller, DS4Windows
> will not be able to disable lizard mode (the firmware-side keyboard/mouse
> emulation) and the controller will behave as a plain mouse + keyboard, not
> as a gamepad.

What "Steam running" means for this device:
- The Steam **client** in any state (foreground, system tray, behind a game).
- The Steam **Input** service running as a background helper.
- Any other application that has opened the HID device exclusively.

Workaround if you want both Steam and DS4Windows on the same machine:
1. Quit Steam fully (right-click tray icon → Exit).
2. Plug Steam Controller in.
3. Start DS4Windows.
4. Start Steam afterwards; Steam will detect that another app already owns the
   device and back off.

---

## 2. First-time setup

1. In DS4Windows: **Settings → Device Options** (or the wrench icon on the
   Settings tab) → tick **Steam Controller (2026)**.
2. Save and close the dialog.
3. Plug the controller in via USB cable (wired) or the wireless dongle.
4. The controller should appear under the **Controllers** tab within 1-2 seconds.
5. DS4Windows will automatically:
   - Send `CMD_CLEAR_DIGITAL_MAPPINGS` to disable the firmware KB/M emulation.
   - Set both trackpads to `NONE` mode at firmware level (DS4Windows takes
     over trackpad behaviour itself).
   - Start an 800 ms heartbeat that re-asserts the above whenever the
     firmware drifts back to lizard mode (this can happen if Steam briefly
     claims the device).

---

## 3. Button & sensor mapping

| Steam Controller input         | DS4Windows binding name |
| ------------------------------ | ------------------------ |
| Face buttons A / B / X / Y     | Cross / Circle / Square / Triangle |
| D-pad                          | Up / Down / Left / Right |
| Left stick + click             | LX/LY / L3              |
| Right stick + click            | RX/RY / R3              |
| L1 / R1 bumpers                | L1 / R1                  |
| L2 / R2 triggers (analog)      | L2 / R2 (analog) + L2/R2 button at ~80% pull |
| Steam button                   | PS (Guide)               |
| Quick Access (between trackpads) | (currently unmapped — open for binding) |
| Menu (right of Steam)          | Options                  |
| View (left of Steam)           | Share                    |
| **Upper-right paddle (R4)**    | **Side R**               |
| **Lower-right paddle (R5)**    | **Function Right (FnR)** |
| **Upper-left paddle (L4)**     | **Side L**               |
| **Lower-left paddle (L5)**     | **Function Left (FnL)**  |
| **Right grip sensor**          | **Grip Right** *(new!)* |
| **Left grip sensor**           | **Grip Left** *(new!)*  |
| Left trackpad                  | (driven by trackpad mode — see below) |
| Right trackpad                 | (driven by trackpad mode — see below) |
| Gyro / accelerometer           | Standard DS4Windows gyro pipeline |

### Trackpad modes (per profile)

Per profile, you choose what each trackpad does. Set this in the
**Steam Controller** tab of the **Settings → Device Options** dialog while
the controller is selected, *or* via the **Steam Controller** main tab.

| Mode         | What it does |
| ------------ | ------------ |
| `Mouse`      | Trackpad feeds the DS4 touchpad slot. Use this together with the profile flag *Touchpad as Mouse* for cursor control. |
| `RightStick` | Trackpad emulates the right analog stick. Great for camera control in games that don't have native trackpad support. |
| `DPad`       | Eight-way D-pad. Each octant maps to a D-pad direction with hysteresis to prevent jitter. |
| `Touchpad`   | Same as `Mouse` (alias for clarity). |
| `None`       | Trackpad disabled. |

**Defaults** (matching SteamlessController convention):
- Right pad = `Mouse`
- Left pad = `RightStick`

---

## 4. Quick-start: getting a usable profile

The fastest path:
1. Open **Profiles** tab → **New**.
2. In the preset chooser, pick **Steam Controller (Gamepad)**.
3. Save with a sensible name (e.g. "Steam Controller — Default").
4. Link the profile to slot 1 from the **Controllers** tab.

The preset gives you a blank Xbox360 emulation baseline with the back paddles
already routed to `SideL` / `FnL` / `SideR` / `FnR`. Open the profile editor
and bind those to anything you want — common patterns are jump, crouch,
reload, melee.

---

## 5. Calibration

In the **Steam Controller** tab of the device options:

| Button | What it does |
| ------ | ------------ |
| **Calibrate Gyro** | Lay the controller flat & still on a desk, click. The firmware samples the gyro bias and stores it. |
| **Calibrate Joystick** | Center the analog stick, don't touch it, click. Sets the stick centre. |
| **Calibrate Triggers** | Release the triggers fully, click. Sets the trigger zero. |
| **Reset IMU** | Re-initializes the inertial unit. Useful if gyro feels drifty after a long session. |
| **Load firmware defaults** | Resets all on-device settings (click pressures, haptic gain) — does *not* touch your DS4Windows profile mappings. |
| **Turn off controller** | Powers off the controller. Press any button to wake. |
| **Factory reset** | ⚠ Wipes ALL on-device data including pairing. Use only if the controller is truly stuck. |

---

## 6. Click pressure thresholds

Six sliders, range 0..65535:

- **Right pad / Left pad**: How hard you must press for the trackpad to register a "click".
- **Right bumper / Left bumper**: Bumper click threshold.
- **Right grip / Left grip**: Grip sensor activation threshold.

`0` means "use firmware default". Higher means harder push needed.
For most users, leave at 0. Lower the value if a click feels too stiff;
raise it if accidental clicks happen.

---

## 7. Haptic feedback

The Steam Controller has solid-state haptic actuators in both trackpads.
DS4Windows can use them in two ways:

1. **Rumble pass-through** — game-engine rumble events get translated into
   coarse haptic pulses on both pads.
2. **Trackpad scroll-tick** — when you move a finger across the trackpad,
   a short tactile pulse fires every few millimetres of travel, so it
   feels like a notched scroll wheel.

Both are configured in the **Steam Controller** tab:
- Tick **Right pad / Left pad: tactile 'scroll tick' on movement** to enable.
- **Tick intensity** slider (0..127) controls how strong each pulse is.
- **Haptic master gain (dB)** slider (-24..+6) is a global volume control
  applied to *all* haptic events, including game rumble.

---

## 8. Live diagnostics

Open the **Steam Controller** tab from the main window. Inside the
**Live Diagnostics** card, tick the checkbox in the top-right to enable
5 Hz polling of:

- Report rate (verifies the input thread is alive)
- Button mask in hex
- Grip-sensor indicator dots
- Live trackpad positions (visualised as a dot in a circle)
- L2 / R2 trigger meters
- Raw gyro / accel values
- Hex dump of the most recent 64-byte input report

Use this to:
- Confirm protocol parsing matches your hardware (some firmware revisions
  may differ from the documented offsets).
- Diagnose dead inputs (the button mask doesn't change → physical button is
  stuck or the firmware isn't reporting it).
- Sanity-check calibration (gyro values should be near zero with the
  controller at rest).

---

## 9. Troubleshooting

| Symptom | Likely cause | Fix |
| ------- | ------------ | --- |
| Controller acts as keyboard / mouse instead of gamepad | Steam is running and has claimed the HID vendor interface. | Quit Steam fully, restart DS4Windows, plug controller back in. |
| Controller appears in Controllers tab but no inputs register | Lizard mode disable failed (Steam, antivirus, HidHide blocking). | Check **Log** tab for "failed to disable lizard mode" messages. |
| Trackpad cursor jumps to corners | Steam Input is *also* feeding mouse events. | Disable Steam Input for the Steam Controller in Steam's settings. |
| Gyro drift | Calibration not run on this controller. | Lay flat → **Calibrate Gyro** button. |
| Rumble doesn't fire on game events | `NoOutputData` flag not removed for this device | Reconnect controller; check log for "Steam Controller: rumble subsystem active". |
| Heartbeat warnings in log | Steam briefly claimed the device. | Auto-rescue kicks in after 3 consecutive failures; if it persists, fully quit Steam. |
| Two Steam Controllers detected as one | Wireless dongle with multiple paired pads | Currently single-controller-per-dongle only; physical re-pair needed. |

---

## 10. Known limitations

- **Steam coexistence is fragile.** The protocol does not have a "request
  exclusive access" handshake — both DS4Windows and Steam are racing for
  the vendor interface. If Steam wins, DS4Windows falls back to noise.
- **Quick Access button (between trackpads) is currently unbound.** Future
  versions will expose it as a bindable button.
- **Multiple Steam Controllers** on one machine work if you have separate
  dongles, but stack-of-dongles-into-one is not handled.
- **Hot-plug while running** is supported via the existing DS4Windows
  device-arrival hook; wireless dongle re-pair on a live session is
  driven by the firmware's own pairing button.

---

## 11. Building from source

The Steam Controller integration lives in:
- `DS4Windows/DS4Library/InputDevices/SteamControllerDevice.cs` — runtime
- `DS4Windows/DS4Library/InputDevices/SteamControllerProtocol.cs` — wire protocol constants
- `DS4Windows/DS4Control/ControlServiceDeviceOptions.cs` — per-profile options
- `DS4Windows/DS4Forms/ControllerRegisterOptionsWindow.xaml` — settings UI
- `DS4Windows/DS4Forms/SteamControllerTab.xaml` — main-window dedicated tab + diagnostics
- `DS4Windows/DS4Forms/ViewModels/SteamControllerTabViewModel.cs` — live status

See `doc/steam-controller-protocol-validation.md` for the protocol
validation checklist used when working on this driver.
