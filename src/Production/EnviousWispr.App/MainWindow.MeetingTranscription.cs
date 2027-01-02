using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.ModelDelivery;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>The EnviousMeet Transcription tab: its own live words, its own transcript engine, and their downloads.</summary>
/// <remarks>The downloads are the same ones Dictation Settings shows. Nothing here changes what dictation uses.</remarks>
public sealed partial class MainWindow
{
    private IReadOnlyList<MeetingTranscriptLanguageChoiceItem> _meetingTranscriptLanguageChoices = [];
    private IReadOnlyList<MeetingTranscriptLanguageChoiceItem> _meetingLiveWordsLanguageChoices = [];
    private bool _livePreviewInventoryKnown;

    private bool IsSpeechModelDownloading =>
        _activeSpeechDownloadEngine is not null || _livePreviewWhisperDeliveryStage == SpeechModelDelivery.Downloading;

    /// <summary>For a download or an inventory that moved while the page is open.</summary>
    internal void RefreshMeetingTranscriptionTab()
    {
        if (_meetingsPageView is not null && _meetingHost is { } host && !_shuttingDownProductWindows)
        {
            RefreshMeetingTranscriptionTab(host.GetRuntimeSnapshot());
        }
    }

    private void RefreshMeetingTranscriptionTab(MeetingRuntimeSnapshot snapshot)
    {
        if (_meetingsPageView?.MeetingsPanelModels is not { } tab)
        {
            return;
        }

        var previousUpdating = _isUpdatingMeetingControls;
        _isUpdatingMeetingControls = true;
        try
        {
            RenderMeetingLiveWords(tab, snapshot);
            RenderMeetingTranscriptEngine(tab, snapshot);
            ShowMeetingModelStatus(
                MeetingTranscriptionTab.DescribeSpeakerLabels(snapshot.HasSpeakerLabels),
                tab.MeetingSpeakerLabelsChip,
                tab.MeetingSpeakerLabelsChipText);
        }
        finally
        {
            _isUpdatingMeetingControls = previousUpdating;
        }
    }

    private void RenderMeetingLiveWords(Pages.MeetingTranscriptionView tab, MeetingRuntimeSnapshot snapshot)
    {
        var prefs = snapshot.Preferences;
        var engine = MeetingTranscriptionTab.EffectiveLiveEngine(prefs, snapshot.DictationLivePreviewEngine);
        var name = MeetingTranscriptionTab.LiveEngineName(engine);
        var follows = prefs.LiveWordsEngine is null;
        tab.MeetingLiveWordsEngineValueText.Text = follows ? Loc.Format("{0}, as in dictation", name) : name;
        tab.MeetingLiveWordsEngineHelperText.Text = follows
            ? Loc.Format("Follows your dictation Live Preview engine ({0}).", name)
            : Loc.Format("Always {0}, whatever dictation uses.", name);
        tab.MeetingLiveWordsMatchChoice.Content = Loc.T("Match dictation");
        SetChecked(tab.MeetingLiveWordsMatchChoice, follows);
        SetChecked(tab.MeetingLiveWordsParakeetChoice, prefs.LiveWordsEngine == LivePreviewEngineChoice.Parakeet);
        SetChecked(tab.MeetingLiveWordsWhisperChoice, prefs.LiveWordsEngine == LivePreviewEngineChoice.Whisper);

        var status = MeetingLiveWordsModelStatus(engine);
        ShowMeetingModelStatus(
            status,
            tab.MeetingLiveWordsChip,
            tab.MeetingLiveWordsChipText,
            tab.MeetingLiveWordsActionButton,
            tab.MeetingLiveWordsProgress,
            name);
        var standIn = _livePreviewInventoryKnown
            ? MeetingTranscriptionTab.StandInText(engine, _livePreviewParakeetInstalled, _livePreviewWhisperInstalled)
            : null;
        tab.ShowLiveWordsNotice(JoinSentences(standIn, MeetingDownloadNotice(status, engine == LivePreviewEngineChoice.Whisper
            ? _livePreviewWhisperDeliveryDetail
            : ModelStateFor(FinalAsrEngine.Parakeet).StatusDetail)));

        _meetingLiveWordsLanguageChoices = MeetingTranscriptionTab.BuildLiveLanguageOptions(engine);
        ShowLanguages(tab.MeetingLiveWordsLanguageComboBox, _meetingLiveWordsLanguageChoices, prefs.LiveWordsLanguageCode);
        tab.MeetingLiveWordsLanguageHelperText.Text = prefs.LiveWordsLanguageCode is null
            ? MeetingTranscriptEngineOptions.FormatLanguageHelperText(MeetingPreferences.Default, snapshot.DictationLanguageCode)
            : Loc.T("Dictation keeps its own language.");
    }

    private MeetingModelStatus MeetingLiveWordsModelStatus(LivePreviewEngineChoice engine)
    {
        if (engine == LivePreviewEngineChoice.Parakeet)
        {
            var state = ModelStateFor(FinalAsrEngine.Parakeet);
            return MeetingTranscriptionTab.DescribeModel(
                _livePreviewInventoryKnown && _livePreviewParakeetInstalled,
                _livePreviewInventoryKnown ? state.DeliveryStage : SpeechModelDelivery.Unknown,
                state.DownloadPercent,
                state.CanDownload,
                Loc.T("Ready"));
        }

        // The preview model has no "never downloaded" stage of its own until the first look is done.
        var stage = _livePreviewInventoryKnown && _livePreviewWhisperDeliveryStage == SpeechModelDelivery.Unknown
            ? SpeechModelDelivery.Missing
            : _livePreviewWhisperDeliveryStage;
        return MeetingTranscriptionTab.DescribeModel(
            _livePreviewWhisperInstalled, stage, _livePreviewWhisperDownloadPercent, canDownload: true, Loc.T("Ready"));
    }

    private void RenderMeetingTranscriptEngine(Pages.MeetingTranscriptionView tab, MeetingRuntimeSnapshot snapshot)
    {
        var prefs = snapshot.Preferences;
        var installed = snapshot.InstalledEngines ?? [];
        var engine = MeetingTranscriptEngineOptions.ResolveEffectiveEngineForSettings(prefs, snapshot.DictationEngine);
        var matches = MeetingTranscriptEngineCatalog.NormalizePreferenceEngineId(prefs.TranscriptEngineId) is null;
        var state = ModelStateFor(engine);
        var name = SpeechModels.For(engine).Name;
        tab.MeetingTranscriptEngineValueText.Text = name;
        tab.MeetingTranscriptEngineStrengthText.Text = EnginePolishPresentation.DescribeModelChoice(engine).Tagline;
        tab.MeetingTranscriptEngineMatchText.Visibility = matches ? Visibility.Visible : Visibility.Collapsed;
        var status = MeetingTranscriptionTab.DescribeModel(
            state.IsInstalled, state.DeliveryStage, state.DownloadPercent, state.CanDownload, Loc.T("In use"));
        ShowMeetingModelStatus(
            status,
            tab.MeetingTranscriptEngineChip,
            tab.MeetingTranscriptEngineChipText,
            tab.MeetingTranscriptEngineActionButton,
            tab.MeetingTranscriptEngineProgress,
            name);
        if (tab.MeetingTranscriptEngineChoicePanel.Visibility == Visibility.Visible)
        {
            // The open list has the same button and bar on the model's own row.
            tab.MeetingTranscriptEngineActionButton.Visibility = Visibility.Collapsed;
            tab.MeetingTranscriptEngineProgress.Visibility = Visibility.Collapsed;
        }

        var engineText = MeetingTranscriptEngineOptions.FormatEngineHelperText(prefs, snapshot.DictationEngine, installed);
        tab.MeetingTranscriptEngineHelperText.Text = engineText;
        var missing = !matches && !state.IsInstalled && state.DeliveryStage != SpeechModelDelivery.Unknown;
        tab.ShowTranscriptNotice(JoinSentences(missing ? engineText : null, MeetingDownloadNotice(status, state.StatusDetail)));

        SetChecked(tab.MeetingMatchDictationChoice, matches);
        foreach (var row in tab.TranscriptModelRows)
        {
            var rowState = ModelStateFor(row.Engine);
            var card = EnginePolishPresentation.DescribeEngineCard(
                row.Engine,
                engine,
                rowState,
                IsSpeechModelDownloading && _activeSpeechDownloadEngine != row.Engine);
            if (rowState.DeliveryStage is not (SpeechModelDelivery.Failed or SpeechModelDelivery.Cancelled))
            {
                card = card with { DownloadButtonText = Loc.Format("Download & use ({0})", card.BundleSizeText) };
            }

            row.Show(
                card with { IsSelected = !matches && row.Engine == engine },
                EnginePolishPresentation.WaitTimeText(row.Engine, rowState.RunsOnGraphics),
                ResolveWindowThemeBrush("BrandAccentLightBrush"),
                ResolveWindowThemeBrush("BrandAccentBrush"),
                ResolveWindowThemeBrush("BrandDividerBrush"));
        }

        _meetingTranscriptLanguageChoices = MeetingTranscriptEngineOptions.BuildLanguageOptions(engine);
        ShowLanguages(tab.MeetingTranscriptLanguageComboBox, _meetingTranscriptLanguageChoices, prefs.TranscriptLanguageCode);
        tab.MeetingTranscriptLanguageHelperText.Text = MeetingTranscriptEngineOptions.FormatLanguageHelperText(
            prefs,
            snapshot.DictationLanguageCode);
    }

    private static void ShowMeetingModelStatus(
        MeetingModelStatus status,
        Border chip,
        TextBlock chipText,
        Button? action = null,
        ProgressBar? progress = null,
        string? modelName = null)
    {
        ApplySummaryChipStyle(chip, status.ChipStyleKey);
        ApplySummaryChipStyle(chipText, status.ChipTextStyleKey);
        chipText.Text = status.Text;
        if (action is not null)
        {
            action.Content = status.ActionText;
            action.Visibility = status.ActionText is null ? Visibility.Collapsed : Visibility.Visible;
            AutomationProperties.SetName(action, $"{status.ActionText}, {modelName}");
        }

        if (progress is not null)
        {
            progress.Value = status.DownloadPercent ?? 0;
            progress.Visibility = status.DownloadPercent is null ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    /// <summary>Why a wanted model is not coming: another download runs, the last one failed, or the app refused it.</summary>
    private string? MeetingDownloadNotice(MeetingModelStatus status, string? detail) => status.Action switch
    {
        MeetingModelAction.Download or MeetingModelAction.TryAgain when IsSpeechModelDownloading =>
            Loc.T("Finish or cancel the current download first."),
        MeetingModelAction.TryAgain => string.IsNullOrEmpty(_latestSpeechEngineNotice) ? detail : _latestSpeechEngineNotice,
        MeetingModelAction.Download => _latestSpeechEngineNotice,
        _ => null,
    };

    private static string JoinSentences(string? first, string? second) =>
        string.Join(' ', new[] { first, second }.Where(text => !string.IsNullOrWhiteSpace(text)));

    private static void SetChecked(RadioButton button, bool value)
    {
        if (button.IsChecked != value)
        {
            button.IsChecked = value;
        }
    }

    // A list that did not change is left alone: a download refreshes this tab many times, and a new list closes an open one.
    private static void ShowLanguages(
        ComboBox box,
        IReadOnlyList<MeetingTranscriptLanguageChoiceItem> options,
        string? languageCode)
    {
        var labels = options.Select(item => item.Label).ToArray();
        if (box.ItemsSource is not string[] shown || !shown.SequenceEqual(labels))
        {
            box.ItemsSource = labels;
        }

        var index = MeetingTranscriptEngineOptions.IndexForLanguageSelection(options, languageCode);
        if (box.SelectedIndex != index)
        {
            box.SelectedIndex = index;
        }
    }

    private bool MeetingTranscriptionTabIsBusy =>
        _isUpdatingMeetingControls || _meetingHost is null || _shuttingDownProductWindows;

    internal async void MeetingLiveWordsEngineChosen(LivePreviewEngineChoice? choice)
    {
        if (MeetingTranscriptionTabIsBusy)
        {
            return;
        }

        var snapshot = _meetingHost!.GetRuntimeSnapshot();
        if (snapshot.Preferences.LiveWordsEngine == choice)
        {
            return;
        }

        var engine = choice ?? snapshot.DictationLivePreviewEngine;
        await _meetingHost.SaveMeetingPreferencesAsync(p => p with
        {
            LiveWordsEngine = choice,
            LiveWordsLanguageCode = MeetingTranscriptionTab.KeepLanguage(p.LiveWordsLanguageCode, engine),
        }).ConfigureAwait(true);
        if (_shuttingDownProductWindows)
        {
            return;
        }

        // A refused save leaves the old choice in place, and then nothing is downloaded.
        var saved = _meetingHost.GetRuntimeSnapshot().Preferences.LiveWordsEngine == choice;
        if (saved && choice is not null && MeetingLiveWordsModelStatus(engine).Action is MeetingModelAction.Download or MeetingModelAction.TryAgain)
        {
            StartMeetingLiveWordsDownload(engine);
        }

        RefreshMeetingsPage();
    }

    internal async void MeetingLiveWordsLanguageChosen(int index)
    {
        if (MeetingTranscriptionTabIsBusy || index < 0 || index >= _meetingLiveWordsLanguageChoices.Count)
        {
            return;
        }

        var code = _meetingLiveWordsLanguageChoices[index].LanguageCode;
        await _meetingHost!.SaveMeetingPreferencesAsync(p => p with { LiveWordsLanguageCode = code }).ConfigureAwait(true);
        if (!_shuttingDownProductWindows)
        {
            RefreshMeetingsPage();
        }
    }

    internal void MeetingLiveWordsModelAction()
    {
        if (MeetingTranscriptionTabIsBusy)
        {
            return;
        }

        var snapshot = _meetingHost!.GetRuntimeSnapshot();
        var engine = MeetingTranscriptionTab.EffectiveLiveEngine(snapshot.Preferences, snapshot.DictationLivePreviewEngine);
        if (MeetingLiveWordsModelStatus(engine).Action == MeetingModelAction.Cancel)
        {
            CancelMeetingModelDownload();
        }
        else
        {
            StartMeetingLiveWordsDownload(engine);
        }
    }

    private void StartMeetingLiveWordsDownload(LivePreviewEngineChoice engine)
    {
        if (engine == LivePreviewEngineChoice.Parakeet)
        {
            MeetingTranscriptModelStart(FinalAsrEngine.Parakeet, _livePreviewParakeetInstalled);
        }
        else if (!IsSpeechModelDownloading)
        {
            ShowSpeechEngineNotice(string.Empty);
            PreviewModelDownloadRequested?.Invoke();
        }
    }

    internal async void MeetingTranscriptMatchesDictation() => await ChooseTranscriptEngineAsync(null).ConfigureAwait(true);

    /// <summary>The choice is EnviousMeet's own. Dictation keeps its engine, also while the model downloads.</summary>
    internal async void MeetingTranscriptModelChosen(FinalAsrEngine engine) =>
        await ChooseTranscriptEngineAsync(engine).ConfigureAwait(true);

    internal async void MeetingTranscriptModelDownload(FinalAsrEngine engine)
    {
        // A new choice starts its own download once it is saved. One that could not be saved starts none.
        if (!await ChooseTranscriptEngineAsync(engine).ConfigureAwait(true))
        {
            MeetingTranscriptModelStart(engine);
        }
    }

    internal void CancelMeetingModelDownload() => ModelDownloadCancelRequested?.Invoke();

    /// <returns>Whether a new choice was asked for, saved or not. False when it already was the choice.</returns>
    private async Task<bool> ChooseTranscriptEngineAsync(FinalAsrEngine? engine)
    {
        if (MeetingTranscriptionTabIsBusy)
        {
            return false;
        }

        var current = _meetingHost!.GetRuntimeSnapshot().Preferences;
        var engineId = engine is { } chosen ? FinalAsrEngineChoices.ToPersistedValue(chosen) : null;
        if (MeetingTranscriptEngineCatalog.NormalizePreferenceEngineId(current.TranscriptEngineId) == engineId)
        {
            return false;
        }

        await _meetingHost.SetTranscriptEnginePreferencesAsync(engineId, current.TranscriptLanguageCode).ConfigureAwait(true);
        if (_shuttingDownProductWindows)
        {
            return true;
        }

        var saved = MeetingTranscriptEngineCatalog.NormalizePreferenceEngineId(
            _meetingHost.GetRuntimeSnapshot().Preferences.TranscriptEngineId) == engineId;
        if (saved && engine is { } wanted)
        {
            MeetingTranscriptModelStart(wanted);
        }

        RefreshMeetingsPage();
        return true;
    }

    internal void MeetingTranscriptModelAction()
    {
        if (MeetingTranscriptionTabIsBusy)
        {
            return;
        }

        var snapshot = _meetingHost!.GetRuntimeSnapshot();
        var engine = MeetingTranscriptEngineOptions.ResolveEffectiveEngineForSettings(snapshot.Preferences, snapshot.DictationEngine);
        if (_activeSpeechDownloadEngine == engine)
        {
            CancelMeetingModelDownload();
        }
        else
        {
            MeetingTranscriptModelStart(engine);
        }
    }

    // One download at a time. A second one is not started, and the tab says what it waits for.
    private void MeetingTranscriptModelStart(FinalAsrEngine engine, bool? installed = null)
    {
        var state = ModelStateFor(engine);
        if (_shuttingDownProductWindows || (installed ?? state.IsInstalled) || !state.CanDownload || IsSpeechModelDownloading)
        {
            return;
        }

        ShowSpeechEngineNotice(string.Empty);
        SpeechEngineDownloadRequested?.Invoke(engine);
    }

    internal async void MeetingTranscriptLanguageChosen(int index)
    {
        if (MeetingTranscriptionTabIsBusy || index < 0 || index >= _meetingTranscriptLanguageChoices.Count)
        {
            return;
        }

        var engineId = _meetingHost!.GetRuntimeSnapshot().Preferences.TranscriptEngineId;
        await _meetingHost.SetTranscriptEnginePreferencesAsync(engineId, _meetingTranscriptLanguageChoices[index].LanguageCode)
            .ConfigureAwait(true);
        if (!_shuttingDownProductWindows)
        {
            RefreshMeetingsPage();
        }
    }

    /// <summary>What EnviousMeet loses with a model, for the question before removing it. Null asks nothing for its sake.</summary>
    private string? MeetingRemovalNote(FinalAsrEngine? removed) => _settings is not { } settings
        ? null
        : MeetingTranscriptionTab.RemovalNote(
            _meetingHost?.GetRuntimeSnapshot().Preferences ?? settings.Preferences.EffectiveMeetings,
            settings.Preferences.LivePreviewEngine,
            _livePreviewParakeetInstalled,
            _livePreviewWhisperInstalled,
            removed);
}
