using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using ProfileMigrate.Models;
using IOPath = System.IO.Path;

namespace ProfileMigrate.Services;

public sealed class CopyStats
{
    public int FilesCopied;
    public int FilesSkipped;
    public int FilesReplaced;
    public int FilesFailed;
    public int BulkSkipLogsEmitted;
    public long BytesCopied;
    public ConcurrentDictionary<string, string> Checksums { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentBag<FileIssue> Issues { get; } = new();
}

public sealed class ProgressTracker
{
    private readonly long _totalBytes;
    private readonly int _totalFiles;
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private readonly IProgress<TransferProgress>? _progress;
    private readonly AppLog? _log;
    private readonly bool _checkSlowUsb;
    private readonly bool _isReadingFromRemovable;
    private readonly object _rateLock = new();
    private readonly Queue<(double TimeSec, long Bytes)> _samples = new();

    private long _bytesDone;
    private int _filesDone;
    private double _emaSpeed;
    private string _stage = string.Empty;
    private string _currentFile = string.Empty;
    private long _lastEmitMs = -1000;
    private long _lastHeartbeatMs = 0;
    private int _slowUsbLogged = 0;

    public ProgressTracker(
        long totalBytes,
        int totalFiles,
        IProgress<TransferProgress>? progress,
        AppLog? log = null,
        bool checkSlowUsb = false,
        bool isReadingFromRemovable = false)
    {
        _totalBytes = Math.Max(0, totalBytes);
        _totalFiles = Math.Max(0, totalFiles);
        _progress = progress;
        _log = log;
        _checkSlowUsb = checkSlowUsb;
        _isReadingFromRemovable = isReadingFromRemovable;
    }

    public static bool ShouldWarnSlowUsb(bool checkSlowUsb, double elapsedSec, long doneBytes, double speedBytesPerSec)
        => checkSlowUsb && elapsedSec >= 15.0 && doneBytes >= 50L * 1024 * 1024 && speedBytesPerSec > 0 && speedBytesPerSec < 20.0 * 1024 * 1024;

    /// <summary>
    /// Requires both the rolling window AND overall average speed to remain below 20 MB/s
    /// after 20s and 100 MB, preventing false USB 2.0 warnings during brief cache flushes.
    /// </summary>
    public static bool ShouldWarnSlowUsbSustained(
        bool checkSlowUsb,
        double elapsedSec,
        long doneBytes,
        double windowSpeedBytesPerSec,
        double avgSpeedBytesPerSec)
        => checkSlowUsb &&
           elapsedSec >= 20.0 &&
           doneBytes >= 100L * 1024 * 1024 &&
           windowSpeedBytesPerSec > 0 && windowSpeedBytesPerSec < 20.0 * 1024 * 1024 &&
           avgSpeedBytesPerSec > 0 && avgSpeedBytesPerSec < 20.0 * 1024 * 1024;

    public static TimeSpan? ComputeSmoothedEta(
        long totalBytes,
        long doneBytes,
        double currentSpeedBytesPerSec,
        double smoothedSpeedBytesPerSec)
    {
        if (totalBytes <= doneBytes)
            return null;

        const double minActiveSpeed = 512.0 * 1024.0; // 0.5 MB/s
        if (currentSpeedBytesPerSec < minActiveSpeed || smoothedSpeedBytesPerSec < minActiveSpeed)
            return null;

        double remSec = (totalBytes - doneBytes) / smoothedSpeedBytesPerSec;
        if (remSec <= 0 || remSec >= 86400.0)
            return null;

        return TimeSpan.FromSeconds(remSec);
    }

    public void SetStage(string stage, bool forceEmit = true)
    {
        _stage = stage;
        if (forceEmit) Emit(force: true);
    }

    public void SetCurrentFile(string fileName)
    {
        _currentFile = fileName;
        Emit(force: false);
    }

    public void AddBytes(long delta)
    {
        Interlocked.Add(ref _bytesDone, delta);
        Emit(force: false);
    }

    public void IncrementFiles()
    {
        Interlocked.Increment(ref _filesDone);
        Emit(force: false);
    }

    public void Emit(bool force = false)
    {
        if (_progress == null && _log == null) return;
        long nowMs = _sw.ElapsedMilliseconds;
        if (!force && nowMs - Interlocked.Read(ref _lastEmitMs) < 250)
            return;

        Interlocked.Exchange(ref _lastEmitMs, nowMs);

        long doneBytes = Interlocked.Read(ref _bytesDone);
        int doneFiles = Volatile.Read(ref _filesDone);
        double elapsedSec = _sw.Elapsed.TotalSeconds;

        double speed = 0;
        double avgSpeed = elapsedSec > 0.2 ? doneBytes / elapsedSec : 0;
        double emaSpeed;
        lock (_rateLock)
        {
            _samples.Enqueue((elapsedSec, doneBytes));
            while (_samples.Count > 2 && elapsedSec - _samples.Peek().TimeSec > 6.0)
                _samples.Dequeue();

            var first = _samples.Peek();
            double dt = elapsedSec - first.TimeSec;
            if (dt > 0.4)
                speed = Math.Max(0, (doneBytes - first.Bytes) / dt);
            else if (elapsedSec > 0.2)
                speed = avgSpeed;

            if (speed > 0)
                _emaSpeed = _emaSpeed <= 0 ? speed : (0.25 * speed + 0.75 * _emaSpeed);
            emaSpeed = _emaSpeed > 0 ? _emaSpeed : avgSpeed;
        }

        double pct = _totalBytes > 0
            ? Math.Clamp(doneBytes * 100.0 / _totalBytes, 0, 100)
            : (_totalFiles > 0 ? Math.Clamp(doneFiles * 100.0 / _totalFiles, 0, 100) : 0);

        TimeSpan? eta = ComputeSmoothedEta(_totalBytes, doneBytes, speed, emaSpeed);

        bool slowUsb = ShouldWarnSlowUsbSustained(_checkSlowUsb, elapsedSec, doneBytes, speed, avgSpeed);
        if (slowUsb && Interlocked.Exchange(ref _slowUsbLogged, 1) == 0)
        {
            string direction = _isReadingFromRemovable ? "from" : "to";
            _log?.FileOnly(LogLevel.Warn, "USB",
                FormattableString.Invariant($"Sustained transfer speed {direction} removable drive is {avgSpeed / (1024d * 1024):F1} MB/s (current {speed / (1024d * 1024):F1} MB/s, < 20 MB/s). Drive may be connected to a USB 2.0 port."),
                hardFlush: true);
        }

        if (_log != null && nowMs - Interlocked.Read(ref _lastHeartbeatMs) >= 15_000)
        {
            Interlocked.Exchange(ref _lastHeartbeatMs, nowMs);
            string etaStr = eta.HasValue
                ? FormattableString.Invariant($"{(int)eta.Value.TotalMinutes:D2}:{eta.Value.Seconds:D2}")
                : (doneBytes < _totalBytes && speed < 512.0 * 1024.0 ? "flushing..." : "--:--");
            _log.FileOnly(LogLevel.Info, "Heartbeat",
                FormattableString.Invariant($"{pct:F1}% | {HeavyFileInfo.FormatSize(doneBytes)}/{HeavyFileInfo.FormatSize(_totalBytes)} | {doneFiles:N0}/{_totalFiles:N0} files | {speed / (1024d * 1024):F1} MB/s | ETA {etaStr} | Stage: {_stage} | File: {_currentFile}"),
                hardFlush: true);
        }

        _progress?.Report(new TransferProgress
        {
            Stage = _stage,
            CurrentFile = _currentFile,
            Percent = pct,
            BytesDone = doneBytes,
            BytesTotal = _totalBytes,
            FilesDone = doneFiles,
            FilesTotal = _totalFiles,
            SpeedBytesPerSec = speed,
            Elapsed = _sw.Elapsed,
            Eta = eta,
            IsIndeterminate = _totalBytes == 0 && _totalFiles == 0,
            IsSlowUsbWarning = slowUsb
        });
    }
}

public static class FileCopyEngine
{
    private const long LargeFileThreshold = 10L * 1024 * 1024; // 10 MB
    private const int LargeBufferSize = 1024 * 1024;           // 1 MB
    private const int SmallBufferSize = 128 * 1024;            // 128 KB

    private const int AttrRecallOnOpen = 0x00040000;
    private const int AttrUnpinned = 0x00100000;
    private const int AttrRecallOnDataAccess = 0x00400000;

    public static bool IsCloudOnlyPlaceholder(FileAttributes attr)
    {
        if ((attr & FileAttributes.Offline) != 0) return true;
        int raw = (int)attr;
        return (raw & AttrRecallOnDataAccess) != 0 ||
               (raw & AttrRecallOnOpen) != 0;
    }

    public static int ResolveSmallFileConcurrency(PerformanceMode mode, string? destinationRoot)
    {
        if (mode == PerformanceMode.Eco) return 2;
        if (mode == PerformanceMode.Fast) return Math.Clamp(Environment.ProcessorCount, 4, 6);

        try
        {
            if (Environment.ProcessorCount <= 4) return 2;
            if (!string.IsNullOrWhiteSpace(destinationRoot) && !destinationRoot.StartsWith(@"\\"))
            {
                string? root = IOPath.GetPathRoot(destinationRoot);
                if (!string.IsNullOrEmpty(root))
                {
                    var di = new DriveInfo(root);
                    if (di.DriveType == DriveType.Removable)
                        return 2;
                }
            }
        }
        catch { }

        return 4;
    }

    public static async Task<CopyStats> CopyFileListAsync(
        IReadOnlyList<(string SourcePath, string DestPath, string ChecksumKey, long SizeBytes)> items,
        PerformanceMode mode,
        ConflictPolicy conflictPolicy,
        string? replacedBackupRoot,
        bool computeChecksums,
        bool dryRun,
        string stageName,
        ProgressTracker? tracker,
        AppLog log,
        CancellationToken ct,
        DriveDisconnectGuard? disconnectGuard = null,
        bool logSkipDetails = false)
    {
        var stats = new CopyStats();
        if (items.Count == 0) return stats;

        string? sampleDest = items[0].DestPath;
        int smallConcurrency = ResolveSmallFileConcurrency(mode, sampleDest);

        var largeFiles = items.Where(i => i.SizeBytes >= LargeFileThreshold).ToList();
        var smallFiles = items.Where(i => i.SizeBytes < LargeFileThreshold).ToList();

        if (smallFiles.Count > 0)
        {
            var parallelOpts = new ParallelOptions
            {
                MaxDegreeOfParallelism = smallConcurrency,
                CancellationToken = ct
            };

            await Parallel.ForEachAsync(smallFiles, parallelOpts, async (item, token) =>
            {
                await CopySingleFileAsync(
                    item.SourcePath, item.DestPath, item.ChecksumKey,
                    SmallBufferSize, conflictPolicy, replacedBackupRoot,
                    computeChecksums, dryRun, stageName, stats, tracker, log, token,
                    disconnectGuard, logSkipDetails).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        foreach (var item in largeFiles)
        {
            ct.ThrowIfCancellationRequested();
            await CopySingleFileAsync(
                item.SourcePath, item.DestPath, item.ChecksumKey,
                LargeBufferSize, conflictPolicy, replacedBackupRoot,
                computeChecksums, dryRun, stageName, stats, tracker, log, ct,
                disconnectGuard, logSkipDetails).ConfigureAwait(false);
        }

        return stats;
    }

    public static async Task CopySingleFileAsync(
        string sourcePath,
        string destPath,
        string checksumKey,
        int bufferSize,
        ConflictPolicy conflictPolicy,
        string? replacedBackupRoot,
        bool computeChecksum,
        bool dryRun,
        string stageName,
        CopyStats stats,
        ProgressTracker? tracker,
        AppLog log,
        CancellationToken ct,
        DriveDisconnectGuard? disconnectGuard = null,
        bool logSkipDetails = false)
    {
        string fileName = IOPath.GetFileName(sourcePath);
        tracker?.SetCurrentFile(fileName);

        void LogSkip(string target, string reason)
        {
            if (logSkipDetails)
            {
                log.Info(stageName, $"Skipped ({reason}): {target}");
            }
            else if (log.VerboseFileLogging)
            {
                log.FileOnly(LogLevel.Debug, stageName, $"Skipped ({reason}): {target}");
            }
            else
            {
                int n = Interlocked.Increment(ref stats.BulkSkipLogsEmitted);
                if (n <= 5)
                    log.Debug(stageName, $"Skipped ({reason}): {target}");
                else if (n == 6)
                    log.Debug(stageName, $"Additional skipped files in '{stageName}' suppressed from per-file log (enable Verbose File Log to record all).");
            }
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (disconnectGuard != null)
                await disconnectGuard.WaitIfPausedAsync(ct).ConfigureAwait(false);

            string effectiveSrc = disconnectGuard?.RemapPath(sourcePath) ?? sourcePath;
            string effectiveDst = disconnectGuard?.RemapPath(destPath) ?? destPath;
            string extSrc = PathSecurity.ToExtendedPath(effectiveSrc);
            string extDst = PathSecurity.ToExtendedPath(effectiveDst);
            long bytesReportedThisAttempt = 0;

            try
            {
                var srcInfo = new FileInfo(extSrc);
                if (!srcInfo.Exists)
                {
                    if (disconnectGuard != null && !DriveDisconnectGuard.IsDriveOrShareReachable(effectiveSrc))
                        throw new DirectoryNotFoundException($"Source drive unavailable: {effectiveSrc}");

                    Interlocked.Increment(ref stats.FilesFailed);
                    stats.Issues.Add(new FileIssue { Stage = stageName, Path = effectiveSrc, Reason = "Source file disappeared before copy." });
                    log.Warn(stageName, $"Source file missing: {effectiveSrc}");
                    tracker?.IncrementFiles();
                    return;
                }

                long fileSize = srcInfo.Length;
                DateTime srcWriteUtc = srcInfo.LastWriteTimeUtc;
                bool destExists = File.Exists(extDst);
                bool willReplace = false;

                if (destExists)
                {
                    if (conflictPolicy == ConflictPolicy.SkipExisting)
                    {
                        Interlocked.Increment(ref stats.FilesSkipped);
                        LogSkip(effectiveDst, "Safe Mode — file already exists");
                        tracker?.AddBytes(fileSize);
                        tracker?.IncrementFiles();
                        disconnectGuard?.RecordSuccess();
                        return;
                    }

                    if (conflictPolicy == ConflictPolicy.OverwriteOlder)
                    {
                        var dstInfo = new FileInfo(extDst);
                        if (dstInfo.Length == fileSize && (srcWriteUtc - dstInfo.LastWriteTimeUtc).TotalSeconds <= 2.0)
                        {
                            Interlocked.Increment(ref stats.FilesSkipped);
                            LogSkip(effectiveDst, "identical size & timestamp");
                            tracker?.AddBytes(fileSize);
                            tracker?.IncrementFiles();
                            disconnectGuard?.RecordSuccess();
                            return;
                        }
                        if (dstInfo.LastWriteTimeUtc > srcWriteUtc.AddSeconds(2.0))
                        {
                            Interlocked.Increment(ref stats.FilesSkipped);
                            LogSkip(effectiveDst, "target file is newer");
                            tracker?.AddBytes(fileSize);
                            tracker?.IncrementFiles();
                            disconnectGuard?.RecordSuccess();
                            return;
                        }
                    }

                    // OverwriteOlder (when target is older) OR ForceOverwrite
                    willReplace = true;
                }

                if (dryRun)
                {
                    if (willReplace) Interlocked.Increment(ref stats.FilesReplaced);
                    else Interlocked.Increment(ref stats.FilesCopied);
                    Interlocked.Add(ref stats.BytesCopied, fileSize);
                    tracker?.AddBytes(fileSize);
                    tracker?.IncrementFiles();
                    return;
                }

                string? dstDir = IOPath.GetDirectoryName(extDst);
                if (!string.IsNullOrEmpty(dstDir))
                    Directory.CreateDirectory(dstDir);

                if (willReplace && !string.IsNullOrEmpty(replacedBackupRoot))
                {
                    try
                    {
                        string safeRel = checksumKey.Replace('/', '\\').TrimStart('\\');
                        string backupOldPath = PathSecurity.ToExtendedPath(IOPath.Combine(replacedBackupRoot, safeRel));
                        string? backupOldDir = IOPath.GetDirectoryName(backupOldPath);
                        if (!string.IsNullOrEmpty(backupOldDir))
                            Directory.CreateDirectory(backupOldDir);
                        File.Copy(extDst, backupOldPath, overwrite: true);
                        if (logSkipDetails)
                            log.Info(stageName, $"Replaced (original saved to _PM_Replaced): {effectiveDst}");
                    }
                    catch (Exception bakEx)
                    {
                        Interlocked.Increment(ref stats.FilesFailed);
                        stats.Issues.Add(new FileIssue
                        {
                            Stage = stageName,
                            Path = effectiveDst,
                            Reason = $"Aborted overwrite because archiving original to _PM_Replaced failed: {bakEx.Message}"
                        });
                        log.Error(stageName, $"Aborted overwrite of '{effectiveDst}' — could not save original to _PM_Replaced", bakEx);
                        tracker?.AddBytes(fileSize);
                        tracker?.IncrementFiles();
                        return;
                    }
                }

                string tempPath = extDst + ".pmtmp_" + Guid.NewGuid().ToString("N")[..6];
                byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
                using var hasher = computeChecksum ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
                var fileSw = fileSize >= 100L * 1024 * 1024 ? Stopwatch.StartNew() : null;

                try
                {
                    await using (var srcStream = new FileStream(
                        extSrc, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    await using (var dstStream = new FileStream(
                        tempPath, FileMode.Create, FileAccess.Write,
                        FileShare.None, bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        if (fileSize > 0)
                            dstStream.SetLength(fileSize);

                        int read;
                        while ((read = await srcStream.ReadAsync(buffer.AsMemory(0, bufferSize), ct).ConfigureAwait(false)) > 0)
                        {
                            await dstStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                            hasher?.AppendData(buffer, 0, read);
                            bytesReportedThisAttempt += read;
                            tracker?.AddBytes(read);
                        }
                        await dstStream.FlushAsync(ct).ConfigureAwait(false);
                        if (fileSize >= LargeFileThreshold)
                            dstStream.Flush(flushToDisk: true);
                    }

                    try { File.SetLastWriteTimeUtc(tempPath, srcWriteUtc); }
                    catch (Exception tsEx) { log.Debug(stageName, $"Timestamp set skipped for {fileName}: {tsEx.Message}"); }

                    if (File.Exists(extDst))
                    {
                        try { File.SetAttributes(extDst, FileAttributes.Normal); } catch { }
                    }
                    File.Move(tempPath, extDst, overwrite: true);

                    if (hasher != null && !string.IsNullOrEmpty(checksumKey))
                    {
                        string hex = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                        stats.Checksums[checksumKey.Replace('\\', '/')] = hex;
                    }

                    if (fileSw != null)
                    {
                        fileSw.Stop();
                        double mbps = fileSw.Elapsed.TotalSeconds > 0.05
                            ? (fileSize / (1024d * 1024)) / fileSw.Elapsed.TotalSeconds
                            : 0;
                        log.FileOnly(LogLevel.Info, stageName, FormattableString.Invariant($"Large file copied ({HeavyFileInfo.FormatSize(fileSize)} in {fileSw.Elapsed:mm\\:ss}, {mbps:F1} MB/s): {fileName}"), hardFlush: true);
                    }
                    else if (log.VerboseFileLogging)
                    {
                        log.FileOnly(LogLevel.Debug, stageName, $"{(willReplace ? "Replaced" : "Copied")} ({HeavyFileInfo.FormatSize(fileSize)}): {effectiveDst}");
                    }

                    if (willReplace) Interlocked.Increment(ref stats.FilesReplaced);
                    else Interlocked.Increment(ref stats.FilesCopied);
                    Interlocked.Add(ref stats.BytesCopied, fileSize);
                    tracker?.IncrementFiles();
                    disconnectGuard?.RecordSuccess();
                    return;
                }
                catch
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    throw;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (bytesReportedThisAttempt > 0)
                    tracker?.AddBytes(-bytesReportedThisAttempt);

                if (disconnectGuard != null &&
                    await disconnectGuard.HandlePossibleDisconnectAsync(effectiveDst, effectiveSrc, ex, log, ct).ConfigureAwait(false))
                {
                    continue;
                }

                Interlocked.Increment(ref stats.FilesFailed);
                stats.Issues.Add(new FileIssue { Stage = stageName, Path = effectiveSrc, Reason = ex.Message });
                log.Warn(stageName, $"Failed to copy '{effectiveSrc}'", ex);
                tracker?.IncrementFiles();
                return;
            }
        }
    }

    public static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct)
    {
        string ext = PathSecurity.ToExtendedPath(filePath);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(SmallBufferSize);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            await using var fs = new FileStream(
                ext, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                SmallBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

            int read;
            while ((read = await fs.ReadAsync(buffer.AsMemory(0, SmallBufferSize), ct).ConfigureAwait(false)) > 0)
                hasher.AppendData(buffer, 0, read);

            return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static async Task WriteChecksumsFileAsync(string backupDir, IDictionary<string, string> checksums, CancellationToken ct)
    {
        string path = IOPath.Combine(backupDir, "checksums.sha256");
        string temp = path + ".pmtmp";
        var lines = checksums
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => $"{kv.Value} *{kv.Key}");

        await File.WriteAllLinesAsync(temp, lines, new System.Text.UTF8Encoding(false), ct).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }

    public static async Task<VerificationResult> VerifyBackupAsync(
        string backupDir,
        IProgress<TransferProgress>? progress,
        AppLog log,
        CancellationToken ct)
    {
        var result = new VerificationResult();
        string checksumsPath = IOPath.Combine(backupDir, "checksums.sha256");

        if (!File.Exists(checksumsPath))
        {
            log.Warn("Verify", "checksums.sha256 was not found in this backup folder.");
            result.Issues.Add(new FileIssue { Stage = "Verify", Path = checksumsPath, Reason = "checksums.sha256 file is missing." });
            return result;
        }

        var entries = new List<(string ExpectedHash, string RelPath, string FullPath, long Size)>();
        long totalBytes = 0;

        foreach (var rawLine in await File.ReadAllLinesAsync(checksumsPath, ct).ConfigureAwait(false))
        {
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            int idx = rawLine.IndexOf(" *", StringComparison.Ordinal);
            if (idx != 64) continue;

            string expectedHash = rawLine[..64].Trim().ToLowerInvariant();
            string relPath = rawLine[(idx + 2)..].Trim();

            string? safeFull = PathSecurity.SafeCombineUnderRoot(backupDir, relPath);
            if (safeFull == null)
            {
                result.Corrupted++;
                result.Issues.Add(new FileIssue { Stage = "Verify", Path = relPath, Reason = "Unsafe relative path in checksums.sha256." });
                continue;
            }

            long size = 0;
            try
            {
                string ext = PathSecurity.ToExtendedPath(safeFull);
                if (File.Exists(ext))
                {
                    size = new FileInfo(ext).Length;
                    totalBytes += size;
                }
            }
            catch { }

            entries.Add((expectedHash, relPath, safeFull, size));
        }

        var tracker = new ProgressTracker(totalBytes, entries.Count, progress);
        tracker.SetStage("Verifying SHA-256 checksums...");

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            result.TotalChecked++;
            tracker.SetCurrentFile(IOPath.GetFileName(entry.RelPath));

            string ext = PathSecurity.ToExtendedPath(entry.FullPath);
            if (!File.Exists(ext))
            {
                result.Missing++;
                result.Issues.Add(new FileIssue { Stage = "Verify", Path = entry.RelPath, Reason = "File is missing." });
                log.Error("Verify", $"MISSING file: {entry.RelPath}");
                tracker.IncrementFiles();
                continue;
            }

            try
            {
                string actual = await ComputeFileSha256Async(entry.FullPath, ct).ConfigureAwait(false);
                if (string.Equals(actual, entry.ExpectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    result.Passed++;
                }
                else
                {
                    result.Corrupted++;
                    result.Issues.Add(new FileIssue
                    {
                        Stage = "Verify",
                        Path = entry.RelPath,
                        Reason = $"SHA-256 mismatch (expected {entry.ExpectedHash[..12]}..., got {actual[..12]}...)."
                    });
                    log.Error("Verify", $"CORRUPTED file (SHA-256 mismatch): {entry.RelPath}");
                }
                tracker.AddBytes(entry.Size);
                tracker.IncrementFiles();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.Corrupted++;
                result.Issues.Add(new FileIssue { Stage = "Verify", Path = entry.RelPath, Reason = ex.Message });
                log.Error("Verify", $"Read error verifying {entry.RelPath}", ex);
                tracker.IncrementFiles();
            }
        }

        tracker.Emit(force: true);
        log.Info("Verify", FormattableString.Invariant($"Verification complete: {result.Passed:N0}/{result.TotalChecked:N0} OK, {result.Missing} missing, {result.Corrupted} corrupted."));
        return result;
    }
}
