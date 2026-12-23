using System.Globalization;
using EnviousWispr.App.Services;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace EnviousWispr.App;

/// <summary>EnviousMeet workspace, detail viewer, mixed playback, notes auto-save, summaries, and exports.</summary>
public sealed partial class MainWindow
{
    private IMeetingUiHost? _meetingHost;
    private DispatcherTimer? _meetingElapsedTimer;
    private DispatcherTimer? _meetingNotesSaveTimer;
    private Guid? _activeDetailMeetingId;
    private MeetingDetailSnapshot? _activeDetailSnapshot;
    private string? _activeDetailMixWavPath;
    private bool _isUpdatingMeetingControls;
    private bool _isUpdatingMeetingSlider;
    private bool _isGeneratingMeetingSummary;
    private bool _notesDirty;

    public IMeetingUiHost? MeetingHost
    {
        get => _meetingHost;
        set
        {
            if (ReferenceEquals(_meetingHost, value))
            {
                return;
            }

            if (_meetingHost is { } previous)
            {
                previous.StateChanged -= OnMeetingHostStateChanged;
                previous.MeetingUpdated -= OnMeetingHostItemUpdated;
                previous.LiveWordsUpdated -= OnMeetingHostLiveWordsUpdated;
            }

            _meetingHost = value;
            if (value is not null)
            {
                value.StateChanged += OnMeetingHostStateChanged;
                value.MeetingUpdated += OnMeetingHostItemUpdated;
                value.LiveWordsUpdated += OnMeetingHostLiveWordsUpdated;
            }

            UpdateHistoryMeetingToolbarState();
            RefreshMeetingsPage();
        }
    }

    private void OnMeetingHostStateChanged() =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_shuttingDownProductWindows)
            {
                return;
            }

            UpdateHistoryMeetingToolbarState();
            RefreshMeetingsPage();
        });

    private void OnMeetingHostItemUpdated(Guid meetingId) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_shuttingDownProductWindows)
            {
                return;
            }

            _ = NotifyHistoryChangedAsync();
            if (_activeDetailMeetingId == meetingId && IsMeetingDetailPageLoaded)
            {
                _ = LoadMeetingDetailAsync(meetingId);
            }
        });

    private void EnsureMeetingElapsedTimer()
    {
        if (_meetingElapsedTimer is not null)
        {
            return;
        }

        _meetingElapsedTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _meetingElapsedTimer.Tick += (_, _) =>
        {
            if (_shuttingDownProductWindows || _meetingHost is null)
            {
                StopMeetingElapsedTimer();
                return;
            }

            var snap = _meetingHost.GetRuntimeSnapshot();
            if (!snap.IsRecording)
            {
                StopMeetingElapsedTimer();
            }

            UpdateHistoryMeetingToolbarState();
            RefreshMeetingsRecordingBanner(snap);
        };
    }

    private void StopMeetingElapsedTimer()
    {
        if (_meetingElapsedTimer is null)
        {
            return;
        }

        _meetingElapsedTimer.Stop();
        _meetingElapsedTimer = null;
    }

    private void UpdateHistoryMeetingToolbarState()
    {
        if (HistoryRecordMeetingButton is null || _meetingHost is null)
        {
            return;
        }

        var snapshot = _meetingHost.GetRuntimeSnapshot();
        var label = MeetingFormatters.FormatRecordButtonLabel(snapshot.IsRecording, snapshot.Elapsed);
        HistoryRecordMeetingButton.Content = label;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(HistoryRecordMeetingButton, label);
        HistoryRecordMeetingButton.Style = Application.Current.Resources[
            snapshot.IsRecording ? "BrandPrimaryButtonStyle" : "BrandQuietButtonStyle"] as Style;

        if (snapshot.IsRecording)
        {
            EnsureMeetingElapsedTimer();
            _meetingElapsedTimer?.Start();
        }
        else if (!IsMeetingsPageLoaded)
        {
            StopMeetingElapsedTimer();
        }
    }

    private async void HistoryRecordMeetingButton_Click(object sender, RoutedEventArgs e) =>
        await ToggleMeetingRecordingFromUiAsync().ConfigureAwait(true);

    internal void MeetingsViewHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        _historyKindFilter = HistoryKindFilter.Meeting;
        UpdateHistoryFilterSegmentButtons();
        OpenPage("history");
        _ = RefreshHistoryAsync(showLoadingState: false);
    }

    internal async void DismissMeetingsIntroButton_Click(object sender, RoutedEventArgs e)
    {
        if (_meetingHost is null)
        {
            return;
        }

        await _meetingHost.SaveMeetingPreferencesAsync(p => p with { ShowOnboardingIntro = false })
            .ConfigureAwait(true);
        if (_meetingsPageView?.MeetingsIntroBanner is { } banner)
        {
            banner.Visibility = Visibility.Collapsed;
        }
    }

    private async Task ToggleMeetingRecordingFromUiAsync()
    {
        if (_meetingHost is null || _shuttingDownProductWindows)
        {
            return;
        }

        var snapshot = _meetingHost.GetRuntimeSnapshot();
        if (snapshot.IsRecording)
        {
            MeetingStopResult stopResult;
            try
            {
                stopResult = await _meetingHost.StopMeetingAsync().ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                stopResult = new MeetingStopResult(false, ErrorMessage: "Check your audio and storage settings.");
            }

            if (_shuttingDownProductWindows)
            {
                return;
            }

            UpdateHistoryMeetingToolbarState();
            RefreshMeetingsPage();
            if (!stopResult.Succeeded)
            {
                ShowMessage(
                    "Meeting recording could not stop cleanly",
                    stopResult.ErrorMessage ?? "Check your audio device settings.",
                    InfoBarSeverity.Warning);
                return;
            }

            if (stopResult.UsedMicOnlyFallback)
            {
                ShowMessage(
                    "Recorded microphone only",
                    "Call audio capture was unavailable on this device. Your microphone track was saved and is being transcribed.",
                    InfoBarSeverity.Warning);
            }

            if (stopResult.Record is { } stoppedRecord)
            {
                _historyKindFilter = HistoryKindFilter.Meeting;
                UpdateHistoryFilterSegmentButtons();
                await NotifyHistoryChangedAsync().ConfigureAwait(true);
                await OpenMeetingDetailAsync(stoppedRecord.Id).ConfigureAwait(true);
            }

            return;
        }

        MeetingStartResult startResult;
        try
        {
            startResult = await _meetingHost.StartMeetingAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            startResult = new MeetingStartResult(
                false,
                ErrorMessage: "Check that your microphone is connected and allowed in Windows Privacy settings.");
        }

        if (_shuttingDownProductWindows)
        {
            return;
        }

        UpdateHistoryMeetingToolbarState();
        RefreshMeetingsPage();
        if (!startResult.Succeeded && !_meetingHost.GetRuntimeSnapshot().Preferences.RecordingNoticeAccepted)
        {
            ShowRecordingNoticeForHandStart();
        }
        else if (!startResult.Succeeded)
        {
            ShowMessage(
                "Meeting recording could not start",
                startResult.ErrorMessage ?? "Check that your microphone is connected and allowed in Windows Privacy settings.",
                InfoBarSeverity.Error);
        }
    }

    private void CardOpenMeetingButton_Click(object sender, RoutedEventArgs e)
    {
        if (ResolveCardDataContext(sender) is not { Entry.MeetingId: { } meetingId })
        {
            return;
        }

        _ = OpenMeetingDetailAsync(meetingId);
    }

    internal async Task OpenMeetingDetailAsync(Guid meetingId)
    {
        if (meetingId == Guid.Empty || _meetingHost is null || _shuttingDownProductWindows)
        {
            return;
        }

        _activeDetailMeetingId = meetingId;
        RefreshActiveMeetingDetailSummaryCard();
        ShowPage("meeting-detail");
        await LoadMeetingDetailAsync(meetingId).ConfigureAwait(true);
    }

    private void InitializeMeetingsPageControls()
    {
        var view = _meetingsPageView;
        if (view is null)
        {
            return;
        }

        _isUpdatingMeetingControls = true;
        try
        {
            view.MeetingSummaryProviderComboBox.ItemsSource =
                MeetingSummaryEngineCatalog.Choices.Select(c => c.Label).ToArray();
        }
        finally
        {
            _isUpdatingMeetingControls = false;
        }

        RefreshMeetingsPage();
    }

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

    private void RefreshMeetingsPage()
    {
        RefreshRecordingNotice();
        var view = _meetingsPageView;
        if (view is null || _meetingHost is null)
        {
            return;
        }

        var snapshot = _meetingHost.GetRuntimeSnapshot();
        var prefs = snapshot.Preferences;

        _isUpdatingMeetingControls = true;
        try
        {
            view.MeetingsIntroBanner.Visibility = prefs.ShowOnboardingIntro
                ? Visibility.Visible
                : Visibility.Collapsed;
            view.PauseDictationDuringMeetingsToggle.IsOn = prefs.PauseDictationDuringMeetings;
            view.LiveWordsDuringMeetingsToggle.IsOn = prefs.LiveWordsEnabled;
            view.MeetingSummaryProviderComboBox.SelectedIndex =
                MeetingSummaryEngineCatalog.IndexFor(prefs.SummaryProvider);
            view.MeetingSummaryModelBox.Text = prefs.SummaryModelId ?? string.Empty;
            view.MeetingSummaryOllamaEndpointBox.Text = prefs.SummaryOllamaEndpoint ?? string.Empty;
            view.MeetingSummaryUserNameBox.Text = prefs.SummaryUserName ?? string.Empty;
            view.MeetingSummaryUserContextBox.Text = prefs.SummaryUserContext ?? string.Empty;
            UpdateSummaryEngineFieldVisibility(prefs.SummaryProvider);
        }
        finally
        {
            _isUpdatingMeetingControls = false;
        }

        RefreshMeetingsRecordingBanner(snapshot);
        RefreshMeetingCallsAndLiveWords(snapshot);
        RefreshMeetingTranscriptEngineControls(snapshot);
        RefreshMeetingsPermissionsUi();
        if (snapshot.IsRecording)
        {
            EnsureMeetingElapsedTimer();
            _meetingElapsedTimer?.Start();
        }
    }

    private void RefreshMeetingsRecordingBanner(MeetingRuntimeSnapshot snapshot)
    {
        var view = _meetingsPageView;
        if (view is null)
        {
            return;
        }

        view.MeetingsElapsedChip.Visibility = snapshot.IsRecording ? Visibility.Visible : Visibility.Collapsed;
        view.MeetingsElapsedText.Text = MeetingFormatters.FormatElapsed(snapshot.Elapsed);
        view.MeetingsStatusTitleText.Text = snapshot.IsRecording
            ? "Recording meeting..."
            : "Ready to record a meeting";
        view.MeetingsStatusSubtitleText.Text = snapshot.IsRecording
            ? "Capturing microphone and system playback tracks locally. Stop anytime from History or the tray icon."
            : "Start recording anytime from History or the system tray icon.";
        view.MeetingsWarningText.Visibility = snapshot.IsRecording && snapshot.UsedMicOnlyFallback
            ? Visibility.Visible
            : Visibility.Collapsed;
        view.MeetingsWarningText.Text = snapshot.IsRecording && snapshot.UsedMicOnlyFallback
            ? "Call audio loopback is unavailable on this device; recording microphone track only."
            : string.Empty;
        UpdateMeetingsActiveBannerVisibility(view, snapshot.IsRecording);
    }

    private void UpdateSummaryEngineFieldVisibility(PolishProvider provider)
    {
        var view = _meetingsPageView;
        if (view is null)
        {
            return;
        }

        view.MeetingSummaryModelRow.Visibility = provider != PolishProvider.None
            ? Visibility.Visible
            : Visibility.Collapsed;
        view.MeetingSummaryOllamaEndpointRow.Visibility = provider == PolishProvider.Ollama
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    internal async void PauseDictationDuringMeetingsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingMeetingControls || _meetingHost is null)
        {
            return;
        }

        var isOn = _meetingsPageView?.PauseDictationDuringMeetingsToggle.IsOn ?? false;
        await _meetingHost.SaveMeetingPreferencesAsync(p => p with { PauseDictationDuringMeetings = isOn })
            .ConfigureAwait(true);
    }

    internal async void MeetingSummaryProviderComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingMeetingControls || _meetingHost is null || _meetingsPageView is null)
        {
            return;
        }

        var provider = MeetingSummaryEngineCatalog.ProviderForIndex(
            _meetingsPageView.MeetingSummaryProviderComboBox.SelectedIndex);
        UpdateSummaryEngineFieldVisibility(provider);
        await SaveMeetingSummaryFieldsAsync().ConfigureAwait(true);
    }

    internal async void MeetingSummaryField_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingMeetingControls || _meetingHost is null)
        {
            return;
        }

        await SaveMeetingSummaryFieldsAsync().ConfigureAwait(true);
    }

    private async Task SaveMeetingSummaryFieldsAsync()
    {
        var view = _meetingsPageView;
        if (view is null || _meetingHost is null)
        {
            return;
        }

        var applyFields = CaptureSummaryFieldsFromView(view);
        await _meetingHost.SaveMeetingPreferencesAsync(applyFields).ConfigureAwait(true);
    }

    private async Task LoadMeetingDetailAsync(Guid meetingId)
    {
        if (_meetingHost is null || _meetingDetailView is null || _shuttingDownProductWindows)
        {
            return;
        }

        var detail = await _meetingHost.LoadDetailAsync(meetingId).ConfigureAwait(true);
        if (detail is null || _shuttingDownProductWindows || _activeDetailMeetingId != meetingId)
        {
            return;
        }

        string? mixWavPath = null;
        if (detail.Record.HasAudioSegments)
        {
            mixWavPath = await _meetingHost.EnsureMixedPlaybackWavAsync(meetingId).ConfigureAwait(true);
        }

        if (_shuttingDownProductWindows || _activeDetailMeetingId != meetingId || _meetingDetailView is null)
        {
            return;
        }

        _activeDetailSnapshot = detail;
        _activeDetailMixWavPath = mixWavPath;
        RenderMeetingDetail(detail);
    }

    private void RenderMeetingDetail(MeetingDetailSnapshot detail)
    {
        var view = _meetingDetailView;
        if (view is null)
        {
            return;
        }

        var record = detail.Record;
        _isUpdatingMeetingControls = true;
        try
        {
            view.MeetingDetailTitleBox.Text = record.Title ?? string.Empty;
            view.MeetingDetailStatusText.Text = MeetingFormatters.FormatStatusLabel(record);

            var durationText = MeetingFormatters.FormatElapsed(TimeSpan.FromMilliseconds(record.EffectiveDurationMs));
            RenderMeetingDetailMetadataAndWarnings(view, record);

            var hasPlayback = !string.IsNullOrEmpty(_activeDetailMixWavPath) && record.HasAudioSegments;
            view.MeetingDetailPlaybackRow.Visibility = hasPlayback ? Visibility.Visible : Visibility.Collapsed;
            view.MeetingDetailAudioRemovedText.Visibility = !record.AudioKept ? Visibility.Visible : Visibility.Collapsed;
            view.MeetingDetailPlaybackTotalText.Text = durationText;

            view.MeetingExportWavItem.IsEnabled = record.HasAudioSegments;
            view.MeetingExportSrtItem.IsEnabled = record.Turns.Count > 0;
            view.MeetingExportVttItem.IsEnabled = record.Turns.Count > 0;
            view.MeetingDetailTranscribeAgainButton.IsEnabled =
                record.HasAudioSegments && record.State is not (MeetingLifecycleState.Recording or MeetingLifecycleState.Processing or MeetingLifecycleState.Queued);
            view.MeetingDetailDeleteAudioButton.IsEnabled = record.AudioKept && record.State != MeetingLifecycleState.Recording;
            view.MeetingDetailDeleteMeetingButton.IsEnabled = record.State != MeetingLifecycleState.Recording;

            if (!_notesDirty)
            {
                view.MeetingDetailNotesBox.Text = detail.Notes;
                view.MeetingNotesSavedText.Text = string.Empty;
            }

            RenderMeetingSummaryControls(detail);

            view.MeetingDetailTranscriptText.Text = !string.IsNullOrWhiteSpace(record.TranscriptText)
                ? record.TranscriptText
                : record.State is MeetingLifecycleState.Queued or MeetingLifecycleState.Processing
                    ? "Transcribing meeting audio... Live dictation continues to take priority."
                    : "No speech was detected in this recording.";
        }
        finally
        {
            _isUpdatingMeetingControls = false;
        }

        UpdateMeetingPlaybackUi(_audioPlayback.CurrentState);
    }

    private void RenderMeetingSummaryControls(MeetingDetailSnapshot detail)
    {
        var view = _meetingDetailView;
        if (view is null)
        {
            return;
        }

        RenderMeetingDetailSummaryReadiness(view, detail);
        var hasSummary = !string.IsNullOrWhiteSpace(detail.Summary);
        view.MeetingSummaryBodyText.Text = detail.Summary;
        view.MeetingSummaryBodyText.Visibility = hasSummary ? Visibility.Visible : Visibility.Collapsed;

        if (detail.PendingCandidate is { } candidate)
        {
            view.MeetingCompareCurrentText.Text = candidate.CurrentSummary;
            view.MeetingCompareNewText.Text = candidate.ProposedSummary;
            view.MeetingSummaryComparePanel.Visibility = Visibility.Visible;
        }
        else
        {
            view.MeetingSummaryComparePanel.Visibility = Visibility.Collapsed;
        }
    }

    internal async void MeetingDetailBackButton_Click(object sender, RoutedEventArgs e)
    {
        await FlushPendingNotesSaveAsync().ConfigureAwait(true);
        _historyKindFilter = HistoryKindFilter.Meeting;
        UpdateHistoryFilterSegmentButtons();
        OpenPage("history");
        _ = RefreshHistoryAsync(showLoadingState: false);
    }

    internal async void MeetingDetailTitleBox_LostFocus(object sender, RoutedEventArgs e) =>
        await SaveActiveMeetingTitleAsync().ConfigureAwait(true);

    internal async void MeetingDetailTitleBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await SaveActiveMeetingTitleAsync().ConfigureAwait(true);
        }
    }

    internal async void MeetingDetailSaveTitleButton_Click(object sender, RoutedEventArgs e) =>
        await SaveActiveMeetingTitleAsync().ConfigureAwait(true);

    private async Task SaveActiveMeetingTitleAsync()
    {
        if (_isUpdatingMeetingControls || _meetingHost is null || _meetingDetailView is null || _activeDetailMeetingId is not { } id)
        {
            return;
        }

        var text = _meetingDetailView.MeetingDetailTitleBox.Text;
        await _meetingHost.RenameMeetingAsync(id, text).ConfigureAwait(true);
    }

    internal void MeetingDetailNotesBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingMeetingControls || _meetingDetailView is null)
        {
            return;
        }

        _notesDirty = true;
        _meetingDetailView.MeetingNotesSavedText.Text = "Editing...";
        _meetingNotesSaveTimer ??= CreateNotesSaveTimer();
        _meetingNotesSaveTimer.Stop();
        _meetingNotesSaveTimer.Start();
    }

    internal async void MeetingDetailNotesBox_LostFocus(object sender, RoutedEventArgs e) =>
        await FlushPendingNotesSaveAsync().ConfigureAwait(true);

    private DispatcherTimer CreateNotesSaveTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            await FlushPendingNotesSaveAsync().ConfigureAwait(true);
        };
        return timer;
    }

    private async Task FlushPendingNotesSaveAsync()
    {
        _meetingNotesSaveTimer?.Stop();
        if (!_notesDirty || _meetingHost is null || _meetingDetailView is null || _activeDetailMeetingId is not { } id)
        {
            return;
        }

        _notesDirty = false;
        var text = _meetingDetailView.MeetingDetailNotesBox.Text ?? string.Empty;
        await _meetingHost.SaveNotesAsync(id, text).ConfigureAwait(true);
        if (_meetingDetailView is not null && _activeDetailMeetingId == id)
        {
            _meetingDetailView.MeetingNotesSavedText.Text = "Saved";
        }
    }

    internal void MeetingDetailPlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeDetailSnapshot is not { Record: { } record } || string.IsNullOrEmpty(_activeDetailMixWavPath))
        {
            return;
        }

        _audioPlayback.TogglePlayPause(record.Id, _activeDetailMixWavPath, record.EffectiveDurationMs);
    }

    internal void MeetingDetailPlaybackSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingMeetingSlider || _activeDetailSnapshot is not { Record: { } record } || string.IsNullOrEmpty(_activeDetailMixWavPath))
        {
            return;
        }

        var fraction = Math.Clamp(e.NewValue / 1000.0, 0.0, 1.0);
        _audioPlayback.SeekFraction(record.Id, _activeDetailMixWavPath, fraction, record.EffectiveDurationMs);
    }

    private void UpdateMeetingPlaybackUi(HistoryPlaybackSnapshot snapshot)
    {
        var view = _meetingDetailView;
        var detail = _activeDetailSnapshot;
        if (view is null || detail is null)
        {
            return;
        }

        var isTarget = snapshot.ActiveEntryId == detail.Record.Id;
        var isPlaying = isTarget && snapshot.IsPlaying;
        var durationMs = isTarget && snapshot.DurationMs > 0
            ? snapshot.DurationMs
            : detail.Record.EffectiveDurationMs;
        var posMs = isTarget ? Math.Clamp(snapshot.PositionMs, 0, Math.Max(0, durationMs)) : 0;

        view.MeetingDetailPlayPauseGlyph.Glyph = isPlaying ? "\uE769" : "\uE768";
        view.MeetingDetailPlaybackCurrentText.Text = MeetingFormatters.FormatElapsed(TimeSpan.FromMilliseconds(posMs));
        if (durationMs > 0)
        {
            view.MeetingDetailPlaybackTotalText.Text = MeetingFormatters.FormatElapsed(TimeSpan.FromMilliseconds(durationMs));
        }

        _isUpdatingMeetingSlider = true;
        try
        {
            view.MeetingDetailPlaybackSlider.Value = durationMs > 0
                ? Math.Clamp(posMs * 1000.0 / durationMs, 0.0, 1000.0)
                : 0.0;
        }
        finally
        {
            _isUpdatingMeetingSlider = false;
        }
    }

    internal async void MeetingExportMenuItem_Click(object sender, RoutedEventArgs e, MeetingExportFormat format)
    {
        if (_meetingHost is null || _activeDetailSnapshot is not { Record: { } record })
        {
            return;
        }

        var (ext, label) = format switch
        {
            MeetingExportFormat.MixedWav => (".wav", "WAV audio"),
            MeetingExportFormat.Srt => (".srt", "SRT subtitles"),
            MeetingExportFormat.Vtt => (".vtt", "WebVTT subtitles"),
            MeetingExportFormat.Markdown => (".md", "Markdown document"),
            _ => (".md", "Document"),
        };

        var targetMeetingId = record.Id;
        var file = await WindowsHistoryExportService.PickSaveFileAsync(
            this,
            MeetingExportService.SuggestFileStem(record),
            ext,
            label).ConfigureAwait(true);
        if (file is null || _shuttingDownProductWindows)
        {
            return;
        }

        var result = await _meetingHost.ExportAsync(targetMeetingId, format, file.Path).ConfigureAwait(true);
        if (_shuttingDownProductWindows)
        {
            return;
        }

        if (result.Succeeded && result.DestinationPath is { } savedPath)
        {
            _ = WindowsHistoryExportService.TryRevealInExplorer(savedPath);
            ShowMessage("Export complete", Path.GetFileName(savedPath), InfoBarSeverity.Success);
        }
        else
        {
            ShowMessage(
                "Export could not be completed",
                result.ErrorMessage ?? "Could not write the export file.",
                InfoBarSeverity.Warning);
        }
    }

    internal async void MeetingDetailDeleteAudioButton_Click(object sender, RoutedEventArgs e)
    {
        if (_meetingHost is null || _activeDetailMeetingId is not { } id)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot,
            Title = "Delete meeting audio?",
            Content = "This deletes the recorded audio segments to free disk space. Your transcript, notes, and AI summary stay intact, though Transcribe again will no longer be available.",
            PrimaryButtonText = "Delete audio",
            PrimaryButtonStyle = Application.Current.Resources["BrandDestructiveButtonStyle"] as Style,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) != ContentDialogResult.Primary || _shuttingDownProductWindows)
        {
            return;
        }

        if (_audioPlayback.CurrentState.ActiveEntryId == id)
        {
            _audioPlayback.Stop(id);
        }

        await _meetingHost.DeleteAudioAsync(id).ConfigureAwait(true);
        if (!_shuttingDownProductWindows && _activeDetailMeetingId == id)
        {
            await LoadMeetingDetailAsync(id).ConfigureAwait(true);
        }
    }

    internal async void MeetingDetailDeleteMeetingButton_Click(object sender, RoutedEventArgs e)
    {
        if (_meetingHost is null || _activeDetailMeetingId is not { } id)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot,
            Title = "Delete this meeting?",
            Content = "This permanently removes the meeting audio, transcript, notes, and summary from this PC.",
            PrimaryButtonText = "Delete meeting",
            PrimaryButtonStyle = Application.Current.Resources["BrandDestructiveButtonStyle"] as Style,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) != ContentDialogResult.Primary || _shuttingDownProductWindows)
        {
            return;
        }

        if (_audioPlayback.CurrentState.ActiveEntryId == id)
        {
            _audioPlayback.Stop(id);
        }

        _notesDirty = false;
        _activeDetailMeetingId = null;
        _activeDetailSnapshot = null;
        _activeDetailMixWavPath = null;
        await _meetingHost.DeleteMeetingAsync(id).ConfigureAwait(true);
        if (_shuttingDownProductWindows)
        {
            return;
        }

        _historyKindFilter = HistoryKindFilter.Meeting;
        UpdateHistoryFilterSegmentButtons();
        OpenPage("history");
        await NotifyHistoryChangedAsync().ConfigureAwait(true);
    }

    internal async void MeetingGenerateSummaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isGeneratingMeetingSummary || _meetingHost is null || _meetingDetailView is null || _activeDetailMeetingId is not { } id)
        {
            return;
        }

        await FlushPendingNotesSaveAsync().ConfigureAwait(true);
        _isGeneratingMeetingSummary = true;
        _meetingDetailView.MeetingSummaryStatusText.Visibility = Visibility.Collapsed;
        _meetingDetailView.MeetingSummaryProgress.IsActive = true;
        _meetingDetailView.MeetingSummaryProgress.Visibility = Visibility.Visible;
        RefreshActiveMeetingDetailSummaryCard();

        try
        {
            var outcome = await _meetingHost.GenerateSummaryAsync(id).ConfigureAwait(true);
            if (_shuttingDownProductWindows || _meetingDetailView is null || _activeDetailMeetingId != id)
            {
                return;
            }

            if (!outcome.Succeeded)
            {
                _meetingDetailView.MeetingSummaryStatusText.Text = MeetingSummaryCopy.FailureMessage(outcome);
                _meetingDetailView.MeetingSummaryStatusText.Visibility = Visibility.Visible;
            }

            await LoadMeetingDetailAsync(id).ConfigureAwait(true);
        }
        finally
        {
            _isGeneratingMeetingSummary = false;
            if (_meetingDetailView is not null)
            {
                _meetingDetailView.MeetingSummaryProgress.IsActive = false;
                _meetingDetailView.MeetingSummaryProgress.Visibility = Visibility.Collapsed;
                RefreshActiveMeetingDetailSummaryCard();
            }
        }
    }

    internal async void MeetingCompareKeepNewButton_Click(object sender, RoutedEventArgs e)
    {
        if (_meetingHost is null || _activeDetailMeetingId is not { } id)
        {
            return;
        }

        await _meetingHost.AcceptSummaryCandidateAsync(id).ConfigureAwait(true);
        if (!_shuttingDownProductWindows && _activeDetailMeetingId == id)
        {
            await LoadMeetingDetailAsync(id).ConfigureAwait(true);
        }
    }

    internal async void MeetingCompareKeepCurrentButton_Click(object sender, RoutedEventArgs e)
    {
        if (_meetingHost is null || _activeDetailMeetingId is not { } id)
        {
            return;
        }

        await _meetingHost.KeepCurrentSummaryAsync(id).ConfigureAwait(true);
        if (!_shuttingDownProductWindows && _activeDetailMeetingId == id)
        {
            await LoadMeetingDetailAsync(id).ConfigureAwait(true);
        }
    }

    private void ShutdownMeetingsUi()
    {
        StopMeetingElapsedTimer();
        _meetingNotesSaveTimer?.Stop();
        _meetingNotesSaveTimer = null;
        if (_meetingHost is not null)
        {
            _meetingHost.StateChanged -= OnMeetingHostStateChanged;
            _meetingHost.MeetingUpdated -= OnMeetingHostItemUpdated;
        }
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
