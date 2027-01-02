using EnviousWispr.Core.Localization;
using EnviousWispr.App.Pages;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>EnviousMeet transcript engine &amp; language selection, summary disclosure, readiness cards, and re-transcription menu.</summary>
public sealed partial class MainWindow
{
    private IReadOnlyList<MeetingTranscriptEngineChoiceItem> _meetingTranscriptEngineChoices = [];
    private IReadOnlyList<MeetingTranscriptLanguageChoiceItem> _meetingTranscriptLanguageChoices = [];
    private bool _isMeetingSummaryChoicesOpen;
    private MeetingSummarySettingsTarget _activeDetailSummarySettingsTarget;

    private void RefreshMeetingTranscriptEngineControls(MeetingRuntimeSnapshot snapshot)
    {
        var view = _meetingsPageView;
        if (view is null)
        {
            return;
        }

        var prefs = snapshot.Preferences;
        var isLockedMidMeeting = snapshot.IsRecording || snapshot.HasPendingTranscriptWork;
        var engineOptions = MeetingTranscriptEngineOptions.BuildEngineOptions(
            snapshot.DictationEngine,
            snapshot.InstalledEngines ?? []);
        var effectiveEngine = MeetingTranscriptEngineOptions.ResolveEffectiveEngineForSettings(
            prefs,
            snapshot.DictationEngine);
        var languageOptions = MeetingTranscriptEngineOptions.BuildLanguageOptions(effectiveEngine);

        _isUpdatingMeetingControls = true;
        try
        {
            _meetingTranscriptEngineChoices = engineOptions;
            RenderMeetingTranscriptEngineChoices(view, engineOptions, prefs.TranscriptEngineId, isLockedMidMeeting);
            var engineText = MeetingTranscriptEngineOptions.FormatEngineHelperText(
                prefs,
                snapshot.DictationEngine,
                snapshot.InstalledEngines ?? [],
                isLockedMidMeeting);
            view.MeetingTranscriptEngineHelperText.Text = engineText;
            view.MeetingTranscriptEngineProblemText.Text = engineText;
            var chosenEngineMissing = prefs.TranscriptEngineId is not null &&
                snapshot.InstalledEngines?.Contains(effectiveEngine) != true;
            view.MeetingTranscriptEngineProblemText.Visibility = isLockedMidMeeting || chosenEngineMissing
                ? Visibility.Visible
                : Visibility.Collapsed;

            _meetingTranscriptLanguageChoices = languageOptions;
            view.MeetingTranscriptLanguageRow.Visibility = languageOptions.Count > 2
                ? Visibility.Visible
                : Visibility.Collapsed;
            view.MeetingTranscriptLanguageComboBox.ItemsSource = languageOptions.Select(item => item.Label).ToArray();
            view.MeetingTranscriptLanguageComboBox.SelectedIndex = MeetingTranscriptEngineOptions.IndexForLanguageSelection(
                languageOptions,
                prefs.TranscriptLanguageCode);
            view.MeetingTranscriptLanguageComboBox.IsEnabled = !isLockedMidMeeting;
            view.MeetingTranscriptLanguageHelperText.Text = MeetingTranscriptEngineOptions.FormatLanguageHelperText(
                prefs,
                snapshot.DictationLanguageCode);
        }
        finally
        {
            _isUpdatingMeetingControls = false;
        }

        ApplyMeetingSummarySettingsCard(prefs);
    }

    internal void MeetingSummaryChangeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_shuttingDownProductWindows || _meetingsPageView is not { } view)
        {
            return;
        }

        _isMeetingSummaryChoicesOpen = !_isMeetingSummaryChoicesOpen;
        if (!_isMeetingSummaryChoicesOpen)
        {
            MeetingSummaryField_LostFocus(sender, e);
        }

        RefreshMeetingSummaryCardFromControls();
        if (_isMeetingSummaryChoicesOpen)
        {
            RequestEgMInventoryRefresh();
            view.MeetingSummaryProviderComboBox.Focus(FocusState.Programmatic);
        }
    }

    internal void MeetingSummaryCredentialLinkButton_Click(object sender, RoutedEventArgs e)
    {
        if (_shuttingDownProductWindows)
        {
            return;
        }

        OpenPage("settings-ai-polish");
    }

    internal void RefreshMeetingSummaryCardFromControls()
    {
        var view = _meetingsPageView;
        if (view is null || _isUpdatingMeetingControls)
        {
            return;
        }

        var basePrefs = _meetingHost?.GetRuntimeSnapshot().Preferences ?? _settings.Preferences.EffectiveMeetings;
        var applyFields = CaptureSummaryFieldsFromView(view);
        ApplyMeetingSummarySettingsCard(applyFields(basePrefs));
    }

    // Settings saved before each service kept its own model may hold one that another service's choice left (#700).
    private async Task DropAnotherServicesSummaryModelAsync(IMeetingUiHost host)
    {
        var saved = host.GetRuntimeSnapshot().Preferences;
        // An OpenAI fine-tune ("ft:...") carries colons like a name from this PC does, and is still OpenAI's.
        if (saved.HasRememberedSummaryModel || saved.SummaryProvider == PolishProvider.None ||
            saved.SummaryModelId is not { } model || _session.Provider.CanBeModelOf(saved.SummaryProvider, model) ||
            (saved.SummaryProvider == PolishProvider.OpenAI && model.StartsWith("ft:", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        await host.SaveMeetingPreferencesAsync(p => p with { SummaryModelId = null }).ConfigureAwait(true);
        if (!_shuttingDownProductWindows)
        {
            RefreshMeetingsPage();
        }
    }

    private static Func<MeetingPreferences, MeetingPreferences> CaptureSummaryFieldsFromView(
        MeetingsPageView view)
    {
        var provider = MeetingSummaryEngineCatalog.ProviderForIndex(
            view.MeetingSummaryProviderComboBox.SelectedIndex);
        var modelId = NormalizeOptional(view.MeetingSummaryModelBox.Text);
        var endpoint = NormalizeOptional(view.MeetingSummaryOllamaEndpointBox.Text);
        var userName = NormalizeOptional(view.MeetingSummaryUserNameBox.Text);
        var userContext = NormalizeOptional(view.MeetingSummaryUserContextBox.Text);

        return preferences => preferences with
        {
            SummaryProvider = provider,
            SummaryModelId = modelId,
            SummaryOllamaEndpoint = endpoint,
            SummaryUserName = userName,
            SummaryUserContext = userContext,
        };
    }

    internal void ResetMeetingSummaryChoicesDisclosure()
    {
        _isMeetingSummaryChoicesOpen = false;
        if (_meetingsPageView is { } view)
        {
            view.MeetingSummarySection.Loaded -= OnMeetingSummarySectionLoaded;
            view.MeetingSummaryChoicesPanel.Visibility = Visibility.Collapsed;
            view.MeetingSummaryChangeButton.Content = MeetingSummaryCardPresentation.ChangeButtonClosedText;
            AutomationProperties.SetName(view.MeetingSummaryChangeButton, Loc.T("Change summary engine"));
        }
    }

    private void ApplyMeetingSummarySettingsCard(MeetingPreferences prefs)
    {
        var view = _meetingsPageView;
        if (view is null)
        {
            return;
        }

        var card = MeetingSummaryCardPresentation.DescribeSettings(
            BuildMeetingSummaryReadinessContext(prefs),
            _isMeetingSummaryChoicesOpen);

        view.MeetingSummaryCurrentEngineText.Text = card.EngineTitle;
        view.MeetingSummaryCurrentDetailText.Text = card.DetailText;
        // With no engine chosen, the title and the "Off" chip already say so.
        view.MeetingSummaryCurrentDetailText.Visibility = card.State == MeetingSummaryCardState.None
            ? Visibility.Collapsed
            : Visibility.Visible;
        view.MeetingSummaryStatusChipText.Text = card.StatusBadgeText;
        ApplySummaryChipStyle(view.MeetingSummaryStatusChip, card.ChipStyleKey);
        ApplySummaryChipStyle(view.MeetingSummaryStatusChipText, card.ChipTextStyleKey);
        view.MeetingSummaryCredentialLinkButton.Content = card.CredentialLinkText;
        view.MeetingSummaryCredentialLinkButton.Visibility = card.ShowCredentialLink
            ? Visibility.Visible
            : Visibility.Collapsed;
        view.MeetingSummaryChoicesPanel.Visibility = _isMeetingSummaryChoicesOpen
            ? Visibility.Visible
            : Visibility.Collapsed;
        view.MeetingSummaryChangeButton.Content = card.ChangeButtonText;
        AutomationProperties.SetName(view.MeetingSummaryChangeButton, card.ChangeButtonAccessibleName);
        RefreshMeetingEgMCard(prefs.SummaryProvider);
    }

    private MeetingSummaryReadinessContext BuildMeetingSummaryReadinessContext(MeetingPreferences prefs)
    {
        var effectiveEndpoint = string.IsNullOrWhiteSpace(prefs.SummaryOllamaEndpoint)
            ? _settings.Preferences.Polish.OllamaEndpoint
            : prefs.SummaryOllamaEndpoint;
        var isOllamaEndpointValid = prefs.SummaryProvider == PolishProvider.Ollama &&
            OllamaEndpointPolicy.TryNormalize(effectiveEndpoint, out _);

        var openAiAuthMode = IsSettingsPageLoaded
            ? _openAiAuthMode
            : _settings.Preferences.Polish.OpenAiAuthMode;
        var isPlanMode = prefs.SummaryProvider == PolishProvider.OpenAI &&
            openAiAuthMode == OpenAiAuthMode.ChatGptPlan;
        var isCloud = ProviderSettingsPresenter.IsCloudProvider(prefs.SummaryProvider);
        var hasCloudCredential = isCloud &&
            !isPlanMode &&
            _session.Provider.KeyStatus(prefs.SummaryProvider) == ApiKeyReadStatus.Found;
        var isCloudKeyRejected = isCloud &&
            !isPlanMode &&
            _cloudKeyRejectedProvider == prefs.SummaryProvider;

        ChatGptSessionSnapshot? chatGptSession = null;
        var chatGptStorageUnreadable = false;
        if (isPlanMode)
        {
            (chatGptSession, _, chatGptStorageUnreadable) = GetChatGptAuthState();
        }

        return new MeetingSummaryReadinessContext(
            SummaryProvider: prefs.SummaryProvider,
            SummaryModelId: prefs.SummaryModelId,
            IsOllamaEndpointValid: isOllamaEndpointValid,
            HasCloudCredential: hasCloudCredential,
            IsCloudKeyRejected: isCloudKeyRejected,
            OpenAiAuthMode: prefs.SummaryProvider == PolishProvider.OpenAI ? openAiAuthMode : OpenAiAuthMode.ApiKey,
            ChatGptSession: chatGptSession,
            ChatGptStorageUnreadable: chatGptStorageUnreadable,
            EgMState: CurrentEgMModelState());
    }

    private static void ApplySummaryChipStyle(FrameworkElement element, string resourceKey)
    {
        if (Application.Current?.Resources is { } resources &&
            resources.TryGetValue(resourceKey, out var value) &&
            value is Style style)
        {
            element.Style = style;
        }
    }

    private void RenderMeetingTranscriptEngineChoices(
        Pages.MeetingsPageView view,
        IReadOnlyList<MeetingTranscriptEngineChoiceItem> options,
        string? configuredEngineId,
        bool isLocked)
    {
        var chosen = MeetingTranscriptEngineOptions.IndexForEngineSelection(options, configuredEngineId);
        view.MeetingTranscriptEngineValueText.Text = options[chosen].Label;
        view.MeetingTranscriptEngineChangeButton.IsEnabled = !isLocked;
        if (isLocked)
        {
            view.MeetingTranscriptEngineChoicePanel.Visibility = Visibility.Collapsed;
        }

        // REBUILT ONLY WHEN THE LIST CHANGES. Picking one refreshes this page, and new buttons would
        // drop a keyboard user's place after every arrow press.
        var panel = view.MeetingTranscriptEngineChoicePanel;
        var labels = options.Select(option => option.Label);
        if (!panel.Children.OfType<RadioButton>().Select(button => button.Content as string).SequenceEqual(labels))
        {
            panel.Children.Clear();
            for (var index = 0; index < options.Count; index++)
            {
                var added = new RadioButton
                {
                    Content = options[index].Label,
                    GroupName = "MeetingTranscriptionEngine",
                    Tag = index,
                };
                added.Checked += MeetingTranscriptEngineChoice_Checked;
                panel.Children.Add(added);
            }
        }

        var buttons = panel.Children.OfType<RadioButton>().ToArray();
        for (var index = 0; index < buttons.Length; index++)
        {
            if (buttons[index].IsChecked != (index == chosen))
            {
                buttons[index].IsChecked = index == chosen;
            }
        }
    }

    internal void MeetingTranscriptEngineChangeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_meetingsPageView?.MeetingTranscriptEngineChoicePanel is { } panel)
        {
            panel.Visibility = panel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private async void MeetingTranscriptEngineChoice_Checked(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingMeetingControls ||
            _meetingHost is null ||
            sender is not RadioButton { Tag: int index } ||
            index >= _meetingTranscriptEngineChoices.Count)
        {
            return;
        }

        var selectedEngineId = _meetingTranscriptEngineChoices[index].EngineId;
        var current = _meetingHost.GetRuntimeSnapshot().Preferences;
        if (MeetingTranscriptEngineOptions.IndexForEngineSelection(_meetingTranscriptEngineChoices, current.TranscriptEngineId) == index)
        {
            return;
        }

        await ApplyTranscriptEngineSelectionAsync(selectedEngineId, current.TranscriptLanguageCode).ConfigureAwait(true);
    }

    internal async void MeetingTranscriptLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingMeetingControls || _meetingHost is null || _meetingsPageView is null)
        {
            return;
        }

        var selectedIndex = _meetingsPageView.MeetingTranscriptLanguageComboBox.SelectedIndex;
        if (selectedIndex < 0 || selectedIndex >= _meetingTranscriptLanguageChoices.Count)
        {
            return;
        }

        var selectedLanguageCode = _meetingTranscriptLanguageChoices[selectedIndex].LanguageCode;
        var currentEngineId = _meetingHost.GetRuntimeSnapshot().Preferences.TranscriptEngineId;
        await ApplyTranscriptEngineSelectionAsync(currentEngineId, selectedLanguageCode).ConfigureAwait(true);
    }

    private async Task ApplyTranscriptEngineSelectionAsync(string? engineId, string? languageCode)
    {
        if (_meetingHost is null || _shuttingDownProductWindows)
        {
            return;
        }

        var updated = await _meetingHost
            .SetTranscriptEnginePreferencesAsync(engineId, languageCode)
            .ConfigureAwait(true);
        if (_shuttingDownProductWindows)
        {
            return;
        }

        RefreshMeetingsPage();
        if (!updated)
        {
            ShowMessage(
                Loc.T("Meeting transcription in progress"),
                MeetingTranscriptEngineOptions.MidMeetingLockHelperText,
                InfoBarSeverity.Informational);
        }
    }

    internal void MeetingTranscribeAgainFlyout_Opening(object sender, object e)
    {
        if (_meetingDetailView is not { } view ||
            _meetingHost is null ||
            _activeDetailSnapshot is not { } detail)
        {
            return;
        }

        var flyout = view.MeetingTranscribeAgainFlyout;
        foreach (var existing in flyout.Items.OfType<MenuFlyoutItem>())
        {
            existing.Click -= MeetingTranscribeAgainChoiceItem_Click;
        }

        flyout.Items.Clear();

        var snapshot = _meetingHost.GetRuntimeSnapshot();
        var choices = MeetingTranscriptEngineOptions.BuildTranscribeAgainChoices(
            detail.Record,
            snapshot.Preferences,
            snapshot.DictationEngine,
            snapshot.InstalledEngines ?? []);

        foreach (var choice in choices)
        {
            var item = new MenuFlyoutItem
            {
                Text = choice.Label,
                IsEnabled = choice.IsInstalled,
                Tag = choice.PersistedEngineId,
            };
            AutomationProperties.SetName(item, choice.Label);
            item.Click += MeetingTranscribeAgainChoiceItem_Click;
            flyout.Items.Add(item);
        }
    }

    private async void MeetingTranscribeAgainChoiceItem_Click(object sender, RoutedEventArgs e)
    {
        if (_meetingHost is null ||
            _activeDetailMeetingId is not { } id ||
            sender is not MenuFlyoutItem { Tag: string engineId })
        {
            return;
        }

        var queued = await _meetingHost.TranscribeAgainAsync(id, engineId).ConfigureAwait(true);
        if (queued && !_shuttingDownProductWindows && _activeDetailMeetingId == id)
        {
            RefreshMeetingsPage();
            await LoadMeetingDetailAsync(id).ConfigureAwait(true);
        }
    }

    private static void RenderMeetingDetailMetadataAndWarnings(MeetingDetailView view, MeetingRecord record)
    {
        view.MeetingDetailMetadataText.Text = MeetingFormatters.FormatDetailMetadata(record);
        var partMissing = record.State == MeetingLifecycleState.Ready && MeetingMissingParts.Lines(record).Count > 0;
        ApplySummaryChipStyle(
            view.MeetingDetailStatusChip, partMissing ? "BrandWarningChipStyle" : "BrandNeutralChipStyle");
        ApplySummaryChipStyle(
            view.MeetingDetailStatusText, partMissing ? "BrandWarningChipTextStyle" : "BrandNeutralChipTextStyle");
        var warning = MeetingFormatters.FormatTrackWarning(record);
        view.MeetingDetailTrackWarningText.Visibility = warning is not null
            ? Visibility.Visible
            : Visibility.Collapsed;
        view.MeetingDetailTrackWarningText.Text = warning ?? string.Empty;
    }

    internal void RefreshActiveMeetingDetailSummaryCard()
    {
        if (_shuttingDownProductWindows || _meetingDetailView is not { } view)
        {
            return;
        }

        if (_activeDetailSnapshot is not { } detail || detail.Record.Id != _activeDetailMeetingId)
        {
            _activeDetailSummarySettingsTarget = MeetingSummarySettingsTarget.None;
            view.MeetingGenerateSummaryButton.IsEnabled = false;
            view.MeetingSummaryReadinessPanel.Visibility = Visibility.Collapsed;
            view.MeetingSummaryStatusText.Visibility = Visibility.Collapsed;
            ShowMeetingSummaryProgress(view, writing: false, waiting: false);
            return;
        }

        RenderMeetingDetailSummaryReadiness(view, detail);
    }

    internal void MeetingSummarySettingsLinkButton_Click(object sender, RoutedEventArgs e)
    {
        if (_shuttingDownProductWindows)
        {
            return;
        }

        if (_activeDetailSummarySettingsTarget == MeetingSummarySettingsTarget.AiPolishSettings)
        {
            OpenPage("settings-ai-polish");
            return;
        }

        OpenPage("meetings");
        ScrollMeetingSummarySectionIntoView();
    }

    private void RenderMeetingDetailSummaryReadiness(
        MeetingDetailView view,
        MeetingDetailSnapshot detail)
    {
        var effectiveNotes = _meetingNotesEditor is { Status: not MeetingNotesStatus.Unreadable } notes && notes.MeetingId == detail.Record.Id
            ? view.MeetingDetailNotesBox.Text
            : detail.Notes ?? string.Empty;
        var hasExistingSummary = !string.IsNullOrWhiteSpace(detail.Summary);
        var prefs = _meetingHost?.GetRuntimeSnapshot().Preferences ?? _settings.Preferences.EffectiveMeetings;
        var card = MeetingSummaryCardPresentation.DescribeDetail(
            detail.Record,
            effectiveNotes,
            hasExistingSummary,
            BuildMeetingSummaryReadinessContext(prefs));

        _activeDetailSummarySettingsTarget = card.SettingsTarget;
        view.MeetingGenerateSummaryButton.Content = card.ButtonText;
        var writing = _meetingSummaries.IsWriting(detail.Record.Id);
        ShowMeetingSummaryProgress(view, writing, _meetingSummaries.IsWaiting(detail.Record.Id));
        view.MeetingGenerateSummaryButton.IsEnabled = !writing && card.CanWriteSummary;
        view.MeetingSummaryReadinessPanel.Visibility = card.ShowReadinessExplanation
            ? Visibility.Visible
            : Visibility.Collapsed;
        view.MeetingSummaryReadinessText.Text = card.ExplanationText;
        view.MeetingSummarySettingsLinkButton.Visibility = card.ShowSettingsAction
            ? Visibility.Visible
            : Visibility.Collapsed;
        view.MeetingSummarySettingsLinkButton.Content = card.SettingsActionText;
        if (!string.IsNullOrEmpty(card.SettingsActionText))
        {
            AutomationProperties.SetName(view.MeetingSummarySettingsLinkButton, card.SettingsActionText);
        }

        if (!card.IsReady)
        {
            view.MeetingSummaryStatusText.Visibility = Visibility.Collapsed;
        }
        else if ((_meetingSummaries.FailureFor(detail.Record.Id) ?? SavedSummaryFailure(detail.Record)) is { } failure)
        {
            view.MeetingSummaryStatusText.Text = failure;
            view.MeetingSummaryStatusText.Visibility = Visibility.Visible;
        }
        else
        {
            view.MeetingSummaryStatusText.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>A failed try as the meeting kept it, so it is still said after a restart. Ref: #904.</summary>
    private string? SavedSummaryFailure(MeetingRecord record) =>
        record.SummaryFailure is { } reason && !_meetingSummaries.IsWriting(record.Id) && _meetingHost is { } host
            ? MeetingSummaryCopy.FailureMessage(
                MeetingSummaryOutcome.Failed(reason),
                record.SummaryFailureProvider ?? host.GetRuntimeSnapshot().Preferences.SummaryProvider)
            : null;

    /// <summary>Made on the window's thread, so it reports there.</summary>
    private Progress<bool> ReportSummaryWait(Guid id, CancellationToken token) => new(waiting =>
    {
        if (!_meetingSummaries.SetWaiting(id, waiting, token) || _shuttingDownProductWindows ||
            _meetingDetailView is null || _activeDetailMeetingId != id)
        {
            return;
        }

        RefreshActiveMeetingDetailSummaryCard();
        if (waiting)
        {
            Speak(_meetingDetailView.MeetingSummaryWaitingText, MeetingSummaryCopy.WaitingForAnother);
        }
    });

    private static void ShowMeetingSummaryProgress(MeetingDetailView view, bool writing, bool waiting)
    {
        view.MeetingSummaryProgress.IsActive = writing;
        view.MeetingSummaryProgress.Visibility = writing ? Visibility.Visible : Visibility.Collapsed;
        view.MeetingSummaryWaitingText.Text = MeetingSummaryCopy.WaitingForAnother;
        view.MeetingSummaryWaitingText.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ScrollMeetingSummarySectionIntoView()
    {
        var view = _meetingsPageView;
        if (view is null || _shuttingDownProductWindows)
        {
            return;
        }

        SelectMeetingsTab("summaries");
        if (!view.MeetingSummarySection.IsLoaded || view.MeetingSummarySection.XamlRoot is null)
        {
            view.MeetingSummarySection.Loaded -= OnMeetingSummarySectionLoaded;
            view.MeetingSummarySection.Loaded += OnMeetingSummarySectionLoaded;
            return;
        }

        EnqueueBringMeetingSummaryIntoView(view);
    }

    private void OnMeetingSummarySectionLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
        {
            element.Loaded -= OnMeetingSummarySectionLoaded;
        }

        if (_shuttingDownProductWindows || _meetingsPageView is not { } view)
        {
            return;
        }

        EnqueueBringMeetingSummaryIntoView(view);
    }

    private void EnqueueBringMeetingSummaryIntoView(MeetingsPageView view)
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_shuttingDownProductWindows ||
                !ReferenceEquals(_meetingsPageView, view) ||
                view.MeetingsPage.Visibility != Visibility.Visible ||
                view.MeetingSummarySection.XamlRoot is null)
            {
                return;
            }

            view.MeetingSummarySection.StartBringIntoView(new BringIntoViewOptions
            {
                AnimationDesired = _animationsEnabled,
                VerticalAlignmentRatio = 0.25,
            });
            view.MeetingSummaryChangeButton.Focus(FocusState.Programmatic);
        });
    }
}
