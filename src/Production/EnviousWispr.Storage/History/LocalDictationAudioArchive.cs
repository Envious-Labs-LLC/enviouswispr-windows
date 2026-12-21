using System.Security;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.IO;

namespace EnviousWispr.Services.History;

/// <summary>
/// Persists local-only 16-bit PCM WAV dictation recordings under <see cref="RecordingsDirectory"/>
/// using bounded count and byte retention.
/// </summary>
public sealed class LocalDictationAudioArchive : IDictationAudioArchive
{
    /// <summary>Grace window protecting in-flight atomic temp writes from orphan cleanup during pruning.</summary>
    public static readonly TimeSpan DefaultStaleTempFileAge = TimeSpan.FromMinutes(10);

    private readonly int _maxRecordings;
    private readonly long _maxTotalBytes;
    private readonly object _exportProtectionLock = new();
    private readonly Dictionary<string, int> _exportProtectedCounts = new(StringComparer.OrdinalIgnoreCase);

    public LocalDictationAudioArchive(
        string recordingsDirectory,
        int maxRecordings = DictationRecordingRetention.DefaultMaximumRecordings,
        long maxTotalBytes = DictationRecordingRetention.DefaultMaximumTotalBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordingsDirectory);
        RecordingsDirectory = Path.GetFullPath(recordingsDirectory);
        _maxRecordings = Math.Max(1, maxRecordings);
        _maxTotalBytes = Math.Max(0L, maxTotalBytes);
    }

    public string RecordingsDirectory { get; }

    public ArchivedDictationAudio? SaveForEntry(Guid entryId, CapturedAudio audio)
    {
        ArgumentNullException.ThrowIfNull(audio);
        if (entryId == Guid.Empty || audio.SampleRate <= 0 || audio.Samples.IsEmpty)
        {
            return null;
        }

        var fileName = BuildFileName(entryId);
        var targetPath = ResolveSafePath(fileName);
        if (targetPath is null)
        {
            return null;
        }

        try
        {
            AtomicFileWriter.WriteWithStream(
                targetPath,
                stream => WaveFile.WriteMono(stream, audio.Samples.Span, audio.SampleRate));

            var durationMs = WaveFile.ComputeDurationMs(audio.Samples.Length, audio.SampleRate);
            return new ArchivedDictationAudio(fileName, durationMs);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            return null;
        }
    }

    public void PruneRetention(string? keepFileName = null, long keepBytes = 0)
    {
        try
        {
            if (!Directory.Exists(RecordingsDirectory))
            {
                return;
            }

            CleanupTempFiles(RecordingsDirectory, DefaultStaleTempFileAge, DateTimeOffset.UtcNow);

            if (keepFileName is { Length: > 0 } keptName && keepBytes <= 0)
            {
                var keptPath = ResolveSafePath(keptName);
                if (keptPath is not null && File.Exists(keptPath))
                {
                    try
                    {
                        keepBytes = new FileInfo(keptPath).Length;
                    }
                    catch (Exception exception) when (
                        exception is IOException or UnauthorizedAccessException or SecurityException)
                    {
                    }
                }
            }

            var existing = new List<(string Path, DateTimeOffset Written, long Bytes)>();
            foreach (var path in Directory.EnumerateFiles(RecordingsDirectory, "*.wav"))
            {
                var name = Path.GetFileName(path);
                if (keepFileName is { Length: > 0 } protectedName
                    && string.Equals(name, protectedName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    var info = new FileInfo(path);
                    existing.Add((path, info.LastWriteTimeUtc, info.Length));
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException or SecurityException)
                {
                }
            }

            var hasProtected = keepFileName is { Length: > 0 };
            var remainingCount = hasProtected ? _maxRecordings - 1 : _maxRecordings;
            var remainingBytes = hasProtected
                ? Math.Max(0L, _maxTotalBytes - Math.Max(0L, keepBytes))
                : _maxTotalBytes;
            foreach (var stale in DictationRecordingRetention.ToDelete(existing, remainingCount, remainingBytes))
            {
                var staleName = Path.GetFileName(stale);
                lock (_exportProtectionLock)
                {
                    if (_exportProtectedCounts.ContainsKey(staleName))
                    {
                        continue;
                    }

                    TryDeletePath(stale);
                }
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
    }

    public void ClearAll() => DeleteAllFiles(RecordingsDirectory);

    public DictationAudioStorageSnapshot GetStorageSnapshot() =>
        GetStorageSnapshotCore(CancellationToken.None);

    public Task<DictationAudioStorageSnapshot> GetStorageSnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() => GetStorageSnapshotCore(cancellationToken), cancellationToken);
    }

    private DictationAudioStorageSnapshot GetStorageSnapshotCore(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(RecordingsDirectory) || !Directory.Exists(RecordingsDirectory))
        {
            return new DictationAudioStorageSnapshot(0, 0, _maxTotalBytes, _maxRecordings);
        }

        var count = 0;
        var totalBytes = 0L;
        try
        {
            foreach (var path in Directory.EnumerateFiles(RecordingsDirectory, "*.wav"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists)
                    {
                        continue;
                    }

                    count++;
                    totalBytes += Math.Max(0L, info.Length);
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException or SecurityException)
                {
                }
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException)
        {
        }

        return new DictationAudioStorageSnapshot(count, totalBytes, _maxTotalBytes, _maxRecordings);
    }

    public bool TryClearAllRespectingExports(out bool exportInProgress, out AppErrorCode? errorCode)
    {
        lock (_exportProtectionLock)
        {
            if (_exportProtectedCounts.Count > 0)
            {
                exportInProgress = true;
                errorCode = null;
                return false;
            }

            exportInProgress = false;
            errorCode = DeleteAllFilesWithOutcome(RecordingsDirectory);
            return errorCode is null;
        }
    }

    public static void DeleteAllFiles(string recordingsDirectory) =>
        _ = DeleteAllFilesWithOutcome(recordingsDirectory);

    internal static AppErrorCode? DeleteAllFilesWithOutcome(string recordingsDirectory)
    {
        if (string.IsNullOrWhiteSpace(recordingsDirectory) || !Directory.Exists(recordingsDirectory))
        {
            return null;
        }

        AppErrorCode? firstError = null;
        try
        {
            foreach (var path in Directory.EnumerateFiles(recordingsDirectory, "*.wav"))
            {
                if (TryDeletePathOutcome(path) is { } error && firstError is null)
                {
                    firstError = error;
                }
            }

            if (CleanupTempFiles(recordingsDirectory, maxAge: null, DateTimeOffset.UtcNow, includeDelTmp: true) is { } tempError &&
                firstError is null)
            {
                firstError = tempError;
            }
        }
        catch (IOException)
        {
            firstError ??= AppErrorCode.StorageUnavailable;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or SecurityException)
        {
            firstError ??= AppErrorCode.AccessDenied;
        }

        return firstError;
    }

    public void DeleteFile(string? fileName)
    {
        var path = ResolveSafePath(fileName);
        if (path is not null)
        {
            TryDeletePath(path);
        }
    }

    public string? ResolveExistingPath(string? fileName)
    {
        var path = ResolveSafePath(fileName);
        return path is not null && File.Exists(path) ? path : null;
    }

    public IDisposable BeginExportProtection(string? fileName)
    {
        var path = ResolveSafePath(fileName);
        if (path is null)
        {
            return EmptyDisposable.Instance;
        }

        var safeName = Path.GetFileName(path);
        lock (_exportProtectionLock)
        {
            _exportProtectedCounts[safeName] = _exportProtectedCounts.TryGetValue(safeName, out var count)
                ? count + 1
                : 1;
        }

        return new ExportProtectionLease(this, safeName);
    }

    private void ReleaseExportProtection(string safeName)
    {
        lock (_exportProtectionLock)
        {
            if (!_exportProtectedCounts.TryGetValue(safeName, out var count))
            {
                return;
            }

            if (count <= 1)
            {
                _exportProtectedCounts.Remove(safeName);
            }
            else
            {
                _exportProtectedCounts[safeName] = count - 1;
            }
        }
    }

    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class ExportProtectionLease(LocalDictationAudioArchive archive, string fileName) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                archive.ReleaseExportProtection(fileName);
            }
        }
    }

    public static string BuildFileName(Guid entryId) => $"{entryId:D}.wav";

    internal sealed record StagedAudioDelete(string OriginalPath, string StagedPath);

    internal static AppErrorCode? TryStageDeletes(
        string recordingsDirectory,
        IEnumerable<string> fileNames,
        bool includeAllWaveFiles,
        out List<StagedAudioDelete> staged)
    {
        staged = [];
        var targetPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fileName in fileNames)
        {
            var resolved = ResolveSafePath(recordingsDirectory, fileName);
            if (resolved is not null && File.Exists(resolved))
            {
                targetPaths.Add(resolved);
            }
        }

        if (includeAllWaveFiles && !string.IsNullOrWhiteSpace(recordingsDirectory) && Directory.Exists(recordingsDirectory))
        {
            try
            {
                foreach (var path in Directory.EnumerateFiles(recordingsDirectory, "*.wav"))
                {
                    targetPaths.Add(path);
                }
            }
            catch (IOException)
            {
                return AppErrorCode.StorageUnavailable;
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or SecurityException)
            {
                return AppErrorCode.AccessDenied;
            }
        }

        foreach (var path in targetPaths)
        {
            var stagedPath = $"{path}.{Guid.NewGuid():N}.deltmp";
            try
            {
                if (!File.Exists(path))
                {
                    continue;
                }

                File.Move(path, stagedPath, overwrite: false);
                staged.Add(new StagedAudioDelete(path, stagedPath));
            }
            catch (IOException)
            {
                RollbackStagedDeletes(staged);
                staged.Clear();
                return AppErrorCode.StorageUnavailable;
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or SecurityException)
            {
                RollbackStagedDeletes(staged);
                staged.Clear();
                return AppErrorCode.AccessDenied;
            }
        }

        return null;
    }

    internal static void RollbackStagedDeletes(IReadOnlyList<StagedAudioDelete> staged)
    {
        for (var index = staged.Count - 1; index >= 0; index--)
        {
            var item = staged[index];
            try
            {
                if (File.Exists(item.StagedPath) && !File.Exists(item.OriginalPath))
                {
                    File.Move(item.StagedPath, item.OriginalPath, overwrite: false);
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or SecurityException)
            {
            }
        }
    }

    internal static void CommitStagedDeletes(
        string recordingsDirectory,
        IReadOnlyList<StagedAudioDelete> staged,
        bool cleanRemainingTempFiles)
    {
        foreach (var item in staged)
        {
            TryDeletePath(item.StagedPath);
        }

        if (cleanRemainingTempFiles
            && !string.IsNullOrWhiteSpace(recordingsDirectory)
            && Directory.Exists(recordingsDirectory))
        {
            try
            {
                _ = CleanupTempFiles(recordingsDirectory, maxAge: null, DateTimeOffset.UtcNow, includeDelTmp: true);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or SecurityException)
            {
            }
        }
    }

    internal static void RecoverStagedDeletes(
        string recordingsDirectory,
        IReadOnlySet<string> referencedAudioFileNames)
    {
        if (string.IsNullOrWhiteSpace(recordingsDirectory) || !Directory.Exists(recordingsDirectory))
        {
            return;
        }

        try
        {
            foreach (var stagedPath in Directory.EnumerateFiles(recordingsDirectory, "*.deltmp"))
            {
                if (!TryExtractOriginalFileName(Path.GetFileName(stagedPath), out var originalFileName))
                {
                    continue;
                }

                if (referencedAudioFileNames.Contains(originalFileName))
                {
                    var originalPath = ResolveSafePath(recordingsDirectory, originalFileName);
                    if (originalPath is not null)
                    {
                        try
                        {
                            if (!File.Exists(originalPath))
                            {
                                File.Move(stagedPath, originalPath, overwrite: false);
                            }
                            else
                            {
                                TryDeletePath(stagedPath);
                            }
                        }
                        catch (Exception exception) when (
                            exception is IOException or UnauthorizedAccessException or SecurityException)
                        {
                        }
                    }
                }
                else
                {
                    TryDeletePath(stagedPath);
                }
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
    }

    internal static bool TryExtractOriginalFileName(string stagedFileName, out string originalFileName)
    {
        originalFileName = string.Empty;
        const string marker = ".deltmp";
        if (string.IsNullOrWhiteSpace(stagedFileName)
            || !stagedFileName.EndsWith(marker, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var withoutExt = stagedFileName[..^marker.Length];
        var lastDot = withoutExt.LastIndexOf('.');
        if (lastDot <= 0 || withoutExt.Length - lastDot - 1 != 32)
        {
            return false;
        }

        var candidate = withoutExt[..lastDot];
        if (!candidate.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        originalFileName = candidate;
        return true;
    }

    internal static AppErrorCode? TryDeleteNamedFileOutcome(string recordingsDirectory, string? fileName)
    {
        var path = ResolveSafePath(recordingsDirectory, fileName);
        return path is null ? null : TryDeletePathOutcome(path);
    }

    private static AppErrorCode? CleanupTempFiles(
        string recordingsDirectory,
        TimeSpan? maxAge,
        DateTimeOffset now,
        bool includeDelTmp = false)
    {
        AppErrorCode? firstError = null;
        var patterns = includeDelTmp ? new[] { "*.tmp", "*.deltmp" } : new[] { "*.tmp" };
        foreach (var pattern in patterns)
        {
            foreach (var path in Directory.EnumerateFiles(recordingsDirectory, pattern))
            {
                if (maxAge is { } threshold)
                {
                    try
                    {
                        var info = new FileInfo(path);
                        if (!info.Exists || now - info.LastWriteTimeUtc < threshold)
                        {
                            continue;
                        }
                    }
                    catch (Exception exception) when (
                        exception is IOException or UnauthorizedAccessException or SecurityException)
                    {
                        continue;
                    }
                }

                firstError ??= TryDeletePathOutcome(path);
            }
        }

        return firstError;
    }

    private string? ResolveSafePath(string? fileName) =>
        ResolveSafePath(RecordingsDirectory, fileName);

    internal static string? ResolveSafePath(string recordingsDirectory, string? fileName)
    {
        if (string.IsNullOrWhiteSpace(recordingsDirectory)
            || string.IsNullOrWhiteSpace(fileName)
            || Path.IsPathRooted(fileName)
            || !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            return null;
        }

        var fullRoot = Path.GetFullPath(recordingsDirectory);
        var full = Path.GetFullPath(Path.Combine(fullRoot, fileName));
        var rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        return full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    private static void TryDeletePath(string path) => _ = TryDeletePathOutcome(path);

    internal static AppErrorCode? TryDeletePathOutcome(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            return null;
        }
        catch (IOException)
        {
            return AppErrorCode.StorageUnavailable;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or SecurityException)
        {
            return AppErrorCode.AccessDenied;
        }
    }
}
