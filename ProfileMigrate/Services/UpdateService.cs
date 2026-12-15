using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProfileMigrate.Models;
using IOPath = System.IO.Path;

namespace ProfileMigrate.Services;

public static partial class UpdateService
{
    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256HexRegex();

    public static string CurrentVersion
    {
        get
        {
            var infoVer = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(infoVer))
                return PathSecurity.NormalizeVersion(infoVer);

            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            return ver != null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "1.0.0";
        }
    }

    public static bool TryParseStrictSha256(string? shaFileContent, out string normalizedHex)
    {
        normalizedHex = string.Empty;
        if (string.IsNullOrWhiteSpace(shaFileContent)) return false;
        string token = shaFileContent.Trim().Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (!Sha256HexRegex().IsMatch(token)) return false;
        normalizedHex = token.ToLowerInvariant();
        return true;
    }

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(string gitHubRepo, AppLog? log, CancellationToken ct)
    {
        var result = new UpdateCheckResult { CurrentVersion = CurrentVersion };
        if (string.IsNullOrWhiteSpace(gitHubRepo) || !gitHubRepo.Contains('/'))
        {
            result.ErrorMessage = "Invalid GitHub repository format (expected Owner/Repo).";
            return result;
        }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"ProfileMigrate/{CurrentVersion}");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

            string apiUrl = $"https://api.github.com/repos/{gitHubRepo.Trim()}/releases/latest";
            using var resp = await http.GetAsync(apiUrl, ct).ConfigureAwait(false);

            if ((int)resp.StatusCode == 404)
            {
                result.ErrorMessage = "No published releases found on GitHub yet.";
                return result;
            }

            resp.EnsureSuccessStatusCode();
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out var tEl) ? (tEl.GetString() ?? "") : "";
            string cleanLatest = PathSecurity.NormalizeVersion(tag);
            result.LatestVersion = cleanLatest;
            result.ReleasePageUrl = root.TryGetProperty("html_url", out var hEl) ? hEl.GetString() : null;
            result.ReleaseNotes = root.TryGetProperty("body", out var bEl) ? (bEl.GetString() ?? "") : "";

            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    string assetName = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                    string? url = asset.TryGetProperty("browser_download_url", out var uEl) ? uEl.GetString() : null;
                    if (assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        result.DownloadUrl = url;
                    else if (assetName.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
                        result.Sha256Url = url;
                }
            }

            if (Version.TryParse(cleanLatest, out var latestVer) &&
                Version.TryParse(PathSecurity.NormalizeVersion(CurrentVersion), out var currentVer))
            {
                result.IsUpdateAvailable = latestVer > currentVer;
            }
        }
        catch (Exception ex)
        {
            result.ErrorMessage = ex.Message;
            log?.Debug("Update", $"Update check failed: {ex.Message}");
        }

        return result;
    }

    public static async Task DownloadAndApplyUpdateAsync(
        UpdateCheckResult update,
        AppLog log,
        IProgress<TransferProgress>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(update.DownloadUrl))
            throw new InvalidOperationException("Release does not contain a downloadable .exe asset.");

        if (string.IsNullOrWhiteSpace(update.Sha256Url))
            throw new InvalidOperationException("Update refused: release does not include a required .sha256 checksum asset.");

        string? currentExe = SettingsService.TargetExePath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
            throw new InvalidOperationException("Cannot locate running executable path.");

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"ProfileMigrate/{CurrentVersion}");

        log.Info("Update", $"Fetching SHA-256 checksum from {update.Sha256Url}...");
        string shaText = await http.GetStringAsync(update.Sha256Url, ct).ConfigureAwait(false);
        if (!TryParseStrictSha256(shaText, out string expectedHash))
            throw new InvalidOperationException("Update refused: .sha256 asset did not contain a valid 64-character hexadecimal SHA-256 hash.");

        string newExePath = currentExe + ".new";
        log.Info("Update", $"Downloading v{update.LatestVersion} from {update.DownloadUrl}...");

        try
        {
            using (var resp = await http.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                long totalBytes = resp.Content.Headers.ContentLength ?? 0;
                var tracker = new ProgressTracker(totalBytes, 1, progress, log);
                tracker.SetStage($"Downloading ProfileMigrate v{update.LatestVersion}...");

                await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var dst = new FileStream(newExePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

                var buffer = new byte[81920];
                int read;
                while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    tracker.AddBytes(read);
                }
                dst.Flush(flushToDisk: true);
                tracker.IncrementFiles();
                tracker.Emit(force: true);
            }

            log.Info("Update", "Verifying SHA-256 checksum of downloaded update...");
            string actualHash = await FileCopyEngine.ComputeFileSha256Async(newExePath, ct).ConfigureAwait(false);
            if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Update SHA-256 verification FAILED! Expected {expectedHash[..16]}..., got {actualHash[..16]}.... Download discarded.");

            log.Info("Update", $"SHA-256 verified OK ({actualHash[..16]}...).");
        }
        catch
        {
            try { if (File.Exists(newExePath)) File.Delete(newExePath); } catch { }
            throw;
        }

        log.Info("Update", "Applying update and restarting ProfileMigrate...");

        string batPath = IOPath.Combine(IOPath.GetTempPath(), $"pm_update_{Guid.NewGuid():N}.cmd");
        string errLogPath = IOPath.Combine(IOPath.GetTempPath(), "pm_update_error.log");
        int pid = Environment.ProcessId;
        string script = $@"@echo off
chcp 65001 >nul
:waitloop
tasklist /FI ""PID eq {pid}"" 2>nul | find ""{pid}"" >nul
if not errorlevel 1 (
    timeout /t 1 /nobreak >nul
    goto waitloop
)
set /a tries=0
:moveloop
set /a tries+=1
move /Y ""{newExePath}"" ""{currentExe}"" >nul 2>&1
if errorlevel 1 (
    if %tries% LSS 10 (
        timeout /t 1 /nobreak >nul
        goto moveloop
    )
    echo [%DATE% %TIME%] Could not replace {currentExe} after 10 attempts. > ""{errLogPath}""
    del ""%~f0""
    exit /b 1
)
start """" ""{currentExe}""
del ""%~f0""
";
        File.WriteAllText(batPath, script, new UTF8Encoding(false));

        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/C \"{batPath}\"",
            CreateNoWindow = true,
            UseShellExecute = false
        });
    }
}
