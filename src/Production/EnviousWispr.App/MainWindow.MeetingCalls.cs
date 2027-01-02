using EnviousWispr.Core.Localization;
using System.Runtime.CompilerServices;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>EnviousMeet call-detection preferences, mute following status, storage clarity, live words pane, and overlay call prompt actions.</summary>
public sealed partial class MainWindow
{
    private TextBlock? MeetingMuteStatusText => _meetingsPageView?.MeetingMuteStatusText;
    private TextBlock? MeetingsPermissionMicText => _meetingsPageView?.MeetingsPermissionMicText;

    private MeetingMuteFollowSnapshot? _meetingMuteFollowSnapshot;
    private bool _hasUatMeetingMuteOverride;

    /// <summary>Notifies the background mute-follow coordinator immediately when "Leave my voice out when I'm muted" changes.</summary>
    public Action? NotifyMeetingMuteFollowPreferencesChanged { get; set; }

    private void OnMeetingHostLiveWordsUpdated() =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_shuttingDownProductWindows)
            {
                return;
            }

            RefreshMeetingLiveWordsPanel();
            RefreshMeetingDetailLiveWords();
        });

    private void RefreshMeetingCallsAndLiveWords(MeetingRuntimeSnapshot snapshot)
    {
        var view = _meetingsPageView;
        if (view is null)
        {
            return;
        }

        UpdateCallDetectionControls(snapshot.Preferences.CallDetectionMode);
        ShowRecordingOverlayMode(snapshot.Preferences.RecordingOverlayMode);
        ShowCallApps(view, snapshot.Preferences);
        SyncFollowCallMuteSwitch(view, snapshot.Preferences.FollowCallMuteInMeetings);
        RefreshMeetingMuteStatusBadge(view, snapshot);
        RefreshMeetingLiveWordsPanel(snapshot);
    }

    private void SyncFollowCallMuteSwitch(Pages.MeetingsPageView view, bool followCallMuteInMeetings)
    {
        var previousUpdating = _isUpdatingMeetingControls;
        _isUpdatingMeetingControls = true;
        try
        {
            view.FollowCallMuteSwitch.IsOn = followCallMuteInMeetings;
        }
        finally
        {
            _isUpdatingMeetingControls = previousUpdating;
        }
    }

    private void RefreshMeetingMuteStatusBadge(Pages.MeetingsPageView view, MeetingRuntimeSnapshot snapshot)
    {
        if (!snapshot.Preferences.FollowCallMuteInMeetings)
        {
            RenderMeetingMuteStatusBadge(view, null);
            return;
        }

        if (_hasUatMeetingMuteOverride || snapshot.IsRecording)
        {
            RenderMeetingMuteStatusBadge(view, _meetingMuteFollowSnapshot);
            return;
        }

        RenderMeetingMuteStatusBadge(view, null);
    }

    public void ApplyUatMeetingMuteFollowStatus(MeetingMuteFollowSnapshot snapshot)
    {
        _hasUatMeetingMuteOverride = true;
        SetMeetingMuteFollowStatus(snapshot);
    }

    public void SetMeetingMuteFollowStatus(MeetingMuteFollowSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (_hasUatMeetingMuteOverride &&
            _meetingMuteFollowSnapshot is { State: MeetingMuteFollowState.Muted or MeetingMuteFollowState.Unmuted or MeetingMuteFollowState.CannotSee } &&
            snapshot.State is MeetingMuteFollowState.Checking or MeetingMuteFollowState.Unbound)
        {
            return;
        }

        _meetingMuteFollowSnapshot = snapshot;
        var view = _meetingsPageView;
        if (view is null || _shuttingDownProductWindows)
        {
            return;
        }

        var allowBadge = _meetingHost?.GetRuntimeSnapshot().Preferences.FollowCallMuteInMeetings ?? true;
        RenderMeetingMuteStatusBadge(view, allowBadge ? snapshot : null);
    }

    private void RenderMeetingMuteStatusBadge(
        Pages.MeetingsPageView view,
        MeetingMuteFollowSnapshot? snapshot)
    {
        if (MeetingMuteStatusText is null)
        {
            return;
        }

        var badgeText = snapshot is null ? null : MeetingMuteCopy.FormatStatusBadge(snapshot.State);
        if (string.IsNullOrEmpty(badgeText))
        {
            view.MeetingMuteStatusBadge.Visibility = Visibility.Collapsed;
            SetLiveVisibility(MeetingMuteStatusText, Visibility.Collapsed);
            UpdateMeetingsActiveBannerVisibility(view, _meetingHost?.GetRuntimeSnapshot().IsRecording == true);
            return;
        }

        var (chipStyleKey, textStyleKey) = snapshot!.State switch
        {
            MeetingMuteFollowState.Muted => ("BrandWarningChipStyle", "BrandWarningChipTextStyle"),
            MeetingMuteFollowState.Unmuted or MeetingMuteFollowState.Checking => ("BrandSuccessChipStyle", "BrandSuccessChipTextStyle"),
            _ => ("BrandNeutralChipStyle", "BrandNeutralChipTextStyle"),
        };

        ApplyMeetingChipStyle(view.MeetingMuteStatusBadge, chipStyleKey);
        ApplyMeetingChipStyle(MeetingMuteStatusText, textStyleKey);
        view.MeetingMuteStatusBadge.Visibility = Visibility.Visible;
        if (MeetingMuteStatusText.Visibility != Visibility.Visible)
        {
            SetLiveText(MeetingMuteStatusText, badgeText);
            SetLiveVisibility(MeetingMuteStatusText, Visibility.Visible);
        }
        else
        {
            SetLiveText(MeetingMuteStatusText, badgeText);
        }
        UpdateMeetingsActiveBannerVisibility(view, _meetingHost?.GetRuntimeSnapshot().IsRecording == true);
    }

    private static void ApplyMeetingChipStyle(FrameworkElement element, string resourceKey)
    {
        if (Application.Current?.Resources is { } resources &&
            resources.TryGetValue(resourceKey, out var value) &&
            value is Style style)
        {
            element.Style = style;
        }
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

        var modeHint = mode switch
        {
            MeetingCallDetectionMode.Ask =>
                Loc.T("Shows a prompt when Zoom, Teams, Google Meet, Slack, Webex, Discord, or an app you added uses your microphone."),
            MeetingCallDetectionMode.AutoStart =>
                Loc.T("Starts and stops EnviousMeet by itself for a call. When it cannot tell that it is a call, it asks first."),
            _ => Loc.T("Manual recording only. Microphone activity in call apps is not monitored."),
        };
        view.CallDetectionModeHintText.Text = modeHint;
    }

    private void ShowRecordingOverlayMode(MeetingOverlayMode mode)
    {
        if (_meetingsPageView is { } view)
        {
            ApplySegmentButtonState(view.RecordingOverlayMaxStealthButton, mode == MeetingOverlayMode.MaxStealth);
            ApplySegmentButtonState(view.RecordingOverlayFloatingPillButton, mode == MeetingOverlayMode.FloatingPill);
            ApplySegmentButtonState(view.RecordingOverlayNotesButton, mode == MeetingOverlayMode.NotesOverlay);
        }
    }

    internal async Task SaveRecordingOverlayModeAsync(MeetingOverlayMode mode)
    {
        if (_isUpdatingMeetingControls || _meetingHost is null || _shuttingDownProductWindows)
        {
            return;
        }

        ShowRecordingOverlayMode(mode);
        await _meetingHost.SaveMeetingPreferencesAsync(p => p with { RecordingOverlayMode = mode })
            .ConfigureAwait(true);
        if (_meetingHost is { } host && !_shuttingDownProductWindows)
        {
            ShowRecordingOverlayMode(host.GetRuntimeSnapshot().Preferences.RecordingOverlayMode); // a refused save
        }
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
        UpdateMeetingsActiveBannerVisibility(view, current.IsRecording);
        if (!showPanel)
        {
            return;
        }

        ShowLiveWords(view.MeetingsLiveWordsScroll, view.MeetingsLiveWordsText, current, _meetingHost.GetLiveWordsText());
    }

    /// <summary>The live words and the running time on the shown meeting's own page.</summary>
    private void RefreshMeetingDetailLiveWords(MeetingRuntimeSnapshot? snapshot = null)
    {
        if (_shuttingDownProductWindows || _meetingHost is null || !IsMeetingDetailPageLoaded ||
            _meetingDetailView is not { } view ||
            _activeDetailSnapshot?.Record is not { } record || record.Id != _activeDetailMeetingId)
        {
            return;
        }

        var current = snapshot ?? _meetingHost.GetRuntimeSnapshot();
        if (current.IsRecording && current.ActiveMeetingId == record.Id)
        {
            view.MeetingDetailMetadataText.Text = MeetingFormatters.FormatDetailMetadata(record, current.Elapsed);
        }

        var words = _meetingHost.GetLiveWordsText();
        var show = MeetingLiveWordsCard.For(
            record, _meetingHost.LiveWordsMeetingId, current.Preferences.LiveWordsEnabled, words);
        var shown = show != MeetingLiveWordsShow.Hidden;
        view.MeetingDetailLiveWordsCard.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (shown)
        {
            ApplyMeetingChipStyle(
                view.MeetingDetailLiveWordsText,
                show == MeetingLiveWordsShow.Live ? "BrandBodyStyle" : "BrandHelperStyle");
            ShowLiveWords(view.MeetingDetailLiveWordsScroll, view.MeetingDetailLiveWordsText, current, words);
        }
    }

    private sealed class LiveWordsFollow
    {
        public Guid? MeetingId { get; set; }
        public bool On { get; set; } = true;
    }

    private readonly ConditionalWeakTable<ScrollViewer, LiveWordsFollow> _followedLiveWords = new();

    private void ShowLiveWords(ScrollViewer scroll, TextBlock block, MeetingRuntimeSnapshot current, string words)
    {
        if (!_followedLiveWords.TryGetValue(scroll, out var follow))
        {
            follow = new LiveWordsFollow();
            _followedLiveWords.Add(scroll, follow);
            FollowNewestWords(scroll, block, follow);
        }

        // Scrolling up in one meeting says nothing about the next.
        if (follow.MeetingId != _meetingHost?.LiveWordsMeetingId)
        {
            follow.MeetingId = _meetingHost?.LiveWordsMeetingId;
            follow.On = true;
        }

        var text = !string.IsNullOrWhiteSpace(words)
            ? words
            : current.IsLiveWordsAvailable
                ? MeetingCaptureCopy.ListeningForWords(current.CallSoundWanted)
                : Loc.T("Live words need a Live Preview model. Download one in EnviousMeet, Transcription. Audio is still saved and transcribed when you stop.");
        // Setting the same text again would drop what the reader has selected.
        if (block.Text != text)
        {
            block.Text = text;
        }
    }

    /// <summary>Keeps the newest words in view unless the reader has scrolled up.</summary>
    private static void FollowNewestWords(ScrollViewer scroll, TextBlock block, LiveWordsFollow follow)
    {
        var offset = 0d;
        scroll.ViewChanged += (_, _) =>
        {
            // Only a move says where the reader is: words arriving below do not.
            if (scroll.VerticalOffset != offset)
            {
                offset = scroll.VerticalOffset;
                follow.On = scroll.ScrollableHeight - offset <= 24;
            }
        };
        // After layout, so it also works for a page that was hidden when the words arrived.
        block.SizeChanged += (_, _) =>
        {
            if (follow.On)
            {
                scroll.ChangeView(null, scroll.ScrollableHeight, null, disableAnimation: true);
            }
        };
    }

    internal async void FollowCallMuteSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingMeetingControls || _meetingHost is null || _shuttingDownProductWindows)
        {
            return;
        }

        var isOn = _meetingsPageView?.FollowCallMuteSwitch.IsOn ?? true;
        if (_meetingsPageView is { } view)
        {
            RenderMeetingMuteStatusBadge(
                view,
                isOn && (_hasUatMeetingMuteOverride || _meetingHost.GetRuntimeSnapshot().IsRecording)
                    ? _meetingMuteFollowSnapshot
                    : null);
        }

        await _meetingHost.SaveMeetingPreferencesAsync(p => p with { FollowCallMuteInMeetings = isOn })
            .ConfigureAwait(true);
        NotifyMeetingMuteFollowPreferencesChanged?.Invoke();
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
        if (_meetingsPageView is { } view && !_shuttingDownProductWindows)
        {
            // Off pauses the switches on the Call Apps tab.
            ShowCallApps(view, _meetingHost.GetRuntimeSnapshot().Preferences);
        }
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

    /// <summary>The last warning a meeting put in the pill, so its own next notice may replace it.</summary>
    private DictationStatus? _meetingWarning;

    /// <summary>Says something about the recording in the pill, unless a dictation or a preview has it.</summary>
    /// <param name="warning">Something stopped being recorded or saved: the amber sign.</param>
    public bool TryShowMeetingNotice(string text, bool warning, PillAction? action = null)
    {
        if (_overlayWindow.IsPreviewVisible ||
            (_overlayWindow.IsActiveNonPreview &&
                !_overlayWindow.IsShowingAdvisory &&
                !_overlayWindow.IsShowingMeetingCallCard &&
                !(_meetingWarning is not null && _overlayWindow.ShownStatus == _meetingWarning)))
        {
            return false;
        }

        var notice = warning ? DictationStatus.LastingWarning(text, action) : DictationStatus.Advisory(text, action);
        _meetingWarning = warning ? notice : null;
        _overlayWindow.ShowState(notice);
        return true;
    }

    /// <summary>The recording page's warning line, and the grey line above it while one is showing.</summary>
    private static void ApplyMeetingCaptureWarning(Pages.MeetingsPageView view, MeetingRuntimeSnapshot snapshot)
    {
        var warning = !snapshot.IsRecording
            ? null
            : MeetingCaptureCopy.Warning(snapshot.CaptureHealth ?? MeetingCaptureHealth.Fine, snapshot.CallSoundWanted)
                ?? (snapshot.UsedMicOnlyFallback
                    ? Loc.T("Call audio loopback is unavailable on this device; recording microphone track only.")
                    : null);
        view.MeetingsWarningText.Visibility = warning is null ? Visibility.Collapsed : Visibility.Visible;
        view.MeetingsWarningText.Text = warning ?? string.Empty;
        if (warning is not null)
        {
            view.MeetingsStatusSubtitleText.Text = MeetingCaptureCopy.SubtitleWhileWarning;
        }
    }

    /// <summary>Says once that a recording started by itself. A busy pill keeps what it shows.</summary>
    public bool TryShowMeetingCallNote(string? appName)
    {
        if (_overlayWindow.IsPreviewVisible ||
            (_overlayWindow.IsActiveNonPreview && !_overlayWindow.IsShowingMeetingCallCard))
        {
            return false;
        }

        _overlayWindow.ShowState(DictationStatus.MeetingCallNote(appName));
        return true;
    }

    public bool TryShowMeetingCallEndCountdownCard(string? appName, int remainingSeconds, bool isQuietCheck = false)
    {
        if (_overlayWindow.IsPreviewVisible ||
            (_overlayWindow.IsActiveNonPreview && !_overlayWindow.IsShowingMeetingCallCard))
        {
            return false;
        }

        _overlayWindow.ShowState(DictationStatus.MeetingCallEndCountdown(appName, remainingSeconds, isQuietCheck));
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

    internal void MeetingsTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            SelectMeetingsTab(tag);
        }
    }

    internal void GoToMeetingsGeneralTabButton_Click(object sender, RoutedEventArgs e) =>
        SelectMeetingsTab("general");

    internal void SelectMeetingsTab(string tabKey)
    {
        var view = _meetingsPageView;
        if (view is null)
        {
            return;
        }

        var normalized = tabKey is "general" or "models" or "summaries" or "call-apps" or "note-apps" or "permissions"
            ? tabKey
            : "general";

        var active = (Style)Application.Current.Resources["BrandTopTabActiveButtonStyle"];
        var normal = (Style)Application.Current.Resources["BrandTopTabButtonStyle"];
        ApplyChosenState(view.MeetingsTabGeneral, normalized == "general", active, normal);
        ApplyChosenState(view.MeetingsTabModels, normalized == "models", active, normal);
        ApplyChosenState(view.MeetingsTabSummaries, normalized == "summaries", active, normal);
        ApplyChosenState(view.MeetingsTabCallApps, normalized == "call-apps", active, normal);
        ApplyChosenState(view.MeetingsTabNoteApps, normalized == "note-apps", active, normal);
        ApplyChosenState(view.MeetingsTabPermissions, normalized == "permissions", active, normal);

        view.MeetingsPanelGeneral.Visibility = normalized == "general" ? Visibility.Visible : Visibility.Collapsed;
        view.MeetingsPanelModels.Visibility = normalized == "models" ? Visibility.Visible : Visibility.Collapsed;
        view.MeetingsPanelSummaries.Visibility = normalized == "summaries" ? Visibility.Visible : Visibility.Collapsed;
        view.MeetingsPanelCallApps.Visibility = normalized == "call-apps" ? Visibility.Visible : Visibility.Collapsed;
        view.MeetingsPanelNoteApps.Visibility = normalized == "note-apps" ? Visibility.Visible : Visibility.Collapsed;
        view.MeetingsPanelPermissions.Visibility = normalized == "permissions" ? Visibility.Visible : Visibility.Collapsed;

        ApplyResponsiveTabStripLayout(view.MeetingsTabStrip);
        if (normalized == "permissions")
        {
            RefreshMeetingsPermissionsUi();
        }
        else if (normalized == "note-apps")
        {
            RefreshNoteAppsTab();
        }
        else if (normalized == "summaries")
        {
            MeetingSummariesShown();
        }
    }

    private void RefreshMeetingsPermissionsUi()
    {
        if (_meetingsPageView is not { } view || MeetingsPermissionMicText is null)
        {
            return;
        }

        if (_latestMicrophoneReadiness is not { } readiness)
        {
            SetLiveRegion(MeetingsPermissionMicText, Loc.T("Checking..."), Visibility.Visible);
            return;
        }

        var rowState = PermissionRowPresentation.ForSettingsMicrophone(
            readiness,
            _latestMicrophoneConsent);
        // The badge says it all while the microphone works; words only when something needs doing.
        SetLiveRegion(
            MeetingsPermissionMicText,
            MeetingCaptureCopy.MicrophoneStatus(readiness, _latestMicrophoneConsent),
            rowState.ShowAllowedBadge && readiness.IsReady ? Visibility.Collapsed : Visibility.Visible);
        view.MeetingsPermissionMicAllowedBadge.Visibility = rowState.ShowAllowedBadge
            ? Visibility.Visible
            : Visibility.Collapsed;
        view.MeetingsPermissionOpenMicButton.Content = rowState.ActionLabel;
        view.MeetingsPermissionOpenMicButton.Visibility = rowState.ShowActionButton
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private static void UpdateMeetingsActiveBannerVisibility(Pages.MeetingsPageView view, bool isRecording)
    {
        var show = isRecording
            || view.MeetingMuteStatusBadge.Visibility == Visibility.Visible
            || view.MeetingsWarningText.Visibility == Visibility.Visible
            || view.MeetingsLiveWordsPanel.Visibility == Visibility.Visible;
        view.MeetingsActiveRecordingBanner.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }
}
