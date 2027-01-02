using EnviousWispr.App.Controls;
using EnviousWispr.App.Pages;
using EnviousWispr.App.Services;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;
using EnviousWispr.Core.Speakers;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation;
using EnviousWispr.Presentation.TranscribeFile;
using EnviousWispr.Services.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Storage.Pickers;

namespace EnviousWispr.App;

/// <summary>Done, step 4 of Transcribe a File: the finished words, and every way they leave the page. Ref: #211, #924.</summary>
public sealed partial class MainWindow
{
    private FileDocument? _fileDocument;
    private bool _isExportingFileSubtitles;

    /// <summary>The finished transcript on the page, with how the person wants to read it.</summary>
    private sealed class FileDocument(TranscribeFileMedia media, FileTranscriptionResult result, int? speakersHeard)
    {
        private TranscribeFileTextView _view;
        private IReadOnlyList<FileTranscriptLine>? _lines;
        private (string? Text, bool IsRead) _changes;

        public string Id { get; } = Guid.NewGuid().ToString("N");

        public TranscribeFileMedia Media { get; } = media;

        public FileTranscriptionResult Result { get; private set; } = result;

        /// <summary>The AI polish of the last run that was to polish these words; None when it was off.</summary>
        public PolishProvider Polish { get; private set; }

        /// <summary>The cloud AI that was given these words, in any run; None when they never left this PC.</summary>
        public PolishProvider SentTo { get; private set; }

        public bool SentToHostedOllama { get; private set; }

        public DateTimeOffset Date { get; private set; } = DateTimeOffset.Now;

        /// <summary>A sentence about the last run, or null.</summary>
        public string? Notice { get; set; }

        public bool ShowTimestamps { get; set; } = true;

        public bool IncludeNames { get; set; } = true;

        /// <summary>
        /// How many people were heard, or 0 when that is not known. A second cleanup does not listen again, so the first
        /// run's count stays. A stopped run has no times, and then the count is what it had found by then.
        /// </summary>
        public int Speakers => Result.Speakers is { } labels
            ? SpeakerTranscriptPresentation.People(labels).Count
            : Result.SpeakerNotice != SpeakerNotice.None ? 0
            : Result.Times is not null ? 1
            : speakersHeard ?? 0;

        public string Unpolished => Result.UnpolishedText ?? Result.Text;

        public bool HasCleanedVersion => FileTranscriptionPolishPresentation.HasAlternateOriginalView(
            Result.WasPolished, Result.Text, Result.UnpolishedText);

        public TranscribeFileTextView View
        {
            get => HasCleanedVersion ? _view : TranscribeFileTextView.Cleaned;
            set
            {
                _view = value;
                _lines = null;
            }
        }

        /// <summary>The words as they were heard. Marked up hands over the cleaned words, like Cleaned.</summary>
        public bool IsAsHeard => View == TranscribeFileTextView.Original;

        public IReadOnlyList<FileTranscriptLine> Lines => _lines ??= FileTranscriptLines.Build(
            Unpolished, Result.Text, Result.TimingSidecar, Result.Speakers, View);

        public string? ChangeSummary
        {
            get
            {
                if (!_changes.IsRead)
                {
                    _changes = (HasCleanedVersion ? HistoryEditsPresentation.ComputeDiff(Unpolished, Result.Text).SummaryText : null, true);
                }

                return _changes.Text;
            }
        }

        public void NoteSent(FilePolishChoice polish, bool sent)
        {
            if (sent)
            {
                SentTo = polish.Dictation;
                SentToHostedOllama = polish.IsHosted;
            }
        }

        public void Ran(FilePolishChoice polish)
        {
            Polish = polish.RunsWith;
            NoteSent(polish, Result.PolishUsedCloud);
        }

        public void Replace(FileTranscriptionResult newer, FilePolishChoice polish, bool sentToCloud)
        {
            Result = newer with { Times = newer.Times ?? Result.Times };
            Date = DateTimeOffset.Now;
            _lines = null;
            _changes = default;
            Ran(polish);
            NoteSent(polish, sentToCloud);
        }

        public void Name(SpeakerLabels named)
        {
            Result = Result with { Speakers = named };
            _lines = null;
        }
    }

    private void HoldFileDocument(FileTranscriptionResult result, FileJob job, string? notice)
    {
        _fileDocument = new FileDocument(job.Media, result, job.Counts.Speakers) { Notice = notice };
        _fileDocument.Ran(job.Polish);
    }

    private void WireTranscribeFileDone(TranscribeFileDoneView done)
    {
        done.ViewChosen += view => ChangeFileDocument(document => document.View = view);
        done.TimestampsToggled += on => ChangeFileDocument(document => document.ShowTimestamps = on);
        done.IncludeNamesToggled += on => ChangeFileDocument(document => document.IncludeNames = on);
        done.NameEntered += (documentId, voice, name) => RenameTranscribeFileSpeaker(documentId, voice, name);
        done.CopyRequested += async (_, _) => await CopyFileTranscriptAsync(done).ConfigureAwait(true);
        done.SaveTextRequested += async (_, _) => await SaveFileTranscriptAsync().ConfigureAwait(true);
        done.SaveSubtitlesRequested += async format => await ExportCurrentTranscribeFileSubtitlesAsync(format).ConfigureAwait(true);
        done.ShareRequested += (_, _) => ShareFileTranscript();
        done.GoToReviewRequested += (_, _) => GoToFileTranscript(done);
        done.ProblemHelpRequested += (_, _) => _ = AskAboutFileProblemAsync();
        done.VideoHiddenChanged += FileMemory.RememberVideoHidden;
    }

    // To the first words, with the keyboard on them; to the copy button when they take no focus.
    private static void GoToFileTranscript(TranscribeFileDoneView done)
    {
        if (done.FindName("DoneDocument") is FileTranscriptDocument transcript)
        {
            transcript.StartBringIntoView();
            transcript.Children.OfType<ScrollViewer>().FirstOrDefault()?.ChangeView(null, 0, null, disableAnimation: true);
            transcript.UpdateLayout();
            if (FocusManager.FindFirstFocusableElement(transcript) is Control first && first.Focus(FocusState.Programmatic))
            {
                return;
            }
        }

        ((done.FindName("DoneSide") as FrameworkElement)?.FindName("DoneSideCopyButton") as Control)?.Focus(FocusState.Programmatic);
    }

    private void ChangeFileDocument(Action<FileDocument> change)
    {
        if (_fileDocument is { } document)
        {
            change(document);
            RefreshTranscribeFilePage();
        }
    }

    private void ShowFileDone(TranscribeFilePageView page)
    {
        if (_fileDocument is not { } document)
        {
            return;
        }

        var result = document.Result;
        var title = _transcribeFileSaveGuard.DoneHeading == FileTranscriptionSaveGuard.UnsavedHeading ? FileTranscriptionSaveGuard.UnsavedHeading
            : _filePage.IsStopped ? FileTranscriptionSaveGuard.StoppedHeading
            : FileTranscriptionSaveGuard.ReadyHeading;
        string?[] notices =
        [
            document.Notice,
            result.SpeakerNotice switch
            {
                SpeakerNotice.Failed => SpeakerTranscriptPresentation.FailedSentence,
                SpeakerNotice.DidNotFinish => SpeakerTranscriptPresentation.DidNotFinishSentence,
                SpeakerNotice.NoWordTimes => SpeakerTranscriptPresentation.NoWordTimesSentence,
                _ => null,
            },
            // The problem line above says this one already; a reason that names a cause still shows.
            _fileProblem is not null && result.PolishFallbackReason == Loc.T("AI Polish could not run, so your original transcript was kept.")
                ? null
                : result.PolishFallbackReason,
            _transcribeFileSaveGuard.HistorySaveNotice,
        ];
        var outcome = result.WasPolished ? TranscribeFilePolishOutcome.Polished
            : document.Polish == PolishProvider.None ? TranscribeFilePolishOutcome.Off
            : TranscribeFilePolishOutcome.NotApplied;
        var provider = HistoryDiaryPresentation.ParsePolishProviderId(result.PolishProviderId) ?? document.Polish;
        var lines = document.Lines;
        var footer = TranscribeFileText.Footer(
            TranscribeFileMoment.After, document.SentTo, document.SentToHostedOllama, document.HasCleanedVersion);
        page.DoneStep.Show(new TranscribeFileDoneModel(
            document.Id,
            title,
            TranscribeFileText.DoneFacts(
                document.Media.Name,
                document.Media.Duration,
                HasCountedWords(result.DetectedLanguage ?? result.SpokenLanguage) ? TranscribeFileText.CountWords(document.IsAsHeard ? document.Unpolished : result.Text) : null,
                document.Speakers),
            TranscribeFileText.DoneChips(
                SpeechModels.For(result.SpeechModel ?? DictationFileEngine()).Name, outcome, provider, document.Date),
            TranscribeFileText.SavedText(_transcribeFileSaveGuard.IsSavedToHistory),
            _transcribeFileSaveGuard.IsSavedToHistory,
            notices.Where(notice => !string.IsNullOrWhiteSpace(notice)).Select(notice => notice!).Distinct().ToList(),
            _transcribeFileSaveGuard.ShowGoToReviewAction,
            document.View,
            document.HasCleanedVersion,
            document.ChangeSummary,
            document.ShowTimestamps,
            lines.Any(line => line.StartMs is not null),
            lines,
            result.Speakers is { } labels ? SpeakerTranscriptPresentation.People(labels) : Array.Empty<SpeakerPersonRow>(),
            document.IncludeNames,
            FileSubtitleHint(document),
            document.Media.HasVideo,
            footer,
            _fileProblem));
        page.ShowFooter(
            footer,
            new TranscribeFilePageButton(Loc.T("Change the polish"), () => MoveFilePage(_filePage.ChangePolish), Glyph: "\uE945"),
            new TranscribeFilePageButton(Loc.T("New transcription"), () => _ = StartOverWithFileAsync(), Glyph: "\uE74A", Quiet: true));
    }

    // Japanese and Chinese put no spaces between words, so a count of them would say one.
    private static bool HasCountedWords(string? language) =>
        language is null ||
        !(language.StartsWith("ja", StringComparison.OrdinalIgnoreCase) ||
          language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ||
          language.StartsWith("yue", StringComparison.OrdinalIgnoreCase));

    private static (string RawText, string? CleanedText, SubtitleTextMode Mode) SubtitleTarget(FileDocument document) =>
        !document.HasCleanedVersion ? (document.Result.Text, null, SubtitleTextMode.Original)
        : document.IsAsHeard ? (document.Unpolished, null, SubtitleTextMode.Original)
        : (document.Unpolished, document.Result.Text, SubtitleTextMode.Cleaned);

    private static string? FileSubtitleHint(FileDocument document)
    {
        var (raw, cleaned, mode) = SubtitleTarget(document);
        var timing = document.Result.TimingSidecar;
        return SubtitleExporter.GetImportCapabilities(raw, cleaned, timing, mode).CanExport ? null
            : (mode == SubtitleTextMode.Cleaned && SubtitleExporter.GetImportCapabilities(raw, null, timing, SubtitleTextMode.Original).CanExport
                ? SubtitleUnavailableReason.CleanedTimingUnavailable
                : SubtitleUnavailableReason.MissingOrInvalidTiming).ToUserMessage();
    }

    // What Copy, Save and Share give: the words on screen, under their speakers' names when there are any and they are wanted.
    private static string FileDocumentText(FileDocument document) =>
        document.Result.Speakers is { } labels && document.IncludeNames
            ? SpeakerTranscriptPresentation.Document(labels, document.Unpolished, document.IsAsHeard)
            : document.IsAsHeard ? document.Unpolished : document.Result.Text;

    private async Task CopyFileTranscriptAsync(TranscribeFileDoneView done)
    {
        if (_fileDocument is not { } document)
        {
            return;
        }

        var text = FileDocumentText(document);
        _displayedResultJourney?.NoteCopyPressed();
        ClearClipboardBusyMessage();
        var copied = await WindowsClipboardText.TryCopyAsync(text).ConfigureAwait(true);
        if (_shuttingDownProductWindows)
        {
            return;
        }

        // Again: an earlier press may have answered while this one waited.
        ClearClipboardBusyMessage();
        if (!copied)
        {
            ShowMessage(Loc.T("Not copied"), ClipboardBusyMessage, InfoBarSeverity.Error);
            return;
        }

        // A result that replaced this one while the copy waited was not copied.
        if (ReferenceEquals(document, _fileDocument) && string.Equals(FileDocumentText(document), text, StringComparison.Ordinal))
        {
            done.ShowCopied();
        }
    }

    private async Task SaveFileTranscriptAsync()
    {
        if (_fileDocument is not { } document)
        {
            return;
        }

        // What was on screen when it was pressed: the view can change while the picker is open.
        var text = FileDocumentText(document);
        var resultJourney = _displayedResultJourney;
        var picker = new FileSavePicker
        {
            SuggestedFileName = SubtitleExporter.SuggestDefaultStem(document.Media.Name, Loc.T("Transcript")),
            DefaultFileExtension = ".txt",
        };
        picker.FileTypeChoices.Add(Loc.T("Text"), [".txt"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        if (await picker.PickSaveFileAsync() is not { } file)
        {
            return;
        }

        try
        {
            await File.WriteAllTextAsync(file.Path, text).ConfigureAwait(true);
            RecordDisplayedResultSaved(resultJourney, file.Name);
            ShowMessage(Loc.T("Saved"), Loc.T("The transcript was saved."), InfoBarSeverity.Success);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowMessage(Loc.T("Not saved"), Loc.T("The transcript could not be written there. Choose another place."), InfoBarSeverity.Error);
        }
    }

    private async Task ExportCurrentTranscribeFileSubtitlesAsync(SubtitleFormat format)
    {
        if (_isExportingFileSubtitles || _fileDocument is not { } document)
        {
            return;
        }

        var resultJourney = _displayedResultJourney;
        _isExportingFileSubtitles = true;
        try
        {
            var (raw, cleaned, mode) = SubtitleTarget(document);
            var timing = document.Result.TimingSidecar;
            var speakers = document.Result.Speakers is { } labels && document.IncludeNames
                ? SpeakerSubtitles.Segments(labels, cleaned: mode == SubtitleTextMode.Cleaned)
                : null;
            var saved = await WindowsHistoryExportService.ExportSubtitlesWithPickerAsync(
                this,
                document.Media.Name,
                format,
                _ => Task.FromResult(SubtitleExporter.Export(raw, cleaned, timing, mode, format, speakers: speakers)),
                CancellationToken.None).ConfigureAwait(true);
            if (saved.Outcome == SubtitleSaveOutcome.Succeeded)
            {
                RecordDisplayedResultSaved(resultJourney, format == SubtitleFormat.Srt ? ".srt" : ".vtt");
                ShowMessage(Loc.T("Saved"), Loc.T("The subtitle file was saved."), InfoBarSeverity.Success);
            }
            else if (saved.Outcome != SubtitleSaveOutcome.Cancelled)
            {
                ShowMessage(
                    saved.ErrorTitle ?? Loc.T("Subtitles could not be saved"),
                    saved.ErrorMessage ?? Loc.T("Windows could not save the subtitle file."),
                    saved.Outcome == SubtitleSaveOutcome.Unavailable ? InfoBarSeverity.Warning : InfoBarSeverity.Error);
            }
        }
        finally
        {
            _isExportingFileSubtitles = false;
        }
    }
}
