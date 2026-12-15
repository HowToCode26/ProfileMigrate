using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using ProfileMigrate.Models;
using IOPath = System.IO.Path;

namespace ProfileMigrate.Services;

public static class SoftwareInstallerService
{
    private static readonly TimeSpan InstallerTimeout = TimeSpan.FromMinutes(20);

    public static (string ShortStatus, string Explanation, bool IsDownloadOrHashError) DescribeWingetExitCode(int exitCode)
    {
        uint u = unchecked((uint)exitCode);
        return u switch
        {
            0x00000000 => ("Installed", "Installed successfully", false),
            0x00000BC2 => ("Installed (Reboot Req.)", "Installed; reboot required (3010)", false),
            0x8A15002B => ("Already Installed", "Already installed and up to date", false),
            0x8A150011 => ("Hash/Security Failed", "Installer hash/security check failed (vendor updated file before winget — put offline installer in Installers\\)", true),
            0x80190194 => ("HTTP 404 (Outdated Link)", "Download URL returned HTTP 404 Not Found (vendor removed old version — put offline installer in Installers\\)", true),
            0x80190193 => ("HTTP 403 (Blocked)", "Download blocked with HTTP 403 Forbidden (use Installers\\)", true),
            0x8A150013 => ("Download Failed", "Network/download error while fetching installer", true),
            0x8A150014 => ("Package Not Found", "Package ID not found in winget catalog", false),
            0x8A150010 => ("Installer Failed", "Underlying vendor installer returned an error", false),
            0x8A150006 => ("No Applicable Installer", "No matching installer for this OS/architecture/scope", false),
            0x8A150025 => ("Reboot Required", "Pending Windows reboot blocked installation", false),
            _ => ($"Failed (0x{u:X8})", $"winget exited with code {exitCode} (0x{u:X8})", false)
        };
    }

    public static string? FindLocalInstaller(AppInstallItem app)
    {
        if (!Directory.Exists(SettingsService.InstallersDir) || app.LocalInstallerPatterns.Count == 0)
            return null;

        foreach (var pattern in app.LocalInstallerPatterns)
        {
            try
            {
                var match = Directory.GetFiles(SettingsService.InstallersDir, pattern)
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
                if (!string.IsNullOrEmpty(match))
                    return match;
            }
            catch { }
        }
        return null;
    }

    public static int ApplyOldVsNewComparison(
        IEnumerable<AppInstallItem> installItems,
        List<InstalledAppEntry> oldPcApps,
        List<InstalledAppEntry> currentPcApps,
        AppLog log)
    {
        int preselected = 0;
        foreach (var item in installItems)
        {
            if (item.MatchInstalledKeywords.Count == 0) continue;

            bool onOld = oldPcApps.Any(a => item.MatchInstalledKeywords.Any(k => a.Name.Contains(k, StringComparison.OrdinalIgnoreCase)));
            bool onNew = currentPcApps.Any(a => item.MatchInstalledKeywords.Any(k => a.Name.Contains(k, StringComparison.OrdinalIgnoreCase)));

            if (onOld && !onNew)
            {
                item.IsSelected = true;
                item.MatchNote = "Installed on Old PC — missing here";
                preselected++;
            }
            else if (onNew)
            {
                item.IsSelected = false;
                item.MatchNote = "Already installed on this PC";
                if (item.Status == "Ready")
                {
                    item.Status = "Detected on PC";
                    item.StatusCategory = "Success";
                }
            }
            else
            {
                item.MatchNote = string.Empty;
            }
        }

        if (preselected > 0)
            log.Info("Software", $"Old vs New PC comparison: pre-selected {preselected} missing application(s) on the Software tab.");

        return preselected;
    }

    public static async Task<JobResult> InstallSelectedAppsAsync(
        List<AppInstallItem> apps,
        AppLog log,
        IProgress<TransferProgress>? progress,
        CancellationToken ct)
    {
        var swTotal = Stopwatch.StartNew();
        var result = new JobResult();
        var selected = apps.Where(a => a.IsSelected).ToList();
        if (selected.Count == 0) return result;

        var tracker = new ProgressTracker(0, selected.Count, progress);
        bool wingetChecked = false;
        string? resolvedWingetPath = null;

        for (int idx = 0; idx < selected.Count; idx++)
        {
            ct.ThrowIfCancellationRequested();
            var app = selected[idx];
            var appSw = Stopwatch.StartNew();
            app.FailedDueToWingetDownload = false;
            app.Status = "Installing...";
            app.StatusCategory = "Info";
            tracker.SetStage($"Installing {app.Name} ({idx + 1}/{selected.Count})...");
            log.Info("Software", $"=== Installing [{idx + 1}/{selected.Count}]: {app.Name} ===");

            try
            {
                string? localPath = FindLocalInstaller(app);
                if (localPath != null)
                {
                    await InstallLocalFileAsync(app, localPath, result, log, ct).ConfigureAwait(false);
                }
                else if (!string.IsNullOrWhiteSpace(app.WingetId))
                {
                    if (!wingetChecked)
                    {
                        resolvedWingetPath = await ResolveWingetExecutableAsync(log, ct).ConfigureAwait(false);
                        wingetChecked = true;
                    }

                    if (!string.IsNullOrEmpty(resolvedWingetPath))
                    {
                        bool ok = await InstallViaWingetAsync(resolvedWingetPath, app, result, log, ct).ConfigureAwait(false);
                        if (!ok && app.FailedDueToWingetDownload && !string.IsNullOrWhiteSpace(app.DirectDownloadUrl))
                        {
                            log.Info("Software", $"Attempting direct official installer download for {app.Name}...");
                            await InstallViaDirectDownloadAsync(app, result, log, ct).ConfigureAwait(false);
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(app.DirectDownloadUrl))
                    {
                        log.Warn("Software", $"winget.exe not found; using direct official download for {app.Name}...");
                        await InstallViaDirectDownloadAsync(app, result, log, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        app.Status = "winget Missing";
                        app.StatusCategory = "Warning";
                        app.FailedDueToWingetDownload = true;
                        log.Warn("Software", $"winget.exe is not available on this Windows installation; cannot install {app.Name} online. Put an offline installer into {SettingsService.InstallersDir}.");
                        result.Steps.Add(new StepResult { Name = app.Name, Outcome = StepOutcome.Failed, Detail = "winget.exe not installed (use Installers\\)", Duration = appSw.Elapsed });
                    }
                }
                else if (!string.IsNullOrWhiteSpace(app.FallbackDownloadUrl))
                {
                    log.Info("Software", $"No local installer found for {app.Name} in {SettingsService.InstallersDir}. Opening official download page...");
                    Process.Start(new ProcessStartInfo { FileName = app.FallbackDownloadUrl, UseShellExecute = true });
                    app.Status = "Download Opened";
                    app.StatusCategory = "Warning";
                    result.Steps.Add(new StepResult { Name = app.Name, Outcome = StepOutcome.Warning, Detail = "Opened web download page (no offline installer in Installers\\)", Duration = appSw.Elapsed });
                }
                else
                {
                    app.Status = "No Installer";
                    app.StatusCategory = "Warning";
                    result.Steps.Add(new StepResult { Name = app.Name, Outcome = StepOutcome.Skipped, Detail = "No installer configured", Duration = appSw.Elapsed });
                }
            }
            catch (OperationCanceledException)
            {
                app.Status = "Cancelled";
                app.StatusCategory = "Warning";
                throw;
            }
            catch (Exception ex)
            {
                app.Status = "Error";
                app.StatusCategory = "Error";
                log.Error("Software", $"Installation failed for {app.Name}", ex);
                result.Issues.Add(new FileIssue { Stage = "Software", Path = app.Name, Reason = ex.Message });
                result.Steps.Add(new StepResult { Name = app.Name, Outcome = StepOutcome.Failed, Detail = ex.Message, Duration = appSw.Elapsed });
            }

            tracker.IncrementFiles();
            tracker.Emit(force: true);
        }

        swTotal.Stop();
        result.Elapsed = swTotal.Elapsed;
        result.FinalizeStatus(cancelled: false);
        log.Info("Software", $"=== SOFTWARE INSTALL SUMMARY: {result.Status} in {result.Elapsed:mm\\:ss} ===");
        return result;
    }

    /// <summary>
    /// Locates a working winget.exe even when elevated via over-the-shoulder UAC admin
    /// (where %LOCALAPPDATA%\Microsoft\WindowsApps\winget.exe alias is often absent from PATH).
    /// </summary>
    public static async Task<string?> ResolveWingetExecutableAsync(AppLog log, CancellationToken ct)
    {
        string winAppsRoot = IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
        string localWinAppsDir = IOPath.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            @"Microsoft\WindowsApps");
        string localAlias = IOPath.Combine(localWinAppsDir, "winget.exe");
        string localAppInstallerCli = IOPath.Combine(localWinAppsDir, "AppInstallerCLI.exe");

        var tested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task<string?> TryTestCandidateAsync(string cand)
        {
            if (string.IsNullOrWhiteSpace(cand) || !tested.Add(cand))
                return null;

            try
            {
                if (IOPath.IsPathRooted(cand) && PathSecurity.IsPathSameOrUnder(cand, winAppsRoot))
                {
                    var (sigOk, _, sigDetail) = AuthenticodeHelper.VerifyFileSignature(cand, "Microsoft");
                    if (!sigOk)
                    {
                        log.Warn("Software", $"Rejected winget candidate '{cand}': {sigDetail}");
                        return null;
                    }
                }

                string? workDir = IOPath.IsPathRooted(cand) ? IOPath.GetDirectoryName(cand) : IOPath.GetTempPath();
                var (code, outLines, _) = await ProcessHelper.RunProcessAsync(
                    cand, "--version", log, "Software", ct,
                    timeout: TimeSpan.FromSeconds(12),
                    logCommand: true, logOutputAsDebug: false,
                    workingDirectory: workDir).ConfigureAwait(false);

                if (code == 0)
                {
                    string ver = outLines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? "OK";
                    log.Info("Software", $"Resolved winget.exe ({ver}): {cand}");
                    return cand;
                }
                log.Debug("Software", $"Candidate '{cand}' exited with code {code}.");
            }
            catch (Exception ex)
            {
                log.Debug("Software", $"Candidate '{cand}' failed: {ex.Message}");
            }
            return null;
        }

        // Tier 1 & 2: Fast check of PATH and current admin's App Execution Alias
        foreach (var fastCand in new[] { "winget.exe", localAlias, localAppInstallerCli })
        {
            if (IOPath.IsPathRooted(fastCand) && !File.Exists(fastCand))
                continue;
            string? resolved = await TryTestCandidateAsync(fastCand).ConfigureAwait(false);
            if (resolved != null) return resolved;
        }

        // Tier 2b (Windows 11 cross-user UAC elevation fix):
        // When running as an elevated domain admin inside another user's desktop session, the admin account
        // often has no registered Microsoft.DesktopAppInstaller App Execution Alias yet, while direct launch
        // of C:\Program Files\WindowsApps\...\winget.exe is blocked by MSIX ACLs (Access is denied).
        // Registering the already-installed AppInstaller package for the current elevated admin creates the alias cleanly.
        try
        {
            log.Info("Software", "winget alias missing for current elevated account; registering Microsoft.DesktopAppInstaller package...");
            const string registerCmd =
                "-NoProfile -NonInteractive -Command \"" +
                "try { Add-AppxPackage -RegisterByFamilyName -MainPackage Microsoft.DesktopAppInstaller_8wekyb3d8bbwe -ErrorAction Stop } " +
                "catch { $p = Get-AppxPackage -AllUsers Microsoft.DesktopAppInstaller | Sort-Object Version -Descending | Select-Object -First 1; " +
                "if ($p -and $p.InstallLocation) { Add-AppxPackage -DisableDevelopmentMode -Register (Join-Path $p.InstallLocation 'AppxManifest.xml') -ErrorAction Stop } }\"";

            var (regCode, _, _) = await ProcessHelper.RunProcessAsync(
                "powershell.exe", registerCmd, log, "Software", ct,
                timeout: TimeSpan.FromSeconds(25), logCommand: false, logOutputAsDebug: false).ConfigureAwait(false);
            log.Debug("Software", $"AppInstaller MSIX registration exited with code {regCode}.");

            tested.Remove("winget.exe");
            tested.Remove(localAlias);
            tested.Remove(localAppInstallerCli);

            foreach (var postCand in new[] { localAlias, localAppInstallerCli, "winget.exe" })
            {
                if (IOPath.IsPathRooted(postCand) && !File.Exists(postCand))
                    continue;
                string? resolved = await TryTestCandidateAsync(postCand).ConfigureAwait(false);
                if (resolved != null) return resolved;
            }
        }
        catch (Exception ex)
        {
            log.Debug("Software", $"AppInstaller MSIX registration skipped: {ex.Message}");
        }

        // Tier 3a: Fallback — query machine-wide MSIX AppInstaller package via PowerShell Get-AppxPackage -AllUsers
        var fallbackCandidates = new List<string>();
        try
        {
            var (psCode, psLines, _) = await ProcessHelper.RunProcessAsync(
                "powershell.exe",
                "-NoProfile -NonInteractive -Command \"$p = Get-AppxPackage -AllUsers Microsoft.DesktopAppInstaller | Sort-Object Version -Descending | Select-Object -First 1; if ($p -and $p.InstallLocation) { Join-Path $p.InstallLocation 'winget.exe' }\"",
                log, "Software", ct, timeout: TimeSpan.FromSeconds(15), logCommand: false, logOutputAsDebug: false).ConfigureAwait(false);

            if (psCode == 0)
            {
                foreach (var line in psLines)
                {
                    string trimmed = line.Trim();
                    if (trimmed.EndsWith("winget.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(trimmed))
                    {
                        fallbackCandidates.Add(trimmed);
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            log.Debug("Software", $"PowerShell AppxPackage lookup for winget skipped: {ex.Message}");
        }

        // Tier 3b: Direct scan of Program Files\WindowsApps if readable
        // Security: NEVER execute winget.exe from other users' profiles (prevents local privilege escalation on shared PCs).
        try
        {
            if (Directory.Exists(winAppsRoot))
            {
                foreach (var dir in Directory.GetDirectories(winAppsRoot, "Microsoft.DesktopAppInstaller_*_x64__8wekyb3d8bbwe")
                                             .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    string exe = IOPath.Combine(dir, "winget.exe");
                    if (File.Exists(exe))
                        fallbackCandidates.Add(exe);
                }
            }
        }
        catch { }

        foreach (var cand in fallbackCandidates)
        {
            string? resolved = await TryTestCandidateAsync(cand).ConfigureAwait(false);
            if (resolved != null) return resolved;
        }

        log.Warn("Software", "Could not locate a working winget.exe on this machine (checked PATH, MSIX alias registration, and WindowsApps package).");
        return null;
    }

    private static async Task InstallViaDirectDownloadAsync(AppInstallItem app, JobResult result, AppLog log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(app.DirectDownloadUrl)) return;

        string fileName = !string.IsNullOrWhiteSpace(app.DirectInstallerFileName)
            ? app.DirectInstallerFileName
            : PathSecurity.SanitizeFileName(app.Name) + ".msi";
        string tempDir = IOPath.Combine(IOPath.GetTempPath(), "ProfileMigrate_Downloads");
        Directory.CreateDirectory(tempDir);
        string downloadedPath = IOPath.Combine(tempDir, fileName);

        try
        {
            app.Status = "Downloading...";
            app.StatusCategory = "Info";
            log.Info("Software", $"Downloading official installer for {app.Name} from {app.DirectDownloadUrl}...");

            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"ProfileMigrate/{UpdateService.CurrentVersion}");

            using (var resp = await http.GetAsync(app.DirectDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var dst = new FileStream(downloadedPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await src.CopyToAsync(dst, ct).ConfigureAwait(false);
            }

            app.Status = "Installing...";
            await InstallLocalFileAsync(app, downloadedPath, result, log, ct).ConfigureAwait(false);
        }
        finally
        {
            try { if (File.Exists(downloadedPath)) File.Delete(downloadedPath); } catch { }
        }
    }

    private static async Task InstallLocalFileAsync(AppInstallItem app, string localPath, JobResult result, AppLog log, CancellationToken ct)
    {
        bool isMsi = localPath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase);
        log.Info("Software", $"Using installer package: {localPath}");

        var (sigOk, signer, sigDetail) = AuthenticodeHelper.VerifyFileSignature(localPath, app.ExpectedPublisher);
        log.FileOnly(sigOk ? LogLevel.Info : LogLevel.Warn, "Software", $"Authenticode check for {IOPath.GetFileName(localPath)}: {sigDetail}", hardFlush: true);
        if (!sigOk)
        {
            app.Status = "Signature Failed";
            app.StatusCategory = "Error";
            log.Error("Software", $"Refused to run elevated installer for {app.Name}: {sigDetail}");
            result.Issues.Add(new FileIssue { Stage = "Software", Path = localPath, Reason = sigDetail });
            result.Steps.Add(new StepResult { Name = app.Name, Outcome = StepOutcome.Failed, Detail = sigDetail });
            return;
        }
        log.Info("Software", $"  Verified publisher signature: {signer}");

        int exitCode = 0;
        List<string> lastOutput = new();

        for (int attempt = 1; attempt <= 2; attempt++)
        {
            if (isMsi)
            {
                string msiArgs = $"/i \"{localPath}\" {app.MsiArgs ?? "/qn /norestart"}";
                (exitCode, lastOutput, _) = await ProcessHelper.RunProcessAsync("msiexec.exe", msiArgs, log, "Software", ct, timeout: InstallerTimeout).ConfigureAwait(false);
            }
            else
            {
                string exeArgs = app.ExeArgs ?? "/S";
                (exitCode, lastOutput, _) = await ProcessHelper.RunProcessAsync(localPath, exeArgs, log, "Software", ct, timeout: InstallerTimeout).ConfigureAwait(false);
            }

            if (isMsi && exitCode == 1618 && attempt == 1)
            {
                log.Warn("Software", $"Windows Installer busy (code 1618) for {app.Name}. Retrying in 15 seconds...");
                await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                continue;
            }
            break;
        }

        if (exitCode == 0 || exitCode == 3010 || exitCode == 1641)
        {
            app.Status = exitCode == 0 ? "Installed" : "Installed (Reboot Req.)";
            app.StatusCategory = "Success";
            app.FailedDueToWingetDownload = false;
            log.Info("Software", $"[OK] {app.Name} installed cleanly (exit {exitCode}).");
            result.Steps.Add(new StepResult { Name = app.Name, Outcome = StepOutcome.Ok, Detail = $"Installed OK (code {exitCode})" });
        }
        else
        {
            app.Status = $"Failed (code {exitCode})";
            app.StatusCategory = "Error";
            log.Error("Software", $"{app.Name} installer exited with code {exitCode}.");
            LogTailOutput(lastOutput, log);
            result.Issues.Add(new FileIssue { Stage = "Software", Path = app.Name, Reason = $"Installer exit code {exitCode}" });
            result.Steps.Add(new StepResult { Name = app.Name, Outcome = StepOutcome.Failed, Detail = $"Exit code {exitCode}" });
        }
    }

    private static async Task<bool> InstallViaWingetAsync(string wingetExe, AppInstallItem app, JobResult result, AppLog log, CancellationToken ct)
    {
        string? workDir = IOPath.IsPathRooted(wingetExe) ? IOPath.GetDirectoryName(wingetExe) : IOPath.GetTempPath();
        string scopeArg = app.SupportsMachineScope ? "--scope machine " : "";
        string args = $"install --id \"{app.WingetId}\" --source winget -e {scopeArg}--silent --accept-package-agreements --accept-source-agreements";

        var (exitCode, outputLines, _) = await ProcessHelper.RunProcessAsync(
            wingetExe, args, log, "Software", ct, Encoding.UTF8, timeout: InstallerTimeout, workingDirectory: workDir).ConfigureAwait(false);
        var (_, _, isDownloadOrHash) = DescribeWingetExitCode(exitCode);

        if (exitCode != 0 && exitCode != 3010 && exitCode != -1978335189 && !isDownloadOrHash && app.SupportsMachineScope)
        {
            log.Warn("Software", $"winget --scope machine returned 0x{unchecked((uint)exitCode):X8} for {app.Name}; retrying with default scope...");
            string fallbackArgs = $"install --id \"{app.WingetId}\" --source winget -e --silent --accept-package-agreements --accept-source-agreements";
            (exitCode, outputLines, _) = await ProcessHelper.RunProcessAsync(
                wingetExe, fallbackArgs, log, "Software", ct, Encoding.UTF8, timeout: InstallerTimeout, workingDirectory: workDir).ConfigureAwait(false);
        }

        var (shortStatus, explanation, isDlErr) = DescribeWingetExitCode(exitCode);

        if (exitCode == 0 || exitCode == 3010 || exitCode == -1978335189)
        {
            app.Status = shortStatus;
            app.StatusCategory = "Success";
            log.Info("Software", $"[OK] {app.Name}: {explanation}.");
            result.Steps.Add(new StepResult { Name = app.Name, Outcome = StepOutcome.Ok, Detail = explanation });
            return true;
        }

        app.FailedDueToWingetDownload = isDlErr;

        // If we are about to fall back to DirectDownloadUrl, don't log a final Failed step yet
        if (isDlErr && !string.IsNullOrWhiteSpace(app.DirectDownloadUrl))
        {
            log.Warn("Software", $"winget failed for {app.Name} ({explanation}); will try direct official download.");
            return false;
        }

        app.Status = shortStatus;
        app.StatusCategory = "Error";
        log.Error("Software", $"{app.Name}: {explanation}.");
        LogTailOutput(outputLines, log);
        if (isDlErr && !string.IsNullOrWhiteSpace(app.OfflineDownloadUrl))
            log.Warn("Software", $"  Tip: Download offline installer from {app.OfflineDownloadUrl} and place it in {SettingsService.InstallersDir}");

        result.Issues.Add(new FileIssue { Stage = "Software", Path = app.Name, Reason = explanation });
        result.Steps.Add(new StepResult { Name = app.Name, Outcome = StepOutcome.Failed, Detail = explanation });
        return false;
    }

    private static void LogTailOutput(List<string> lines, AppLog log)
    {
        var meaningful = lines
            .Where(l => !string.IsNullOrWhiteSpace(l) && l.Any(char.IsLetterOrDigit))
            .Where(l => !l.StartsWith("█", StringComparison.Ordinal) && !l.StartsWith("-", StringComparison.Ordinal))
            .TakeLast(4)
            .ToList();

        foreach (var l in meaningful)
            log.Warn("Software", "  winget/installer: " + l);
    }

    public static async Task<(int Downloaded, int Skipped, int Failed)> DownloadOfflineInstallersAsync(
        IEnumerable<AppInstallItem> apps,
        AppLog log,
        IProgress<TransferProgress>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(SettingsService.InstallersDir);
        var downloadable = apps.Where(a => !string.IsNullOrWhiteSpace(a.DirectDownloadUrl)).ToList();
        var tracker = new ProgressTracker(0, downloadable.Count, progress, log);
        int downloaded = 0, skipped = 0, failed = 0;

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"ProfileMigrate/{UpdateService.CurrentVersion}");

        for (int i = 0; i < downloadable.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var app = downloadable[i];
            string fileName = !string.IsNullOrWhiteSpace(app.DirectInstallerFileName)
                ? app.DirectInstallerFileName
                : PathSecurity.SanitizeFileName(app.Name) + ".msi";
            string destPath = IOPath.Combine(SettingsService.InstallersDir, fileName);
            string tmpPath = destPath + ".pmtmp";

            tracker.SetStage($"Downloading offline installer: {app.Name} ({i + 1}/{downloadable.Count})...");
            app.Status = "Downloading...";
            app.StatusCategory = "Info";

            try
            {
                log.Info("Software", $"Downloading offline installer for {app.Name} -> {destPath}");
                using var resp = await http.GetAsync(app.DirectDownloadUrl!, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    await src.CopyToAsync(dst, ct).ConfigureAwait(false);
                    dst.Flush(flushToDisk: true);
                }

                var (dlSigOk, dlSigner, dlSigDetail) = AuthenticodeHelper.VerifyFileSignature(tmpPath, app.ExpectedPublisher);
                if (!dlSigOk)
                {
                    try { File.Delete(tmpPath); } catch { }
                    throw new InvalidOperationException($"Downloaded installer failed Authenticode check: {dlSigDetail}");
                }
                File.Move(tmpPath, destPath, overwrite: true);
                log.FileOnly(LogLevel.Info, "Software", $"Verified offline installer signature ({dlSigner}): {fileName}", hardFlush: true);
                app.Status = "Offline Ready";
                app.StatusCategory = "Success";
                downloaded++;
                log.Info("Software", $"[OK] Saved offline installer: {fileName}");
            }
            catch (OperationCanceledException)
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                app.Status = "Download Error";
                app.StatusCategory = "Warning";
                failed++;
                log.Warn("Software", $"Failed downloading offline installer for {app.Name}", ex);
            }

            tracker.IncrementFiles();
            tracker.Emit(force: true);
        }

        foreach (var manual in apps.Where(a => string.IsNullOrWhiteSpace(a.DirectDownloadUrl)))
        {
            skipped++;
            log.FileOnly(LogLevel.Info, "Software", $"No direct offline URL configured for {manual.Name}; place manually in {SettingsService.InstallersDir}.");
        }

        return (downloaded, skipped, failed);
    }
}
