using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Settings;
using EnviousWispr.Core.Speakers;

namespace EnviousWispr.Pipeline;

/// <summary>Why a dictation is being written to history, said once, instead of three booleans.</summary>
/// <param name="WasPolished">The text is the polished one rather than the deterministic one.</param>
/// <param name="WasDelivered">The text reached the app it was started in.</param>
/// <param name="ExpiresAt">When the entry ages out on its own, or null for the ordinary retention.</param>
/// <param name="Force">Write even when history is switched off - an Escape Recovery has nowhere else to go.</param>
public sealed record HistoryWriteIntent(
    bool WasPolished,
    bool WasDelivered,
    DateTimeOffset? ExpiresAt = null,
    bool Force = false,
    bool ArchiveAudio = true)
{
    /// <summary>The ordinary case: the words went where they were meant to go, or the clipboard caught them.</summary>
    public static HistoryWriteIntent Delivered(bool wasPolished, bool wasDelivered) => new(wasPolished, wasDelivered);

    /// <summary>Nothing was delivered; the text is held for the person to copy.</summary>
    public static HistoryWriteIntent Held(bool wasPolished) => new(wasPolished, WasDelivered: false);

    /// <summary>An Escape Recovery: kept for a day whether or not history is on, because the person asked for
    /// the words to be kept and this is the only place they can be. Audio is released rather than archived.
    /// </summary>
    public static HistoryWriteIntent EscapeRecovery(bool wasPolished, DateTimeOffset expiresAt) =>
        new(wasPolished, WasDelivered: false, expiresAt, Force: true, ArchiveAudio: false);

    /// <summary>A completed file transcription saved without duplicating the source audio file.</summary>
    public static HistoryWriteIntent FileTranscription(bool wasPolished = false) =>
        new(WasPolished: wasPolished, WasDelivered: true, ArchiveAudio: false);
}

/// <summary>The one-shot Undo an Escape Recovery offers on Home, held in memory for this run only.</summary>
/// <param name="SessionId">The take the recovery copy on Home belongs to; the offer stands only beside that copy.</param>
/// <param name="EntryId">The History entry the take was saved as. Undo reads the words from it again at the press.</param>
/// <param name="Target">
/// The window and field the take was aimed at, frozen when the key went down: Undo puts the words back there.
/// Never written to disk - a window handle means nothing to the next launch.
/// </param>
public sealed record EscapeRecoveryUndoOffer(
    DictationSessionId SessionId,
    Guid EntryId,
    TargetWindowId Target);

/// <summary>What the shell shows when persistence changes what the person should see.</summary>
public interface ISessionPersistenceEffects
{
    /// <summary>Held text is waiting: put it on the window's card, without bringing the window forward.</summary>
    /// <param name="undoOffered">The copy is an Escape Recovery whose one-shot Undo still stands.</param>
    void ShowPendingRecovery(RecoveryTextRecord record, bool undoOffered);

    /// <summary>The recovered text is gone; the screen should stop offering it.</summary>
    void ClearRecoveredText();

    void NotifyHistoryChanged();
}

/// <summary>
/// Owns what is written for a dictation beyond its delivery: the recovery copy that survives a crash,
/// the pending-recovery state the next press must respect, and the history entry.
/// </summary>
/// <remarks>
/// THE RECOVERY COPY IS WRITTEN BEFORE POLISH AND AGAIN AFTER, so a crash inside a slow provider costs
/// nobody their words. Whether it can be written at all is decided by the admission that let the
/// recording start: on a nearly full disk the record is held in memory, offered on screen, and the
/// log says why it was not saved. The in-memory pending state is the truth the next press checks; the
/// file is its backup.
///
/// HISTORY IS OPTIONAL AND ESCAPE RECOVERY IS NOT. A history switched off is honoured for every
/// ordinary dictation; an Escape Recovery is forced through with a day's expiry because the person
/// asked for those words to be kept and history is the only place they can go.
/// </remarks>
/// <summary>What the executor asks of the persistence owner: whether recovered text is waiting, whether a copy may be written, and to show what is pending.</summary>
public interface ISessionRecoveryState
{
    /// <summary>Recovered text from an earlier run is still waiting on Home.</summary>
    bool HasPendingRecovery { get; }

    /// <summary>Whether the app is quitting and keeping the live take for the next launch.</summary>
    bool IsExitPreservationActive => false;

    /// <summary>Whether a recovery copy may be written; false when the disk is too low, decided at admission.</summary>
    bool CanPersistRecovery { get; set; }

    /// <summary>Shows whatever recovery text is pending, if any.</summary>
    void ShowPendingRecovery();

    /// <summary>Clears whatever recovery text is pending, if any.</summary>
    Task ClearRecoveryTextAsync() => Task.CompletedTask;

    void BeginAudioSpoolCapture()
    {
    }

    Task CommitOrOpenAudioSpoolAsync(
        DictationSessionId sessionId,
        DictationPreferences? dictationPreferences,
        bool canPersistRecovery,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    Task CommitOrOpenAudioSpoolAsync(
        DictationSessionId sessionId,
        DictationPreferences? dictationPreferences,
        bool canPersistRecovery,
        DictationPolishIntent polishIntent,
        string? translationTargetLanguage,
        CancellationToken cancellationToken = default) =>
        CommitOrOpenAudioSpoolAsync(sessionId, dictationPreferences, canPersistRecovery, cancellationToken);

    /// <summary>Finishes the take's recording file. The task ends when the file is closed; a caller may go on without it.</summary>
    Task FlushAndFinalizeAudioSpoolAsync(
        DictationSessionId sessionId,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Waits a short while for the take's recording file to be finished; false when the disk has not answered.</summary>
    Task<bool> WaitForRecordingCopyAsync(DictationSessionId sessionId) => Task.FromResult(true);

    Task DiscardAudioSpoolAsync(DictationSessionId? sessionId = null) => Task.CompletedTask;

    /// <summary>Whether this take's recording is on disk, long enough for the next launch to read.</summary>
    bool HoldsRecordingOf(DictationSessionId sessionId) => false;
}

public sealed class SessionPersistence : ISessionRecoveryState
{
    private readonly IRecoveryTextStore _recovery;
    private readonly IHistoryStore _history;
    private readonly IAppLogger _logger;
    private readonly TimeProvider _clock;
    private readonly Func<HistoryPreferences> _historyPreferences;
    private readonly ISessionPersistenceEffects _effects;
    private readonly IDictationAudioArchive? _audioArchive;
    private readonly IRecoverySpoolStore? _recoverySpoolStore;
    private readonly IApplicationRunStateStore? _runStateStore;
    private readonly Func<Guid?>? _runIdAccessor;
    private readonly Func<Action<Action<ReadOnlyMemory<float>>?>?>? _attachCaptureSpoolSink;
    private readonly Func<DictationPreferences>? _dictationPreferences;
    private readonly object _spoolGate = new();
    private readonly List<Task> _pendingHistorySaves = [];
    /// <summary>Recording files still being finished, by take, and the removals queued behind them.</summary>
    private readonly Dictionary<Guid, Task> _copiesBeingFinished = [];
    private readonly List<Task> _queuedRemovals = [];
    /// <summary>How long anything waits for a recording file the disk has not finished, as the exit waits for History.</summary>
    private static readonly TimeSpan CopyPatience = TimeSpan.FromSeconds(5);
    private List<float[]>? _stagedAudioPackets;
    private IRecoverySpoolWriter? _activeSpoolWriter;
    private DictationSessionId? _activeSpoolSessionId;
    private DictationSessionId? _finalizedSpoolSessionId;
    private Guid? _notedSpoolSessionId;
    private bool _spoolBufferingActive;
    private volatile bool _exitPreservationMode;

    /// <param name="historyPreferences">Read at each write, so a switch flipped mid-session takes effect on the next entry.</param>
    public SessionPersistence(
        IRecoveryTextStore recovery,
        IHistoryStore history,
        IAppLogger logger,
        TimeProvider clock,
        Func<HistoryPreferences> historyPreferences,
        ISessionPersistenceEffects effects,
        IDictationAudioArchive? audioArchive = null,
        IRecoverySpoolStore? recoverySpoolStore = null,
        IApplicationRunStateStore? runStateStore = null,
        Func<Guid?>? runIdAccessor = null,
        Func<Action<Action<ReadOnlyMemory<float>>?>?>? attachCaptureSpoolSink = null,
        Func<DictationPreferences>? dictationPreferences = null)
    {
        ArgumentNullException.ThrowIfNull(recovery);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(historyPreferences);
        ArgumentNullException.ThrowIfNull(effects);
        _recovery = recovery;
        _history = history;
        _logger = logger;
        _clock = clock;
        _historyPreferences = historyPreferences;
        _effects = effects;
        _audioArchive = audioArchive;
        _recoverySpoolStore = recoverySpoolStore;
        _runStateStore = runStateStore;
        _runIdAccessor = runIdAccessor;
        _attachCaptureSpoolSink = attachCaptureSpoolSink;
        _dictationPreferences = dictationPreferences;
    }

    /// <summary>Recovered text is waiting on Home; the next press clears it before recording.</summary>
    public bool HasPendingRecovery { get; private set; }

    /// <summary>The record behind <see cref="HasPendingRecovery"/>, when one is in memory.</summary>
    public RecoveryTextRecord? PendingRecord { get; private set; }

    /// <summary>Whether the recording under way may write its recovery copy to disk; set by admission.</summary>
    public bool CanPersistRecovery { get; set; } = true;

    private EscapeRecoveryUndoOffer? _undoOffer;

    /// <summary>The Escape Recovery Undo that still stands beside the recovery copy on Home, or null.</summary>
    /// <remarks>
    /// ONLY BESIDE ITS OWN COPY. The offer names the take it belongs to and is answered only while the
    /// pending copy is that take's: a copy replaced, cleared or forgotten takes the offer with it, so
    /// Home can never show an Undo for words other than the ones it shows.
    /// </remarks>
    public EscapeRecoveryUndoOffer? UndoOffer
    {
        get
        {
            var offer = Volatile.Read(ref _undoOffer);
            return offer is not null && PendingRecord?.SessionId == offer.SessionId ? offer : null;
        }
    }

    /// <summary>Stands the one-shot Undo beside the take's recovery copy; refused when the copy on Home is another take's.</summary>
    public bool OfferUndo(EscapeRecoveryUndoOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        if (PendingRecord?.SessionId != offer.SessionId)
        {
            return false;
        }

        Volatile.Write(ref _undoOffer, offer);
        Volatile.Write(ref _offeredUndo, offer);
        return true;
    }

    private EscapeRecoveryUndoOffer? _offeredUndo;

    /// <summary>Puts a cancelled take's words on Home without writing them to disk; History already has them.</summary>
    public void HoldCancelledText(DictationSessionId sessionId, string text)
    {
        PendingRecord = new RecoveryTextRecord(sessionId, _clock.GetUtcNow(), text, HeldThisRun: true);
        HasPendingRecovery = true;
        Volatile.Write(ref _undoOffer, null);
    }

    /// <summary>The take whose recording the run record names now: the newest one that got a file.</summary>
    public DictationSessionId? NotedRecording
    {
        get
        {
            lock (_spoolGate)
            {
                return _notedSpoolSessionId is { } id ? new DictationSessionId(id) : null;
            }
        }
    }

    /// <summary>
    /// A cancelled dictation deleted from History leaves Home too; null means all of History was deleted,
    /// and then no recording file still being finished stays behind, except the take in hand's (#650). The copy of
    /// the last dictation held in memory goes when its entry does.
    /// </summary>
    public Task ForgetCancelledAsync(IReadOnlyCollection<Guid>? deletedEntries, DictationSessionId? takeInHand = null)
    {
        if (Volatile.Read(ref _lastDictation) is { } last &&
            (deletedEntries is null || deletedEntries.Contains(last.Entry.Id)))
        {
            // Only the copy that was matched: a take finishing at this moment keeps its own.
            Interlocked.CompareExchange(ref _lastDictation, null, last);
        }

        if (deletedEntries is null)
        {
            // A file still being finished cannot be deleted yet, so it goes as soon as it is closed (#663).
            Guid[] unfinished;
            lock (_spoolGate)
            {
                unfinished = [.. _copiesBeingFinished.Keys.Where(id => id != takeInHand?.Value)];
            }

            foreach (var id in unfinished)
            {
                RemoveWhenFinished(new DictationSessionId(id));
            }
        }

        return Volatile.Read(ref _offeredUndo) is { } offer &&
            PendingRecord?.SessionId == offer.SessionId &&
            (deletedEntries is null || deletedEntries.Contains(offer.EntryId))
                ? ClearRecoveryTextAsync()
                : Task.CompletedTask;
    }

    // The last dictation, held for Paste Last. EVERY live take replaces it, History on or off, so switching
    // History never brings an older one back. Never written from here; gone when the app closes.
    private LastSpoken? _lastDictation;

    // OUTSIDE HISTORY: said while History was off, so no saved entry stands for it.
    private sealed record LastSpoken(DictationHistoryEntry Entry, bool OutsideHistory);

    /// <summary>What "Paste last dictation" and "Copy last dictation" choose from, after every queued save.</summary>
    /// <param name="entryId">The entry the person was shown, when there is one: only it is read from History.</param>
    /// <remarks>
    /// WITH HISTORY ON the saved entries are the truth, with their edits and deletes, joined by a dictation said
    /// while it was off. WITH HISTORY OFF they are older than what was last said, so only the dictation held in
    /// memory counts (#653).
    /// </remarks>
    public async Task<IReadOnlyList<DictationHistoryEntry>> LoadReusableAsync(Guid? entryId, CancellationToken cancellationToken)
    {
        await WaitForPendingHistoryAsync(cancellationToken).ConfigureAwait(false);
        var preferences = _historyPreferences();
        var last = Volatile.Read(ref _lastDictation);
        if (!preferences.IsEnabled)
        {
            return last is null ? [] : [last.Entry];
        }

        // ONE ENTRY, NOT ALL OF HISTORY: History has no limit, and the menu waits for this.
        var now = _clock.GetUtcNow();
        var saved = await _history.FindAsync(
                preferences.RetentionDays,
                now,
                entryId,
                entry => entryId is not null || LastDictation.IsReusable(entry, now),
                cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<DictationHistoryEntry> found = saved is null ? [] : [saved];
        return last is { OutsideHistory: true } ? [.. found, last.Entry] : found;
    }

    /// <summary>Takes the Undo, once: a second caller, or one after the copy moved on, gets null.</summary>
    /// <remarks>
    /// ONE-SHOT BY AN ATOMIC EXCHANGE, as the macOS pill's is by its `acted` flag: a double click, or a
    /// click racing another, restores once. The second restore would land after the first has already
    /// moved the person's caret.
    /// </remarks>
    public EscapeRecoveryUndoOffer? TakeUndoOffer()
    {
        var offer = Interlocked.Exchange(ref _undoOffer, null);
        return offer is not null && PendingRecord?.SessionId == offer.SessionId ? offer : null;
    }

    /// <summary>What the store held when the app started.</summary>
    public void AdoptStartupRecovery(RecoveryTextLoadResult recovery)
    {
        ArgumentNullException.ThrowIfNull(recovery);
        HasPendingRecovery = recovery.Status == RecoveryTextLoadStatus.Found;
        PendingRecord = recovery.Record;
        Volatile.Write(ref _undoOffer, null);
    }

    /// <summary>The person dealt with the recovered text on screen; nothing is pending any more.</summary>
    public void ForgetPendingRecovery()
    {
        HasPendingRecovery = false;
        PendingRecord = null;
        Volatile.Write(ref _undoOffer, null);
    }

    public Task SaveRecoveryTextAsync(ProcessedText text, CancellationToken cancellationToken) =>
        TrySaveRecoveryTextAsync(text, cancellationToken);

    /// <summary>Attempts to save the pending recovery copy and returns whether durable disk persistence succeeded.</summary>
    /// <param name="fromEarlierRun">The words were rescued from a run that ended before them, not said in this one.</param>
    public async Task<bool> TrySaveRecoveryTextAsync(
        ProcessedText text,
        CancellationToken cancellationToken,
        bool fromEarlierRun = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrWhiteSpace(text.Text))
        {
            return false;
        }

        if (Volatile.Read(ref _undoOffer) is { } standing && standing.SessionId != text.SessionId)
        {
            Volatile.Write(ref _undoOffer, null);
        }

        var record = new RecoveryTextRecord(text.SessionId, _clock.GetUtcNow(), text.Text, HeldThisRun: !fromEarlierRun);
        PendingRecord = record;
        HasPendingRecovery = true;
        if (!CanPersistRecovery)
        {
            _logger.Write(new AppLogEntry(
                _clock.GetUtcNow(),
                AppEventCode.RecoveryTextUnavailable,
                AppFailureCategory.ResourcePressure,
                ErrorCode: AppErrorCode.LowDiskSpace));
            return false;
        }

        var saved = await _recovery.SaveAsync(record, cancellationToken).ConfigureAwait(false);
        _logger.Write(new AppLogEntry(
            _clock.GetUtcNow(),
            saved ? AppEventCode.RecoveryTextSaved : AppEventCode.RecoveryTextUnavailable,
            saved ? AppFailureCategory.None : AppFailureCategory.Recovery,
            ErrorCode: saved ? null : AppErrorCode.StorageUnavailable));
        return saved;
    }

    public async Task ClearRecoveryTextAsync()
    {
        if (!await _recovery.ClearAsync().ConfigureAwait(false))
        {
            // THE PENDING STATE STAYS. A clear that failed leaves the file where it was, and the next
            // launch will find it; saying the text is gone while the file says otherwise would offer
            // the person a recovery they cannot see and a file they cannot explain.
            _logger.Write(new AppLogEntry(
                _clock.GetUtcNow(),
                AppEventCode.RecoveryTextUnavailable,
                AppFailureCategory.Recovery,
                ErrorCode: AppErrorCode.StorageUnavailable));
            return;
        }

        PendingRecord = null;
        HasPendingRecovery = false;
        Volatile.Write(ref _undoOffer, null);
        _logger.Write(new AppLogEntry(_clock.GetUtcNow(), AppEventCode.RecoveryTextCleared));
        _effects.ClearRecoveredText();
    }

    /// <summary>Clears the recovery copy only while it is still <paramref name="sessionId"/>'s; true when it was cleared.</summary>
    /// <remarks>
    /// THE WORDS WENT BACK, SO HOME STOPS HOLDING THEM. Used after an Undo or a History paste of the same
    /// take landed or reached the clipboard: the copy on Home has done its job and the next recording
    /// may start. The History entry is not touched - its 24 hours run on, as macOS keeps a restored
    /// row pending. A copy that is by now another take's is left alone.
    /// </remarks>
    public async Task<bool> ClearRecoveryTextForAsync(DictationSessionId sessionId)
    {
        // The clear's log line belongs to the take whose copy it was.
        using var dictation = DictationScope.Begin(sessionId.Value);
        if (PendingRecord?.SessionId != sessionId)
        {
            return false;
        }

        await ClearRecoveryTextAsync().ConfigureAwait(false);
        return PendingRecord is null;
    }

    /// <summary>Offers the pending record on screen, if there is one.</summary>
    public void ShowPendingRecovery()
    {
        if (PendingRecord is { } record)
        {
            _effects.ShowPendingRecovery(record, UndoOffer is not null);
        }
    }

    /// <summary>Writes the entry, or nothing; the id of the entry the store accepted, or null.</summary>
    /// <remarks>
    /// THE ID IS RETURNED SO AN ESCAPE RECOVERY CAN OFFER UNDO ONLY FOR WORDS THAT ARE DURABLY SAVED.
    /// macOS never offers a restore for a take that was not written; null here means there is none.
    /// </remarks>
    public async Task<Guid?> SaveHistoryAsync(
        Transcript transcript,
        string text,
        HistoryWriteIntent intent,
        HistorySnippetMask snippetMask,
        string? originalText = null,
        string? languageCode = null,
        string? polishProviderId = null,
        string? polishModelId = null,
        CapturedAudio? audio = null,
        string? targetAppName = null,
        string? sourceFilePath = null,
        TranscriptTimingSidecar? timingSidecar = null,
        Action<AppErrorCode>? notSaved = null,
        bool microphoneRemoved = false,
        bool keepForPasteLast = false,
        string? spokenLanguageCode = null,
        SpeakerLabels? speakers = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(snippetMask);
        cancellationToken.ThrowIfCancellationRequested();
        var preferences = _historyPreferences();
        var entryId = Guid.NewGuid();
        if (keepForPasteLast && !string.IsNullOrWhiteSpace(text))
        {
            // Under the id the saved entry gets, so deleting it from History forgets this copy too.
            var spoken = new DictationHistoryEntry(
                entryId,
                _clock.GetUtcNow(),
                text,
                transcript.EngineId,
                intent.WasPolished,
                intent.WasDelivered,
                intent.ExpiresAt,
                LanguageCode: languageCode ?? DeliveryLanguagePolicy.For(transcript),
                SnippetMask: snippetMask,
                MicrophoneRemoved: microphoneRemoved);
            Volatile.Write(ref _lastDictation, new LastSpoken(spoken, OutsideHistory: !preferences.IsEnabled));
        }

        if ((!preferences.IsEnabled && !intent.Force) || string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        // TWO READS OF THE CLOCK, AS THE SHELL MADE THEM. The entry's own timestamp and the moment the
        // store prunes against are separate samples; collapsing them moves a retention decision that
        // lands exactly on an expiry boundary, and equivalence here means the same decisions.
        ArchivedDictationAudio? archivedAudio = null;
        if (audio is not null && intent.ArchiveAudio && _audioArchive is not null)
        {
            archivedAudio = await Task.Run(
                    () => _audioArchive.SaveForEntry(entryId, audio),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var entry = new DictationHistoryEntry(
            entryId,
            _clock.GetUtcNow(),
            text,
            transcript.EngineId,
            intent.WasPolished,
            intent.WasDelivered,
            intent.ExpiresAt,
            OriginalText: originalText ?? (intent.WasPolished ? null : text),
            LanguageCode: languageCode ?? DeliveryLanguagePolicy.For(transcript),
            PolishProviderId: polishProviderId,
            PolishModelId: polishModelId,
            AudioFileName: archivedAudio?.FileName,
            AudioDurationMs: archivedAudio?.DurationMs,
            TargetAppName: NormalizeOptionalMetadata(targetAppName, maxLength: 256),
            SourceFilePath: NormalizeOptionalMetadata(sourceFilePath, maxLength: 2048),
            SnippetMask: snippetMask,
            MicrophoneRemoved: microphoneRemoved,
            SpokenLanguageCode: spokenLanguageCode,
            Speakers: speakers);
        HistoryOperationResult result;
        try
        {
            result = timingSidecar is not null
                ? await _history.AddAsync(
                    entry,
                    preferences.RetentionDays,
                    _clock.GetUtcNow(),
                    timingSidecar,
                    cancellationToken).ConfigureAwait(false)
                : await _history.AddAsync(
                    entry,
                    preferences.RetentionDays,
                    _clock.GetUtcNow(),
                    cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _audioArchive?.DeleteFile(archivedAudio?.FileName);
            throw;
        }
        catch (Exception) when (notSaved is not null)
        {
            // A FAILURE THE STORE DOES NOT NAME is still a dictation History does not have (#627).
            notSaved(AppErrorCode.StorageUnavailable);
            throw;
        }
        if (!result.Succeeded)
        {
            _audioArchive?.DeleteFile(archivedAudio?.FileName);
            notSaved?.Invoke(result.Error?.Code ?? AppErrorCode.StorageUnavailable);
            return null;
        }

        if (archivedAudio is not null)
        {
            _audioArchive?.PruneRetention(archivedAudio.FileName);
        }

        _effects.NotifyHistoryChanged();
        return entry.Id;
    }

    /// <summary>Deletes a persisted History entry (e.g., if a background replay item was discarded mid-commit).</summary>
    public async Task DeleteHistoryEntryAsync(Guid entryId)
    {
        if (entryId == Guid.Empty)
        {
            return;
        }

        var deleted = await _history.DeleteAsync(entryId, CancellationToken.None).ConfigureAwait(false);
        if (deleted.Succeeded)
        {
            _effects.NotifyHistoryChanged();
        }
    }

    public bool IsExitPreservationActive => _exitPreservationMode;

    public void SetExitPreservationMode(bool preserving) =>
        _exitPreservationMode = preserving;

    /// <summary>
    /// Attaches a temporary staging sink to the active audio capture before <c>PressAsync</c>
    /// opens or drains warm pre-roll, ensuring zero initial packets are dropped before the encrypted spool opens.
    /// </summary>
    public void BeginAudioSpoolCapture()
    {
        if (_recoverySpoolStore is null)
        {
            return;
        }

        var attach = _attachCaptureSpoolSink?.Invoke();
        if (attach is null)
        {
            return;
        }

        lock (_spoolGate)
        {
            _stagedAudioPackets = [];
            _spoolBufferingActive = true;
        }

        attach(OnCapturedSpoolPacket);
    }

    /// <summary>
    /// Opens the per-session encrypted spool once capture starts and flushes any staged pre-roll/early packets into it.
    /// </summary>
    public Task CommitOrOpenAudioSpoolAsync(
        DictationSessionId sessionId,
        DictationPreferences? dictationPreferences,
        bool canPersistRecovery,
        CancellationToken cancellationToken = default) =>
        CommitOrOpenAudioSpoolAsync(
            sessionId,
            dictationPreferences,
            canPersistRecovery,
            DictationPolishIntent.Configured,
            translationTargetLanguage: null,
            cancellationToken);

    /// <summary>
    /// Opens the per-session encrypted spool once capture starts and flushes any staged pre-roll/early packets into it.
    /// </summary>
    public async Task CommitOrOpenAudioSpoolAsync(
        DictationSessionId sessionId,
        DictationPreferences? dictationPreferences,
        bool canPersistRecovery,
        DictationPolishIntent polishIntent,
        string? translationTargetLanguage,
        CancellationToken cancellationToken = default)
    {
        using var dictation = DictationScope.Begin(sessionId.Value);
        if (_recoverySpoolStore is null || !canPersistRecovery)
        {
            DetachAndClearStagingSink();
            await ForgetNotedSpoolAsync().ConfigureAwait(false);
            return;
        }

        var prefs = dictationPreferences ?? _dictationPreferences?.Invoke() ?? DictationPreferences.Default;
        var header = new RecoverySpoolHeader(
            sessionId,
            RecoverySpoolConstants.DefaultSampleRate,
            RecoverySpoolConstants.DefaultChannels,
            prefs.WhisperLanguage,
            string.Equals(prefs.WhisperLanguage, LanguageCatalog.AutomaticCode, StringComparison.OrdinalIgnoreCase),
            _clock.GetUtcNow(),
            PolishIntent: polishIntent,
            TranslationTargetLanguage: polishIntent == DictationPolishIntent.Translate ? translationTargetLanguage : null);

        var writer = await _recoverySpoolStore.OpenSessionAsync(
            header,
            canPersistRecovery,
            cancellationToken).ConfigureAwait(false);
        if (writer is null)
        {
            DetachAndClearStagingSink();
            await ForgetNotedSpoolAsync().ConfigureAwait(false);
            return;
        }

        lock (_spoolGate)
        {
            if (_stagedAudioPackets is { Count: > 0 } staged)
            {
                foreach (var packet in staged)
                {
                    writer.EnqueueSamples(packet);
                }
            }

            _stagedAudioPackets = null;
            _spoolBufferingActive = false;
            _activeSpoolWriter = writer;
            _activeSpoolSessionId = sessionId;
        }

        var attach = _attachCaptureSpoolSink?.Invoke();
        attach?.Invoke(OnCapturedSpoolPacket);

        await UpdateRunStateSpoolAsync(sessionId.Value, RecoverySpoolStatus.Recording, CancellationToken.None)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Detaches the live capture sink, hands the buffered packets to the writer, and finishes the recording
    /// file: the authenticated Finalizing frame, the run state's note, the close.
    /// </summary>
    /// <remarks>
    /// THE DICTATION DOES NOT WAIT FOR THIS (#663). The audio is in memory, so transcription runs beside it;
    /// the task returned is for the callers that must have the file on disk first. The file stays this take's
    /// until it is finished, and nothing removes it before then.
    /// </remarks>
    public Task FlushAndFinalizeAudioSpoolAsync(
        DictationSessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        using var dictation = DictationScope.Begin(sessionId.Value);
        _attachCaptureSpoolSink?.Invoke()?.Invoke(null);
        IRecoverySpoolWriter? writer;
        List<float[]>? staged;
        lock (_spoolGate)
        {
            _spoolBufferingActive = false;
            staged = _stagedAudioPackets;
            _stagedAudioPackets = null;
            writer = _activeSpoolWriter is not null && _activeSpoolSessionId == sessionId
                ? _activeSpoolWriter
                : null;
            if (writer is not null)
            {
                _activeSpoolWriter = null;
                _activeSpoolSessionId = null;
            }
        }

        if (writer is null)
        {
            return Task.CompletedTask;
        }

        var finishing = FinishRecordingCopyAsync(sessionId, writer, staged, cancellationToken);
        lock (_spoolGate)
        {
            _copiesBeingFinished[sessionId.Value] = finishing;
        }

        _ = finishing.ContinueWith(
            _ =>
            {
                lock (_spoolGate)
                {
                    _copiesBeingFinished.Remove(sessionId.Value);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return finishing;
    }

    /// <remarks>Ends without a fault whether or not the disk took the file: nothing may be waiting to catch one.</remarks>
    private async Task FinishRecordingCopyAsync(
        DictationSessionId sessionId,
        IRecoverySpoolWriter writer,
        List<float[]>? staged,
        CancellationToken cancellationToken)
    {
        using var dictation = DictationScope.Begin(sessionId.Value);
        try
        {
            await using (writer.ConfigureAwait(false))
            {
                foreach (var packet in staged ?? [])
                {
                    writer.EnqueueSamples(packet);
                }

                await writer.MarkFinalizingAsync(cancellationToken).ConfigureAwait(false);
                // A LATE FINISH SPEAKS ONLY FOR ITS OWN TAKE: a newer recording may have taken the note since.
                bool stillNoted;
                lock (_spoolGate)
                {
                    stillNoted = _notedSpoolSessionId == sessionId.Value;
                    // Startup replay deletes anything shorter than this unread, so no line may promise it.
                    if (stillNoted && writer.SamplesWritten >= RecoverySpoolConstants.MinimumSpokenSamples)
                    {
                        _finalizedSpoolSessionId = sessionId;
                    }
                }

                if (stillNoted)
                {
                    await UpdateRunStateSpoolAsync(sessionId.Value, RecoverySpoolStatus.Finalizing, CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or OperationCanceledException))
        {
            _logger.Write(new AppLogEntry(
                _clock.GetUtcNow(),
                AppEventCode.RecoveryTextUnavailable,
                AppFailureCategory.Recovery,
                ErrorCode: AppErrorCode.StorageUnavailable));
        }
    }

    public async Task<bool> WaitForRecordingCopyAsync(DictationSessionId sessionId)
    {
        using var dictation = DictationScope.Begin(sessionId.Value);
        Task? finishing;
        lock (_spoolGate)
        {
            _copiesBeingFinished.TryGetValue(sessionId.Value, out finishing);
        }

        if (finishing is null)
        {
            return true;
        }

        try
        {
            await finishing.WaitAsync(CopyPatience, _clock).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Removes the take's file once it is finished, without anybody waiting; the exit drains these.</summary>
    private void RemoveWhenFinished(DictationSessionId sessionId)
    {
        Task finishing;
        lock (_spoolGate)
        {
            finishing = _copiesBeingFinished.GetValueOrDefault(sessionId.Value) ?? Task.CompletedTask;
        }

        var removal = RemoveAsync();
        lock (_spoolGate)
        {
            _queuedRemovals.RemoveAll(static task => task.IsCompleted);
            _queuedRemovals.Add(removal);
        }

        async Task RemoveAsync()
        {
            await finishing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            try
            {
                await DeleteCompletedSpoolFileAsync(sessionId).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
            {
                using var dictation = DictationScope.Begin(sessionId.Value);
                _logger.Write(new AppLogEntry(
                    _clock.GetUtcNow(),
                    AppEventCode.RecoveryTextUnavailable,
                    AppFailureCategory.Recovery,
                    ErrorCode: AppErrorCode.StorageUnavailable));
            }
        }
    }

    public bool HoldsRecordingOf(DictationSessionId sessionId)
    {
        lock (_spoolGate)
        {
            return _finalizedSpoolSessionId == sessionId;
        }
    }

    private void ForgetRecordingOf(DictationSessionId sessionId)
    {
        lock (_spoolGate)
        {
            if (_finalizedSpoolSessionId == sessionId)
            {
                _finalizedSpoolSessionId = null;
            }
        }
    }

    /// <summary>Deletes any active or finalized spool immediately when a take is cancelled or discarded.</summary>
    public async Task DiscardAudioSpoolAsync(DictationSessionId? sessionId = null)
    {
        _attachCaptureSpoolSink?.Invoke()?.Invoke(null);
        IRecoverySpoolWriter? writer;
        DictationSessionId? ownedSession;
        lock (_spoolGate)
        {
            _spoolBufferingActive = false;
            _stagedAudioPackets = null;
            writer = _activeSpoolWriter;
            ownedSession = _activeSpoolSessionId ?? sessionId;
            _activeSpoolWriter = null;
            _activeSpoolSessionId = null;
        }

        if (writer is not null)
        {
            try
            {
                await writer.DiscardAndDeleteAsync().ConfigureAwait(false);
            }
            finally
            {
                await writer.DisposeAsync().ConfigureAwait(false);
            }
        }

        if (_recoverySpoolStore is not null && ownedSession is { } id && id.Value != Guid.Empty)
        {
            if (!await WaitForRecordingCopyAsync(id).ConfigureAwait(false))
            {
                RemoveWhenFinished(id);
                return;
            }

            ForgetRecordingOf(id);
            await _recoverySpoolStore.DeleteSessionAsync(id).ConfigureAwait(false);
        }

        await UpdateRunStateSpoolAsync(null, null, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Deletes the session spool once History persistence settles (or History is disabled).</summary>
    public async Task DeleteAudioSpoolAfterPersistenceAsync(DictationSessionId sessionId, Guid? savedHistoryEntryId)
    {
        using var dictation = DictationScope.Begin(sessionId.Value);
        if (savedHistoryEntryId is null && _historyPreferences().IsEnabled)
        {
            // Keep encrypted spool if History is enabled but save failed.
            return;
        }

        await DeleteCompletedSpoolFileAsync(sessionId).ConfigureAwait(false);
    }

    /// <summary>Removes one take's finished recording file and no other's: a cancelled take with nothing to keep.</summary>
    public Task DeleteFinishedSpoolAsync(DictationSessionId sessionId) => DeleteCompletedSpoolFileAsync(sessionId);

    /// <summary>
    /// Starts post-delivery History persistence off the critical path while keeping the operation tracked
    /// for <see cref="WaitForPendingHistoryAsync"/> (PasteLast consistency), shutdown drain, and post-save spool deletion.
    /// </summary>
    public void QueueHistorySaveAndSpoolCleanup(
        DictationSessionId sessionId,
        Func<Task<Guid?>> saveHistoryOperation,
        bool deleteSpoolWhenHistoryDisabled = true)
    {
        ArgumentNullException.ThrowIfNull(saveHistoryOperation);
        var tracked = RunQueuedHistorySaveAsync(sessionId, saveHistoryOperation, deleteSpoolWhenHistoryDisabled);
        if (!tracked.IsCompleted)
        {
            lock (_pendingHistorySaves)
            {
                _pendingHistorySaves.Add(tracked);
            }

            _ = tracked.ContinueWith(
                static (completed, state) =>
                {
                    var list = (List<Task>)state!;
                    lock (list)
                    {
                        list.Remove(completed);
                    }
                },
                _pendingHistorySaves,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    /// <summary>Waits until every in-flight queued History save has settled (e.g., before Paste Last).</summary>
    public async Task WaitForPendingHistoryAsync(CancellationToken cancellationToken = default)
    {
        Task[] snapshot;
        lock (_pendingHistorySaves)
        {
            if (_pendingHistorySaves.Count == 0)
            {
                return;
            }

            snapshot = [.. _pendingHistorySaves];
        }

        await Task.WhenAll(snapshot).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Drains the queued History saves and the unfinished recording files within the bounded exit budget.</summary>
    public async Task<bool> DrainPendingHistoryAsync(TimeSpan timeout)
    {
        var started = _clock.GetTimestamp();
        while (true)
        {
            // Read again after each wait: a save that ends can queue a removal behind it. THE SAVES ARE READ
            // FIRST and each list drops what is finished as it is read: a save queues its removal before it
            // ends, so a save seen finished has its removal in the second read.
            Task[] waiting;
            lock (_pendingHistorySaves)
            {
                waiting = [.. _pendingHistorySaves.Where(static task => !task.IsCompleted)];
            }

            lock (_spoolGate)
            {
                waiting = [.. waiting, .. _copiesBeingFinished.Values.Concat(_queuedRemovals).Where(static task => !task.IsCompleted)];
            }

            if (waiting.Length == 0)
            {
                return true;
            }

            var left = timeout - _clock.GetElapsedTime(started);
            try
            {
                await Task.WhenAll(waiting)
                    .WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, _clock)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return false;
            }
        }
    }

    /// <summary>The exit's step: the same bounded drain, and a recording file still unwritten is not a clean exit.</summary>
    public async Task DrainForExitAsync(TimeSpan timeout)
    {
        await DrainPendingHistoryAsync(timeout).ConfigureAwait(false);
        lock (_spoolGate)
        {
            if (_copiesBeingFinished.Values.Concat(_queuedRemovals).Any(static task => !task.IsCompleted))
            {
                throw new TimeoutException("A recording file is still being written.");
            }
        }
    }

    private async Task RunQueuedHistorySaveAsync(
        DictationSessionId sessionId,
        Func<Task<Guid?>> saveHistoryOperation,
        bool deleteSpoolWhenHistoryDisabled)
    {
        using var dictation = DictationScope.Begin(sessionId.Value);
        try
        {
            var entryId = await saveHistoryOperation().ConfigureAwait(false);
            if (entryId is not null || (deleteSpoolWhenHistoryDisabled && !_historyPreferences().IsEnabled))
            {
                // NOT AWAITED: Paste Last waits on this task for the words, never for the file (#663).
                RemoveWhenFinished(sessionId);
            }
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            _logger.Write(new AppLogEntry(
                _clock.GetUtcNow(),
                AppEventCode.RecoveryTextUnavailable,
                AppFailureCategory.Recovery,
                ErrorCode: AppErrorCode.StorageUnavailable));
        }
    }

    private async Task DeleteCompletedSpoolFileAsync(DictationSessionId sessionId)
    {
        using var dictation = DictationScope.Begin(sessionId.Value);
        if (_recoverySpoolStore is not null && sessionId.Value != Guid.Empty)
        {
            if (!await WaitForRecordingCopyAsync(sessionId).ConfigureAwait(false))
            {
                RemoveWhenFinished(sessionId);
                return;
            }

            ForgetRecordingOf(sessionId);
            await _recoverySpoolStore.DeleteSessionAsync(sessionId).ConfigureAwait(false);
        }

        // THE NOTE MAY BE A NEWER TAKE'S BY NOW: this runs when the History write settles, which can be after
        // the next recording has started. The next start reads it to tell whether that take's words are
        // still on disk (#622), so only the take that wrote it clears it.
        lock (_spoolGate)
        {
            if (_notedSpoolSessionId is { } noted && noted != sessionId.Value)
            {
                return;
            }
        }

        await UpdateRunStateSpoolAsync(null, null, CancellationToken.None).ConfigureAwait(false);
    }

    private void OnCapturedSpoolPacket(ReadOnlyMemory<float> samples)
    {
        if (samples.IsEmpty)
        {
            return;
        }

        lock (_spoolGate)
        {
            if (_activeSpoolWriter is { } writer)
            {
                writer.EnqueueSamples(samples);
                return;
            }

            if (_spoolBufferingActive)
            {
                _stagedAudioPackets ??= [];
                _stagedAudioPackets.Add(samples.Span.ToArray());
            }
        }
    }

    private void DetachAndClearStagingSink()
    {
        _attachCaptureSpoolSink?.Invoke()?.Invoke(null);
        lock (_spoolGate)
        {
            _spoolBufferingActive = false;
            _stagedAudioPackets = null;
        }
    }

    private static string? NormalizeOptionalMetadata(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    /// <summary>A take that gets no recording must not be answered for by an earlier take's (#622).</summary>
    private Task ForgetNotedSpoolAsync()
    {
        lock (_spoolGate)
        {
            if (_notedSpoolSessionId is null)
            {
                return Task.CompletedTask;
            }
        }

        return UpdateRunStateSpoolAsync(null, null, CancellationToken.None);
    }

    private async Task UpdateRunStateSpoolAsync(
        Guid? spoolSessionId,
        RecoverySpoolStatus? status,
        CancellationToken cancellationToken)
    {
        lock (_spoolGate)
        {
            _notedSpoolSessionId = spoolSessionId;
        }

        if (_runStateStore is null || _runIdAccessor is null || _runIdAccessor() is not { } runId || runId == Guid.Empty)
        {
            return;
        }

        try
        {
            await _runStateStore.SetActiveRecoverySpoolAsync(
                    runId,
                    spoolSessionId,
                    status,
                    _clock.GetUtcNow(),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
        }
    }
}
