# ProfileMigrate v1.0.0

Portable single-file Windows 10/11 utility (**C# / WPF / .NET 10 LTS**) for reliable user profile backup, migration, integrity verification, silent software deployment, and verified USB-to-archive offloading.

## Highlights

- **Built-in Adaptive C# File Engine:**
  - Read-only source access, atomic `.pmtmp` writes, extended long-path support (`\\?\`), and Unicode safety (Latvian diacritics, Cyrillic, etc.).
  - Smooth progress bar with **Elapsed**, **ETA**, **MB/s**, bytes/files counters, and Windows Taskbar progress indicator.
  - **Performance Modes (`Auto` / `Eco (HDD)` / `Fast (SSD)`):** sequential single-stream 1 MB buffers for large files, bounded low-priority workers for small files, reusable `ArrayPool<byte>` buffers, and `PublishReadyToRun` startup optimization.
  - On-the-fly **SHA-256 checksums** (`checksums.sha256`) + **Verify** button and mandatory verification before deleting USB backups during archive offload.
- **Data Safety & Security:**
  - **Safe Mode** applies globally (user folders, browsers, Office, Quick Access, Extras). Any overwritten file in Update mode is first archived to `<TargetProfile>\_PM_Replaced\`.
  - Optional **AES-256-GCM encryption** (`AppData_Bundle.zip.enc`) for browsers, Office settings, and Wi-Fi keys.
  - Wi-Fi export is opt-in; displays a warning when the destination drive is not BitLocker-protected.
  - Strict manifest/metadata path validation and self-backup recursion protection.
  - Graceful per-user app closing (`CloseMainWindow` + 10s wait) before copying Outlook `.pst` or browser databases.
- **Full Windows 10/11 Profile Migration:**
  - Resolves real paths via `User Shell Folders` (supports Domain Folder Redirection & OneDrive Known Folder Move) and skips Win11 cloud-only placeholders (`Offline | Unpinned | RecallOnDataAccess | RecallOnOpen`).
  - 8 browsers (**Chrome, Edge, Firefox, Opera, Opera GX, Brave, Vivaldi, Yandex**) + Chromium `First Run` marker.
  - Outlook signatures/RoamCache/`.pst`, Office templates/`.officeUI`, Quick Access, **Sticky Notes, Favorites, Per-User Fonts**, Desktop Wallpaper (written to target hive).
  - Keyboard layouts **with `Substitutes`** (crucial for Latvian Standard/Apostrophe layouts), target-hive Mapped Network Drives, per-machine Network Printers (`/ga`) + Default Printer (`LegacyDefaultPrinterMode=1`), and safe `NTUSER.DAT` mounting/unloading with retry.
  - **Dry-Run Restore Preview**, `report.html`, `restore_report.html`, `issues.txt`, and persistent session logs in `Logs\` (auto-pruned after 60 days).
- **Quick Software Installer & Old-vs-New Comparison:**
  - **Google Chrome, Adobe Acrobat Reader (64-bit), 7-Zip, Zoom Workplace, GIMP, eParakstītājs 3.0, eID Latvia Middleware**.
  - Prioritizes `Installers\` (with separate `MsiArgs`/`ExeArgs`, 20-min timeout, MSI `1618` retry) → `winget` (`--scope machine`) → official web download.
  - Automatically compares Old PC apps against This PC when loading a backup and pre-selects missing software.
- **CLI Mode & Verified Auto-Update:**
  - Supports `/backup`, `/restore` (with `/dryrun`), and `/verify` with exit codes `0..4`.
  - GitHub Releases auto-update with `.sha256` verification and automated `.github/workflows/release.yml` running unit tests before publishing.

## Build Locally

1. Install **.NET 10 SDK**:
   ```powershell
   winget install -e --id Microsoft.DotNet.SDK.10
   ```
2. Double-click **`build.bat`** (runs xUnit tests first, then builds `Dist\ProfileMigrate.exe` and `Dist\ProfileMigrate.exe.sha256`).
3. Copy **`Dist\ProfileMigrate.exe`** to your 64 GB USB drive (formatted as **exFAT** or **NTFS**).
