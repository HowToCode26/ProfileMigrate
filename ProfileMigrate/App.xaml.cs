using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Diagnostics;
using System.IO;
using System.Windows;
using ProfileMigrate.Services;
using IOPath = System.IO.Path;

namespace ProfileMigrate;

public partial class App : Application
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    public static AppLog Log { get; private set; } = null!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var (isShadow, originDir, originExe, userArgs) = ParseInternalArgs(e.Args);

        if (userArgs.Length > 0)
            AttachConsole(-1);

        if (!isShadow && TryRelaunchFromLocalShadow(e.Args, out int forwardedCliExit, out bool wasCli))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(wasCli ? forwardedCliExit : 0);
            return;
        }

        if (isShadow && !string.IsNullOrWhiteSpace(originDir))
        {
            SettingsService.ConfigureOrigin(originDir, originExe, isShadowRun: true);
            try { Environment.CurrentDirectory = IOPath.GetTempPath(); } catch { }
        }

        Log = new AppLog(SettingsService.LogsDir, retentionDays: 60);
        var startupSettings = SettingsService.LoadSettings(Log);
        Log.VerboseFileLogging = startupSettings.VerboseFileLogging;
        ToolTipService.ShowDurationProperty.OverrideMetadata(typeof(DependencyObject), new FrameworkPropertyMetadata(25000));
        ToolTipService.InitialShowDelayProperty.OverrideMetadata(typeof(DependencyObject), new FrameworkPropertyMetadata(350));

        DispatcherUnhandledException += (_, a) =>
        {
            Log.WriteCrashSync("Crash", "Unhandled UI exception", a.Exception);
            MessageBox.Show(
                $"An unexpected error occurred:\n{a.Exception.Message}\n\nDetails were saved to:\n{Log.FilePath}",
                "ProfileMigrate Error", MessageBoxButton.OK, MessageBoxImage.Error);
            a.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, a) =>
        {
            Log.WriteCrashSync("Crash", "Unhandled domain exception", a.ExceptionObject as Exception);
        };

        TaskScheduler.UnobservedTaskException += (_, a) =>
        {
            Log.WriteCrashSync("Crash", "Unobserved task exception", a.Exception);
            a.SetObserved();
        };

        var (_, busDesc) = ProcessHelper.DetectExternalBus(SettingsService.TargetExePath);
        string modeNote = SettingsService.IsShadowRun
            ? $" [Shadow-Run from local SSD; Origin: {SettingsService.AppDir} ({busDesc})]"
            : $" [Direct-Run ({busDesc})]";
        Log.Info("Startup", $"ProfileMigrate v{UpdateService.CurrentVersion} started{modeNote}. Log file: {Log.FilePath}");
        Log.LogEnvironmentBanner(UpdateService.CurrentVersion, SettingsService.IsShadowRun, SettingsService.AppDir);

        // Headless CLI mode if user command-line arguments are supplied
        if (userArgs.Length > 0)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            PowerAndStorageGuard.PreventSleep(Log);
            int exitCode;
            try { exitCode = await CliRunner.RunAsync(userArgs, Log); }
            finally { PowerAndStorageGuard.AllowSleep(Log); }
            await Log.CloseAsync();
            Shutdown(exitCode);
            return;
        }

        var win = new MainWindow();
        MainWindow = win;
        win.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            Log?.Info("Shutdown", "Application exiting cleanly.");
            Log?.CloseAsync().Wait(TimeSpan.FromSeconds(2));
        }
        catch { }
        base.OnExit(e);
    }

    public static (bool IsShadow, string? OriginDir, string? OriginExe, string[] UserArgs) ParseInternalArgs(string[] args)
    {
        bool isShadow = false;
        string? originDir = null;
        string? originExe = null;
        var rest = new List<string>();

        foreach (var arg in args)
        {
            if (string.Equals(arg, "--pm-shadow", StringComparison.OrdinalIgnoreCase))
            {
                isShadow = true;
            }
            else if (arg.StartsWith("--pm-origin-dir=", StringComparison.OrdinalIgnoreCase))
            {
                originDir = arg.Substring("--pm-origin-dir=".Length).Trim('"');
            }
            else if (arg.StartsWith("--pm-origin-exe=", StringComparison.OrdinalIgnoreCase))
            {
                originExe = arg.Substring("--pm-origin-exe=".Length).Trim('"');
            }
            else
            {
                rest.Add(arg);
            }
        }

        return (isShadow, originDir, originExe, rest.ToArray());
    }

    /// <summary>
    /// When launched directly from a removable USB flash drive or network share, copies the single-file EXE
    /// to local TEMP and relaunches from SSD. This prevents Windows STATUS_IN_PAGE_ERROR (0xC0000006)
    /// instant process death if the USB flash drive is accidentally unplugged mid-Backup or mid-Restore!
    /// </summary>
    private static bool TryRelaunchFromLocalShadow(string[] originalArgs, out int cliExitCode, out bool wasCli)
    {
        cliExitCode = 0;
        wasCli = originalArgs.Length > 0;

        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                return false;

            var (needsShadow, _) = ProcessHelper.DetectExternalBus(exePath);

            if (!needsShadow)
                return false;

            string shadowDir = IOPath.Combine(IOPath.GetTempPath(), "ProfileMigrate_Shadow");
            Directory.CreateDirectory(shadowDir);

            var fi = new FileInfo(exePath);
            string shadowName = $"ProfileMigrate_{fi.Length}_{fi.LastWriteTimeUtc.Ticks}.exe";
            string shadowPath = IOPath.Combine(shadowDir, shadowName);

            // Prune stale shadow executables from older builds (best-effort)
            try
            {
                foreach (var oldFile in Directory.EnumerateFiles(shadowDir, "ProfileMigrate_*.exe"))
                {
                    if (!string.Equals(oldFile, shadowPath, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(oldFile); } catch { }
                    }
                }
            }
            catch { }

            if (!File.Exists(shadowPath) || new FileInfo(shadowPath).Length != fi.Length)
            {
                string tmpCopy = shadowPath + ".tmp_" + Guid.NewGuid().ToString("N")[..6];
                File.Copy(exePath, tmpCopy, overwrite: true);
                File.Move(tmpCopy, shadowPath, overwrite: true);
            }

            string originDir = IOPath.GetDirectoryName(exePath)!.TrimEnd('\\');
            var psi = new ProcessStartInfo
            {
                FileName = shadowPath,
                WorkingDirectory = IOPath.GetTempPath(),
                UseShellExecute = false
            };
            psi.ArgumentList.Add("--pm-shadow");
            psi.ArgumentList.Add($"--pm-origin-dir={originDir}");
            psi.ArgumentList.Add($"--pm-origin-exe={exePath}");
            foreach (var a in originalArgs)
                psi.ArgumentList.Add(a);

            var child = Process.Start(psi);
            if (child == null)
                return false;

            if (wasCli)
            {
                child.WaitForExit();
                cliExitCode = child.ExitCode;
            }

            return true;
        }
        catch
        {
            // If copying to TEMP fails (e.g., locked down TEMP), fall back cleanly to running in place
            return false;
        }
    }
}
