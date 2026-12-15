using System.Management;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace ProfileMigrate.Services;

public static class ProcessHelper
{
    private const uint TokenQuery = 0x0008;
    private const int TokenUserClass = 1;

    private static readonly string[] TargetAppProcessNames =
    {
        "chrome", "msedge", "firefox", "opera", "brave", "vivaldi", "browser", "outlook"
    };

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation,
        int tokenInformationLength, out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        IntPtr hDevice, uint dwIoControlCode,
        ref STORAGE_PROPERTY_QUERY lpInBuffer, int nInBufferSize,
        byte[] lpOutBuffer, int nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);

    [StructLayout(LayoutKind.Sequential)]
    private struct STORAGE_PROPERTY_QUERY
    {
        public uint PropertyId;
        public uint QueryType;
        public byte AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_USER
    {
        public SID_AND_ATTRIBUTES User;
    }

    static ProcessHelper()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static Encoding OemEncoding
    {
        get
        {
            try
            {
                int cp = (int)GetOEMCP();
                return cp > 0 ? Encoding.GetEncoding(cp) : Encoding.UTF8;
            }
            catch { return Encoding.UTF8; }
        }
    }

    public static (bool IsUsbOrNetwork, string BusDescription) DetectExternalBus(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return (false, "Unknown");
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return (true, "Network (UNC)");

        string? root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':')
            return (false, "Unknown");

        try
        {
            var di = new DriveInfo(root);
            if (di.DriveType == DriveType.Network) return (true, "Network");
            if (di.DriveType == DriveType.Removable) return (true, "Removable USB");

            string volumeDev = @"\\.\" + root[..2];
            const uint fileShareReadWrite = 0x1 | 0x2;
            const uint openExisting = 3;
            const uint ioctlStorageQueryProperty = 0x002D1400;

            IntPtr hVol = CreateFile(volumeDev, 0, fileShareReadWrite, IntPtr.Zero, openExisting, 0, IntPtr.Zero);
            if (hVol != IntPtr.Zero && hVol != new IntPtr(-1))
            {
                try
                {
                    var query = new STORAGE_PROPERTY_QUERY { PropertyId = 0, QueryType = 0 };
                    byte[] outBuf = new byte[1024];
                    if (DeviceIoControl(hVol, ioctlStorageQueryProperty, ref query, Marshal.SizeOf<STORAGE_PROPERTY_QUERY>(),
                                        outBuf, outBuf.Length, out uint returned, IntPtr.Zero) && returned >= 32)
                    {
                        int busType = BitConverter.ToInt32(outBuf, 28);
                        if (busType == 7)
                            return (true, "Fixed USB (SSD/HDD)");
                        return (false, $"Internal (BusType={busType})");
                    }
                }
                finally
                {
                    CloseHandle(hVol);
                }
            }

            return (false, di.DriveType.ToString());
        }
        catch
        {
            return (false, "Unknown");
        }
    }

    public static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    /// <summary>
    /// Detects the SID of the interactive desktop user (owner of explorer.exe in the current Windows session).
    /// Essential when a standard user elevates ProfileMigrate via UAC using a separate admin account.
    /// </summary>
    public static string? TryGetInteractiveDesktopUserSid(AppLog? log = null)
    {
        try
        {
            int currentSessionId = Process.GetCurrentProcess().SessionId;
            foreach (var proc in Process.GetProcessesByName("explorer"))
            {
                using (proc)
                {
                    try
                    {
                        if (proc.SessionId != currentSessionId) continue;
                        string? sid = TryGetProcessOwnerSid(proc);
                        if (!string.IsNullOrWhiteSpace(sid))
                            return sid;
                    }
                    catch (Exception ex)
                    {
                        log?.Debug("Process", $"Could not inspect explorer.exe PID {proc.Id}: {ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            log?.Debug("Process", $"Could not determine interactive desktop user SID: {ex.Message}");
        }
        return null;
    }

    public static async Task<(int ExitCode, List<string> OutputLines, TimeSpan Duration)> RunProcessAsync(
        string fileName,
        string arguments,
        AppLog? log,
        string logArea,
        CancellationToken ct,
        Encoding? outputEncoding = null,
        TimeSpan? timeout = null,
        bool logCommand = true,
        bool logOutputAsDebug = true,
        string? workingDirectory = null)
    {
        var sw = Stopwatch.StartNew();
        var lines = new List<string>();
        var lockObj = new object();

        if (logCommand)
            log?.Debug(logArea, $"Exec: {fileName} {arguments}");

        string safeWorkDir = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
            ? workingDirectory
            : Path.GetTempPath();

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = safeWorkDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = outputEncoding ?? Encoding.UTF8,
            StandardErrorEncoding = outputEncoding ?? Encoding.UTF8
        };

        using var process = new Process { StartInfo = psi };

        process.OutputDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            string line = e.Data.Trim();
            lock (lockObj) { lines.Add(line); }
            if (logOutputAsDebug) log?.Debug(logArea, "  " + line);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            string line = "[ERR] " + e.Data.Trim();
            lock (lockObj) { lines.Add(line); }
            if (logOutputAsDebug) log?.Debug(logArea, "  " + line);
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var linkedCts = timeout.HasValue
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : null;
        if (timeout.HasValue)
            linkedCts!.CancelAfter(timeout.Value);

        var waitToken = linkedCts?.Token ?? ct;

        try
        {
            await process.WaitForExitAsync(waitToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception killEx)
            {
                log?.Warn(logArea, $"Failed to terminate process {fileName}", killEx);
            }

            if (timeout.HasValue && !ct.IsCancellationRequested)
            {
                sw.Stop();
                string msg = FormattableString.Invariant($"Process '{fileName}' timed out after {timeout.Value.TotalMinutes:0.#} minutes.");
                log?.Error(logArea, msg);
                throw new TimeoutException(msg);
            }
            throw;
        }

        sw.Stop();
        int exitCode = process.ExitCode;
        if (logCommand)
            log?.Debug(logArea, FormattableString.Invariant($"Exit {exitCode} in {sw.Elapsed.TotalSeconds:0.0}s: {fileName}"));

        return (exitCode, lines, sw.Elapsed);
    }

    public static string? TryGetProcessOwnerSid(Process process)
    {
        IntPtr tokenHandle = IntPtr.Zero;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(process.Handle, TokenQuery, out tokenHandle))
                return null;

            GetTokenInformation(tokenHandle, TokenUserClass, IntPtr.Zero, 0, out int length);
            if (length <= 0) return null;

            buffer = Marshal.AllocHGlobal(length);
            if (!GetTokenInformation(tokenHandle, TokenUserClass, buffer, length, out _))
                return null;

            var tokenUser = Marshal.PtrToStructure<TOKEN_USER>(buffer);
            var sid = new SecurityIdentifier(tokenUser.User.Sid);
            return sid.Value;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            if (tokenHandle != IntPtr.Zero) CloseHandle(tokenHandle);
        }
    }

    public static List<string> FindRunningTargetProcesses(string? ownerSid)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in TargetAppProcessNames)
        {
            try
            {
                foreach (var proc in Process.GetProcessesByName(name))
                {
                    using (proc)
                    {
                        if (!string.IsNullOrEmpty(ownerSid))
                        {
                            string? pSid = TryGetProcessOwnerSid(proc);
                            if (string.IsNullOrEmpty(pSid) || !string.Equals(pSid, ownerSid, StringComparison.OrdinalIgnoreCase))
                                continue;
                        }
                        found.Add(name);
                        break;
                    }
                }
            }
            catch { }
        }
        return found.OrderBy(x => x).ToList();
    }

    public static async Task<(int GracefulClosed, int ForceKilled)> CloseTargetProcessesGracefullyAsync(
        string? ownerSid,
        AppLog log,
        int waitSeconds = 10,
        CancellationToken ct = default)
    {
        var targets = new List<Process>();
        foreach (var name in TargetAppProcessNames)
        {
            try
            {
                foreach (var proc in Process.GetProcessesByName(name))
                {
                    if (!string.IsNullOrEmpty(ownerSid))
                    {
                        string? pSid = TryGetProcessOwnerSid(proc);
                        if (string.IsNullOrEmpty(pSid) || !string.Equals(pSid, ownerSid, StringComparison.OrdinalIgnoreCase))
                        {
                            proc.Dispose();
                            continue;
                        }
                    }
                    targets.Add(proc);
                }
            }
            catch (Exception ex)
            {
                log.Warn("Process", $"Could not inspect processes named '{name}'", ex);
            }
        }

        if (targets.Count == 0)
            return (0, 0);

        log.Info("Process", $"Requesting graceful close for {targets.Count} browser/Outlook process(es) (waiting up to {waitSeconds}s)...");

        foreach (var p in targets)
        {
            try
            {
                if (!p.HasExited && p.MainWindowHandle != IntPtr.Zero)
                    p.CloseMainWindow();
            }
            catch (Exception ex)
            {
                log.Debug("Process", $"CloseMainWindow failed for {p.ProcessName}: {ex.Message}");
            }
        }

        var deadline = DateTime.UtcNow.AddSeconds(waitSeconds);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            bool anyAlive = false;
            foreach (var p in targets)
            {
                try { if (!p.HasExited) { anyAlive = true; break; } }
                catch { }
            }
            if (!anyAlive) break;
            await Task.Delay(350, ct).ConfigureAwait(false);
        }

        int graceful = 0;
        int killed = 0;
        foreach (var p in targets)
        {
            using (p)
            {
                try
                {
                    if (p.HasExited)
                    {
                        graceful++;
                    }
                    else
                    {
                        log.Warn("Process", $"Process '{p.ProcessName}' (PID {p.Id}) did not exit gracefully; force closing.");
                        p.Kill(entireProcessTree: true);
                        killed++;
                    }
                }
                catch (Exception ex)
                {
                    log.Debug("Process", $"Could not kill process PID {p.Id}: {ex.Message}");
                }
            }
        }

        return (graceful, killed);
    }

    public static Task<bool?> IsDriveBitLockerProtectedAsync(string path, AppLog? log, CancellationToken ct = default)
    {
        return Task.Run<bool?>(() =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
                    return null;

                string? root = Path.GetPathRoot(path);
                if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':')
                    return null;

                string drive = root[..2].ToUpperInvariant();
                var scope = new ManagementScope(@"\\.\root\CIMV2\Security\MicrosoftVolumeEncryption");
                scope.Connect();
                using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery($"SELECT ProtectionStatus FROM Win32_EncryptableVolume WHERE DriveLetter = '{drive}'"));
                foreach (ManagementObject vol in searcher.Get())
                {
                    using (vol)
                    {
                        var raw = vol["ProtectionStatus"];
                        if (raw != null)
                        {
                            uint st = Convert.ToUInt32(raw);
                            return st == 1;
                        }
                    }
                }
                return null;
            }
            catch (Exception ex)
            {
                log?.Debug("BitLocker", $"WMI BitLocker query unavailable: {ex.Message}");
                return null;
            }
        }, ct);
    }

    public static void DeleteDirectoryForce(string path, AppLog? log = null)
    {
        string extPath = PathSecurity.ToExtendedPath(path);
        if (!Directory.Exists(extPath)) return;

        var enumOpts = new System.IO.EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        foreach (var file in Directory.EnumerateFiles(extPath, "*", enumOpts))
        {
            try
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            catch (Exception ex)
            {
                log?.Debug("Cleanup", $"Could not reset attributes on {file}: {ex.Message}");
            }
        }
        Directory.Delete(extPath, recursive: true);
    }
}
