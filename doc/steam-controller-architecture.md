# Steam Controller (2026) — Architecture Notes

Developer reference for the Steam Controller integration in DS4Windows.
Intended for maintainers extending the driver — *not* for end users
(see `steam-controller-user-guide.md` for that).

---

## 1. Layered overview

```
┌─────────────────────────────────────────────────────────────┐
│                         WPF UI Layer                        │
│   MainWindow → SteamControllerTab (status + diagnostics)    │
│   ControllerRegisterOptionsWindow (per-profile options)     │
│   ProfileEditor (binding + image swap)                      │
└──────────────────────────┬──────────────────────────────────┘
                           │ Bindings + DS4State
┌──────────────────────────▼──────────────────────────────────┐
│                  Mapping / Output Layer                     │
│   Mapping.cs → DS4State → ViGEm (Xbox360 or DS4 virtual)    │
└──────────────────────────┬──────────────────────────────────┘
                           │ cState writes
┌──────────────────────────▼──────────────────────────────────┐
│                   SteamControllerDevice                     │
│   ┌──────────────┬──────────────┬──────────────┐            │
│   │ Input Thread │  Heartbeat   │ Rumble Timer │            │
│   │ ReadInputLoop│  800 ms tick │  40 ms tick  │            │
│   └──────┬───────┴──────┬───────┴──────┬───────┘            │
│          │              │              │                     │
│          ▼              ▼              ▼                     │
│   ParseStateReport  Keep lizard   Resend last rumble        │
│   ParseSecondaryRpt mode OFF      packet to feel real       │
└──────────────────────────┬──────────────────────────────────┘
                           │ HID feature reports
┌──────────────────────────▼──────────────────────────────────┐
│              HidLibrary / Windows HID stack                 │
└──────────────────────────┬──────────────────────────────────┘
                           │ USB / RF dongle
                           ▼
                  Steam Controller (2026)
```

---

## 2. Key files

| File | Purpose |
| ---- | ------- |
| `DS4Library/InputDevices/SteamControllerProtocol.cs` | Protocol constants: opcodes, offsets, report IDs, button bitmasks. No logic, just data. |
| `DS4Library/InputDevices/SteamControllerDevice.cs` | Main runtime class. Subclass of `DS4Device`. Owns input thread + heartbeat + rumble + diagnostic capture. |
| `DS4Control/ControlServiceDeviceOptions.cs` | `SteamControllerOptions` — per-profile options (trackpad modes, click pressures, haptic, sensitivity, invert, rotation). XML persistence. |
| `DS4Control/PresetOption.cs` | `SteamControllerPreset` + variants (FPS, Twin-Stick, Couch-KBM). Appears in the New-Profile preset chooser. |
| `DS4Forms/SteamControllerTab.xaml` | Main-window dedicated tab. Shows status + live diagnostics. |
| `DS4Forms/ViewModels/SteamControllerTabViewModel.cs` | View-model: 1 Hz status poll + optional 5 Hz diagnostic poll. |
| `DS4Forms/ControllerRegisterOptionsWindow.xaml` | "Device Options" → Steam Controller tab. Trackpad modes, click pressures, haptic, fine-tuning, calibration buttons. |
| `DS4Forms/ProfileEditor.xaml` | Controller-image swap via `controllerImageCombo`. Steam Controller hotspots overlay the SVG-derived PNG. |
| `DS4Forms/BindingWindow.xaml.cs` | `InitSteamControllerCanvas` swaps the bind image when editing a Steam-Controller profile. |
| `DS4Library/DS4State.cs` | DS4State.GripL / GripR — extra Boolean controls added for Steam Controller. |
| `DS4Library/DS4Controls.cs` | `DS4Controls.GripL` / `GripR` enum entries — bindable in profile editor. |

---

## 3. Protocol summary

### Identification

- **Vendor ID:** `0x28DE` (Valve)
- **Product ID:** `0x1302` (wired) / `0x1304` (wireless dongle)
- **HID vendor interface:** UsagePage `0xFF00`, single 64-byte interrupt-in
  endpoint. Feature reports go on the same interface.

### Report IDs (interrupt-in)

| ID | Length | Meaning |
| -- | ------ | ------- |
| `0x42` | 64 bytes | Primary state. Buttons, sticks, trackpads, triggers, quaternion. |
| `0x43` | 64 bytes | Secondary IMU. Raw 16-bit gyro + accel (no quaternion). |
| `0x44` | 64 bytes | Status frame. Battery, connection state, wireless link. |

### Feature report wrapper

Every command-out is wrapped:
```
buf[0] = FEATURE_REPORT_CMD (0x01)   ; report-id stamp
buf[1] = command id (e.g. 0x81 disable lizard, 0xEB rumble)
buf[2] = payload length
buf[3..]= payload bytes
```
Total buffer is always `FEATURE_REPORT_BUFFER_LEN = 65` bytes; rest is zero.

### Lizard mode

The firmware exposes a default keyboard + mouse emulation ("lizard mode")
on its other HID interface. While **DS4Windows holds the vendor interface**,
sending `CMD_CLEAR_DIGITAL_MAPPINGS (0x81)` plus `CMD_SET_TRACKPAD_MODE (0x87)`
with mode `NONE` suppresses that emulation so we get raw data.

The firmware drifts back to lizard mode after a few seconds without re-issue.
The heartbeat (`HeartbeatTick` every 800 ms) re-sends the disable commands
to keep raw data flowing.

If the heartbeat write fails (Steam claims the device, USB stall, etc.)
3 times in a row, the rescue path runs a full `DisableLizardMode` again.

---

## 4. Lifecycle

```
SteamControllerDevice constructor
    │
    ▼  set featureSet flags, register options store, init buffers
PostInit
    │
    ▼  called by base class once HID is open
StartUpdate
    │  DisableLizardMode (synchronous, 50-retry)
    │  StartHeartbeat (800 ms timer)
    │  StartRumbleTimer (40 ms repeat to keep haptics alive)
    │  ApplyDeviceSettings (click pressures, haptic gain)
    │  spawn ReadInputLoop thread
    │
    ▼  (running steady state)
ReadInputLoop                  HeartbeatTick                 RumbleTick
    parse 0x42 → cState        re-send CLEAR_DIGITAL_         resend last
    parse 0x43 → gyro/accel    MAPPINGS, periodic              rumble packet
    parse 0x44 → battery       ApplyDeviceSettings safety       every 40 ms
                               net every ~60 s
    │
    ▼  on disconnect / shutdown
StopUpdate
    │  silence rumble
    │  StopHeartbeat
    │  CancelIO + Join read thread
    │  EnableLizardMode (3-retry) — leaves controller usable as KB/M
    │
    ▼  on crash
ProcessExit / UnhandledException handler (App.xaml.cs)
    │  Walks all devices, calls EmergencyRestoreLizard
    │  single feature write, no retries (we may be in OS shutdown window)
```

---

## 5. Input thread parsing

`ParseStateReport(byte[] buf, double dt)` does, in order:

1. `CaptureDiagnosticSnapshot(buf)` — copies the raw 64 bytes + extracts
   the key fields into `Diag*` properties for the diagnostics panel.
2. Read button bitmasks (0,1,2 + flag byte) and assign to `cState.Cross`,
   `cState.Circle`, etc.
3. Map back paddles → `SideL/FnL/SideR/FnR`.
4. Map grip flag bits → `GripL/GripR`.
5. Map Quick Access (between trackpads) → `Mute` (semantically the right
   slot — small extra button near touchpads).
6. Read triggers (int16, scaled to byte) → `L2/R2`.
7. Read sticks (int16, scaled to centered byte) → `LX/LY/RX/RY`.
8. `ApplyTrackpad` for each pad:
   - Apply rotation / invert / sensitivity to raw int16
   - Dispatch on `TrackpadMode` (Mouse/RightStick/DPad/Touchpad/None)
9. Update gyro from quaternion diff (fallback if 0x43 not arrived yet).
10. Trigger haptic "scroll tick" pulses via `MaybeTriggerPadHaptic` for
    enabled pads in Mouse mode.

The state is then copied to `pState` and the base class's normal Report
event fires.

---

## 6. Feature commands implemented

| Command | Constant | Use |
| ------- | -------- | --- |
| Clear digital mappings | `CMD_CLEAR_DIGITAL_MAPPINGS (0x81)` | Disable lizard mode |
| Set default mappings | `CMD_SET_DEFAULT_MAPPINGS (0x85)` | Re-enable lizard mode on exit |
| Set trackpad mode | `CMD_SET_TRACKPAD_MODE (0x87)` | Mode `NONE` on each pad |
| Calibrate gyro | `CMD_CALIBRATE_GYRO (0xB5)` | Lay-flat-and-click |
| Calibrate joystick | `CMD_CALIBRATE_JOYSTICK (0xBF)` | Stick centre |
| Calibrate triggers | `CMD_CALIBRATE_TRIGGERS (0xC0)` | Trigger zero |
| Reset IMU | `CMD_RESET_IMU (0xCE)` | Re-init inertial unit |
| Trigger rumble | `CMD_TRIGGER_RUMBLE (0xEB)` | Rumble packet |
| Haptic pulse | `CMD_TRIGGER_HAPTIC_PULSE (0x8F)` | One-shot scroll-tick |
| Set setting | `CMD_SET_SETTINGS_VALUES (0x32)` | Click pressures, haptic gain, etc. |
| Factory reset | `CMD_FACTORY_RESET (0x9E)` | Wipe all on-device state |
| Turn off | `CMD_TURN_OFF_CONTROLLER (0x9F)` | Power off |
| Default settings | `CMD_DEFAULT_SETTINGS_VALUES (0x9A)` | Reset firmware defaults |

All command IDs from Linux `hid-steam.c`. See `SteamControllerProtocol.cs`
for the canonical list with byte offsets.

---

## 7. Per-profile options

`SteamControllerOptions` extends `ControllerOptionsStore` (the same
pattern DS4, DualSense, Switch Pro use). XML persistence is keyed at
`<SteamControllerSupportSettings>` inside the profile XML root.

Only non-default values are persisted (avoids bloating existing profiles
that never touched these options).

Bindable from XAML via `Options.{property}` since
`ProfileSettingsViewModel.Options` exposes the active store.

---

## 8. Threading model

- **Input thread** (`ReadInputLoop`): high-priority, blocks on HID read.
  Owns `cState`, `pState`, all `Diag*` fields. Calls `ApplyTrackpad`,
  `MaybeTriggerPadHaptic`.
- **Heartbeat timer thread** (`HeartbeatTick`, 800 ms): writes feature
  report only. Shares the HidDevice via internal HidLibrary lock.
- **Rumble timer thread** (`RumbleTick`, 40 ms): writes rumble feature
  report. Skips if no rumble active.
- **UI thread** (WPF dispatcher): reads `Diag*` properties via 5 Hz
  diagnostic poll. **Never writes** to device state.

Locks:
- `heartbeatLock` — protects `heartbeatTimer` create/dispose.
- `rumbleLock` — protects `rumbleTimer`.
- HidDevice internal lock — serializes all feature/output report writes.

---

## 9. Adding a new feature command

1. Add the opcode to `SteamControllerProtocol.cs` (with comment citing the
   Linux source line).
2. Add a public method on `SteamControllerDevice` that calls
   `WriteFeatureCommand(opcode, payload)`.
3. Wire UI in `ControllerRegisterOptionsWindow.xaml` + matching handler in
   `ControllerRegisterOptionsWindow.xaml.cs`.
4. If the feature affects a per-profile option: add property to
   `SteamControllerOptions`, persist in `PersistSettings` /
   `LoadSettings`, and call `ApplyDeviceSettings` to apply on profile
   load.
5. Add live-state read to `Diag*` if relevant for the diagnostics view.
6. Update `steam-controller-user-guide.md` user-facing docs.

---

## 10. Validation against live hardware

When the hardware arrives:

1. Enable Steam Controller support, plug in.
2. Open **Steam Controller** tab → Enable **Live Diagnostics**.
3. Press each button alone, watch the button-mask hex change. Match
   against `SCButtons0/1/2` definitions.
4. Touch trackpads at known positions (top, bottom, edges) — confirm the
   dot in the visualiser matches expected coordinates.
5. Roll/pitch/yaw the controller slowly — gyro values should be smooth
   and zero-centred (after `Calibrate Gyro`).
6. Compare the 64-byte hex dump with sample bytes from the Linux
   `hid-steam.c` test vectors (if any).
7. **Quick Access button is speculatively at `SCButtons2 bit 6`**. If
   pressing it toggles a different bit, update the enum value.

The Diagnostics-view is the primary protocol-validation tool — it makes
discrepancies between the documented protocol and the actual hardware
trivially visible without code changes.
