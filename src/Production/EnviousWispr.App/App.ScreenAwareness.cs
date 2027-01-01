using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Screen;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.LLM.SmallModels;
using EnviousWispr.PostProcessing.Learning;
using EnviousWispr.PostProcessing.Screen;
using EnviousWispr.Services.Screen;

namespace EnviousWispr.App;

/// <summary>"Use what’s on screen": the read a dictation starts, hands to its paste, and drops.</summary>
public partial class App
{
    private WindowsScreenReader? _screenReader;
    private ScreenNameJudge? _screenNameJudge;
    private CodeNameJudge? _codeNameJudge;

    // The English dictionary loads on first use, off the paste's clock.
    private readonly Lazy<ScreenWordKnowledge?> _screenWords =
        new(ScreenWordKnowledge.Bundled, LazyThreadSafetyMode.PublicationOnly);

    /// <summary>The names step of a dictation's paste: its own models, the English words and the pairs the person blocked.</summary>
    private ScreenNameStep CreateScreenNameStep() => new(
        EnsureScreenNameJudge(),
        () => _screenWords.Value,
        pairKey => _learnMemoryStore?.IsBlocked(pairKey) == true,
        (changes, elapsed) => _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.ScreenNamesFinished,
            ElapsedMilliseconds: (long)elapsed.TotalMilliseconds,
            Changed: changes.Edits.Count > 0)),
        EnsureCodeNameJudge());

    private ScreenNameJudge EnsureScreenNameJudge() =>
        _screenNameJudge ??= new ScreenNameJudge(
            (heard, shown) =>
            {
                var sound = ScreenNameStep.Sound(heard, shown);
                return new ScreenNameSignal(sound.Likeness, sound.Heard, sound.Shown, sound.SameConsonants);
            },
            unavailable: _ => _logger.Write(
                new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.ScreenNameCheckUnavailable)));

    private CodeNameJudge EnsureCodeNameJudge() =>
        _codeNameJudge ??= new CodeNameJudge(
            unavailable: _ => _logger.Write(
                new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.CodeNameCheckUnavailable)));

    /// <summary>Saves a name the window spelled, with the same "Undo" as a learned correction.</summary>
    private void LearnScreenName(ScreenNamePair name)
    {
        var preferences = (_presentation?.Settings.Current ?? _settings).Preferences;
        if (_learnedCoordinator is not { } coordinator ||
            _learnMemoryStore is not { } memory ||
            !preferences.Dictation.LearnFromEditsEnabled)
        {
            return;
        }

        var target = CorrectionCandidateFilter.ResolveTarget(
            name.Shown,
            new CorrectionCandidateFilter.Inputs(
                _customWords,
                VocabularyPacks.ResolveEntries(_enabledVocabularyPackIds, _vocabularyPackOverrides),
                memory.BlockedKeys,
                LanguageCode: "en"));
        // Already one of its spellings: nothing to learn.
        if (target is not null && CorrectionCandidateFilter.Covers(target, name.Heard))
        {
            return;
        }

        LearnTargetState expected = target is null ? LearnTargetState.New : new LearnTargetState.ExistingWord(target.Id);
        _ = Task.Run(() => coordinator.LearnAsync(
            name.Heard,
            name.Shown,
            expected,
            LearnVia.ScreenName,
            stillWanted: () => (_presentation?.Settings.Current ?? _settings).Preferences.Dictation.LearnFromEditsEnabled,
            category: ScreenNameLearning.IsPerson(name.Shown) ? WordCategory.Person : null));
    }

    private void OnScreenRecordingChanged(bool active)
    {
        // Only a start matters here. The read is kept until the whole dictation ends, after its paste.
        if (!active || _sessionController?.CurrentSession is not { } session || _screenReader is not { } reader)
        {
            return;
        }

        var preferences = (_presentation?.Settings.Current ?? _settings).Preferences;
        // NOTHING IS READ THAT COULD NOT BE USED: only a dictation that is polished and pasted uses it.
        var reads = preferences.ScreenAwarenessEnabled &&
            preferences.Polish.Provider != PolishProvider.None &&
            session.PolishIntent != DictationPolishIntent.SkipPolish &&
            !session.DeliveryOptions.CopyInsteadOfPaste;
        reader.Begin(session.Id, session.Target, new ScreenReadSettings(reads, preferences.ScreenSkippedApps ?? []));
        // Loaded while the person speaks, so the paste does not wait for it.
        if (reads)
        {
            EnsureScreenNameJudge().Prepare();
            if (CodingApps.ShowsCode(session.Target.ProcessName))
            {
                EnsureCodeNameJudge().Prepare();
            }

            _ = Task.Run(() => _screenWords.Value);
        }
    }

    private ScreenTake? CurrentScreenTake(DictationSessionId session) =>
        (_presentation?.Settings.Current ?? _settings).Preferences.ScreenAwarenessEnabled
            ? _screenReader?.Ready(session)
            : null;
}
