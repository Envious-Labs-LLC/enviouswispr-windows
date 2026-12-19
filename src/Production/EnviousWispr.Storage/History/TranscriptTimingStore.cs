using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.IO;

namespace EnviousWispr.Services.History;

/// <summary>
/// Durable atomic companion storage for <see cref="TranscriptTimingSidecar"/> files under
/// <c>transcripts/.timings/&lt;entryId&gt;.json</c> (#5044).
/// </summary>
public sealed class TranscriptTimingStore : ITranscriptTimingStore
{
    public const int MaximumSidecarBytes = 16 * 1024 * 1024;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private static readonly JsonSerializerOptions PendingDeletesSerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private readonly string _pendingDeletesPath;
    private readonly object _pendingGate = new();

    public TranscriptTimingStore(string timingsDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(timingsDirectory);
        TimingsDirectory = Path.GetFullPath(timingsDirectory);
        var timingsParent = Path.GetDirectoryName(TimingsDirectory);
        var dirToken = Path.GetFileName(TimingsDirectory).TrimStart('.');
        if (string.IsNullOrWhiteSpace(dirToken))
        {
            dirToken = "timings";
        }

        _pendingDeletesPath = !string.IsNullOrWhiteSpace(timingsParent)
            ? Path.Combine(timingsParent, $".{dirToken}.pending-deletes.json")
            : Path.Combine(TimingsDirectory, ".pending-deletes");
    }

    internal sealed record StagedTimingDelete(string OriginalPath, string StagedPath);

    public string TimingsDirectory { get; }

    public bool HasSidecar(Guid entryId)
    {
        if (entryId == Guid.Empty)
        {
            return false;
        }

        try
        {
            var path = PathForEntry(entryId);
            return File.Exists(path);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            return false;
        }
    }

    public async Task<TranscriptTimingSidecar?> LoadAsync(
        Guid entryId,
        string expectedText,
        CancellationToken cancellationToken = default)
    {
        if (entryId == Guid.Empty || string.IsNullOrWhiteSpace(expectedText))
        {
            return null;
        }

        var path = PathForEntry(entryId);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || info.Length > MaximumSidecarBytes)
            {
                return null;
            }

            var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            var sidecar = JsonSerializer.Deserialize<TranscriptTimingSidecar>(json, SerializerOptions);
            return sidecar?.ValidatedForText(expectedText);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is JsonException or IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            return null;
        }
    }

    public Task SaveAsync(
        Guid entryId,
        TranscriptTimingSidecar sidecar,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sidecar);
        cancellationToken.ThrowIfCancellationRequested();
        if (entryId == Guid.Empty || sidecar.Spans is null || sidecar.Spans.Count == 0)
        {
            return Task.CompletedTask;
        }

        return Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                SaveSynchronously(entryId, sidecar);
            },
            cancellationToken);
    }

    internal void SaveSynchronously(Guid entryId, TranscriptTimingSidecar sidecar)
    {
        if (entryId == Guid.Empty || sidecar.Spans is null || sidecar.Spans.Count == 0)
        {
            return;
        }

        try
        {
            ClearPendingDelete($"{entryId:D}.json");
            var path = PathForEntry(entryId);
            var json = JsonSerializer.Serialize(sidecar, SerializerOptions);
            _ = AtomicFileWriter.WriteText(path, json);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            // Optional timing companion persistence is non-fatal once History row commit succeeded.
        }
    }

    public void Delete(Guid entryId)
    {
        if (entryId == Guid.Empty)
        {
            return;
        }

        DrainPendingDeletes([$"{entryId:D}.json"]);
    }

    public void DeleteBatch(IEnumerable<Guid> entryIds)
    {
        ArgumentNullException.ThrowIfNull(entryIds);
        DrainPendingDeletes(entryIds
            .Where(id => id != Guid.Empty)
            .Select(id => $"{id:D}.json"));
    }

    public void DeleteAll() => _ = DeleteAllWithOutcome();

    internal void DrainPendingDeletes() => DrainPendingDeletes([]);

    internal AppErrorCode? TryStageDeleteAll(out List<StagedTimingDelete> staged)
    {
        staged = [];
        if (!Directory.Exists(TimingsDirectory))
        {
            return null;
        }

        string[] candidateFiles;
        try
        {
            candidateFiles = Directory.EnumerateFiles(TimingsDirectory, "*.json").ToArray();
        }
        catch (IOException)
        {
            return AppErrorCode.StorageUnavailable;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or SecurityException)
        {
            return AppErrorCode.AccessDenied;
        }

        foreach (var path in candidateFiles)
        {
            var stagedPath = $"{path}.{Guid.NewGuid():N}.deltmp";
            try
            {
                if (!File.Exists(path))
                {
                    continue;
                }

                File.Move(path, stagedPath, overwrite: false);
                staged.Add(new StagedTimingDelete(path, stagedPath));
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

    internal static void RollbackStagedDeletes(IReadOnlyList<StagedTimingDelete> staged)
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

    internal AppErrorCode? CommitStagedDeletes(IReadOnlyList<StagedTimingDelete> staged)
    {
        AppErrorCode? firstError = null;
        foreach (var item in staged)
        {
            firstError ??= TryDeletePathOutcome(item.StagedPath);
        }

        var remainingError = DeleteAllWithOutcome();
        firstError ??= remainingError;
        return firstError;
    }

    internal AppErrorCode? DeleteAllWithOutcome()
    {
        lock (_pendingGate)
        {
            AppErrorCode? firstError = null;
            var stillBlocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var fileName in ReadPendingDeletesManifestLocked())
            {
                if (string.IsNullOrWhiteSpace(fileName))
                {
                    continue;
                }

                var path = ResolveSafePath(fileName);
                if (path is null)
                {
                    continue;
                }

                if (TryDeletePathOutcome(path) is { } err)
                {
                    firstError ??= err;
                    stillBlocked.Add(fileName);
                }
            }

            if (Directory.Exists(TimingsDirectory))
            {
                try
                {
                    foreach (var path in Directory.EnumerateFiles(TimingsDirectory, "*.json"))
                    {
                        if (TryDeletePathOutcome(path) is { } err)
                        {
                            firstError ??= err;
                            stillBlocked.Add(Path.GetFileName(path));
                        }
                    }

                    foreach (var tempPath in Directory.EnumerateFiles(TimingsDirectory, "*.deltmp"))
                    {
                        if (TryDeletePathOutcome(tempPath) is { } err)
                        {
                            firstError ??= err;
                        }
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
            }

            if (stillBlocked.Count == 0)
            {
                DeletePendingDeletesManifestLocked();
            }
            else
            {
                WritePendingDeletesManifestLocked(stillBlocked.ToArray());
            }

            return firstError;
        }
    }

    private void DrainPendingDeletes(IEnumerable<string> newlyRemovedFileNames)
    {
        lock (_pendingGate)
        {
            var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(_pendingDeletesPath))
            {
                foreach (var fileName in ReadPendingDeletesManifestLocked())
                {
                    if (!string.IsNullOrWhiteSpace(fileName))
                    {
                        pending.Add(fileName);
                    }
                }
            }

            foreach (var fileName in newlyRemovedFileNames)
            {
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    pending.Add(fileName);
                }
            }

            if (pending.Count == 0)
            {
                return;
            }

            var stillBlocked = new List<string>();
            foreach (var fileName in pending)
            {
                var path = ResolveSafePath(fileName);
                if (path is not null && TryDeletePathOutcome(path) is not null)
                {
                    stillBlocked.Add(fileName);
                }
            }

            if (stillBlocked.Count == 0)
            {
                DeletePendingDeletesManifestLocked();
            }
            else
            {
                WritePendingDeletesManifestLocked(stillBlocked);
            }
        }
    }

    private void ClearPendingDelete(string fileName)
    {
        lock (_pendingGate)
        {
            if (!File.Exists(_pendingDeletesPath))
            {
                return;
            }

            var remaining = ReadPendingDeletesManifestLocked()
                .Where(existing => !string.IsNullOrWhiteSpace(existing)
                    && !string.Equals(existing, fileName, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (remaining.Length == 0)
            {
                DeletePendingDeletesManifestLocked();
            }
            else
            {
                WritePendingDeletesManifestLocked(remaining);
            }
        }
    }

    private string PathForEntry(Guid entryId) =>
        Path.Combine(TimingsDirectory, $"{entryId:D}.json");

    private string? ResolveSafePath(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)
            || !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            return null;
        }

        var full = Path.GetFullPath(Path.Combine(TimingsDirectory, fileName));
        var rootWithSep = TimingsDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? TimingsDirectory
            : TimingsDirectory + Path.DirectorySeparatorChar;
        return full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    private static AppErrorCode? TryDeletePathOutcome(string path)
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

    private string[] ReadPendingDeletesManifestLocked()
    {
        try
        {
            if (!File.Exists(_pendingDeletesPath))
            {
                return [];
            }

            var json = File.ReadAllText(_pendingDeletesPath);
            return JsonSerializer.Deserialize<string[]>(json, PendingDeletesSerializerOptions) ?? [];
        }
        catch (Exception exception) when (
            exception is JsonException or IOException or UnauthorizedAccessException or SecurityException)
        {
            return [];
        }
    }

    private void WritePendingDeletesManifestLocked(IReadOnlyList<string> fileNames)
    {
        try
        {
            var json = JsonSerializer.Serialize(fileNames, PendingDeletesSerializerOptions);
            _ = AtomicFileWriter.WriteText(_pendingDeletesPath, json);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
    }

    private void DeletePendingDeletesManifestLocked()
    {
        try
        {
            if (File.Exists(_pendingDeletesPath))
            {
                File.Delete(_pendingDeletesPath);
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
    }
}
