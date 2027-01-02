using System.Globalization;
using EnviousWispr.Core.Localization;
using EnviousWispr.App.Pages;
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
    private Guid? _activeDetailMeetingId;
    private MeetingDetailSnapshot? _activeDetailSnapshot;
    private string? _activeDetailMixWavPath;
    private bool _isUpdatingMeetingControls;
    private bool _isUpdatingMeetingSlider;
    private readonly MeetingSummaryActivity _meetingSummaries = new();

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
            _meetingEdits = value is null
                ? null
                : new MeetingPageEdits((id, title) => value.RenameMeetingAsync(id, title));
            if (value is not null)
            {
                // Kept when the host goes: what was typed is still saved on the way out.
                MeetingNotes ??= new MeetingNotesDraft(
                    id => value.LoadNotesAsync(id),
                    // Revision 0 is the store saying it wrote nothing: it could not read the meeting's record.
                    async (id, notes) => await value.SaveNotesAsync(id, notes).ConfigureAwait(true) > 0);
                value.StateChanged += OnMeetingHostStateChanged;
                value.MeetingUpdated += OnMeetingHostItemUpdated;
                value.LiveWordsUpdated += OnMeetingHostLiveWordsUpdated;
                _ = DropAnotherServicesSummaryModelAsync(value);
                value.WakeAutoSummaries();
            }

            WatchNoteAuto(value?.NoteAuto);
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
            // The open page's count moves here, unspoken; a new state is drawn and said by the page's reload.
            if (_activeDetailSnapshot?.Record is { } shown && _meetingDetailView is { } view)
            {
                view.MeetingDetailStatusText.Text = MeetingFormatters.FormatStatusLabel(shown, _meetingHost?.TranscriptionCountFor(shown.Id));
            }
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

    private async Task ToggleMeetingRecordingFromUiAsync(Action<string, string>? warnOutside = null)
    {
        if (_meetingHost is null || _shuttingDownProductWindows)
        {
            return;
        }

        var press = _meetingHost.GetRuntimeSnapshot().NextPress;
        if (press == MeetingPress.Nothing)
        {
            return;
        }

        if (press == MeetingPress.Stop)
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
                stopResult = new MeetingStopResult(false, ErrorMessage: Loc.T("Check your audio and storage settings."));
            }

            if (_shuttingDownProductWindows)
            {
                return;
            }

            UpdateHistoryMeetingToolbarState();
            RefreshMeetingsPage();
            if (!stopResult.Succeeded)
            {
                WarnAboutStop(
                    Loc.T("Meeting recording could not stop cleanly"),
                    stopResult.ErrorMessage ?? Loc.T("Check your audio device settings."));
                return;
            }

            if (stopResult.UsedMicOnlyFallback)
            {
                WarnAboutStop(
                    Loc.T("Recorded microphone only"),
                    Loc.T("Call audio capture was unavailable on this device. Your microphone track was saved and is being transcribed."));
            }

            if (stopResult.Record is { } stoppedRecord)
            {
                _historyKindFilter = HistoryKindFilter.Meeting;
                UpdateHistoryFilterSegmentButtons();
                await NotifyHistoryChangedAsync().ConfigureAwait(true);
                await OpenMeetingDetailAsync(stoppedRecord.Id).ConfigureAwait(true);
            }

            return;

            void WarnAboutStop(string title, string message)
            {
                ShowMessage(title, message, InfoBarSeverity.Warning);
                warnOutside?.Invoke(title, message);
            }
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
                ErrorMessage: Loc.T("Check that your microphone is connected and allowed in Windows Privacy settings."));
        }

        if (_shuttingDownProductWindows)
        {
            return;
        }

        UpdateHistoryMeetingToolbarState();
        RefreshMeetingsPage();
        if (!startResult.Succeeded)
        {
            ShowMessage(
                Loc.T("Meeting recording could not start"),
                startResult.ErrorMessage ?? Loc.T("Check that your microphone is connected and allowed in Windows Privacy settings."),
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

        var anotherMeeting = _activeDetailMeetingId != meetingId;
        if (anotherMeeting)
        {
            LeaveShownMeeting();
        }

        _activeDetailMeetingId = meetingId;
        RefreshActiveMeetingDetailSummaryCard();
        ShowPage("meeting-detail");
        if (anotherMeeting && _meetingDetailView is { } view)
        {
            ClearMeetingDetail(view);
        }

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

    private void RefreshMeetingsPage()
    {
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
            view.PauseDictationDuringMeetingsToggle.IsOn = prefs.PauseDictationDuringMeetings;
            view.RecordOnlyMyVoiceSwitch.IsOn = prefs.RecordOnlyMyVoice;
            view.LiveWordsDuringMeetingsToggle.IsOn = prefs.LiveWordsEnabled;
            view.WriteSummaryWhenMeetingEndsToggle.IsOn = prefs.WriteSummaryWhenMeetingEnds;
            view.MeetingSummaryProviderComboBox.SelectedIndex =
                MeetingSummaryEngineCatalog.IndexFor(prefs.SummaryProvider);
            ShowSavedSetting(view.MeetingSummaryModelBox, prefs.SummaryModelId);
            ShowSavedSetting(view.MeetingSummaryOllamaEndpointBox, prefs.SummaryOllamaEndpoint);
            ShowSavedSetting(view.MeetingSummaryUserNameBox, prefs.SummaryUserName);
            ShowSavedSetting(view.MeetingSummaryUserContextBox, prefs.SummaryUserContext);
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
        RefreshMeetingsCallSoundPermission(prefs.RecordOnlyMyVoice);
        RequestEgMInventoryRefresh();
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
        view.MeetingsStatusTitleText.Text = snapshot.IsRecording ? Loc.T("Recording meeting...") : Loc.T("Ready to record a meeting");
        view.MeetingsStatusSubtitleText.Text = snapshot.IsRecording
            ? MeetingCaptureCopy.RecordingSubtitle(snapshot.CallSoundWanted)
            : Loc.T("Start recording anytime from History or the system tray icon.");
        ApplyMeetingCaptureWarning(view, snapshot);
        UpdateMeetingsActiveBannerVisibility(view, snapshot.IsRecording);
    }

    private void UpdateSummaryEngineFieldVisibility(PolishProvider provider)
    {
        var view = _meetingsPageView;
        if (view is null)
        {
            return;
        }

        view.MeetingSummaryModelRow.Visibility = provider != PolishProvider.None && provider != PolishProvider.EgM
            ? Visibility.Visible
            : Visibility.Collapsed;
        view.MeetingSummaryOllamaEndpointRow.Visibility = provider == PolishProvider.Ollama
            ? Visibility.Visible
            : Visibility.Collapsed;
        RefreshMeetingEgMCard(provider);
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

    internal async void RecordOnlyMyVoiceSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingMeetingControls || _meetingHost is null || _meetingsPageView is not { } view)
        {
            return;
        }

        var isOn = view.RecordOnlyMyVoiceSwitch.IsOn;
        await _meetingHost.SaveMeetingPreferencesAsync(p => p with { RecordOnlyMyVoice = isOn })
            .ConfigureAwait(true);
        RefreshMeetingsCallSoundPermission(_meetingHost.GetRuntimeSnapshot().Preferences.RecordOnlyMyVoice);
    }

    private void RefreshMeetingsCallSoundPermission(bool recordsOnlyMyVoice)
    {
        if (_meetingsPageView is not { } view)
        {
            return;
        }

        view.MeetingsPermissionCallSoundText.Visibility = recordsOnlyMyVoice ? Visibility.Visible : Visibility.Collapsed;
        view.MeetingsPermissionCallSoundBadge.Visibility = recordsOnlyMyVoice ? Visibility.Collapsed : Visibility.Visible;
    }

    internal async void WriteSummaryWhenMeetingEndsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingMeetingControls || _meetingHost is null)
        {
            return;
        }

        var isOn = _meetingsPageView?.WriteSummaryWhenMeetingEndsToggle.IsOn ?? false;
        await _meetingHost.SaveMeetingPreferencesAsync(p => p with { WriteSummaryWhenMeetingEnds = isOn })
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
        if (TryRejectUnsupportedEgMSelection(provider))
        {
            return;
        }

        UpdateSummaryEngineFieldVisibility(provider);
        // Each service keeps its own model name; one is never handed another's (#700).
        var saved = _meetingHost.GetRuntimeSnapshot().Preferences;
        _meetingsPageView.MeetingSummaryModelBox.Text =
            (provider == saved.SummaryProvider ? saved.SummaryModelId : saved.RememberedSummaryModel(provider))
            ?? string.Empty;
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

        await OpenMeetingNotesAsync(meetingId).ConfigureAwait(true);
        if (_shuttingDownProductWindows || _activeDetailMeetingId != meetingId)
        {
            return;
        }

        // The record and notes are drawn at once: mixing a long recording takes seconds, and only playback and
        // deleting wait for it. A mix made before is ready straight away.
        var mix = detail.Record.HasAudioSegments
            ? MixMeetingAsync(_meetingHost, meetingId)
            : Task.FromResult<string?>(null);
        _isMeetingMixPending = !mix.IsCompleted;
        _activeDetailSnapshot = detail;
        RenderMeetingDetail(detail);
        _ = RefreshNoteSendAsync(meetingId);
        var mixWavPath = await mix.ConfigureAwait(true);
        if (_shuttingDownProductWindows || _activeDetailMeetingId != meetingId)
        {
            return;
        }

        _isMeetingMixPending = false;
        _activeDetailMixWavPath = mixWavPath;
        ShowMeetingPlayback(detail.Record);
        if (_meetingDetailView is { } view && _activeDetailSnapshot is { } shown)
        {
            EnableMeetingDeleteButtons(view, shown.Record);
        }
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
            DrawMeetingBoxes(view, detail);
            view.MeetingDetailSummaryLine.Text = detail.SummaryLine ?? string.Empty;
            view.MeetingDetailSummaryLine.Visibility = detail.SummaryLine is null ? Visibility.Collapsed : Visibility.Visible;
            var status = MeetingFormatters.FormatStatusLabel(record, _meetingHost?.TranscriptionCountFor(record.Id));
            if (view.MeetingDetailStatusText.Text != status)
            {
                view.MeetingDetailStatusText.Text = status;
                Speak(view.MeetingDetailStatusText, status);
            }

            var durationText = MeetingFormatters.FormatElapsed(TimeSpan.FromMilliseconds(record.EffectiveDurationMs));
            RenderMeetingDetailMetadataAndWarnings(view, record);

            view.MeetingDetailAudioRemovedText.Visibility = !record.AudioKept ? Visibility.Visible : Visibility.Collapsed;
            view.MeetingDetailPlaybackTotalText.Text = durationText;

            view.MeetingExportWavItem.IsEnabled = record.HasAudioSegments;
            view.MeetingExportSrtItem.IsEnabled = record.Turns.Count > 0;
            view.MeetingExportVttItem.IsEnabled = record.Turns.Count > 0;
            view.MeetingDetailTranscribeAgainButton.IsEnabled =
                record.HasAudioSegments && record.State is not (MeetingLifecycleState.Recording or MeetingLifecycleState.Processing or MeetingLifecycleState.Queued) &&
                record.SpeakerState != MeetingSpeakerState.Pending;
            EnableMeetingDeleteButtons(view, record);

            RenderMeetingSummaryControls(detail);
            RenderMeetingSpeakers(view, detail);

            view.MeetingDetailTranscriptText.Text = !string.IsNullOrWhiteSpace(record.TranscriptText)
                ? MeetingTextUtilities.ShownTranscript(record, record.TranscriptText)
                : record.State switch
                {
                    MeetingLifecycleState.Queued or MeetingLifecycleState.Processing => Loc.T("Transcribing meeting audio... Live dictation continues to take priority."),
                    MeetingLifecycleState.Recording or MeetingLifecycleState.Stopping => Loc.T("Recording meeting..."),
                    MeetingLifecycleState.Failed => MeetingShownText.Sentence(record.FailedTranscriptText),
                    _ => Loc.T("No speech was detected in this recording."),
                };
        }
        finally
        {
            _isUpdatingMeetingControls = false;
        }

        ShowMeetingPlayback(record);
    }

    private void RenderMeetingSummaryControls(MeetingDetailSnapshot detail)
    {
        var view = _meetingDetailView;
        if (view is null)
        {
            return;
        }

        RenderMeetingDetailSummaryReadiness(view, detail);
        ShowSummaryKeepingNotesInPlace(view, detail.Summary);

        if (detail.PendingCandidate is { } candidate)
        {
            // The saved one, not the copy the draft kept: ticks made since are in it (#911).
            view.MeetingCompareCurrentBody.Show(detail.Summary);
            view.MeetingCompareNewBody.Show(candidate.ProposedSummary);
            view.MeetingSummaryComparePanel.Visibility = Visibility.Visible;
        }
        else
        {
            view.MeetingSummaryComparePanel.Visibility = Visibility.Collapsed;
        }
    }

    internal async void MeetingDetailBackButton_Click(object sender, RoutedEventArgs e)
    {
        var meetingId = _activeDetailMeetingId;
        await FlushPendingNotesSaveAsync().ConfigureAwait(true);
        _historyKindFilter = HistoryKindFilter.Meeting;
        UpdateHistoryFilterSegmentButtons();
        OpenPage("history");
        _ = ReturnToMeetingCardAsync(meetingId);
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
            MeetingExportFormat.MixedWav => (".wav", Loc.T("WAV audio")),
            MeetingExportFormat.Srt => (".srt", Loc.T("SRT subtitles")),
            MeetingExportFormat.Vtt => (".vtt", Loc.T("WebVTT subtitles")),
            MeetingExportFormat.Markdown => (".md", Loc.T("Markdown document")),
            _ => (".md", Loc.T("Document")),
        };

        var targetMeetingId = record.Id;
        if (format == MeetingExportFormat.Markdown &&
            await FlushPendingNotesSaveAsync().ConfigureAwait(true) == MeetingPageSave.Refused)
        {
            ShowMessage(NotesRefused, string.Empty, InfoBarSeverity.Warning);
            return;
        }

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
            ShowMessage(Loc.T("Export complete"), Path.GetFileName(savedPath), InfoBarSeverity.Success);
        }
        else
        {
            ShowMessage(
                Loc.T("Export could not be completed"),
                result.ErrorMessage ?? Loc.T("Could not write the export file."),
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
            Title = Loc.T("Delete meeting audio?"),
            Content = Loc.T("This deletes the recorded audio segments to free disk space. Your transcript, notes, and AI summary stay intact, though Transcribe again will no longer be available."),
            PrimaryButtonText = Loc.T("Delete audio"),
            PrimaryButtonStyle = Application.Current.Resources["BrandDestructiveButtonStyle"] as Style,
            CloseButtonText = Loc.T("Cancel"),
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

        // The names of who was there go with it, so a note on its way ends first.
        using (await HoldNoteSendsAsync(id).ConfigureAwait(true))
        {
            await _meetingHost.DeleteAudioAsync(id).ConfigureAwait(true);
        }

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
            Title = HistoryDeleteCopy.Meeting.Title,
            Content = HistoryDeleteCopy.Meeting.Body,
            PrimaryButtonText = HistoryDeleteCopy.Meeting.Confirm,
            PrimaryButtonStyle = Application.Current.Resources["BrandDestructiveButtonStyle"] as Style,
            CloseButtonText = Loc.T("Cancel"),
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

        _meetingEdits?.Forget(id);
        MeetingNotes?.Forget(id);
        if (_meetingNotesEditor?.MeetingId == id)
        {
            CloseMeetingNotes();
        }

        _meetingSummaries.Forget(id);
        if (_activeDetailMeetingId == id)
        {
            _activeDetailMeetingId = null;
            _activeDetailSnapshot = null;
            _activeDetailMixWavPath = null;
        }

        await DeleteMeetingAfterNoteSendAsync(id).ConfigureAwait(true);
        if (_shuttingDownProductWindows)
        {
            return;
        }

        _historyKindFilter = HistoryKindFilter.Meeting;
        UpdateHistoryFilterSegmentButtons();
        OpenPage("history");
        await NotifyHistoryChangedAsync().ConfigureAwait(true);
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
        _meetingSummaries.CancelAll();
        WatchNoteAuto(null);
        if (_meetingHost is not null)
        {
            _meetingHost.StateChanged -= OnMeetingHostStateChanged;
            _meetingHost.MeetingUpdated -= OnMeetingHostItemUpdated;
        }
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
