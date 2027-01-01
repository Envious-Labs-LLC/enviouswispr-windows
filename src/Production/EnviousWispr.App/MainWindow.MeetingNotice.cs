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

    /// <summary>What the banner says about a start that was just refused, until the box is ticked.</summary>
    private string? _refusedStartBody;

    /// <summary>A refused start takes over the one banner, so the window never stacks two about the notice.</summary>
    internal void ShowRecordingNoticeRefusal(string body)
    {
        _refusedStartBody = body;
        // Reopened so a screen reader announces the refusal even when the standing banner was already up.
        MeetingNoticeBanner.IsOpen = false;
        RefreshRecordingNotice();
    }

    /// <summary>Whether the page showing is EnviousMeet, whose General tab holds the box "below" the banner.</summary>
    private bool _onMeetingsPage;

    /// <summary>Gives the banner the same left and right edges as the page under it, and words that fit that page.</summary>
    private void AlignRecordingNoticeBanner(bool isHistoryPage, bool isMeetingsPage)
    {
        _onMeetingsPage = isMeetingsPage;
        RefreshRecordingNotice();
        // History is centred between two 24px margins; every other page starts at the left and keeps 16px clear.
        MeetingNoticeBannerFrame.Margin = isHistoryPage ? new Thickness(0, 12, 0, 0) : new Thickness(28, 12, 28, 0);
        var pageWidth = (double)Application.Current.Resources["BrandFluentPageMaxWidth"];
        MeetingNoticeBannerColumn.MaxWidth = isHistoryPage ? double.PositiveInfinity : pageWidth;
        MeetingNoticeBanner.MaxWidth = isHistoryPage ? pageWidth : double.PositiveInfinity;
        MeetingNoticeBanner.Margin = isHistoryPage ? new Thickness(24, 0, 24, 0) : new Thickness(0, 0, 16, 0);
    }

    /// <summary>A start by hand was refused: open the notice and offer the start beside it.</summary>
    internal void ShowRecordingNoticeForHandStart()
    {
        _offerStartFromRecordingNotice = true;
        OpenPage("meetings", "general");
        ShowRecordingNoticeRefusal(MeetingRecordingNotice.HandStartBody);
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
        _refusedStartBody = prefs.RecordingNoticeAccepted ? null : _refusedStartBody;
        // With the box on screen there is nowhere to send anybody, so the button goes.
        var boxIsOnScreen = _onMeetingsPage && _meetingsPageView?.MeetingsPanelGeneral.Visibility == Visibility.Visible;
        MeetingNoticeBannerButton.Visibility = boxIsOnScreen ? Visibility.Collapsed : Visibility.Visible;
        MeetingNoticeBanner.Title = _refusedStartBody is null ? MeetingRecordingNotice.BannerTitle : MeetingRecordingNotice.RefusedTitle;
        MeetingNoticeBanner.Message = _refusedStartBody is null ? MeetingRecordingNotice.BannerBody
            : boxIsOnScreen ? _refusedStartBody
            : MeetingRecordingNotice.AutoStartBody;
        var show = _refusedStartBody is not null || MeetingRecordingNotice.NeedsAttention(prefs);
        // A closed bar still takes its margin, so the whole row goes with it.
        MeetingNoticeBannerFrame.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        MeetingNoticeBanner.IsOpen = show;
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

        var modeBefore = _meetingHost.GetRuntimeSnapshot().Preferences.CallDetectionMode;
        await _meetingHost.SaveMeetingPreferencesAsync(MeetingRecordingNotice.Accept).ConfigureAwait(true);
        RefreshRecordingNotice();
        var saved = _meetingHost.GetRuntimeSnapshot().Preferences;
        if (!saved.RecordingNoticeAccepted)
        {
            // The box has unticked itself; say why.
            ShowSettingsRefusal(SettingsSaveRefusal.StorageUnavailable);
            return;
        }

        if (saved.CallDetectionMode != modeBefore && _meetingsPageView is { } view)
        {
            // Accepting switched call detection on: show it on this page, and say it.
            UpdateCallDetectionControls(saved.CallDetectionMode);
            Speak(view.CallDetectionAskButton, view.CallDetectionModeHintText.Text);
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
