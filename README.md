# CoreSpectre

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-0078D6)](https://github.com/mrebardo/core-spectre)
[![Framework](https://img.shields.io/badge/.NET-10.0%20WPF-512BD4)](https://dotnet.microsoft.com/)
[![Language](https://img.shields.io/badge/C%23-13.0-239120)](https://learn.microsoft.com/dotnet/csharp/)
[![Release](https://img.shields.io/badge/Release-v1.4.0-success)](https://github.com/mrebardo/core-spectre/releases)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

High-performance Windows system utility, real-time hardware telemetry monitor, and gaming resource manager built with C# 13 and .NET 10 (WPF).

![CoreSpectre Preview](docs/preview.png)

---

## Overview

CoreSpectre provides real-time system monitoring, dual-engine memory and CPU optimization, game process prioritization, and disk maintenance within a single, low-overhead desktop interface designed with engineering minimalism.

## Features

### Hardware Telemetry
- Real-time tracking of CPU load, RAM allocation, and storage drives via WMI and Win32 Native APIs.
- Detailed operation log with timestamps and horizontal navigation.

### Resource Optimization
- Memory purge: working set trimming via native Win32 `EmptyWorkingSet` (protecting critical Windows and antivirus processes) plus on-demand Windows **Standby List** flushing (`NtSetSystemInformation`) with seamless UAC elevation.
- Reversible CPU balancing: applies Windows EcoQoS (`PROCESS_POWER_THROTTLING_EXECUTION_SPEED`), `MEMORY_PRIORITY_LOW`, and `BelowNormal` priority to background utilities with one-click restore (`Restore CPU`).

### Game Mode
- Automatic detection of active game sessions with instant execution priority boost and automatic priority restoration on exit.
- Storage-wide game library scanner with NTFS Junction deduplication and Minecraft launcher filtering.
- **Game automation (Settings → Game automation):** while a game runs, CoreSpectre can switch on Windows Game Mode (if it is off), turn off mouse acceleration while a shooter is running (well-known shooters are detected automatically, you can add your own), and turn off the Sticky Keys shortcut in every game. Mouse acceleration and Sticky Keys are put back when the game closes; a setting you already had in place is never touched.

### Windows Tweaks
- A dedicated **Tweaks** tab with small, reversible per-user Windows settings, grouped by topic (Games, Mouse and keyboard, File Explorer, Privacy, System): Windows Game Mode, background game recording (Game DVR), mouse acceleration, Sticky Keys shortcut, file extensions, hidden files, advertising ID, menu delay and desktop startup delay.
- Every tweak is an on/off switch that shows its real current state, needs no administrator rights, saves the original values to `tweaks-backup.json` (next to the settings file) before the first change, and restores exactly those values when switched off. Writes are verified by reading them back, and a failed change is rolled back.
- Mouse acceleration and the Sticky Keys shortcut apply immediately; menu delay and the desktop startup delay take full effect after signing out and back in. File Explorer tweaks offer a **Restart Explorer** button (only while a restart is actually needed) that closes Explorer cleanly so desktop icon positions are saved.

### Storage Management & System Maintenance
- **Configurable Cleanup Engine:** Granular per-target checkboxes directly in the target list (Temporary files with age filter, Windows Update `SoftwareDistribution` cache, Windows Error Reporting and CBS logs, GPU shader cache, browser HTTP cache, DNS cache, Recycle Bin, DISM Component Store maintenance, and optional ResetBase) with automatic 60-second background cache rescanning.
- **CompactOS Integration:** Toggle Windows WOF system file compression (`compact.exe /CompactOS`) directly from Storage with on-demand UAC elevation.
- **Local Disk Analyzer & File Preview:** Use the small menu next to **Safe Cleanup Targets** and choose **Disk analyzer**. Scan the selected drive or folder, or type a name, path or wildcard (such as `*.zip`) and press Enter to scan and search. Scanned folders and completion percentage stream live into the table during scanning, results show their folders and can be revealed in the tree, and the analyzer provides logical/allocated sizes, file counts, parent shares, a largest-files view, Explorer integration, and CSV export. Windows asks for administrator permission when needed. Scans work on NTFS volumes as well as FAT32 flash drives, and several folders can be scanned at once. Selected items can be sent to the Recycle Bin from the results context menu (open in Explorer, properties, copy path, select all, delete); on removable and network drives, which have no Recycle Bin, the menu and the confirmation clearly say the deletion is permanent, and protected system locations cannot be deleted from there. Use the same menu to return to cleanup, with its own Temp filter, sorting and file preview.
- **System Restore Point & Rollback Protection:** Automated Windows System Restore Point creation (`Checkpoint-Computer`) before deep cleanup operations, confirmed by checking that a new restore point really exists, with one-click access to the Windows System Restore wizard (`rstrui.exe`).
- **Interactive Target Sorting:** Organize detected targets by Size (Descending / Ascending) or Alphabetical Name (A–Z), persisted across application sessions.

### Floating Telemetry HUD
- Low-overhead, semi-transparent overlay widget for on-screen monitoring during gaming sessions and compute workloads.

### Interface & Ergonomics
- Clean Dark and Light themes adhering to Swiss modernist and engineering design principles.
- Dynamic runtime localization (English and Russian) across all views via `LocalizationService`.
- Tab Vault system to hide, restore, and reorder navigation tabs.
- Bundled system fonts: Golos Text, Inter, JetBrains Mono, Manrope, Onest.
- Safe settings storage in `%APPDATA%\CoreSpectre\user_settings.json` with automatic legacy migration and portable mode (`portable.flag`).

### Architecture & Reliability
- **Modular Structure:** Decoupled UserControls (`OverviewView`, `PurgeView`, `StorageView`, `GamesView`, `TweaksView`, `SettingsView`) and dedicated system services.
- **Thread-Safe Rotating Logging:** Comprehensive diagnostics at `%LOCALAPPDATA%\CoreSpectre\logs\app.log` and `crash_log.txt` with automatic 1 MB rotation (`.old`).
- **Checksum-Verified `.csb` Backups & Diagnostics Export:** Save/load settings backups protected by a SHA-256 checksum that detects accidental corruption (the checksum is unkeyed, so it is not encryption and does not protect against deliberate tampering), with HKCU `.csb` double-click file association, and export system diagnostic reports.
- **Automated Unit Testing:** Dedicated xUnit test suite (`CoreSpectre.Tests`) validating size calculations, safety defaults, protected process guards, settings/backup integrity, game detection, launcher exclusions, tweak apply/revert/rollback logic, game automation, and UI resource loading.

---

## Memory Trimming & Honest Expectations

CoreSpectre uses the native Win32 `EmptyWorkingSet` API to trim memory working sets. This function requests Windows to move unreferenced pages from physical RAM into the standby pool or pagefile.

- **Realistic Effect:** Trimming working sets provides an immediate, observable reduction in reported RAM usage, which can be useful before launching demanding workloads or games.
- **No Magic Acceleration:** It does not magically accelerate Windows. As active applications demand their data, Windows will fault required pages back into physical RAM. During this transition, a brief increase in disk I/O may occur. CoreSpectre does not make unsubstantiated claims of "doubling PC speed".

---

## What the App Modifies in the System

CoreSpectre operates transparently and strictly modifies only documented system locations:

### 1. File System Cleanup Targets
- **User Space (Standard Rights):**
  - `%TEMP%` (Current user temporary directory, with optional age filter)
  - `%LOCALAPPDATA%\CrashDumps` (User crash dump files)
  - `%LOCALAPPDATA%\Microsoft\Windows\WER\ReportArchive` and `ReportQueue` (User error reports)
  - `%LOCALAPPDATA%\D3DSCache`, `%LOCALAPPDATA%\NVIDIA\{DXCache,GLCache}`, `LocalLow\NVIDIA\PerDriverVersion\DXCache`, `%LOCALAPPDATA%\AMD\{DxCache,GLCache}` (Optional GPU shader caches)
  - Chromium browser HTTP/JS caches (`Cache\Cache_Data` and `Code Cache`) for Chrome, Edge, Yandex Browser, and Brave (Optional)
  - `$Recycle.Bin` (Emptied via native Shell32 API across mounted volumes)
  - Items you explicitly select and delete in the **Disk Analyzer** (sent to the Recycle Bin; permanently deleted only on removable and network drives, with an explicit warning)
- **System Space (Requires Administrator Privileges):**
  - `%SystemRoot%\Temp` (Windows system temporary files)
  - `%SystemRoot%\SoftwareDistribution\Download` (Cached Windows update installation files)
  - `%SystemRoot%\SoftwareDistribution\DeliveryOptimization` (Peer-to-peer update distribution cache)
  - `%SystemRoot%\Logs\CBS` (Archived Component-Based Servicing logs; active `CBS.log` is strictly preserved)
  - `%ProgramData%\Microsoft\Windows\WER\ReportArchive` and `ReportQueue` (Machine-wide error report archives)
  - Windows Component Store: `dism.exe /Online /Cleanup-Image /StartComponentCleanup` to reclaim superseded WinSxS payloads. Note: CoreSpectre does not execute `/ResetBase` by default to preserve update rollback capabilities.

### 2. Windows Registry & Task Scheduler
- **Startup Manager:**
  - `HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run` and `StartupApproved\Run` (User autostart items and optional CoreSpectre `--minimized` entry).
  - `HKCU\Software\Classes\.csb` and `CoreSpectre.Backup` (Per-user `.csb` backup file association).
  - `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run`, `WOW6432Node\...\Run`, and `StartupApproved\Run` (Machine-wide autostart items; CoreSpectre asks for administrator permission through a UAC prompt for each change).
  - Non-Microsoft Logon/Boot Scheduled Tasks via Windows Task Scheduler (`schtasks.exe` / `ScheduledTasks`; changes ask for administrator permission through a UAC prompt when needed).

### 3. Process Execution Priorities
- **CPU Optimization:** Temporarily applies EcoQoS (`PROCESS_POWER_THROTTLING_EXECUTION_SPEED`), `MEMORY_PRIORITY_LOW`, and `BelowNormal` priority to select background utilities (`OneDrive`, `Dropbox`, `GoogleDriveSync`, `SearchIndexer`, `CompatTelRunner`, `mscorsvw`, `AdobeUpdateService`, `armsvc`, `EpicWebHelper`) and tracks original states for instant rollback.
- **Game Mode:** Elevates the execution priority of recognized active game processes to `High` to ensure consistent frame pacing, and restores original priorities on game exit.
- **Game automation (optional):** may switch the mouse acceleration and Sticky Keys tweaks (see section 4) for the duration of a game session and restores them afterwards.

### 4. Windows Tweaks (Current-User Registry Only)
The Tweaks tab and game automation write only these per-user (`HKEY_CURRENT_USER`) values; none of them needs administrator rights. The original values are backed up to `tweaks-backup.json` before the first change and restored on revert.
- `Software\Microsoft\GameBar`: `AutoGameModeEnabled`, `AllowAutoGameMode`
- `System\GameConfigStore`: `GameDVR_Enabled`; `Software\Microsoft\Windows\CurrentVersion\GameDVR`: `AppCaptureEnabled`
- `Control Panel\Mouse`: `MouseSpeed`, `MouseThreshold1`, `MouseThreshold2`
- `Control Panel\Accessibility\StickyKeys`: `Flags`
- `Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced`: `HideFileExt`, `Hidden`
- `Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo`: `Enabled`
- `Control Panel\Desktop`: `MenuShowDelay`
- `Software\Microsoft\Windows\CurrentVersion\Explorer\Serialize`: `StartupDelayInMSec`

The **Restart Explorer** button asks the Windows shell to exit cleanly and starts it again; it only touches the process that owns the taskbar.

### 5. Administrator Privileges (UAC)
The core application is fully operational under a standard, non-elevated user account for telemetry, working set trimming, user temp cleanup, and HKCU startup management. Deep system maintenance (`Windows\Temp`, `SoftwareDistribution`, `CBS` logs, DISM), Windows Standby List purging, CompactOS compression, and HKLM registry modifications request elevation on demand via UAC and execute through a hidden `--elevated-worker` process over an ACL-protected Named Pipe without closing the main window. Machine-wide startup entries and scheduled tasks in the Startup Manager are changed by a short-lived elevated `reg.exe` / `schtasks.exe` call, with one UAC prompt per action; declining the prompt changes nothing.
Optional standalone CLI maintenance is also available via [scripts/clean.bat](scripts/clean.bat) (bundled as `clean.bat` in `CoreSpectre-win-x64.zip`).

### 6. System Restore Points
Before executing deep cleanup routines, CoreSpectre can trigger a native Windows System Restore checkpoint via PowerShell (`Checkpoint-Computer -Description 'CoreSpectre Before Deep Cleanup' -RestorePointType 'MODIFY_SETTINGS'`). This allows users to revert system state via `rstrui.exe` at any time.

---

## Windows SmartScreen and Antivirus Notice

CoreSpectre is a free, open-source utility distributed without an expensive commercial Extended Validation (EV) Code Signing certificate. Because the binary interacts with Win32 process APIs, system cleanup paths, and registry autostart keys, Windows SmartScreen ("Windows protected your PC") or certain antivirus heuristics may display an alert upon first launch.

The entire source code is 100% open, auditable, and can be built directly from source using the instructions below.

---

## Installation

1. Navigate to the [Releases](https://github.com/mrebardo/core-spectre/releases) page.
2. Download the standalone executable `CoreSpectre.exe`.
3. Launch the application.

> **Note on executable size (~65 MB):**  
> The application is packaged as a Self-Contained Single-File binary. The complete .NET 10 runtime, native WPF dependencies, and typography assets are embedded directly into the executable. It runs out of the box on clean Windows 10/11 installations without requiring prior installation of the .NET SDK or Runtime packages.

---

## Building from Source

### Prerequisites
- Windows 10 / 11 (x64)
- [.NET 10.0 SDK](https://dotnet.microsoft.com/)

### Build Commands

```bash
# Clone the repository
git clone https://github.com/mrebardo/core-spectre.git
cd core-spectre

# Run unit test suite
dotnet test CoreSpectre.sln -c Release

# Build the solution in Release configuration
dotnet build CoreSpectre.sln -c Release

# Publish standalone single-file binary
dotnet publish CoreSpectre.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o ./publish
```

---

## License

Distributed under the [MIT License](LICENSE).

> **Disclaimer:** CoreSpectre interacts with Windows cleanup paths, system restore checkpoints, Win32 memory APIs, and startup registry keys. Although protected system directories and restore points are safeguarded by design, all system maintenance operations are performed at the user's own discretion and responsibility.
