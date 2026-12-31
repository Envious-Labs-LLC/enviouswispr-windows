using System.Security;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Settings;
using Microsoft.Data.Sqlite;

namespace EnviousWispr.Services.History;

/// <summary>
/// SQLite + FTS5 history store with single-writer serialization, safe migration from legacy
/// <c>history.json</c>, staged audio cleanup parity, and background-friendly keyset/limit queries.
/// </summary>
public sealed partial class SqliteHistoryStore : IHistoryStore, IHistoryQueryStore, IDisposable
{
    private const int CurrentSchemaVersion = 8;
    private const int BusyTimeoutMilliseconds = 5000;
    private const int SqliteErrorCantOpen = 14;
    private const int SqliteErrorCorrupt = 11;
    private const int SqliteErrorNotADb = 26;
    private const int SqliteErrorPerm = 3;
    private const int SqliteErrorReadOnly = 8;
    private const int SqliteErrorAuth = 23;
    private const int SqliteErrorFull = 13;
    private const int DiskFullResult = unchecked((int)0x80070070);
    private const int HandleDiskFullResult = unchecked((int)0x80070027);

    private static readonly IReadOnlyDictionary<DateOnly, int> EmptyDayCounts =
        new Dictionary<DateOnly, int>();

    private readonly string _databasePath;
    private readonly string? _legacyJsonPath;
    private readonly string _recordingsDirectory;
    private readonly TranscriptTimingStore _timingStore;
    private readonly HistoryAudioDeleteJournal _audioJournal;
    private readonly Func<IReadOnlyList<DictationHistoryEntry>>? _meetingEntries;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SqliteConnection? _connection;
    private bool _recoveredStagedOnInstance;
    private int _queryStagedRecoveryDone;
    private bool _pruneWatermarkValid;
    private long _earliestCreatedUtcTicks = long.MaxValue;
    private long _earliestExpiryUtcTicks = long.MaxValue;
    private int _knownEntryCount;
    private int _prunePassCount;
    private bool _disposed;

    internal int PrunePassCountForTesting => Volatile.Read(ref _prunePassCount);

    /// <summary>
    /// Raised after history deletion or clear removes rows linked to EnviousMeet recordings
    /// (<c>meeting_id</c>), outside the SQLite write gate. Nothing removes such a row on its own.
    /// </summary>
    public event Action<IReadOnlyCollection<Guid>>? MeetingIdsRemoved;

    /// <summary>
    /// Raised when "Delete all history" succeeded, INSIDE the write gate: a write still waiting for the gate can be
    /// cancelled here before it lands after the clear. A handler must not wait on this store.
    /// </summary>
    public event Action? Cleared;

    public SqliteHistoryStore(
        string databasePath,
        string? legacyJsonPath = null,
        string? recordingsDirectory = null,
        string? timingsDirectory = null,
        Func<IReadOnlyList<DictationHistoryEntry>>? meetingEntries = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _databasePath = Path.GetFullPath(databasePath);
        _legacyJsonPath = string.IsNullOrWhiteSpace(legacyJsonPath)
            ? null
            : Path.GetFullPath(legacyJsonPath);
        var dbDirectory = Path.GetDirectoryName(_databasePath) ?? AppContext.BaseDirectory;
        _recordingsDirectory = !string.IsNullOrWhiteSpace(recordingsDirectory)
            ? Path.GetFullPath(recordingsDirectory)
            : Path.Combine(dbDirectory, "recordings", "dictations");
        var resolvedTimingsDirectory = !string.IsNullOrWhiteSpace(timingsDirectory)
            ? Path.GetFullPath(timingsDirectory)
            : Path.Combine(dbDirectory, "transcripts", ".timings");
        _timingStore = new TranscriptTimingStore(resolvedTimingsDirectory);
        var pendingPath = Path.Combine(
            dbDirectory,
            $".{Path.GetFileName(_databasePath)}.pending-audio-deletes.json");
        _audioJournal = new HistoryAudioDeleteJournal(_recordingsDirectory, pendingPath);
        _meetingEntries = meetingEntries;
    }

    public async Task<HistoryLoadResult> LoadAsync(
        int retentionDays,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ValidateRetention(retentionDays);
        ThrowIfDisposed();

        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await Task.Run(
                    () =>
                    {
                        var loaded = Repairing(() => LoadCore(retentionDays, now, cancellationToken));
                        RemoveKeptFilesPastTheirTime(retentionDays, now);
                        return loaded;
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<HistoryPageResult> QueryPageAsync(
        HistoryPageQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ValidateRetention(query.RetentionDays);
        ThrowIfDisposed();

        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await Task.Run(
                    () =>
                    {
                        var page = Repairing(() => QueryPageCore(query, cancellationToken));
                        RemoveKeptFilesPastTheirTime(query.RetentionDays, query.Now);
                        return page with { HasKeptDamagedFile = HasKeptFiles() };
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<Guid>> QueryMatchingIdsAsync(
        HistoryPageQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ValidateRetention(query.RetentionDays);
        ThrowIfDisposed();

        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await Task.Run(
                    () => Repairing(() => QueryMatchingIdsCore(query, cancellationToken)),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<string>> QueryDistinctTargetAppsAsync(
        HistoryEntryKindFilter kindFilter,
        int retentionDays,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ValidateRetention(retentionDays);
        ThrowIfDisposed();

        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await Task.Run(
                    () => Repairing(() => QueryDistinctTargetAppsCore(kindFilter, retentionDays, now, cancellationToken)),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<DictationHistoryEntry?> GetAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await Task.Run(() => Repairing(() => GetCore(id, cancellationToken)), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<DictationHistoryEntry?> FindAsync(
        int retentionDays,
        DateTimeOffset now,
        Guid? id,
        Func<DictationHistoryEntry, bool> wanted,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        ValidateRetention(retentionDays);
        ThrowIfDisposed();

        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await Task.Run(
                    () =>
                    {
                        var found = Repairing(() => FindCore(retentionDays, now, id, wanted, cancellationToken));
                        RemoveKeptFilesPastTheirTime(retentionDays, now);
                        return found;
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<HistoryOperationResult> AddAsync(
        DictationHistoryEntry entry,
        int retentionDays,
        DateTimeOffset now,
        CancellationToken cancellationToken = default) =>
        AddAsync(entry, retentionDays, now, timingSidecar: null, cancellationToken);

    public async Task<HistoryOperationResult> AddAsync(
        DictationHistoryEntry entry,
        int retentionDays,
        DateTimeOffset now,
        TranscriptTimingSidecar? timingSidecar,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ValidateRetention(retentionDays);
        ThrowIfDisposed();
        if (!entry.IsValid)
        {
            return Failure(AppErrorCode.InvalidData, canRetry: false);
        }

        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await Task.Run(
                    () =>
                    {
                        var added = Repairing(() => AddCore(entry, retentionDays, now, timingSidecar, cancellationToken));
                        RemoveKeptFilesPastTheirTime(retentionDays, now);
                        return added;
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<HistoryRepolishUpdateResult> ReplaceAsync(
        DictationHistoryEntry expected,
        DictationHistoryEntry replacement,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(replacement);
        ThrowIfDisposed();
        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => ReplaceCore(expected, replacement, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<HistoryRepolishUpdateResult> UpdateRepolishedAsync(
        Guid id,
        string expectedCurrentText,
        string newText,
        bool wasPolished,
        string? providerId,
        string? modelId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedCurrentText);
        ArgumentException.ThrowIfNullOrWhiteSpace(newText);
        ThrowIfDisposed();
        if (newText.Length > DictationHistoryEntry.MaximumTextLength)
        {
            return HistoryRepolishUpdateResult.Failed(
                new AppError(AppErrorCode.InvalidData, AppErrorStage.HistorySave, CanRetry: false));
        }

        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await Task.Run(
                    () => UpdateRepolishedCore(
                        id,
                        expectedCurrentText,
                        newText,
                        wasPolished,
                        providerId,
                        modelId,
                        cancellationToken),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<HistoryOperationResult> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default) =>
        DeleteManyAsync([id], cancellationToken);

    public async Task<HistoryOperationResult> DeleteManyAsync(
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ThrowIfDisposed();
        if (ids.Count == 0)
        {
            return new HistoryOperationResult(true);
        }

        HistoryOperationResult result;
        List<Guid> removedMeetings;
        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            (result, removedMeetings) = await Task.Run(() => Repairing(() => DeleteManyCore(ids, cancellationToken)), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        NotifyMeetingsRemoved(removedMeetings);
        return result;
    }

    public async Task<HistoryOperationResult> KeepAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await Task.Run(() => Repairing(() => KeepCore(id, cancellationToken)), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<HistoryOperationResult> ClearAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        HistoryOperationResult result;
        List<Guid> removedMeetings;
        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            (result, removedMeetings) = await Task.Run(() => Repairing(() => ClearCore(cancellationToken)), cancellationToken)
                .ConfigureAwait(false);
            if (result.Succeeded)
            {
                Cleared?.Invoke();
            }
        }
        finally
        {
            _gate.Release();
        }

        NotifyMeetingsRemoved(removedMeetings);
        return result;
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        // A quit does not wait for the cleaning: it starts again another time.
        Interlocked.Increment(ref _waitingForGate);
        StopCleaning();
        _gate.Wait();
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CloseConnection();
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    private HistoryLoadResult LoadCore(
        int retentionDays,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var openStatus = EnsureInitializedForReadCore(out var connection, out var loadError, cancellationToken);
        if (openStatus is not null)
        {
            return openStatus;
        }

        if (connection is null)
        {
            return new HistoryLoadResult([], HistoryLoadStatus.Missing);
        }

        try
        {
            RecoverStagedDeletesIfNeeded(connection);
            var pruned = EnsurePrunedAndRefreshWatermark(connection, retentionDays, now, forcePruneCheck: true);
            var entries = ReadAllEntriesCore(connection);
            DrainPrunedCompanions(pruned);
            return new HistoryLoadResult(entries, HistoryLoadStatus.Loaded);
        }
        catch (Exception exception)
        {
            NoteDamage(exception);
            InvalidateQueryStagedRecovery();
            return MapLoadException(exception);
        }
    }

    // What LoadCore does before it reads, then only as much of the reading as the answer needs. The keep-time pass
    // runs only when the watermark says something is due, as for a page: it counts all of History.
    private DictationHistoryEntry? FindCore(
        int retentionDays,
        DateTimeOffset now,
        Guid? id,
        Func<DictationHistoryEntry, bool> wanted,
        CancellationToken cancellationToken)
    {
        if (EnsureInitializedForReadCore(out var connection, out _, cancellationToken) is not null || connection is null)
        {
            return null;
        }

        try
        {
            RecoverStagedDeletesIfNeeded(connection);
            var pruned = EnsurePrunedAndRefreshWatermark(connection, retentionDays, now);
            var found = FindEntryCore(connection, id, wanted);
            DrainPrunedCompanions(pruned);
            return found;
        }
        catch (Exception exception)
        {
            NoteDamage(exception);
            InvalidateQueryStagedRecovery();
            _ = MapLoadException(exception);
            return null;
        }
    }

    private void NotifyMeetingsRemoved(List<Guid> removedMeetingIds)
    {
        if (removedMeetingIds.Count == 0 || Volatile.Read(ref _disposed))
        {
            return;
        }

        MeetingIdsRemoved?.Invoke(removedMeetingIds);
    }

    private void DrainPrunedCompanions(
        (List<string> RemovedAudio, List<Guid> RemovedEntryIds) pruned)
    {
        _audioJournal.DrainPendingAudioDeletes(pruned.RemovedAudio);
        _timingStore.DeleteBatch(pruned.RemovedEntryIds);
    }

    private void InvalidatePruneWatermark() => _pruneWatermarkValid = false;

    internal void InvalidateQueryStagedRecovery() => Volatile.Write(ref _queryStagedRecoveryDone, 0);

    private (List<string> RemovedAudio, List<Guid> RemovedEntryIds) EnsurePrunedAndRefreshWatermark(
        SqliteConnection connection,
        int retentionDays,
        DateTimeOffset now,
        bool forcePruneCheck = false)
    {
        var nowTicks = now.UtcTicks;
        var cutoffTicks = retentionDays > 0
            ? (now - TimeSpan.FromDays(retentionDays)).UtcTicks
            : long.MinValue;
        if (!forcePruneCheck &&
            _pruneWatermarkValid &&
            (retentionDays <= 0 || _earliestCreatedUtcTicks >= cutoffTicks) &&
            _earliestExpiryUtcTicks > nowTicks)
        {
            return ([], []);
        }

        Interlocked.Increment(ref _prunePassCount);
        var pruned = PruneExpiredAndOverflowCore(connection, retentionDays, now);
        RefreshPruneWatermark(connection);
        return pruned;
    }

    private void RefreshPruneWatermark(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        // Every row is counted (a filtered page reports it). The two oldest times leave meetings out, or one old
        // meeting would force a clean-up pass on every read. One subquery each, so each can use an index.
        cmd.CommandText =
            """
            SELECT (SELECT COUNT(*) FROM history_entries),
                   (SELECT MIN(created_at_utc_ticks) FROM history_entries WHERE +meeting_id IS NULL),
                   (SELECT MIN(expires_at_utc_ticks) FROM history_entries
                    WHERE expires_at_utc_ticks IS NOT NULL AND +meeting_id IS NULL);
            """;
        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            _knownEntryCount = reader.GetInt32(0);
            _earliestCreatedUtcTicks = reader.IsDBNull(1) ? long.MaxValue : reader.GetInt64(1);
            _earliestExpiryUtcTicks = reader.IsDBNull(2) ? long.MaxValue : reader.GetInt64(2);
            _pruneWatermarkValid = true;
        }
        else
        {
            _knownEntryCount = 0;
            _earliestCreatedUtcTicks = long.MaxValue;
            _earliestExpiryUtcTicks = long.MaxValue;
            _pruneWatermarkValid = true;
        }
    }

    private void CloseConnection()
    {
        InvalidatePruneWatermark();
        InvalidateQueryStagedRecovery();
        if (_connection is not null)
        {
            try
            {
                _connection.Close();
            }
            catch
            {
            }

            _connection.Dispose();
            _connection = null;
        }

        SqliteConnection.ClearAllPools();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

    private static void ValidateRetention(int retentionDays)
    {
        if (retentionDays is < RetentionDays.HistoryMinimum or > RetentionDays.HistoryMaximum)
        {
            throw new ArgumentOutOfRangeException(nameof(retentionDays));
        }
    }

    private static HistoryLoadResult MapLoadException(Exception exception) => exception switch
    {
        SqliteException sqlite when sqlite.SqliteErrorCode is SqliteErrorCorrupt or SqliteErrorNotADb =>
            new HistoryLoadResult([], HistoryLoadStatus.Invalid, new AppError(AppErrorCode.InvalidData, AppErrorStage.HistoryLoad, CanRetry: false)),
        SqliteException sqlite when sqlite.SqliteErrorCode is SqliteErrorPerm or SqliteErrorReadOnly or SqliteErrorAuth =>
            new HistoryLoadResult([], HistoryLoadStatus.Unavailable, new AppError(AppErrorCode.AccessDenied, AppErrorStage.HistoryLoad, CanRetry: true)),
        SqliteException =>
            new HistoryLoadResult([], HistoryLoadStatus.Unavailable, new AppError(AppErrorCode.StorageUnavailable, AppErrorStage.HistoryLoad, CanRetry: true)),
        UnauthorizedAccessException or SecurityException =>
            new HistoryLoadResult([], HistoryLoadStatus.Unavailable, new AppError(AppErrorCode.AccessDenied, AppErrorStage.HistoryLoad, CanRetry: true)),
        IOException =>
            new HistoryLoadResult([], HistoryLoadStatus.Unavailable, new AppError(AppErrorCode.StorageUnavailable, AppErrorStage.HistoryLoad, CanRetry: true)),
        _ => throw exception,
    };

    /// <remarks>A FULL DISK HAS ITS OWN CODE, so the person can be told what to do about it (#627).</remarks>
    internal static HistoryOperationResult MapSaveException(Exception exception) => exception switch
    {
        SqliteException sqlite when sqlite.SqliteErrorCode == SqliteErrorFull =>
            Failure(AppErrorCode.LowDiskSpace),
        IOException io when io.HResult is DiskFullResult or HandleDiskFullResult =>
            Failure(AppErrorCode.LowDiskSpace),
        SqliteException sqlite when sqlite.SqliteErrorCode is SqliteErrorCorrupt or SqliteErrorNotADb =>
            Failure(AppErrorCode.InvalidData, canRetry: false),
        SqliteException sqlite when sqlite.SqliteErrorCode is SqliteErrorPerm or SqliteErrorReadOnly or SqliteErrorAuth =>
            Failure(AppErrorCode.AccessDenied, canRetry: false),
        SqliteException =>
            Failure(AppErrorCode.StorageUnavailable, canRetry: true),
        UnauthorizedAccessException or SecurityException =>
            Failure(AppErrorCode.AccessDenied, canRetry: false),
        IOException =>
            Failure(AppErrorCode.StorageUnavailable, canRetry: true),
        _ => throw exception,
    };

    private static HistoryOperationResult Failure(AppErrorCode code, bool canRetry = true) => new(
        false,
        new AppError(code, AppErrorStage.HistorySave, canRetry));
}
