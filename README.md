# GOING DARK

**One button. One purpose. Go dark.**

A portable Windows utility that finds the RGB lighting on your PC and turns it off. No installer,
no account, no cloud, no telemetry. Copy one 70 MB executable to a machine and press the button.

```
DETECT  ->  DARK
```

![GOING DARK ready to run](Assets/screenshot-ready.png)

## Download

Grab `GOING-DARK.exe` from the [Releases](../../releases) page. That single file is the whole
application — Windows 10/11 x64, self-contained, nothing to install. It does not need .NET, a
Visual C++ runtime, or OpenRGB in order to launch.

## What it actually does

GOING DARK is a front end for real lighting control interfaces. It never simulates anything, and
it never claims a device went dark unless it read the device back and confirmed it.

1. Inventories the machine's hardware over WMI — motherboard, memory, GPU, USB and HID peripherals.
2. Detects which RGB control backends are usable right now.
3. Detects which vendor RGB applications are installed and running, and warns when two of them
   are likely to fight over the same LEDs.
4. Saves the current lighting configuration.
5. Turns off every device a backend can actually control.
6. Reads the state back and reports precisely what happened.

| State | Meaning |
|---|---|
| `ALL DARK` | Every controllable device is off |
| `PARTIALLY DARK` | Some devices could not be controlled — the count is shown, not hidden |
| `NO RGB DETECTED` | Nothing RGB-capable was found |
| `BACKEND UNAVAILABLE` | No control backend is usable on this machine |
| `CONTROL ERROR` | A backend failed |

![System dark](Assets/screenshot-dark.png)

## Backends

| Backend | Control | How |
|---|---|---|
| **OpenRGB** | Full | Native implementation of the OpenRGB SDK network protocol (TCP 6742). Enumerates controllers, zones, modes and LEDs; turns each device off through whichever mechanism it actually exposes; verifies by reading the state back; saves and reloads a server-side profile for restore. |
| **Razer Chroma** | Session | Documented Chroma SDK REST interface on `localhost:54235`. |
| **Corsair iCUE** | Session | Public iCUE SDK v4, loaded at run time from an existing iCUE installation. |
| **Logitech** | Session | Logitech Illumination SDK, if `LogitechLedEnginesWrapper.dll` is present. |
| ASUS Aura, MSI Mystic Light, Gigabyte RGB Fusion, ASRock Polychrome, SteelSeries GG, NZXT CAM | Detection only | Reported as `DETECTED`; every control call returns `NOT SUPPORTED`. |

**On the detection-only backends.** These vendors publish no local control interface that an
application like this can legitimately use — their SDKs are unavailable, require a vendor-signed
binary, or are simply undocumented. Reverse-engineering a proprietary protocol just to claim a
compatibility checkbox is not something GOING DARK does. Their hardware is usually reachable
through OpenRGB anyway, which is why OpenRGB is the primary backend.

**On "session" control.** Razer, Corsair and Logitech only keep lighting off while an application
holds an open SDK session. The moment GOING DARK exits, the vendor software takes lighting back.
Devices in that situation are marked `DARK*` in the UI and the CLI, and the note is repeated in
the status line — it is a real limitation of those SDKs, not something to gloss over. OpenRGB
writes to the hardware directly and has no such caveat.

### OpenRGB is optional

If OpenRGB is not installed, GOING DARK still launches and reports:

```
OPENRGB    ○ NOT INSTALLED
```

GOING DARK does not bundle, download or install OpenRGB, and never starts it behind your back.
Click the OPENRGB row in the backend list for an explanation; if an installation is found but its
SDK server is not answering, that panel offers to launch it — only after you confirm.

## Command line

`--dark` performs exactly the same hardware operation as the button. There is no separate CLI
implementation.

```
GOING-DARK.exe                 launch the console UI
GOING-DARK.exe --dark          turn every controllable RGB device off
GOING-DARK.exe --restore       restore the lighting saved before going dark
GOING-DARK.exe --scan          list backends and devices, change nothing
GOING-DARK.exe --status        report the current state
```

Options: `--silent` (exit code only), `--out <file>` (write the report to a file),
`--hold <seconds>` (keep vendor SDK sessions open so session-held devices stay dark),
`--tray` (start minimised), `--help`, `--version`.

Because the executable is a GUI subsystem binary, a shell returns before its output appears. For
scripting, use `--out` or read the exit code:

```powershell
$p = Start-Process GOING-DARK.exe -ArgumentList '--dark','--silent' -Wait -PassThru
switch ($p.ExitCode) { 0 {'all dark'} 1 {'partial'} 2 {'no rgb'} 3 {'no backend'} 4 {'failed'} }
```

### Exit codes

| Code | Meaning |
|---|---|
| 0 | Success — every controllable device was handled |
| 1 | Partial success — some devices could not be controlled |
| 2 | No RGB detected |
| 3 | Backend unavailable |
| 4 | Operation failed |

## Features

| | |
|---|---|
| **Emergency dark** | Fires every available backend concurrently, skipping the staged sequence |
| **Restore** | Reinstates the saved configuration — mode, colours, brightness, speed — via an OpenRGB server-side profile, falling back to per-device replay. Reports `RESTORE LIMITED` when the previous state cannot be reproduced exactly |
| **Tray** | Status, GO DARK, RESTORE RGB, RESCAN DEVICES, OPEN, EXIT |
| **Shortcut** | `Ctrl+Shift+D` while the window is focused. No global hotkey is installed by default |
| **Auto dark on start** | Off by default |
| **Start with Windows** | Off by default; writes one `HKCU\...\Run` value only when you tick the box |
| **Diagnostic log** | Live in-app view plus a rolling file. Never records credentials or user data |
| **Settings** | Accent (green / cyan / purple / red), animation level, backend mode, sound (off by default) |

## Storage

GOING DARK keeps its log, settings and saved lighting state in `GoingDark.Data` next to the
executable. If that folder is not writable — for example under `C:\Program Files` — it falls back
to `%LOCALAPPDATA%\GoingDark`. Nothing else on the system is touched.

## Safety

GOING DARK only talks to RGB control interfaces. It does not modify Windows security settings,
Defender, the firewall, boot configuration, user accounts, network configuration, BIOS settings,
clocks or voltages; it does not delete files or kill processes. It does not require Administrator
to launch, and it never attempts to bypass UAC.

It also never touches other people's RGB software. Vendor applications are detected and reported;
they are never uninstalled, disabled, terminated or reconfigured. When a conflict is likely, the
UI says so and offers `TRY ANYWAY` — the decision stays with you.

The application makes no outbound network connections. The only sockets it opens are to
`127.0.0.1` (the OpenRGB SDK server and the Razer Chroma SDK server).

## Building from source

Requires the .NET 8 SDK.

```powershell
.\publish.ps1
```

Produces `publish\GOING-DARK.exe` — win-x64, self-contained, single file, ReadyToRun. Trimming is
deliberately disabled: it breaks WMI and WPF reflection. `InvariantGlobalization` is deliberately
disabled too — WPF's font cache fails to initialise without globalization data, which kills text
rendering at startup.

`tools\make-icon.ps1` regenerates the application icon; the `.ico` is committed, so a normal build
does not need it.

### Verification hooks

The application can be checked without driving the desktop:

```powershell
GOING-DARK.exe --selftest              # build and lay out every window, exit 0 / 4
GOING-DARK.exe --render out.png        # render its own window to a PNG
GOING-DARK.exe --render out.png --render-dark
```

## Tested

Verified against a mock OpenRGB server exercising every code path — motherboard, RAM, GPU, cooler,
keyboard and mouse controllers, plus a controller with no off-capable mode and a controller whose
firmware ignores host writes — and against a real local OpenRGB installation.

Covered: all four off strategies (dedicated `Off` mode, per-LED black, zero brightness,
mode-specific black), read-back verification, profile save and reload, all five exit codes, no
devices, no backend, OpenRGB not running, and running as a normal user. Idle: ~40 MB working set,
0 % CPU; ~1.1 s from launch to visible window.

Not covered by automated testing here, for lack of the hardware: the Razer, Corsair and Logitech
vendor SDK backends, the vendor-software conflict banner, and elevated operation.

## Limitations

- OpenRGB devices that expose no off-capable mode are reported `UNSUPPORTED`. They are counted and
  named, never silently skipped.
- Session-held vendor devices revert when GOING DARK exits. Use `--hold` or leave the app in the tray.
- Restore is only as good as what a backend can read back. Razer and Corsair cannot report their
  current lighting at all, so restoring them hands control back to the vendor software instead.
- Motherboard and memory lighting is normally reached over SMBus, which OpenRGB may need
  Administrator rights to use. GOING DARK itself does not.

## Licence

MIT
