using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using ProfileMigrate.Models;
using IOPath = System.IO.Path;

namespace ProfileMigrate.Services;

public static class CliRunner
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    public static string? ResolvePassphraseFromFlags(IReadOnlyDictionary<string, string> flags, AppLog? log = null)
    {
        if (flags.TryGetValue("passfile", out var pf) && !string.IsNullOrWhiteSpace(pf))
        {
            if (!File.Exists(pf))
                throw new FileNotFoundException($"Passphrase file not found: {pf}");
            return File.ReadLines(pf).FirstOrDefault()?.TrimEnd('\r', '\n');
        }
        if (flags.TryGetValue("pass", out var inlinePass) && !string.IsNullOrEmpty(inlinePass))
        {
            log?.Warn("CLI", "Passing /pass: on the command line may be recorded by process auditing. Prefer /passfile:<path>.");
            return inlinePass;
        }
        return null;
    }

    public static async Task<int> RunAsync(string[] args, AppLog log)
    {
        AttachConsole(-1);

        var flags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? command = null;

        foreach (var raw in args)
        {
            string a = raw.Trim();
            if (a.StartsWith('/') || a.StartsWith("--"))
            {
                string clean = a.TrimStart('/', '-');
                int sep = clean.IndexOfAny(new[] { ':', '=' });
                if (sep > 0)
                    flags[clean[..sep]] = clean[(sep + 1)..].Trim('"');
                else if (command == null && clean is "backup" or "restore" or "verify" or "help" or "?")
                    command = clean.ToLowerInvariant();
                else
                    flags[clean] = "true";
            }
        }

        if (command is null or "help" or "?")
        {
            PrintUsage();
            return 0;
        }

        using var cts = new CancellationTokenSource();
        var progress = new Progress<TransferProgress>(p =>
        {
            if (p.Percent > 0)
                Console.Write(FormattableString.Invariant($"\r[{p.Percent,5:0.0}%] {p.Stage,-36} {HeavyFileInfo.FormatSize(p.BytesDone)}/{HeavyFileInfo.FormatSize(p.BytesTotal)}   "));
        });

        try
        {
            if (command == "verify")
            {
                if (!flags.TryGetValue("src", out var src) || !Directory.Exists(src))
                {
                    Console.WriteLine("ERROR: /src:<backupFolder> is required for /verify.");
                    return 4;
                }
                var res = await FileCopyEngine.VerifyBackupAsync(src, progress, log, cts.Token).ConfigureAwait(false);
                Console.WriteLine(FormattableString.Invariant($"\nVerify result: {res.Passed:N0}/{res.TotalChecked:N0} OK, {res.Missing} missing, {res.Corrupted} corrupted."));
                return res.IsValid ? 0 : 2;
            }

            if (command == "backup")
            {
                if (!flags.TryGetValue("profile", out var profName) || !flags.TryGetValue("dest", out var dest))
                {
                    Console.WriteLine("ERROR: /profile:<username> and /dest:<folder> are required for /backup.");
                    return 4;
                }

                var profiles = ProfileScannerService.GetUserProfiles(log);
                var prof = profiles.FirstOrDefault(p => string.Equals(p.UserName, profName, StringComparison.OrdinalIgnoreCase));
                if (prof == null)
                {
                    Console.WriteLine($"ERROR: Profile '{profName}' not found.");
                    return 4;
                }

                if (flags.ContainsKey("closeapps"))
                    await ProcessHelper.CloseTargetProcessesGracefullyAsync(prof.Sid, log, 10, cts.Token).ConfigureAwait(false);

                var opts = new BackupOptions
                {
                    SourceProfile = prof,
                    DestinationRoot = dest,
                    Note = flags.GetValueOrDefault("note", ""),
                    BundlePassphrase = ResolvePassphraseFromFlags(flags, log),
                    IncludeWifiProfiles = flags.ContainsKey("wifi"),
                    PerformanceMode = flags.ContainsKey("eco") ? PerformanceMode.Eco : flags.ContainsKey("fast") ? PerformanceMode.Fast : PerformanceMode.Auto,
                    SelectedBrowsers = ProfileScannerService.DetectBrowsers(prof.ProfilePath, log)
                };

                var job = await BackupEngine.RunBackupAsync(opts, log, progress, cts.Token).ConfigureAwait(false);
                Console.WriteLine($"\n{job.SummaryLine}\nOutput: {job.OutputPath}");
                return MapExitCode(job.Status);
            }

            if (command == "restore")
            {
                if (!flags.TryGetValue("src", out var src) || !flags.TryGetValue("profile", out var profName))
                {
                    Console.WriteLine("ERROR: /src:<backupFolder> and /profile:<username> are required for /restore.");
                    return 4;
                }

                string manifestPath = IOPath.Combine(src, "manifest.json");
                if (!File.Exists(manifestPath))
                {
                    Console.WriteLine($"ERROR: manifest.json not found in '{src}'.");
                    return 4;
                }

                var manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(manifestPath), SettingsService.JsonOptions)!;
                var profiles = ProfileScannerService.GetUserProfiles(log);
                var prof = profiles.FirstOrDefault(p => string.Equals(p.UserName, profName, StringComparison.OrdinalIgnoreCase));
                if (prof == null)
                {
                    Console.WriteLine($"ERROR: Target profile '{profName}' not found. Sign in once as that user first.");
                    return 4;
                }

                if (flags.ContainsKey("closeapps") && !flags.ContainsKey("dryrun"))
                    await ProcessHelper.CloseTargetProcessesGracefullyAsync(prof.Sid, log, 10, cts.Token).ConfigureAwait(false);

                var opts = new RestoreOptions
                {
                    BackupFolderPath = src,
                    Manifest = manifest,
                    TargetProfile = prof,
                    DryRun = flags.ContainsKey("dryrun"),
                    ConflictPolicy = flags.ContainsKey("overwrite") ? ConflictPolicy.OverwriteOlder : ConflictPolicy.SkipExisting,
                    ForceReplaceBrowsers = flags.ContainsKey("forcebrowsers"),
                    BundlePassphrase = ResolvePassphraseFromFlags(flags, log),
                    PerformanceMode = flags.ContainsKey("eco") ? PerformanceMode.Eco : flags.ContainsKey("fast") ? PerformanceMode.Fast : PerformanceMode.Auto
                };

                var job = await BackupEngine.RunRestoreAsync(opts, log, progress, cts.Token).ConfigureAwait(false);
                Console.WriteLine($"\n{job.SummaryLine}");
                return MapExitCode(job.Status);
            }

            PrintUsage();
            return 4;
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("\nCancelled.");
            return 3;
        }
        catch (Exception ex)
        {
            log.Error("CLI", "Unhandled CLI error", ex);
            Console.WriteLine($"\nFATAL ERROR: {ex.Message}");
            return 2;
        }
    }

    private static int MapExitCode(JobStatus s) => s switch
    {
        JobStatus.Completed => 0,
        JobStatus.CompletedWithWarnings => 1,
        JobStatus.Cancelled => 3,
        _ => 2
    };

    private static void PrintUsage()
    {
        Console.WriteLine(@"
ProfileMigrate CLI Mode:
  start /wait ProfileMigrate.exe /backup  /profile:<user> /dest:<path> [/note:<text>] [/wifi] [/closeapps] [/passfile:<file>] [/eco|/fast]
  start /wait ProfileMigrate.exe /restore /src:<backupDir> /profile:<user> [/dryrun] [/overwrite] [/forcebrowsers] [/closeapps] [/passfile:<file>] [/eco|/fast]
  start /wait ProfileMigrate.exe /verify  /src:<backupDir>

Note: Because ProfileMigrate.exe is a GUI app (WinExe), invoke via 'start /wait' in cmd or 'Start-Process -Wait -PassThru' in PowerShell to receive the exit code.

Exit codes: 0=Completed, 1=CompletedWithWarnings, 2=Failed, 3=Cancelled, 4=InvalidArguments
");
    }
}
