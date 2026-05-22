# Steam Controller (2026) — Protocol Validation Guide

This guide is run **once**, when the physical Steam Controller arrives, to
confirm that the byte layout used in
`DS4Windows/DS4Library/InputDevices/SteamControllerProtocol.cs` still matches
what the firmware sends. The DS4Windows integration was written from a static
reference (`references/SteamController.h`, MIT, mirrored from
SteamlessController). If Valve has changed anything since that header was
written, the smoke tests below will catch it before we hunt phantom bugs
inside the mapper code.

## Pre-flight

1. **Close Steam completely** — including the systray icon. Steam claims the
   vendor HID interface as soon as it sees the controller; while it is
   running, nothing else can open the device.
2. **Use the USB cable** for the first test, not the wireless dongle. Fewer
   moving parts.
3. Have **`SteamControllerProtocol.cs`** open in an editor side by side. You
   will compare the live dump against the offset comments in that file.

## Option A (recommended) — `SteamProbe.exe` from SteamlessController

SteamlessController ships a console diagnostic called `SteamProbe` that does
exactly one thing: dump the raw HID input report bytes as you move the
controller. It is **not** a pre-built asset in the GitHub release — it is a
separate CMake target you build from source. Setup is a one-time, ~5 minute
job.

### Build

Prerequisites: Visual Studio 2022 (or 2025) with the **Desktop development
with C++** workload, plus CMake ≥ 3.20 (the VS installer can pull this in).

```cmd
git clone https://github.com/ddeverill/SteamlessController.git
cd SteamlessController
cmake -B build
cmake --build build --target SteamProbe --config Release
```

The binary lands at `build\Release\SteamProbe.exe`.

### Run

```cmd
build\Release\SteamProbe.exe
```

SteamProbe enumerates HID devices, finds the Valve vendor interface
(`VID 0x28DE`, usage page `0xFF00`), disables lizard mode, and starts
printing one line per input report at roughly 60 Hz. Each line is the full
54-byte 0x42 report in hex.

## Option B — full SteamlessController app as a smoke test

If you only want to verify "does the controller talk to my PC at all?", just
download the SteamlessController installer from the
[v1.1 release page](https://github.com/ddeverill/SteamlessController/releases/tag/v1.1),
install, plug the controller in, and check the tray icon — it should show
"Connected" and the back buttons should behave as left/right click. This
proves the wire side end-to-end but does not give you the raw bytes; for
protocol verification you still want Option A.

## What to compare against `SteamControllerProtocol.cs`

For every report SteamProbe prints, check these four invariants. Each one
maps to a constant in our protocol file.

### 1. Report ID at `buf[0]` must be `0x42`

```
0x42 ?? ?? ?? ...
```

Anything else (`0x43`, `0x44`, …) is a status / secondary-sensor report and
the parser correctly ignores it. We expect to see **mostly** `0x42`.

### 2. Sequence counter at `buf[1]` increments by 1 each frame

```
0x42 0xA1 ...
0x42 0xA2 ...
0x42 0xA3 ...
```

Wraps `0xFF` → `0x00`. If it jumps, you are dropping reports — usually
because Steam started in the background. Re-check that Steam is dead.

### 3. Firmware-info constant at `buf[30..31]` must be `0x03 0x46`

This is the canary. SteamlessController authors document this as a constant
the firmware always writes, and our `SCProtocol.OFFSET_FIRMWARE_CONST = 30`
relies on it. Look at bytes 30 and 31 of the hex line:

```
position: 0  1  2  3  4  5  6  7  8  9 10 ... 28 29 30 31 32 ...
bytes:    42 A1 00 00 00 00 00 00 00 00 ... XX XX 03 46 XX ...
                                                  ^^^^^
                                                  must be 03 46
```

If those two bytes are anything else — **stop**. Valve changed the layout.
Adjust `SteamControllerProtocol.cs` offsets before continuing with
DS4Windows.

### 4. Sticks at rest hover around `0x0000`

With your hands off the controller, bytes 10–17 (left + right stick X/Y as
int16 LE) should read close to zero. Concretely:

```
buf[10] buf[11]  ~ 00 00   (LX low/high)
buf[12] buf[13]  ~ 00 00   (LY)
buf[14] buf[15]  ~ 00 00   (RX)
buf[16] buf[17]  ~ 00 00   (RY)
```

Small drift like `FF FF` (= −1) or `01 00` (= +1) is normal. If you see
values in the thousands at rest, the stick-axis offsets are wrong.

## Live tests with buttons / sticks / triggers

Per button press, watch the bytes change. Quick reference of what should
move (full table is in `SteamControllerProtocol.cs`):

| Action            | Watch byte | Bit / pattern                                           |
| ----------------- | ---------- | ------------------------------------------------------- |
| A button          | `buf[2]`   | bit 0 toggles (`& 0x01`)                                |
| B / X / Y         | `buf[2]`   | bits 1 / 2 / 3                                          |
| D-Pad Up          | `buf[3]`   | bit 5 (`& 0x20`)                                        |
| Steam (Guide)     | `buf[4]`   | bit 0                                                   |
| L4 / L5 paddles   | `buf[4]`   | bits 1 / 2                                              |
| R4 / R5 paddles   | `buf[2]/[3]` | bit 7 (R4) / bit 0 of buf[3] (R5)                     |
| Left stick X      | `buf[10..11]` | int16 LE: full left ≈ `00 80`, full right ≈ `FF 7F` |
| Right trigger     | `buf[8..9]`   | int16 LE: 0 at rest, ramps to `FF 7F` (= 0x7FFF)     |
| Right trackpad on | `buf[4]`     | bit 5 (`& 0x20` = `TPRight`); X/Y at `buf[24..27]`   |

Walk through each one in turn. Any mismatch means the corresponding
`SCProtocol.OFFSET_*` or `SCButtons*` enum value is wrong.

## Action plan if something doesn't match

The constants are deliberately concentrated in one file
(`SteamControllerProtocol.cs`) precisely so a layout change can be fixed in
one place without touching `SteamControllerDevice.cs`.

1. **Off-by-N offset on a single field** (e.g. trigger now at `buf[7]`
   instead of `buf[6]`): adjust the matching `OFFSET_*` constant.
2. **Bit positions of a button byte changed**: adjust the matching
   `SCButtons*` enum bit values.
3. **Firmware constant `buf[30..31]` is different**: the whole report layout
   has shifted. Diff the upstream `references/SteamController.h` against
   the SteamlessController repo's `main` branch — if the upstream has been
   updated, sync our copy.
4. **Report ID isn't `0x42` anymore**: a major protocol revision. File an
   issue against SteamlessController too; ours will follow theirs.

After any change, rebuild DS4Windows and re-run the same SteamProbe checks
above before connecting through the mapper.

## After validation passes

Enable Steam Controller support in DS4Windows:

1. Start DS4Windows.
2. Settings → Devices → tick **Steam Controller** (opt-in by default because
   Valve VID is shared with the Steam Deck and a few other Valve devices,
   and we should not touch them unless the user asks).
3. Plug the controller in (or pair the wireless dongle). It should appear
   as **Steam Controller (2026)** in slot 1, with whatever virtual output
   (X360 / DS4 / DualSense) the active profile specifies.
4. Map the four back paddles in the profile editor — they show up as
   **SideL** (L4), **FnL** (L5), **SideR** (R4), **FnR** (R5) in the
   bindings list.
