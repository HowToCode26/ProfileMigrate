using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Channels;
using IOPath = System.IO.Path;

namespace ProfileMigrate.Services;

public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3
}

public sealed class AppLog
{
    private readonly record struct LogWorkItem(string? Line, bool HardFlush, TaskCompletionSource<bool>? FlushSignal);

    private readonly Channel<LogWorkItem> _queue = Channel.CreateUnbounded<LogWorkItem>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Task _writerTask;
    private readonly object _syncFallback = new();
    private readonly string _fileName;
    private volatile bool _closed;
    private volatile string _activeFilePath;
    private string? _fallbackFilePath;

    public bool VerboseFileLogging { get; set; }
    public string PrimaryFilePath { get; }
    public string FilePath => _activeFilePath;
    public bool IsUsingTempFallback => _fallbackFilePath != null &&
        string.Equals(_activeFilePath, _fallbackFilePath, StringComparison.OrdinalIgnoreCase);

    public event Action<LogLevel, string>? LineWritten;

    public AppLog(string folder, int retentionDays = 60)
    {
        _fileName = $"{DateTime.Now:yyyy-MM-dd_HHmmss}_{Environment.MachineName}.log";
        try
        {
            Directory.CreateDirectory(folder);
            PruneOldLogs(folder, retentionDays);
            PrimaryFilePath = IOPath.Combine(folder, _fileName);
            _activeFilePath = PrimaryFilePath;
        }
        catch
        {
            string tempDir = IOPath.Combine(IOPath.GetTempPath(), "ProfileMigrate_Logs");
            Directory.CreateDirectory(tempDir);
            PrimaryFilePath = IOPath.Combine(tempDir, _fileName);
            _fallbackFilePath = PrimaryFilePath;
            _activeFilePath = PrimaryFilePath;
        }

        _writerTask = Task.Run(WriteLoopAsync);
    }

    public void Write(LogLevel level, string area, string message, bool emitToUi = true, bool hardFlush = false)
    {
        string line = $"{DateTime.Now:HH:mm:ss.fff} {level.ToString().ToUpperInvariant(),-5} [{area}] {message}";
        bool needDiskFlush = hardFlush || level >= LogLevel.Warn;

        if (!_closed)
            _queue.Writer.TryWrite(new LogWorkItem(line, needDiskFlush, null));
        else
            WriteSyncFallback(line);

        if (emitToUi)
        {
            try { LineWritten?.Invoke(level, line); } catch { }
        }
    }

    public void FileOnly(LogLevel level, string area, string msg, bool hardFlush = false)
        => Write(level, area, msg, emitToUi: false, hardFlush: hardFlush);

    public void Debug(string area, string msg) => Write(LogLevel.Debug, area, msg, emitToUi: false);
    public void Info(string area, string msg) => Write(LogLevel.Info, area, msg, emitToUi: true);

    public void Warn(string area, string msg, Exception? ex = null)
        => Write(LogLevel.Warn, area, ex is null ? msg : $"{msg}: {ex.Message}", emitToUi: true, hardFlush: true);

    public void Error(string area, string msg, Exception? ex = null)
        => Write(LogLevel.Error, area, ex is null ? msg : $"{msg}{Environment.NewLine}{ex}", emitToUi: true, hardFlush: true);

    public void LogEnvironmentBanner(string version, bool isShadowRun, string appDir, string? diskSummaryLine = null)
    {
        FileOnly(LogLevel.Info, "Env", "----------------------------------------------------------------");
        FileOnly(LogLevel.Info, "Env", $"ProfileMigrate v{version} | Machine: {Environment.MachineName} | OS: {Environment.OSVersion}");
        FileOnly(LogLevel.Info, "Env", $"ProcessUser: {Environment.UserDomainName}\\{Environment.UserName} | Elevated: {ProcessHelper.IsElevated()} | ShadowRun: {isShadowRun}");
        FileOnly(LogLevel.Info, "Env", $"OriginDir: {appDir} | CPU Cores: {Environment.ProcessorCount} | VerboseFileLog: {VerboseFileLogging}");
        try
        {
            string? root = IOPath.GetPathRoot(appDir);
            if (!string.IsNullOrEmpty(root))
            {
                var di = new DriveInfo(root);
                if (di.IsReady)
                    FileOnly(LogLevel.Info, "Env", FormattableString.Invariant($"OriginDrive: {di.Name} ({di.DriveType}, {di.DriveFormat}) Free {di.AvailableFreeSpace / (1024d * 1024 * 1024):F2} GB / {di.TotalSize / (1024d * 1024 * 1024):F2} GB"));
            }
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(diskSummaryLine))
            FileOnly(LogLevel.Info, "Env", $"DiskHealth: {diskSummaryLine}", hardFlush: true);
        FileOnly(LogLevel.Info, "Env", "----------------------------------------------------------------", hardFlush: true);
    }

    public void WriteCrashSync(string area, string msg, Exception? ex)
    {
        string line = $"{DateTime.Now:HH:mm:ss.fff} ERROR [{area}] {msg}" +
                      (ex is null ? "" : $"{Environment.NewLine}{ex}");
        WriteSyncFallback(line);
        try { LineWritten?.Invoke(LogLevel.Error, line); } catch { }
    }

    public async Task FlushAsync(CancellationToken ct = default)
    {
        if (_closed) return;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_queue.Writer.TryWrite(new LogWorkItem(null, true, tcs)))
        {
            try
            {
                await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private static void AppendLineShared(string path, string line)
    {
        string? dir = IOPath.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        using var sw = new StreamWriter(fs, new UTF8Encoding(false));
        sw.WriteLine(line);
        sw.Flush();
        fs.Flush(flushToDisk: true);
    }

    private void WriteSyncFallback(string line)
    {
        lock (_syncFallback)
        {
            try
            {
                AppendLineShared(_activeFilePath, line);
            }
            catch
            {
                try
                {
                    string fb = EnsureTempFallbackPath();
                    AppendLineShared(fb, line);
                }
                catch { }
            }
        }
    }

    private string EnsureTempFallbackPath()
    {
        if (_fallbackFilePath != null) return _fallbackFilePath;
        string tempDir = IOPath.Combine(IOPath.GetTempPath(), "ProfileMigrate_Logs");
        Directory.CreateDirectory(tempDir);
        _fallbackFilePath = IOPath.Combine(tempDir, _fileName);
        _activeFilePath = _fallbackFilePath;
        return _fallbackFilePath;
    }

    public async Task CopyCurrentLogToAsync(string destinationFile, CancellationToken ct = default)
    {
        try
        {
            await FlushAsync(ct).ConfigureAwait(false);
            Directory.CreateDirectory(IOPath.GetDirectoryName(destinationFile)!);
            string tempDest = destinationFile + ".pmtmp";

            await using (var dst = new FileStream(tempDest, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                if (File.Exists(PrimaryFilePath))
                {
                    await using var src1 = new FileStream(PrimaryFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
                    await src1.CopyToAsync(dst, ct).ConfigureAwait(false);
                }

                if (_fallbackFilePath != null &&
                    !string.Equals(_fallbackFilePath, PrimaryFilePath, StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(_fallbackFilePath))
                {
                    byte[] sep = Encoding.UTF8.GetBytes($"{Environment.NewLine}--- Continued from TEMP fallback log ---{Environment.NewLine}");
                    await dst.WriteAsync(sep, ct).ConfigureAwait(false);
                    await using var src2 = new FileStream(_fallbackFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
                    await src2.CopyToAsync(dst, ct).ConfigureAwait(false);
                }

                dst.Flush(flushToDisk: true);
            }

            File.Move(tempDest, destinationFile, overwrite: true);
        }
        catch (Exception ex)
        {
            Warn("Log", $"Could not copy session log to {destinationFile}", ex);
        }
    }

    private async Task WriteLoopAsync()
    {
        StreamWriter? writer = null;
        FileStream? stream = null;
        var utf8NoBom = new UTF8Encoding(false);
        var lastHardFlush = Stopwatch.StartNew();
        var lastReconnectCheck = Stopwatch.StartNew();

        void CloseCurrentWriter()
        {
            try { writer?.Dispose(); } catch { }
            try { stream?.Dispose(); } catch { }
            writer = null;
            stream = null;
        }

        bool OpenWriter(string path)
        {
            CloseCurrentWriter();
            try
            {
                string? dir = IOPath.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
                writer = new StreamWriter(stream, utf8NoBom);
                _activeFilePath = path;
                return true;
            }
            catch
            {
                CloseCurrentWriter();
                return false;
            }
        }

        void TryReattachPrimaryLog()
        {
            if (_fallbackFilePath == null ||
                string.Equals(PrimaryFilePath, _fallbackFilePath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(_activeFilePath, _fallbackFilePath, StringComparison.OrdinalIgnoreCase))
                return;

            string? primaryDir = IOPath.GetDirectoryName(PrimaryFilePath);
            if (string.IsNullOrEmpty(primaryDir) || !Directory.Exists(primaryDir))
                return;

            try
            {
                CloseCurrentWriter();
                if (File.Exists(_fallbackFilePath))
                {
                    string buffered = File.ReadAllText(_fallbackFilePath, utf8NoBom);
                    File.AppendAllText(PrimaryFilePath,
                        $"{Environment.NewLine}--- Re-attached after USB reconnect ({DateTime.Now:HH:mm:ss}) ---{Environment.NewLine}{buffered}",
                        utf8NoBom);
                    try { File.Delete(_fallbackFilePath); } catch { }
                }
                _fallbackFilePath = null;
                OpenWriter(PrimaryFilePath);
            }
            catch
            {
                OpenWriter(EnsureTempFallbackPath());
            }
        }

        try
        {
            if (!OpenWriter(_activeFilePath))
                OpenWriter(EnsureTempFallbackPath());

            while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                var lines = new List<string>(32);
                var signals = new List<TaskCompletionSource<bool>>();
                bool forcePhysicalFlush = false;

                while (_queue.Reader.TryRead(out var item))
                {
                    if (item.Line != null) lines.Add(item.Line);
                    if (item.HardFlush) forcePhysicalFlush = true;
                    if (item.FlushSignal != null) signals.Add(item.FlushSignal);
                }

                if (lastReconnectCheck.Elapsed.TotalSeconds >= 5.0)
                {
                    lastReconnectCheck.Restart();
                    TryReattachPrimaryLog();
                }

                try
                {
                    if (lines.Count > 0)
                    {
                        if (writer == null)
                        {
                            if (!OpenWriter(_activeFilePath))
                                OpenWriter(EnsureTempFallbackPath());
                        }

                        if (writer != null)
                        {
                            foreach (var line in lines)
                                await writer.WriteLineAsync(line).ConfigureAwait(false);
                            await writer.FlushAsync().ConfigureAwait(false);

                            if (signals.Count > 0 || (forcePhysicalFlush && lastHardFlush.Elapsed.TotalSeconds >= 1.0) || lastHardFlush.Elapsed.TotalSeconds >= 5.0)
                            {
                                stream?.Flush(flushToDisk: true);
                                lastHardFlush.Restart();
                            }
                        }
                    }
                    else if (signals.Count > 0 && writer != null)
                    {
                        await writer.FlushAsync().ConfigureAwait(false);
                        stream?.Flush(flushToDisk: true);
                        lastHardFlush.Restart();
                    }
                }
                catch (Exception ex)
                {
                    CloseCurrentWriter();
                    string fbPath = EnsureTempFallbackPath();
                    if (OpenWriter(fbPath) && writer != null)
                    {
                        try
                        {
                            string notice = $"{DateTime.Now:HH:mm:ss.fff} WARN  [Log] Primary log unavailable ({ex.Message}). Switched to TEMP fallback: {fbPath}";
                            await writer.WriteLineAsync(notice).ConfigureAwait(false);
                            foreach (var line in lines)
                                await writer.WriteLineAsync(line).ConfigureAwait(false);
                            await writer.FlushAsync().ConfigureAwait(false);
                            stream?.Flush(flushToDisk: true);
                            try { LineWritten?.Invoke(LogLevel.Warn, notice); } catch { }
                        }
                        catch { CloseCurrentWriter(); }
                    }
                }
                finally
                {
                    foreach (var sig in signals)
                        sig.TrySetResult(true);
                }
            }
        }
        finally
        {
            try
            {
                writer?.Flush();
                stream?.Flush(flushToDisk: true);
            }
            catch { }
            CloseCurrentWriter();
        }
    }

    public async Task CloseAsync()
    {
        if (_closed) return;
        _closed = true;
        _queue.Writer.TryComplete();
        try
        {
            await _writerTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch { }
    }

    private static void PruneOldLogs(string folder, int retentionDays)
    {
        if (retentionDays <= 0) return;
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-retentionDays);
            foreach (var file in Directory.EnumerateFiles(folder, "*.log"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                        File.Delete(file);
                }
                catch { }
            }
        }
        catch { }
    }
}
