using EnviousWispr.Core.History;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>What the history page's summary line is about.</summary>
public enum HistorySummary
{
    /// <summary>The local file is invalid; the source was preserved for recovery.</summary>
    Invalid,

    /// <summary>Windows could not open the private history file.</summary>
    Unavailable,

    /// <summary>History is off; new dictations will not be saved.</summary>
    Off,

    /// <summary>Nothing saved yet.</summary>
    Empty,

    /// <summary>Some number of local dictations, in <see cref="HistoryView.Entries"/>.</summary>
    Saved,

    /// <summary>The presentation is closing; nothing was read, and the page is not redrawn.</summary>
    Closing,
}

/// <summary>Which kind of history entries to display: All, live Dictation, Transcribe a File, or Meetings.</summary>
public enum HistoryKindFilter
{
    All,
    Dictation,
    TranscribeFile,
    Meeting,
}

/// <summary>What the history page shows after a load: the rows, and the one line about them.</summary>
public sealed record HistoryView(HistoryLoadStatus Status, IReadOnlyList<DictationHistoryEntry> Entries, HistorySummary Summary)
{
    public static HistoryView Loading { get; } = new(HistoryLoadStatus.Missing, [], HistorySummary.Empty);

    /// <summary>The load was refused because the presentation is closing; the page shows nothing new.</summary>
    public static HistoryView Closing { get; } = new(HistoryLoadStatus.Missing, [], HistorySummary.Closing);
}

/// <summary>One bounded page of history entries queried against the store, plus full matching counts.</summary>
public sealed record HistoryPageView(
    HistoryLoadStatus Status,
    IReadOnlyList<DictationHistoryEntry> Entries,
    HistorySummary Summary,
    int TotalStoredCount,
    int TotalMatchingCount,
    IReadOnlyDictionary<DateOnly, int> DayCounts,
    bool HasMore,
    int RemainingCount)
{
    private static readonly IReadOnlyDictionary<DateOnly, int> EmptyDays = new Dictionary<DateOnly, int>();

    public HistoryRepairNotice RepairNotice { get; init; }

    public bool HasKeptDamagedFile { get; init; }

    public static HistoryPageView Closing { get; } = new(
        HistoryLoadStatus.Missing,
        [],
        HistorySummary.Closing,
        TotalStoredCount: 0,
        TotalMatchingCount: 0,
        EmptyDays,
        HasMore: false,
        RemainingCount: 0);
}

/// <summary>How a history command went, and the page that follows it when it worked.</summary>
/// <param name="View">The reloaded rows after a command that changed the file; null when nothing changed.</param>
/// <param name="Closing">True when the command was refused or stopped because the presentation is closing; the page says nothing.</param>
public sealed record HistoryCommandResult(bool Succeeded, HistoryView? View, bool Closing = false)
{
    public static HistoryCommandResult Untouched { get; } = new(false, null);

    public static HistoryCommandResult Refused { get; } = new(false, null, Closing: true);
}

/// <summary>Outcome of a history store mutation that does not reload the full history list.</summary>
public sealed record HistoryMutationResult(bool Succeeded, bool Closing = false)
{
    public static HistoryMutationResult Applied { get; } = new(Succeeded: true);
    public static HistoryMutationResult Failed { get; } = new(Succeeded: false);
    public static HistoryMutationResult ClosingResult { get; } = new(Succeeded: false, Closing: true);
}

/// <summary>How a repolish command went, and the page that follows it when it worked.</summary>
public sealed record HistoryRepolishCommandResult(
    HistoryRepolishResult Result,
    HistoryView? View = null)
{
    public bool Succeeded => Result.Succeeded;
    public HistoryRepolishStatus Status => Result.Status;
    public DictationHistoryEntry? Entry => Result.Entry;
    public bool CopiedToClipboard => Result.CopiedToClipboard;
    public bool Closing => Result.Status == HistoryRepolishStatus.Closing;
}

/// <summary>The history page's decisions about its stores, without the page.</summary>
/// <remarks>
/// THE PAGE KEEPS THE CONFIRMATIONS, THE CLIPBOARD, THE LIST AND THE ANNOUNCEMENTS. What moves here
/// is what happens to the stores and what the page is shown afterwards: a command that failed leaves
/// the rows as they were and says so; one that worked reloads, so the rows are what the file now
/// holds rather than what the page remembers. The retention window and the clock are the page's
/// preference and this presenter's clock, read at the moment of the load.
///
/// EVERY STORE CALL IS MADE INSIDE THE PRESENTATION'S GATE. The exit disposes the history store once
/// the presentation has closed; a load or a command that was inside the store at that moment would
/// fault, so each takes a lease first and runs under the closing token, and one that arrives after
/// the close, or is stopped by it, answers <see cref="HistorySummary.Closing"/> or
/// <see cref="HistoryCommandResult.Refused"/> without touching the store.
/// </remarks>
public sealed class HistoryPresenter
{
    private readonly IHistoryStore _history;
    private readonly IRecoveryTextStore _recovery;
    private readonly Func<HistoryPreferences> _preferences;
    private readonly PresentationAdmission _admission;
    private readonly TimeProvider _clock;
    private readonly IHistoryRepolishService? _repolishService;
    private readonly Action? _notifyHistoryChanged;

    public event Action? HistoryChanged;

    /// <summary>Raised after entries are deleted from this page; null means all of them.</summary>
    public event Action<IReadOnlyCollection<Guid>?>? EntriesDeleted;

    /// <param name="preferences">
    /// The history preferences in force - retention, and whether history is on - read at the moment
    /// of each load, so a preference saved between two loads governs the second.
    /// </param>
    /// <param name="admission">The presentation's gate; one of this presenter's own, never closed, when it stands alone.</param>
    public HistoryPresenter(
        IHistoryStore history,
        IRecoveryTextStore recovery,
        Func<HistoryPreferences> preferences,
        TimeProvider? clock = null,
        PresentationAdmission? admission = null,
        IHistoryRepolishService? repolishService = null,
        Action? notifyHistoryChanged = null)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(recovery);
        ArgumentNullException.ThrowIfNull(preferences);
        _history = history;
        _recovery = recovery;
        _preferences = preferences;
        _admission = admission ?? new PresentationAdmission();
        _clock = clock ?? TimeProvider.System;
        _repolishService = repolishService;
        _notifyHistoryChanged = notifyHistoryChanged;
    }

    /// <summary>Reads the file under the current retention window and says what the page shows.</summary>
    public async Task<HistoryView> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!_admission.TryEnter(out var lease))
        {
            return HistoryView.Closing;
        }

        using (lease)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Closing);
            try
            {
                return await LoadInsideAsync(stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lease.Closing.IsCancellationRequested)
            {
                return HistoryView.Closing;
            }
        }
    }

    private async Task<HistoryView> LoadInsideAsync(CancellationToken cancellationToken)
    {
        var preferences = _preferences();
        var result = await _history
            .LoadAsync(preferences.RetentionDays, _clock.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);
        return new HistoryView(result.Status, result.Entries, Summarize(result.Status, result.Entries.Count, preferences));
    }

    private static HistorySummary Summarize(HistoryLoadStatus status, int count, HistoryPreferences preferences) => status switch
    {
        HistoryLoadStatus.Invalid => HistorySummary.Invalid,
        HistoryLoadStatus.Unavailable => HistorySummary.Unavailable,
        _ when !preferences.IsEnabled => HistorySummary.Off,
        _ when count == 0 => HistorySummary.Empty,
        _ => HistorySummary.Saved,
    };

    /// <summary>Queries one filtered page and full day counts without keeping the entire history in memory.</summary>
    public Task<HistoryPageView> QueryPageAsync(
        string query,
        HistoryKindFilter kind,
        HistoryDateRangeFilter dateRange,
        int limit,
        DateTimeOffset localNow,
        TimeZoneInfo? localTimeZone = null,
        CancellationToken cancellationToken = default) =>
        QueryPageAsync(query, kind, dateRange, limit, localNow, localTimeZone, appName: null, cancellationToken);

    /// <summary>Queries one filtered page with optional target-app scoping and full day counts.</summary>
    public async Task<HistoryPageView> QueryPageAsync(
        string query,
        HistoryKindFilter kind,
        HistoryDateRangeFilter dateRange,
        int limit,
        DateTimeOffset localNow,
        TimeZoneInfo? localTimeZone,
        string? appName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!_admission.TryEnter(out var lease))
        {
            return HistoryPageView.Closing;
        }

        using (lease)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Closing);
            try
            {
                var preferences = _preferences();
                var boundedLimit = Math.Max(0, limit);
                var normalizedApp = string.IsNullOrWhiteSpace(appName) ? null : appName.Trim();
                if (_history is IHistoryQueryStore queryStore)
                {
                    var (fromUtc, toUtc) = HistoryDiaryPresentation.GetDateRangeUtcBounds(dateRange, localNow, localTimeZone);
                    var pageQuery = new HistoryPageQuery(
                        preferences.RetentionDays,
                        _clock.GetUtcNow(),
                        boundedLimit,
                        query.Trim(),
                        MapKind(kind),
                        fromUtc,
                        toUtc,
                        localTimeZone,
                        normalizedApp);
                    var pageResult = await queryStore.QueryPageAsync(pageQuery, stop.Token).ConfigureAwait(false);
                    var remaining = Math.Max(0, pageResult.TotalMatchingCount - pageResult.Entries.Count);
                    return new HistoryPageView(
                        pageResult.Status,
                        pageResult.Entries,
                        Summarize(pageResult.Status, pageResult.TotalStoredCount, preferences),
                        pageResult.TotalStoredCount,
                        pageResult.TotalMatchingCount,
                        pageResult.DayCounts,
                        HasMore: remaining > 0,
                        RemainingCount: remaining)
                    {
                        RepairNotice = pageResult.RepairNotice,
                        HasKeptDamagedFile = pageResult.HasKeptDamagedFile,
                    };
                }

                var loaded = await _history
                    .LoadAsync(preferences.RetentionDays, _clock.GetUtcNow(), stop.Token)
                    .ConfigureAwait(false);
                var matching = Filter(loaded.Entries, query, kind, dateRange, localNow, localTimeZone, normalizedApp);
                var paged = HistoryDiaryPresentation.TakePage(matching, boundedLimit);
                var dayCounts = HistoryDiaryPresentation.CountByDay(matching, localTimeZone);
                return new HistoryPageView(
                    loaded.Status,
                    paged.Items,
                    Summarize(loaded.Status, loaded.Entries.Count, preferences),
                    loaded.Entries.Count,
                    matching.Count,
                    dayCounts,
                    paged.HasMore,
                    paged.RemainingCount);
            }
            catch (OperationCanceledException) when (lease.Closing.IsCancellationRequested)
            {
                return HistoryPageView.Closing;
            }
        }
    }

    /// <summary>
    /// What a keep time of <paramref name="days"/> days would delete at once, or null when History cannot say.
    /// A meeting is never deleted by the keep time. Ref: #651.
    /// </summary>
    public async Task<HistoryRemoval?> CountOlderThanAsync(int days, CancellationToken cancellationToken = default)
    {
        if (!_admission.TryEnter(out var lease))
        {
            return null;
        }

        using (lease)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Closing);
            try
            {
                var now = _clock.GetUtcNow();
                var loaded = await _history
                    .LoadAsync(_preferences().RetentionDays, now, stop.Token)
                    .ConfigureAwait(false);
                if (loaded.Status is not (HistoryLoadStatus.Loaded or HistoryLoadStatus.Missing))
                {
                    return null;
                }

                var cutoff = now - TimeSpan.FromDays(days);
                var older = loaded.Entries.Where(entry => entry.MeetingId is null && entry.CreatedAt < cutoff).ToArray();
                return new HistoryRemoval(older.Length, older.Count(entry => entry.AudioFileName is not null));
            }
            catch (OperationCanceledException) when (lease.Closing.IsCancellationRequested)
            {
                return null;
            }
        }
    }

    /// <summary>The person closed the notice about a repaired history file.</summary>
    public async Task DismissRepairNoticeAsync()
    {
        if (_history is not IHistoryQueryStore queryStore || !_admission.TryEnter(out var lease))
        {
            return;
        }

        using (lease)
        {
            try
            {
                await queryStore.DismissRepairNoticeAsync(lease.Closing).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lease.Closing.IsCancellationRequested)
            {
                // The notice comes back at the next start.
            }
        }
    }

    /// <summary>Queries all matching entry IDs across the store without loading full entry payloads.</summary>
    public Task<IReadOnlyList<Guid>> QueryMatchingIdsAsync(
        string query,
        HistoryKindFilter kind,
        HistoryDateRangeFilter dateRange,
        DateTimeOffset localNow,
        TimeZoneInfo? localTimeZone = null,
        CancellationToken cancellationToken = default) =>
        QueryMatchingIdsAsync(query, kind, dateRange, localNow, localTimeZone, appName: null, cancellationToken);

    /// <summary>Queries all matching entry IDs across the store with optional target-app scoping.</summary>
    public async Task<IReadOnlyList<Guid>> QueryMatchingIdsAsync(
        string query,
        HistoryKindFilter kind,
        HistoryDateRangeFilter dateRange,
        DateTimeOffset localNow,
        TimeZoneInfo? localTimeZone,
        string? appName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!_admission.TryEnter(out var lease))
        {
            return [];
        }

        using (lease)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Closing);
            try
            {
                var preferences = _preferences();
                var normalizedApp = string.IsNullOrWhiteSpace(appName) ? null : appName.Trim();
                if (_history is IHistoryQueryStore queryStore)
                {
                    var (fromUtc, toUtc) = HistoryDiaryPresentation.GetDateRangeUtcBounds(dateRange, localNow, localTimeZone);
                    var pageQuery = new HistoryPageQuery(
                        preferences.RetentionDays,
                        _clock.GetUtcNow(),
                        Limit: 0,
                        query.Trim(),
                        MapKind(kind),
                        fromUtc,
                        toUtc,
                        localTimeZone,
                        normalizedApp);
                    return await queryStore.QueryMatchingIdsAsync(pageQuery, stop.Token).ConfigureAwait(false);
                }

                var loaded = await _history
                    .LoadAsync(preferences.RetentionDays, _clock.GetUtcNow(), stop.Token)
                    .ConfigureAwait(false);
                return Filter(loaded.Entries, query, kind, dateRange, localNow, localTimeZone, normalizedApp)
                    .Select(entry => entry.Id)
                    .ToArray();
            }
            catch (OperationCanceledException) when (lease.Closing.IsCancellationRequested)
            {
                return [];
            }
        }
    }

    /// <summary>
    /// How many meetings a delete would take with it: among <paramref name="entryIds"/>, or in all of History
    /// when none are given.
    /// </summary>
    public async Task<int> CountMeetingsAsync(
        IReadOnlyCollection<Guid>? entryIds = null,
        CancellationToken cancellationToken = default)
    {
        var meetings = await QueryMatchingIdsAsync(
                string.Empty,
                HistoryKindFilter.Meeting,
                HistoryDateRangeFilter.AnyTime,
                _clock.GetUtcNow(),
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return entryIds is null ? meetings.Count : meetings.Intersect(entryIds).Count();
    }

    /// <summary>Lists distinct non-empty target application names recorded under the selected History tab.</summary>
    public async Task<IReadOnlyList<string>> QueryDistinctTargetAppsAsync(
        HistoryKindFilter kind,
        CancellationToken cancellationToken = default)
    {
        if (!_admission.TryEnter(out var lease))
        {
            return [];
        }

        using (lease)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Closing);
            try
            {
                var preferences = _preferences();
                if (_history is IHistoryQueryStore queryStore)
                {
                    return await queryStore
                        .QueryDistinctTargetAppsAsync(MapKind(kind), preferences.RetentionDays, _clock.GetUtcNow(), stop.Token)
                        .ConfigureAwait(false);
                }

                var loaded = await _history
                    .LoadAsync(preferences.RetentionDays, _clock.GetUtcNow(), stop.Token)
                    .ConfigureAwait(false);
                return Filter(loaded.Entries, string.Empty, kind)
                    .Select(entry => entry.TargetAppName?.Trim())
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
                    .ToArray()!;
            }
            catch (OperationCanceledException) when (lease.Closing.IsCancellationRequested)
            {
                return [];
            }
        }
    }

    private static HistoryEntryKindFilter MapKind(HistoryKindFilter kind) => kind switch
    {
        HistoryKindFilter.Dictation => HistoryEntryKindFilter.Dictation,
        HistoryKindFilter.TranscribeFile => HistoryEntryKindFilter.TranscribeFile,
        HistoryKindFilter.Meeting => HistoryEntryKindFilter.Meeting,
        _ => HistoryEntryKindFilter.All,
    };

    /// <summary>The rows whose text contains the query, or all of them for a blank query.</summary>
    public static IReadOnlyList<DictationHistoryEntry> Filter(IReadOnlyList<DictationHistoryEntry> entries, string query) =>
        Filter(entries, query, HistoryKindFilter.All);

    /// <summary>The rows matching the text query and kind filter.</summary>
    public static IReadOnlyList<DictationHistoryEntry> Filter(
        IReadOnlyList<DictationHistoryEntry> entries,
        string query,
        HistoryKindFilter kind) =>
        Filter(entries, query, kind, HistoryDateRangeFilter.AnyTime, DateTimeOffset.Now);

    /// <summary>The rows matching the text query, kind filter, local calendar date range, and optional app name.</summary>
    public static IReadOnlyList<DictationHistoryEntry> Filter(
        IReadOnlyList<DictationHistoryEntry> entries,
        string query,
        HistoryKindFilter kind,
        HistoryDateRangeFilter dateRange,
        DateTimeOffset localNow,
        TimeZoneInfo? localTimeZone = null,
        string? appName = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(query);
        var matchingKind = kind switch
        {
            HistoryKindFilter.Dictation => entries.Where(e => !IsFileTranscription(e) && !IsMeeting(e)),
            HistoryKindFilter.TranscribeFile => entries.Where(IsFileTranscription),
            HistoryKindFilter.Meeting => entries.Where(IsMeeting),
            _ => entries,
        };

        var matchingApp = string.IsNullOrWhiteSpace(appName)
            ? matchingKind
            : matchingKind.Where(entry =>
                string.Equals(entry.TargetAppName?.Trim(), appName.Trim(), StringComparison.OrdinalIgnoreCase));

        var matchingDate = dateRange == HistoryDateRangeFilter.AnyTime
            ? matchingApp
            : matchingApp.Where(entry =>
                HistoryDiaryPresentation.MatchesDateRange(entry, dateRange, localNow, localTimeZone));

        var trimmed = query.Trim();
        return trimmed.Length == 0
            ? matchingDate.ToArray()
            : matchingDate.Where(entry => HistoryDiaryPresentation.MatchesSearch(entry, trimmed)).ToArray();
    }

    /// <summary>Whether a history entry represents an EnviousMeet recording.</summary>
    public static bool IsMeeting(DictationHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.MeetingId is not null;
    }

    /// <summary>Whether a history entry was produced by Transcribe a File.</summary>
    public static bool IsFileTranscription(DictationHistoryEntry entry) =>
        HistoryEntryKinds.IsFileTranscription(entry);

    /// <summary>Reads a single history entry directly from the underlying store without reloading the catalog.</summary>
    public async Task<DictationHistoryEntry?> GetEntryAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty || !_admission.TryEnter(out var lease))
        {
            return null;
        }

        using (lease)
        {
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Closing);
                return await _history.GetAsync(id, stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lease.Closing.IsCancellationRequested || cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }
    }

    /// <summary>Removes one dictation without reloading the full catalog.</summary>
    public Task<HistoryMutationResult> DeleteEntryAsync(Guid id, CancellationToken cancellationToken = default) =>
        ApplyMutationOnlyAsync(token => _history.DeleteAsync(id, token), cancellationToken, () => EntriesDeleted?.Invoke([id]));

    /// <summary>Keeps a temporary recovery entry without reloading the full catalog.</summary>
    public Task<HistoryMutationResult> KeepEntryAsync(Guid id, CancellationToken cancellationToken = default) =>
        ApplyMutationOnlyAsync(token => _history.KeepAsync(id, token), cancellationToken);

    /// <summary>Removes every matching dictation ID without reloading the full catalog.</summary>
    public Task<HistoryMutationResult> DeleteEntriesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return ApplyMutationOnlyAsync(token => _history.DeleteManyAsync(ids, token), cancellationToken, () => EntriesDeleted?.Invoke(ids));
    }

    /// <summary>Removes every dictation without reloading the full catalog.</summary>
    public Task<HistoryMutationResult> ClearEntriesAsync(CancellationToken cancellationToken = default) =>
        ApplyMutationOnlyAsync(token => _history.ClearAsync(token), cancellationToken, () => EntriesDeleted?.Invoke(null));

    /// <summary>Re-polishes an existing history entry without reloading the entire catalog.</summary>
    public async Task<HistoryRepolishResult> RepolishEntryAsync(
        Guid id,
        bool copyToClipboard = false,
        CancellationToken cancellationToken = default)
    {
        if (!_admission.TryEnter(out var lease))
        {
            return HistoryRepolishResult.ClosingResult();
        }

        using (lease)
        {
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Closing);
                if (_repolishService is null)
                {
                    return HistoryRepolishResult.NoProvider();
                }

                var repolishResult = await _repolishService
                    .RepolishAsync(id, copyToClipboard, stop.Token)
                    .ConfigureAwait(false);
                if (repolishResult.Succeeded)
                {
                    _notifyHistoryChanged?.Invoke();
                    HistoryChanged?.Invoke();
                }

                return repolishResult;
            }
            catch (OperationCanceledException) when (lease.Closing.IsCancellationRequested)
            {
                return HistoryRepolishResult.ClosingResult();
            }
        }
    }

    private async Task<HistoryMutationResult> ApplyMutationOnlyAsync(
        Func<CancellationToken, Task<HistoryOperationResult>> command,
        CancellationToken cancellationToken,
        Action? applied = null)
    {
        if (!_admission.TryEnter(out var lease))
        {
            return HistoryMutationResult.ClosingResult;
        }

        using (lease)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Closing);
            try
            {
                var result = await command(stop.Token).ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    return HistoryMutationResult.Failed;
                }

                applied?.Invoke();
                _notifyHistoryChanged?.Invoke();
                HistoryChanged?.Invoke();
                return HistoryMutationResult.Applied;
            }
            catch (OperationCanceledException) when (lease.Closing.IsCancellationRequested)
            {
                return HistoryMutationResult.ClosingResult;
            }
        }
    }

    /// <summary>Removes one dictation. A refusal leaves the rows as they were.</summary>
    public Task<HistoryCommandResult> DeleteAsync(Guid id) => ApplyAsync(token => _history.DeleteAsync(id, token));

    /// <summary>Keeps a temporary recovery entry: its 24-hour expiry is removed.</summary>
    public Task<HistoryCommandResult> KeepAsync(Guid id) => ApplyAsync(token => _history.KeepAsync(id, token));

    /// <summary>Removes every matching dictation ID. The page has already confirmed.</summary>
    public Task<HistoryCommandResult> DeleteManyAsync(IReadOnlyCollection<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return ApplyAsync(token => _history.DeleteManyAsync(ids, token));
    }

    /// <summary>Removes every dictation. The page has already asked; this does not ask again.</summary>
    public Task<HistoryCommandResult> ClearAsync() => ApplyAsync(token => _history.ClearAsync(token));

    /// <summary>Re-polishes an existing history entry with the active polish provider.</summary>
    public async Task<HistoryRepolishCommandResult> RepolishAsync(
        Guid id,
        bool copyToClipboard = false,
        CancellationToken cancellationToken = default)
    {
        if (!_admission.TryEnter(out var lease))
        {
            return new HistoryRepolishCommandResult(HistoryRepolishResult.ClosingResult());
        }

        using (lease)
        {
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Closing);
                if (_repolishService is null)
                {
                    return new HistoryRepolishCommandResult(HistoryRepolishResult.NoProvider());
                }

                var repolishResult = await _repolishService
                    .RepolishAsync(id, copyToClipboard, stop.Token)
                    .ConfigureAwait(false);

                if (!repolishResult.Succeeded)
                {
                    return new HistoryRepolishCommandResult(repolishResult);
                }

                var reloadedView = await LoadInsideAsync(stop.Token).ConfigureAwait(false);
                _notifyHistoryChanged?.Invoke();
                HistoryChanged?.Invoke();

                return new HistoryRepolishCommandResult(repolishResult, reloadedView);
            }
            catch (OperationCanceledException) when (lease.Closing.IsCancellationRequested)
            {
                return new HistoryRepolishCommandResult(HistoryRepolishResult.ClosingResult());
            }
        }
    }

    /// <summary>Re-polishes an existing history entry with the active polish provider.</summary>
    public async Task<HistoryRepolishCommandResult> RepolishAsync(
        DictationHistoryEntry entry,
        bool copyToClipboard = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!_admission.TryEnter(out var lease))
        {
            return new HistoryRepolishCommandResult(HistoryRepolishResult.ClosingResult());
        }

        using (lease)
        {
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Closing);
                if (_repolishService is null)
                {
                    return new HistoryRepolishCommandResult(HistoryRepolishResult.NoProvider());
                }

                var repolishResult = await _repolishService
                    .RepolishAsync(entry, copyToClipboard, stop.Token)
                    .ConfigureAwait(false);

                if (!repolishResult.Succeeded)
                {
                    return new HistoryRepolishCommandResult(repolishResult);
                }

                var reloadedView = await LoadInsideAsync(stop.Token).ConfigureAwait(false);
                _notifyHistoryChanged?.Invoke();
                HistoryChanged?.Invoke();

                return new HistoryRepolishCommandResult(repolishResult, reloadedView);
            }
            catch (OperationCanceledException) when (lease.Closing.IsCancellationRequested)
            {
                return new HistoryRepolishCommandResult(HistoryRepolishResult.ClosingResult());
            }
        }
    }

    /// <summary>Removes the encrypted recovery copy. The page has already asked.</summary>
    /// <returns>True when the copy is gone; false when Windows left the file untouched, or the presentation is closing.</returns>
    public async Task<bool> DeleteRecoveryAsync()
    {
        if (!_admission.TryEnter(out var lease))
        {
            return false;
        }

        using (lease)
        {
            try
            {
                return await _recovery.ClearAsync(lease.Closing).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lease.Closing.IsCancellationRequested)
            {
                return false;
            }
        }
    }

    private async Task<HistoryCommandResult> ApplyAsync(Func<CancellationToken, Task<HistoryOperationResult>> command)
    {
        if (!_admission.TryEnter(out var lease))
        {
            return HistoryCommandResult.Refused;
        }

        using (lease)
        {
            try
            {
                var result = await command(lease.Closing).ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    return HistoryCommandResult.Untouched;
                }

                // RELOADED, NOT EDITED IN PLACE. The store applies retention and ordering of its own;
                // the page shows what the file holds now, which is the only answer that cannot drift
                // from it. Loaded under this command's lease, so the close cannot fall between them.
                return new HistoryCommandResult(true, await LoadInsideAsync(lease.Closing).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (lease.Closing.IsCancellationRequested)
            {
                return HistoryCommandResult.Refused;
            }
        }
    }
}
