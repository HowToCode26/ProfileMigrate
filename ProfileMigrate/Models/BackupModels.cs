using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace ProfileMigrate.Models;

public enum JobStatus
{
    Completed,
    CompletedWithWarnings,
    Failed,
    Cancelled
}

public enum StepOutcome
{
    Ok,
    Skipped,
    Warning,
    Failed
}

public enum PerformanceMode
{
    Auto,
    Eco,
    Fast
}

public enum ConflictPolicy
{
    SkipExisting,
    OverwriteOlder,
    ForceOverwrite
}

public class StepResult
{
    public string Name { get; set; } = string.Empty;
    public StepOutcome Outcome { get; set; } = StepOutcome.Ok;
    public string Detail { get; set; } = string.Empty;
    public int FilesCopied { get; set; }
    public int FilesSkipped { get; set; }
    public int FilesReplaced { get; set; }
    public int FilesFailed { get; set; }
    public long BytesProcessed { get; set; }
    public TimeSpan Duration { get; set; }
}

public class FileIssue
{
    public string Stage { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}

public class JobResult
{
    public JobStatus Status { get; set; } = JobStatus.Completed;
    public string OutputPath { get; set; } = string.Empty;
    public List<StepResult> Steps { get; } = new();
    public List<FileIssue> Issues { get; } = new();
    public long TotalBytesCopied { get; set; }
    public int TotalFilesCopied { get; set; }
    public int TotalFilesSkipped { get; set; }
    public int TotalFilesReplaced { get; set; }
    public int TotalFilesFailed { get; set; }
    public TimeSpan Elapsed { get; set; }
    public string? ReplacedBackupFolder { get; set; }
    public List<string> HandoffReminders { get; set; } = new();

    public void FinalizeStatus(bool cancelled = false)
    {
        if (cancelled)
        {
            Status = JobStatus.Cancelled;
            return;
        }
        if (Steps.Any(s => s.Outcome == StepOutcome.Failed))
            Status = JobStatus.Failed;
        else if (TotalFilesFailed > 0 || Issues.Count > 0 || Steps.Any(s => s.Outcome == StepOutcome.Warning))
            Status = JobStatus.CompletedWithWarnings;
        else
            Status = JobStatus.Completed;
    }

    public string SummaryLine => FormattableString.Invariant(
        $"{Status} in {Elapsed:mm\\:ss} | Copied: {TotalFilesCopied:N0} ({HeavyFileInfo.FormatSize(TotalBytesCopied)}) | Skipped: {TotalFilesSkipped:N0} | Replaced: {TotalFilesReplaced:N0} | Errors: {TotalFilesFailed + Issues.Count}");
}

public class TransferProgress
{
    public string Stage { get; set; } = string.Empty;
    public string CurrentFile { get; set; } = string.Empty;
    public double Percent { get; set; }
    public long BytesDone { get; set; }
    public long BytesTotal { get; set; }
    public int FilesDone { get; set; }
    public int FilesTotal { get; set; }
    public double SpeedBytesPerSec { get; set; }
    public TimeSpan Elapsed { get; set; }
    public TimeSpan? Eta { get; set; }
    public bool IsIndeterminate { get; set; }
    public bool IsSlowUsbWarning { get; set; }
}

public class UserProfileInfo
{
    public string UserName { get; set; } = string.Empty;
    public string AccountName { get; set; } = string.Empty;
    public string ProfilePath { get; set; } = string.Empty;
    public string? Sid { get; set; }
    public bool HasOneDrive { get; set; }
    public string? OneDrivePath { get; set; }

    /// <summary>True if this profile owns the elevated ProfileMigrate process (HKCU).</summary>
    public bool IsCurrentSessionProfile { get; set; }

    /// <summary>True if this profile owns explorer.exe on the interactive desktop (even under UAC admin elevation).</summary>
    public bool IsDesktopSessionProfile { get; set; }
    public bool IsTemporaryProfile { get; set; }

    public Dictionary<string, string> ResolvedKnownFolders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string DisplayName
    {
        get
        {
            string acct = !string.IsNullOrWhiteSpace(AccountName) && !string.Equals(AccountName, UserName, StringComparison.OrdinalIgnoreCase)
                ? $" [{AccountName}]"
                : "";

            string tempWarn = IsTemporaryProfile ? " [TEMP PROFILE!]" : "";
            string role = (IsDesktopSessionProfile, IsCurrentSessionProfile) switch
            {
                (true, true) => " (current)",
                (true, false) => " (desktop user)",
                (false, true) => " (elevated admin)",
                _ => ""
            };

            return $"{UserName}{acct}{tempWarn}{role}  —  {ProfilePath}";
        }
    }

    public override string ToString() => DisplayName;
}

public class BrowserDetection : INotifyPropertyChanged
{
    private bool _isSelected = true;

    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string RelativeProfilePath { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public bool IsChromium { get; set; } = true;
    public string ProcessName { get; set; } = string.Empty;
    public string? PasswordManagerUrl { get; set; }
    public int ProfileCount { get; set; }

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    public string Summary => IsChromium
        ? $"{Name}  (profiles: {ProfileCount}, bookmarks & settings)"
        : $"{Name}  (profiles: {ProfileCount}, full profile + passwords)";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

public class HeavyFileInfo
{
    public string FullPath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string DisplaySize => FormatSize(SizeBytes);

    public static string FormatSize(long bytes)
    {
        if (bytes < 0) bytes = 0;
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double val = bytes;
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }
        return string.Format(CultureInfo.InvariantCulture, "{0:0.##} {1}", val, units[idx]);
    }
}

public class PlannedFileEntry
{
    public string Category { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public DateTime LastWriteTimeUtc { get; set; }
}

public class BackupScanPlan
{
    public string ProfilePath { get; set; } = string.Empty;
    public string SelectionFingerprint { get; set; } = string.Empty;
    public DateTime ScannedAt { get; set; } = DateTime.UtcNow;
    public long TotalBytes { get; set; }
    public int TotalFiles { get; set; }
    public int SkippedCloudOnlyCount { get; set; }
    public Dictionary<string, long> CategorySizes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<PlannedFileEntry>> FilesByCategory { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<HeavyFileInfo> HeavyFiles { get; set; } = new();
    public long MaxSingleFileBytes { get; set; }
}

public class BackupOptions
{
    public UserProfileInfo SourceProfile { get; set; } = new();
    public string DestinationRoot { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
    public PerformanceMode PerformanceMode { get; set; } = PerformanceMode.Auto;
    public string? BundlePassphrase { get; set; }

    public bool IncludeDesktop { get; set; } = true;
    public bool IncludeDocuments { get; set; } = true;
    public bool IncludeDownloads { get; set; } = true;
    public bool IncludePictures { get; set; } = true;
    public bool IncludeVideos { get; set; }
    public bool IncludeMusic { get; set; }
    public bool IncludeOneDriveLocal { get; set; } = true;
    public bool SkipCloudOnlyOneDrive { get; set; } = true;

    public List<string> CustomFolders { get; set; } = new();
    public List<BrowserDetection> SelectedBrowsers { get; set; } = new();

    public bool IncludeOfficeSettings { get; set; } = true;
    public bool IncludeOutlookPst { get; set; } = true;
    public bool IncludeQuickAccess { get; set; } = true;
    public bool IncludeExtras { get; set; } = true; // Sticky Notes, Favorites, User Fonts
    public bool IncludeWallpaper { get; set; } = true;
    public bool IncludeDesktopLayout { get; set; } = true;
    public bool IncludePublicDesktop { get; set; } = true;
    public bool VerifyAfterBackup { get; set; } = false;
    public bool IncludeWifiProfiles { get; set; } = false; // Opt-in for security
    public bool IncludeSystemMetaAndReport { get; set; } = true;

    public BackupScanPlan? CachedPlan { get; set; }
    public Func<string, string, CancellationToken, Task<bool>>? OnDriveDisconnected { get; set; }

    public string ComputeSelectionFingerprint()
    {
        string customPart = string.Join(";", CustomFolders.Select(c => c.Trim().ToLowerInvariant()));
        return string.Join("|",
            SourceProfile.ProfilePath.Trim().ToLowerInvariant(),
            IncludeDesktop, IncludeDocuments, IncludeDownloads,
            IncludePictures, IncludeVideos, IncludeMusic,
            IncludeOneDriveLocal, SkipCloudOnlyOneDrive, IncludeOutlookPst,
            customPart);
    }
}

public class RestoreOptions
{
    public string BackupFolderPath { get; set; } = string.Empty;
    public BackupManifest Manifest { get; set; } = new();
    public UserProfileInfo TargetProfile { get; set; } = new();
    public PerformanceMode PerformanceMode { get; set; } = PerformanceMode.Auto;
    public ConflictPolicy ConflictPolicy { get; set; } = ConflictPolicy.SkipExisting;
    public bool ForceReplaceBrowsers { get; set; }
    public string? BundlePassphrase { get; set; }
    public bool DryRun { get; set; }

    public bool RestoreFiles { get; set; } = true;
    public bool RestoreBrowsers { get; set; } = true;
    public bool RestoreOffice { get; set; } = true;
    public bool RestoreQuickAccess { get; set; } = true;
    public bool RestoreExtras { get; set; } = true;
    public bool RestoreWallpaper { get; set; } = true;
    public bool RestoreDesktopLayout { get; set; } = true;
    public bool RestorePublicDesktop { get; set; } = true;
    public bool FixShortcutPaths { get; set; } = true;
    public bool RestoreWifi { get; set; } = true;
    public bool RestoreKeyboardLayouts { get; set; } = true;
    public bool RestoreNetworkDrives { get; set; } = true;
    public bool RestoreNetworkPrinters { get; set; } = true;
    public Func<string, string, CancellationToken, Task<bool>>? OnDriveDisconnected { get; set; }
}

public class BackupManifest
{
    public string Version { get; set; } = "1.0.0";
    public string Status { get; set; } = "Completed";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public string SourceMachineName { get; set; } = string.Empty;
    public string SourceUserName { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
    public long EstimatedSizeBytes { get; set; }
    public int FilesCopied { get; set; }
    public int FilesSkipped { get; set; }
    public int FilesFailed { get; set; }
    public int WarningCount { get; set; }

    public List<string> BackedUpStandardFolders { get; set; } = new();
    public List<CustomFolderEntry> BackedUpCustomFolders { get; set; } = new();
    public List<BrowserBackupEntry> BackedUpBrowsers { get; set; } = new();

    public bool HasOneDriveLocal { get; set; }
    public bool HasAppDataBundle { get; set; }
    public bool IsBundleEncrypted { get; set; }
    public bool HasChecksums { get; set; }
    public bool HasOfficeSettings { get; set; }
    public bool HasOutlookPst { get; set; }
    public bool HasQuickAccess { get; set; }
    public bool HasExtras { get; set; }
    public bool HasWallpaper { get; set; }
    public bool HasDesktopLayout { get; set; }
    public bool HasPublicDesktop { get; set; }
    public bool HasBookmarksHtml { get; set; }
    public string SourceProfilePath { get; set; } = string.Empty;
    public bool HasWifiProfiles { get; set; }
    public bool HasReportHtml { get; set; }
}

public class CustomFolderEntry
{
    public string ArchiveFolderName { get; set; } = string.Empty;
    public string OriginalPath { get; set; } = string.Empty;
}

public class BrowserBackupEntry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string RelativeProfilePath { get; set; } = string.Empty;
    public bool IsChromium { get; set; }
}

public class ProfileSystemMeta
{
    public string MachineName { get; set; } = string.Empty;
    public string Manufacturer { get; set; } = string.Empty;
    public string ProductModel { get; set; } = string.Empty;
    public string WindowsVersion { get; set; } = string.Empty;
    public List<string> KeyboardPreload { get; set; } = new();
    public Dictionary<string, string> KeyboardSubstitutes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? KeyboardHotkey { get; set; }
    public string? KeyboardLanguageHotkey { get; set; }
    public string? DefaultPrinter { get; set; }
    public List<PrinterEntry> Printers { get; set; } = new();
    public List<NetworkDriveEntry> NetworkDrives { get; set; } = new();
    public List<InstalledAppEntry> InstalledApps { get; set; } = new();
    public SystemPassportInfo Passport { get; set; } = new();
    public List<BrowserExtensionInfo> BrowserExtensions { get; set; } = new();
    public Dictionary<string, string> UserFonts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public class PrinterEntry
{
    public string Name { get; set; } = string.Empty;
    public string PortOrPath { get; set; } = string.Empty;
    public string Driver { get; set; } = string.Empty;
    public bool IsNetworkConnection { get; set; }
}

public class NetworkDriveEntry
{
    public string DriveLetter { get; set; } = string.Empty;
    public string RemotePath { get; set; } = string.Empty;
}

public class InstalledAppEntry
{
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Publisher { get; set; } = string.Empty;
}

public class AppInstallItem : INotifyPropertyChanged
{
    private bool _isSelected;
    private string _status = "Ready";
    private string _statusCategory = "Neutral"; // Neutral, Info, Success, Warning, Error
    private string _matchNote = string.Empty;

    public string Name { get; set; } = string.Empty;
    public string? WingetId { get; set; }
    public bool SupportsMachineScope { get; set; } = true;
    public string Description { get; set; } = string.Empty;
    public List<string> LocalInstallerPatterns { get; set; } = new();
    public string? MsiArgs { get; set; } = "/qn /norestart";
    public string? ExeArgs { get; set; } = "/S";
    public string? FallbackDownloadUrl { get; set; }
    public string? DirectDownloadUrl { get; set; }
    public string? DirectInstallerFileName { get; set; }
    public string? OfflineDownloadUrl { get; set; }
    public string? ExpectedPublisher { get; set; }
    public List<string> MatchInstalledKeywords { get; set; } = new();

    [JsonIgnore]
    public bool FailedDueToWingetDownload { get; set; }

    public string SourceTag => !string.IsNullOrWhiteSpace(WingetId)
        ? $"winget: {WingetId}"
        : "Installers\\ folder or web download";

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    public string Status
    {
        get => _status;
        set { _status = value; OnPropertyChanged(); }
    }

    public string StatusCategory
    {
        get => _statusCategory;
        set { _statusCategory = value; OnPropertyChanged(); }
    }

    public string MatchNote
    {
        get => _matchNote;
        set { _matchNote = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

public class AppSettings
{
    public string LastBackupDestination { get; set; } = string.Empty;
    public string LastArchiveDestination { get; set; } = string.Empty;
    public string GitHubRepo { get; set; } = "HowToCode26/ProfileMigrate";
    public bool AutoCheckUpdates { get; set; } = true;
    public int OldBackupWarnDays { get; set; } = 14;
    public PerformanceMode PerformanceMode { get; set; } = PerformanceMode.Auto;
    public bool VerboseFileLogging { get; set; } = false;
    public bool EnableCompletionSound { get; set; } = true;
    public List<string> RecentDestinations { get; set; } = new();
}

public class FlashBackupItem
{
    public string FolderName { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public string MachineName { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
    public string Status { get; set; } = "Unknown";
    public long SizeBytes { get; set; }
    public bool HasReport { get; set; }
    public bool HasChecksums { get; set; }
    public bool IsEncrypted { get; set; }
    public bool IsOldWarning { get; set; }
    public int AgeDays => Math.Max(0, (int)(DateTime.Now - CreatedAt).TotalDays);

    public string SizeText => HeavyFileInfo.FormatSize(SizeBytes);
    public string DateText => CreatedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public string DisplayLine
    {
        get
        {
            string enc = IsEncrypted ? " [ENC]" : "";
            string age = IsOldWarning ? $" [OLD: {AgeDays}d]" : "";
            string st = Status != "Completed" && !string.IsNullOrEmpty(Status) ? $" [{Status}]" : "";
            string notePart = string.IsNullOrWhiteSpace(Note) ? "" : $"  |  {Note}";
            return $"{DateText}  |  {MachineName} ({UserName}){notePart}  |  {SizeText}{enc}{st}{age}";
        }
    }

    public override string ToString() => DisplayLine;
}

public class VerificationResult
{
    public int TotalChecked { get; set; }
    public int Passed { get; set; }
    public int Missing { get; set; }
    public int Corrupted { get; set; }
    public List<FileIssue> Issues { get; } = new();
    public bool IsValid => Missing == 0 && Corrupted == 0 && TotalChecked > 0;
}

public class UpdateCheckResult
{
    public bool IsUpdateAvailable { get; set; }
    public string CurrentVersion { get; set; } = string.Empty;
    public string LatestVersion { get; set; } = string.Empty;
    public string ReleaseNotes { get; set; } = string.Empty;
    public string? DownloadUrl { get; set; }
    public string? Sha256Url { get; set; }
    public string? ReleasePageUrl { get; set; }
    public string? ErrorMessage { get; set; }
}

public class DesktopIconPosition
{
    public string Name { get; set; } = string.Empty;
    public int X { get; set; }
    public int Y { get; set; }
}

public class RegistryValueBlob
{
    public string Name { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty; // String, ExpandString, DWord, QWord, Binary
    public string? StringValue { get; set; }
    public int? DwordValue { get; set; }
    public long? QwordValue { get; set; }
    public string? Base64Binary { get; set; }
}

public class DesktopLayoutSnapshot
{
    public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
    public int ScreenWidth { get; set; }
    public int ScreenHeight { get; set; }
    public int WorkAreaLeft { get; set; }
    public int WorkAreaTop { get; set; }
    public int WorkAreaWidth { get; set; }
    public int WorkAreaHeight { get; set; }
    public bool CapturedLive { get; set; }
    public bool AutoArrange { get; set; }
    public bool AlignToGrid { get; set; } = true;
    public int? IconSize { get; set; }
    public List<DesktopIconPosition> Icons { get; set; } = new();
    public List<RegistryValueBlob> DesktopBagsValues { get; set; } = new();
}

public class UserUiPreferencesSnapshot
{
    public string? WallpaperStyle { get; set; }
    public string? TileWallpaper { get; set; }
    public string? BackgroundColor { get; set; }
    public List<RegistryValueBlob> PersonalizeValues { get; set; } = new();
    public List<RegistryValueBlob> ExplorerAdvancedValues { get; set; } = new();
    public List<RegistryValueBlob> HideDesktopIconsValues { get; set; } = new();
    public List<RegistryValueBlob> MouseValues { get; set; } = new();
    public List<RegistryValueBlob> DwmValues { get; set; } = new();
    public List<RegistryValueBlob> TaskbandValues { get; set; } = new();
    public List<RegistryValueBlob> AccessibilityValues { get; set; } = new();
    public List<RegistryValueBlob> CursorValues { get; set; } = new();
}

public enum DiskHealthLevel
{
    Unknown = 0,
    Healthy = 1,
    Warning = 2,
    Critical = 3
}

public class DiskHealthEntry
{
    public string FriendlyName { get; set; } = string.Empty;
    public string MediaType { get; set; } = "Unknown";
    public string BusType { get; set; } = string.Empty;
    public string HealthStatus { get; set; } = "Unknown";
    public string OperationalStatus { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public int? TemperatureC { get; set; }
    public int? WearPercent { get; set; }
    public long? ReadErrorsTotal { get; set; }
    public long? WriteErrorsTotal { get; set; }
    public List<string> DriveLetters { get; set; } = new();
    public DiskHealthLevel Level { get; set; } = DiskHealthLevel.Unknown;
    public string WarningReason { get; set; } = string.Empty;
}

public class DiskHealthSummary
{
    public DateTime CheckedAtUtc { get; set; } = DateTime.UtcNow;
    public DiskHealthLevel OverallLevel { get; set; } = DiskHealthLevel.Unknown;
    public string BadgeText { get; set; } = "Disks: Checking...";
    public string TooltipText { get; set; } = string.Empty;
    public List<DiskHealthEntry> PhysicalDisks { get; set; } = new();
    public string UsbDriveLabel { get; set; } = string.Empty;
    public string UsbFileSystem { get; set; } = string.Empty;
    public long UsbFreeBytes { get; set; }
    public long UsbTotalBytes { get; set; }
    public bool UsbIsFat32 { get; set; }
}

public class NetworkAdapterPassport
{
    public string Name { get; set; } = string.Empty;
    public string MacAddress { get; set; } = string.Empty;
    public bool DhcpEnabled { get; set; } = true;
    public string IpAddress { get; set; } = string.Empty;
    public string Gateway { get; set; } = string.Empty;
    public string DnsServers { get; set; } = string.Empty;
}

public class BitLockerVolumeInfo
{
    public string MountPoint { get; set; } = string.Empty;
    public string ProtectionStatus { get; set; } = string.Empty;
}

public class SystemPassportInfo
{
    public string SerialNumber { get; set; } = string.Empty;
    public string CpuName { get; set; } = string.Empty;
    public double TotalRamGb { get; set; }
    public string OsBuild { get; set; } = string.Empty;
    public string WindowsActivation { get; set; } = "Unknown";
    public List<NetworkAdapterPassport> NetworkAdapters { get; set; } = new();
    public List<BitLockerVolumeInfo> BitLockerVolumes { get; set; } = new();
}

public class BrowserExtensionInfo
{
    public string BrowserName { get; set; } = string.Empty;
    public string ProfileName { get; set; } = string.Empty;
    public string ExtensionId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string StoreUrl { get; set; } = string.Empty;
}

public class HistoryEntry
{
    public DateTime TimestampLocal { get; set; } = DateTime.Now;
    public string Operation { get; set; } = string.Empty;
    public string SourcePc { get; set; } = string.Empty;
    public string TargetPc { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public long TotalBytes { get; set; }
    public int FilesCopied { get; set; }
    public int Errors { get; set; }
    public string Status { get; set; } = string.Empty;
    public TimeSpan Duration { get; set; }
    public string Note { get; set; } = string.Empty;
}

public class OffProfileFolderCandidate
{
    public string FullPath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public int FileCount { get; set; }
    public bool IsSelected { get; set; }
    public string DisplayLine => $"{FullPath}  ({HeavyFileInfo.FormatSize(SizeBytes)}, {FileCount:N0} files)";
}
