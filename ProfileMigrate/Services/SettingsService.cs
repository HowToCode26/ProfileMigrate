using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using ProfileMigrate.Models;
using IOPath = System.IO.Path;

namespace ProfileMigrate.Services;

public static class SettingsService
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string? _originAppDir;
    private static string? _originExePath;

    public static bool IsShadowRun { get; private set; }

    public static void ConfigureOrigin(string originAppDir, string? originExePath, bool isShadowRun)
    {
        if (!string.IsNullOrWhiteSpace(originAppDir))
            _originAppDir = originAppDir.TrimEnd('\\');
        if (!string.IsNullOrWhiteSpace(originExePath))
            _originExePath = originExePath;
        IsShadowRun = isShadowRun;
    }

    public static string AppDir => !string.IsNullOrWhiteSpace(_originAppDir)
        ? _originAppDir!
        : AppContext.BaseDirectory.TrimEnd('\\');

    public static string TargetExePath => !string.IsNullOrWhiteSpace(_originExePath)
        ? _originExePath!
        : (Environment.ProcessPath ?? IOPath.Combine(AppDir, "ProfileMigrate.exe"));

    public static string DefaultBackupsDir => IOPath.Combine(AppDir, "Backups");
    public static string InstallersDir => IOPath.Combine(AppDir, "Installers");
    public static string LogsDir => IOPath.Combine(AppDir, "Logs");
    private static string SettingsPath => IOPath.Combine(AppDir, "settings.json");
    public static string AppsConfigPath => IOPath.Combine(AppDir, "apps.json");

    public static AppSettings LoadSettings(AppLog? log = null)
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var s = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (s != null)
                {
                    if (string.IsNullOrWhiteSpace(s.GitHubRepo))
                        s.GitHubRepo = "HowToCode26/ProfileMigrate";
                    if (s.OldBackupWarnDays <= 0)
                        s.OldBackupWarnDays = 14;
                    return s;
                }
            }
        }
        catch (Exception ex)
        {
            log?.Warn("Settings", "Failed to read settings.json; using defaults", ex);
        }

        return new AppSettings
        {
            LastBackupDestination = DefaultBackupsDir,
            GitHubRepo = "HowToCode26/ProfileMigrate",
            AutoCheckUpdates = true,
            OldBackupWarnDays = 14,
            PerformanceMode = PerformanceMode.Auto,
            RecentDestinations = new List<string> { DefaultBackupsDir }
        };
    }

    public static void SaveSettings(AppSettings settings, AppLog? log = null)
    {
        try
        {
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(SettingsPath, json);
        }
        catch (Exception ex)
        {
            log?.Warn("Settings", "Could not save settings.json", ex);
        }
    }

    public static void RememberDestination(AppSettings settings, string path, AppLog? log = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        settings.LastBackupDestination = path;
        settings.RecentDestinations.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        settings.RecentDestinations.Insert(0, path);
        if (settings.RecentDestinations.Count > 8)
            settings.RecentDestinations = settings.RecentDestinations.Take(8).ToList();
        SaveSettings(settings, log);
    }

    public static List<AppInstallItem> LoadInstallApps(AppLog? log = null)
    {
        var defaults = new List<AppInstallItem>
        {
            new()
            {
                Name = "Google Chrome",
                WingetId = "Google.Chrome",
                SupportsMachineScope = true,
                Description = "Web browser",
                LocalInstallerPatterns = new List<string> { "*googlechromestandaloneenterprise*.msi", "*chrome*.msi", "*ChromeStandaloneSetup*.exe" },
                MsiArgs = "/qn /norestart",
                ExeArgs = "/silent /install",
                DirectDownloadUrl = "https://dl.google.com/dl/chrome/install/googlechromestandaloneenterprise64.msi",
                DirectInstallerFileName = "googlechromestandaloneenterprise64.msi",
                OfflineDownloadUrl = "https://chromeenterprise.google/download/",
                ExpectedPublisher = "Google",
                MatchInstalledKeywords = new List<string> { "Google Chrome" },
                IsSelected = true
            },
            new()
            {
                Name = "Adobe Acrobat Reader (64-bit)",
                WingetId = "Adobe.Acrobat.Reader.64-bit",
                SupportsMachineScope = true,
                Description = "Free PDF viewer & printing",
                LocalInstallerPatterns = new List<string> { "AcroRdr*.exe", "AcroRdr*.msi", "AcrobatReader*.exe" },
                MsiArgs = "/qn /norestart",
                ExeArgs = "/sAll /rs /rps /msi /norestart /quiet",
                OfflineDownloadUrl = "https://get.adobe.com/reader/enterprise/",
                ExpectedPublisher = "Adobe",
                MatchInstalledKeywords = new List<string> { "Adobe Acrobat", "Adobe Reader" },
                IsSelected = true
            },
            new()
            {
                Name = "7-Zip",
                WingetId = "7zip.7zip",
                SupportsMachineScope = true,
                Description = "File archiver (ZIP, RAR, 7z)",
                LocalInstallerPatterns = new List<string> { "7z*.msi", "7z*.exe" },
                MsiArgs = "/qn /norestart",
                ExeArgs = "/S",
                OfflineDownloadUrl = "https://www.7-zip.org/download.html",
                MatchInstalledKeywords = new List<string> { "7-Zip" },
                IsSelected = true
            },
            new()
            {
                Name = "Zoom Workplace",
                WingetId = "Zoom.Zoom",
                SupportsMachineScope = true,
                Description = "Video conferencing & online meetings",
                LocalInstallerPatterns = new List<string> { "ZoomInstallerFull*.msi", "*Zoom*.msi", "ZoomInstaller*.exe" },
                MsiArgs = "/qn /norestart",
                ExeArgs = "/silent",
                DirectDownloadUrl = "https://zoom.us/client/latest/ZoomInstallerFull.msi?archType=x64",
                DirectInstallerFileName = "ZoomInstallerFull_x64.msi",
                OfflineDownloadUrl = "https://zoom.us/download",
                ExpectedPublisher = "Zoom",
                MatchInstalledKeywords = new List<string> { "Zoom" },
                IsSelected = true
            },
            new()
            {
                Name = "GIMP",
                WingetId = "GIMP.GIMP.3",
                SupportsMachineScope = true,
                Description = "Free image & graphics editor",
                LocalInstallerPatterns = new List<string> { "gimp-*.exe" },
                MsiArgs = "/qn /norestart",
                ExeArgs = "/VERYSILENT /NORESTART /ALLUSERS",
                OfflineDownloadUrl = "https://www.gimp.org/downloads/",
                MatchInstalledKeywords = new List<string> { "GIMP" },
                IsSelected = false
            },
            new()
            {
                Name = "eParakstītājs 3.0",
                WingetId = null,
                SupportsMachineScope = true,
                Description = "Latvian e-signature client (Installers\\ or opens eparaksts.lv)",
                LocalInstallerPatterns = new List<string> { "*eparakstitajs*.msi", "*eparakstitajs*.exe" },
                MsiArgs = "/qn /norestart",
                ExeArgs = "/S",
                FallbackDownloadUrl = "https://www.eparaksts.lv/en/help/downloads",
                OfflineDownloadUrl = "https://www.eparaksts.lv/en/help/downloads",
                MatchInstalledKeywords = new List<string> { "eParakst" },
                IsSelected = false
            },
            new()
            {
                Name = "eID Latvia Middleware",
                WingetId = null,
                SupportsMachineScope = true,
                Description = "Smartcard drivers for eID cards (Installers\\ or opens eparaksts.lv)",
                LocalInstallerPatterns = new List<string> { "*eID*Latvia*.msi", "*eID*Latvia*.exe", "*eid_middleware*.msi" },
                MsiArgs = "/qn /norestart",
                ExeArgs = "/S",
                FallbackDownloadUrl = "https://www.eparaksts.lv/en/help/downloads",
                OfflineDownloadUrl = "https://www.eparaksts.lv/en/help/downloads",
                MatchInstalledKeywords = new List<string> { "eID Latvia", "IDEMIA", "AWP" },
                IsSelected = false
            }
        };

        try
        {
            if (File.Exists(AppsConfigPath))
            {
                var json = File.ReadAllText(AppsConfigPath);
                var custom = JsonSerializer.Deserialize<List<AppInstallItem>>(json, JsonOptions);
                if (custom != null && custom.Count > 0)
                    return custom;
            }
        }
        catch (Exception ex)
        {
            log?.Warn("Settings", "Failed to read apps.json; using built-in software list", ex);
        }

        return defaults;
    }

    public static void ExportAppsTemplate(List<AppInstallItem> currentApps, AppLog? log = null)
    {
        var json = JsonSerializer.Serialize(currentApps, JsonOptions);
        File.WriteAllText(AppsConfigPath, json);
        log?.Info("Settings", $"Exported software configuration to {AppsConfigPath}");
    }
}
