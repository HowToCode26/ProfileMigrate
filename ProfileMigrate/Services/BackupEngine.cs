using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ProfileMigrate.Models;
using IOPath = System.IO.Path;

namespace ProfileMigrate.Services;

public static class BackupEngine
{
    private const string SanitizedLocalStateFile = "_pm_local_state.json";

    private static readonly string[] ChromiumFilesToCopy =
    {
        "Bookmarks", "Bookmarks.bak", "Favicons"
    };

    private static readonly string[] FirefoxExcludedDirs =
    {
        "cache2", "startupCache", "jumpListCache", "thumbnails", "minidumps", "crashes", "shader-cache"
    };

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SystemParametersInfo(int uAction, int uParam, string lpvParam, int fuWinIni);

    // ================= EXPORT (BACKUP) =================
    private static bool IsRemovableDrivePath(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return false;
            string? r = IOPath.GetPathRoot(path);
            if (!string.IsNullOrEmpty(r))
            {
                var di = new DriveInfo(r);
                return di.IsReady && di.DriveType == DriveType.Removable;
            }
        }
        catch { }
        return false;
    }

    public static async Task<JobResult> RunBackupAsync(
        BackupOptions opts,
        AppLog log,
        IProgress<TransferProgress>? progress,
        CancellationToken ct)
    {
        var swTotal = Stopwatch.StartNew();
        var result = new JobResult();

        ValidateBackupDestination(opts);

        string safeNote = PathSecurity.SanitizeFileName(opts.Note);
        string folderName = $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_{PathSecurity.SanitizeFileName(Environment.MachineName)}_{PathSecurity.SanitizeFileName(opts.SourceProfile.UserName)}";
        if (!string.IsNullOrWhiteSpace(safeNote))
            folderName += "_" + safeNote;

        string backupDir = IOPath.Combine(opts.DestinationRoot, folderName);
        result.OutputPath = backupDir;

        LogJobHeader(log, "Backup", opts.SourceProfile, opts.DestinationRoot,
            $"Perf={opts.PerformanceMode}, Wifi={opts.IncludeWifiProfiles}, EncryptBundle={!string.IsNullOrEmpty(opts.BundlePassphrase)}, SkipCloudOneDrive={opts.SkipCloudOnlyOneDrive}");

        // Always perform a fresh scan at Backup start so files saved after 'Calculate Size' are never silently missed
        var plan = await Task.Run(() => ProfileScannerService.BuildBackupScanPlan(opts, log, ct), ct).ConfigureAwait(false);

        CheckDestinationDriveCompatibility(opts.DestinationRoot, plan.TotalBytes, plan.MaxSingleFileBytes, log);

        Directory.CreateDirectory(backupDir);

        string markerName = $".pm_active_{Guid.NewGuid():N}";
        try { File.WriteAllText(IOPath.Combine(backupDir, markerName), "active"); } catch { }

        var guard = new DriveDisconnectGuard(backupDir, opts.OnDriveDisconnected, markerName);

        var manifest = new BackupManifest
        {
            Version = UpdateService.CurrentVersion,
            CreatedAt = DateTime.Now,
            SourceMachineName = Environment.MachineName,
            SourceUserName = opts.SourceProfile.UserName,
            SourceProfilePath = opts.SourceProfile.ProfilePath,
            Note = opts.Note
        };

        var allChecksums = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string profileRoot = opts.SourceProfile.ProfilePath;
        string filesRoot = IOPath.Combine(backupDir, "Files");
        string localStageParent = IOPath.Combine(IOPath.GetTempPath(), "PM_Stage_" + Guid.NewGuid().ToString("N")[..10]);
        string stagingDir = IOPath.Combine(localStageParent, "data");
        Directory.CreateDirectory(stagingDir);
        using var hiveSession = RegistryProfileHelper.BeginHiveSession(opts.SourceProfile, writable: false, log);

        bool destIsUsb = IsRemovableDrivePath(backupDir);
        var tracker = new ProgressTracker(plan.TotalBytes, plan.TotalFiles, progress, log, checkSlowUsb: destIsUsb);

        void SyncRemappedRoots()
        {
            if (!string.Equals(backupDir, guard.CurrentRoot, StringComparison.OrdinalIgnoreCase))
            {
                backupDir = guard.CurrentRoot;
                filesRoot = IOPath.Combine(backupDir, "Files");
                result.OutputPath = backupDir;
            }
        }

        try
        {
            if (plan.SkippedCloudOnlyCount > 0)
                log.Info("Backup", FormattableString.Invariant($"Skipped {plan.SkippedCloudOnlyCount:N0} OneDrive cloud-only placeholder file(s)."));

            // Step 1: Standard user folders
            string[] standardOrder = { "Desktop", "Documents", "Downloads", "Pictures", "Videos", "Music" };
            bool[] standardFlags =
            {
                opts.IncludeDesktop, opts.IncludeDocuments, opts.IncludeDownloads,
                opts.IncludePictures, opts.IncludeVideos, opts.IncludeMusic
            };

            for (int i = 0; i < standardOrder.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                SyncRemappedRoots();
                string cat = standardOrder[i];
                if (!standardFlags[i])
                {
                    result.Steps.Add(new StepResult { Name = $"Folder: {cat}", Outcome = StepOutcome.Skipped, Detail = "Disabled by user" });
                    continue;
                }

                var entries = plan.FilesByCategory.TryGetValue(cat, out var list) ? list : new List<PlannedFileEntry>();
                if (entries.Count == 0)
                {
                    result.Steps.Add(new StepResult { Name = $"Folder: {cat}", Outcome = StepOutcome.Skipped, Detail = "Folder missing or empty" });
                    continue;
                }

                var stepSw = Stopwatch.StartNew();
                tracker.SetStage($"Copying {cat}...");
                log.Info("Backup", FormattableString.Invariant($"Copying {cat} ({entries.Count:N0} files, {HeavyFileInfo.FormatSize(entries.Sum(e => e.SizeBytes))})..."));

                var copyList = entries.Select(e => (
                    e.SourcePath,
                    IOPath.Combine(filesRoot, cat, e.RelativePath),
                    IOPath.Combine("Files", cat, e.RelativePath),
                    e.SizeBytes)).ToList();

                var stats = await FileCopyEngine.CopyFileListAsync(
                    copyList, opts.PerformanceMode, ConflictPolicy.OverwriteOlder,
                    replacedBackupRoot: null, computeChecksums: true, dryRun: false,
                    stageName: cat, tracker, log, ct, guard).ConfigureAwait(false);

                SyncRemappedRoots();
                MergeStats(result, stats, allChecksums, $"Folder: {cat}", stepSw.Elapsed, log, "Backup");
                manifest.BackedUpStandardFolders.Add(cat);
            }

            // Step 1b: Public Desktop (user documents/files only — skips .lnk app shortcuts automatically)
            if (opts.IncludePublicDesktop)
            {
                ct.ThrowIfCancellationRequested();
                SyncRemappedRoots();
                var pubEntries = plan.FilesByCategory.TryGetValue("PublicDesktop", out var pList) ? pList : new List<PlannedFileEntry>();
                if (pubEntries.Count > 0)
                {
                    var stepSw = Stopwatch.StartNew();
                    tracker.SetStage("Backing up Public Desktop files (skipping .lnk)...");
                    log.Info("Backup", FormattableString.Invariant($"Copying Public Desktop ({pubEntries.Count:N0} non-.lnk files)..."));

                    var pubItems = pubEntries.Select(e => (
                        e.SourcePath,
                        IOPath.Combine(filesRoot, "PublicDesktop", e.RelativePath),
                        IOPath.Combine("Files", "PublicDesktop", e.RelativePath),
                        e.SizeBytes)).ToList();

                    var pubStats = await FileCopyEngine.CopyFileListAsync(
                        pubItems, opts.PerformanceMode, ConflictPolicy.OverwriteOlder,
                        replacedBackupRoot: null, computeChecksums: true, dryRun: false,
                        stageName: "PublicDesktop", tracker, log, ct, guard).ConfigureAwait(false);
                    SyncRemappedRoots();
                    manifest.HasPublicDesktop = pubStats.FilesCopied > 0;
                    MergeStats(result, pubStats, allChecksums, "Public Desktop (non-.lnk)", stepSw.Elapsed, log, "Backup", skipIfZero: true);
                }
                else
                {
                    result.Steps.Add(new StepResult { Name = "Public Desktop (non-.lnk)", Outcome = StepOutcome.Skipped, Detail = "No non-.lnk user files on Public Desktop" });
                }
            }

            // Step 2: OneDrive Local
            if (opts.IncludeOneDriveLocal && !string.IsNullOrEmpty(opts.SourceProfile.OneDrivePath))
            {
                SyncRemappedRoots();
                var entries = plan.FilesByCategory.TryGetValue("OneDrive_Local", out var list) ? list : new List<PlannedFileEntry>();
                if (entries.Count > 0)
                {
                    var stepSw = Stopwatch.StartNew();
                    tracker.SetStage("Copying OneDrive local files...");
                    log.Info("Backup", FormattableString.Invariant($"Copying local OneDrive files ({entries.Count:N0} files)..."));

                    var copyList = entries.Select(e => (
                        e.SourcePath,
                        IOPath.Combine(filesRoot, "OneDrive_Local", e.RelativePath),
                        IOPath.Combine("Files", "OneDrive_Local", e.RelativePath),
                        e.SizeBytes)).ToList();

                    var stats = await FileCopyEngine.CopyFileListAsync(
                        copyList, opts.PerformanceMode, ConflictPolicy.OverwriteOlder,
                        null, computeChecksums: true, dryRun: false,
                        "OneDrive_Local", tracker, log, ct, guard).ConfigureAwait(false);

                    SyncRemappedRoots();
                    MergeStats(result, stats, allChecksums, "OneDrive Local", stepSw.Elapsed, log, "Backup");
                    manifest.HasOneDriveLocal = true;
                }
                else
                {
                    result.Steps.Add(new StepResult { Name = "OneDrive Local", Outcome = StepOutcome.Skipped, Detail = "No additional local files (or already included via Desktop/Documents)" });
                }
            }

            // Step 3: Custom folders
            int customIdx = 1;
            foreach (var customPath in opts.CustomFolders)
            {
                ct.ThrowIfCancellationRequested();
                SyncRemappedRoots();
                string catKey = $"Custom_{customIdx:00}";
                string folderLeaf = PathSecurity.SanitizeFileName(IOPath.GetFileName(customPath.TrimEnd('\\')));
                if (string.IsNullOrWhiteSpace(folderLeaf)) folderLeaf = $"Folder_{customIdx:00}";
                string archiveName = $"{customIdx:00}_{folderLeaf}";

                var entries = plan.FilesByCategory.TryGetValue(catKey, out var list) ? list : new List<PlannedFileEntry>();
                if (entries.Count == 0)
                {
                    result.Steps.Add(new StepResult { Name = $"Custom: {customPath}", Outcome = StepOutcome.Skipped, Detail = "Empty or inaccessible" });
                    customIdx++;
                    continue;
                }

                var stepSw = Stopwatch.StartNew();
                tracker.SetStage($"Copying custom folder {folderLeaf}...");
                log.Info("Backup", FormattableString.Invariant($"Copying custom folder '{customPath}' ({entries.Count:N0} files)..."));

                var copyList = entries.Select(e => (
                    e.SourcePath,
                    IOPath.Combine(filesRoot, "Custom", archiveName, e.RelativePath),
                    IOPath.Combine("Files", "Custom", archiveName, e.RelativePath),
                    e.SizeBytes)).ToList();

                var stats = await FileCopyEngine.CopyFileListAsync(
                    copyList, opts.PerformanceMode, ConflictPolicy.OverwriteOlder,
                    null, computeChecksums: true, dryRun: false,
                    $"Custom:{folderLeaf}", tracker, log, ct, guard).ConfigureAwait(false);

                SyncRemappedRoots();
                MergeStats(result, stats, allChecksums, $"Custom: {folderLeaf}", stepSw.Elapsed, log, "Backup");
                manifest.BackedUpCustomFolders.Add(new CustomFolderEntry
                {
                    ArchiveFolderName = archiveName,
                    OriginalPath = customPath
                });
                customIdx++;
            }

            // Step 4: Outlook PSTs
            if (opts.IncludeOutlookPst)
            {
                SyncRemappedRoots();
                var pstEntries = plan.FilesByCategory.TryGetValue("Office_PST", out var list) ? list : new List<PlannedFileEntry>();
                if (pstEntries.Count > 0)
                {
                    var stepSw = Stopwatch.StartNew();
                    tracker.SetStage("Copying Outlook .pst archives...");
                    log.Info("Backup", $"Copying {pstEntries.Count} Outlook .pst archive(s)...");

                    var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var copyList = new List<(string, string, string, long)>();
                    foreach (var e in pstEntries)
                    {
                        string fname = e.RelativePath;
                        int dup = 2;
                        while (!usedNames.Add(fname))
                            fname = $"{IOPath.GetFileNameWithoutExtension(e.RelativePath)}_{dup++}.pst";

                        copyList.Add((
                            e.SourcePath,
                            IOPath.Combine(backupDir, "Office_PST", fname),
                            IOPath.Combine("Office_PST", fname),
                            e.SizeBytes));
                    }

                    var stats = await FileCopyEngine.CopyFileListAsync(
                        copyList, opts.PerformanceMode, ConflictPolicy.OverwriteOlder,
                        null, computeChecksums: true, dryRun: false,
                        "Outlook_PST", tracker, log, ct, guard).ConfigureAwait(false);

                    SyncRemappedRoots();
                    MergeStats(result, stats, allChecksums, "Outlook PST", stepSw.Elapsed, log, "Backup");
                    manifest.HasOutlookPst = stats.FilesCopied > 0;
                }
                else
                {
                    result.Steps.Add(new StepResult { Name = "Outlook PST", Outcome = StepOutcome.Skipped, Detail = "No .pst files found" });
                }
            }

            // Step 5: Browsers into staging
            foreach (var browser in opts.SelectedBrowsers.Where(b => b.IsSelected))
            {
                ct.ThrowIfCancellationRequested();
                SyncRemappedRoots();
                var stepSw = Stopwatch.StartNew();
                tracker.SetStage($"Collecting {browser.Name}...");
                log.Info("Backup", $"Collecting browser data: {browser.Name}...");

                string destBrowserDir = IOPath.Combine(stagingDir, "Browsers", browser.Id);
                var bStats = await BackupBrowserAsync(browser, destBrowserDir, opts.PerformanceMode, log, ct, guard).ConfigureAwait(false);
                SyncRemappedRoots();
                if (bStats.FilesCopied > 0)
                {
                    manifest.BackedUpBrowsers.Add(new BrowserBackupEntry
                    {
                        Id = browser.Id,
                        Name = browser.Name,
                        RelativeProfilePath = browser.RelativeProfilePath,
                        IsChromium = browser.IsChromium
                    });
                }
                MergeStats(result, bStats, checksumsTarget: null, $"Browser: {browser.Name}", stepSw.Elapsed, log, "Backup");
            }

            // Step 5b: Emergency universal bookmarks.html export for Chromium browsers
            if (opts.SelectedBrowsers.Any(b => b.IsSelected && b.IsChromium))
            {
                ct.ThrowIfCancellationRequested();
                SyncRemappedRoots();
                int htmlCount = BrowserBackupExtrasService.ExportChromiumBookmarksHtml(
                    opts.SelectedBrowsers,
                    IOPath.Combine(backupDir, "Bookmarks_HTML"),
                    log);
                if (htmlCount > 0)
                {
                    manifest.HasBookmarksHtml = true;
                    log.Info("Backup", $"Exported {htmlCount} universal Bookmarks HTML backup file(s) to Bookmarks_HTML\\.");
                    result.Steps.Add(new StepResult { Name = "Browser Bookmarks HTML Export", Outcome = StepOutcome.Ok, FilesCopied = htmlCount, Detail = $"{htmlCount} HTML file(s) in Bookmarks_HTML\\" });
                }
            }

            // Step 6: Office Settings
            if (opts.IncludeOfficeSettings)
            {
                ct.ThrowIfCancellationRequested();
                SyncRemappedRoots();
                var stepSw = Stopwatch.StartNew();
                tracker.SetStage("Collecting Office & Outlook settings...");
                var oStats = new CopyStats();

                await CopySmallTreeToStagingAsync(IOPath.Combine(profileRoot, @"AppData\Roaming\Microsoft\Signatures"), IOPath.Combine(stagingDir, "Office", "Signatures"), "Office_Signatures", oStats, log, ct, null, guard).ConfigureAwait(false);
                await CopySmallTreeToStagingAsync(IOPath.Combine(profileRoot, @"AppData\Roaming\Microsoft\Templates"), IOPath.Combine(stagingDir, "Office", "Templates"), "Office_Templates", oStats, log, ct, null, guard).ConfigureAwait(false);
                await CopySmallTreeToStagingAsync(IOPath.Combine(profileRoot, @"AppData\Local\Microsoft\Outlook\RoamCache"), IOPath.Combine(stagingDir, "Office", "RoamCache"), "Outlook_RoamCache", oStats, log, ct, null, guard).ConfigureAwait(false);

                await CopySmallTreeToStagingAsync(IOPath.Combine(profileRoot, @"AppData\Roaming\Microsoft\UProof"), IOPath.Combine(stagingDir, "Office", "UProof"), "Office_Dictionaries", oStats, log, ct, null, guard).ConfigureAwait(false);
                string roamingOfficeSrc = IOPath.Combine(profileRoot, @"AppData\Roaming\Microsoft\Office");
                if (Directory.Exists(roamingOfficeSrc))
                {
                    foreach (var f in Directory.EnumerateFiles(roamingOfficeSrc, "*.acl"))
                    {
                        await FileCopyEngine.CopySingleFileAsync(
                            f, IOPath.Combine(stagingDir, "Office", "AutoCorrect", IOPath.GetFileName(f)),
                            "", 65536, ConflictPolicy.OverwriteOlder, null, false, false,
                            "OfficeAutoCorrect", oStats, null, log, ct, guard).ConfigureAwait(false);
                    }
                }

                string officeUiSrc = IOPath.Combine(profileRoot, @"AppData\Local\Microsoft\Office");
                if (Directory.Exists(officeUiSrc))
                {
                    foreach (var f in Directory.EnumerateFiles(officeUiSrc, "*.officeUI"))
                    {
                        await FileCopyEngine.CopySingleFileAsync(
                            f, IOPath.Combine(stagingDir, "Office", "OfficeUI", IOPath.GetFileName(f)),
                            "", 65536, ConflictPolicy.OverwriteOlder, null, false, false,
                            "OfficeUI", oStats, null, log, ct, guard).ConfigureAwait(false);
                    }
                }

                SyncRemappedRoots();
                manifest.HasOfficeSettings = oStats.FilesCopied > 0;
                MergeStats(result, oStats, null, "Office & Outlook Settings", stepSw.Elapsed, log, "Backup", skipIfZero: true);
            }

            // Step 7: Quick Access
            if (opts.IncludeQuickAccess)
            {
                SyncRemappedRoots();
                string qaFile = IOPath.Combine(profileRoot, @"AppData\Roaming\Microsoft\Windows\Recent\AutomaticDestinations\f01b4d95cf55d32a.automaticDestinations-ms");
                if (File.Exists(qaFile))
                {
                    var qaStats = new CopyStats();
                    await FileCopyEngine.CopySingleFileAsync(
                        qaFile, IOPath.Combine(stagingDir, "System", "QuickAccess", IOPath.GetFileName(qaFile)),
                        "", 65536, ConflictPolicy.OverwriteOlder, null, false, false,
                        "QuickAccess", qaStats, null, log, ct, guard).ConfigureAwait(false);
                    SyncRemappedRoots();
                    manifest.HasQuickAccess = qaStats.FilesCopied > 0;
                    MergeStats(result, qaStats, null, "Quick Access Pins", TimeSpan.Zero, log, "Backup");
                }
                else
                {
                    result.Steps.Add(new StepResult { Name = "Quick Access Pins", Outcome = StepOutcome.Skipped, Detail = "No pinned destinations file found" });
                }
            }

            // Step 8: Extras (Sticky Notes, Favorites, Per-User Fonts)
            if (opts.IncludeExtras)
            {
                ct.ThrowIfCancellationRequested();
                SyncRemappedRoots();
                var stepSw = Stopwatch.StartNew();
                tracker.SetStage("Collecting Sticky Notes, Favorites & Fonts...");
                var exStats = new CopyStats();

                string stickyDir = IOPath.Combine(profileRoot, @"AppData\Local\Packages\Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe\LocalState");
                if (Directory.Exists(stickyDir))
                {
                    foreach (var sn in new[] { "plum.sqlite", "plum.sqlite-wal", "plum.sqlite-shm" })
                    {
                        string srcSn = IOPath.Combine(stickyDir, sn);
                        if (File.Exists(srcSn))
                        {
                            await FileCopyEngine.CopySingleFileAsync(
                                srcSn, IOPath.Combine(stagingDir, "Extras", "StickyNotes", sn),
                                "", 65536, ConflictPolicy.OverwriteOlder, null, false, false,
                                "StickyNotes", exStats, null, log, ct, guard).ConfigureAwait(false);
                        }
                    }
                }

                await CopySmallTreeToStagingAsync(IOPath.Combine(profileRoot, "Favorites"), IOPath.Combine(stagingDir, "Extras", "Favorites"), "Favorites", exStats, log, ct, null, guard).ConfigureAwait(false);
                await CopySmallTreeToStagingAsync(IOPath.Combine(profileRoot, @"AppData\Local\Microsoft\Windows\Fonts"), IOPath.Combine(stagingDir, "Extras", "UserFonts"), "UserFonts", exStats, log, ct, null, guard).ConfigureAwait(false);

                SyncRemappedRoots();
                manifest.HasExtras = exStats.FilesCopied > 0;
                MergeStats(result, exStats, null, "Sticky Notes, Favorites & Fonts", stepSw.Elapsed, log, "Backup", skipIfZero: true);
            }

            // Step 9: Wallpaper
            if (opts.IncludeWallpaper)
            {
                SyncRemappedRoots();
                string wp = IOPath.Combine(profileRoot, @"AppData\Roaming\Microsoft\Windows\Themes\TranscodedWallpaper");
                if (File.Exists(wp))
                {
                    var wpStats = new CopyStats();
                    await FileCopyEngine.CopySingleFileAsync(
                        wp, IOPath.Combine(stagingDir, "System", "Wallpaper", "Wallpaper.jpg"),
                        "", 65536, ConflictPolicy.OverwriteOlder, null, false, false,
                        "Wallpaper", wpStats, null, log, ct, guard).ConfigureAwait(false);
                    SyncRemappedRoots();
                    manifest.HasWallpaper = wpStats.FilesCopied > 0;
                    MergeStats(result, wpStats, null, "Desktop Wallpaper", TimeSpan.Zero, log, "Backup");
                }
                else
                {
                    result.Steps.Add(new StepResult { Name = "Desktop Wallpaper", Outcome = StepOutcome.Skipped, Detail = "TranscodedWallpaper not found" });
                }
            }

            // Step 9b: Desktop Icon Layout, Taskbar Pinned Shortcuts & Windows UI Preferences
            if (opts.IncludeDesktopLayout)
            {
                ct.ThrowIfCancellationRequested();
                SyncRemappedRoots();
                var stepSw = Stopwatch.StartNew();
                tracker.SetStage("Capturing desktop icon layout, Taskbar & UI preferences...");
                log.Info("Backup", "Capturing desktop icon layout, Taskbar pins & Windows UI preferences...");

                var uiStats = new CopyStats();
                string taskbarSrc = IOPath.Combine(profileRoot, @"AppData\Roaming\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
                await CopySmallTreeToStagingAsync(
                    taskbarSrc,
                    IOPath.Combine(stagingDir, "System", "Taskbar", "Pinned"),
                    "TaskbarPinned", uiStats, log, ct, null, guard).ConfigureAwait(false);

                var (deskLayout, uiPrefs) = DesktopLayoutService.CaptureProfileWorkspace(opts.SourceProfile, log);
                string layoutDir = IOPath.Combine(stagingDir, "System", "DesktopLayout");
                Directory.CreateDirectory(layoutDir);

                File.WriteAllText(
                    IOPath.Combine(layoutDir, "desktop_layout.json"),
                    JsonSerializer.Serialize(deskLayout, SettingsService.JsonOptions),
                    new UTF8Encoding(false));
                File.WriteAllText(
                    IOPath.Combine(layoutDir, "ui_prefs.json"),
                    JsonSerializer.Serialize(uiPrefs, SettingsService.JsonOptions),
                    new UTF8Encoding(false));

                manifest.HasDesktopLayout = true;
                string layoutDetail = $"{deskLayout.Icons.Count} desktop icon(s), {uiStats.FilesCopied} taskbar pin(s), {deskLayout.DesktopBagsValues.Count} bag val(s)";
                log.Info("Backup", $"Step 'Desktop Layout, Taskbar & UI' -> Ok | {layoutDetail}");
                result.TotalFilesCopied += uiStats.FilesCopied;
                result.TotalBytesCopied += uiStats.BytesCopied;
                result.Steps.Add(new StepResult
                {
                    Name = "Desktop Layout, Taskbar & UI",
                    Outcome = uiStats.FilesFailed > 0 ? StepOutcome.Warning : StepOutcome.Ok,
                    FilesCopied = uiStats.FilesCopied,
                    FilesFailed = uiStats.FilesFailed,
                    BytesProcessed = uiStats.BytesCopied,
                    Duration = stepSw.Elapsed,
                    Detail = layoutDetail
                });
            }

            // Step 10: Wi-Fi Profiles
            if (opts.IncludeWifiProfiles)
            {
                ct.ThrowIfCancellationRequested();
                SyncRemappedRoots();
                tracker.SetStage("Exporting Wi-Fi profiles...");
                string wifiDest = IOPath.Combine(stagingDir, "System", "WiFi_Profiles");
                Directory.CreateDirectory(wifiDest);
                var (wCode, _, _) = await ProcessHelper.RunProcessAsync(
                    "netsh.exe", $"wlan export profile folder=\"{wifiDest}\" key=clear",
                    log, "WiFi", ct, outputEncoding: ProcessHelper.OemEncoding,
                    timeout: TimeSpan.FromSeconds(30), logCommand: true, logOutputAsDebug: false).ConfigureAwait(false);

                int wifiCount = Directory.GetFiles(wifiDest, "*.xml").Length;
                manifest.HasWifiProfiles = wifiCount > 0;
                log.Info("Backup", $"Wi-Fi Profiles -> Exported {wifiCount} profile(s) (netsh exit {wCode}).");
                result.Steps.Add(new StepResult
                {
                    Name = "Wi-Fi Profiles",
                    Outcome = wCode == 0 ? (wifiCount > 0 ? StepOutcome.Ok : StepOutcome.Skipped) : StepOutcome.Warning,
                    FilesCopied = wifiCount,
                    Detail = wifiCount > 0 ? $"Exported {wifiCount} profile(s)" : $"No profiles exported (exit {wCode})"
                });
            }
            else
            {
                result.Steps.Add(new StepResult { Name = "Wi-Fi Profiles", Outcome = StepOutcome.Skipped, Detail = "Disabled (opt-in)" });
            }

            // Step 11: System Metadata & HTML Passport
            ProfileSystemMeta? meta = null;
            if (opts.IncludeSystemMetaAndReport)
            {
                ct.ThrowIfCancellationRequested();
                SyncRemappedRoots();
                tracker.SetStage("Collecting PC metadata...");
                meta = RegistryProfileHelper.CollectSystemMeta(opts.SourceProfile, log);
                meta.Passport = await SystemPassportService.CollectPassportAsync(log, ct).ConfigureAwait(false);
                meta.BrowserExtensions = BrowserBackupExtrasService.CollectChromiumExtensions(opts.SelectedBrowsers, log);
                string sysDir = IOPath.Combine(stagingDir, "System");
                Directory.CreateDirectory(sysDir);
                File.WriteAllText(IOPath.Combine(sysDir, "profile_meta.json"),
                    JsonSerializer.Serialize(meta, SettingsService.JsonOptions));
                string metaDetail = $"{meta.InstalledApps.Count} apps, {meta.Printers.Count} printers, {meta.NetworkDrives.Count} drives, {meta.KeyboardPreload.Count} layouts";
                log.Info("Backup", $"PC Metadata (Registry) -> {metaDetail}.");
                result.Steps.Add(new StepResult { Name = "PC Metadata (Registry)", Outcome = StepOutcome.Ok, Detail = metaDetail });
            }

            // Step 12: Pack AppData_Bundle.zip in LOCAL %TEMP%, then stream-encrypt straight to USB (plaintext NEVER hits USB!)
            await guard.EnsureRootAvailableAsync(log, ct).ConfigureAwait(false);
            SyncRemappedRoots();
            if (Directory.Exists(stagingDir) && Directory.EnumerateFileSystemEntries(stagingDir).Any())
            {
                ct.ThrowIfCancellationRequested();
                tracker.SetStage("Packing AppData_Bundle.zip in local TEMP...");
                string localZip = IOPath.Combine(localStageParent, "AppData_Bundle.zip");
                if (File.Exists(localZip)) File.Delete(localZip);

                ZipFile.CreateFromDirectory(stagingDir, localZip, CompressionLevel.NoCompression, includeBaseDirectory: false);
                manifest.HasAppDataBundle = true;

                if (!string.IsNullOrEmpty(opts.BundlePassphrase))
                {
                    tracker.SetStage("Streaming encrypted AppData_Bundle.zip.enc (chunked AES-256-GCM)...");
                    string encDest = IOPath.Combine(backupDir, "AppData_Bundle.zip.enc");
                    CryptoBundleService.EncryptFile(localZip, encDest, opts.BundlePassphrase, CryptoBundleService.DefaultChunkSize, ct);
                    try { File.Delete(localZip); } catch { }
                    manifest.IsBundleEncrypted = true;

                    allChecksums["AppData_Bundle.zip.enc"] = await FileCopyEngine.ComputeFileSha256Async(encDest, ct).ConfigureAwait(false);
                    log.Info("Backup", "Encrypted AppData_Bundle.zip directly to AppData_Bundle.zip.enc (chunked AES-256-GCM; plaintext never touched destination drive).");
                }
                else
                {
                    tracker.SetStage("Writing AppData_Bundle.zip to destination...");
                    string zipDest = IOPath.Combine(backupDir, "AppData_Bundle.zip");
                    var zipStats = new CopyStats();
                    await FileCopyEngine.CopySingleFileAsync(
                        localZip, zipDest, "AppData_Bundle.zip", 1024 * 1024,
                        ConflictPolicy.ForceOverwrite, null, computeChecksum: true, dryRun: false,
                        "AppData_Bundle", zipStats, null, log, ct, guard).ConfigureAwait(false);
                    try { File.Delete(localZip); } catch { }
                    if (zipStats.Checksums.TryGetValue("AppData_Bundle.zip", out var zipHash))
                        allChecksums["AppData_Bundle.zip"] = zipHash;
                    else
                        allChecksums["AppData_Bundle.zip"] = await FileCopyEngine.ComputeFileSha256Async(zipDest, ct).ConfigureAwait(false);
                    log.Info("Backup", "Written AppData_Bundle.zip (Store mode).");
                }
            }

            ProcessHelper.DeleteDirectoryForce(localStageParent, log);
            try { File.Delete(IOPath.Combine(backupDir, markerName)); } catch { }
            int residualTemps = DriveDisconnectGuard.CleanupAllPartialTempFiles(backupDir, log);
            if (residualTemps > 0)
                log.Info("Backup", $"Cleaned up {residualTemps} orphaned partial temp file(s) before finalizing backup.");

            swTotal.Stop();
            result.Elapsed = swTotal.Elapsed;
            result.FinalizeStatus(cancelled: false);

            if (meta != null)
            {
                string reportPath = IOPath.Combine(backupDir, "report.html");
                File.WriteAllText(reportPath, ReportGeneratorService.GenerateBackupHtml(manifest, meta, result), new UTF8Encoding(false));
                manifest.HasReportHtml = true;
                allChecksums["report.html"] = await FileCopyEngine.ComputeFileSha256Async(reportPath, ct).ConfigureAwait(false);
            }

            if (result.Issues.Count > 0)
                WriteIssuesFile(backupDir, result.Issues);

            if (allChecksums.Count > 0)
            {
                tracker.SetStage("Writing checksums.sha256...");
                await FileCopyEngine.WriteChecksumsFileAsync(backupDir, allChecksums, ct).ConfigureAwait(false);
                manifest.HasChecksums = true;
            }

            var (finalBytes, _) = ProfileScannerService.GetDirectoryStatsFast(backupDir);
            manifest.EstimatedSizeBytes = finalBytes;
            manifest.Status = result.Status.ToString();
            manifest.FilesCopied = result.TotalFilesCopied;
            manifest.FilesSkipped = result.TotalFilesSkipped;
            manifest.FilesFailed = result.TotalFilesFailed;
            manifest.WarningCount = result.Issues.Count;

            File.WriteAllText(IOPath.Combine(backupDir, "manifest.json"),
                JsonSerializer.Serialize(manifest, SettingsService.JsonOptions), new UTF8Encoding(false));

            if (opts.VerifyAfterBackup && manifest.HasChecksums)
            {
                ct.ThrowIfCancellationRequested();
                tracker.SetStage("Verifying backup SHA-256 checksums...");
                log.Info("Backup", "Running automatic post-backup SHA-256 verification...");
                var vSw = Stopwatch.StartNew();
                var vRes = await FileCopyEngine.VerifyBackupAsync(backupDir, progress, log, ct).ConfigureAwait(false);
                foreach (var iss in vRes.Issues) result.Issues.Add(iss);
                result.Steps.Add(new StepResult
                {
                    Name = "Post-Backup SHA-256 Verify",
                    Outcome = vRes.IsValid ? StepOutcome.Ok : StepOutcome.Failed,
                    FilesCopied = vRes.Passed,
                    FilesFailed = vRes.Missing + vRes.Corrupted,
                    Duration = vSw.Elapsed,
                    Detail = vRes.IsValid
                        ? FormattableString.Invariant($"All {vRes.Passed:N0}/{vRes.TotalChecked:N0} files verified OK")
                        : FormattableString.Invariant($"FAILED: {vRes.Missing} missing, {vRes.Corrupted} corrupted")
                });
                result.FinalizeStatus(cancelled: false);
                manifest.Status = result.Status.ToString();
                File.WriteAllText(IOPath.Combine(backupDir, "manifest.json"),
                    JsonSerializer.Serialize(manifest, SettingsService.JsonOptions), new UTF8Encoding(false));
            }

            // Log SUMMARY BEFORE flushing and copying backup.log!
            log.Info("Backup", $"=== BACKUP SUMMARY: {result.SummaryLine} ===");
            HistoryLogService.AppendEntry(new HistoryEntry
            {
                TimestampLocal = DateTime.Now,
                Operation = "Backup",
                SourcePc = Environment.MachineName,
                TargetPc = backupDir,
                UserName = opts.SourceProfile.UserName,
                TotalBytes = finalBytes,
                FilesCopied = result.TotalFilesCopied,
                Errors = result.TotalFilesFailed,
                Status = result.Status.ToString(),
                Duration = result.Elapsed,
                Note = opts.Note
            }, log);
            await log.CopyCurrentLogToAsync(IOPath.Combine(backupDir, "backup.log"), ct).ConfigureAwait(false);
            tracker.SetStage($"Done ({result.Status})", forceEmit: true);
            return result;
        }
        catch (OperationCanceledException)
        {
            SyncRemappedRoots();
            swTotal.Stop();
            result.Elapsed = swTotal.Elapsed;
            result.FinalizeStatus(cancelled: true);
            manifest.Status = JobStatus.Cancelled.ToString();
            log.Warn("Backup", $"=== BACKUP CANCELLED: {result.SummaryLine} ===");
            try
            {
                if (Directory.Exists(backupDir))
                {
                    File.WriteAllText(IOPath.Combine(backupDir, "manifest.json"),
                        JsonSerializer.Serialize(manifest, SettingsService.JsonOptions), new UTF8Encoding(false));
                    await log.CopyCurrentLogToAsync(IOPath.Combine(backupDir, "backup.log"), CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch { }
            throw;
        }
        finally
        {
            SyncRemappedRoots();
            try { File.Delete(IOPath.Combine(backupDir, markerName)); } catch { }
            try { ProcessHelper.DeleteDirectoryForce(localStageParent, log); } catch { }
        }
    }

    private static void ValidateBackupDestination(BackupOptions opts)
    {
        if (string.IsNullOrWhiteSpace(opts.DestinationRoot))
            throw new InvalidOperationException("Destination folder is empty.");

        var sourceRoots = new List<string> { opts.SourceProfile.ProfilePath };
        foreach (var kv in opts.SourceProfile.ResolvedKnownFolders)
            sourceRoots.Add(kv.Value);
        if (!string.IsNullOrEmpty(opts.SourceProfile.OneDrivePath))
            sourceRoots.Add(opts.SourceProfile.OneDrivePath);
        sourceRoots.AddRange(opts.CustomFolders);

        foreach (var src in sourceRoots.Where(s => !string.IsNullOrWhiteSpace(s)))
        {
            if (PathSecurity.IsPathSameOrUnder(opts.DestinationRoot, src))
                throw new InvalidOperationException($"Destination '{opts.DestinationRoot}' is inside source folder '{src}'. Choose a destination outside the profile being backed up.");
        }
    }

    private static void CheckDestinationDriveCompatibility(string destinationRoot, long neededBytes, long maxFileBytes, AppLog log)
    {
        if (destinationRoot.StartsWith(@"\\", StringComparison.Ordinal)) return;

        try
        {
            string? root = IOPath.GetPathRoot(IOPath.GetFullPath(destinationRoot));
            if (string.IsNullOrEmpty(root)) return;
            var di = new DriveInfo(root);
            if (!di.IsReady) return;

            if (string.Equals(di.DriveFormat, "FAT32", StringComparison.OrdinalIgnoreCase) &&
                maxFileBytes >= 4L * 1024 * 1024 * 1024)
            {
                throw new InvalidOperationException(
                    $"Destination drive {di.Name} is formatted as FAT32, which cannot store files >= 4 GB (largest file in selection: {HeavyFileInfo.FormatSize(maxFileBytes)}). Format the USB drive as exFAT or NTFS.");
            }

            var (hasEnough, freeBytes, requiredWithMargin) = PowerAndStorageGuard.CheckFreeSpace(destinationRoot, neededBytes);
            if (neededBytes > 0 && !hasEnough && freeBytes >= 0)
            {
                throw new InvalidOperationException(
                    $"Not enough free space on {di.Name}. Need ~{HeavyFileInfo.FormatSize(requiredWithMargin)} (including safety margin), available: {HeavyFileInfo.FormatSize(freeBytes)}.");
            }
        }
        catch (InvalidOperationException) { throw; }
        catch (Exception ex)
        {
            log.Warn("Backup", $"Could not check destination drive space for {destinationRoot}", ex);
        }
    }

    private static async Task<CopyStats> BackupBrowserAsync(
        BrowserDetection browser, string destDir, PerformanceMode mode, AppLog log,
        CancellationToken ct, DriveDisconnectGuard? guard = null)
    {
        var stats = new CopyStats();
        if (!browser.IsChromium)
        {
            foreach (var ini in new[] { "profiles.ini", "installs.ini" })
            {
                string srcIni = IOPath.Combine(browser.FullPath, ini);
                if (File.Exists(srcIni))
                {
                    await FileCopyEngine.CopySingleFileAsync(
                        srcIni, IOPath.Combine(destDir, ini), "", 65536,
                        ConflictPolicy.OverwriteOlder, null, false, false,
                        "Firefox", stats, null, log, ct, guard).ConfigureAwait(false);
                }
            }

            string srcProfiles = IOPath.Combine(browser.FullPath, "Profiles");
            if (Directory.Exists(srcProfiles))
            {
                var excluded = new HashSet<string>(FirefoxExcludedDirs, StringComparer.OrdinalIgnoreCase);
                await CopySmallTreeToStagingAsync(srcProfiles, IOPath.Combine(destDir, "Profiles"), "Firefox", stats, log, ct, excluded, guard).ConfigureAwait(false);
            }
            return stats;
        }

        var profileDirs = new List<(string Name, string Path)>();
        if (browser.Id is "Opera" or "OperaGX")
        {
            profileDirs.Add(("Root", browser.FullPath));
        }
        else
        {
            string def = IOPath.Combine(browser.FullPath, "Default");
            if (Directory.Exists(def)) profileDirs.Add(("Default", def));
            foreach (var p in Directory.GetDirectories(browser.FullPath, "Profile *"))
                profileDirs.Add((IOPath.GetFileName(p), p));
        }

        log.Info("Backup", $"  {browser.Name} profiles detected: {string.Join(", ", profileDirs.Select(p => p.Name))}");

        foreach (var (pName, pPath) in profileDirs)
        {
            ct.ThrowIfCancellationRequested();
            string targetSub = pName == "Root" ? destDir : IOPath.Combine(destDir, pName);
            foreach (var file in ChromiumFilesToCopy)
            {
                string srcFile = IOPath.Combine(pPath, file);
                if (!File.Exists(srcFile)) continue;
                await FileCopyEngine.CopySingleFileAsync(
                    srcFile, IOPath.Combine(targetSub, file), "", 65536,
                    ConflictPolicy.OverwriteOlder, null, false, false,
                    browser.Name, stats, null, log, ct, guard).ConfigureAwait(false);
            }
        }

        // Export sanitized Local State (profile.info_cache WITHOUT machine-bound os_crypt keys) for multi-profile Chromium browsers
        if (browser.Id is not ("Opera" or "OperaGX"))
        {
            string srcLocalState = IOPath.Combine(browser.FullPath, "Local State");
            string dstSanitized = IOPath.Combine(destDir, SanitizedLocalStateFile);
            if (ChromiumStateHelper.TryExportSanitizedLocalState(srcLocalState, dstSanitized, log))
                log.Debug("Backup", $"  Saved sanitized profile registry ({SanitizedLocalStateFile}) for {browser.Name}.");
        }

        return stats;
    }

    private static async Task CopySmallTreeToStagingAsync(
        string srcRoot, string dstRoot, string stageName, CopyStats stats, AppLog log,
        CancellationToken ct, HashSet<string>? excludedDirNames = null, DriveDisconnectGuard? guard = null)
    {
        string extSrc = PathSecurity.ToExtendedPath(srcRoot);
        if (!Directory.Exists(extSrc)) return;

        var stack = new Stack<string>();
        stack.Push(srcRoot);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string cur = stack.Pop();
            string extCur = PathSecurity.ToExtendedPath(cur);
            try
            {
                var di = new DirectoryInfo(extCur);
                if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;

                foreach (var f in di.EnumerateFiles())
                {
                    ct.ThrowIfCancellationRequested();
                    if (ProfileScannerService.IsExcludedTransientFile(f.Name)) continue;
                    string cleanFull = PathSecurity.StripExtendedPrefix(f.FullName);
                    string rel = IOPath.GetRelativePath(srcRoot, cleanFull);
                    await FileCopyEngine.CopySingleFileAsync(
                        cleanFull, IOPath.Combine(dstRoot, rel), "", 65536,
                        ConflictPolicy.OverwriteOlder, null, false, false,
                        stageName, stats, null, log, ct, guard).ConfigureAwait(false);
                }

                foreach (var sub in di.EnumerateDirectories())
                {
                    if (excludedDirNames != null && excludedDirNames.Contains(sub.Name)) continue;
                    if ((sub.Attributes & FileAttributes.ReparsePoint) == 0)
                        stack.Push(PathSecurity.StripExtendedPrefix(sub.FullName));
                }
            }
            catch (Exception ex)
            {
                log.Warn(stageName, $"Could not read directory '{cur}'", ex);
                stats.Issues.Add(new FileIssue { Stage = stageName, Path = cur, Reason = ex.Message });
            }
        }
    }

    // ================= IMPORT (RESTORE / DRY-RUN) =================
    public static async Task<JobResult> RunRestoreAsync(
        RestoreOptions opts,
        AppLog log,
        IProgress<TransferProgress>? progress,
        CancellationToken ct)
    {
        var swTotal = Stopwatch.StartNew();
        var result = new JobResult { OutputPath = opts.TargetProfile.ProfilePath };
        string area = opts.DryRun ? "DryRun" : "Restore";

        LogJobHeader(log, area, opts.TargetProfile, opts.BackupFolderPath,
            $"Policy={opts.ConflictPolicy}, ForceReplaceBrowsers={opts.ForceReplaceBrowsers}, DryRun={opts.DryRun}, Perf={opts.PerformanceMode}");

        string backupRoot = opts.BackupFolderPath;
        var guard = new DriveDisconnectGuard(backupRoot, opts.OnDriveDisconnected, "manifest.json");

        string targetRoot = opts.TargetProfile.ProfilePath;
        string? replacedRoot = opts.DryRun
            ? null
            : IOPath.Combine(targetRoot, "_PM_Replaced", DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture));

        var (estBytes, estFiles) = ProfileScannerService.GetDirectoryStatsFast(IOPath.Combine(backupRoot, "Files"));
        var (pstBytes, pstFiles) = ProfileScannerService.GetDirectoryStatsFast(IOPath.Combine(backupRoot, "Office_PST"));
        var tracker = new ProgressTracker(estBytes + pstBytes, estFiles + pstFiles, progress, log, checkSlowUsb: IsRemovableDrivePath(backupRoot), isReadingFromRemovable: true);

        string tempExtract = IOPath.Combine(IOPath.GetTempPath(), "PM_Restore_" + Guid.NewGuid().ToString("N")[..8]);
        using var hiveSession = RegistryProfileHelper.BeginHiveSession(opts.TargetProfile, writable: !opts.DryRun, log);

        try
        {
            // Step 1: User Files
            if (opts.RestoreFiles)
            {
                var targetShellFolders = RegistryProfileHelper.ResolveUserShellFolders(opts.TargetProfile, log);

                foreach (var folder in opts.Manifest.BackedUpStandardFolders)
                {
                    ct.ThrowIfCancellationRequested();
                    await guard.EnsureRootAvailableAsync(log, ct).ConfigureAwait(false);
                    string filesRoot = IOPath.Combine(guard.CurrentRoot, "Files");
                    if (!PathSecurity.IsSafeRelativeSegment(folder))
                    {
                        log.Error(area, $"Rejected unsafe standard folder name in manifest: '{folder}'");
                        result.Issues.Add(new FileIssue { Stage = area, Path = folder, Reason = "Unsafe path in manifest.json" });
                        continue;
                    }

                    string src = IOPath.Combine(filesRoot, folder);
                    if (!Directory.Exists(src)) continue;

                    string dest = targetShellFolders.TryGetValue(folder, out var realDest)
                        ? realDest
                        : IOPath.Combine(targetRoot, folder);

                    var stepSw = Stopwatch.StartNew();
                    tracker.SetStage($"{(opts.DryRun ? "Previewing" : "Restoring")} {folder}...");
                    log.Info(area, $"{(opts.DryRun ? "Previewing" : "Restoring")} folder {folder} -> {dest}");
                    var stats = await RestoreTreeAsync(src, dest, folder, opts.PerformanceMode, opts.ConflictPolicy, opts.DryRun, replacedRoot, tracker, log, ct, guard, logSkipDetails: false).ConfigureAwait(false);
                    MergeStats(result, stats, null, $"Folder: {folder}", stepSw.Elapsed, log, area);
                }

                if (opts.Manifest.HasOneDriveLocal)
                {
                    string srcOd = IOPath.Combine(guard.CurrentRoot, "Files", "OneDrive_Local");
                    if (Directory.Exists(srcOd))
                    {
                        string destOd = IOPath.Combine(
                            targetShellFolders.GetValueOrDefault("Desktop", IOPath.Combine(targetRoot, "Desktop")),
                            "OneDrive_Backup");

                        var stepSw = Stopwatch.StartNew();
                        tracker.SetStage($"{(opts.DryRun ? "Previewing" : "Restoring")} OneDrive...");
                        log.Info(area, $"{(opts.DryRun ? "Previewing" : "Restoring")} OneDrive Local -> {destOd}");
                        var stats = await RestoreTreeAsync(srcOd, destOd, "OneDrive_Local", opts.PerformanceMode, opts.ConflictPolicy, opts.DryRun, replacedRoot, tracker, log, ct, guard, logSkipDetails: false).ConfigureAwait(false);
                        MergeStats(result, stats, null, "OneDrive Local", stepSw.Elapsed, log, area);
                    }
                }

                foreach (var custom in opts.Manifest.BackedUpCustomFolders)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!PathSecurity.IsSafeRelativeSegment(custom.ArchiveFolderName))
                    {
                        log.Error(area, $"Rejected unsafe custom folder name in manifest: '{custom.ArchiveFolderName}'");
                        result.Issues.Add(new FileIssue { Stage = area, Path = custom.ArchiveFolderName, Reason = "Unsafe ArchiveFolderName in manifest.json" });
                        continue;
                    }

                    string srcCustom = IOPath.Combine(guard.CurrentRoot, "Files", "Custom", custom.ArchiveFolderName);
                    if (!Directory.Exists(srcCustom)) continue;

                    string desktopPath = targetShellFolders.GetValueOrDefault("Desktop", IOPath.Combine(targetRoot, "Desktop"));
                    string? destCustom = PathSecurity.SafeCombineUnderRoot(
                        IOPath.Combine(desktopPath, "Restored_Custom_Folders"),
                        custom.ArchiveFolderName);
                    if (destCustom == null) continue;

                    var stepSw = Stopwatch.StartNew();
                    tracker.SetStage($"{(opts.DryRun ? "Previewing" : "Restoring")} {custom.ArchiveFolderName}...");
                    log.Info(area, $"{(opts.DryRun ? "Previewing" : "Restoring")} custom folder {custom.ArchiveFolderName} -> {destCustom}");
                    var stats = await RestoreTreeAsync(srcCustom, destCustom, $"Custom/{custom.ArchiveFolderName}", opts.PerformanceMode, opts.ConflictPolicy, opts.DryRun, replacedRoot, tracker, log, ct, guard, logSkipDetails: false).ConfigureAwait(false);
                    MergeStats(result, stats, null, $"Custom: {custom.ArchiveFolderName}", stepSw.Elapsed, log, area);
                }
            }

            // Step 1b: Public Desktop
            if (opts.RestorePublicDesktop)
            {
                string pubSrc = IOPath.Combine(guard.CurrentRoot, "Files", "PublicDesktop");
                string pubDst = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
                if (Directory.Exists(pubSrc) && !string.IsNullOrWhiteSpace(pubDst))
                {
                    ct.ThrowIfCancellationRequested();
                    await guard.EnsureRootAvailableAsync(log, ct).ConfigureAwait(false);
                    var stepSw = Stopwatch.StartNew();
                    tracker.SetStage($"{(opts.DryRun ? "Previewing" : "Restoring")} Public Desktop...");
                    log.Info(area, $"{(opts.DryRun ? "Previewing" : "Restoring")} Public Desktop -> {pubDst}");
                    var pubStats = await RestoreTreeAsync(
                        pubSrc, pubDst, "Files/PublicDesktop",
                        opts.PerformanceMode, opts.ConflictPolicy, opts.DryRun,
                        replacedRoot, tracker, log, ct, guard, logSkipDetails: true,
                        skipLnkFiles: true).ConfigureAwait(false);
                    MergeStats(result, pubStats, null, "Public Desktop", stepSw.Elapsed, log, area, skipIfZero: true);
                }
            }

            // Step 2: Outlook PST
            if (opts.RestoreOffice && opts.Manifest.HasOutlookPst)
            {
                string pstSrc = IOPath.Combine(guard.CurrentRoot, "Office_PST");
                if (Directory.Exists(pstSrc))
                {
                    string docs = ProfileScannerService.GetResolvedStandardFolder(opts.TargetProfile, "Documents");
                    string pstDest = IOPath.Combine(docs, "Outlook Files");
                    var stepSw = Stopwatch.StartNew();
                    tracker.SetStage($"{(opts.DryRun ? "Previewing" : "Restoring")} Outlook .pst archives...");
                    log.Info(area, $"{(opts.DryRun ? "Previewing" : "Restoring")} Outlook .pst -> {pstDest}");
                    var stats = await RestoreTreeAsync(pstSrc, pstDest, "Office_PST", opts.PerformanceMode, opts.ConflictPolicy, opts.DryRun, replacedRoot, tracker, log, ct, guard, logSkipDetails: true).ConfigureAwait(false);
                    MergeStats(result, stats, null, "Outlook PST", stepSw.Elapsed, log, area);
                }
            }

            // Step 3: Decrypt & Extract AppData_Bundle.zip(.enc)
            await guard.EnsureRootAvailableAsync(log, ct).ConfigureAwait(false);
            string encZipPath = IOPath.Combine(guard.CurrentRoot, "AppData_Bundle.zip.enc");
            string plainZipPath = IOPath.Combine(guard.CurrentRoot, "AppData_Bundle.zip");
            string? zipToExtract = null;

            if (File.Exists(encZipPath))
            {
                tracker.SetStage("Decrypting AppData_Bundle.zip.enc...");
                log.Info(area, "Decrypting AppData_Bundle.zip.enc (AES-256-GCM)...");
                Directory.CreateDirectory(tempExtract);
                string decryptedZip = IOPath.Combine(tempExtract, "_decrypted_bundle.zip");
                CryptoBundleService.DecryptFile(encZipPath, decryptedZip, opts.BundlePassphrase ?? "", ct);
                zipToExtract = decryptedZip;
            }
            else if (File.Exists(plainZipPath))
            {
                zipToExtract = plainZipPath;
            }

            if (zipToExtract != null)
            {
                tracker.SetStage("Extracting AppData_Bundle.zip...");
                log.Info(area, "Extracting AppData_Bundle.zip...");
                string extractTarget = IOPath.Combine(tempExtract, "data");
                Directory.CreateDirectory(extractTarget);
                ZipFile.ExtractToDirectory(zipToExtract, extractTarget, overwriteFiles: true);
                tempExtract = extractTarget;
            }

            // Step 4: Browsers (strictly resolved from KnownBrowsers; optional ForceOverwrite + safe Local State merge!)
            if (opts.RestoreBrowsers && opts.Manifest.BackedUpBrowsers.Count > 0)
            {
                var browserPolicy = opts.ForceReplaceBrowsers ? ConflictPolicy.ForceOverwrite : opts.ConflictPolicy;

                foreach (var b in opts.Manifest.BackedUpBrowsers)
                {
                    ct.ThrowIfCancellationRequested();
                    var known = ProfileScannerService.FindKnownBrowserById(b.Id);
                    if (known == null)
                    {
                        log.Warn(area, $"Skipped unrecognized browser Id '{b.Id}' from manifest for security.");
                        continue;
                    }

                    string srcB = IOPath.Combine(tempExtract, "Browsers", known.Id);
                    if (!Directory.Exists(srcB)) continue;

                    string? destB = PathSecurity.SafeCombineUnderRoot(targetRoot, known.RelativeProfilePath);
                    if (destB == null) continue;

                    var stepSw = Stopwatch.StartNew();
                    tracker.SetStage($"{(opts.DryRun ? "Previewing" : "Restoring")} {known.Name}...");
                    var subProfiles = Directory.GetDirectories(srcB).Select(IOPath.GetFileName).Where(n => !string.IsNullOrEmpty(n)).ToList();
                    string profSummary = subProfiles.Count > 0 ? $" [profiles: {string.Join(", ", subProfiles)}]" : "";
                    log.Info(area, $"{(opts.DryRun ? "Previewing" : "Restoring")} browser {known.Name}{profSummary} -> {destB} (policy: {browserPolicy})");

                    var excludeHelper = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SanitizedLocalStateFile };
                    var stats = await RestoreTreeAsync(
                        srcB, destB, $"Browsers/{known.Id}",
                        opts.PerformanceMode, browserPolicy, opts.DryRun,
                        replacedRoot, null, log, ct, null,
                        logSkipDetails: true, excludeFileNames: excludeHelper).ConfigureAwait(false);

                    // Merge sanitized Chromium Local State (registers Profile 1, Profile 2... without breaking target os_crypt)
                    string sanitizedStatePath = IOPath.Combine(srcB, SanitizedLocalStateFile);
                    if (known.IsChromium && known.Id is not ("Opera" or "OperaGX") && File.Exists(sanitizedStatePath))
                    {
                        ChromiumStateHelper.TryMergeLocalStateToTarget(
                            sanitizedStatePath,
                            IOPath.Combine(destB, "Local State"),
                            replacedRoot,
                            known.Id,
                            overwriteExisting: opts.ForceReplaceBrowsers,
                            dryRun: opts.DryRun,
                            log);
                    }

                    if (!opts.DryRun && known.IsChromium && known.Id is not ("Opera" or "OperaGX"))
                    {
                        try
                        {
                            Directory.CreateDirectory(destB);
                            string firstRun = IOPath.Combine(destB, "First Run");
                            if (!File.Exists(firstRun))
                                File.WriteAllText(firstRun, string.Empty);
                        }
                        catch (Exception ex)
                        {
                            log.Warn(area, $"Could not create First Run marker for {known.Name}", ex);
                        }
                    }

                    MergeStats(result, stats, null, $"Browser: {known.Name}", stepSw.Elapsed, log, area);
                }
            }

            // Step 5: Office Settings
            if (opts.RestoreOffice && Directory.Exists(IOPath.Combine(tempExtract, "Office")))
            {
                var stepSw = Stopwatch.StartNew();
                tracker.SetStage($"{(opts.DryRun ? "Previewing" : "Restoring")} Office & Outlook settings...");
                log.Info(area, $"{(opts.DryRun ? "Previewing" : "Restoring")} Office & Outlook settings...");
                var combined = new CopyStats();

                await RestoreSubfolderIfExistsAsync(IOPath.Combine(tempExtract, "Office", "Signatures"), IOPath.Combine(targetRoot, @"AppData\Roaming\Microsoft\Signatures"), "Office/Signatures", opts, replacedRoot, combined, log, ct).ConfigureAwait(false);
                await RestoreSubfolderIfExistsAsync(IOPath.Combine(tempExtract, "Office", "Templates"), IOPath.Combine(targetRoot, @"AppData\Roaming\Microsoft\Templates"), "Office/Templates", opts, replacedRoot, combined, log, ct).ConfigureAwait(false);
                await RestoreSubfolderIfExistsAsync(IOPath.Combine(tempExtract, "Office", "RoamCache"), IOPath.Combine(targetRoot, @"AppData\Local\Microsoft\Outlook\RoamCache"), "Office/RoamCache", opts, replacedRoot, combined, log, ct).ConfigureAwait(false);
                await RestoreSubfolderIfExistsAsync(IOPath.Combine(tempExtract, "Office", "OfficeUI"), IOPath.Combine(targetRoot, @"AppData\Local\Microsoft\Office"), "Office/OfficeUI", opts, replacedRoot, combined, log, ct).ConfigureAwait(false);
                await RestoreSubfolderIfExistsAsync(IOPath.Combine(tempExtract, "Office", "UProof"), IOPath.Combine(targetRoot, @"AppData\Roaming\Microsoft\UProof"), "Office/UProof", opts, replacedRoot, combined, log, ct).ConfigureAwait(false);
                await RestoreSubfolderIfExistsAsync(IOPath.Combine(tempExtract, "Office", "AutoCorrect"), IOPath.Combine(targetRoot, @"AppData\Roaming\Microsoft\Office"), "Office/AutoCorrect", opts, replacedRoot, combined, log, ct).ConfigureAwait(false);

                MergeStats(result, combined, null, "Office & Outlook Settings", stepSw.Elapsed, log, area, skipIfZero: true);
            }

            // Step 6: Quick Access
            if (opts.RestoreQuickAccess)
            {
                string qaSrc = IOPath.Combine(tempExtract, "System", "QuickAccess", "f01b4d95cf55d32a.automaticDestinations-ms");
                if (File.Exists(qaSrc))
                {
                    string qaDest = IOPath.Combine(targetRoot, @"AppData\Roaming\Microsoft\Windows\Recent\AutomaticDestinations", IOPath.GetFileName(qaSrc));
                    var qaStats = new CopyStats();
                    await FileCopyEngine.CopySingleFileAsync(
                        qaSrc, qaDest, "System/QuickAccess/f01b4d95cf55d32a.automaticDestinations-ms",
                        65536, opts.ConflictPolicy, replacedRoot, false, opts.DryRun,
                        "QuickAccess", qaStats, null, log, ct, null, logSkipDetails: true).ConfigureAwait(false);
                    MergeStats(result, qaStats, null, "Quick Access Pins", TimeSpan.Zero, log, area);

                    if (!string.Equals(opts.Manifest.SourceUserName, opts.TargetProfile.UserName, StringComparison.OrdinalIgnoreCase))
                        log.Warn(area, $"Note: Quick Access pins store absolute paths. Because username changed ('{opts.Manifest.SourceUserName}' -> '{opts.TargetProfile.UserName}'), some old user-folder pins may need re-pinning.");
                }
            }

            // Step 7: Extras (Sticky Notes, Favorites, Per-User Fonts)
            if (opts.RestoreExtras && Directory.Exists(IOPath.Combine(tempExtract, "Extras")))
            {
                var stepSw = Stopwatch.StartNew();
                tracker.SetStage($"{(opts.DryRun ? "Previewing" : "Restoring")} Sticky Notes, Favorites & Fonts...");
                log.Info(area, $"{(opts.DryRun ? "Previewing" : "Restoring")} Sticky Notes, Favorites & Per-User Fonts...");
                var exStats = new CopyStats();

                await RestoreSubfolderIfExistsAsync(
                    IOPath.Combine(tempExtract, "Extras", "StickyNotes"),
                    IOPath.Combine(targetRoot, @"AppData\Local\Packages\Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe\LocalState"),
                    "Extras/StickyNotes", opts, replacedRoot, exStats, log, ct).ConfigureAwait(false);
                await RestoreSubfolderIfExistsAsync(
                    IOPath.Combine(tempExtract, "Extras", "Favorites"),
                    IOPath.Combine(targetRoot, "Favorites"),
                    "Extras/Favorites", opts, replacedRoot, exStats, log, ct).ConfigureAwait(false);
                await RestoreSubfolderIfExistsAsync(
                    IOPath.Combine(tempExtract, "Extras", "UserFonts"),
                    IOPath.Combine(targetRoot, @"AppData\Local\Microsoft\Windows\Fonts"),
                    "Extras/UserFonts", opts, replacedRoot, exStats, log, ct).ConfigureAwait(false);

                MergeStats(result, exStats, null, "Sticky Notes, Favorites & Fonts", stepSw.Elapsed, log, area, skipIfZero: true);
            }

            // Load optional UI preferences snapshot (used by both Wallpaper style and Desktop Layout steps)
            UserUiPreferencesSnapshot? uiPrefsSnapshot = null;
            string uiPrefsPath = IOPath.Combine(tempExtract, "System", "DesktopLayout", "ui_prefs.json");
            if (File.Exists(uiPrefsPath))
            {
                try
                {
                    uiPrefsSnapshot = JsonSerializer.Deserialize<UserUiPreferencesSnapshot>(File.ReadAllText(uiPrefsPath), SettingsService.JsonOptions);
                }
                catch (Exception ex)
                {
                    log.Warn(area, "Could not parse ui_prefs.json", ex);
                }
            }

            // Step 8: Wallpaper
            if (opts.RestoreWallpaper)
            {
                string wpSrc = IOPath.Combine(tempExtract, "System", "Wallpaper", "Wallpaper.jpg");
                if (File.Exists(wpSrc))
                {
                    string pics = ProfileScannerService.GetResolvedStandardFolder(opts.TargetProfile, "Pictures");
                    string wpDest = IOPath.Combine(pics, "Restored_Wallpaper.jpg");
                    var wpStats = new CopyStats();
                    await FileCopyEngine.CopySingleFileAsync(
                        wpSrc, wpDest, "System/Wallpaper/Restored_Wallpaper.jpg",
                        65536, opts.ConflictPolicy, replacedRoot, false, opts.DryRun,
                        "Wallpaper", wpStats, null, log, ct, null, logSkipDetails: true).ConfigureAwait(false);

                    if (!opts.DryRun && File.Exists(wpDest))
                    {
                        RegistryProfileHelper.SetWallpaperInHive(
                            opts.TargetProfile,
                            wpDest,
                            log,
                            uiPrefsSnapshot?.WallpaperStyle,
                            uiPrefsSnapshot?.TileWallpaper,
                            uiPrefsSnapshot?.BackgroundColor,
                            opts.ConflictPolicy,
                            replacedRoot);
                        if (opts.TargetProfile.IsCurrentSessionProfile)
                            SystemParametersInfo(20, 0, wpDest, 0x01 | 0x02);
                    }
                    MergeStats(result, wpStats, null, "Desktop Wallpaper", TimeSpan.Zero, log, area);
                }
            }

            // Step 8b: Desktop Icon Layout, Taskbar Pins & Windows UI Preferences
            if (opts.RestoreDesktopLayout)
            {
                string layoutJsonPath = IOPath.Combine(tempExtract, "System", "DesktopLayout", "desktop_layout.json");
                string taskbarPinnedSrc = IOPath.Combine(tempExtract, "System", "Taskbar", "Pinned");
                bool hasLayoutData = File.Exists(layoutJsonPath) || uiPrefsSnapshot != null || Directory.Exists(taskbarPinnedSrc);

                if (hasLayoutData)
                {
                    var stepSw = Stopwatch.StartNew();
                    tracker.SetStage($"{(opts.DryRun ? "Previewing" : "Restoring")} desktop icon layout, Taskbar & UI...");
                    log.Info(area, $"{(opts.DryRun ? "Previewing" : "Restoring")} desktop icon layout, Taskbar pins & UI preferences...");

                    DesktopLayoutSnapshot? deskLayout = null;
                    if (File.Exists(layoutJsonPath))
                    {
                        try
                        {
                            deskLayout = JsonSerializer.Deserialize<DesktopLayoutSnapshot>(File.ReadAllText(layoutJsonPath), SettingsService.JsonOptions);
                        }
                        catch (Exception ex)
                        {
                            log.Warn(area, "Could not parse desktop_layout.json", ex);
                        }
                    }

                    var tbStats = new CopyStats();
                    if (Directory.Exists(taskbarPinnedSrc))
                    {
                        string tbDest = IOPath.Combine(targetRoot, @"AppData\Roaming\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
                        await RestoreSubfolderIfExistsAsync(taskbarPinnedSrc, tbDest, "System/Taskbar/Pinned", opts, replacedRoot, tbStats, log, ct).ConfigureAwait(false);
                    }

                    string targetDesktopPath = ProfileScannerService.GetResolvedStandardFolder(opts.TargetProfile, "Desktop");
                    var (posCount, savedCount, regCount, wsDetail) = await DesktopLayoutService.RestoreProfileWorkspaceAsync(
                        opts.TargetProfile,
                        targetDesktopPath,
                        deskLayout,
                        uiPrefsSnapshot,
                        opts.DryRun,
                        log,
                        ct,
                        opts.ConflictPolicy,
                        replacedRoot).ConfigureAwait(false);

                    result.TotalFilesCopied += tbStats.FilesCopied;
                    result.TotalFilesReplaced += tbStats.FilesReplaced;
                    result.TotalFilesSkipped += tbStats.FilesSkipped;
                    result.TotalFilesFailed += tbStats.FilesFailed;
                    result.TotalBytesCopied += tbStats.BytesCopied;
                    foreach (var iss in tbStats.Issues) result.Issues.Add(iss);

                    string fullDetail = tbStats.FilesCopied + tbStats.FilesReplaced > 0
                        ? $"{wsDetail}; taskbar shortcuts: {tbStats.FilesCopied + tbStats.FilesReplaced}"
                        : wsDetail;

                    var outcome = tbStats.FilesFailed > 0 ? StepOutcome.Warning : StepOutcome.Ok;
                    log.Info(area, $"Step 'Desktop Layout, Taskbar & UI' -> {outcome} | {fullDetail}");
                    result.Steps.Add(new StepResult
                    {
                        Name = "Desktop Layout, Taskbar & UI",
                        Outcome = outcome,
                        FilesCopied = tbStats.FilesCopied,
                        FilesReplaced = tbStats.FilesReplaced,
                        FilesSkipped = tbStats.FilesSkipped,
                        FilesFailed = tbStats.FilesFailed,
                        BytesProcessed = tbStats.BytesCopied,
                        Duration = stepSw.Elapsed,
                        Detail = fullDetail
                    });
                }
            }

            // Step 8c: Rewrite .lnk shortcuts if user profile path changed (e.g. C:\Users\Geografija -> C:\Users\domain.user)
            if (opts.FixShortcutPaths)
            {
                string oldProfPath = !string.IsNullOrWhiteSpace(opts.Manifest.SourceProfilePath)
                    ? opts.Manifest.SourceProfilePath
                    : IOPath.Combine(RegistryProfileHelper.GetProfilesDirectory(), opts.Manifest.SourceUserName);

                if (!string.Equals(oldProfPath.TrimEnd('\\'), targetRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    var stepSw = Stopwatch.StartNew();
                    tracker.SetStage($"{(opts.DryRun ? "Previewing" : "Updating")} shortcut (.lnk) paths...");
                    var shortcutFolders = new[]
                    {
                        ProfileScannerService.GetResolvedStandardFolder(opts.TargetProfile, "Desktop"),
                        IOPath.Combine(targetRoot, @"AppData\Roaming\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"),
                        IOPath.Combine(targetRoot, "Favorites")
                    };
                    var (scanned, updated, failed) = ShortcutFixerService.RewriteShortcutsInFolders(
                        shortcutFolders, oldProfPath, targetRoot, opts.DryRun, log, ct);

                    if (updated > 0 || failed > 0)
                    {
                        string scDetail = $"{(opts.DryRun ? "Would update" : "Updated")} {updated}/{scanned} shortcut(s) ('{oldProfPath}' -> '{targetRoot}')";
                        log.Info(area, $"Step 'Shortcut Path Rewrite' -> Ok | {scDetail}");
                        result.Steps.Add(new StepResult
                        {
                            Name = "Shortcut Path Rewrite (.lnk)",
                            Outcome = failed > 0 ? StepOutcome.Warning : StepOutcome.Ok,
                            FilesReplaced = updated,
                            FilesFailed = failed,
                            Duration = stepSw.Elapsed,
                            Detail = scDetail
                        });
                    }
                }
            }

            // Step 9: Wi-Fi Profiles
            if (opts.RestoreWifi)
            {
                string wifiSrc = IOPath.Combine(tempExtract, "System", "WiFi_Profiles");
                if (Directory.Exists(wifiSrc))
                {
                    var xmls = Directory.GetFiles(wifiSrc, "*.xml");
                    if (xmls.Length > 0)
                    {
                        if (opts.DryRun)
                        {
                            result.Steps.Add(new StepResult { Name = "Wi-Fi Profiles", Outcome = StepOutcome.Ok, Detail = $"Would import {xmls.Length} Wi-Fi profile(s)" });
                        }
                        else
                        {
                            int okCount = 0, failCount = 0;
                            foreach (var xml in xmls)
                            {
                                ct.ThrowIfCancellationRequested();
                                var (code, _, _) = await ProcessHelper.RunProcessAsync(
                                    "netsh.exe", $"wlan add profile filename=\"{xml}\"",
                                    log, "WiFi", ct, outputEncoding: ProcessHelper.OemEncoding,
                                    timeout: TimeSpan.FromSeconds(15), logCommand: false, logOutputAsDebug: false).ConfigureAwait(false);
                                if (code == 0) okCount++; else failCount++;
                            }
                            log.Info(area, $"Wi-Fi Profiles -> Imported {okCount}/{xmls.Length} profile(s).");
                            result.Steps.Add(new StepResult
                            {
                                Name = "Wi-Fi Profiles",
                                Outcome = failCount == 0 ? StepOutcome.Ok : StepOutcome.Warning,
                                FilesCopied = okCount,
                                FilesFailed = failCount,
                                Detail = $"Imported {okCount}/{xmls.Length} profile(s)"
                            });
                        }
                    }
                }
            }

            // Step 10: Registry Settings (Keyboards + Substitutes, Network Drives, Per-Machine Printers + Verified Default Printer)
            string metaPath = IOPath.Combine(tempExtract, "System", "profile_meta.json");
            if (File.Exists(metaPath))
            {
                var meta = JsonSerializer.Deserialize<ProfileSystemMeta>(File.ReadAllText(metaPath), SettingsService.JsonOptions);
                if (meta != null)
                {
                    if (opts.RestoreExtras && !opts.DryRun)
                    {
                        string fontsDst = IOPath.Combine(targetRoot, @"AppData\Local\Microsoft\Windows\Fonts");
                        RegistryProfileHelper.RestorePerUserFontsRegistry(opts.TargetProfile, meta.UserFonts, fontsDst, opts.ConflictPolicy, log);
                    }
                    if (opts.RestoreKeyboardLayouts)
                    {
                        if (opts.DryRun)
                        {
                            result.Steps.Add(new StepResult { Name = "Keyboard Layouts", Outcome = StepOutcome.Ok, Detail = $"Would restore {meta.KeyboardPreload.Count} layout(s) and {meta.KeyboardSubstitutes.Count} substitute(s)" });
                        }
                        else if (meta.KeyboardPreload.Count > 0 || !string.IsNullOrEmpty(meta.KeyboardHotkey))
                        {
                            bool ok = RegistryProfileHelper.RestoreKeyboardLayouts(opts.TargetProfile, meta, log, opts.ConflictPolicy, replacedRoot);
                            result.Steps.Add(new StepResult
                            {
                                Name = "Keyboard Layouts",
                                Outcome = ok ? StepOutcome.Ok : StepOutcome.Warning,
                                Detail = ok ? $"Restored {meta.KeyboardPreload.Count} layout(s) + Substitutes" : "Could not write to target hive"
                            });
                        }
                    }

                    if (opts.RestoreNetworkDrives && meta.NetworkDrives.Count > 0)
                    {
                        if (opts.DryRun)
                        {
                            result.Steps.Add(new StepResult { Name = "Network Drives", Outcome = StepOutcome.Ok, Detail = $"Would register {meta.NetworkDrives.Count} drive(s) in target hive" });
                        }
                        else
                        {
                            var (restored, rejected) = RegistryProfileHelper.RestoreNetworkDrivesToHive(opts.TargetProfile, meta.NetworkDrives, log, opts.ConflictPolicy, replacedRoot);
                            result.Steps.Add(new StepResult
                            {
                                Name = "Network Drives",
                                Outcome = rejected == 0 ? StepOutcome.Ok : StepOutcome.Warning,
                                FilesCopied = restored,
                                FilesFailed = rejected,
                                Detail = $"Registered {restored} drive(s) in user hive (auto-connects on sign-in)"
                            });
                        }
                    }

                    if (opts.RestoreNetworkPrinters)
                    {
                        var netPrinters = meta.Printers.Where(p => p.IsNetworkConnection && PathSecurity.IsValidUncPath(p.PortOrPath)).ToList();
                        if (opts.DryRun)
                        {
                            result.Steps.Add(new StepResult
                            {
                                Name = "Printers",
                                Outcome = StepOutcome.Ok,
                                Detail = $"Would add {netPrinters.Count} per-machine network printer(s); old default: {meta.DefaultPrinter ?? "none"}"
                            });
                        }
                        else
                        {
                            int added = 0, failed = 0;
                            var addedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                            foreach (var p in netPrinters)
                            {
                                ct.ThrowIfCancellationRequested();
                                log.Info(area, $"Adding per-machine network printer: {p.PortOrPath}");
                                var (code, _, _) = await ProcessHelper.RunProcessAsync(
                                    "rundll32.exe", $"printui.dll,PrintUIEntry /ga /q /n \"{p.PortOrPath}\"",
                                    log, "Printers", ct, timeout: TimeSpan.FromSeconds(45)).ConfigureAwait(false);
                                if (code == 0)
                                {
                                    added++;
                                    addedNames.Add(p.PortOrPath);
                                    addedNames.Add(p.Name);
                                }
                                else
                                {
                                    failed++;
                                }
                            }

                            string defaultStatus = "none";
                            if (!string.IsNullOrWhiteSpace(meta.DefaultPrinter))
                            {
                                var installedPrinters = RegistryProfileHelper.GetInstalledPrinterNames(opts.TargetProfile, log);
                                bool existsHere = installedPrinters.Contains(meta.DefaultPrinter) || addedNames.Contains(meta.DefaultPrinter);

                                if (existsHere)
                                {
                                    RegistryProfileHelper.SetDefaultPrinterInHive(opts.TargetProfile, meta.DefaultPrinter, log, opts.ConflictPolicy, replacedRoot);
                                    defaultStatus = meta.DefaultPrinter;
                                }
                                else
                                {
                                    defaultStatus = $"skipped '{meta.DefaultPrinter}' (not installed on this PC)";
                                    log.Warn(area, $"Default printer '{meta.DefaultPrinter}' from old PC is not installed on this PC; skipped setting ghost default printer.");
                                    result.HandoffReminders.Add($"Install local printer '{meta.DefaultPrinter}' (was default on {opts.Manifest.SourceMachineName}).");
                                }
                            }

                            if (netPrinters.Count > 0 || !string.IsNullOrWhiteSpace(meta.DefaultPrinter))
                            {
                                result.Steps.Add(new StepResult
                                {
                                    Name = "Printers",
                                    Outcome = failed > 0 ? StepOutcome.Warning : StepOutcome.Ok,
                                    FilesCopied = added,
                                    FilesFailed = failed,
                                    Detail = $"Per-machine printers: {added}/{netPrinters.Count}; default: {defaultStatus}"
                                });
                            }
                        }
                    }
                }
            }

            if (!opts.DryRun && !string.IsNullOrEmpty(replacedRoot) && Directory.Exists(replacedRoot))
                result.ReplacedBackupFolder = replacedRoot;

            swTotal.Stop();
            result.Elapsed = swTotal.Elapsed;
            result.FinalizeStatus(cancelled: false);

            if (opts.Manifest.BackedUpBrowsers.Any(b => b.IsChromium))
                result.HandoffReminders.Add("Sign into Chrome/Edge accounts (or import exported passwords CSV & delete the temporary CSV).");
            if (opts.Manifest.HasBookmarksHtml)
                result.HandoffReminders.Add(@"Universal HTML bookmark backups are available in Bookmarks_HTML\ if needed.");
            if (opts.RestoreDesktopLayout || opts.RestoreKeyboardLayouts || opts.RestoreNetworkDrives)
                result.HandoffReminders.Add("Sign out & sign back in (or restart PC) so Taskbar pins, keyboard layouts & mapped drives fully apply.");

            // IMPORTANT: Log SUMMARY BEFORE copying restore.log so restore.log always contains the final line!
            log.Info(area, $"=== {area.ToUpperInvariant()} SUMMARY: {result.SummaryLine} ===");

            if (!opts.DryRun)
            {
                try
                {
                    string restoreReportPath = IOPath.Combine(guard.CurrentRoot, "restore_report.html");
                    File.WriteAllText(restoreReportPath, ReportGeneratorService.GenerateRestoreHtml(opts, result), new UTF8Encoding(false));
                    if (result.Issues.Count > 0)
                        WriteIssuesFile(guard.CurrentRoot, result.Issues, "restore_issues.txt");
                    HistoryLogService.AppendEntry(new HistoryEntry
                    {
                        TimestampLocal = DateTime.Now,
                        Operation = "Restore",
                        SourcePc = opts.Manifest.SourceMachineName,
                        TargetPc = Environment.MachineName,
                        UserName = opts.TargetProfile.UserName,
                        TotalBytes = result.TotalBytesCopied,
                        FilesCopied = result.TotalFilesCopied + result.TotalFilesReplaced,
                        Errors = result.TotalFilesFailed,
                        Status = result.Status.ToString(),
                        Duration = result.Elapsed,
                        Note = opts.Manifest.Note
                    }, log);
                    await log.CopyCurrentLogToAsync(IOPath.Combine(guard.CurrentRoot, "restore.log"), ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    log.Warn("Restore", "Could not write restore_report.html / restore.log to backup folder (possibly read-only)", ex);
                }
            }

            tracker.SetStage($"{area} finished ({result.Status})", forceEmit: true);
            return result;
        }
        catch (OperationCanceledException)
        {
            swTotal.Stop();
            result.Elapsed = swTotal.Elapsed;
            result.FinalizeStatus(cancelled: true);
            log.Warn(area, $"=== {area.ToUpperInvariant()} CANCELLED: {result.SummaryLine} ===");
            if (!opts.DryRun)
            {
                try
                {
                    if (Directory.Exists(guard.CurrentRoot))
                        await log.CopyCurrentLogToAsync(IOPath.Combine(guard.CurrentRoot, "restore.log"), CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }
            throw;
        }
        finally
        {
            try
            {
                string extractParent = IOPath.GetFileName(tempExtract) == "data" ? IOPath.GetDirectoryName(tempExtract)! : tempExtract;
                ProcessHelper.DeleteDirectoryForce(extractParent, log);
            }
            catch { }
        }
    }

    private static async Task<CopyStats> RestoreTreeAsync(
        string srcRoot, string dstRoot, string relPrefix,
        PerformanceMode perfMode, ConflictPolicy policy, bool dryRun,
        string? replacedRoot, ProgressTracker? tracker, AppLog log, CancellationToken ct,
        DriveDisconnectGuard? guard = null,
        bool logSkipDetails = false,
        HashSet<string>? excludeFileNames = null,
        bool skipLnkFiles = false)
    {
        var fileItems = new List<(string, string, string, long)>();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            fileItems.Clear();
            string effectiveSrcRoot = guard?.RemapPath(srcRoot) ?? srcRoot;
            string extSrc = PathSecurity.ToExtendedPath(effectiveSrcRoot);

            try
            {
                if (Directory.Exists(extSrc))
                {
                    var stack = new Stack<string>();
                    stack.Push(effectiveSrcRoot);
                    while (stack.Count > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        string cur = stack.Pop();
                        var di = new DirectoryInfo(PathSecurity.ToExtendedPath(cur));
                        if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;

                        foreach (var f in di.EnumerateFiles())
                        {
                            if (ProfileScannerService.IsExcludedTransientFile(f.Name))
                                continue;
                            if (excludeFileNames != null && excludeFileNames.Contains(f.Name))
                                continue;
                            if (skipLnkFiles && ProfileScannerService.IsPublicDesktopSkippedFile(f.Name))
                                continue;

                            string cleanFull = PathSecurity.StripExtendedPrefix(f.FullName);
                            string rel = IOPath.GetRelativePath(effectiveSrcRoot, cleanFull);
                            string? safeDst = PathSecurity.SafeCombineUnderRoot(dstRoot, rel);
                            if (safeDst == null) continue;
                            fileItems.Add((cleanFull, safeDst, IOPath.Combine(relPrefix, rel), f.Length));
                        }
                        foreach (var d in di.EnumerateDirectories())
                        {
                            if ((d.Attributes & FileAttributes.ReparsePoint) == 0)
                                stack.Push(PathSecurity.StripExtendedPrefix(d.FullName));
                        }
                    }
                }
                break;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (guard != null)
            {
                if (await guard.HandlePossibleDisconnectAsync(effectiveSrcRoot, effectiveSrcRoot, ex, log, ct).ConfigureAwait(false))
                    continue;
                throw;
            }
        }

        return await FileCopyEngine.CopyFileListAsync(
            fileItems, perfMode, policy, replacedRoot,
            computeChecksums: false, dryRun: dryRun,
            stageName: relPrefix, tracker, log, ct, guard, logSkipDetails).ConfigureAwait(false);
    }

    private static async Task RestoreSubfolderIfExistsAsync(
        string src, string dst, string relPrefix, RestoreOptions opts,
        string? replacedRoot, CopyStats combined, AppLog log, CancellationToken ct)
    {
        if (!Directory.Exists(src)) return;
        var st = await RestoreTreeAsync(
            src, dst, relPrefix, opts.PerformanceMode, opts.ConflictPolicy, opts.DryRun,
            replacedRoot, null, log, ct, null, logSkipDetails: true).ConfigureAwait(false);

        combined.FilesCopied += st.FilesCopied;
        combined.FilesSkipped += st.FilesSkipped;
        combined.FilesReplaced += st.FilesReplaced;
        combined.FilesFailed += st.FilesFailed;
        combined.BytesCopied += st.BytesCopied;
        foreach (var iss in st.Issues) combined.Issues.Add(iss);
    }

    // ================= VERIFIED ARCHIVE OFFLOAD (USB -> SERVER/HDD) =================
    public static async Task<JobResult> OffloadBackupAsync(
        string sourceBackupFolder,
        string archiveDestinationRoot,
        bool deleteSourceAfterVerify,
        PerformanceMode perfMode,
        AppLog log,
        IProgress<TransferProgress>? progress,
        CancellationToken ct,
        Func<string, string, CancellationToken, Task<bool>>? onDriveDisconnected = null)
    {
        var swTotal = Stopwatch.StartNew();
        var result = new JobResult();

        string folderName = IOPath.GetFileName(sourceBackupFolder.TrimEnd('\\'));
        string destFolder = IOPath.Combine(archiveDestinationRoot, folderName);
        result.OutputPath = destFolder;

        if (PathSecurity.IsPathSameOrUnder(destFolder, sourceBackupFolder))
            throw new InvalidOperationException("Archive destination cannot be inside the source backup folder.");

        log.Info("Offload", $"Starting archive offload: '{sourceBackupFolder}' -> '{destFolder}' (DeleteSource={deleteSourceAfterVerify})");

        Directory.CreateDirectory(destFolder);
        var guard = new DriveDisconnectGuard(destFolder, onDriveDisconnected);

        var (srcBytes, srcFileCount) = ProfileScannerService.GetDirectoryStatsFast(sourceBackupFolder);
        var tracker = new ProgressTracker(srcBytes, srcFileCount, progress, log);
        tracker.SetStage($"Transferring {folderName}...");

        var copyList = new List<(string, string, string, long)>();
        var stack = new Stack<string>();
        stack.Push(sourceBackupFolder);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string cur = stack.Pop();
            var di = new DirectoryInfo(PathSecurity.ToExtendedPath(cur));
            if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;

            foreach (var f in di.EnumerateFiles())
            {
                if (ProfileScannerService.IsExcludedTransientFile(f.Name)) continue;
                string clean = PathSecurity.StripExtendedPrefix(f.FullName);
                string rel = IOPath.GetRelativePath(sourceBackupFolder, clean);
                copyList.Add((clean, IOPath.Combine(destFolder, rel), rel, f.Length));
            }
            foreach (var d in di.EnumerateDirectories())
                stack.Push(PathSecurity.StripExtendedPrefix(d.FullName));
        }

        var copyStats = await FileCopyEngine.CopyFileListAsync(
            copyList, perfMode, ConflictPolicy.OverwriteOlder,
            replacedBackupRoot: null, computeChecksums: false, dryRun: false,
            stageName: "Offload", tracker, log, ct, guard).ConfigureAwait(false);

        destFolder = guard.CurrentRoot;
        result.OutputPath = destFolder;
        MergeStats(result, copyStats, null, "Transfer Files", swTotal.Elapsed, log, "Offload");

        bool verified = false;
        if (copyStats.FilesFailed == 0)
        {
            tracker.SetStage("Verifying transferred backup on archive...");
            var (dstBytes, dstFileCount) = ProfileScannerService.GetDirectoryStatsFast(destFolder);
            bool sizeMatch = dstFileCount >= srcFileCount && dstBytes == srcBytes;

            if (File.Exists(IOPath.Combine(destFolder, "checksums.sha256")))
            {
                var verify = await FileCopyEngine.VerifyBackupAsync(destFolder, progress, log, ct).ConfigureAwait(false);
                verified = verify.IsValid && sizeMatch;
                foreach (var iss in verify.Issues) result.Issues.Add(iss);
                result.Steps.Add(new StepResult
                {
                    Name = "SHA-256 Archive Verification",
                    Outcome = verified ? StepOutcome.Ok : StepOutcome.Failed,
                    Detail = verified
                        ? FormattableString.Invariant($"All {verify.Passed:N0}/{verify.TotalChecked:N0} SHA-256 hashes & byte totals match")
                        : FormattableString.Invariant($"Mismatch: {verify.Missing} missing, {verify.Corrupted} corrupted, sizeMatch={sizeMatch}")
                });
            }
            else
            {
                verified = sizeMatch;
                result.Steps.Add(new StepResult
                {
                    Name = "Size & Count Verification",
                    Outcome = verified ? StepOutcome.Ok : StepOutcome.Failed,
                    Detail = FormattableString.Invariant($"Source: {srcFileCount:N0} files ({HeavyFileInfo.FormatSize(srcBytes)}) vs Archive: {dstFileCount:N0} files ({HeavyFileInfo.FormatSize(dstBytes)})")
                });
            }
        }

        if (deleteSourceAfterVerify)
        {
            if (verified)
            {
                tracker.SetStage("Cleaning source from USB...");
                log.Info("Offload", $"Verification passed 100%. Deleting USB copy: {sourceBackupFolder}");
                ProcessHelper.DeleteDirectoryForce(sourceBackupFolder, log);
                result.Steps.Add(new StepResult { Name = "Clean USB Source", Outcome = StepOutcome.Ok, Detail = "Removed from USB after verified transfer" });
            }
            else
            {
                log.Error("Offload", "Archive verification FAILED. Source backup on USB was KEPT untouched.");
                result.Steps.Add(new StepResult { Name = "Clean USB Source", Outcome = StepOutcome.Failed, Detail = "Aborted deletion because verification failed" });
            }
        }

        swTotal.Stop();
        result.Elapsed = swTotal.Elapsed;
        result.FinalizeStatus(cancelled: false);
        log.Info("Offload", $"=== OFFLOAD SUMMARY: {result.SummaryLine} ===");
        return result;
    }

    private static void MergeStats(
        JobResult job, CopyStats stats, Dictionary<string, string>? checksumsTarget,
        string stepName, TimeSpan duration, AppLog log, string logArea, bool skipIfZero = false)
    {
        job.TotalFilesCopied += stats.FilesCopied;
        job.TotalFilesSkipped += stats.FilesSkipped;
        job.TotalFilesReplaced += stats.FilesReplaced;
        job.TotalFilesFailed += stats.FilesFailed;
        job.TotalBytesCopied += stats.BytesCopied;

        foreach (var iss in stats.Issues)
            job.Issues.Add(iss);

        if (checksumsTarget != null)
        {
            foreach (var kv in stats.Checksums)
                checksumsTarget[kv.Key] = kv.Value;
        }

        if (skipIfZero && stats.FilesCopied == 0 && stats.FilesSkipped == 0 && stats.FilesReplaced == 0 && stats.FilesFailed == 0)
        {
            job.Steps.Add(new StepResult { Name = stepName, Outcome = StepOutcome.Skipped, Detail = "No files found", Duration = duration });
            return;
        }

        var outcome = stats.FilesFailed > 0
            ? (stats.FilesCopied + stats.FilesReplaced + stats.FilesSkipped > 0 ? StepOutcome.Warning : StepOutcome.Failed)
            : StepOutcome.Ok;

        string detail = FormattableString.Invariant($"{HeavyFileInfo.FormatSize(stats.BytesCopied)} in {duration:mm\\:ss}");
        job.Steps.Add(new StepResult
        {
            Name = stepName,
            Outcome = outcome,
            FilesCopied = stats.FilesCopied,
            FilesSkipped = stats.FilesSkipped,
            FilesReplaced = stats.FilesReplaced,
            FilesFailed = stats.FilesFailed,
            BytesProcessed = stats.BytesCopied,
            Duration = duration,
            Detail = detail
        });

        string stepLog = FormattableString.Invariant(
            $"Step '{stepName}' -> {outcome} | Copied: {stats.FilesCopied:N0}, Replaced: {stats.FilesReplaced:N0}, Skipped: {stats.FilesSkipped:N0}, Failed: {stats.FilesFailed:N0} ({detail})");

        if (outcome == StepOutcome.Failed) log.Error(logArea, stepLog);
        else if (outcome == StepOutcome.Warning) log.Warn(logArea, stepLog);
        else log.Info(logArea, stepLog);
    }

    private static void WriteIssuesFile(string dir, List<FileIssue> issues, string fileName = "issues.txt")
    {
        try
        {
            var lines = new List<string>
            {
                $"ProfileMigrate Issues Report — {DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}",
                $"Total issues: {issues.Count}",
                new string('-', 72)
            };
            foreach (var iss in issues)
                lines.Add($"[{iss.Stage}] {iss.Path}  =>  {iss.Reason}");

            File.WriteAllLines(IOPath.Combine(dir, fileName), lines, new UTF8Encoding(false));
        }
        catch { }
    }

    private static void LogJobHeader(AppLog log, string jobName, UserProfileInfo profile, string path, string extra)
    {
        log.Info(jobName, "================================================================");
        log.Info(jobName, $"Job: {jobName} | ProfileMigrate v{UpdateService.CurrentVersion}");
        log.Info(jobName, $"PC: {Environment.MachineName} | OS: {Environment.OSVersion} | ProcessUser: {Environment.UserName} | Elevated: {ProcessHelper.IsElevated()}");
        log.Info(jobName, $"Profile: {profile.UserName} ({profile.AccountName}) | DesktopUser: {profile.IsDesktopSessionProfile} | SID: {profile.Sid ?? "unknown"} | Path: {profile.ProfilePath}");
        log.Info(jobName, $"Target/Source Path: {path}");
        log.Info(jobName, $"Options: {extra}");
        log.Info(jobName, "================================================================");
    }
}
