# freeOSD

[简体中文](README.zh-CN.md)

freeOSD is a desktop monitor-control application built with **C#, .NET 10, and Avalonia**. It uses DDC/CI to control monitor settings and provides Windows display-mode, color-management, and foreground-app automation features.

## Why freeOSD

freeOSD is being developed for people whose mid-range or entry-level monitors lack useful manufacturer control software, and for people who want different monitor settings applied quickly for different apps. Configure per-app display profiles in **Profiles & Automation**. For example, on a monitor that supports both 4K and 1080p, save an FPS profile at 1080p with a high refresh rate and a desktop profile at 4K with a lower refresh rate, then bind each profile to its app. Enable **Automatically apply resolution and refresh rate from presets** to switch display modes with the foreground app. This opt-in is off by default; each mode change has a 15-second automatic rollback and is confirmed after the app reads back the requested mode.

![freeOSD main window](docs/pic/Screenshot-main.png)

## Features

- **Monitor controls:** Discover available monitors and show brightness, contrast, color-preset, and input-source controls according to each device's reported capabilities. Input-source changes require confirmation. On Windows the picker labels each display with a transient number and the real model ("Display 1 · DELL U2415", localized), taken from the display configuration API and, when that name is missing or a generic placeholder, from the monitor's EDID; **Identify displays** shows that same number in the middle of every screen for five seconds.
- **Windows display settings:** Query and change HDR, resolution, and refresh rate. Resolution and refresh rate are separate operations. A mode change starts a 15-second trial; keep the change to confirm it, or let the app attempt to restore the previous mode when the trial expires.
- **Profiles and automation:** Save and apply monitor presets, including the current resolution and refresh rate and, where the platform reports HDR read/write capability, the HDR state. Review and edit saved values, and enable or disable individual settings. Switch presets based on the foreground application and choose a default preset. Each preset with a saved display mode has its own switch for applying that mode during automatic switching. Each automatic mode change has a 15-second rollback window and must pass readback verification. Automatic application skips input-source changes. Presets, rules and the fallback preset are scoped to the monitor they were saved on: the preset list shows only the selected monitor's own presets, one app can bind different presets on different monitors, and a foreground event resolves its target from the profile's owning monitor (matched by the monitor's session slot identity) rather than from whichever monitor is currently selected, so a preset captured on one display never partially applies to another.
- **Color management:** Import and apply ICC/ICM profiles. SDR RGB calibration creates a separate ICC profile with VCGT data. SDR VCGT calibration is not applied while HDR is enabled. The RGB sliders and profile picker stay disabled until a monitor is selected, and switching monitors resets the RGB draft and profile state so the previous display's values never carry over. Generated profiles and their base-profile backups are isolated per monitor: a profile generated for one display cannot be applied, adopted or deleted on another.
- **Setting ownership:** Each monitor and setting has at most one automated owner: foreground-app automation (rank 1) outranks curve scheduling (rank 2). Manual controls and explicit profile applies are one-shot writes, not arbitration candidates; they run immediately under the same per-monitor serialization, then the next automated refresh reclaims ownership. If no automated candidate remains, the app leaves the hardware unchanged. Rank 0 is inactive-monitor dimming, applied as a brightness output override after the winning source.
- **Daily brightness/color-temperature curves:** Per-display daily curves adjust brightness, contrast and color temperature over the local 00:00–24:00 clock. Anchors are joined by a periodic shape-preserving spline (PCHIP), so the curve is smooth instead of a polyline, passes exactly through every anchor, stays continuous across midnight and never overshoots; the chart and the scheduler sample the same function. The polyline is sampled across the full plot width, so both edges lie on the curve itself: times before the first anchor continue the segment that wraps in from the previous day's last anchor, and 24:00 samples the same value as 00:00, so there is no flat run and no kink at either edge. Dragging an anchor shows a small translucent readout of its local time and device value. On discrete channels such as color temperature the y-axis marks the device's real reported options at their true positions (thinned to about five labels when the list is long) instead of a minimum/midpoint/maximum triple, so every tick is a value the curve can actually write; an option whose temperature cannot actually be read — a vendor-defined code such as 0x0B, or a description that only says "warm" — gets no tick and no label at all rather than an invented Kelvin value, and a channel where no option can be named gets no horizontal grid. Each curve card pairs its chart (left) with its own anchor list (right): rows show each anchor's local time and the device value it writes (brightness as the reported number, color temperature as a readable Kelvin label such as 6500 K, falling back to a localized "custom color temperature 0xNN" label for vendor-specific codes), a compact per-row delete button removes exactly that anchor, and the list and the chart share one selection so the highlighted anchor is always the same. Click empty plot space to add an anchor, drag an anchor to move it, drag empty plot space horizontally to pan the time window, and use the wheel to zoom. A vertical marker shows where "now" falls on the curve, read in the curve's own zone (the recipe's zone for generated curves, the host's local time for hand-drawn ones), so a curve generated for another zone does not get a marker placed by this machine's clock. Curves are saved per monitor. If the display's DDC/CI capability list cannot be read, the card says the writable range is unknown instead of claiming the channel is unsupported: saved anchors stay visible and deletable, but nothing is written. Curves only write to displays that report writable brightness (VCP 0x10), contrast (VCP 0x12) or color-temperature (VCP 0x14) controls; color temperature is limited to the options the monitor actually reports. Windows only; Linux does not currently implement the DDC/CI backend and does not support curve scheduling. Turn on **Automatic curves** and freeOSD generates the selected channels' curves from the display's latitude, longitude, IANA time zone and that day's real sunrise and sunset — bright and cool by day, dim and warm at night, with configurable blend windows around sunrise and sunset. The generated anchors are ordinary anchor points joined by the same periodic spline, so quantization, evaluation and scheduling are unchanged; only the provenance differs. Manual and automatic curves are stored separately per channel, and the automatic card's per-channel checkboxes (**Brightness** / **Contrast** / **Color temperature**) decide which one each channel follows: with the master switch on and a channel ticked that channel uses its generated curve, otherwise (switch off, or channel unticked) it uses its own hand-drawn curve. The ticked channels are saved per monitor, so a restart restores the same combination; the master switch itself is a per-monitor setting (see below). While the master switch is off the whole card is read-only apart from the switch itself, and **Regenerate** only ever writes the ticked channels. Neither the master switch nor the checkboxes touch a channel's own **Enable** switch: that one is stored with the manual curve and decides whether the channel is written at all, so ticking an automatic curve for a channel you switched off still leaves it off. Generated curves carry the date they were generated for, in the recipe's time zone, and are regenerated when that date changes (a five-minute UI-thread timer covers midnight rollover, a time-zone edit and waking from sleep). Editing a generated curve is allowed but never silent: the edit goes to a draft, a translucent bar floating over the top of the page (no reflow) names the channel with unsaved edits and offers **Save as manual curve** / **Cancel** (also Ctrl+S / Esc inside the chart). Saving writes that channel's own manual curve and unticks it, so from then on the channel follows its manual curve and the next day never overwrites it; the master switch stays as it is and the other channels can stay automatic. Cancelling restores whichever curve was in effect for that channel. Polar day, polar night, a missing sunrise/sunset, or a display whose color-temperature steps cannot be named all fall back to a constant curve with an explicit note instead of a half-built one. Curves are evaluated against each curve's own clock: manual anchors are host-local wall-clock times, so editing the recipe zone never shifts a hand-drawn curve, and a zone that cannot be resolved falls back to host-local time with a warning instead of stopping the schedule. Scheduling status is pushed only when the result actually changes rather than re-posting the same line every 30 seconds. A curve file that cannot be used — empty, malformed, an unknown schema, another monitor's identity, or unreadable because it is locked — never stops the page and never gets overwritten: the curves keep showing the display's current values with an explicit warning, a `*.corrupt-<utc>.json` copy is written beside the original, and every later save is refused until the file is dealt with by hand. A first run (no file yet) simply creates the curves from the current values and writes them once. An unreadable file is never a dead end: while that state lasts the page shows one collapsed card with a “Rebuild curve file” button, which asks for confirmation, copies the old file aside as a corrupt copy and only then writes the curves currently on screen — if the copy cannot be written, nothing is touched and the original stays as it was. Automatic mode is a separate saved flag from whether the anchors were generated, so the switch survives a restart; if an explicit generation cannot write a single curve, the reason is reported and the switch stays where the user put it, because it is that monitor's own source mode rather than a shared setting. A save that fails leaves no stale temporary file behind. Blend windows accept 5–240 minutes — the input rejects 0 with a range message that matches the generator's own clamp — and a drag that would squeeze two anchors closer than half a minute is refused, as is clicking an existing anchor (that selects it instead of adding a near-duplicate). The channel list itself is data, not UI code: every curve channel is one row in a Core descriptor table (title, VCP code, continuous or discrete, recipe range and defaults, device-value conversion, capability mapping), and the page, the automatic recipe, persistence, scheduling and status text all iterate that table, so adding a channel touches one row instead of a dozen `if` branches. The automatic-curve card keeps only its title, description and enable switch visible, and moves every other parameter into a collapsed "Automatic curve parameters" expander whose rows are, in order, the channel checkboxes with the regenerate button at the far right, the time zone, latitude and longitude, day/night brightness, day/night contrast, day/night color temperature, and the two blend durations; every field in that panel has the same width and is left-aligned, so the label and field columns line up across rows. Day and night color temperature become dropdowns over the display's real reported 0x14 options whenever those options can be read as Kelvin, and fall back to plain text fields when the display reports no usable option. The automatic/manual source switch is a per-monitor setting: loading a monitor restores that monitor's own mode (stored in its curve document), toggling it changes only the current monitor, and switching displays never carries the previous monitor's mode over. The app-wide scheduler is a separate background service: all discovered monitors run as continuous tasks, the scheduler walks every monitor's snapshot on each tick and writes by monitor id plus the channel's VCP code (never through the selected monitor or its bound controls), so changing the UI selection never pauses the other displays. A monitor whose curve document is unusable, or whose capability range is not known yet, is paused safely instead of being written; a rescan rebuilds the task set, drops only the monitors that disappeared, and advances a per-monitor generation so an in-flight write is rejected rather than landing on a changed screen. Curve documents are schema 6: schemas 1–5 are still read, but their per-monitor mode is migrated to false (the old app-level switch is not inherited), all anchors, recipe and per-channel selections are preserved, and the migrated document is written back as schema 6; a new monitor defaults to false. A monitor with no stored document yet is created from its current values with the mode off; the legacy per-monitor `AutoEnabled` field is not inherited (schemas 1–5 migrate to false), and the migrated document is persisted as schema 6.
- **Appearance and tray:** Simplified Chinese, Traditional Chinese, English, Spanish and Japanese UI, system/light/dark themes, accent colors, Windows sign-in startup, and a system-tray icon.
- **Auto-dim inactive displays (Windows):** On multi-monitor Windows setups, a display the pointer has left is dimmed to the configured level (25% by default) after the configured idle timeout (30 seconds by default), via a brightness `OutputOverride` applied after the arbitration winner — candidates keep updating underneath, and moving the pointer back (or disabling the feature, or exiting the app) clears the override and reapplies whichever target arbitration currently selects. Displays with no curve/automation brightness candidate are dimmed and restored through a one-shot manual write from the raw value captured at the dim edge. A single display never dims, and a pointer in an inter-monitor gap keeps the last active display. The Settings page card has the global switch (off by default; a failed save rolls it back and reports instead of claiming settings that would be lost on restart), dim-brightness and idle-timeout editors with an Apply button, and a "?" hover-help icon by the title. Linux has no global pointer capability and shows the unsupported state; the dimming behavior still awaits Windows hardware validation.

DDC/CI requires a compatible monitor and connection path, and must be enabled in the monitor's on-screen menu. Monitor-control writes take effect immediately. Installing an ICC profile may require administrator privileges. Capabilities vary by monitor, GPU, driver, and connection type; some Windows hardware operations still need validation on target devices.

Display numbers are transient: they are derived from the current desktop layout (left-to-right, then top-to-bottom, with the display name and physical monitor index as deterministic tie breakers) and are never persisted, so a rescan or a new arrangement can renumber the displays. Model names come from the Windows display configuration API, then the monitor's EDID (monitor-name descriptor `0xFC`, read from the device instance under `HKLM\SYSTEM\CurrentControlSet\Enum\DISPLAY`), and finally the `model(...)` section of the DDC/CI capability response that is already read for the controls — for example `model(Model: Mi Monitor)` resolves to `Mi Monitor`. A placeholder such as "Generic PnP Monitor" is never shown as a model and never overrides a DDC-reported one; the DXVA2 description is used only when no real model can be read. EDID and registry access are optional: if they fail, discovery still succeeds and no serial number is exposed. Mirrored outputs share one logical desktop area, so the identify overlay draws a single number for that area.

Monitor switching is cached to keep it responsive: the capability response of each monitor is kept for the session (dropped when a rescan replaces the display list, and a read that spans a rescan is not cached), and once a monitor's controls have been read, freeOSD prefetches the capability string and initial VCP values of the other discovered monitors in the background, one monitor at a time, without blocking the selected screen. DDC/CI access is serialized per monitor, so background work on one display never delays another display's foreground load. Selecting a monitor whose complete VCP snapshot is no more than five seconds old rebuilds its controls from memory instead of reading the hardware again. Any write the app performs — manual control, preset automation, or a daily curve — and every rescan invalidate the affected snapshots immediately, so a change made in the monitor's own on-screen menu can take up to five seconds to appear in the UI.

Startup scanning and manual rescanning share the same recovery path. A Windows I2C transmission or DDC/CI checksum read error is retried once after 250 ms; if a VCP value still cannot be read, only that curve channel is marked unknown and kept from writing, while other readable channels remain available. If the capability list stays unavailable, curve scheduling remains paused until a later successful scan.

## Platform support

- **Windows:** The primary hardware backend currently provides DDC/CI, HDR, display modes, ICC/RGB color management, foreground-app monitoring, tray integration, and sign-in startup. Monitor discovery also reports each display's desktop position, which drives the transient picker numbers and the identify overlay. Hardware combinations still require validation.
- **Linux:** The app uses a cross-platform UI and Core contracts, but the Linux DDC/CI backend and desktop integrations have not been implemented. Linux hardware support is not currently claimed.

## Download and use

The [Windows builds workflow](.github/workflows/windows-native-aot.yml) creates Windows x64 build artifacts. These are GitHub Actions artifacts, not long-term packages published on the GitHub Releases page, and are retained for 14 days. Download them from **Actions → Windows builds → a workflow run → Artifacts**.

| Artifact | Contents | Requirement to run |
|---|---|---|
| `freeOSD-win-x64-native-aot` | Self-contained Native AOT application; `.pdb` debug symbols are excluded | Windows x64; no separate .NET Runtime installation required |
| `freeOSD-win-x64-framework-dependent` | Framework-dependent publish output; `.pdb` debug symbols are excluded | Windows x64; a compatible .NET 10 Runtime must be installed |

Download and extract the artifact, then run `freeOSD.exe`. On first use, enable DDC/CI in the monitor's menu and rescan in freeOSD. Automatic preset switching is off by default and can be enabled on the **Profiles & Automation** page.

### Publishing a release

The [Release workflow](.github/workflows/release.yml) is triggered manually from `master` (**Actions → Release → Run workflow**). It reads the version configured in `src/MonitorControl.App/MonitorControl.App.csproj` (`<Version>`, `X.Y.Z`), refuses to run if that tag already exists, tags the current commit `vX.Y.Z`, builds both Windows x64 archives on the tag, and creates a GitHub Release whose notes are grouped from conventional-commit prefixes (`feat`, `fix`, `docs`, …) plus download instructions. Both archives are attached as zip files. Bump `<Version>` and commit before dispatching a release. A failed build leaves the tag in place for inspection; delete it before re-running.

## Project structure

```text
.github/workflows/                     Windows x64 Native AOT and framework-dependent publishing
assets/                                 Application icons
docs/                                   Technical documentation, FAQ, and screenshots
src/MonitorControl.App/                 Avalonia UI, navigation, view models, and composition
src/MonitorControl.Core/                Cross-platform models, service contracts, and use cases
src/MonitorControl.Platform.Windows/    Windows DDC/CI, display settings, and system integrations
tests/MonitorControl.Core.Tests/        Hardware-independent Core checks
MonitorControl.sln                      .NET solution
```

The dependency direction is `App → Core ← Platform adapters`. Core does not depend on Avalonia or platform-specific APIs; platform features are provided through Core contracts. See [`UI-DESIGN.md`](UI-DESIGN.md), [`plan.md`](plan.md), and [`docs/core-contracts.md`](docs/core-contracts.md) for more details.

## Development and build

- .NET SDK 10.0.x; projects target `net10.0`.
- Local Windows Native AOT publishing requires a Windows C++ toolchain, such as the **Desktop development with C++** workload in Visual Studio 2022. GitHub Actions uses a Windows 2022 runner.

Run these commands in PowerShell from the repository root:

```powershell
$env:AVALONIA_TELEMETRY_OPTOUT = '1'
dotnet restore .\MonitorControl.sln
dotnet build .\MonitorControl.sln --no-restore -m:1 -v:minimal
dotnet run --project .\src\MonitorControl.App\MonitorControl.App.csproj
```

When building from a Codex sandbox on Windows, the sandbox may mark generated executables with a low-integrity label. To build an executable without that label, set `BaseOutputPath` to a writable directory outside the sandbox worktree:

```powershell
$buildRoot = 'C:\Build\freeOSD\' # Choose a writable path outside the sandbox worktree.
dotnet build .\src\MonitorControl.App\MonitorControl.App.csproj --no-restore -m:1 -v:minimal -p:BaseOutputPath=$buildRoot
```

The app executable is written under `Debug\net10.0` or `Release\net10.0` beneath `$buildRoot`, depending on the selected configuration.

Run the hardware-independent Core checks:

```powershell
dotnet run --project .\tests\MonitorControl.Core.Tests\MonitorControl.Core.Tests.csproj
```

Publish Windows x64 builds locally:

```powershell
# Self-contained Native AOT; the target machine does not need a separate .NET Runtime
dotnet publish .\src\MonitorControl.App\MonitorControl.App.csproj -c Release -r win-x64 --self-contained true -p:PublishAot=true

# Framework-dependent; the target machine needs a compatible .NET 10 Runtime
dotnet publish .\src\MonitorControl.App\MonitorControl.App.csproj -c Release -r win-x64 --no-self-contained
```

## Planned work

- **Linux backend:** Implement monitor discovery and DDC/CI for Linux, then validate against named distributions, desktop environments, and X11/Wayland sessions. Evaluate tray, sign-in startup, refresh-rate, and HDR support separately.
- **OSD/VCP recognition and diagnostics:** Capture monitor OSD states and VCP snapshots, compare state changes, verify candidate mappings, and add report import/export with safe restoration.
- **Advanced color management:** Evaluate MHC2/HDR calibration, per-monitor profile lifecycles, and more complete brightness and white-point calibration.
- **Hardware validation and releases:** Expand validation across monitors, GPUs, and drivers. Formal GitHub Releases and installers may be added as release requirements evolve.

These items are not complete. See [`plan.md`](plan.md) for current implementation status and platform limitations.

## License

This project is licensed under the [MIT License](LICENSE), SPDX identifier `MIT`. MIT is an OSI-approved permissive open-source license. [License details](https://opensource.org/license/mit).

## Acknowledgements

Thanks to [Avalonia UI](https://github.com/AvaloniaUI/Avalonia) for the cross-platform .NET UI framework, and to [TKCode.Arc](https://github.com/AIDotNet/TKCode.Arc) for Avalonia controls and design tokens.
