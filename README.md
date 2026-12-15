<div align="center">

# ProfileMigrate

**Portable Windows 10 / 11 Profile Backup, Migration & Software Deployment Utility**

[![Latest Release](https://img.shields.io/github/v/release/HowToCode26/ProfileMigrate?style=flat-square&color=0078D4)](https://github.com/HowToCode26/ProfileMigrate/releases/latest)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg?style=flat-square)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10%20LTS%20(WPF)-512BD4?style=flat-square)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-0078D4?style=flat-square)](#)

**English** | [Русский](README.ru.md) • [Download Latest Release](https://github.com/HowToCode26/ProfileMigrate/releases/latest)

</div>

<p align="center">
  <img src="screenshot.png" alt="ProfileMigrate WPF Interface" width="900"/>
</p>

---

**ProfileMigrate** is a self-contained, single-file portable utility (**C# / WPF / .NET 10 LTS**) built for IT administrators migrating Windows 10/11 user profiles across local or Active Directory domain PCs — directly from a USB flash drive or network share.

## Key Features

| Tab | Capabilities |
| :--- | :--- |
| **1. Backup (Export)** | Adaptive C# copy engine with `\\?\` long-path & Unicode support, atomic `.pmtmp` writes, on-the-fly **SHA-256** checksums, **DriveGuard** USB disconnect pause/reconnect recovery, SMART disk health check, and HTML PC Passport (`report.html`). |
| **2. Restore (Import)** | **Dry-Run Preview**, global **Safe Mode** (keeps existing files/registry values) or **Update Mode** (archives replaced originals to `_PM_Replaced\`), cross-profile `.lnk` path rewriting via `IShellLinkW`, and two-phase collision-free **Desktop Icon Layout** positioning. |
| **3. Software (Quick Install)** | Automatic **Old vs. New PC** app comparison. Installs from offline `Installers\` folder (Authenticode check + MSI `1618` retry) → `winget` (`--scope machine` + auto MSIX alias registration) → direct official download. |
| **4. USB & Archive** | Verified backup offloading from USB to a server/HDD archive (full SHA-256 & byte-count check before optional source deletion) plus one-click integrity verification (`checksums.sha256`). |

## What Gets Migrated

- **User Folders & OneDrive:** Desktop, Documents, Downloads, Pictures, Videos, Music, local OneDrive, Public Desktop (non-`.lnk` files), and custom folders — resolved via `User Shell Folders` (supports Domain Folder Redirection & OneDrive KFM), skipping cloud-only placeholders and Office lock files (`~$*`).
- **8 Web Browsers:** Google Chrome, Microsoft Edge, Mozilla Firefox, Opera, Opera GX, Brave, Vivaldi, and Yandex Browser — with safe Chromium `Local State` merging that preserves target-PC `os_crypt` keys and exports readable HTML bookmark backups.
- **Office & Outlook:** Outlook `.pst` archives, signatures, `RoamCache`, Word/Office templates, `.acl`, and `.officeUI` customizations (with graceful per-user app closing before copy).
- **Desktop, UI & System Settings:** Live Desktop icon coordinates (evacuating colliding domain/`Public Desktop` shortcuts before placement), Taskbar pins, wallpaper, theme & Explorer/Mouse/Accessibility settings, Sticky Notes, Favorites, per-user Fonts, Keyboard Layouts (including `Substitutes`), Mapped Network Drives, Network/Default Printers, and opt-in Wi-Fi profiles.
- **Security & Auto-Update:** Optional **AES-256-GCM** chunked encryption (`AppData_Bundle.zip.enc`), BitLocker destination warning, safe offline `NTUSER.DAT` hive mounting/unloading, and built-in **GitHub Releases** auto-update with mandatory `.sha256` verification.

## Quick Start

1. Download **`ProfileMigrate.exe`** from [Releases](https://github.com/HowToCode26/ProfileMigrate/releases/latest) and copy it to an **exFAT** or **NTFS** USB drive.
2. Run **`ProfileMigrate.exe`** as Administrator (from USB, ShadowRun runs a local copy automatically so the drive stays unlocked).
3. On the old PC, open **1. Backup (Export)** and create a verified backup.
4. On the new PC (after signing into the target user once), open **2. Restore (Import)**, optionally run **Dry-Run**, and click **Start Restore**.
5. Open **3. Software (Quick Install)** to install any missing applications detected from the old PC.

## Command-Line Interface (CLI)

Because `ProfileMigrate.exe` is a WPF executable (`WinExe`), invoke it via `start /wait` in `cmd` or `Start-Process -Wait -PassThru` in PowerShell to receive exit codes:

```powershell
# Backup a user profile
Start-Process -Wait -PassThru .\ProfileMigrate.exe -ArgumentList '/backup /profile:User1 /dest:E:\Backups /closeapps /passfile:C:\temp\pass.txt'

# Dry-run or full restore
Start-Process -Wait -PassThru .\ProfileMigrate.exe -ArgumentList '/restore /src:E:\Backups\2026-12-10_PC_User1 /profile:User2 /dryrun /passfile:C:\temp\pass.txt'
Start-Process -Wait -PassThru .\ProfileMigrate.exe -ArgumentList '/restore /src:E:\Backups\2026-12-10_PC_User1 /profile:User2 /overwrite /closeapps /passfile:C:\temp\pass.txt'

# Verify SHA-256 integrity of a backup
Start-Process -Wait -PassThru .\ProfileMigrate.exe -ArgumentList '/verify /src:E:\Backups\2026-12-10_PC_User1'
```

| Flag | Description |
| :--- | :--- |
| `/backup`, `/restore`, `/verify` | Operation mode |
| `/profile:<name>` | Source or target Windows profile folder name |
| `/dest:<path>` / `/src:<path>` | Destination folder (`/backup`) or backup folder (`/restore`, `/verify`) |
| `/dryrun` | Preview restore actions without modifying files or registry |
| `/overwrite` | Use Update mode (`OverwriteOlder` + `_PM_Replaced` backup) instead of Safe Mode |
| `/forcebrowsers` | Force-replace existing target browser files |
| `/wifi` | Include Wi-Fi profiles in backup |
| `/closeapps` | Gracefully close browsers & Office for the target user before transfer |
| `/passfile:<file>` | Read AES-256-GCM passphrase from a text file |
| `/eco` / `/fast` | Override Auto performance mode (`Eco` for HDD, `Fast` for SSD) |

**Exit Codes:** `0` = Completed, `1` = Completed with Warnings, `2` = Failed, `3` = Cancelled, `4` = Invalid Arguments.

## Build from Source

1. Install **.NET 10 SDK**:
   ```powershell
   winget install -e --id Microsoft.DotNet.SDK.10
   ```
2. Run **`build.bat`** — runs all **xUnit** tests, builds `Dist\ProfileMigrate.exe`, and generates `Dist\ProfileMigrate.exe.sha256`.

## Disclaimer

This utility modifies user profile files and Windows Registry hives during restore. Always test with **Dry-Run** first and verify your backups with **SHA-256** before wiping source machines. Provided "as is" without warranty of any kind.

## License

Licensed under the **MIT License** — see [LICENSE](LICENSE).
