using System.Windows.Media;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;
using ProfileMigrate.Models;
using ProfileMigrate.Services;
using IOPath = System.IO.Path;

namespace ProfileMigrate;

public partial class MainWindow : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private AppSettings _settings = new();
    private List<UserProfileInfo> _profiles = new();
    private readonly ObservableCollection<BrowserDetection> _detectedBrowsers = new();
    private readonly ObservableCollection<string> _customFolders = new();
    private readonly ObservableCollection<AppInstallItem> _installApps = new();
    private readonly ObservableCollection<FlashBackupItem> _flashBackups = new();

    private BackupScanPlan? _cachedScanPlan;
    private BackupManifest? _loadedRestoreManifest;
    private CancellationTokenSource? _cts;
    private Task? _activeJobTask;
    private bool _isBusy;
    private bool _isClosingConfirmed;
    private bool _logCollapsed;
    private double _savedLogHeight = 185;

    // Batched UI log + 1-second Elapsed timer
    private readonly ConcurrentQueue<(LogLevel Level, string Line)> _pendingUiLog = new();
    private readonly List<(LogLevel Level, string Line)> _uiLogHistory = new();
    private readonly DispatcherTimer _uiLogTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer _elapsedTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch _jobStopwatch = new();
    private TransferProgress? _lastProgress;
    private DiskHealthSummary? _lastDiskHealth;
    private int _diskHealthRefreshInFlight;
    private bool _suppressSettingsSave = true;

    public MainWindow()
    {
        InitializeComponent();
        ItemsBrowsers.ItemsSource = _detectedBrowsers;
        LstCustomFolders.ItemsSource = _customFolders;
        ItemsApps.ItemsSource = _installApps;
        LstFlashBackups.ItemsSource = _flashBackups;
        CmbRestoreQuickPick.ItemsSource = _flashBackups;

        App.Log.LineWritten += OnAppLogWritten;
        _uiLogTimer.Tick += (_, _) => FlushUiLog();
        _uiLogTimer.Start();

        _elapsedTimer.Tick += (_, _) => UpdateElapsedTicker();

        SourceInitialized += (_, _) => ApplyDarkTitleBar();
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private void ApplyDarkTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int dark = 1;
            if (DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
        }
        catch { }
    }

    private void OnAppLogWritten(LogLevel level, string line)
    {
        if (level >= LogLevel.Info)
            _pendingUiLog.Enqueue((level, line));
    }

    private void FlushUiLog()
    {
        if (_pendingUiLog.IsEmpty) return;

        bool errorsOnly = ChkLogErrorsOnly.IsChecked == true;
        var sb = new StringBuilder();

        for (int i = 0; i < 400 && _pendingUiLog.TryDequeue(out var item); i++)
        {
            _uiLogHistory.Add(item);
            if (!errorsOnly || item.Level >= LogLevel.Warn)
                sb.AppendLine(item.Line);
        }

        if (_uiLogHistory.Count > 2500)
            _uiLogHistory.RemoveRange(0, _uiLogHistory.Count - 2000);

        if (sb.Length > 0)
        {
            if (TxtLog.Text.Length > 180_000)
                TxtLog.Text = TxtLog.Text[^120_000..];
            TxtLog.AppendText(sb.ToString());
            TxtLog.ScrollToEnd();
        }
    }

    private void RebuildFilteredLogView()
    {
        bool errorsOnly = ChkLogErrorsOnly.IsChecked == true;
        var sb = new StringBuilder();
        foreach (var (level, line) in _uiLogHistory)
        {
            if (!errorsOnly || level >= LogLevel.Warn)
                sb.AppendLine(line);
        }
        TxtLog.Text = sb.ToString();
        TxtLog.ScrollToEnd();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _settings = SettingsService.LoadSettings(App.Log);
        TxtVersionBadge.Text = $"v{UpdateService.CurrentVersion}";
        Title = $"ProfileMigrate v{UpdateService.CurrentVersion} — Windows Profile Backup & Migration";
        TxtHeaderInfo.Text = $"PC: {Environment.MachineName}  |  Session: {Environment.UserName}  |  Elevated: {(ProcessHelper.IsElevated() ? "Yes" : "No")}  |  App Dir: {SettingsService.AppDir}";

        _suppressSettingsSave = true;
        CmbPerfMode.SelectedIndex = _settings.PerformanceMode switch
        {
            PerformanceMode.Eco => 1,
            PerformanceMode.Fast => 2,
            _ => 0
        };
        ChkVerboseFileLog.IsChecked = _settings.VerboseFileLogging;
        ChkSoundNotify.IsChecked = _settings.EnableCompletionSound;
        App.Log.VerboseFileLogging = _settings.VerboseFileLogging;
        _suppressSettingsSave = false;

        RefreshDestinationCombo();
        TxtArchiveDest.Text = _settings.LastArchiveDestination;

        // Async non-blocking startup scan!
        TxtProgressStatus.Text = "Scanning profiles, installers and USB backups...";
        await RefreshAllDataAsync();
        TxtProgressStatus.Text = "Idle";

        if (_settings.AutoCheckUpdates)
            await CheckForUpdatesFlowAsync(silentIfUpToDate: true);
    }

    private async void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isBusy || _isClosingConfirmed)
        {
            App.Log.LineWritten -= OnAppLogWritten;
            _uiLogTimer.Stop();
            _elapsedTimer.Stop();
            return;
        }

        e.Cancel = true;
        var res = MessageBox.Show(
            "An operation is currently running. Closing mid-job may leave incomplete files.\n\nCancel the running job and wait for clean shutdown?",
            "Operation in Progress", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (res != MessageBoxResult.Yes) return;

        App.Log.Warn("Shutdown", "User requested window close during active job; cancelling cleanly...");
        _cts?.Cancel();
        if (_activeJobTask != null)
        {
            try { await _activeJobTask.WaitAsync(TimeSpan.FromSeconds(15)); }
            catch { }
        }

        _isClosingConfirmed = true;
        Close();
    }

    private async Task RefreshAllDataAsync()
    {
        var profilesTask = Task.Run(() => ProfileScannerService.GetUserProfiles(App.Log));
        var appsTask = Task.Run(() =>
        {
            var items = SettingsService.LoadInstallApps(App.Log);
            foreach (var app in items)
            {
                if (SoftwareInstallerService.FindLocalInstaller(app) != null)
                {
                    app.Status = "Local Ready";
                    app.StatusCategory = "Info";
                }
            }
            return items;
        });
        var flashTask = Task.Run(() => ScanFlashBackups());

        await Task.WhenAll(profilesTask, appsTask, flashTask);

        _profiles = await profilesTask;
        CmbSourceProfile.ItemsSource = _profiles;
        CmbTargetProfile.ItemsSource = _profiles;
        if (_profiles.Count > 0)
        {
            CmbSourceProfile.SelectedIndex = 0;
            CmbTargetProfile.SelectedIndex = 0;
        }

        var desktopProf = _profiles.FirstOrDefault(p => p.IsDesktopSessionProfile);
        string sessionLabel = (desktopProf != null && !desktopProf.IsCurrentSessionProfile)
            ? $"Desktop User: {desktopProf.UserName} (Elevated Admin: {Environment.UserName})"
            : $"Session: {Environment.UserName}";
        TxtHeaderInfo.Text = $"PC: {Environment.MachineName}  |  {sessionLabel}  |  Elevated: {(ProcessHelper.IsElevated() ? "Yes" : "No")}  |  App Dir: {SettingsService.AppDir}";

        _installApps.Clear();
        foreach (var app in await appsTask)
            _installApps.Add(app);

        ApplyFlashBackupsUi(await flashTask);
        await UpdateDestinationSpaceAndBitLockerAsync();
        _ = RefreshDiskHealthAsync();
    }

    private (DriveInfo? Drive, List<FlashBackupItem> Backups) ScanFlashBackups()
    {
        DriveInfo? driveInfo = null;
        try
        {
            string? root = IOPath.GetPathRoot(SettingsService.AppDir);
            if (!string.IsNullOrEmpty(root))
            {
                var di = new DriveInfo(root);
                if (di.IsReady) driveInfo = di;
            }
        }
        catch (Exception ex)
        {
            App.Log.Debug("USB", $"Could not read app drive info: {ex.Message}");
        }

        var items = new List<FlashBackupItem>();
        if (!Directory.Exists(SettingsService.DefaultBackupsDir))
            return (driveInfo, items);

        foreach (var dir in Directory.GetDirectories(SettingsService.DefaultBackupsDir))
        {
            string manifestPath = IOPath.Combine(dir, "manifest.json");
            var item = new FlashBackupItem
            {
                FolderName = IOPath.GetFileName(dir),
                FullPath = dir,
                CreatedAt = Directory.GetCreationTime(dir),
                MachineName = IOPath.GetFileName(dir),
                HasReport = File.Exists(IOPath.Combine(dir, "report.html")),
                HasChecksums = File.Exists(IOPath.Combine(dir, "checksums.sha256")),
                IsEncrypted = File.Exists(IOPath.Combine(dir, "AppData_Bundle.zip.enc"))
            };

            if (File.Exists(manifestPath))
            {
                try
                {
                    var m = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(manifestPath), SettingsService.JsonOptions);
                    if (m != null)
                    {
                        item.CreatedAt = m.CreatedAt;
                        item.MachineName = m.SourceMachineName;
                        item.UserName = m.SourceUserName;
                        item.Note = m.Note;
                        item.Status = m.Status;
                        item.IsEncrypted = m.IsBundleEncrypted || item.IsEncrypted;
                        item.SizeBytes = m.EstimatedSizeBytes > 0
                            ? m.EstimatedSizeBytes
                            : ProfileScannerService.GetDirectoryStatsFast(dir).TotalBytes;
                    }
                }
                catch (Exception ex)
                {
                    App.Log.Warn("USB", $"Could not parse manifest.json in {dir}", ex);
                }
            }
            else
            {
                item.SizeBytes = ProfileScannerService.GetDirectoryStatsFast(dir).TotalBytes;
            }

            item.IsOldWarning = item.AgeDays >= _settings.OldBackupWarnDays;
            items.Add(item);
        }

        return (driveInfo, items.OrderByDescending(i => i.CreatedAt).ToList());
    }

    private void ApplyFlashBackupsUi((DriveInfo? Drive, List<FlashBackupItem> Backups) data)
    {
        if (data.Drive != null)
        {
            long used = data.Drive.TotalSize - data.Drive.AvailableFreeSpace;
            double pct = data.Drive.TotalSize > 0 ? (used * 100.0 / data.Drive.TotalSize) : 0;
            PbFlashUsage.Value = pct;
            TxtFlashDriveTitle.Text = $"CURRENT DRIVE: {data.Drive.Name} ({data.Drive.VolumeLabel}, {data.Drive.DriveFormat})";
            TxtFlashDriveSpace.Text = $"Used {HeavyFileInfo.FormatSize(used)} of {HeavyFileInfo.FormatSize(data.Drive.TotalSize)}  |  Free: {HeavyFileInfo.FormatSize(data.Drive.AvailableFreeSpace)}";
            TxtUsbFreeBadge.Text = $"Drive {data.Drive.Name} Free: {HeavyFileInfo.FormatSize(data.Drive.AvailableFreeSpace)}";
        }
        else
        {
            TxtUsbFreeBadge.Text = "Drive Free: N/A";
        }

        _flashBackups.Clear();
        int oldCount = 0;
        foreach (var b in data.Backups)
        {
            _flashBackups.Add(b);
            if (b.IsOldWarning) oldCount++;
        }

        TxtOldBackupWarn.Text = oldCount > 0
            ? $"({oldCount} backup(s) older than {_settings.OldBackupWarnDays} days contain personal data — offload & clean!)"
            : "";
    }

    private void RefreshDestinationCombo()
    {
        CmbBackupDest.Items.Clear();
        if (!_settings.RecentDestinations.Contains(SettingsService.DefaultBackupsDir, StringComparer.OrdinalIgnoreCase))
            _settings.RecentDestinations.Insert(0, SettingsService.DefaultBackupsDir);

        foreach (var path in _settings.RecentDestinations)
            CmbBackupDest.Items.Add(path);

        CmbBackupDest.Text = string.IsNullOrWhiteSpace(_settings.LastBackupDestination)
            ? SettingsService.DefaultBackupsDir
            : _settings.LastBackupDestination;
    }

    private PerformanceMode SelectedPerfMode => CmbPerfMode.SelectedIndex switch
    {
        1 => PerformanceMode.Eco,
        2 => PerformanceMode.Fast,
        _ => PerformanceMode.Auto
    };

    private void CmbPerfMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        _settings.PerformanceMode = SelectedPerfMode;
        SettingsService.SaveSettings(_settings, App.Log);
    }

    // ================= UPDATES =================
    private async void BtnCheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        await CheckForUpdatesFlowAsync(silentIfUpToDate: false);
    }

    private async Task CheckForUpdatesFlowAsync(bool silentIfUpToDate)
    {
        if (!silentIfUpToDate)
            App.Log.Info("Update", $"Checking GitHub releases ({_settings.GitHubRepo})...");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var res = await UpdateService.CheckForUpdatesAsync(_settings.GitHubRepo, App.Log, cts.Token);

        if (!string.IsNullOrEmpty(res.ErrorMessage))
        {
            if (!silentIfUpToDate)
            {
                App.Log.Warn("Update", res.ErrorMessage);
                MessageBox.Show($"Could not check for updates:\n{res.ErrorMessage}", "Updates", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            return;
        }

        if (!res.IsUpdateAvailable)
        {
            if (!silentIfUpToDate)
            {
                App.Log.Info("Update", $"Already up to date (v{res.CurrentVersion}).");
                MessageBox.Show($"You are already running the latest version (v{res.CurrentVersion}).", "Up to Date", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            return;
        }

        App.Log.Info("Update", $"New version available: v{res.LatestVersion} (current: v{res.CurrentVersion}).");
        string notes = string.IsNullOrWhiteSpace(res.ReleaseNotes) ? "" : $"\n\nRelease notes:\n{res.ReleaseNotes}";
        if (notes.Length > 450) notes = notes[..450] + "...";

        if (string.IsNullOrEmpty(res.DownloadUrl))
        {
            var openRes = MessageBox.Show(
                $"ProfileMigrate v{res.LatestVersion} is available (current: v{res.CurrentVersion}).{notes}\n\nOpen the GitHub release page?",
                "Update Available", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (openRes == MessageBoxResult.Yes && !string.IsNullOrEmpty(res.ReleasePageUrl))
                OpenFileInShell(res.ReleasePageUrl);
            return;
        }

        var ans = MessageBox.Show(
            $"ProfileMigrate v{res.LatestVersion} is available (current: v{res.CurrentVersion}).{notes}\n\nDownload, verify SHA-256, and install update now?",
            "Update Available", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (ans != MessageBoxResult.Yes) return;

        var token = BeginJob("Downloading update...");
        try
        {
            var prog = CreateUiProgress();
            _activeJobTask = UpdateService.DownloadAndApplyUpdateAsync(res, App.Log, prog, token);
            await _activeJobTask;
            _isClosingConfirmed = true;
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            App.Log.Error("Update", "Failed to apply update", ex);
            MessageBox.Show($"Failed to apply update:\n{ex.Message}", "Update Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndJob(JobStatus.Completed);
        }
    }

    // ================= TAB 1: BACKUP =================
    private void CmbSourceProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _cachedScanPlan = null;
        ResetFolderSizeLabels();
        _detectedBrowsers.Clear();

        if (CmbSourceProfile.SelectedItem is not UserProfileInfo prof) return;

        var browsers = ProfileScannerService.DetectBrowsers(prof.ProfilePath, App.Log);
        foreach (var b in browsers)
            _detectedBrowsers.Add(b);

        TxtNoBrowsers.Visibility = browsers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ChkOneDriveLocal.Content = prof.HasOneDrive
            ? $"Include local OneDrive folder ({IOPath.GetFileName(prof.OneDrivePath)})"
            : "Include local OneDrive folder (not found)";
        ChkOneDriveLocal.IsEnabled = prof.HasOneDrive;
        if (!prof.HasOneDrive) ChkOneDriveLocal.IsChecked = false;
        TxtEstimateSummary.Text = "Click 'Calculate Size' to inspect per-folder sizes and cache scan.";
    }

    private void ResetFolderSizeLabels()
    {
        ChkDesktop.Content = "Desktop";
        ChkDocuments.Content = "Documents";
        ChkDownloads.Content = "Downloads";
        ChkPictures.Content = "Pictures";
        ChkVideos.Content = "Videos";
        ChkMusic.Content = "Music";
    }

    private void ApplyPerFolderSizeLabels(BackupScanPlan plan)
    {
        string Label(string name) => plan.CategorySizes.TryGetValue(name, out var bytes) && bytes > 0
            ? $"{name} ({HeavyFileInfo.FormatSize(bytes)})"
            : name;

        ChkDesktop.Content = Label("Desktop");
        ChkDocuments.Content = Label("Documents");
        ChkDownloads.Content = Label("Downloads");
        ChkPictures.Content = Label("Pictures");
        ChkVideos.Content = Label("Videos");
        ChkMusic.Content = Label("Music");
    }

    private async Task UpdateDestinationSpaceAndBitLockerAsync()
    {
        string path = CmbBackupDest.Text?.Trim() ?? "";
        TxtBitLockerWarn.Visibility = Visibility.Collapsed;

        if (string.IsNullOrWhiteSpace(path))
        {
            TxtDestSpaceInfo.Text = "Please specify a destination folder.";
            return;
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            TxtDestSpaceInfo.Text = "Network share (UNC) — writing directly to server, bypassing USB.";
            return;
        }

        var (spaceText, bitLocker) = await Task.Run(async () =>
        {
            string info = "Free space: unable to read drive info (check path).";
            try
            {
                string? root = IOPath.GetPathRoot(path);
                if (!string.IsNullOrEmpty(root))
                {
                    var di = new DriveInfo(root);
                    if (di.IsReady)
                    {
                        string warn = string.Equals(di.DriveFormat, "FAT32", StringComparison.OrdinalIgnoreCase)
                            ? "  [WARNING: FAT32 cannot store files >= 4 GB!]"
                            : "";
                        info = $"Drive {di.Name} ({di.DriveFormat}) — Free: {HeavyFileInfo.FormatSize(di.AvailableFreeSpace)} of {HeavyFileInfo.FormatSize(di.TotalSize)}{warn}";
                    }
                }
            }
            catch { }

            bool? bl = await ProcessHelper.IsDriveBitLockerProtectedAsync(path, App.Log);
            return (info, bl);
        });

        TxtDestSpaceInfo.Text = spaceText;
        if (bitLocker == false)
        {
            TxtBitLockerWarn.Text = "Security notice: Destination drive is not BitLocker-protected. Consider setting a bundle passphrase for sensitive user profiles.";
            TxtBitLockerWarn.Visibility = Visibility.Visible;
        }
    }

    private async void CmbBackupDest_LostFocus(object sender, RoutedEventArgs e)
        => await UpdateDestinationSpaceAndBitLockerAsync();

    private async void CmbBackupDest_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        if (e.AddedItems.Count > 0 && e.AddedItems[0] is string picked)
            CmbBackupDest.Text = picked;
        await UpdateDestinationSpaceAndBitLockerAsync();
    }

    private async void BtnBrowseBackupDest_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder("Select Backup Destination Folder", CmbBackupDest.Text);
        if (path != null)
        {
            CmbBackupDest.Text = path;
            await UpdateDestinationSpaceAndBitLockerAsync();
        }
    }

    private void BtnAddCustomFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder("Select Custom Folder to Include", null);
        if (path != null && !_customFolders.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            _customFolders.Add(path);
            _cachedScanPlan = null;
        }
    }

    private void BtnRemoveCustomFolder_Click(object sender, RoutedEventArgs e)
    {
        if (LstCustomFolders.SelectedItem is string s)
        {
            _customFolders.Remove(s);
            _cachedScanPlan = null;
        }
    }

    private void LstCustomFolders_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void LstCustomFolders_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] dropped) return;
        foreach (var path in dropped)
        {
            if (Directory.Exists(path) && !_customFolders.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                _customFolders.Add(path);
                _cachedScanPlan = null;
            }
        }
    }

    private async void BtnCloseBrowsers_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var activeProfile = MainTabs.SelectedIndex == 1
            ? CmbTargetProfile.SelectedItem as UserProfileInfo
            : CmbSourceProfile.SelectedItem as UserProfileInfo;

        string? sid = activeProfile?.Sid;
        var running = ProcessHelper.FindRunningTargetProcesses(sid);
        if (running.Count == 0)
        {
            App.Log.Info("Process", "No running browser or Outlook processes found for the selected user.");
            return;
        }

        var ans = MessageBox.Show(
            $"Close running apps for '{activeProfile?.UserName ?? "current user"}': {string.Join(", ", running)}?\n\nUnsaved work in open tabs or Outlook drafts may be lost if they do not close gracefully within 10 seconds.",
            "Close Applications", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ans != MessageBoxResult.Yes) return;

        var token = BeginJob("Closing user browsers and Outlook gracefully...");
        try
        {
            var (graceful, killed) = await ProcessHelper.CloseTargetProcessesGracefullyAsync(sid, App.Log, 10, token);
            App.Log.Info("Process", $"Closed gracefully: {graceful}, force-closed: {killed}.");
        }
        finally
        {
            EndJob(JobStatus.Completed);
        }
    }

    private async void BtnRefreshAll_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        _cachedScanPlan = null;
        TxtProgressStatus.Text = "Refreshing...";
        await RefreshAllDataAsync();
        TxtProgressStatus.Text = "Idle";
        App.Log.Info("UI", "Refreshed profiles, installers, and USB backups.");
    }

    private void BtnOpenBrowserPasswords_Click(object sender, RoutedEventArgs e)
    {
        var chromium = _detectedBrowsers.FirstOrDefault(b => b.IsSelected && b.IsChromium && !string.IsNullOrEmpty(b.PasswordManagerUrl));
        if (chromium == null)
        {
            MessageBox.Show("No selected Chromium browser found.", "Password Manager", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo { FileName = chromium.ProcessName, Arguments = chromium.PasswordManagerUrl, UseShellExecute = true });
            App.Log.Info("Browser", $"Opened password manager for {chromium.Name}: {chromium.PasswordManagerUrl}");
        }
        catch
        {
            Clipboard.SetText(chromium.PasswordManagerUrl!);
            MessageBox.Show($"Password manager URL copied to clipboard:\n{chromium.PasswordManagerUrl}\n\nPaste it into {chromium.Name}'s address bar and export passwords to CSV.", "Export Passwords", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private BackupOptions BuildBackupOptions()
    {
        return new BackupOptions
        {
            SourceProfile = (UserProfileInfo)CmbSourceProfile.SelectedItem,
            DestinationRoot = CmbBackupDest.Text.Trim(),
            Note = TxtBackupNote.Text.Trim(),
            PerformanceMode = SelectedPerfMode,
            BundlePassphrase = string.IsNullOrEmpty(PwdBackupPassphrase.Password) ? null : PwdBackupPassphrase.Password,
            IncludeDesktop = ChkDesktop.IsChecked == true,
            IncludeDocuments = ChkDocuments.IsChecked == true,
            IncludeDownloads = ChkDownloads.IsChecked == true,
            IncludePictures = ChkPictures.IsChecked == true,
            IncludeVideos = ChkVideos.IsChecked == true,
            IncludeMusic = ChkMusic.IsChecked == true,
            IncludeOneDriveLocal = ChkOneDriveLocal.IsChecked == true && ChkOneDriveLocal.IsEnabled,
            SkipCloudOnlyOneDrive = ChkSkipCloudOneDrive.IsChecked == true,
            CustomFolders = _customFolders.ToList(),
            SelectedBrowsers = _detectedBrowsers.ToList(),
            IncludeOfficeSettings = ChkOfficeSettings.IsChecked == true,
            IncludeOutlookPst = ChkOutlookPst.IsChecked == true,
            IncludeQuickAccess = ChkQuickAccess.IsChecked == true,
            IncludeExtras = ChkExtras.IsChecked == true,
            IncludeWallpaper = ChkWallpaper.IsChecked == true,
            IncludeDesktopLayout = ChkDesktopLayout.IsChecked == true,
            IncludePublicDesktop = ChkPublicDesktop.IsChecked == true,
            VerifyAfterBackup = ChkVerifyAfterBackup.IsChecked == true,
            IncludeWifiProfiles = ChkWifi.IsChecked == true,
            IncludeSystemMetaAndReport = ChkReport.IsChecked == true,
            CachedPlan = _cachedScanPlan,
            OnDriveDisconnected = HandleDriveDisconnectedUiAsync
        };
    }

    private async void BtnEstimate_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || CmbSourceProfile.SelectedItem == null) return;
        var opts = BuildBackupOptions();
        var token = BeginJob($"Scanning files for {opts.SourceProfile.UserName}...", indeterminate: true);
        TxtEstimateSummary.Text = "Scanning folders...";

        try
        {
            _activeJobTask = Task.Run(() => ProfileScannerService.BuildBackupScanPlan(opts, App.Log, token), token);
            var plan = await (Task<BackupScanPlan>)_activeJobTask;
            _cachedScanPlan = plan;

            ApplyPerFolderSizeLabels(plan);
            string cloudNote = plan.SkippedCloudOnlyCount > 0 ? FormattableString.Invariant($" | {plan.SkippedCloudOnlyCount:N0} cloud-only skipped") : "";
            TxtEstimateSummary.Text = FormattableString.Invariant($"Estimated: {HeavyFileInfo.FormatSize(plan.TotalBytes)} ({plan.TotalFiles:N0} files, >500 MB: {plan.HeavyFiles.Count}{cloudNote}) — cached for instant start!");
            App.Log.Info("Scan", FormattableString.Invariant($"Scan complete: {HeavyFileInfo.FormatSize(plan.TotalBytes)} across {plan.TotalFiles:N0} files."));

            if (plan.HeavyFiles.Count > 0)
            {
                App.Log.Info("Scan", "--- Large files detected (>500 MB) ---");
                foreach (var h in plan.HeavyFiles)
                    App.Log.Info("Scan", $"  {h.DisplaySize,-10}  {h.FullPath}");
            }
            EndJob(JobStatus.Completed);
        }
        catch (OperationCanceledException)
        {
            TxtEstimateSummary.Text = "Calculation cancelled.";
            App.Log.Warn("Scan", "Size scan cancelled.");
            EndJob(JobStatus.Cancelled);
        }
        catch (Exception ex)
        {
            App.Log.Error("Scan", "Size scan failed", ex);
            EndJob(JobStatus.Failed);
        }
    }

    private async void BtnStartBackup_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || CmbSourceProfile.SelectedItem is not UserProfileInfo sourceProf) return;

        string dest = CmbBackupDest.Text.Trim();
        if (string.IsNullOrWhiteSpace(dest))
        {
            MessageBox.Show("Please specify a backup destination folder.", "Missing Destination", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string pass1 = PwdBackupPassphrase.Password;
        string pass2 = PwdBackupPassphraseConfirm.Password;
        if (!string.IsNullOrEmpty(pass1) || !string.IsNullOrEmpty(pass2))
        {
            if (pass1.Length < 12)
            {
                MessageBox.Show("Bundle encryption passphrase must be at least 12 characters long (or leave both fields empty for an unencrypted bundle).", "Weak Passphrase", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!string.Equals(pass1, pass2, StringComparison.Ordinal))
            {
                MessageBox.Show("Bundle encryption passphrases do not match! Please re-enter both fields carefully.", "Passphrase Mismatch", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        if (!ConfirmIfDifferentFromDesktopUser(sourceProf, "backup from"))
            return;

        if (!ConfirmBatteryIfLow("backup"))
            return;

        if (_cachedScanPlan != null)
        {
            var (hasSpace, freeBytes, reqBytes) = PowerAndStorageGuard.CheckFreeSpace(dest, _cachedScanPlan.TotalBytes);
            if (!hasSpace)
            {
                var spAns = MessageBox.Show(
                    $"Destination drive may not have enough free space!\n\n" +
                    $"Available: {HeavyFileInfo.FormatSize(freeBytes)}\n" +
                    $"Estimated needed (with safety margin): {HeavyFileInfo.FormatSize(reqBytes)}\n\n" +
                    $"Continue anyway?",
                    "Low Disk Space Warning", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (spAns != MessageBoxResult.Yes) return;
            }
        }

        // Check running browsers / Outlook for selected user only!
        var running = ProcessHelper.FindRunningTargetProcesses(sourceProf.Sid);
        if (running.Count > 0)
        {
            var ans = MessageBox.Show(
                $"Running processes for '{sourceProf.UserName}': {string.Join(", ", running)}.\n\nGracefully close them before backup so Outlook .pst and browser files are not locked?\n(Unsaved work may be lost if an app refuses to close within 10 seconds.)",
                "Running Applications", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (ans == MessageBoxResult.Cancel) return;
            if (ans == MessageBoxResult.Yes)
            {
                var closeToken = BeginJob("Closing user apps gracefully...", indeterminate: true);
                try { await ProcessHelper.CloseTargetProcessesGracefullyAsync(sourceProf.Sid, App.Log, 10, closeToken); }
                finally { EndJob(JobStatus.Completed); }
            }
        }

        SettingsService.RememberDestination(_settings, dest, App.Log);
        var opts = BuildBackupOptions();
        App.Log.FileOnly(LogLevel.Info, "UI",
            $"Start Backup clicked: User={sourceProf.UserName}, Dest={dest}, PublicDesktop={opts.IncludePublicDesktop}, DesktopLayout={opts.IncludeDesktopLayout}, Wifi={opts.IncludeWifiProfiles}, Encrypted={!string.IsNullOrEmpty(opts.BundlePassphrase)}, CustomFolders={opts.CustomFolders.Count}",
            hardFlush: true);
        var token = BeginJob($"Backing up {sourceProf.UserName}...");
        JobStatus finalStatus = JobStatus.Failed;

        try
        {
            var prog = CreateUiProgress();
            var task = Task.Run(() => BackupEngine.RunBackupAsync(opts, App.Log, prog, token), token);
            _activeJobTask = task;
            var res = await task;
            finalStatus = res.Status;
            _cachedScanPlan = null;

            await RefreshAllDataAsync();

            var icon = res.Status == JobStatus.Completed ? MessageBoxImage.Information : MessageBoxImage.Warning;
            string issueNote = res.Issues.Count > 0
                ? $"\n\nWARNING: {res.Issues.Count} issue(s) occurred! See issues.txt inside the backup folder or filter the log by Warnings/Errors."
                : "";

            string encReminder = !string.IsNullOrEmpty(opts.BundlePassphrase)
                ? "\n\nSECURITY NOTE: AppData_Bundle.zip.enc is encrypted. Your passphrase is NOT stored anywhere — save it safely (user folders & .pst remain unencrypted)."
                : "";
            MessageBox.Show(
                $"Backup finished with status: {res.Status}\n\n{res.SummaryLine}\nFolder: {res.OutputPath}{issueNote}{encReminder}",
                $"Backup {res.Status}", MessageBoxButton.OK, icon);
        }
        catch (OperationCanceledException)
        {
            finalStatus = JobStatus.Cancelled;
            MessageBox.Show("Backup was cancelled.", "Cancelled", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            finalStatus = JobStatus.Failed;
            App.Log.Error("Backup", "Backup failed", ex);
            MessageBox.Show($"Backup failed:\n{ex.Message}", "Backup Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndJob(finalStatus);
        }
    }

    // ================= TAB 2: RESTORE =================
    private void CmbRestoreQuickPick_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbRestoreQuickPick.SelectedItem is FlashBackupItem item)
            LoadRestoreBackupFolder(item.FullPath);
    }

    private void BtnBrowseRestoreSource_Click(object sender, RoutedEventArgs e)
    {
        string initial = Directory.Exists(SettingsService.DefaultBackupsDir) ? SettingsService.DefaultBackupsDir : SettingsService.AppDir;
        var folder = PickFolder("Select Backup Folder (containing manifest.json)", initial);
        if (folder != null)
            LoadRestoreBackupFolder(folder);
    }

    private async void LoadRestoreBackupFolder(string folder)
    {
        string manifestPath = IOPath.Combine(folder, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            MessageBox.Show("manifest.json was not found in the selected folder.", "Invalid Backup Folder", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            var manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(manifestPath), SettingsService.JsonOptions);
            if (manifest == null) return;

            _loadedRestoreManifest = manifest;
            TxtRestoreSource.Text = folder;
            BtnStartRestore.IsEnabled = true;
            BtnDryRunRestore.IsEnabled = true;
            BtnOpenRestoreReport.IsEnabled = File.Exists(IOPath.Combine(folder, "report.html"));
            BtnVerifyRestoreBackup.IsEnabled = File.Exists(IOPath.Combine(folder, "checksums.sha256"));

            bool isEnc = manifest.IsBundleEncrypted || File.Exists(IOPath.Combine(folder, "AppData_Bundle.zip.enc"));
            PnlRestorePassphrase.Visibility = isEnc ? Visibility.Visible : Visibility.Collapsed;

            // Auto-enable/disable checkboxes based on what actually exists in this backup!
            SetRestoreCheckbox(ChkRestFiles, manifest.BackedUpStandardFolders.Count > 0 || manifest.HasOneDriveLocal || manifest.BackedUpCustomFolders.Count > 0);
            SetRestoreCheckbox(ChkRestBrowsers, manifest.BackedUpBrowsers.Count > 0);
            ChkForceReplaceBrowsers.IsEnabled = manifest.BackedUpBrowsers.Count > 0 && ChkRestBrowsers.IsChecked == true;
            if (!ChkForceReplaceBrowsers.IsEnabled) ChkForceReplaceBrowsers.IsChecked = false;
            SetRestoreCheckbox(ChkRestOffice, manifest.HasOfficeSettings || manifest.HasOutlookPst);
            SetRestoreCheckbox(ChkRestQuickAccess, manifest.HasQuickAccess);
            SetRestoreCheckbox(ChkRestExtras, manifest.HasExtras);
            SetRestoreCheckbox(ChkRestWallpaper, manifest.HasWallpaper);
            SetRestoreCheckbox(ChkRestDesktopLayout, manifest.HasDesktopLayout);
            SetRestoreCheckbox(ChkRestPublicDesktop, manifest.HasPublicDesktop);
            SetRestoreCheckbox(ChkRestWifi, manifest.HasWifiProfiles);
            SetRestoreCheckbox(ChkRestKeyboards, manifest.HasAppDataBundle);
            SetRestoreCheckbox(ChkRestDrives, manifest.HasAppDataBundle);
            SetRestoreCheckbox(ChkRestPrinters, manifest.HasAppDataBundle);

            string browsersList = manifest.BackedUpBrowsers.Count > 0
                ? string.Join(", ", manifest.BackedUpBrowsers.Select(b => b.Name))
                : "none";
            string encBadge = isEnc ? "  |  ENCRYPTED BUNDLE" : "";

            TxtRestoreManifestInfo.Text =
                $"Old PC: {manifest.SourceMachineName}  |  User: {manifest.SourceUserName}  |  Status: {manifest.Status}{encBadge}\n" +
                $"Date: {manifest.CreatedAt:yyyy-MM-dd HH:mm}  |  Size: {HeavyFileInfo.FormatSize(manifest.EstimatedSizeBytes)}\n" +
                $"Folders: {string.Join(", ", manifest.BackedUpStandardFolders)}  |  Browsers: {browsersList}" +
                (string.IsNullOrWhiteSpace(manifest.Note) ? "" : $"\nNote: {manifest.Note}");

            App.Log.Info("Restore", $"Loaded backup: {folder} (Status={manifest.Status}, Encrypted={isEnc})");

            // Compare Old PC vs New PC installed software if bundle is unencrypted
            if (!isEnc && File.Exists(IOPath.Combine(folder, "AppData_Bundle.zip")))
            {
                await TryRunOldVsNewSoftwareCompareAsync(IOPath.Combine(folder, "AppData_Bundle.zip"));
            }
        }
        catch (Exception ex)
        {
            App.Log.Error("Restore", $"Failed to read manifest.json in {folder}", ex);
            MessageBox.Show($"Error reading manifest.json:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task TryRunOldVsNewSoftwareCompareAsync(string bundleZipPath)
    {
        try
        {
            var (oldApps, newApps) = await Task.Run<(List<InstalledAppEntry>? OldApps, List<InstalledAppEntry>? CurrentApps)>(() =>
            {
                using var archive = ZipFile.OpenRead(bundleZipPath);
                var entry = archive.GetEntry("System/profile_meta.json");
                if (entry == null) return (null, null);
                using var reader = new StreamReader(entry.Open());
                var meta = JsonSerializer.Deserialize<ProfileSystemMeta>(reader.ReadToEnd(), SettingsService.JsonOptions);
                var current = RegistryProfileHelper.GetCurrentPcInstalledApps(App.Log);
                return (meta?.InstalledApps, current);
            });

            if (oldApps != null && newApps != null)
                SoftwareInstallerService.ApplyOldVsNewComparison(_installApps, oldApps, newApps, App.Log);
        }
        catch (Exception ex)
        {
            App.Log.Debug("Software", $"Skipped old vs new PC app comparison: {ex.Message}");
        }
    }

    private static void SetRestoreCheckbox(CheckBox cb, bool available)
    {
        cb.IsEnabled = available;
        cb.IsChecked = available;
    }

    private void ChkRestBrowsers_Changed(object sender, RoutedEventArgs e)
    {
        if (ChkForceReplaceBrowsers == null) return;
        bool allow = ChkRestBrowsers.IsEnabled && ChkRestBrowsers.IsChecked == true;
        ChkForceReplaceBrowsers.IsEnabled = allow;
        if (!allow) ChkForceReplaceBrowsers.IsChecked = false;
    }

    private bool ConfirmIfDifferentFromDesktopUser(UserProfileInfo selectedProfile, string actionLabel)
    {
        var desktopProf = _profiles.FirstOrDefault(p => p.IsDesktopSessionProfile);
        if (desktopProf == null || string.Equals(desktopProf.ProfilePath, selectedProfile.ProfilePath, StringComparison.OrdinalIgnoreCase))
            return true;

        string adminNote = selectedProfile.IsCurrentSessionProfile
            ? "\n\nNote: This is the elevated UAC admin account, NOT the user currently signed in on the desktop."
            : "";

        var ans = MessageBox.Show(
            $"The signed-in desktop user is '{desktopProf.UserName}', but you selected '{selectedProfile.UserName}' to {actionLabel}.{adminNote}\n\nContinue with '{selectedProfile.UserName}'?",
            "Confirm Target Profile",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        return ans == MessageBoxResult.Yes;
    }

    private void BtnOpenRestoreReport_Click(object sender, RoutedEventArgs e)
        => OpenFileInShell(IOPath.Combine(TxtRestoreSource.Text, "report.html"));

    private async void BtnVerifyRestoreBackup_Click(object sender, RoutedEventArgs e)
    {
        if (!_isBusy && !string.IsNullOrWhiteSpace(TxtRestoreSource.Text))
            await RunVerifyFlowAsync(TxtRestoreSource.Text);
    }

    private async void BtnDryRunRestore_Click(object sender, RoutedEventArgs e)
        => await RunRestoreFlowAsync(dryRun: true);

    private async void BtnStartRestore_Click(object sender, RoutedEventArgs e)
        => await RunRestoreFlowAsync(dryRun: false);

    private async Task RunRestoreFlowAsync(bool dryRun)
    {
        if (_isBusy || _loadedRestoreManifest == null || CmbTargetProfile.SelectedItem is not UserProfileInfo targetProf)
            return;

        if (!dryRun)
        {
            if (targetProf.IsTemporaryProfile)
            {
                App.Log.Warn("Restore", $"Target profile '{targetProf.ProfilePath}' detected as a Windows TEMPORARY profile!");
                var tmpAns = MessageBox.Show(
                    $"CRITICAL WARNING — TEMPORARY WINDOWS PROFILE DETECTED!\n\n" +
                    $"Selected target: {targetProf.ProfilePath}\n\n" +
                    $"Windows automatically DELETES temporary profiles (TEMP / TEMP.*) when the user signs out or restarts!\n" +
                    $"Restoring data here will lose all restored files after reboot.\n\n" +
                    $"Recommended: Cancel, fix the user's Windows profile login first, then restore.\n\n" +
                    $"Are you ABSOLUTELY sure you want to continue restoring into a temporary profile?",
                    "Temporary Profile Detected!", MessageBoxButton.YesNo, MessageBoxImage.Stop);
                if (tmpAns != MessageBoxResult.Yes) return;
            }

            if (_lastDiskHealth?.OverallLevel == DiskHealthLevel.Critical)
            {
                var diskAns = MessageBox.Show(
                    $"HARDWARE WARNING — FAILING INTERNAL DISK DETECTED!\n\n" +
                    $"{_lastDiskHealth.TooltipText}\n\n" +
                    $"Do you still want to restore profile data onto this computer?",
                    "Disk Health Critical", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (diskAns != MessageBoxResult.Yes) return;
            }

            if (!ConfirmIfDifferentFromDesktopUser(targetProf, "restore into"))
                return;

            if (!ConfirmBatteryIfLow("restore"))
                return;

            if (_loadedRestoreManifest.EstimatedSizeBytes > 0)
            {
                var (hasSpace, freeBytes, reqBytes) = PowerAndStorageGuard.CheckFreeSpace(targetProf.ProfilePath, _loadedRestoreManifest.EstimatedSizeBytes);
                if (!hasSpace)
                {
                    var spAns = MessageBox.Show(
                        $"Target drive may not have enough free space for this restore!\n\n" +
                        $"Available on target drive: {HeavyFileInfo.FormatSize(freeBytes)}\n" +
                        $"Backup size (+margin): {HeavyFileInfo.FormatSize(reqBytes)}\n\n" +
                        $"Continue anyway?",
                        "Low Disk Space Warning", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                    if (spAns != MessageBoxResult.Yes) return;
                }
            }

            var running = ProcessHelper.FindRunningTargetProcesses(targetProf.Sid);
            if (running.Count > 0 && (ChkRestBrowsers.IsChecked == true || ChkRestOffice.IsChecked == true))
            {
                var ans = MessageBox.Show(
                    $"Running apps for '{targetProf.UserName}': {string.Join(", ", running)}.\n\nGracefully close them before restoring browsers/Outlook?",
                    "Running Applications", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (ans == MessageBoxResult.Cancel) return;
                if (ans == MessageBoxResult.Yes)
                {
                    var closeToken = BeginJob("Closing user apps gracefully...", indeterminate: true);
                    try { await ProcessHelper.CloseTargetProcessesGracefullyAsync(targetProf.Sid, App.Log, 10, closeToken); }
                    finally { EndJob(JobStatus.Completed); }
                }
            }
        }

        var opts = new RestoreOptions
        {
            BackupFolderPath = TxtRestoreSource.Text,
            Manifest = _loadedRestoreManifest,
            TargetProfile = targetProf,
            PerformanceMode = SelectedPerfMode,
            ConflictPolicy = RadOverwriteOlder.IsChecked == true ? ConflictPolicy.OverwriteOlder : ConflictPolicy.SkipExisting,
            ForceReplaceBrowsers = ChkForceReplaceBrowsers.IsChecked == true && ChkForceReplaceBrowsers.IsEnabled,
            BundlePassphrase = PwdRestorePassphrase.Password,
            DryRun = dryRun,
            RestoreFiles = ChkRestFiles.IsChecked == true && ChkRestFiles.IsEnabled,
            RestoreBrowsers = ChkRestBrowsers.IsChecked == true && ChkRestBrowsers.IsEnabled,
            RestoreOffice = ChkRestOffice.IsChecked == true && ChkRestOffice.IsEnabled,
            RestoreQuickAccess = ChkRestQuickAccess.IsChecked == true && ChkRestQuickAccess.IsEnabled,
            RestoreExtras = ChkRestExtras.IsChecked == true && ChkRestExtras.IsEnabled,
            RestoreWallpaper = ChkRestWallpaper.IsChecked == true && ChkRestWallpaper.IsEnabled,
            RestoreDesktopLayout = ChkRestDesktopLayout.IsChecked == true && ChkRestDesktopLayout.IsEnabled,
            RestorePublicDesktop = ChkRestPublicDesktop.IsChecked == true && ChkRestPublicDesktop.IsEnabled,
            FixShortcutPaths = ChkRestFixShortcuts.IsChecked == true,
            RestoreWifi = ChkRestWifi.IsChecked == true && ChkRestWifi.IsEnabled,
            RestoreKeyboardLayouts = ChkRestKeyboards.IsChecked == true && ChkRestKeyboards.IsEnabled,
            RestoreNetworkDrives = ChkRestDrives.IsChecked == true && ChkRestDrives.IsEnabled,
            RestoreNetworkPrinters = ChkRestPrinters.IsChecked == true && ChkRestPrinters.IsEnabled,
            OnDriveDisconnected = HandleDriveDisconnectedUiAsync
        };

        var token = BeginJob(dryRun ? "Running Restore Preview (Dry-Run)..." : $"Restoring profile '{targetProf.UserName}'...");
        JobStatus finalStatus = JobStatus.Failed;

        try
        {
            var prog = CreateUiProgress();
            var task = Task.Run(() => BackupEngine.RunRestoreAsync(opts, App.Log, prog, token), token);
            _activeJobTask = task;
            var res = await task;
            finalStatus = res.Status;

            if (dryRun)
            {
                var sb = new StringBuilder();
                sb.AppendLine($"DRY-RUN PREVIEW (no files were modified):");
                sb.AppendLine(FormattableString.Invariant($"  Files to copy:    {res.TotalFilesCopied:N0} ({HeavyFileInfo.FormatSize(res.TotalBytesCopied)})"));
                sb.AppendLine(FormattableString.Invariant($"  Files to replace: {res.TotalFilesReplaced:N0}"));
                sb.AppendLine(FormattableString.Invariant($"  Files to skip:    {res.TotalFilesSkipped:N0}"));
                sb.AppendLine();
                foreach (var st in res.Steps)
                    sb.AppendLine($"• {st.Name}: {st.Outcome} ({st.Detail})");

                MessageBox.Show(sb.ToString(), "Restore Preview (Dry-Run)", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                string extraHint = _loadedRestoreManifest.BackedUpBrowsers.Any(b => b.IsChromium)
                    ? "\n\nReminder: Import exported Chromium passwords CSV if needed, then delete the temporary CSV."
                    : "";
                string undoHint = !string.IsNullOrEmpty(res.ReplacedBackupFolder)
                    ? $"\nReplaced files backed up to: {res.ReplacedBackupFolder}"
                    : "";

                var warnSteps = res.Steps
                    .Where(s => s.Outcome is StepOutcome.Warning or StepOutcome.Failed)
                    .Select(s => $"• {s.Name}: {s.Detail}")
                    .ToList();
                string warnDetails = warnSteps.Count > 0
                    ? "\n\nWarnings / Issues:\n" + string.Join("\n", warnSteps)
                    : "";

                string reportHtmlPath = IOPath.Combine(opts.BackupFolderPath, "restore_report.html");
                ShowPostRestoreHandoffDialog(res, warnSteps, undoHint, reportHtmlPath);
            }
        }
        catch (OperationCanceledException)
        {
            finalStatus = JobStatus.Cancelled;
            App.Log.Warn("Restore", "Operation cancelled by user.");
        }
        catch (Exception ex)
        {
            finalStatus = JobStatus.Failed;
            App.Log.Error("Restore", "Restore failed", ex);
            MessageBox.Show($"Restore failed:\n{ex.Message}", "Restore Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndJob(finalStatus);
        }
    }

    // ================= TAB 3: SOFTWARE INSTALL =================
    private void BtnAppsSelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var a in _installApps) a.IsSelected = true;
    }

    private void BtnAppsRecommended_Click(object sender, RoutedEventArgs e)
    {
        var rec = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Google Chrome", "Adobe Acrobat Reader (64-bit)", "7-Zip", "Zoom Workplace" };
        foreach (var a in _installApps) a.IsSelected = rec.Contains(a.Name);
    }

    private void BtnAppsClear_Click(object sender, RoutedEventArgs e)
    {
        foreach (var a in _installApps) a.IsSelected = false;
    }

    private void BtnOpenInstallersFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(SettingsService.InstallersDir);
        OpenFileInShell(SettingsService.InstallersDir);
    }

    private void BtnCreateAppsTemplate_Click(object sender, RoutedEventArgs e)
    {
        SettingsService.ExportAppsTemplate(_installApps.ToList(), App.Log);
        MessageBox.Show($"apps.json created next to ProfileMigrate.exe:\n{SettingsService.AppsConfigPath}", "apps.json Exported", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void BtnInstallApps_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var list = _installApps.ToList();
        if (!list.Any(a => a.IsSelected))
        {
            MessageBox.Show("Select at least one application to install.", "Software Installer", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var token = BeginJob("Installing selected software...");
        JobStatus finalStatus = JobStatus.Failed;

        try
        {
            var prog = CreateUiProgress();
            var task = Task.Run(() => SoftwareInstallerService.InstallSelectedAppsAsync(list, App.Log, prog, token), token);
            _activeJobTask = task;
            var res = await task;
            finalStatus = res.Status;

            var failedDownloads = list
                .Where(a => a.FailedDueToWingetDownload && !string.IsNullOrWhiteSpace(a.OfflineDownloadUrl))
                .ToList();

            if (failedDownloads.Count > 0)
            {
                string names = string.Join(", ", failedDownloads.Select(a => a.Name));
                var openOffline = MessageBox.Show(
                    $"Software installation finished ({res.Status}) in {res.Elapsed:mm\\:ss}.\n\n" +
                    $"winget failed due to outdated vendor link / hash mismatch for: {names}.\n\n" +
                    $"Open the official offline download page(s) and the Installers\\ folder so you can drop the offline packages onto your USB?",
                    "Offline Installers Recommended", MessageBoxButton.YesNo, MessageBoxImage.Warning);

                if (openOffline == MessageBoxResult.Yes)
                {
                    Directory.CreateDirectory(SettingsService.InstallersDir);
                    OpenFileInShell(SettingsService.InstallersDir);
                    foreach (var url in failedDownloads.Select(a => a.OfflineDownloadUrl!).Distinct(StringComparer.OrdinalIgnoreCase))
                        OpenFileInShell(url);
                }
            }
            else
            {
                var icon = res.Status == JobStatus.Completed ? MessageBoxImage.Information : MessageBoxImage.Warning;
                MessageBox.Show($"Software installation finished ({res.Status}) in {res.Elapsed:mm\\:ss}.\nCheck each item's status or the log below.", "Software Installer", MessageBoxButton.OK, icon);
            }
        }
        catch (OperationCanceledException)
        {
            finalStatus = JobStatus.Cancelled;
            App.Log.Warn("Software", "Software installation cancelled.");
        }
        catch (Exception ex)
        {
            finalStatus = JobStatus.Failed;
            App.Log.Error("Software", "Software installation error", ex);
        }
        finally
        {
            EndJob(finalStatus);
        }
    }

    // ================= TAB 4: USB DRIVE & ARCHIVE =================
    private async void BtnRefreshFlashList_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var data = await Task.Run(() => ScanFlashBackups());
        ApplyFlashBackupsUi(data);
    }

    private void BtnUseFlashForRestore_Click(object sender, RoutedEventArgs e)
    {
        if (LstFlashBackups.SelectedItem is not FlashBackupItem item) return;
        LoadRestoreBackupFolder(item.FullPath);
        MainTabs.SelectedIndex = 1;
    }

    private async void BtnVerifyFlashBackup_Click(object sender, RoutedEventArgs e)
    {
        if (!_isBusy && LstFlashBackups.SelectedItem is FlashBackupItem item)
            await RunVerifyFlowAsync(item.FullPath);
    }

    private async Task RunVerifyFlowAsync(string backupFolder)
    {
        var token = BeginJob("Verifying backup SHA-256 checksums...");
        JobStatus finalStatus = JobStatus.Failed;

        try
        {
            var prog = CreateUiProgress();
            var task = Task.Run(() => FileCopyEngine.VerifyBackupAsync(backupFolder, prog, App.Log, token), token);
            _activeJobTask = task;
            var res = await task;
            finalStatus = res.IsValid ? JobStatus.Completed : JobStatus.Failed;

            if (res.IsValid)
            {
                MessageBox.Show(FormattableString.Invariant($"Integrity verified 100%!\nAll {res.Passed:N0}/{res.TotalChecked:N0} files match their SHA-256 hashes."), "Verify OK", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show(FormattableString.Invariant($"INTEGRITY CHECK FAILED!\nChecked: {res.TotalChecked:N0} | Passed: {res.Passed:N0} | Missing: {res.Missing} | Corrupted: {res.Corrupted}\n\nCheck the log for exact file paths."), "Verify Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch (OperationCanceledException)
        {
            finalStatus = JobStatus.Cancelled;
            App.Log.Warn("Verify", "Verification cancelled.");
        }
        catch (Exception ex)
        {
            finalStatus = JobStatus.Failed;
            App.Log.Error("Verify", "Verification error", ex);
            MessageBox.Show($"Verification failed:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndJob(finalStatus);
        }
    }

    private void BtnOpenFlashFolder_Click(object sender, RoutedEventArgs e)
    {
        if (LstFlashBackups.SelectedItem is FlashBackupItem item)
            OpenFileInShell(item.FullPath);
    }

    private void BtnOpenFlashReport_Click(object sender, RoutedEventArgs e)
    {
        if (LstFlashBackups.SelectedItem is FlashBackupItem item && item.HasReport)
            OpenFileInShell(IOPath.Combine(item.FullPath, "report.html"));
        else
            MessageBox.Show("report.html was not found for this backup.", "Report", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void BtnDeleteFlashBackup_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || LstFlashBackups.SelectedItem is not FlashBackupItem item) return;
        var res = MessageBox.Show($"Permanently delete backup '{item.FolderName}' from USB?", "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        try
        {
            await Task.Run(() => ProcessHelper.DeleteDirectoryForce(item.FullPath, App.Log));
            App.Log.Info("USB", $"Deleted backup from USB: {item.FolderName}");
            var data = await Task.Run(() => ScanFlashBackups());
            ApplyFlashBackupsUi(data);
            await UpdateDestinationSpaceAndBitLockerAsync();
        }
        catch (Exception ex)
        {
            App.Log.Error("USB", $"Delete failed for {item.FullPath}", ex);
            MessageBox.Show($"Delete error: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnBrowseArchiveDest_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder("Select Archive Destination (Server or External HDD)", TxtArchiveDest.Text);
        if (path != null)
            TxtArchiveDest.Text = path;
    }

    private async void BtnMoveToArchive_Click(object sender, RoutedEventArgs e) => await RunOffloadAsync(deleteAfter: true);
    private async void BtnCopyToArchive_Click(object sender, RoutedEventArgs e) => await RunOffloadAsync(deleteAfter: false);

    private async Task RunOffloadAsync(bool deleteAfter)
    {
        if (_isBusy) return;
        if (LstFlashBackups.SelectedItem is not FlashBackupItem item)
        {
            MessageBox.Show("Select a backup from the list above first.", "Archive", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string archiveRoot = TxtArchiveDest.Text.Trim();
        if (string.IsNullOrWhiteSpace(archiveRoot))
        {
            MessageBox.Show("Enter or browse to an archive destination (e.g. \\\\server\\Backups or E:\\Archive).", "Archive", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _settings.LastArchiveDestination = archiveRoot;
        SettingsService.SaveSettings(_settings, App.Log);

        var token = BeginJob($"Offloading '{item.FolderName}' to archive...");
        JobStatus finalStatus = JobStatus.Failed;

        try
        {
            var prog = CreateUiProgress();
            var task = Task.Run(() => BackupEngine.OffloadBackupAsync(item.FullPath, archiveRoot, deleteAfter, SelectedPerfMode, App.Log, prog, token, HandleDriveDisconnectedUiAsync), token);
            _activeJobTask = task;
            var res = await task;
            finalStatus = res.Status;

            var data = await Task.Run(() => ScanFlashBackups());
            ApplyFlashBackupsUi(data);
            await UpdateDestinationSpaceAndBitLockerAsync();

            if (res.Status == JobStatus.Completed)
                MessageBox.Show(deleteAfter ? $"Transfer verified 100%!\nBackup moved to archive and USB space freed.\n\n{res.SummaryLine}" : $"Backup copied & verified!\n\n{res.SummaryLine}", "Archive Complete", MessageBoxButton.OK, MessageBoxImage.Information);
            else
                MessageBox.Show($"Transfer finished with status: {res.Status}.\nSource on USB was NOT deleted if verification failed. Check the log.", "Archive Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (OperationCanceledException)
        {
            finalStatus = JobStatus.Cancelled;
            App.Log.Warn("Offload", "Archive transfer cancelled.");
        }
        catch (Exception ex)
        {
            finalStatus = JobStatus.Failed;
            App.Log.Error("Offload", "Archive offload failed", ex);
            MessageBox.Show($"Offload failed:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndJob(finalStatus);
        }
    }

    // ================= PROGRESS, TIMERS & LOG CONTROLS =================
    private async Task<bool> HandleDriveDisconnectedUiAsync(string expectedPath, string errorDetail, CancellationToken ct)
    {
        return await Dispatcher.InvokeAsync(() =>
        {
            var prevState = TaskbarProgress.ProgressState;
            var prevStatus = TxtProgressStatus.Text;

            TaskbarProgress.ProgressState = TaskbarItemProgressState.Paused;
            TxtProgressStatus.Text = "PAUSED — Storage disconnected! Reconnect drive and click Retry.";

            var ans = MessageBox.Show(
                this,
                $"Storage device or network share disconnected during transfer!\n\n" +
                $"Expected path: {expectedPath}\n" +
                $"Error: {errorDetail}\n\n" +
                $"The transfer is PAUSED and no remaining files have been skipped.\n" +
                $"Reconnect the USB drive (even into a different port) and click YES to Retry, or NO to Cancel.",
                "Storage Disconnected — Transfer Paused",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (ans == MessageBoxResult.Yes)
            {
                TaskbarProgress.ProgressState = prevState == TaskbarItemProgressState.None ? TaskbarItemProgressState.Normal : prevState;
                TxtProgressStatus.Text = "Reconnecting and resuming transfer...";
                return true;
            }

            TxtProgressStatus.Text = prevStatus;
            return false;
        });
    }

    private CancellationToken BeginJob(string initialStage, bool indeterminate = false)
    {
        _isBusy = true;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        _lastProgress = null;

        BtnCancelOp.IsEnabled = true;
        BtnStartBackup.IsEnabled = false;
        BtnEstimate.IsEnabled = false;
        BtnStartRestore.IsEnabled = false;
        BtnDryRunRestore.IsEnabled = false;
        BtnVerifyRestoreBackup.IsEnabled = false;
        BtnInstallApps.IsEnabled = false;
        if (BtnUpdateOfflineInstallers != null) BtnUpdateOfflineInstallers.IsEnabled = false;
        PowerAndStorageGuard.PreventSleep(App.Log);
        BtnMoveToArchive.IsEnabled = false;
        BtnCopyToArchive.IsEnabled = false;
        BtnCheckUpdates.IsEnabled = false;

        PbMain.IsIndeterminate = indeterminate;
        PbMain.Value = 0;
        TxtProgressStatus.Text = initialStage;
        TxtProgressMetrics.Text = "Elapsed 00:00";

        TaskbarProgress.ProgressState = indeterminate ? TaskbarItemProgressState.Indeterminate : TaskbarItemProgressState.Normal;
        TaskbarProgress.ProgressValue = 0;

        _jobStopwatch.Restart();
        _elapsedTimer.Start();

        return _cts.Token;
    }

    private void EndJob(JobStatus status)
    {
        _elapsedTimer.Stop();
        _jobStopwatch.Stop();
        _activeJobTask = null;
        _isBusy = false;

        PbMain.IsIndeterminate = false;
        if (status == JobStatus.Completed)
        {
            PbMain.Value = 100;
            TaskbarProgress.ProgressState = TaskbarItemProgressState.None;
        }
        else if (status == JobStatus.CompletedWithWarnings)
        {
            PbMain.Value = 100;
            TaskbarProgress.ProgressState = TaskbarItemProgressState.Paused;
            TaskbarProgress.ProgressValue = 1.0;
        }
        else if (status is JobStatus.Failed or JobStatus.Cancelled)
        {
            TaskbarProgress.ProgressState = TaskbarItemProgressState.Error;
            TaskbarProgress.ProgressValue = Math.Max(0.1, PbMain.Value / 100.0);
        }

        TxtProgressStatus.Text = status switch
        {
            JobStatus.Completed => $"Completed in {_jobStopwatch.Elapsed:mm\\:ss}",
            JobStatus.CompletedWithWarnings => $"Completed with warnings in {_jobStopwatch.Elapsed:mm\\:ss}",
            JobStatus.Cancelled => $"Cancelled after {_jobStopwatch.Elapsed:mm\\:ss}",
            _ => $"Failed after {_jobStopwatch.Elapsed:mm\\:ss}"
        };

        BtnCancelOp.IsEnabled = false;
        BtnStartBackup.IsEnabled = true;
        BtnEstimate.IsEnabled = true;
        BtnStartRestore.IsEnabled = _loadedRestoreManifest != null;
        BtnDryRunRestore.IsEnabled = _loadedRestoreManifest != null;
        BtnVerifyRestoreBackup.IsEnabled = _loadedRestoreManifest != null && File.Exists(IOPath.Combine(TxtRestoreSource.Text, "checksums.sha256"));
        BtnInstallApps.IsEnabled = true;
        if (BtnUpdateOfflineInstallers != null) BtnUpdateOfflineInstallers.IsEnabled = true;
        PowerAndStorageGuard.AllowSleep(App.Log);
        if (_jobStopwatch.Elapsed.TotalSeconds >= 4.0)
            PowerAndStorageGuard.NotifyJobFinished(this, status, ChkSoundNotify?.IsChecked == true);
        BtnMoveToArchive.IsEnabled = true;
        BtnCopyToArchive.IsEnabled = true;
        BtnCheckUpdates.IsEnabled = true;
    }

    private IProgress<TransferProgress> CreateUiProgress()
    {
        return new Progress<TransferProgress>(p =>
        {
            _lastProgress = p;
            PbMain.IsIndeterminate = p.IsIndeterminate;
            if (!p.IsIndeterminate)
            {
                PbMain.Value = p.Percent;
                TaskbarProgress.ProgressState = TaskbarItemProgressState.Normal;
                TaskbarProgress.ProgressValue = Math.Clamp(p.Percent / 100.0, 0, 1);
            }

            TxtProgressStatus.Text = string.IsNullOrEmpty(p.CurrentFile)
                ? p.Stage
                : $"{p.Stage}  →  {p.CurrentFile}";

            RenderMetricsLine(p);
        });
    }

    private void UpdateElapsedTicker()
    {
        if (!_isBusy) return;
        if (_lastProgress != null)
            RenderMetricsLine(_lastProgress);
        else
            TxtProgressMetrics.Text = $"Elapsed {_jobStopwatch.Elapsed:mm\\:ss}";
    }

    private void RenderMetricsLine(TransferProgress p)
    {
        var parts = new List<string>();
        if (!p.IsIndeterminate)
            parts.Add(FormattableString.Invariant($"{p.Percent:0.0}%"));
        if (p.BytesTotal > 0)
            parts.Add($"{HeavyFileInfo.FormatSize(p.BytesDone)} / {HeavyFileInfo.FormatSize(p.BytesTotal)}");
        if (p.FilesTotal > 0)
            parts.Add(FormattableString.Invariant($"{p.FilesDone:N0}/{p.FilesTotal:N0} files"));
        if (p.SpeedBytesPerSec > 1024)
            parts.Add(FormattableString.Invariant($"{p.SpeedBytesPerSec / (1024.0 * 1024.0):0.0} MB/s"));

        parts.Add($"Elapsed {_jobStopwatch.Elapsed:mm\\:ss}");
        if (p.Eta.HasValue)
            parts.Add($"ETA ~{FormatTimeSpan(p.Eta.Value)}");

        if (p.IsSlowUsbWarning)
            parts.Add("⚠ Slow USB (<20 MB/s — try USB 3.0)");
        TxtProgressMetrics.Text = string.Join("  •  ", parts);
    }

    private static string FormatTimeSpan(TimeSpan ts)
        => ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}" : $"{ts.Minutes:00}:{ts.Seconds:00}";

    private void BtnCancelOp_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        App.Log.Warn("UI", "Cancellation requested by user...");
    }

    private void ChkLogErrorsOnly_Changed(object sender, RoutedEventArgs e) => RebuildFilteredLogView();

    private void BtnToggleLog_Click(object sender, RoutedEventArgs e)
    {
        if (!_logCollapsed)
        {
            _savedLogHeight = LogRowDef.ActualHeight > 100 ? LogRowDef.ActualHeight : 185;
            TxtLog.Visibility = Visibility.Collapsed;
            LogRowDef.MinHeight = 76;
            LogRowDef.Height = new GridLength(76);
            BtnToggleLog.Content = "Show Log";
            _logCollapsed = true;
        }
        else
        {
            TxtLog.Visibility = Visibility.Visible;
            LogRowDef.MinHeight = 110;
            LogRowDef.Height = new GridLength(_savedLogHeight);
            BtnToggleLog.Content = "Hide Log";
            _logCollapsed = false;
        }
    }

    private void BtnCopyLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(TxtLog.Text);
            App.Log.Info("UI", "Visible log copied to clipboard.");
        }
        catch { }
    }

    private void BtnOpenLogFile_Click(object sender, RoutedEventArgs e) => OpenFileInShell(App.Log.FilePath);

    private void BtnClearLog_Click(object sender, RoutedEventArgs e)
    {
        _uiLogHistory.Clear();
        TxtLog.Clear();
    }

    private static string? PickFolder(string title, string? initial)
    {
        var dlg = new OpenFolderDialog { Title = title };
        if (!string.IsNullOrWhiteSpace(initial) && Directory.Exists(initial))
            dlg.InitialDirectory = initial;
        return dlg.ShowDialog() == true ? dlg.FolderName : null;
    }

    private static void OpenFileInShell(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            App.Log.Warn("UI", $"Could not open '{path}'", ex);
        }
    }

    // ================= V8 DIAGNOSTICS, DISK HEALTH, OFF-PROFILE SCAN, OFFLINE INSTALLERS & HANDOFF =================

    private async Task RefreshDiskHealthAsync()
    {
        if (Interlocked.CompareExchange(ref _diskHealthRefreshInFlight, 1, 0) != 0)
            return;

        try
        {
            var summary = await DiskHealthService.CheckAllDisksAsync(SettingsService.AppDir, App.Log, CancellationToken.None);
            _lastDiskHealth = summary;

            Dispatcher.Invoke(() =>
            {
                TxtDiskHealthBadge.Text = summary.BadgeText;
                BtnDiskHealth.ToolTip = summary.TooltipText;
                TxtDiskHealthBadge.Foreground = summary.OverallLevel switch
                {
                    DiskHealthLevel.Healthy => (Brush)FindResource("SuccessBrush"),
                    DiskHealthLevel.Warning => (Brush)FindResource("WarningBrush"),
                    DiskHealthLevel.Critical => (Brush)FindResource("DangerBrush"),
                    _ => (Brush)FindResource("TextSecondary")
                };
                BtnDiskHealth.BorderBrush = summary.OverallLevel switch
                {
                    DiskHealthLevel.Critical => (Brush)FindResource("DangerBrush"),
                    DiskHealthLevel.Warning => (Brush)FindResource("WarningBrush"),
                    _ => (Brush)FindResource("BorderBrushDark")
                };
            });

            App.Log.FileOnly(LogLevel.Info, "DiskHealth",
                $"{summary.BadgeText} | {summary.TooltipText.Replace(Environment.NewLine, " | ")}",
                hardFlush: true);

            if (summary.UsbIsFat32)
                App.Log.Warn("DiskHealth", "Utility USB drive is formatted as FAT32 (4 GB file limit). Format as exFAT or NTFS to avoid backup failures.");
        }
        catch (Exception ex)
        {
            App.Log.Debug("DiskHealth", $"Background disk health check failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _diskHealthRefreshInFlight, 0);
        }
    }

    private void BtnDiskHealth_Click(object sender, RoutedEventArgs e)
    {
        if (_lastDiskHealth == null)
        {
            _ = RefreshDiskHealthAsync();
            return;
        }

        var icon = _lastDiskHealth.OverallLevel switch
        {
            DiskHealthLevel.Critical => MessageBoxImage.Error,
            DiskHealthLevel.Warning => MessageBoxImage.Warning,
            _ => MessageBoxImage.Information
        };
        MessageBox.Show(_lastDiskHealth.TooltipText, $"Disk Health — {_lastDiskHealth.BadgeText}", MessageBoxButton.OK, icon);
    }

    private void ChkVerboseFileLog_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsSave) return;
        bool on = ChkVerboseFileLog.IsChecked == true;
        App.Log.VerboseFileLogging = on;
        _settings.VerboseFileLogging = on;
        SettingsService.SaveSettings(_settings, App.Log);
        App.Log.FileOnly(LogLevel.Info, "UI", $"Verbose file logging toggled -> {on}", hardFlush: true);
    }

    private void ChkSoundNotify_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsSave) return;
        bool on = ChkSoundNotify.IsChecked == true;
        _settings.EnableCompletionSound = on;
        SettingsService.SaveSettings(_settings, App.Log);
    }

    private bool ConfirmBatteryIfLow(string opName)
    {
        var (onBat, pct, isLow) = PowerAndStorageGuard.GetBatteryStatus();
        if (!isLow) return true;

        var ans = MessageBox.Show(
            $"This PC is running on battery ({pct}% remaining).\n\n" +
            $"Plug in the AC charger before starting a long {opName} so the laptop does not shut down mid-transfer.\n\n" +
            $"Continue on battery anyway?",
            "Low Battery Warning", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        return ans == MessageBoxResult.Yes;
    }

    private async void BtnScanOffProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var token = BeginJob("Scanning fixed drives for folders outside C:\\Users...", indeterminate: true);
        List<OffProfileFolderCandidate> found = new();

        try
        {
            found = await Task.Run(() => OffProfileScannerService.ScanFixedDrives(App.Log, token), token);
            EndJob(JobStatus.Completed);
        }
        catch (OperationCanceledException)
        {
            EndJob(JobStatus.Cancelled);
            return;
        }
        catch (Exception ex)
        {
            App.Log.Warn("OffProfileScan", "Drive scan failed", ex);
            EndJob(JobStatus.Failed);
            return;
        }

        if (found.Count == 0)
        {
            MessageBox.Show("No non-system user folders were found in root directories of fixed drives.", "Off-Profile Folder Scan", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ShowOffProfilePickerDialog(found);
    }

    private void ShowOffProfilePickerDialog(List<OffProfileFolderCandidate> candidates)
    {
        var dlg = new Window
        {
            Title = "Found Non-System Folders Outside C:\\Users",
            Width = 580,
            Height = 400,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)FindResource("BgPrimary"),
            Foreground = (Brush)FindResource("TextPrimary"),
            ResizeMode = ResizeMode.NoResize
        };

        var rootGrid = new Grid { Margin = new Thickness(14) };
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var hdr = new TextBlock
        {
            Text = "Select any extra folders stored outside C:\\Users that should be added to Custom Folders:",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
            Foreground = (Brush)FindResource("TextSecondary")
        };
        Grid.SetRow(hdr, 0);
        rootGrid.Children.Add(hdr);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var stack = new StackPanel();
        var checkMap = new List<(CheckBox Box, OffProfileFolderCandidate Item)>();
        foreach (var c in candidates)
        {
            bool already = _customFolders.Any(f => string.Equals(f, c.FullPath, StringComparison.OrdinalIgnoreCase));
            var cb = new CheckBox { Content = c.DisplayLine, IsChecked = already, Margin = new Thickness(2, 4, 2, 4) };
            stack.Children.Add(cb);
            checkMap.Add((cb, c));
        }
        scroll.Content = stack;
        Grid.SetRow(scroll, 1);
        rootGrid.Children.Add(scroll);

        var btnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var btnOk = new Button { Content = "Add Selected", Style = (Style)FindResource("PrimaryButton"), Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(0, 0, 8, 0) };
        var btnCancel = new Button { Content = "Cancel", Style = (Style)FindResource("SecondaryButton"), Padding = new Thickness(14, 6, 14, 6) };
        btnOk.Click += (_, _) => { dlg.DialogResult = true; dlg.Close(); };
        btnCancel.Click += (_, _) => { dlg.DialogResult = false; dlg.Close(); };
        btnPanel.Children.Add(btnOk);
        btnPanel.Children.Add(btnCancel);
        Grid.SetRow(btnPanel, 2);
        rootGrid.Children.Add(btnPanel);

        dlg.Content = rootGrid;
        if (dlg.ShowDialog() == true)
        {
            int added = 0;
            foreach (var (cb, item) in checkMap)
            {
                if (cb.IsChecked == true && !_customFolders.Any(f => string.Equals(f, item.FullPath, StringComparison.OrdinalIgnoreCase)))
                {
                    _customFolders.Add(item.FullPath);
                    added++;
                }
            }
            if (added > 0)
            {
                _cachedScanPlan = null;
                App.Log.Info("Backup", $"Added {added} off-profile folder(s) to Custom Folders.");
            }
        }
    }

    private async void BtnUpdateOfflineInstallers_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var ans = MessageBox.Show(
            $"Download latest official signed 64-bit MSI offline installers (Chrome, Zoom; 7-Zip uses winget for latest version) into:\n{SettingsService.InstallersDir}\n\n" +
            $"Once cached on your USB drive, these apps install completely offline on target PCs.",
            "Update Offline Installers", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ans != MessageBoxResult.Yes) return;

        var token = BeginJob("Downloading offline installers to USB...");
        JobStatus status = JobStatus.Failed;
        try
        {
            var prog = CreateUiProgress();
            var (dl, skip, fail) = await Task.Run(() => SoftwareInstallerService.DownloadOfflineInstallersAsync(_installApps, App.Log, prog, token), token);
            status = fail == 0 ? JobStatus.Completed : JobStatus.CompletedWithWarnings;
            await RefreshAllDataAsync();
            MessageBox.Show(
                $"Offline installer cache update finished.\n\nDownloaded: {dl}\nFailed: {fail}\nManual-only apps: {skip}\n\nFolder: {SettingsService.InstallersDir}",
                "Offline Installers Updated", MessageBoxButton.OK, fail == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (OperationCanceledException)
        {
            status = JobStatus.Cancelled;
        }
        catch (Exception ex)
        {
            App.Log.Error("Software", "Offline installer download failed", ex);
            MessageBox.Show($"Download failed:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndJob(status);
        }
    }

    private void BtnOpenHistoryCsv_Click(object sender, RoutedEventArgs e)
    {
        string path = HistoryLogService.HistoryCsvPath;
        if (!File.Exists(path))
        {
            MessageBox.Show($"No history.csv file exists yet.\nIt is created automatically after your first Backup or Restore:\n{path}", "Migration History", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        OpenFileInShell(path);
    }

    private void ShowPostRestoreHandoffDialog(JobResult res, List<string> warnSteps, string undoHint, string reportHtmlPath)
    {
        var dlg = new Window
        {
            Title = $"Restore {res.Status} — Post-Migration Checklist",
            Width = 620,
            Height = 460,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)FindResource("BgPrimary"),
            Foreground = (Brush)FindResource("TextPrimary"),
            ResizeMode = ResizeMode.NoResize
        };

        var rootGrid = new Grid { Margin = new Thickness(16) };
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new TextBlock
        {
            Text = $"Restore finished: {res.Status}",
            FontSize = 17,
            FontWeight = FontWeights.Bold,
            Foreground = res.Status == JobStatus.Completed ? (Brush)FindResource("SuccessBrush") : (Brush)FindResource("WarningBrush"),
            Margin = new Thickness(0, 0, 0, 8)
        };
        Grid.SetRow(header, 0);
        rootGrid.Children.Add(header);

        var sb = new StringBuilder();
        sb.AppendLine(res.SummaryLine);
        if (!string.IsNullOrWhiteSpace(undoHint))
            sb.AppendLine(undoHint.Trim());

        if (warnSteps.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Warnings / Issues:");
            foreach (var w in warnSteps) sb.AppendLine("  " + w);
        }

        if (res.HandoffReminders.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Manual Post-Migration Checklist:");
            foreach (var item in res.HandoffReminders)
                sb.AppendLine("  • " + item);
        }

        var bodyBox = new TextBox
        {
            Text = sb.ToString().TrimEnd(),
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = (Brush)FindResource("BgElevated"),
            Foreground = (Brush)FindResource("TextPrimary"),
            BorderBrush = (Brush)FindResource("BorderBrushDark"),
            Padding = new Thickness(10),
            FontSize = 12.5
        };
        Grid.SetRow(bodyBox, 1);
        rootGrid.Children.Add(bodyBox);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        if (File.Exists(reportHtmlPath))
        {
            var btnRep = new Button { Content = "Open Report", Style = (Style)FindResource("SecondaryButton"), Margin = new Thickness(0, 0, 8, 0) };
            btnRep.Click += (_, _) => OpenFileInShell(reportHtmlPath);
            actions.Children.Add(btnRep);
        }

        var btnSignOut = new Button { Content = "Sign Out", Style = (Style)FindResource("SecondaryButton"), Margin = new Thickness(0, 0, 8, 0) };
        btnSignOut.Click += (_, _) =>
        {
            if (MessageBox.Show("Sign out of Windows now so Taskbar pins, layouts and mapped drives take effect?", "Confirm Sign Out", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                PowerAndStorageGuard.TriggerSignOut();
        };
        actions.Children.Add(btnSignOut);

        var btnReboot = new Button { Content = "Restart PC", Style = (Style)FindResource("SecondaryButton"), Margin = new Thickness(0, 0, 8, 0) };
        btnReboot.Click += (_, _) =>
        {
            if (MessageBox.Show("Restart this computer in 5 seconds to finalize all restored settings?", "Confirm Restart", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                PowerAndStorageGuard.TriggerReboot();
        };
        actions.Children.Add(btnReboot);

        var btnClose = new Button { Content = "Close", Style = (Style)FindResource("PrimaryButton"), Padding = new Thickness(18, 6, 18, 6) };
        btnClose.Click += (_, _) => dlg.Close();
        actions.Children.Add(btnClose);

        Grid.SetRow(actions, 2);
        rootGrid.Children.Add(actions);

        dlg.Content = rootGrid;
        dlg.ShowDialog();
    }
}
