using EnviousWispr.App.Pages;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>EnviousMeet transcript engine &amp; language selection, mid-meeting lock, and re-transcription engine menu.</summary>
public sealed partial class MainWindow
{
    private IReadOnlyList<MeetingTranscriptEngineChoiceItem> _meetingTranscriptEngineChoices = [];
    private IReadOnlyList<MeetingTranscriptLanguageChoiceItem> _meetingTranscriptLanguageChoices = [];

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
            snapshot.IsParakeetInstalled,
            snapshot.IsWhisperInstalled);
        var effectiveEngine = MeetingTranscriptEngineOptions.ResolveEffectiveEngineForSettings(
            prefs,
            snapshot.DictationEngine);
        var languageOptions = MeetingTranscriptEngineOptions.BuildLanguageOptions(effectiveEngine);

        _isUpdatingMeetingControls = true;
        try
        {
            _meetingTranscriptEngineChoices = engineOptions;
            view.MeetingTranscriptEngineComboBox.ItemsSource = engineOptions.Select(item => item.Label).ToArray();
            view.MeetingTranscriptEngineComboBox.SelectedIndex = MeetingTranscriptEngineOptions.IndexForEngineSelection(
                engineOptions,
                prefs.TranscriptEngineId);
            view.MeetingTranscriptEngineComboBox.IsEnabled = !isLockedMidMeeting;
            view.MeetingTranscriptEngineHelperText.Text = MeetingTranscriptEngineOptions.FormatEngineHelperText(
                prefs,
                snapshot.DictationEngine,
                snapshot.IsParakeetInstalled,
                snapshot.IsWhisperInstalled,
                isLockedMidMeeting);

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
    }

    internal async void MeetingTranscriptEngineComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingMeetingControls || _meetingHost is null || _meetingsPageView is null)
        {
            return;
        }

        var selectedIndex = _meetingsPageView.MeetingTranscriptEngineComboBox.SelectedIndex;
        if (selectedIndex < 0 || selectedIndex >= _meetingTranscriptEngineChoices.Count)
        {
            return;
        }

        var selectedEngineId = _meetingTranscriptEngineChoices[selectedIndex].EngineId;
        var currentLanguageCode = _meetingHost.GetRuntimeSnapshot().Preferences.TranscriptLanguageCode;
        await ApplyTranscriptEngineSelectionAsync(selectedEngineId, currentLanguageCode).ConfigureAwait(true);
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
                "Meeting transcription in progress",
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
            snapshot.IsParakeetInstalled,
            snapshot.IsWhisperInstalled);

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
        var warning = MeetingFormatters.FormatTrackWarning(record);
        view.MeetingDetailTrackWarningText.Visibility = warning is not null
            ? Visibility.Visible
            : Visibility.Collapsed;
        view.MeetingDetailTrackWarningText.Text = warning ?? string.Empty;
    }
}
