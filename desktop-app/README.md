<div align="center">

# FluxDesk Desktop Application
### Standalone Virtual Desktop Dynamic Wallpaper Engine for Windows 11
**Project FluxDesk • Desktop Reference Implementation**

[![Platform: Windows 11](https://img.shields.io/badge/Platform-Windows%2011%20(21H2--25H2)-0078d4?style=flat-square&logo=windows11&logoColor=white)](https://microsoft.com)
[![Language](https://img.shields.io/badge/Language-C%23%20%7C%20WPF-239120?style=flat-square&logo=c-sharp&logoColor=white)](https://docs.microsoft.com/dotnet/csharp/)
[![Runtime](https://img.shields.io/badge/Runtime-.NET%20Framework%204.8-512bd4?style=flat-square&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-success?style=flat-square)](LICENSE)

<br/>

<p align="center">
  <b>A zero-dependency Windows desktop utility that assigns, preloads, and cycles distinct wallpapers across all active virtual desktops with real-time preview cards and system tray controls.</b>
</p>

</div>

---

## Overview

The **FluxDesk Desktop Application** is the standalone reference implementation of Project FluxDesk. Built in C# using WPF and the Windows .NET Framework 4.8 runtime (pre-installed natively on Windows 10 and 11), it requires no third-party package managers, dependencies, or installers.

It continuously coordinates with Windows Desktop Window Manager (DWM) through internal Shell COM interfaces to ensure each virtual desktop maintains a dedicated background texture in memory. This eliminates the black screen lag experienced when switching desktops using trackpad gestures.

---

## Key Features

- **Per-Desktop Preloading & All-Desktop Prewarm**: Each virtual desktop is allocated a unique wallpaper from your selected folder, preloaded into DWM, and pre-warmed across all virtual desktops in closest-first order (`IThumbnailCache` shell cache + low-priority OS standby cache).
- **Resilient COM Lifetime & Recovery**: Releases Shell COM proxies deterministically and automatically reconnects when `explorer.exe` restarts or RPC connections disconnect.
- **Original Wallpaper Backup & Exit Restore**: Snapshots pre-existing virtual desktop wallpapers on startup (and baseline fallback) and restores them cleanly on exit when enabled.
- **Per-Desktop Overrides (Slots 1-4)**: Pin dedicated images to Desktops 1-4 from each desktop card while excluding pinned images from the rotating pool and reverting Windows-cloned overrides on newly created desktops.
- **Global Hotkeys**: Register system-wide keyboard shortcuts (`Cycle Active` with rotation deduplication and `Refresh Folder` rescan) with conflict and modifier validation.
- **Dynamic Slideshow**: Automatically rotates unpinned desktops at user-defined intervals (1, 5, 10, 15, 30, or 60 minutes, or manual mode).
- **Fluent Dark Dashboard**: Displays live desktop thumbnail preview cards, `ACTIVE` / `PINNED` badges, prewarm engine status, hotkey controls, and individual re-roll/pin/switch actions.
- **System Tray Integration**: Operates unobtrusively in the background with context menu actions to rotate, toggle shuffle, or pause rotation.
- **Instant Compilation**: Built-in batch script compiles the complete application in under two seconds using Windows' native `csc.exe` compiler.

---

## Architecture

The application is structured into modular service components:

- **`src/NativeMethods.cs`**: Declares internal Windows 11 Shell COM interfaces (`IVirtualDesktopManagerInternal`, `IVirtualDesktop`, `IServiceProvider10`), Win32 P/Invoke signatures, and COM disconnect detection helpers.
- **`src/VirtualDesktopService.cs`**: Handles deterministic COM cleanup (`IDisposable`), disconnect recovery, desktop enumeration, and programmatic wallpaper assignment.
- **`src/ThumbnailPrewarmer.cs`**: Dedicated below-normal STA worker that warms Shell `IThumbnailCache` thumbnails, `TranscodedWallpaperCache` entries, and low-I/O OS standby pages across all virtual desktops in closest-first order.
- **`src/HotkeyManager.cs`**: Hidden `NativeWindow` global hotkey sink supporting `Cycle Active` and `Refresh Folder` shortcuts with modifier enforcement and locale-aware key parsing.
- **`src/WallpaperRotator.cs`**: Manages wallpaper indexing, backup/restore snapshots, per-desktop overrides, cycled-wallpaper deduplication, and countdown timer dispatch.
- **`src/ConfigManager.cs`**: Handles application settings persistence (`%APPDATA%\FluxDesk\config.json`), override normalization, backup state, and Windows Run autostart registry integration.
- **`src/WallpaperEngineGuard.cs`**: Detects running Wallpaper Engine processes and provides collision prevention guidance.
- **`src/TrayIconManager.cs`**: Manages the system tray icon, custom GDI+ icon rendering, and context menu events.
- **`src/MainWindow.cs`**: Fluent dark mode WPF interface displaying live desktop cards, override pinning, restore-on-exit toggle, hotkey controls, and prewarm metrics.
- **`src/App.cs`**: Application entry point with single-instance mutex enforcement, global hotkey wiring, startup backup, and clean exit restore.

---

## Building from Source

The project can be built without Visual Studio or the .NET SDK using the native Windows Framework compiler:

```cmd
build.bat
```

This compiles all source files into a standalone `FluxDesk.exe` binary in the current directory.

---

## License

This software is released under the **MIT License**. See [LICENSE](LICENSE) for details.
