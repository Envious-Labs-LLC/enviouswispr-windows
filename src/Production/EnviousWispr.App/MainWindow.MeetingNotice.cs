using EnviousWispr.App.Services;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>The recording notice: the card on EnviousMeet General, the window banner and the refused start by hand.</summary>
public sealed partial class MainWindow
{
    /// <summary>Whether the notice card offers "Record a meeting", because a start by hand led here.</summary>
    private bool _offerStartFromRecordingNotice;

    /// <summary>A start by hand was refused: open the notice and offer the start beside it.</summary>
    internal void ShowRecordingNoticeForHandStart()
    {
        _offerStartFromRecordingNotice = true;
        OpenPage("meetings", "general");
        RefreshRecordingNotice();
        ShowMessage(MeetingRecordingNotice.RefusedTitle, MeetingRecordingNotice.HandStartBody, InfoBarSeverity.Warning);
    }

    /// <summary>The window-wide banner and the card on EnviousMeet General.</summary>
    private void RefreshRecordingNotice()
    {
        if (_meetingHost is null)
        {
            return;
        }

        var snapshot = _meetingHost.GetRuntimeSnapshot();
        var prefs = snapshot.Preferences;
        _offerStartFromRecordingNotice &= !snapshot.IsRecording;
        MeetingNoticeBanner.IsOpen = MeetingRecordingNotice.NeedsAttention(prefs);
        if (_meetingsPageView is not { } view)
        {
            return;
        }

        var wasUpdating = _isUpdatingMeetingControls;
        _isUpdatingMeetingControls = true;
        view.MeetingsRecordingNoticeCheckBox.IsChecked = prefs.RecordingNoticeAccepted;
        view.MeetingsRecordingNoticeCheckBox.Visibility = prefs.RecordingNoticeAccepted
            ? Visibility.Collapsed
            : Visibility.Visible;
        _isUpdatingMeetingControls = wasUpdating;
        view.MeetingsRecordingNoticeStartButton.Visibility = _offerStartFromRecordingNotice
            ? Visibility.Visible
            : Visibility.Collapsed;
        view.MeetingsRecordingNoticeStartButton.IsEnabled = prefs.RecordingNoticeAccepted;
    }

    /// <summary>Ticking only records the acceptance. It never starts a recording.</summary>
    internal async void MeetingsRecordingNoticeCheckBox_Checked(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingMeetingControls || _meetingHost is null || _shuttingDownProductWindows)
        {
            return;
        }

        await _meetingHost.SaveMeetingPreferencesAsync(p => p with { RecordingNoticeAccepted = true })
            .ConfigureAwait(true);
        RefreshRecordingNotice();
        if (!_meetingHost.GetRuntimeSnapshot().Preferences.RecordingNoticeAccepted)
        {
            // The box has unticked itself; say why.
            ShowSettingsRefusal(SettingsSaveRefusal.StorageUnavailable);
            return;
        }

        // The refusal that sent the person here has been answered.
        if (OperationInfoBar.Title == MeetingRecordingNotice.RefusedTitle)
        {
            OperationInfoBar.IsOpen = false;
        }

        if (_offerStartFromRecordingNotice)
        {
            // The box has just gone; keep the keyboard on what comes next.
            _meetingsPageView?.MeetingsRecordingNoticeStartButton.Focus(FocusState.Programmatic);
        }
    }

    internal async void MeetingsRecordingNoticeStartButton_Click(object sender, RoutedEventArgs e)
    {
        _offerStartFromRecordingNotice = false;
        RefreshRecordingNotice();
        if (_meetingHost?.GetRuntimeSnapshot().IsRecording == false)
        {
            await ToggleMeetingRecordingFromUiAsync().ConfigureAwait(true);
        }
    }

    private void MeetingNoticeBannerButton_Click(object sender, RoutedEventArgs e) =>
        OpenPage("meetings", "general");
}
