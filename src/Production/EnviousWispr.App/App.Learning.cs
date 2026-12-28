using EnviousWispr.App.Contracts;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing.Learning;
using EnviousWispr.Presentation.Learning;
using EnviousWispr.Services.Input;
using EnviousWispr.Services.Learning;

namespace EnviousWispr.App;

public partial class App
{
    private JsonLearnMemoryStore? _learnMemoryStore;
    private RulesCorrectionJudge? _rulesCorrectionJudge;
    private DictionaryJudge? _dictionaryJudge;
    private FallbackCorrectionJudge? _correctionJudge;
    private ILearnedWordChecker? _learnedWordChecker;
    private LearnedWordCheckStep? _learnedWordCheckStep;
    private WindowsPastedRegionObserver? _pastedRegionObserver;
    private LearnedCorrectionCoordinator? _learnedCoordinator;
    private ObservedCorrectionWatcher? _correctionWatcher;
    private OverlayLearnedCorrectionPresenter? _learnedPresenter;

    private void InitializeSelfLearning()
    {
        if (_presentation is null || _learnedCoordinator is not null)
        {
            return;
        }

        var memoryPath = Path.Combine(_dataDirectory, JsonLearnMemoryStore.FileName);
        var memoryStore = new JsonLearnMemoryStore(memoryPath);
        var rulesJudge = new RulesCorrectionJudge();
        var dictionaryJudge = EnsureDictionaryJudge();
        var judge = new FallbackCorrectionJudge(() => dictionaryJudge, rulesJudge);
        var observer = new WindowsPastedRegionObserver();
        var coordinator = new LearnedCorrectionCoordinator(
            _presentation.Vocabulary,
            memoryStore,
            () => VocabularyPacks.ResolveEntries(_enabledVocabularyPackIds, _vocabularyPackOverrides),
            _logger,
            onSettingsCommitted: PublishSelfLearningSettings);
        var presenter = new OverlayLearnedCorrectionPresenter(this, coordinator);
        coordinator.AttachPresenter(presenter);

        var watcher = new ObservedCorrectionWatcher(
            () => _settings.Preferences.Dictation.LearnFromEditsEnabled,
            () => judge,
            observer,
            () => _customWords,
            () => VocabularyPacks.ResolveEntries(_enabledVocabularyPackIds, _vocabularyPackOverrides),
            coordinator,
            memoryStore,
            _logger);

        memoryStore.Changed += OnLearnMemoryChanged;

        _learnMemoryStore = memoryStore;
        _rulesCorrectionJudge = rulesJudge;
        _correctionJudge = judge;
        _pastedRegionObserver = observer;
        _learnedCoordinator = coordinator;
        _learnedPresenter = presenter;
        _correctionWatcher = watcher;
    }

    private LearnedWordCheckStep EnsureLearnedWordCheckStep() =>
        _learnedWordCheckStep ??= new LearnedWordCheckStep(EnsureLearnedWordChecker);

    private ILearnedWordChecker EnsureLearnedWordChecker() =>
        _learnedWordChecker ??= new FallbackLearnedWordChecker(
            EnsureDictionaryJudge,
            new DeterministicLearnedWordChecker());

    /// <summary>The one dictionary model of the app: it learns words and checks where they were meant.</summary>
    private DictionaryJudge EnsureDictionaryJudge() =>
        _dictionaryJudge ??= new DictionaryJudge(
            unavailable: _ => _logger.Write(
                new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.DictionaryCheckUnavailable)));

    /// <summary>Whether a switch uses the model: learning, or fixing learned words.</summary>
    private static bool UsesDictionaryJudge(DictationPreferences dictation) =>
        dictation.LearnFromEditsEnabled || (dictation.WordCorrectionEnabled && dictation.FixLearnedWordsEnabled);

    private WindowVocabularyHost BuildVocabularyHostContract() =>
        new(
            SnippetImportReported: OnSnippetImportReported,
            WordImportReported: OnWordImportReported,
            QueryLearnMemoryState: () =>
                _learnMemoryStore is { } store
                    ? (store.HasStoredMemory, store.BlockedCount)
                    : (false, 0),
            ForgetLearnMemory: () =>
            {
                if (_learnMemoryStore is not { } store)
                {
                    return false;
                }

                var cleared = store.ForgetAll();
                if (cleared)
                {
                    _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.LearnMemoryForgotten));
                }

                return cleared;
            },
            QueryBlockedLearnPairs: () =>
                _learnMemoryStore is { } store
                    ? store.BlockedPairs
                    : [],
            RemoveBlockedLearnPair: pairKey =>
            {
                if (_learnMemoryStore is not { } store)
                {
                    return null;
                }

                var mutation = store.RemoveBlocked(pairKey);
                return mutation.Committed ? mutation.Value : null;
            },
            RestoreBlockedLearnPair: token =>
                _learnMemoryStore is { } store &&
                store.RestoreBlocked(token) is { Committed: true, Value: true },
            IsBlockedLearnPairRestorable: token =>
                _learnMemoryStore is { } store && store.IsRestorable(token),
            WordsRemovedFromDictionary: entries =>
                _learnedCoordinator?.RecordManualWordRemovals(entries),
            LearnedAliasesRemovedFromDictionary: (replacement, aliases) =>
                _learnedCoordinator?.RecordManualAliasRemovals(replacement, aliases),
            ExportLearnMemory: () => _learnMemoryStore?.ExportEntries(),
            ImportLearnMemory: entries => _learnMemoryStore?.ImportEntries(entries),
            LearnedPillUndoRequested: RequestLearnedCorrectionUndo,
            LearnedPillUndoActiveRequested: RequestActiveLearnedCorrectionUndo,
            LearnedPillEnded: OnLearnedPillEnded);

    private void PublishSelfLearningSettings()
    {
        if (_presentation is not { } presentation)
        {
            return;
        }

        var latest = presentation.Settings.Current;
        _settings = latest;
        _customWords = latest.UserData.EffectiveCustomWords();
        _enabledVocabularyPackIds = latest.UserData.EnabledVocabularyPackIds;
        _vocabularyPackOverrides = latest.UserData.VocabularyPackOverrides;
        _snippetVocabulary = Core.Settings.SnippetVocabulary.From(latest.UserData);
        PostToLiveWindow(window => window.SyncExternalSettingsUpdate());
    }

    private void OnLearnMemoryChanged() =>
        PostToLiveWindow(window => window.RefreshLearnMemoryUi());

    private void OnLearnedPillEnded(Guid pillId)
    {
        _learnedPresenter?.ClearIfMatches(pillId);
        _learnedCoordinator?.PillEnded(pillId);
    }

    private void RequestActiveLearnedCorrectionUndo()
    {
        if (_learnedCoordinator?.CurrentUndoRecord is { } active)
        {
            RequestLearnedCorrectionUndo(active.PillId);
        }
    }

    private void RequestLearnedCorrectionUndo(Guid pillId)
    {
        if (_learnedCoordinator is not { } coordinator)
        {
            return;
        }

        var record = coordinator.ClaimUndo(pillId);
        if (record is null)
        {
            return;
        }

        _learnedPresenter?.ShowUndoPending(pillId);
        _ = Task.Run(async () =>
        {
            try
            {
                await coordinator.PerformUndoAsync(record, pillId).ConfigureAwait(false);
                PostToLiveWindow(window => window.RefreshLearnMemoryUi());
            }
            catch (Exception)
            {
                _learnedPresenter?.ShowUndoError(pillId);
            }
        });
    }

    private void OnSelfLearningPasteCompleted(PasteCompletedEvent paste)
    {
        try
        {
            _correctionWatcher?.OnPasteCompleted(paste);
        }
        catch (Exception)
        {
        }
    }

    private void OnSelfLearningRecordingChanged(bool active)
    {
        if (!active)
        {
            return;
        }

        _correctionWatcher?.OnRecordingStarted();

        // Loaded beside the recording, so the take's words can be checked inside their time limit. A custom
        // word alone does not load it: the rare built-in word with checked spellings loads it at its question.
        var dictation = _settings.Preferences.Dictation;
        if (dictation.WordCorrectionEnabled && dictation.FixLearnedWordsEnabled &&
            _customWords.Any(word => word.IsAutoLearned))
        {
            EnsureDictionaryJudge().Prepare();
        }
    }

    private void OnSelfLearningSettingChanged(bool enabled) =>
        _correctionWatcher?.OnLearnFromEditsChanged(enabled);

    private void DisposeSelfLearning()
    {
        if (_learnMemoryStore is { } store)
        {
            store.Changed -= OnLearnMemoryChanged;
        }

        _correctionWatcher?.OnLearnFromEditsChanged(false);
        _pastedRegionObserver?.Dispose();
        _dictionaryJudge?.Dispose();
        _screenNameJudge?.Dispose();
        _codeNameJudge?.Dispose();
    }

    private sealed class OverlayLearnedCorrectionPresenter(
        App owner,
        LearnedCorrectionCoordinator coordinator) : ILearnedCorrectionPresenter
    {
        private readonly object _sync = new();
        private LearnedCorrectionPillModel? _activeModel;

        public void Show(LearnedCorrectionPillModel pill)
        {
            lock (_sync)
            {
                _activeModel = pill;
            }

            // A take in progress keeps the pill; the card waits for it (#714).
            owner.PostToLiveWindow(window => window.OfferLearnedCorrectionPill(
                pill,
                shown: () => coordinator.PillAdmitted(pill.PillId),
                dropped: () =>
                {
                    ClearIfMatches(pill.PillId);
                    coordinator.PillEnded(pill.PillId);
                }));
        }

        public void ShowUndoPending(Guid pillId) =>
            UpdatePhase(pillId, LearnedCorrectionPillPhase.UndoPending);

        public void ShowUndone(Guid pillId) =>
            UpdatePhase(pillId, LearnedCorrectionPillPhase.Undone);

        public void ShowUndoError(Guid pillId) =>
            UpdatePhase(pillId, LearnedCorrectionPillPhase.UndoError);

        public void ShowSaveError(string canonical) =>
            owner.PostToLiveWindow(window => window.ShowLearnedCorrectionSaveErrorPill(canonical));

        public void Close(Guid pillId)
        {
            ClearIfMatches(pillId);
            owner.PostToLiveWindow(window => window.CloseLearnedCorrectionPill(pillId));
        }

        public void ClearIfMatches(Guid pillId)
        {
            lock (_sync)
            {
                if (_activeModel?.PillId == pillId)
                {
                    _activeModel = null;
                }
            }
        }

        private void UpdatePhase(Guid pillId, LearnedCorrectionPillPhase phase)
        {
            LearnedCorrectionPillModel? updated = null;
            lock (_sync)
            {
                if (_activeModel is { } model && model.PillId == pillId)
                {
                    updated = model with { Phase = phase };
                    _activeModel = updated;
                }
            }

            if (updated is not null)
            {
                owner.PostToLiveWindow(window => window.UpdateLearnedCorrectionPill(updated));
            }
        }
    }
}
