using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Speakers;

namespace EnviousWispr.Core.History;

/// <summary>How History's search compares letters, on the page and in the store alike.</summary>
public static class HistorySearch
{
    // Both ways, because neither is right alone: the PC's language pairs the Turkish i with its own capital and so
    // misses "Idea" for "idea"; comparing without language rules finds that one and misses the Turkish pairs.
    public static bool Finds(string? text, string query) =>
        text is not null &&
        (text.Contains(query, StringComparison.OrdinalIgnoreCase) ||
         text.Contains(query, StringComparison.CurrentCultureIgnoreCase));
}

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
    bool MicrophoneRemoved = false,
    // Only on a translated take: the language the words were SPOKEN in ("auto" when no one knows it).
    // LanguageCode holds the language of Text, so without this a translation looks like any other take.
    string? SpokenLanguageCode = null,
    // Only on a file transcript with two or more voices (#836). Text is the turns joined, without names.
    SpeakerLabels? Speakers = null)
{
    /// <summary>About forty hours of talk: a file or a meeting is kept whole.</summary>
    public const int MaximumTextLength = 2_000_000;

    /// <summary>
    /// The language of the words as they were spoken: <see cref="LanguageCode"/>, except on a translated take.
    /// Null when nothing knows it.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SpokenWordsLanguageCode => SpokenLanguageCode switch
    {
        null => LanguageCode,
        Settings.LanguageCatalog.AutomaticCode => null,
        _ => SpokenLanguageCode,
    };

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
        (SpokenLanguageCode is null || SpokenLanguageCode.Length <= 64) &&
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

    /// <summary>A new version is written and waits for the person to keep it or not. Nothing is saved.</summary>
    Written,

    /// <summary>The run is long and its text leaves this PC: nothing is sent until the person says yes. Ref: #703.</summary>
    AsksFirst,

    /// <summary>The person stopped it. Nothing is saved.</summary>
    Stopped,

    /// <summary>The AI is no longer the one the run was started with. Nothing was sent.</summary>
    AiChanged,
}

/// <summary>What a long run would send, and to which service.</summary>
public sealed record HistoryRepolishQuestion(string ProviderId, int Requests);

/// <summary>The part being polished now, counted from 1, and who is polishing it.</summary>
public sealed record HistoryRepolishProgress(int Part, int Parts, string ProviderId, string? ModelId);

/// <summary>What one re-polish may do and whom it tells.</summary>
/// <param name="Approved">The question the person said yes to.</param>
/// <param name="OnPart">Told before each part is sent, on any thread.</param>
/// <param name="IsSameAi">
/// For a run that named its AI on screen: whether this model, running on this PC or not, is still that one. Null runs
/// with whatever is set up.
/// </param>
public sealed record HistoryRepolishRun(
    HistoryRepolishQuestion? Approved = null,
    Action<HistoryRepolishProgress>? OnPart = null,
    Func<string?, bool, bool>? IsSameAi = null);

/// <summary>A new version of an entry's text, not saved. Nothing changes until it is kept.</summary>
/// <param name="Entry">The entry as it was read when the new version was written.</param>
public sealed record HistoryRepolishProposal(
    DictationHistoryEntry Entry,
    string NewText,
    string ProviderId,
    string? ModelId)
{
    /// <summary>Said beside the new text when some of its parts could not be polished.</summary>
    public string? Note { get; init; }

    /// <summary>For an entry with speakers: the new text of each turn, in order.</summary>
    public IReadOnlyList<string>? TurnTexts { get; init; }

    /// <summary>The new text is in the language spoken, where the saved one is a translation.</summary>
    public bool LeavesTranslation => Entry.SpokenLanguageCode is not null && Entry.OriginalText is not null;
}

public sealed record HistoryRepolishResult(
    HistoryRepolishStatus Status,
    DictationHistoryEntry? Entry = null,
    HistoryRepolishProposal? Proposal = null,
    HistoryRepolishQuestion? Question = null)
{
    public bool Succeeded => Status == HistoryRepolishStatus.Succeeded;

    public static HistoryRepolishResult Success(DictationHistoryEntry entry) =>
        new(HistoryRepolishStatus.Succeeded, entry);

    public static HistoryRepolishResult Written(HistoryRepolishProposal proposal) =>
        new(HistoryRepolishStatus.Written, proposal.Entry, proposal);

    public static HistoryRepolishResult AsksFirst(HistoryRepolishQuestion question) =>
        new(HistoryRepolishStatus.AsksFirst, Question: question);

    public static HistoryRepolishResult Stopped() =>
        new(HistoryRepolishStatus.Stopped);

    public static HistoryRepolishResult AiChanged() =>
        new(HistoryRepolishStatus.AiChanged);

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
    /// <summary>Writes a new version of an entry's text. Nothing is saved.</summary>
    Task<HistoryRepolishResult> PrepareAsync(
        Guid entryId,
        HistoryRepolishRun? run = null,
        CancellationToken cancellationToken = default);

    /// <summary>Saves a new version over the entry, unless its text changed since it was written.</summary>
    Task<HistoryRepolishResult> KeepAsync(HistoryRepolishProposal proposal, CancellationToken cancellationToken = default);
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

    /// <summary>
    /// Of what <see cref="LoadAsync"/> would list, the newest entry <paramref name="wanted"/> accepts; with
    /// <paramref name="id"/>, only that entry is looked at. Null when there is none. For an action that needs one
    /// entry and must not wait for all of History.
    /// </summary>
    async Task<DictationHistoryEntry?> FindAsync(
        int retentionDays,
        DateTimeOffset now,
        Guid? id,
        Func<DictationHistoryEntry, bool> wanted,
        CancellationToken cancellationToken = default)
    {
        var loaded = await LoadAsync(retentionDays, now, cancellationToken).ConfigureAwait(false);
        return loaded.Entries.Where(entry => (id is null || entry.Id == id) && wanted(entry)).MaxBy(entry => entry.CreatedAt);
    }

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
