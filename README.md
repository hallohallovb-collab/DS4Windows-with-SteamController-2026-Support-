# DS4Windows with Steam Controller 2026 Support

> A fork of [Ryochan7's DS4Windows](https://github.com/Ryochan7/DS4Windows) v3.3.3 (.NET 8 WPF) with experimental support for Valve's **Steam Controller 2026** (codename "Triton", USB VID `0x28DE` / PID `0x1302` wired / `0x1304` wireless dongle).

---

## ⚠️ Heads-up before you clone

This is **vibe-coded**. The Triton support was reverse-engineered in long iterative sessions against live hardware. The code is:

- **Not cleaned up.** Lots of inline diagnostic logs, dead branches, big comment blocks documenting WHY things ended up the way they did. Some files (especially `SteamControllerDevice.cs`) are very long.
- **Not performance-tuned.** No profiling has been done. There are probably dictionary lookups and string allocations in hot paths that could be removed. It runs fine on real hardware, but it's not optimised.
- **Not exhaustively tested.** Most features are verified against ONE Triton unit. Some game-specific edge cases may behave differently.
- **Not unit-test covered.** The existing DS4Windows test suite still passes, but no new tests were added for the Triton work.

If you want a polished, production-grade port — this isn't it (yet). If you want a working Triton driver on Windows without running Steam, it'll do the job.

---

## What works

### Core
- **Triton device detection** (USB + wireless dongle, both PIDs)
- **DS4 / Xbox 360 virtual output** via ViGEmBus (drop-in replacement for any DS4Windows profile)
- **Per-profile output type** with auto-replug on profile change
- **Profile-switch event queue draining** so profile changes actually take effect on the Steam Controller (fixed an upstream bug where the input loop never serviced the queued replug action)

### Input parsing
- All buttons, sticks, both trackpads (position + click + contact area), both triggers, all 4 grip / back-paddle buttons, Steam button, Quick Access, Capture
- **Gyro + accel** at the correct Triton 2026 offsets (per SDL commit [`2e7bd89`](https://github.com/libsdl-org/SDL/commit/2e7bd8902c7c1ee060f7ed517e48cbbf5395af0e) "Use the correct report format for BLE Steam Controller reports" — Triton dropped the quaternion field and packs raw 6-axis sensor data into the main 0x42 state report instead)
- Self-calibrating gyro bias estimator with deadzone so the cursor doesn't drift at rest
- Accel scaled to DS4's `ACC_RES_PER_G = 8192` convention so the steering-wheel angle math works

### Haptics
- **Grip rumble** via output report `0x80` (SDL's verified `MsgHapticRumble` byte layout — `type=0`, `intensity=0`, only the two speed bytes carry payload). Drives the high-output LRAs in the grips. Works for game rumble through ViGEmBus.
- **Trackpad haptics** via output report `0x81` (SDL's `MsgHapticPulse`). Drives the trackpad voice-coil LRAs. Used for:
  - Click feedback (5-pulse train scheduled by firmware, configurable intensity)
  - Click-release pulse for the "press button, spring back" feel
  - Touch-begin pulse for the "tactile click illusion" (your finger lands on the pad and feels a soft thunk before any pressure — same effect Steam advertises)
  - Scroll-wheel detents on the left pad
- **Dedicated output handle** for haptic writes (a second HID handle on the same device path) so haptic packets don't contend with input reads. SDL/HIDAPI does the same thing on Windows. Without this, sustained rumble drops most packets after the first second.
- **Trigger haptic illusion** — Triton has NO dedicated trigger motors. Steam Big Picture fakes it by firing grip rumble pulses at trigger thresholds; the vibration propagates through the rigid plastic chassis into your trigger finger. We do the same thing: pulses on L2/R2 at 25 / 50 / 75 / 100% pull, asymmetric so L2 only buzzes the left grip and R2 only the right.

### Trackpad behavior
- Per-pad mode selection in device options: **Mouse**, **ScrollWheel**, **RightStick**, **DPad**, **DS4 Touchpad**
- Scroll-wheel mode with configurable haptic detent intensity (sub-saturation gain × cubic onUs ramp so the lower half of the slider is genuinely quiet)
- Tap-to-click + per-pad disable + click-pressure threshold

### Steering wheel
- Sixaxis steering-wheel emulation works on Triton hardware (gyro and accel both feed `DS4StateExposed`; verified the wheel angle code path runs end-to-end and outputs to LX via virtual DS4/X360)

### Extras
- **QuickAccess long-press** (default 3s) toggles both trackpads on/off, optionally remembered across DS4Windows restarts
- **Auto-Pause**: tap a configurable button (default Options) when both grips are released, useful for instant pause on Steam Deck-style "set the controller down" interaction
- **Battery readout** from report `0x43` (Triton-specific `ID_TRITON_BATTERY_STATUS`, decoded as `uint8` at `buf[2]`)
- **Test buttons** on the Steam Controller tab for diagnosing rumble + trackpad haptic
- **Live HID input dump** for protocol exploration

---

## What's broken / known issues

### Bug: must click Start/Stop after auto-reconnect
If the Steam Controller auto-disconnects (idle timeout, low battery, leaves dongle range, gets re-paired) and reconnects on its own, DS4Windows doesn't pick up the new connection automatically. You have to **press Stop and then Start** in the DS4Windows main window once, then the controller becomes usable again. Annoying but consistent.

Workaround: just press Stop/Start. Real fix probably involves listening for HID device-arrival events on the parent device path, not just on the specific HID interface — not implemented yet.

### Other things to know
- **Trigger haptic motors don't exist** in the hardware. The "trigger haptic illusion" is grip rumble bleeding through the chassis. Disable in device options if you don't want it.
- **Trackpad haptic protocol is undocumented**. Only the grip rumble path (`0x80`) is documented in SDL. The trackpad pulse path (`0x81`) was found by brute-force opcode probing on real hardware. Future firmware updates from Valve could change behavior — if your unit suddenly stops haptic-clicking, that's why.
- **No adaptive trigger resistance** like DualSense. Triggers are pure Hall-effect sensors with a spring.
- **Battery byte position is best-effort**. Verified against two real hardware samples (`buf[2]` = `0x56` at 86%, `buf[2]` = `0x64` at 100% on charger), but the rest of the report is still uncharted attribute-bag data.
- **Bluetooth-direct pairing** sometimes fails feature-report writes (lizard-mode disable returns false). USB cable + dongle paths both work. Likely a Windows-side BT-HID-stack limitation, not a code issue. Use the wireless dongle or USB cable.

---

## Configuration: making Steam stay out of the way

Steam aggressively auto-grabs any HID device with Valve's VID. If Steam (or its background service) holds the Triton, DS4Windows can't write feature reports → controller stays in "lizard mode" (firmware default keyboard+mouse emulation) → no game-pad data → Live Diagnostics is empty.

**Quick path**: in Steam → Settings → Controller, turn OFF:
- `Steam Controller Support`
- `PlayStation Configuration Support`

**Robust path** (recommended): install [**HidHide**](https://github.com/ViGEm/HidHide/releases) and:
1. Close DS4Windows.
2. HidHide Config → Devices → tick the Valve Steam Controller entry (VID `28DE` / PID `1302` AND PID `1304` — there can be multiple entries if you've used both USB cable AND the wireless dongle; tick ALL of them).
3. Tick "Enable device hiding".
4. Applications → Add → point at `DS4Windows.exe`. Do NOT whitelist `steam.exe`.
5. Reconnect the controller.

Verify in the DS4Windows log:
```
Steam Controller XX:XX:XX:XX:XX:XX: DisableLizardMode (Steam verbatim) clear=True batchA=True batchB=True unk2e=True unk2d=True imu0x18=True
```
All `=True` → controller fully under DS4Windows control.

If you see `failed to disable lizard mode after 50 retries`, something else (Steam Client Service, Windows BT-HID stack, vendor input filter) is still holding the device. Kill the `Steam Client Service` Windows service, replug the controller, or try a USB cable.

### Forcing PlayStation glyphs in games
- Set DS4Windows output type to **DS4** (not Xbox 360) in your profile.
- Steam → Settings → Controller → "PlayStation Controller Support" → `Enabled`.
- For games that hardcode Xbox glyphs (Cyberpunk 2077, Elden Ring, Forza Horizon 5, Souls games), per-game Nexus mods are still needed.

---

## Build from source

Requires:
- Visual Studio 2022
- .NET 8 SDK
- Windows 10/11

Open `DS4WindowsWPF.sln`, set `DS4Windows` as startup project, build. The Triton support is entirely additive — existing DS4 / DualSense / Switch Pro / Joy-Con paths are unchanged.

---

## Acknowledgements

- [Ryochan7/DS4Windows](https://github.com/Ryochan7/DS4Windows) — the base project this forks
- [libsdl-org/SDL](https://github.com/libsdl-org/SDL) — the only place the Triton HID protocol is partially documented; commits [#15528](https://github.com/libsdl-org/SDL/pull/15528) and [`2e7bd89`](https://github.com/libsdl-org/SDL/commit/2e7bd8902c7c1ee060f7ed517e48cbbf5395af0e) were essential
- [ddeverill/SteamlessController](https://github.com/ddeverill/SteamlessController) — initial reference for the Triton input layout
- [ViGEm](https://github.com/ViGEm) — ViGEmBus + HidHide
- iFixit Triton teardowns for hardware confirmation that the triggers don't have their own motors

---

## License

GPL-3.0 (same as upstream DS4Windows). See `LICENSE`.

---

## Disclaimer (one more time, because it matters)

This was built by iterating live against hardware over many sessions. The code reflects that — there are comments explaining failed approaches, threshold values tuned by feel, "I think this is what Valve does" guesses based on observation. It works on the controller we tested. Your mileage may vary.

If you fix something, find a real-world bug, or have a cleaner protocol decoding — PRs welcome.
