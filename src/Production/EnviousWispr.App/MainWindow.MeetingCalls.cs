using System.Runtime.InteropServices;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using Microsoft.UI.Xaml;

namespace EnviousWispr.App;

/// <summary>EnviousMeet call-detection preferences, live words pane, and overlay call prompt actions.</summary>
public sealed partial class MainWindow
{
    private void OnMeetingHostLiveWordsUpdated() =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_shuttingDownProductWindows)
            {
                return;
            }

            RefreshMeetingLiveWordsPanel();
        });

    private void RefreshMeetingCallsAndLiveWords(MeetingRuntimeSnapshot snapshot)
    {
        var view = _meetingsPageView;
        if (view is null)
        {
            return;
        }

        UpdateCallDetectionControls(snapshot.Preferences.CallDetectionMode);
        RefreshMeetingLiveWordsPanel(snapshot);
    }

    private void UpdateCallDetectionControls(MeetingCallDetectionMode mode)
    {
        var view = _meetingsPageView;
        if (view is null)
        {
            return;
        }

        ApplySegmentButtonState(view.CallDetectionOffButton, mode == MeetingCallDetectionMode.Off);
        ApplySegmentButtonState(view.CallDetectionAskButton, mode == MeetingCallDetectionMode.Ask);
        ApplySegmentButtonState(view.CallDetectionAutoStartButton, mode == MeetingCallDetectionMode.AutoStart);

        view.CallDetectionModeHintText.Text = mode switch
        {
            MeetingCallDetectionMode.Ask =>
                "Shows a prompt when Zoom, Teams, Google Meet, Slack, Webex, or Discord uses your microphone.",
            MeetingCallDetectionMode.AutoStart =>
                "Starts and stops EnviousMeet automatically when a call uses your microphone.",
            _ => "Manual recording only. Microphone activity in call apps is not monitored.",
        };
    }

    private void RefreshMeetingLiveWordsPanel(MeetingRuntimeSnapshot? snapshot = null)
    {
        var view = _meetingsPageView;
        if (view is null || _meetingHost is null)
        {
            return;
        }

        var current = snapshot ?? _meetingHost.GetRuntimeSnapshot();
        var showPanel = current.IsRecording && current.Preferences.LiveWordsEnabled;
        view.MeetingsLiveWordsPanel.Visibility = showPanel ? Visibility.Visible : Visibility.Collapsed;
        if (!showPanel)
        {
            return;
        }

        var liveText = _meetingHost.GetLiveWordsText();
        view.MeetingsLiveWordsText.Text = string.IsNullOrWhiteSpace(liveText)
            ? (current.IsLiveWordsAvailable
                ? "Listening for speech from your mic and call audio..."
                : "Live words require a local Live Preview model in Speech Engine settings. Audio is still saved and transcribed when you stop.")
            : liveText;
        if (view.MeetingsLiveWordsScroll.XamlRoot is not null)
        {
            try
            {
                view.MeetingsLiveWordsScroll.UpdateLayout();
                view.MeetingsLiveWordsScroll.ChangeView(
                    horizontalOffset: null,
                    verticalOffset: view.MeetingsLiveWordsScroll.ScrollableHeight,
                    zoomFactor: null,
                    disableAnimation: true);
            }
            catch (COMException)
            {
            }
        }
    }

    internal async void LiveWordsDuringMeetingsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingMeetingControls || _meetingHost is null)
        {
            return;
        }

        var isOn = _meetingsPageView?.LiveWordsDuringMeetingsToggle.IsOn ?? true;
        await _meetingHost.SaveMeetingPreferencesAsync(p => p with { LiveWordsEnabled = isOn })
            .ConfigureAwait(true);
        RefreshMeetingLiveWordsPanel();
    }

    internal void CallDetectionOffButton_Click(object sender, RoutedEventArgs e) =>
        _ = SaveCallDetectionModeAsync(MeetingCallDetectionMode.Off);

    internal void CallDetectionAskButton_Click(object sender, RoutedEventArgs e) =>
        _ = SaveCallDetectionModeAsync(MeetingCallDetectionMode.Ask);

    internal void CallDetectionAutoStartButton_Click(object sender, RoutedEventArgs e) =>
        _ = SaveCallDetectionModeAsync(MeetingCallDetectionMode.AutoStart);

    private async Task SaveCallDetectionModeAsync(MeetingCallDetectionMode mode)
    {
        if (_isUpdatingMeetingControls || _meetingHost is null || _shuttingDownProductWindows)
        {
            return;
        }

        UpdateCallDetectionControls(mode);
        await _meetingHost.SaveMeetingPreferencesAsync(p => p with { CallDetectionMode = mode })
            .ConfigureAwait(true);
    }

    public bool TryShowMeetingCallAskCard(string? appName)
    {
        if (_overlayWindow.IsPreviewVisible ||
            (_overlayWindow.IsActiveNonPreview && !_overlayWindow.IsShowingMeetingCallCard))
        {
            return false;
        }

        _overlayWindow.ShowState(DictationStatus.MeetingCallAsk(appName));
        return true;
    }

    public bool TryShowMeetingCallEndCountdownCard(string? appName, int remainingSeconds)
    {
        if (_overlayWindow.IsPreviewVisible ||
            (_overlayWindow.IsActiveNonPreview && !_overlayWindow.IsShowingMeetingCallCard))
        {
            return false;
        }

        _overlayWindow.ShowState(DictationStatus.MeetingCallEndCountdown(appName, remainingSeconds));
        return true;
    }

    public bool DismissMeetingCallCardIfVisible() =>
        _overlayWindow.IsShowingMeetingCallCard && _overlayWindow.DismissNonPreviewCard();

    private void InvokeStartDetectedMeetingAction() =>
        _ = _meetingHost?.StartDetectedMeetingFromPromptAsync();

    private void InvokeDismissMeetingCallPromptAction() =>
        _meetingHost?.DismissDetectedCallPrompt();

    private void InvokeStopDetectedMeetingNowAction() =>
        _ = _meetingHost?.StopDetectedMeetingFromCountdownAsync();

    private void InvokeKeepDetectedMeetingRecordingAction() =>
        _meetingHost?.KeepDetectedMeetingRecording();
}
