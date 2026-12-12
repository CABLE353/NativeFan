# NativeFan

A lightweight, native Windows motherboard fan controller built in C# / WinForms on top of [LibreHardwareMonitorLib](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) and [PawnIO](https://pawnio.eu/).

Designed as a fast, no-nonsense alternative to bloated fan control suites—using standard Win32 controls, stable hardware sensor IDs, and aggressive sleep/hibernation recovery so your fans actually stay at your configured speeds after waking up.

<!-- Replace with your own screenshot -->
<!-- ![NativeFan UI](docs/screenshot.png) -->

## Features

- **Native Win32 UI:** Zero Electron/WPF bloat, blends seamlessly with classic and modern Windows themes, and minimizes cleanly to the system tray.
- **Stable Hardware IDs & Flexible Pairing:** Tracks PWM channels by their underlying Super I/O identifier (e.g., `/lpc/nct6796dr/0/control/3`), lets you rename headers freely, and allows pairing any control channel with whichever RPM sensor physically responds.
- **Three Control Modes per Header:**
  - **BIOS Auto** – Leaves the header untouched on your motherboard's BIOS curve.
  - **Fixed %** – Instant live slider and numeric override.
  - **Temp Curve** – Linear ramp tied to any detected CPU, GPU, or motherboard temperature sensor with 2 °C hysteresis to prevent fan hunting.
- **Reliable Sleep & Hibernation Recovery:** Listens to native `WM_POWERBROADCAST`, power resume, logon/unlock events, and a wall-clock jump watchdog. On wake, reopens hardware access and forces staggered Super I/O register rewrites (bypassing LibreHardwareMonitor's duplicate-value caching) to override BIOS fan resets.
- **Hide Unused Headers:** One-click **Hide 0 RPM** filter hides unused headers set to `BIOS Auto` while keeping active or manually controlled channels visible.
- **Fail-Safe by Default:** Restores BIOS fan control automatically on clean exit, shutdown, suspend, or unhandled exception.
- **Silent Elevated Startup:** Optional **Start with Windows (No UAC)** toggle registers a highest-privilege Task Scheduler logon task so it starts minimized to the tray without UAC prompts.

## Requirements

- **OS:** Windows 10 or Windows 11 (64-bit)
- **Driver:** [PawnIO](https://pawnio.eu/) (signed Ring 0 driver used by `LibreHardwareMonitorLib` to communicate with motherboard Super I/O chips)
- **Runtime:** [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) *(not required if using a self-contained build)*
- **Privileges:** Administrator (required to access the Super I/O controller via PawnIO)

## Installation

### Option 1: MSI Installer (Recommended)
1. Install **[PawnIO](https://pawnio.eu/)** if it is not already present on your system.
2. Download and run `NativeFan-1.0.0-x64.msi` from the [Releases](https://github.com/CABLE353/NativeFan/releases) page.
3. Launch **NativeFan** from the Start Menu.

> Uninstalling via Windows Settings / Control Panel gracefully closes NativeFan (restoring BIOS fan defaults) and removes the `NativeFan_AutoStart` scheduled task if enabled. Upgrading to a newer MSI preserves your existing `config.json`.

### Option 2: Portable Build
1. Extract the portable archive to a permanent folder (e.g., `C:\Tools\NativeFan`).
2. Run `NativeFan.exe` as Administrator. All settings are stored in `config.json` next to the executable.

## Usage

1. Launch **NativeFan** and identify your headers by switching a channel to **Fixed %** and moving the slider.
2. Select the matching **RPM Sensor** from the dropdown (some motherboards number PWM and tachometer pins differently) and give the header a custom name.
3. Choose **BIOS Auto**, **Fixed %**, or **Temp Curve** for each active header, optionally check **Hide 0 RPM**, and click **Save Config**.
4. **Minimize** sends NativeFan to the system tray while keeping fan control active. **Closing (`X`)** or clicking **Exit (Restore BIOS)** from the tray menu cleanly shuts down and hands all headers back to BIOS.
5. Check **Start with Windows (No UAC)** and **Start Minimized** for hands-off background operation.

## Building from Source

### Portable Build
Requires the [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0):

```bat
git clone [https://github.com/CABLE353/NativeFan.git](https://github.com/CABLE353/NativeFan.git)
cd NativeFan
build.bat