using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;

namespace EnviousWispr.Core.History;

public sealed record DictationHistoryEntry(
    Guid Id,
    DateTimeOffset CreatedAt,
    string Text,
    string EngineId,
    bool WasPolished,
    bool WasDelivered,
    DateTimeOffset? ExpiresAt = null,
    string? OriginalText = null,
    string? LanguageCode = null,
    string? PolishProviderId = null,
    string? PolishModelId = null,
    string? AudioFileName = null,
    long? AudioDurationMs = null,
    string? TargetAppName = null,
    string? SourceFilePath = null,
    Guid? MeetingId = null,
    string? SearchKeywords = null,
    HistorySnippetMask? SnippetMask = null,
    // The microphone went away while this was recorded, so the words may stop short. Ref: #621.
    bool MicrophoneRemoved = false)
{
    public const int MaximumTextLength = 100_000;

    public static DictationHistoryEntry Create(
        DateTimeOffset createdAt,
        string text,
        string engineId,
        bool wasPolished,
        bool wasDelivered,
        DateTimeOffset? expiresAt = null,
        string? originalText = null,
        string? languageCode = null,
        string? polishProviderId = null,
        string? polishModelId = null,
        string? audioFileName = null,
        long? audioDurationMs = null,
        string? targetAppName = null,
        string? sourceFilePath = null,
        Guid? meetingId = null,
        string? searchKeywords = null) => new(
            Guid.NewGuid(),
            createdAt,
            text,
            engineId,
            wasPolished,
            wasDelivered,
            expiresAt,
            originalText,
            languageCode,
            polishProviderId,
            polishModelId,
            audioFileName,
            audioDurationMs,
            targetAppName,
            sourceFilePath,
            meetingId,
            searchKeywords);

    public bool IsValid =>
        Id != Guid.Empty &&
        CreatedAt != default &&
        !string.IsNullOrWhiteSpace(Text) &&
        Text.Length <= MaximumTextLength &&
        !string.IsNullOrWhiteSpace(EngineId) &&
        EngineId.Length <= 256 &&
        (ExpiresAt is null || ExpiresAt > CreatedAt) &&
        (OriginalText is null || (OriginalText.Length <= MaximumTextLength && !string.IsNullOrWhiteSpace(OriginalText))) &&
        (LanguageCode is null || LanguageCode.Length <= 64) &&
        (PolishProviderId is null || PolishProviderId.Length <= 128) &&
        (PolishModelId is null || PolishModelId.Length <= 128) &&
        (AudioFileName is null || (
            !string.IsNullOrWhiteSpace(AudioFileName) &&
            AudioFileName.Length <= 256 &&
            !Path.IsPathRooted(AudioFileName) &&
            string.Equals(Path.GetFileName(AudioFileName), AudioFileName, StringComparison.Ordinal))) &&
        (AudioDurationMs is null or >= 0) &&
        (TargetAppName is null || TargetAppName.Length <= 256) &&
        (SourceFilePath is null || SourceFilePath.Length <= 2048) &&
        (MeetingId is null || MeetingId != Guid.Empty) &&
        (SearchKeywords is null || SearchKeywords.Length <= 2048);
}

/// <summary>Metadata for a locally archived dictation recording paired with a history entry.</summary>
public sealed record ArchivedDictationAudio(string FileName, long DurationMs);

/// <summary>Measured local disk usage and configured budget for saved dictation WAV recordings.</summary>
public sealed record DictationAudioStorageSnapshot(
    int RecordingCount,
    long TotalBytes,
    long BudgetBytes = DictationRecordingRetention.DefaultMaximumTotalBytes,
    int MaximumRecordings = DictationRecordingRetention.DefaultMaximumRecordings);

/// <summary>Local-only dictation recording archive paired with History entries.</summary>
public interface IDictationAudioArchive
{
    ArchivedDictationAudio? SaveForEntry(Guid entryId, CapturedAudio audio);

    DictationAudioStorageSnapshot GetStorageSnapshot() => new(0, 0);

    Task<DictationAudioStorageSnapshot> GetStorageSnapshotAsync(CancellationToken cancellationToken = default) =>
        Task.Run(GetStorageSnapshot, cancellationToken);

    bool TryClearAllRespectingExports(out bool exportInProgress, out AppErrorCode? errorCode)
    {
        ClearAll();
        exportInProgress = false;
        errorCode = null;
        return true;
    }

    void PruneRetention(string? keepFileName = null, long keepBytes = 0)
    {
    }

    void ClearAll()
    {
    }

    void DeleteFile(string? fileName);

    string? ResolveExistingPath(string? fileName) => null;

    IDisposable BeginExportProtection(string? fileName) => NoOpDisposable.Instance;
}

internal sealed class NoOpDisposable : IDisposable
{
    public static readonly NoOpDisposable Instance = new();
    public void Dispose() { }
}

public enum HistoryLoadStatus
{
    Loaded,
    Missing,
    Invalid,
    Unavailable,
}

public sealed record HistoryLoadResult(
    IReadOnlyList<DictationHistoryEntry> Entries,
    HistoryLoadStatus Status,
    AppError? Error = null);

public sealed record HistoryOperationResult(bool Succeeded, AppError? Error = null);

public enum HistoryRepolishUpdateStatus
{
    Updated,
    NotFound,
    Expired,
    Stale,
    Failed,
}

public sealed record HistoryRepolishUpdateResult(
    HistoryRepolishUpdateStatus Status,
    DictationHistoryEntry? UpdatedEntry = null,
    AppError? Error = null)
{
    public bool Succeeded => Status == HistoryRepolishUpdateStatus.Updated;

    public static HistoryRepolishUpdateResult Updated(DictationHistoryEntry entry) =>
        new(HistoryRepolishUpdateStatus.Updated, entry);

    public static HistoryRepolishUpdateResult NotFound() =>
        new(HistoryRepolishUpdateStatus.NotFound);

    public static HistoryRepolishUpdateResult Expired() =>
        new(HistoryRepolishUpdateStatus.Expired);

    public static HistoryRepolishUpdateResult Stale() =>
        new(HistoryRepolishUpdateStatus.Stale);

    public static HistoryRepolishUpdateResult Failed(AppError? error = null) =>
        new(HistoryRepolishUpdateStatus.Failed, Error: error);
}

public enum HistoryRepolishStatus
{
    Succeeded,
    NoProviderConfigured,
    EntryNotFound,
    EntryExpired,
    EscapeRecoveryEntryMustBeKept,
    StaleEntry,
    PolishRefused,
    SnippetPolishRejected,
    SnippetOnly,
    Failed,
    Closing,
}

public sealed record HistoryRepolishResult(
    HistoryRepolishStatus Status,
    DictationHistoryEntry? Entry = null,
    bool CopiedToClipboard = false)
{
    public bool Succeeded => Status == HistoryRepolishStatus.Succeeded;

    public static HistoryRepolishResult Success(DictationHistoryEntry entry, bool copied = false) =>
        new(HistoryRepolishStatus.Succeeded, entry, copied);

    public static HistoryRepolishResult NoProvider() =>
        new(HistoryRepolishStatus.NoProviderConfigured);

    public static HistoryRepolishResult NotFound() =>
        new(HistoryRepolishStatus.EntryNotFound);

    public static HistoryRepolishResult Expired() =>
        new(HistoryRepolishStatus.EntryExpired);

    public static HistoryRepolishResult MustBeKept() =>
        new(HistoryRepolishStatus.EscapeRecoveryEntryMustBeKept);

    public static HistoryRepolishResult Stale() =>
        new(HistoryRepolishStatus.StaleEntry);

    public static HistoryRepolishResult Refused() =>
        new(HistoryRepolishStatus.PolishRefused);

    public static HistoryRepolishResult SnippetPolishRejected() =>
        new(HistoryRepolishStatus.SnippetPolishRejected);

    public static HistoryRepolishResult SnippetOnly() =>
        new(HistoryRepolishStatus.SnippetOnly);

    public static HistoryRepolishResult FailedResult() =>
        new(HistoryRepolishStatus.Failed);

    public static HistoryRepolishResult ClosingResult() =>
        new(HistoryRepolishStatus.Closing);
}

public interface IHistoryRepolishService
{
    Task<HistoryRepolishResult> RepolishAsync(
        Guid entryId,
        bool copyToClipboard = false,
        CancellationToken cancellationToken = default);

    Task<HistoryRepolishResult> RepolishAsync(
        DictationHistoryEntry entry,
        bool copyToClipboard = false,
        CancellationToken cancellationToken = default);
}

public enum HistoryEntryKindFilter
{
    All,
    Dictation,
    TranscribeFile,
    Meeting,
}

public sealed record HistoryPageQuery(
    int RetentionDays,
    DateTimeOffset Now,
    int Limit,
    string SearchQuery = "",
    HistoryEntryKindFilter KindFilter = HistoryEntryKindFilter.All,
    DateTimeOffset? CreatedFromUtc = null,
    DateTimeOffset? CreatedToUtcExclusive = null,
    TimeZoneInfo? LocalTimeZone = null,
    string? AppName = null);

/// <summary>What the person is still to be told about a damaged history file that was repaired.</summary>
public enum HistoryRepairNotice
{
    None,
    Repaired,

    /// <summary>Nothing could be read from the damaged file.</summary>
    StartedAgain,
}

/// <param name="HasKeptDamagedFile">A set-aside damaged file is still on the PC, so there is something to delete.</param>
public sealed record HistoryPageResult(
    IReadOnlyList<DictationHistoryEntry> Entries,
    HistoryLoadStatus Status,
    int TotalStoredCount,
    int TotalMatchingCount,
    IReadOnlyDictionary<DateOnly, int> DayCounts,
    AppError? Error = null,
    HistoryRepairNotice RepairNotice = HistoryRepairNotice.None,
    bool HasKeptDamagedFile = false);

public interface IHistoryQueryStore
{
    Task<HistoryPageResult> QueryPageAsync(
        HistoryPageQuery query,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Guid>> QueryMatchingIdsAsync(
        HistoryPageQuery query,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> QueryDistinctTargetAppsAsync(
        HistoryEntryKindFilter kindFilter,
        int retentionDays,
        DateTimeOffset now,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    Task DismissRepairNoticeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public interface IHistoryStore
{
    Task<HistoryLoadResult> LoadAsync(
        int retentionDays,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task<DictationHistoryEntry?> GetAsync(
        Guid id,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<DictationHistoryEntry?>(null);

    Task<HistoryOperationResult> AddAsync(
        DictationHistoryEntry entry,
        int retentionDays,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task<HistoryOperationResult> AddAsync(
        DictationHistoryEntry entry,
        int retentionDays,
        DateTimeOffset now,
        TranscriptTimingSidecar? timingSidecar,
        CancellationToken cancellationToken = default) =>
        AddAsync(entry, retentionDays, now, cancellationToken);

    Task<HistoryRepolishUpdateResult> UpdateRepolishedAsync(
        Guid id,
        string expectedCurrentText,
        string newText,
        bool wasPolished,
        string? providerId,
        string? modelId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(HistoryRepolishUpdateResult.Failed());

    /// <summary>
    /// Writes <paramref name="replacement"/> over an entry only while the stored entry still equals
    /// <paramref name="expected"/> field for field. It never adds an entry. Ref: #522.
    /// </summary>
    Task<HistoryRepolishUpdateResult> ReplaceAsync(
        DictationHistoryEntry expected,
        DictationHistoryEntry replacement,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(HistoryRepolishUpdateResult.Failed());

    Task<HistoryOperationResult> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes all history entries matching <paramref name="ids"/>.</summary>
    async Task<HistoryOperationResult> DeleteManyAsync(
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        foreach (var id in ids)
        {
            var result = await DeleteAsync(id, cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                return result;
            }
        }

        return new HistoryOperationResult(true);
    }

    Task<HistoryOperationResult> KeepAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    Task<HistoryOperationResult> ClearAsync(CancellationToken cancellationToken = default);
}
