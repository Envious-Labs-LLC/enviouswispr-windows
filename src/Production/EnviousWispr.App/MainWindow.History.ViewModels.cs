using System.ComponentModel;
using System.Globalization;
using EnviousWispr.App.Controls;
using EnviousWispr.App.Services;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App;

/// <summary>Dictation history diary, search, filtering, re-polish, playback, and recovery card UI.</summary>
public sealed partial class MainWindow
{
    public sealed class HistoryDayHeaderViewModel
    {
        public HistoryDayHeaderViewModel(HistoryDayHeader header, int dayEntryCount)
        {
            Day = header.Day;
            DayHeaderTitle = !string.IsNullOrWhiteSpace(header.SecondaryDateLabel)
                ? header.SecondaryDateLabel
                : header.PrimaryTitle;
            DayHeaderSubtitle = !string.IsNullOrWhiteSpace(header.RelativeLabel)
                ? header.RelativeLabel.ToUpper(CultureInfo.CurrentCulture)
                : string.Empty;
            DayHeaderSubtitleVisibility = !string.IsNullOrEmpty(DayHeaderSubtitle)
                ? Visibility.Visible
                : Visibility.Collapsed;
            DayCountText = HistoryDiaryPresentation.FormatItemCount(dayEntryCount);
            AccessibilityLabel = $"{header.AccessibilityLabel}, {DayCountText}";
        }

        public DateOnly Day { get; }

        public string DayHeaderTitle { get; }

        public string DayHeaderSubtitle { get; }

        public Visibility DayHeaderSubtitleVisibility { get; }

        public string DayCountText { get; }

        public string AccessibilityLabel { get; }

        public override string ToString() => AccessibilityLabel;
    }

    public sealed class HistoryItemViewModel : INotifyPropertyChanged
    {
        private readonly DictationHistoryEntry _entry;
        private HistoryDiffResult _diffResult;
        private bool _isSelectionMode;
        private bool _isSelected;
        private bool _isTranscriptExpanded;
        private bool _isShowingEdits;
        private HistoryEditsViewMode _editsViewMode;
        private bool _hasOverflow;
        private readonly bool _canCompare;
        private bool _isGlobalBusy;
        private bool _isRepolishingThisCard;
        private string? _rerunText;
        private string? _rerunAction;
        private bool _isPrimaryPasteTarget;
        private HistoryPolishReadiness _polishReadiness;
        private bool _hasAudioRecording;
        private long _audioDurationMs;
        private IReadOnlyList<float> _waveformPeaks;
        private bool _isPlaybackActive;
        private bool _isPlaying;
        private long _playbackPositionMs;
        private bool _isCopiedPrimary;
        private bool _isExportingAudio;
        private bool _hasTimingSidecar;
        private bool _isExportingSubtitles;
        private bool _isWaveformExpanded;
        private string? _inlineNotice;

        public HistoryItemViewModel(
            DictationHistoryEntry entry,
            bool isSelectionMode,
            bool isSelected,
            bool isTranscriptExpanded,
            bool isShowingEdits,
            HistoryEditsViewMode editsViewMode,
            HistoryDiffResult diffResult,
            bool isGlobalBusy,
            bool isRepolishingThisCard,
            bool isPrimaryPasteTarget,
            HistoryPolishReadiness polishReadiness,
            bool hasAudioRecording,
            long audioDurationMs,
            IReadOnlyList<float>? waveformPeaks,
            HistoryPlaybackSnapshot playbackSnapshot,
            bool isCopiedPrimary,
            string? inlineNotice,
            bool isExportingAudio = false,
            bool hasTimingSidecar = false,
            bool isExportingSubtitles = false,
            bool isWaveformExpanded = false,
            MeetingTitleEdit? titleEdit = null)
        {
            _entry = entry;
            _diffResult = diffResult ?? HistoryDiffResult.Empty;
            _isSelectionMode = isSelectionMode;
            _isSelected = isSelected;
            _isTranscriptExpanded = isTranscriptExpanded;
            _canCompare = HistoryDiaryPresentation.CanCompareEdits(entry);
            _isShowingEdits = isShowingEdits && _canCompare;
            _editsViewMode = editsViewMode;
            _isGlobalBusy = isGlobalBusy;
            _isRepolishingThisCard = isRepolishingThisCard;
            _isPrimaryPasteTarget = isPrimaryPasteTarget;
            _polishReadiness = polishReadiness;
            _hasAudioRecording = hasAudioRecording;
            _audioDurationMs = Math.Max(0L, audioDurationMs);
            _waveformPeaks = HistoryPlaybackPresentation.NormalizeOrFallbackPeaks(waveformPeaks);
            _isCopiedPrimary = isCopiedPrimary;
            _isExportingAudio = isExportingAudio;
            _hasTimingSidecar = hasTimingSidecar;
            _isExportingSubtitles = isExportingSubtitles;
            _isWaveformExpanded = isWaveformExpanded;
            _inlineNotice = inlineNotice;
            _titleEdit = titleEdit ?? new MeetingTitleEdit();

            Id = entry.Id;
            Text = entry.Text;
            OriginalText = entry.OriginalText ?? string.Empty;
            CardText = HistoryDiaryPresentation.ShownText(Text);
            CardOriginalText = HistoryDiaryPresentation.ShownText(OriginalText);
            var localCreated = entry.CreatedAt.ToLocalTime();
            CreatedDisplay = localCreated.ToString("f", CultureInfo.CurrentCulture);
            TimeDisplay = localCreated.ToString("t", CultureInfo.CurrentCulture);
            IsTemporary = entry.ExpiresAt is not null;
            HasPolishEdits = HistoryDiaryPresentation.HasPolishEdits(entry);

            FileChipVisibility = HistoryPresenter.IsFileTranscription(entry) ? Visibility.Visible : Visibility.Collapsed;
            RecoveryChipVisibility = IsTemporary ? Visibility.Visible : Visibility.Collapsed;
            RecoveryChipText = entry.ExpiresAt is { } expires
                ? FormatRecoveryExpiryChip(expires)
                : string.Empty;
            HeldSafelyChipVisibility = HistoryEntryKinds.IsHeld(entry) ? Visibility.Visible : Visibility.Collapsed;
            InterruptedChipVisibility = entry.MicrophoneRemoved ? Visibility.Visible : Visibility.Collapsed;

            _hasOverflow = ShouldOfferShowMore(DisplayedCopyText);
            ApplySnapshotFields(playbackSnapshot);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private readonly MeetingTitleEdit _titleEdit;

        public Guid MeetingId => _entry.MeetingId ?? Guid.Empty;

        public string? StoredMeetingTitle => HistoryMeetingTitle.Stored(_entry.TargetAppName);

        public string MeetingTitle => IsMeeting ? HistoryMeetingTitle.Shown(_entry.TargetAppName, _entry.CreatedAt) : string.Empty;

        public bool IsRenaming => IsMeeting && _titleEdit.IsOpenFor(MeetingId);

        public Visibility MeetingTitleButtonVisibility =>
            IsMeeting && !IsRenaming ? Visibility.Visible : Visibility.Collapsed;

        public Visibility MeetingTitleEditorVisibility => IsRenaming ? Visibility.Visible : Visibility.Collapsed;

        public bool CanRename => !_isSelectionMode;

        public string RenameMeetingName => $"{MeetingTitle}, Rename meeting";

        public string OpenMeetingName => $"Open {MeetingTitle}";

        public string TitleDraft => IsRenaming ? _titleEdit.Draft : string.Empty;

        public bool IsSavingTitle => IsRenaming && _titleEdit.IsSaving;

        public Visibility RenameFailedVisibility =>
            IsRenaming && _titleEdit.IsFailed ? Visibility.Visible : Visibility.Collapsed;

        public void NotifyTitleEdit() => Notify(
            nameof(MeetingTitleButtonVisibility),
            nameof(MeetingTitleEditorVisibility),
            nameof(TitleDraft),
            nameof(IsSavingTitle),
            nameof(RenameFailedVisibility));

        public DictationHistoryEntry Entry => _entry;

        public Guid Id { get; }

        public string Text { get; }

        public string OriginalText { get; }

        /// <summary>What the card draws: the start of a very long text. Copy and Paste give all of it.</summary>
        public string CardText { get; }

        public string CardOriginalText { get; }

        public Visibility CutNoteVisibility =>
            _isTranscriptExpanded && DisplayedCopyText.Length > HistoryDiaryPresentation.MaximumShownLength
                ? Visibility.Visible
                : Visibility.Collapsed;

        /// <summary>A failed meeting with no transcript has nothing of its own to copy.</summary>
        public bool CanCopy =>
            CanRunCardActions && !(IsMeeting && MeetingRecord.IsFailedTranscriptText(_entry.Text));

        public string CreatedDisplay { get; }

        public string TimeDisplay { get; }

        public bool IsTemporary { get; }

        public bool HasPolishEdits { get; }

        public bool HasAudioRecording => _hasAudioRecording;

        public long AudioDurationMs => _audioDurationMs;

        public Visibility FileChipVisibility { get; }

        public bool IsMeeting => _entry.MeetingId is not null;

        public string DeleteMenuText => IsMeeting ? "Delete meeting" : "Delete dictation";

        public Visibility MeetingChipVisibility =>
            _entry.MeetingId is not null ? Visibility.Visible : Visibility.Collapsed;

        public Visibility MeetingOpenButtonVisibility =>
            _entry.MeetingId is not null ? Visibility.Visible : Visibility.Collapsed;

        public Visibility NonMeetingCardActionVisibility =>
            _entry.MeetingId is null ? Visibility.Visible : Visibility.Collapsed;

        public Visibility RecoveryChipVisibility { get; }

        public string RecoveryChipText { get; }

        public Visibility HeldSafelyChipVisibility { get; }

        public Visibility InterruptedChipVisibility { get; }

        public string ProvenanceText => BuildProvenanceText(_entry, _hasAudioRecording, _audioDurationMs);

        public Visibility KeepButtonVisibility => IsTemporary ? Visibility.Visible : Visibility.Collapsed;

        public Visibility HasPolishEditsVisibility => HasPolishEdits ? Visibility.Visible : Visibility.Collapsed;

        public Visibility SelectionCheckBoxVisibility => _isSelectionMode ? Visibility.Visible : Visibility.Collapsed;

        public bool IsSelected => _isSelected;

        // What a screen reader calls this card's controls: a meeting is not a dictation.
        private string SpokenKind => IsMeeting ? "meeting" : "dictation";

        public string SelectionCheckBoxLabel => $"Select {SpokenKind} from {TimeDisplay}";

        public string CopyButtonName => $"Copy saved {SpokenKind}";

        public string MoreActionsName => $"More {SpokenKind} actions";

        public Visibility SelectedAccentVisibility =>
            _isSelectionMode && _isSelected ? Visibility.Visible : Visibility.Collapsed;

        public Visibility ActiveCardOutlineVisibility =>
            (_isSelectionMode && _isSelected) || _isPlaying ? Visibility.Visible : Visibility.Collapsed;

        public Visibility ShowEditsInactiveVisibility =>
            _canCompare && !_isShowingEdits ? Visibility.Visible : Visibility.Collapsed;

        public Visibility ShowEditsActiveVisibility =>
            HasPolishEdits && _isShowingEdits ? Visibility.Visible : Visibility.Collapsed;

        public Visibility ShowEditsPanelVisibility =>
            HasPolishEdits && _isShowingEdits ? Visibility.Visible : Visibility.Collapsed;

        public Visibility PolishedActiveVisibility =>
            _editsViewMode == HistoryEditsViewMode.Polished ? Visibility.Visible : Visibility.Collapsed;

        public Visibility PolishedInactiveVisibility =>
            _editsViewMode != HistoryEditsViewMode.Polished ? Visibility.Visible : Visibility.Collapsed;

        public Visibility MarkedUpActiveVisibility =>
            _editsViewMode == HistoryEditsViewMode.MarkedUp ? Visibility.Visible : Visibility.Collapsed;

        public Visibility MarkedUpInactiveVisibility =>
            _editsViewMode != HistoryEditsViewMode.MarkedUp ? Visibility.Visible : Visibility.Collapsed;

        public Visibility OriginalActiveVisibility =>
            _editsViewMode == HistoryEditsViewMode.Original ? Visibility.Visible : Visibility.Collapsed;

        public Visibility OriginalInactiveVisibility =>
            _editsViewMode != HistoryEditsViewMode.Original ? Visibility.Visible : Visibility.Collapsed;

        public HistoryEditsViewMode ActiveTranscriptViewMode =>
            HasPolishEdits && _isShowingEdits ? _editsViewMode : HistoryEditsViewMode.Polished;

        public IReadOnlyList<MarkedUpRun> MarkedUpRuns => _diffResult.Runs;

        public Visibility MarkedUpLegendVisibility =>
            HasPolishEdits
            && _isShowingEdits
            && _editsViewMode == HistoryEditsViewMode.MarkedUp
            && _diffResult.ChangeCount > 0
                ? Visibility.Visible
                : Visibility.Collapsed;

        public bool IsShowingOriginalView =>
            HasPolishEdits && _isShowingEdits && _editsViewMode == HistoryEditsViewMode.Original;

        public string ComparisonStatusText => _editsViewMode switch
        {
            HistoryEditsViewMode.Original => HistoryEditsPresentation.BeforePolishStatusText,
            HistoryEditsViewMode.MarkedUp => _diffResult.SummaryText,
            _ => HistoryEditsPresentation.PolishedStatusText,
        };

        public string CopyButtonGlyph => _isCopiedPrimary ? "\uE73E" : "\uE8C8";

        public string CopyButtonText => _isCopiedPrimary ? "Copied" : "Copy";

        public string DisplayedCopyText =>
            IsShowingOriginalView && !string.IsNullOrWhiteSpace(_entry.OriginalText)
                ? _entry.OriginalText
                : _entry.Text;

        public string DisplayText => DisplayedCopyText;

        public int TranscriptMaxLines => _isTranscriptExpanded || (_isShowingEdits && HasPolishEdits) ? 0 : 4;

        public Visibility ShowMoreToggleVisibility =>
            _hasOverflow && !(_isShowingEdits && HasPolishEdits) ? Visibility.Visible : Visibility.Collapsed;

        public string ShowMoreButtonText => _isTranscriptExpanded ? "Show less" : "Show more";

        public Visibility PlaybackRowVisibility => _hasAudioRecording ? Visibility.Visible : Visibility.Collapsed;

        public Visibility CollapsedPlaybackToggleVisibility =>
            _hasAudioRecording && !(_isPlaybackActive || _isWaveformExpanded)
                ? Visibility.Visible
                : Visibility.Collapsed;

        public Visibility ExpandedPlaybackRowVisibility =>
            _hasAudioRecording && (_isPlaybackActive || _isWaveformExpanded)
                ? Visibility.Visible
                : Visibility.Collapsed;

        public Visibility WaveformCollapseButtonVisibility =>
            _hasAudioRecording && !_isPlaybackActive && _isWaveformExpanded
                ? Visibility.Visible
                : Visibility.Collapsed;

        public bool CanTogglePlaybackCollapse => !_isGlobalBusy && !_isPlaybackActive;

        public bool IsWaveformExpanded => _isWaveformExpanded;

        public void SetWaveformExpanded(bool expanded)
        {
            if (_isWaveformExpanded == expanded)
            {
                return;
            }

            _isWaveformExpanded = expanded;
            Notify(
                nameof(IsWaveformExpanded),
                nameof(CollapsedPlaybackToggleVisibility),
                nameof(ExpandedPlaybackRowVisibility),
                nameof(WaveformCollapseButtonVisibility));
        }

        public bool CanTogglePlayback =>
            HistoryPlaybackPresentation.CanTogglePlayback(_hasAudioRecording, _isGlobalBusy, _isPlaying);

        public string PlaybackButtonGlyph => _isPlaying ? "\uE769" : "\uE768";

        public string PlaybackButtonAutomationName =>
            _isPlaying ? $"Pause recording from {TimeDisplay}" : $"Play recording from {TimeDisplay}";

        public string PlaybackScrubberLabel => $"Recording playback position, {PlaybackClockText}";

        public IReadOnlyList<float> WaveformPeaks => _waveformPeaks;

        public bool IsPlaybackActive => _isPlaybackActive;

        public double PlaybackProgress =>
            _isPlaybackActive && _audioDurationMs > 0
                ? Math.Clamp((double)_playbackPositionMs / _audioDurationMs, 0.0, 1.0)
                : 0.0;

        public string PlaybackCurrentClockText =>
            HistoryPlaybackPresentation.FormatClock(
                _isPlaybackActive ? Math.Clamp(_playbackPositionMs, 0L, Math.Max(0L, _audioDurationMs)) : 0L);

        public string PlaybackTotalClockText => HistoryPlaybackPresentation.FormatClock(_audioDurationMs);

        public string PlaybackClockText =>
            HistoryPlaybackPresentation.FormatClockDisplay(_playbackPositionMs, _audioDurationMs, _isPlaybackActive);

        public string InlineNoticeText => _inlineNotice ?? string.Empty;

        public Visibility InlineNoticeVisibility =>
            !string.IsNullOrWhiteSpace(_inlineNotice) ? Visibility.Visible : Visibility.Collapsed;

        public bool IsRepolishing => _isRepolishingThisCard;

        public Visibility RepolishingVisibility => _isRepolishingThisCard ? Visibility.Visible : Visibility.Collapsed;

        public bool CanRunCardActions => !_isGlobalBusy;

        public Visibility RepolishButtonVisibility =>
            _polishReadiness.IsEnabled ? Visibility.Visible : Visibility.Collapsed;

        public bool CanRepolish => _polishReadiness.CanRepolishEntry(_isGlobalBusy, IsTemporary);

        public Visibility SaveAudioVisibility =>
            _hasAudioRecording ? Visibility.Visible : Visibility.Collapsed;

        public string SaveAudioMenuText =>
            _isExportingAudio ? "Saving audio..." : "Save audio...";

        public bool CanSaveAudio =>
            _hasAudioRecording && !_isGlobalBusy && !_isExportingAudio;

        public Visibility ShowInExplorerVisibility =>
            HistoryPresenter.IsFileTranscription(_entry) && !string.IsNullOrWhiteSpace(_entry.SourceFilePath)
                ? Visibility.Visible
                : Visibility.Collapsed;

        public bool HasTimingSidecar => _hasTimingSidecar;

        public Visibility ExportSubtitlesVisibility =>
            HistoryPresenter.IsFileTranscription(_entry) && _hasTimingSidecar
                ? Visibility.Visible
                : Visibility.Collapsed;

        public bool CanExportSubtitles =>
            _hasTimingSidecar && !_isGlobalBusy && !_isExportingSubtitles;

        public string PasteButtonAutomationId => _isPrimaryPasteTarget ? "PasteHistoryButton" : string.Empty;

        public void SetSelectionState(bool isSelectionMode, bool isSelected)
        {
            if (_isSelectionMode == isSelectionMode && _isSelected == isSelected)
            {
                return;
            }

            _isSelectionMode = isSelectionMode;
            _isSelected = isSelected;
            Notify(
                nameof(CanRename),
                nameof(SelectionCheckBoxVisibility),
                nameof(IsSelected),
                nameof(SelectedAccentVisibility),
                nameof(ActiveCardOutlineVisibility));
        }

        public void SetPolishReadiness(HistoryPolishReadiness readiness)
        {
            if (_polishReadiness == readiness)
            {
                return;
            }

            _polishReadiness = readiness;
            Notify(nameof(RepolishButtonVisibility), nameof(CanRepolish));
        }

        public void SetCopiedPrimary(bool isCopied)
        {
            if (_isCopiedPrimary == isCopied)
            {
                return;
            }

            _isCopiedPrimary = isCopied;
            Notify(nameof(CopyButtonGlyph), nameof(CopyButtonText));
        }

        public void SetInlineNotice(string? notice)
        {
            var normalized = string.IsNullOrWhiteSpace(notice) ? null : notice.Trim();
            if (string.Equals(_inlineNotice, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _inlineNotice = normalized;
            Notify(nameof(InlineNoticeText), nameof(InlineNoticeVisibility));
        }

        /// <summary>The line about transcribing this entry again, with its Stop or Undo.</summary>
        public void SetRerunLine(string? text, string? action)
        {
            if (string.Equals(_rerunText, text, StringComparison.Ordinal) && string.Equals(_rerunAction, action, StringComparison.Ordinal))
            {
                return;
            }

            _rerunText = text;
            _rerunAction = action;
            Notify(nameof(RerunText), nameof(RerunVisibility), nameof(RerunActionText), nameof(RerunActionVisibility));
        }

        public string RerunText => _rerunText ?? string.Empty;

        public Visibility RerunVisibility => _rerunText is null ? Visibility.Collapsed : Visibility.Visible;

        public string RerunActionText => _rerunAction ?? string.Empty;

        public Visibility RerunActionVisibility => _rerunAction is null ? Visibility.Collapsed : Visibility.Visible;

        public void SetWaveformData(IReadOnlyList<float> peaks, long durationMs)
        {
            _waveformPeaks = peaks;
            if (durationMs > 0)
            {
                _audioDurationMs = durationMs;
            }

            Notify(
                nameof(WaveformPeaks),
                nameof(PlaybackProgress),
                nameof(PlaybackCurrentClockText),
                nameof(PlaybackTotalClockText),
                nameof(PlaybackClockText),
                nameof(PlaybackScrubberLabel),
                nameof(ProvenanceText));
        }

        public void MarkRecordingMissing()
        {
            if (!_hasAudioRecording)
            {
                return;
            }

            _hasAudioRecording = false;
            _isPlaybackActive = false;
            _isPlaying = false;
            _isWaveformExpanded = false;
            _playbackPositionMs = 0;
            Notify(
                nameof(PlaybackRowVisibility),
                nameof(CollapsedPlaybackToggleVisibility),
                nameof(ExpandedPlaybackRowVisibility),
                nameof(WaveformCollapseButtonVisibility),
                nameof(CanTogglePlayback),
                nameof(SaveAudioVisibility),
                nameof(CanSaveAudio),
                nameof(IsPlaybackActive),
                nameof(ActiveCardOutlineVisibility),
                nameof(ProvenanceText));
        }

        public void MarkTimingUnavailable()
        {
            if (!_hasTimingSidecar)
            {
                return;
            }

            _hasTimingSidecar = false;
            Notify(nameof(ExportSubtitlesVisibility), nameof(CanExportSubtitles));
        }

        public void SetPlaybackSnapshot(HistoryPlaybackSnapshot snapshot)
        {
            var wasActive = _isPlaybackActive;
            var wasPlaying = _isPlaying;
            var prevPos = _playbackPositionMs;
            var prevDuration = _audioDurationMs;
            var prevProgress = PlaybackProgress;
            var prevCurrentClock = PlaybackCurrentClockText;
            var prevTotalClock = PlaybackTotalClockText;

            ApplySnapshotFields(snapshot);
            if (wasActive == _isPlaybackActive
                && wasPlaying == _isPlaying
                && prevPos == _playbackPositionMs
                && prevDuration == _audioDurationMs)
            {
                return;
            }

            if (wasPlaying != _isPlaying)
            {
                Notify(nameof(PlaybackButtonGlyph), nameof(PlaybackButtonAutomationName), nameof(CanTogglePlayback));
            }

            if (wasActive != _isPlaybackActive)
            {
                Notify(
                    nameof(IsPlaybackActive),
                    nameof(CollapsedPlaybackToggleVisibility),
                    nameof(ExpandedPlaybackRowVisibility),
                    nameof(WaveformCollapseButtonVisibility),
                    nameof(CanTogglePlaybackCollapse));
            }

            if (wasPlaying != _isPlaying)
            {
                Notify(nameof(ActiveCardOutlineVisibility));
            }

            if (Math.Abs(prevProgress - PlaybackProgress) > 1e-6 || wasActive != _isPlaybackActive)
            {
                Notify(nameof(PlaybackProgress));
            }

            var currentClockChanged = !string.Equals(prevCurrentClock, PlaybackCurrentClockText, StringComparison.Ordinal);
            var totalClockChanged = !string.Equals(prevTotalClock, PlaybackTotalClockText, StringComparison.Ordinal);
            if (currentClockChanged)
            {
                Notify(nameof(PlaybackCurrentClockText));
            }

            if (totalClockChanged)
            {
                Notify(nameof(PlaybackTotalClockText));
            }

            if (currentClockChanged || totalClockChanged || wasActive != _isPlaybackActive)
            {
                Notify(nameof(PlaybackClockText), nameof(PlaybackScrubberLabel));
            }
        }

        private void ApplySnapshotFields(HistoryPlaybackSnapshot snapshot)
        {
            var isTarget = snapshot.ActiveEntryId == Id;
            _isPlaybackActive = isTarget;
            _isPlaying = isTarget && snapshot.IsPlaying;
            _playbackPositionMs = isTarget ? snapshot.PositionMs : 0;
            if (isTarget && snapshot.DurationMs > 0)
            {
                _audioDurationMs = snapshot.DurationMs;
            }
        }

        public void SetShowingEdits(
            bool isShowingEdits,
            HistoryEditsViewMode? initialMode = null,
            HistoryDiffResult? diffResult = null)
        {
            var modeChanged = initialMode is { } mode && _editsViewMode != mode;
            var diffChanged = diffResult is not null && !ReferenceEquals(_diffResult, diffResult);
            if (_isShowingEdits == isShowingEdits && !modeChanged && !diffChanged)
            {
                return;
            }

            _isShowingEdits = isShowingEdits && _canCompare;
            if (initialMode is { } nextMode)
            {
                _editsViewMode = nextMode;
            }

            if (diffResult is not null)
            {
                _diffResult = diffResult;
            }

            _hasOverflow = _hasOverflow || ShouldOfferShowMore(DisplayedCopyText);
            Notify(
                nameof(ShowEditsInactiveVisibility),
                nameof(ShowEditsActiveVisibility),
                nameof(ShowEditsPanelVisibility),
                nameof(ActiveTranscriptViewMode),
                nameof(PolishedActiveVisibility),
                nameof(PolishedInactiveVisibility),
                nameof(MarkedUpActiveVisibility),
                nameof(MarkedUpInactiveVisibility),
                nameof(OriginalActiveVisibility),
                nameof(OriginalInactiveVisibility),
                nameof(ComparisonStatusText),
                nameof(MarkedUpRuns),
                nameof(MarkedUpLegendVisibility),
                nameof(IsShowingOriginalView),
                nameof(DisplayedCopyText),
                nameof(DisplayText),
                nameof(TranscriptMaxLines),
                nameof(ShowMoreToggleVisibility));
        }

        public void SetEditsViewMode(HistoryEditsViewMode viewMode)
        {
            if (_editsViewMode == viewMode)
            {
                return;
            }

            _editsViewMode = viewMode;
            _hasOverflow = _hasOverflow || ShouldOfferShowMore(DisplayedCopyText);
            Notify(
                nameof(ActiveTranscriptViewMode),
                nameof(PolishedActiveVisibility),
                nameof(PolishedInactiveVisibility),
                nameof(MarkedUpActiveVisibility),
                nameof(MarkedUpInactiveVisibility),
                nameof(OriginalActiveVisibility),
                nameof(OriginalInactiveVisibility),
                nameof(ComparisonStatusText),
                nameof(MarkedUpLegendVisibility),
                nameof(IsShowingOriginalView),
                nameof(DisplayedCopyText),
                nameof(DisplayText),
                nameof(ShowMoreToggleVisibility));
        }

        public void SetTranscriptExpanded(bool isExpanded)
        {
            if (_isTranscriptExpanded == isExpanded)
            {
                return;
            }

            _isTranscriptExpanded = isExpanded;
            Notify(nameof(TranscriptMaxLines), nameof(ShowMoreButtonText), nameof(CutNoteVisibility));
        }

        public void MarkHasOverflow()
        {
            if (_hasOverflow)
            {
                return;
            }

            _hasOverflow = true;
            Notify(nameof(ShowMoreToggleVisibility));
        }

        public void SetOperationState(
            bool isGlobalBusy,
            bool isRepolishingThisCard,
            bool isPrimaryPasteTarget,
            bool isExportingAudio = false,
            bool isExportingSubtitles = false)
        {
            if (_isGlobalBusy == isGlobalBusy
                && _isRepolishingThisCard == isRepolishingThisCard
                && _isPrimaryPasteTarget == isPrimaryPasteTarget
                && _isExportingAudio == isExportingAudio
                && _isExportingSubtitles == isExportingSubtitles)
            {
                return;
            }

            _isGlobalBusy = isGlobalBusy;
            _isRepolishingThisCard = isRepolishingThisCard;
            _isPrimaryPasteTarget = isPrimaryPasteTarget;
            _isExportingAudio = isExportingAudio;
            _isExportingSubtitles = isExportingSubtitles;
            Notify(
                nameof(IsRepolishing),
                nameof(RepolishingVisibility),
                nameof(CanRunCardActions),
                nameof(CanCopy),
                nameof(CanTogglePlayback),
                nameof(CanTogglePlaybackCollapse),
                nameof(RepolishButtonVisibility),
                nameof(CanRepolish),
                nameof(SaveAudioMenuText),
                nameof(CanSaveAudio),
                nameof(CanExportSubtitles),
                nameof(PasteButtonAutomationId));
        }

        private void Notify(params string[] propertyNames)
        {
            if (PropertyChanged is null)
            {
                return;
            }

            foreach (var name in propertyNames)
            {
                PropertyChanged(this, new PropertyChangedEventArgs(name));
            }
        }

        private static string FormatRecoveryExpiryChip(DateTimeOffset expiresAt)
        {
            var localExpiry = expiresAt.ToLocalTime();
            var pattern = DateOnly.FromDateTime(localExpiry.DateTime) == DateOnly.FromDateTime(DateTime.Now)
                ? "t"
                : "g";
            return $"Recovery · expires {localExpiry.ToString(pattern, CultureInfo.CurrentCulture)}";
        }

        private static string BuildProvenanceText(
            DictationHistoryEntry entry,
            bool hasAudioRecording,
            long audioDurationMs)
        {
            var parts = new List<string>(5);

            if (hasAudioRecording && audioDurationMs > 0)
            {
                parts.Add(HistoryPlaybackPresentation.FormatClock(audioDurationMs));
            }

            parts.Add(HistoryDiaryPresentation.FormatEngineDisplayName(entry.EngineId));

            if (entry.WasPolished)
            {
                var polishName = HistoryDiaryPresentation.FormatPolishModelLabel(
                    entry.PolishModelId,
                    HistoryDiaryPresentation.ParsePolishProviderId(entry.PolishProviderId))
                    ?? HistoryDiaryPresentation.FormatPolishProviderLabel(entry.PolishProviderId);
                parts.Add(string.IsNullOrWhiteSpace(polishName) ? "AI Polish" : polishName);
            }
            else
            {
                parts.Add("Text cleanup");
            }

            if (!string.IsNullOrWhiteSpace(entry.LanguageCode))
            {
                parts.Add(LanguageCatalog.DisplayNameFor(entry.LanguageCode));
            }

            if (!hasAudioRecording)
            {
                if (HistoryPresenter.IsFileTranscription(entry))
                {
                    var fileName = !string.IsNullOrWhiteSpace(entry.SourceFilePath)
                        ? Path.GetFileName(entry.SourceFilePath)
                        : null;
                    parts.Add(string.IsNullOrWhiteSpace(fileName) ? "Transcribed file" : fileName);
                }
                // A meeting's audio lives on its own page, so its row makes no claim about it.
                else if (entry.MeetingId is null)
                {
                    parts.Add(string.IsNullOrWhiteSpace(entry.AudioFileName) ? "No recording" : "Recording unavailable");
                }
            }

            return string.Join(" · ", parts);
        }

        private static bool ShouldOfferShowMore(string text)
        {
            if (text.Length > 240)
            {
                return true;
            }

            var lineBreaks = 0;
            foreach (var ch in text)
            {
                if (ch == '\n' && ++lineBreaks >= 3)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// What a screen reader announces for this row.
        /// </summary>
        public override string ToString() =>
            $"{(IsMeeting ? MeetingTitle : CardText)}, {(IsMeeting ? "meeting recorded" : "dictated")} {CreatedDisplay}";
    }

    private void UpdateFilteredEmptyHistoryPresentation(string query, bool hasQuery)
    {
        var (emptyTitle, emptyScope) = _historyKindFilter switch
        {
            HistoryKindFilter.TranscribeFile => ("No matching transcribed files", "transcribed files"),
            HistoryKindFilter.Meeting => ("No matching meetings", "meetings"),
            _ => ("No matching dictations", "saved dictations"),
        };
        SetLiveText(HistorySearchEmptyTitle, emptyTitle);
        if (HistorySearchEmptyState is not null)
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(HistorySearchEmptyState, emptyTitle);
        }
        if (HistorySearchEmptyDescription is not null)
        {
            HistorySearchEmptyDescription.Text = hasQuery
                ? $"No {emptyScope} match “{query}” under the active filters."
                : $"No {emptyScope} match the active date filter.";
        }

        var hasDateFilter = _historyDateRangeFilter != HistoryDateRangeFilter.AnyTime;
        var hasAppFilter = !string.IsNullOrWhiteSpace(_historyAppFilter);
        var hasAnyFilter = hasDateFilter || hasAppFilter;
        if (HistoryEmptyClearSearchButton is not null)
        {
            HistoryEmptyClearSearchButton.Visibility = Visibility.Collapsed;
        }

        if (HistoryEmptyClearFiltersButton is not null)
        {
            HistoryEmptyClearFiltersButton.Content = hasQuery && hasAnyFilter
                ? "Clear search and filters"
                : hasQuery
                    ? "Clear search"
                    : "Clear filters";
            HistoryEmptyClearFiltersButton.Visibility = hasQuery || hasAnyFilter
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private void UpdateTabEmptyHistoryPresentation()
    {
        var (emptyTitle, emptyDesc, emptyAutomationName, showHotkey) = _historyKindFilter switch
        {
            HistoryKindFilter.TranscribeFile => (
                "No transcribed files yet",
                "Audio and video files you transcribe will appear here once saved.",
                "No transcribed files yet",
                false),
            HistoryKindFilter.Meeting => (
                "No meetings yet",
                "Recorded meetings will appear here once saved.",
                "No meetings yet",
                false),
            _ => (
                "Ready to Transcribe",
                "Press the record button or hold your shortcut to start dictating. Saved transcripts will appear here chronologically.",
                "No dictation history yet",
                true),
        };
        SetLiveText(HistoryEmptyTitle, emptyTitle);
        if (HistoryEmptyState is not null)
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(HistoryEmptyState, emptyAutomationName);
        }
        if (HistoryEmptyDescription is not null)
        {
            HistoryEmptyDescription.Text = emptyDesc;
        }

        if (HistoryDetailReadyHotkeyText is not null)
        {
            HistoryDetailReadyHotkeyText.Visibility = showHotkey ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}

public sealed class HistoryDiaryRowTemplateSelector : DataTemplateSelector
{
    public DataTemplate? DayHeaderTemplate { get; set; }

    public DataTemplate? CardTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item switch
    {
        MainWindow.HistoryDayHeaderViewModel => DayHeaderTemplate,
        MainWindow.HistoryItemViewModel => CardTemplate,
        _ => base.SelectTemplateCore(item),
    };

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) =>
        SelectTemplateCore(item);
}
