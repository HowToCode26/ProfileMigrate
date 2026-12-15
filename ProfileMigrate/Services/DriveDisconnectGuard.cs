using System.IO;
using IOPath = System.IO.Path;

namespace ProfileMigrate.Services;

public sealed class DriveDisconnectGuard
{
    private readonly string _originalRoot;
    private readonly string? _markerFileName;
    private readonly Func<string, string, CancellationToken, Task<bool>>? _promptRetryAsync;
    private readonly SemaphoreSlim _recoveryGate = new(1, 1);
    private readonly object _pauseLock = new();
    private readonly object _rootsLock = new();
    private readonly List<string> _knownRoots = new();

    private volatile string _currentRoot;
    private TaskCompletionSource<bool>? _pauseTcs;
    private int _consecutiveIoErrors;

    public string OriginalRoot => _originalRoot;
    public string CurrentRoot => _currentRoot;
    public bool WasRemapped => !string.Equals(_originalRoot, _currentRoot, StringComparison.OrdinalIgnoreCase);

    public DriveDisconnectGuard(
        string watchedRootPath,
        Func<string, string, CancellationToken, Task<bool>>? promptRetryAsync,
        string? markerFileName = null)
    {
        _originalRoot = watchedRootPath.TrimEnd('\\');
        _currentRoot = _originalRoot;
        _knownRoots.Add(_originalRoot);
        _promptRetryAsync = promptRetryAsync;
        _markerFileName = markerFileName;
    }

    /// <summary>Updates the active root path (used after reconnection under a new drive letter or in tests).</summary>
    public void UpdateActiveRoot(string newRoot)
    {
        string clean = newRoot.TrimEnd('\\');
        lock (_rootsLock)
        {
            if (!_knownRoots.Contains(clean, StringComparer.OrdinalIgnoreCase))
                _knownRoots.Add(clean);
            _currentRoot = clean;
        }
    }

    public string RemapPath(string path)
    {
        if (string.IsNullOrEmpty(path))
            return path;

        string active = _currentRoot;
        string cleanPath = path.TrimEnd('\\');
        if (string.Equals(cleanPath, active, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(active + "\\", StringComparison.OrdinalIgnoreCase))
            return path;

        string[] snapshot;
        lock (_rootsLock) { snapshot = _knownRoots.ToArray(); }

        foreach (var oldRoot in snapshot)
        {
            if (string.Equals(oldRoot, active, StringComparison.OrdinalIgnoreCase))
                continue;

            if (string.Equals(cleanPath, oldRoot, StringComparison.OrdinalIgnoreCase))
                return active;

            string oldPrefix = oldRoot + "\\";
            if (path.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
                return active + "\\" + path.Substring(oldPrefix.Length);
        }

        return path;
    }

    public void RecordSuccess()
    {
        Interlocked.Exchange(ref _consecutiveIoErrors, 0);
    }

    public async Task WaitIfPausedAsync(CancellationToken ct)
    {
        Task? waitTask;
        lock (_pauseLock)
        {
            waitTask = _pauseTcs?.Task;
        }
        if (waitTask != null)
            await waitTask.WaitAsync(ct).ConfigureAwait(false);
    }

    public static bool IsDriveOrShareReachable(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
                return Directory.Exists(path) || Directory.Exists(IOPath.GetPathRoot(path) ?? "");

            string? root = IOPath.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return false;
            var di = new DriveInfo(root);
            return di.IsReady && Directory.Exists(root);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsDeviceDisconnectHResult(int hresult)
    {
        unchecked
        {
            return hresult == (int)0x80070015 || // ERROR_NOT_READY
                   hresult == (int)0x80070037 || // ERROR_DEV_NOT_EXIST
                   hresult == (int)0x80070040 || // ERROR_NETNAME_DELETED
                   hresult == (int)0x8007048F || // ERROR_DEVICE_NOT_CONNECTED
                   hresult == (int)0x8007001F || // ERROR_GEN_FAILURE
                   hresult == (int)0x8007000F || // ERROR_INVALID_DRIVE
                   hresult == (int)0x80070003 || // ERROR_PATH_NOT_FOUND
                   hresult == (int)0x80070002 || // ERROR_FILE_NOT_FOUND
                   hresult == (int)0x800703EE || // ERROR_FILE_INVALID (volume dismounted)
                   hresult == (int)0x80070016;   // ERROR_BAD_COMMAND
        }
    }

    public bool IsLikelyDisconnect(Exception ex, string pathUnderWatch)
    {
        if (ex is not IOException && ex is not UnauthorizedAccessException)
            return false;

        if (!IsPathOnWatchedDrive(pathUnderWatch))
            return false;

        if (!IsDriveOrShareReachable(_currentRoot))
            return true;

        if (IsDeviceDisconnectHResult(ex.HResult))
        {
            int count = Interlocked.Increment(ref _consecutiveIoErrors);
            if (count >= 2 || !Directory.Exists(PathSecurity.ToExtendedPath(_currentRoot)))
                return true;
        }

        return false;
    }

    private bool IsPathOnWatchedDrive(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string[] snapshot;
        lock (_rootsLock) { snapshot = _knownRoots.ToArray(); }

        foreach (var r in snapshot)
        {
            if (PathSecurity.IsPathSameOrUnder(path, r))
                return true;
        }

        string? r1 = IOPath.GetPathRoot(path);
        string? r2 = IOPath.GetPathRoot(_currentRoot);
        return !string.IsNullOrEmpty(r1) && string.Equals(r1, r2, StringComparison.OrdinalIgnoreCase);
    }


    /// <summary>
    /// Ensures the watched storage root is currently reachable before starting the next step.
    /// If the USB drive was unplugged between folders, pauses and prompts for reconnection/remapping.
    /// </summary>
    public async Task EnsureRootAvailableAsync(AppLog log, CancellationToken ct)
    {
        if (IsDriveOrShareReachable(_currentRoot) && Directory.Exists(PathSecurity.ToExtendedPath(_currentRoot)))
            return;

        await HandlePossibleDisconnectAsync(
            _currentRoot,
            _currentRoot,
            new IOException($"Storage root '{_currentRoot}' is unavailable."),
            log,
            ct).ConfigureAwait(false);
    }

    public async Task<bool> HandlePossibleDisconnectAsync(
        string destPath,
        string sourcePath,
        Exception ex,
        AppLog log,
        CancellationToken ct)
    {
        string? affectedPath = IsLikelyDisconnect(ex, destPath) ? destPath
            : (IsLikelyDisconnect(ex, sourcePath) ? sourcePath : null);

        if (affectedPath == null)
            return false;

        lock (_pauseLock)
        {
            _pauseTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        await _recoveryGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsDriveOrShareReachable(_currentRoot) && Directory.Exists(PathSecurity.ToExtendedPath(_currentRoot)))
            {
                Interlocked.Exchange(ref _consecutiveIoErrors, 0);
                return true;
            }

            log.Warn("DriveGuard", $"Storage disconnected ({ex.Message}). Transfer PAUSED to protect queue. Expected path: {_currentRoot}");

            if (_promptRetryAsync == null)
            {
                log.Error("DriveGuard", "No interactive handler available (CLI mode). Aborting transfer.");
                throw new OperationCanceledException("Storage disconnected in non-interactive mode.", ex, ct);
            }

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                bool userChoseRetry = await _promptRetryAsync(_currentRoot, ex.Message, ct).ConfigureAwait(false);
                if (!userChoseRetry)
                {
                    log.Warn("DriveGuard", "User cancelled transfer after storage disconnect.");
                    throw new OperationCanceledException("User cancelled after drive disconnect.", ct);
                }

                await Task.Delay(500, ct).ConfigureAwait(false);

                if (IsDriveOrShareReachable(_currentRoot) && Directory.Exists(PathSecurity.ToExtendedPath(_currentRoot)))
                {
                    int cleaned = CleanupAllPartialTempFiles(_currentRoot, log);
                    if (cleaned > 0)
                        log.Info("DriveGuard", $"Cleaned up {cleaned} orphaned partial temp file(s) after reconnect.");
                    Interlocked.Exchange(ref _consecutiveIoErrors, 0);
                    log.Info("DriveGuard", $"Drive reconnected at {_currentRoot}. Resuming from interrupted file...");
                    return true;
                }

                string? relocated = TryLocateRelocatedRoot(_currentRoot, _markerFileName);
                if (!string.IsNullOrEmpty(relocated))
                {
                    log.Info("DriveGuard", $"USB drive detected under NEW drive letter: '{_currentRoot}' -> '{relocated}'. Remapping active paths and resuming!");
                    UpdateActiveRoot(relocated);
                    int cleaned = CleanupAllPartialTempFiles(_currentRoot, log);
                    if (cleaned > 0)
                        log.Info("DriveGuard", $"Cleaned up {cleaned} orphaned partial temp file(s) after reconnect.");
                    Interlocked.Exchange(ref _consecutiveIoErrors, 0);
                    return true;
                }

                log.Warn("DriveGuard", $"Target path still unavailable after Retry ({_currentRoot}). Prompting again...");
            }
        }
        finally
        {
            lock (_pauseLock)
            {
                _pauseTcs?.TrySetResult(true);
                _pauseTcs = null;
            }
            _recoveryGate.Release();
        }
    }

    public static string? TryLocateRelocatedRoot(string oldFullRoot, string? markerFileName)
    {
        if (string.IsNullOrWhiteSpace(oldFullRoot) || oldFullRoot.StartsWith(@"\\", StringComparison.Ordinal))
            return null;

        if (oldFullRoot.Length < 3 || oldFullRoot[1] != ':')
            return null;

        string relativeAfterDrive = oldFullRoot.Substring(3).TrimStart('\\');
        if (string.IsNullOrEmpty(relativeAfterDrive))
            return null;

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady) continue;
                if (drive.DriveType is not (DriveType.Removable or DriveType.Fixed)) continue;

                string candidate = IOPath.Combine(drive.RootDirectory.FullName, relativeAfterDrive).TrimEnd('\\');
                if (!Directory.Exists(candidate)) continue;

                if (string.IsNullOrEmpty(markerFileName) || File.Exists(IOPath.Combine(candidate, markerFileName)))
                    return candidate;
            }
        }
        catch { }

        return null;
    }

    /// <summary>
    /// Recursively removes all orphaned *.pmtmp_* partial temp files left behind across all
    /// concurrent worker threads after a USB disconnect or interrupted write.
    /// </summary>
    public static int CleanupAllPartialTempFiles(string rootDir, AppLog? log = null)
    {
        int removed = 0;
        if (string.IsNullOrWhiteSpace(rootDir))
            return 0;

        try
        {
            string extRoot = PathSecurity.ToExtendedPath(rootDir);
            if (!Directory.Exists(extRoot))
                return 0;

            var enumOpts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };

            foreach (var tmp in Directory.EnumerateFiles(extRoot, "*.pmtmp_*", enumOpts))
            {
                try
                {
                    File.Delete(tmp);
                    removed++;
                    log?.Debug("DriveGuard", $"Cleaned up orphaned partial temp file: {tmp}");
                }
                catch { }
            }
        }
        catch { }

        return removed;
    }
}
