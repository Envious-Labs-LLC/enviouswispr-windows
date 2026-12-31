using EnviousWispr.Core.Localization;

namespace EnviousWispr.Presentation;

/// <summary>
/// Tracks saved vs. unsaved file transcription state and provides macOS #5489 copy for the Done
/// step notice, heading, and discard confirmation dialog.
/// </summary>
public sealed class FileTranscriptionSaveGuard
{
    public static string UnsavedHeading => Loc.T("Transcript not saved to History");
    public static string ReadyHeading => Loc.T("Your transcript is ready");
    public static string StoppedHeading => Loc.T("Stopped");

    public static string UnsavedDoneNotice => Loc.T("Copy or save this transcript before starting over.");
    public static string DeletedRowNotice =>
        Loc.T("You deleted this from History, so it is not saved there. Copy or save it before you leave.");
    public static string OnlyOriginalSavedNotice =>
        Loc.T("Your original words are saved to History. This cleaned version is not. Copy or save it before you leave.");

    public static string DiscardDialogTitle => Loc.T("Start over without saving?");
    public static string DiscardDialogConfirmLabel => Loc.T("Discard transcript");
    public static string DiscardDialogCancelLabel => Loc.T("Cancel");
    public static string TranscriptUnsavedWarning =>
        Loc.T("This transcript is not saved to History. Copy or save it first to keep it.");
    public static string CleanedVersionUnsavedWarning =>
        Loc.T("The cleaned version is not saved to History. Show it, then copy or save it first to keep it.");

    private bool _hasOutcome;
    private bool _isCompletedOutcome;
    private bool _isCancelledOutcome;
    private string? _displayedText;
    private string? _rawText;
    private string? _savedHistoryText;
    private Guid? _historyEntryId;
    private bool _historyRowWasDeleted;
    private bool _cleanedVersionSaved = true;

    public bool HasDocument => !string.IsNullOrWhiteSpace(_displayedText);

    public Guid? HistoryEntryId => _historyEntryId;

    public bool HistoryRowWasDeleted => _historyRowWasDeleted;

    public bool RawIsSavedToHistory =>
        HasDocument &&
        !_historyRowWasDeleted &&
        _historyEntryId.HasValue &&
        string.Equals(_savedHistoryText, _rawText ?? _displayedText, StringComparison.Ordinal);

    public bool IsSavedToHistory =>
        HasDocument &&
        !_historyRowWasDeleted &&
        _historyEntryId.HasValue &&
        string.Equals(_savedHistoryText, _displayedText, StringComparison.Ordinal) &&
        _cleanedVersionSaved;

    public bool HasUnsavedDocument =>
        HasDocument && (!IsSavedToHistory || _historyRowWasDeleted);

    public bool StartOverDiscardsUnsavedWork => HasUnsavedDocument;

    public bool NothingSavedToHistory =>
        HasDocument && !IsSavedToHistory && !_historyRowWasDeleted && !RawIsSavedToHistory;

    public bool ShowGoToReviewAction => NothingSavedToHistory;

    public string DiscardWarning =>
        RawIsSavedToHistory ? CleanedVersionUnsavedWarning : TranscriptUnsavedWarning;

    public string? DoneHeading
    {
        get
        {
            if (!_hasOutcome)
            {
                return null;
            }

            if (_isCancelledOutcome)
            {
                return StoppedHeading;
            }

            if (_isCompletedOutcome)
            {
                return NothingSavedToHistory ? UnsavedHeading : ReadyHeading;
            }

            return null;
        }
    }

    public string? HistorySaveNotice
    {
        get
        {
            if (!HasDocument || IsSavedToHistory)
            {
                return null;
            }

            if (_historyRowWasDeleted)
            {
                return DeletedRowNotice;
            }

            if (RawIsSavedToHistory)
            {
                return OnlyOriginalSavedNotice;
            }

            return UnsavedDoneNotice;
        }
    }

    public void RecordResult(
        bool isCompleted,
        bool isCancelled,
        string? displayedText,
        Guid? savedHistoryEntryId,
        string? rawTranscriptText = null,
        bool cleanedVersionSaved = true)
    {
        _hasOutcome = true;
        _isCompletedOutcome = isCompleted;
        _isCancelledOutcome = isCancelled;
        _displayedText = string.IsNullOrWhiteSpace(displayedText) ? null : displayedText;
        _rawText = string.IsNullOrWhiteSpace(rawTranscriptText) ? _displayedText : rawTranscriptText;
        _historyEntryId = savedHistoryEntryId;
        _savedHistoryText = savedHistoryEntryId.HasValue ? _rawText : null;
        _historyRowWasDeleted = false;
        _cleanedVersionSaved = savedHistoryEntryId.HasValue && cleanedVersionSaved;
    }

    public void UpdateCleanedVersionSaved(bool saved)
    {
        _cleanedVersionSaved = saved;
    }

    public void UpdateHistoryPresence(string? persistedText)
    {
        if (!_historyEntryId.HasValue)
        {
            return;
        }

        if (persistedText is null)
        {
            _historyRowWasDeleted = true;
            _savedHistoryText = null;
            return;
        }

        _historyRowWasDeleted = false;
        _savedHistoryText = persistedText;
    }

    public void MarkSavedToHistory(Guid entryId, string savedText, bool cleanedVersionSaved = true)
    {
        _historyEntryId = entryId;
        _savedHistoryText = savedText;
        _historyRowWasDeleted = false;
        _cleanedVersionSaved = cleanedVersionSaved;
    }

    public void Clear()
    {
        _hasOutcome = false;
        _isCompletedOutcome = false;
        _isCancelledOutcome = false;
        _displayedText = null;
        _rawText = null;
        _savedHistoryText = null;
        _historyEntryId = null;
        _historyRowWasDeleted = false;
        _cleanedVersionSaved = true;
    }
}
