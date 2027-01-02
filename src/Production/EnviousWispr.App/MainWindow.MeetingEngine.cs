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

/// <summary>EnviousMeet summary disclosure, readiness cards, and re-transcription menu.</summary>
public sealed partial class MainWindow
{
    private MeetingSummarySettingsTarget _activeDetailSummarySettingsTarget;

    private void RefreshMeetingTranscriptEngineControls(MeetingRuntimeSnapshot snapshot)
    {
        if (_meetingsPageView is null)
        {
            return;
        }

        RefreshMeetingTranscriptionTab(snapshot);
        RenderMeetingSummaries();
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
        var view = _meetingsPageView?.MeetingsPanelSummaries;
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

        if (_shuttingDownProductWindows || _meetingsPageView?.MeetingsPanelSummaries is not { } view)
        {
            return;
        }

        EnqueueBringMeetingSummaryIntoView(view);
    }

    private void EnqueueBringMeetingSummaryIntoView(MeetingSummariesView view)
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_shuttingDownProductWindows ||
                !ReferenceEquals(_meetingsPageView?.MeetingsPanelSummaries, view) ||
                _meetingsPageView?.MeetingsPage.Visibility != Visibility.Visible ||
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
