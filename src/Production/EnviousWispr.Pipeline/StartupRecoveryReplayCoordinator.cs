using System.Collections.Concurrent;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Pipeline;

public sealed record RecoveryReplayStatusCallbacks(
    Action ShowRecovering,
    Action<int> ShowRecovered,
    Action ShowDiscarded,
    Action ShowReady,
    Action ShowRecoveredOnCard,
    Action ShowKept)
{
    public static RecoveryReplayStatusCallbacks FromStatusSink(Action<DictationStatus> sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        return new(
            ShowRecovering: () => sink(DictationStatus.Recovering()),
            ShowRecovered: count => sink(DictationStatus.Success(
                count == 1
                    ? Loc.T("Recovered last recording to History")
                    : Loc.Format("Recovered {0} recordings to History", count))),
            ShowDiscarded: () => sink(DictationStatus.Quiet(Loc.T("Last recording recovery discarded"))),
            ShowReady: () => sink(DictationStatus.Quiet(Loc.T("Ready"))),
            ShowRecoveredOnCard: () => sink(DictationStatus.Success(
                Loc.T("Recovered your last recording. Copy it on the History page.")) with { DwellSeconds = 6.0 }),
            ShowKept: () => sink(DictationStatus.Advisory(
                Loc.T("Could not recover your last recording. It is kept and tried again after an update or with another speech model."))));
    }
}

/// <summary>
/// Replays orphaned DPAPI-encrypted recovery spools sequentially on startup through ASR,
/// <see cref="TranscriptFinalizer"/>, and <see cref="SessionPersistence"/> without auto-pasting,
/// yielding cleanly whenever a live dictation begins or the user clicks Discard.
/// </summary>
public sealed class StartupRecoveryReplayCoordinator : IDisposable
{
    private readonly IRecoverySpoolStore _spoolStore;
    private readonly Func<ITranscriptionEngine?> _engineAccessor;
    private readonly TranscriptFinalizer _finalizer;
    private readonly SessionPersistence _persistence;
    private readonly Func<FinalizationOptions> _optionsAccessor;
    private readonly Func<HistoryPreferences> _historyPreferencesAccessor;
    private readonly Func<DictationPreferences> _dictationPreferencesAccessor;
    private readonly IAppLogger _logger;
    private readonly TimeProvider _clock;
    private readonly RecoveryReplayStatusCallbacks _statusCallbacks;
    private readonly Func<bool> _isLeaving;
    private readonly int _minimumSpokenSamples;
    private readonly Action<DictationPreferences?>? _applyLanguageSnapshot;
    private readonly Func<bool> _isBusy;
    private readonly Func<string> _speechSetup;
    // Words that are only on the Home card, so a new press that clears it loses nothing. Ref: #650.
    private readonly ConcurrentDictionary<DictationSessionId, ProcessedText> _onCard = new();
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly SemaphoreSlim _discardDeleteGate = new(1, 1);

    private string? _activeSpoolPath;
    private CancellationTokenSource? _activeItemCts;
    private string? _discardedPath;
    private string? _callerDeletedDiscardedPath;
    private string? _replayDeletedDiscardedPath;
    private bool _replayDeleteResult;
    private int _yieldRequested;
    private volatile bool _isRunning;
    private volatile bool _waiting;
    private bool _owesKeptNotice;
    private bool _loggedRecoveredRun;
    private int _heldOff;
    private Task? _activeReplayTask;

    public StartupRecoveryReplayCoordinator(
        IRecoverySpoolStore spoolStore,
        Func<ITranscriptionEngine?> engineAccessor,
        TranscriptFinalizer finalizer,
        SessionPersistence persistence,
        Func<FinalizationOptions> optionsAccessor,
        Func<HistoryPreferences> historyPreferencesAccessor,
        Func<DictationPreferences> dictationPreferencesAccessor,
        IAppLogger logger,
        TimeProvider clock,
        RecoveryReplayStatusCallbacks statusCallbacks,
        Func<bool> isLeaving,
        int minimumSpokenSamples = RecoverySpoolConstants.MinimumSpokenSamples,
        Action<DictationPreferences?>? applyLanguageSnapshot = null,
        Func<bool>? isBusy = null,
        Func<string>? speechSetup = null)
    {
        ArgumentNullException.ThrowIfNull(spoolStore);
        ArgumentNullException.ThrowIfNull(engineAccessor);
        ArgumentNullException.ThrowIfNull(finalizer);
        ArgumentNullException.ThrowIfNull(persistence);
        ArgumentNullException.ThrowIfNull(optionsAccessor);
        ArgumentNullException.ThrowIfNull(historyPreferencesAccessor);
        ArgumentNullException.ThrowIfNull(dictationPreferencesAccessor);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(statusCallbacks);
        ArgumentNullException.ThrowIfNull(isLeaving);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minimumSpokenSamples);

        _spoolStore = spoolStore;
        _engineAccessor = engineAccessor;
        _finalizer = finalizer;
        _persistence = persistence;
        _optionsAccessor = optionsAccessor;
        _historyPreferencesAccessor = historyPreferencesAccessor;
        _dictationPreferencesAccessor = dictationPreferencesAccessor;
        _logger = logger;
        _clock = clock;
        _statusCallbacks = statusCallbacks;
        _isLeaving = isLeaving;
        _minimumSpokenSamples = minimumSpokenSamples;
        _applyLanguageSnapshot = applyLanguageSnapshot;
        _isBusy = isBusy ?? (static () => false);
        _speechSetup = speechSetup ?? (static () => string.Empty);
    }

    public bool IsRunning => _isRunning;

    /// <summary>A pass stopped for something that will pass: run it again when the app is quiet. Ref: #650.</summary>
    public bool IsWaiting => _waiting;

    public bool IsYielded => Volatile.Read(ref _yieldRequested) != 0;

    public void Dispose()
    {
        _runGate.Dispose();
        _discardDeleteGate.Dispose();
    }

    /// <summary>
    /// Checks for orphaned spools and replays qualifying ones sequentially.
    /// Zero-cost no-op when no orphan spools exist on disk.
    /// </summary>
    public async Task<RecoverySpoolReplaySummary> ReplayPendingSpoolsAsync(CancellationToken cancellationToken = default)
    {
        var initialOrphans = _spoolStore.ListOrphanSpools();
        if (initialOrphans.Count == 0 || _isLeaving() || cancellationToken.IsCancellationRequested)
        {
            return new RecoverySpoolReplaySummary(
                initialOrphans.Count,
                ReplayedCount: 0,
                SavedCount: 0,
                DiscardedCount: 0,
                FailedCount: 0,
                YieldedToLiveDictation: false);
        }

        await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var task = ExecuteReplayBatchAsync(cancellationToken);
        Volatile.Write(ref _activeReplayTask, task);
        try
        {
            return await task.ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _activeReplayTask, null);
            _runGate.Release();
        }
    }

    /// <summary>
    /// Signals a yield flag for callers that check synchronously on hotkey press without awaiting,
    /// cancelling any active recovery ASR item while leaving its encrypted spool intact on disk.
    /// </summary>
    public void RequestYieldBetweenItems()
    {
        Interlocked.Exchange(ref _yieldRequested, 1);
        CancelActiveItem();
    }

    /// <summary>
    /// Discards the recording being replayed, which is the one the pill names. With none, nothing is
    /// deleted: an older recording that is waiting is never taken in its place. Ref: #650.
    /// </summary>
    public async Task<bool> DiscardActiveAsync()
    {
        var initialActive = Volatile.Read(ref _activeSpoolPath);
        bool deleted;
        await _discardDeleteGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var path = Volatile.Read(ref _activeSpoolPath);
            if (!string.IsNullOrWhiteSpace(initialActive)
                && !string.Equals(path, initialActive, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            Volatile.Write(ref _discardedPath, path);
            CancelActiveItem();

            if (string.Equals(_replayDeletedDiscardedPath, path, StringComparison.OrdinalIgnoreCase))
            {
                _replayDeletedDiscardedPath = null;
                deleted = _replayDeleteResult;
            }
            else
            {
                deleted = await _spoolStore.DeleteFileAsync(path).ConfigureAwait(false);
                if (deleted)
                {
                    _callerDeletedDiscardedPath = path;
                }
            }
        }
        finally
        {
            _discardDeleteGate.Release();
        }

        if (!deleted)
        {
            return false;
        }

        _logger.Write(new AppLogEntry(_clock.GetUtcNow(), AppEventCode.RecoveryTextCleared));
        if (!_isLeaving())
        {
            _statusCallbacks.ShowDiscarded();
        }

        return true;
    }

    /// <summary>Stops the pass, the recording in hand included, and holds the rescue off while <paramref name="clear"/> runs.</summary>
    /// <remarks>So nothing is rescued into a History that is being emptied, and no words stay cached. Ref: #650.</remarks>
    public async Task WhileStoppedAsync(Func<Task> clear)
    {
        ArgumentNullException.ThrowIfNull(clear);
        Interlocked.Increment(ref _heldOff);
        try
        {
            await DiscardActiveAsync().ConfigureAwait(false);
            await _runGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await clear().ConfigureAwait(false);
                _onCard.Clear();
            }
            finally
            {
                _runGate.Release();
            }
        }
        finally
        {
            Interlocked.Decrement(ref _heldOff);
        }
    }

    /// <summary>The person has dealt with the words of this take, so they are not kept in memory either.</summary>
    public void Forget(DictationSessionId sessionId) => _onCard.TryRemove(sessionId, out _);

    private void NoteFailed(string path, string setup) =>
        _owesKeptNotice |= _spoolStore.NoteFailedReplay(path, setup) == RecoverySpoolConstants.MaximumFailedReplays;

    private async Task<RecoverySpoolReplaySummary> ExecuteReplayBatchAsync(CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _yieldRequested, 0);
        _waiting = false;
        Volatile.Write(ref _discardedPath, null);
        var orphans = _spoolStore.ListOrphanSpools();
        if (orphans.Count == 0)
        {
            return new RecoverySpoolReplaySummary(0, 0, 0, 0, 0, false);
        }

        _isRunning = true;
        var replayed = 0;
        var saved = 0;
        var discarded = 0;
        var failed = 0;
        var yielded = false;
        var showedRecoveringPill = false;
        var putOnCard = false;
        var setup = _speechSetup();

        try
        {
            if (!_loggedRecoveredRun)
            {
                _loggedRecoveredRun = true;
                _logger.Write(new AppLogEntry(_clock.GetUtcNow(), AppEventCode.ApplicationRunRecovered));
            }

            foreach (var orphan in orphans)
            {
                if (_isLeaving() || cancellationToken.IsCancellationRequested || IsYielded || Volatile.Read(ref _heldOff) > 0)
                {
                    yielded = IsYielded;
                    _waiting = yielded;
                    break;
                }

                if (string.Equals(Volatile.Read(ref _discardedPath), orphan.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    discarded++;
                    continue;
                }

                // NOTHING IS READ OR DRAWN WHILE SOMETHING IS BEING DICTATED: the app asks again after it. Ref: #650.
                // With History off the card is the only place for the words, and it holds one.
                var historyOn = _historyPreferencesAccessor().IsEnabled;
                if (_isBusy() || (!historyOn && _persistence.HasPendingRecovery))
                {
                    _waiting = true;
                    break;
                }

                if (!historyOn && _onCard.TryGetValue(orphan.SessionId, out var held))
                {
                    if (await _persistence.TrySaveRecoveryTextAsync(held, CancellationToken.None, fromEarlierRun: true).ConfigureAwait(false))
                    {
                        _persistence.ShowPendingRecovery();
                    }

                    _waiting = true;
                    break;
                }

                if (_spoolStore.FailedReplays(orphan.FilePath, setup) >= RecoverySpoolConstants.MaximumFailedReplays)
                {
                    continue;
                }

                await _discardDeleteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    // Asked again under the gate Discard takes: either it sees this take, or this sees it asking.
                    if (Volatile.Read(ref _heldOff) > 0)
                    {
                        break;
                    }

                    Volatile.Write(ref _activeSpoolPath, orphan.FilePath);
                    Volatile.Write(ref _discardedPath, null);
                    _callerDeletedDiscardedPath = null;
                    _replayDeletedDiscardedPath = null;
                    _replayDeleteResult = false;
                }
                finally
                {
                    _discardDeleteGate.Release();
                }

                using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Volatile.Write(ref _activeItemCts, itemCts);
                var saving = false;

                try
                {
                    var read = await _spoolStore.ReadAsync(orphan.FilePath, itemCts.Token).ConfigureAwait(false);
                    if (WasDiscarded(orphan.FilePath))
                    {
                        await DeleteDiscardedSpoolFromReplayAsync(orphan.FilePath).ConfigureAwait(false);
                        discarded++;
                        continue;
                    }

                    if (!read.Succeeded || read.Header is null)
                    {
                        // UNREADABLE TODAY IS NOT GONE: it is counted and kept, never deleted. Ref: #650.
                        NoteFailed(orphan.FilePath, setup);
                        failed++;
                        continue;
                    }

                    if (read.Samples.Length < _minimumSpokenSamples)
                    {
                        await _spoolStore.DeleteFileAsync(orphan.FilePath).ConfigureAwait(false);
                        continue;
                    }

                    var engine = _engineAccessor();
                    if (engine is null)
                    {
                        // Engine is not ready/installed yet; keep encrypted spool untouched on disk.
                        _waiting = true;
                        break;
                    }

                    // Reading can take seconds: a recording may have started meanwhile.
                    if (_isBusy())
                    {
                        _waiting = true;
                        break;
                    }

                    showedRecoveringPill = true;
                    _statusCallbacks.ShowRecovering();

                    var languagePrefs = _dictationPreferencesAccessor() with
                    {
                        WhisperLanguage = string.IsNullOrWhiteSpace(read.Header.LanguageCode)
                            ? LanguageCatalog.AutomaticCode
                            : read.Header.LanguageCode,
                    };
                    var audio = new CapturedAudio(
                        read.Header.SessionId,
                        read.Samples,
                        read.Header.SampleRate,
                        read.Header.Channels);

                    using var scope = DictationScope.Begin(read.Header.SessionId.Value);
                    Transcript transcript;
                    _applyLanguageSnapshot?.Invoke(languagePrefs);
                    try
                    {
                        transcript = await engine.TranscribeAsync(audio, itemCts.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        _applyLanguageSnapshot?.Invoke(null);
                    }
                    if (WasDiscarded(orphan.FilePath))
                    {
                        await DeleteDiscardedSpoolFromReplayAsync(orphan.FilePath).ConfigureAwait(false);
                        discarded++;
                        continue;
                    }

                    var opts = _optionsAccessor();
                    var replayPolishIntent = read.Header.PolishIntent;
                    var replayTranslationTarget =
                        replayPolishIntent == DictationPolishIntent.Translate &&
                        TranslationTargetCatalog.TryResolve(read.Header.TranslationTargetLanguage, out var resolvedTarget)
                            ? resolvedTarget
                            : null;
                    var finalized = await _finalizer.FinalizeAsync(
                        transcript,
                        opts.CustomWords,
                        opts.TextOptions,
                        opts.Snippets,
                        opts.Polish,
                        targetAppName: null,
                        opts.EnabledVocabularyPackIds,
                        opts.VocabularyPackOverrides,
                        persistRecoveryText: false,
                        polishIntent: replayPolishIntent,
                        translationTarget: replayTranslationTarget,
                        cancellationToken: itemCts.Token).ConfigureAwait(false);
                    if (WasDiscarded(orphan.FilePath))
                    {
                        await DeleteDiscardedSpoolFromReplayAsync(orphan.FilePath).ConfigureAwait(false);
                        discarded++;
                        continue;
                    }

                    replayed++;
                    if (string.IsNullOrWhiteSpace(finalized.Processed.Output.Text))
                    {
                        await _spoolStore.DeleteFileAsync(orphan.FilePath).ConfigureAwait(false);
                        continue;
                    }

                    if (WasDiscarded(orphan.FilePath))
                    {
                        await DeleteDiscardedSpoolFromReplayAsync(orphan.FilePath).ConfigureAwait(false);
                        discarded++;
                        continue;
                    }

                    var historyEnabled = _historyPreferencesAccessor().IsEnabled;
                    if (!historyEnabled && _persistence.HasPendingRecovery)
                    {
                        // Preserve any existing pending Home recovery copy without deleting the encrypted spool.
                        _waiting = true;
                        break;
                    }

                    // NEVER auto-paste recovered startup spools: store in History (or empty Home recovery if History is off).
                    var language = finalized.TranslatedLanguageCode ??
                        DeliveryLanguagePolicy.For(transcript) ??
                        read.Header.LanguageCode;
                    saving = true;
                    var savedEntryId = await _persistence.SaveHistoryAsync(
                        transcript,
                        finalized.Processed.Output.Text,
                        HistoryWriteIntent.Held(finalized.WasPolished),
                        finalized.SnippetMask,
                        originalText: finalized.Processed.DeterministicText,
                        languageCode: language,
                        spokenLanguageCode: DeliveryLanguagePolicy.SpokenLanguageIfTranslated(finalized, transcript),
                        polishProviderId: finalized.WasPolished ? opts.Polish?.Provider.ProviderId : null,
                        polishModelId: finalized.WasPolished ? opts.Polish?.ModelId : null,
                        audio: audio,
                        cancellationToken: itemCts.Token).ConfigureAwait(false);

                    if (WasDiscarded(orphan.FilePath))
                    {
                        if (savedEntryId is { } committedId)
                        {
                            await _persistence.DeleteHistoryEntryAsync(committedId).ConfigureAwait(false);
                        }

                        await DeleteDiscardedSpoolFromReplayAsync(orphan.FilePath).ConfigureAwait(false);
                        discarded++;
                        continue;
                    }

                    var persisted = savedEntryId is not null;
                    if (!persisted && !_historyPreferencesAccessor().IsEnabled && !_persistence.HasPendingRecovery)
                    {
                        if (await _persistence.TrySaveRecoveryTextAsync(finalized.Processed.Output, CancellationToken.None, fromEarlierRun: true).ConfigureAwait(false))
                        {
                            _persistence.ShowPendingRecovery();
                            persisted = true;
                        }
                    }

                    if (persisted)
                    {
                        var discardedDuringCommit = false;
                        await _discardDeleteGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                        try
                        {
                            if (WasDiscarded(orphan.FilePath))
                            {
                                discardedDuringCommit = true;
                            }
                            else if (savedEntryId is not null)
                            {
                                await _spoolStore.DeleteFileAsync(orphan.FilePath).ConfigureAwait(false);
                            }
                            else
                            {
                                // WORDS THAT ARE ONLY ON THE CARD KEEP THEIR RECORDING until the person copies or deletes them. Ref: #650.
                                _onCard[orphan.SessionId] = finalized.Processed.Output;
                                putOnCard = true;
                                _waiting = true;
                            }
                        }
                        finally
                        {
                            _discardDeleteGate.Release();
                        }

                        if (discardedDuringCommit)
                        {
                            if (savedEntryId is { } committedId)
                            {
                                await _persistence.DeleteHistoryEntryAsync(committedId).ConfigureAwait(false);
                            }

                            await DeleteDiscardedSpoolFromReplayAsync(orphan.FilePath).ConfigureAwait(false);
                            discarded++;
                            continue;
                        }

                        _logger.Write(new AppLogEntry(_clock.GetUtcNow(), AppEventCode.DictationSessionRecovered));
                        saved++;
                    }
                    else
                    {
                        failed++;
                    }
                }
                catch (OperationCanceledException) when (WasDiscarded(orphan.FilePath))
                {
                    await DeleteDiscardedSpoolFromReplayAsync(orphan.FilePath).ConfigureAwait(false);
                    discarded++;
                }
                catch (OperationCanceledException) when (IsYielded)
                {
                    // Yielded cleanly mid-item; preserve encrypted spool on disk for subsequent recovery.
                    yielded = true;
                    _waiting = true;
                    break;
                }
                catch (OperationCanceledException) when (_isLeaving() || cancellationToken.IsCancellationRequested)
                {
                    // Leaving cleanly; keep encrypted spool intact for next launch.
                    break;
                }
                catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
                {
                    failed++;
                    // A press or the app closing that cut the item short is not a failed try, and neither is
                    // History refusing the words.
                    if (!saving && !itemCts.IsCancellationRequested && !_isLeaving() && !_isBusy())
                    {
                        NoteFailed(orphan.FilePath, setup);
                    }

                    _logger.Write(new AppLogEntry(
                        _clock.GetUtcNow(),
                        AppEventCode.DictationTranscriptionFailed,
                        AppFailureCategory.Recovery,
                        ErrorCode: ex is TranscriptionEngineException tee ? tee.Error.Code : AppErrorCode.TranscriptionFailed));
                }
                finally
                {
                    Volatile.Write(ref _activeItemCts, null);
                    Volatile.Write(ref _activeSpoolPath, null);
                }
            }
        }
        finally
        {
            _applyLanguageSnapshot?.Invoke(null);
            _isRunning = false;
            Volatile.Write(ref _activeItemCts, null);
            Volatile.Write(ref _activeSpoolPath, null);
            if (!_isLeaving() && !yielded && !cancellationToken.IsCancellationRequested)
            {
                if (_owesKeptNotice && !_isBusy())
                {
                    _owesKeptNotice = false;
                    _statusCallbacks.ShowKept();
                }
                else if (showedRecoveringPill)
                {
                    if (putOnCard)
                    {
                        _statusCallbacks.ShowRecoveredOnCard();
                    }
                    else if (saved > 0)
                    {
                        _statusCallbacks.ShowRecovered(saved);
                    }
                    else
                    {
                        _statusCallbacks.ShowReady();
                    }
                }

                _waiting |= _owesKeptNotice;
            }
        }

        return new RecoverySpoolReplaySummary(
            orphans.Count,
            replayed,
            saved,
            discarded,
            failed,
            yielded);
    }

    private bool WasDiscarded(string filePath) =>
        string.Equals(Volatile.Read(ref _discardedPath), filePath, StringComparison.OrdinalIgnoreCase);

    private async Task DeleteDiscardedSpoolFromReplayAsync(string filePath)
    {
        await _discardDeleteGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (string.Equals(_callerDeletedDiscardedPath, filePath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(_replayDeletedDiscardedPath, filePath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _replayDeleteResult = await _spoolStore.DeleteFileAsync(filePath).ConfigureAwait(false);
            _replayDeletedDiscardedPath = filePath;
        }
        finally
        {
            _discardDeleteGate.Release();
        }
    }

    private void CancelActiveItem()
    {
        var cts = Volatile.Read(ref _activeItemCts);
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
