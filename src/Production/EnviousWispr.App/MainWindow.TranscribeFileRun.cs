using System.Diagnostics;
using EnviousWispr.App.Pages;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;
using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>One job at a time on the Transcribe a File page: start it, follow it, stop it, and say how it ended. Ref: #924.</summary>
/// <remarks>The job belongs to the window, so it goes on while another page is open.</remarks>
public sealed partial class MainWindow
{
    private FileJob? _fileJob;

    /// <summary>
    /// AI Polish again over a transcript that is not in History, from its words before AI Polish. Saves nothing; the
    /// result holds the given transcript itself when there is no new version.
    /// </summary>
    public Func<FileTranscriptionResult, FileTranscriptionPolishConsent, IProgress<FileTranscriptionProgress>, CancellationToken, Task<FileCleanAgainResult>>? CleanFileTranscriptAgain { get; set; }

    /// <summary>Holds on to the AI as it is now. What comes back says whether a model is still that one.</summary>
    public Func<FileTranscriptionPolishConsent, Func<string?, bool, bool>>? HoldFilePolish { get; set; }

    /// <summary>One run, with everything it was started with. What it reports counts only while it is the job in hand.</summary>
    private sealed class FileJob(TranscribeFileMedia media, FilePolishChoice polish, FilePaceSample? pace, bool cleanAgain) : IDisposable
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        public TranscribeFileMedia Media { get; } = media;

        public FilePolishChoice Polish { get; } = polish;

        public bool CleanAgain { get; } = cleanAgain;

        public CancellationTokenSource Stop { get; } = new();

        public FileTimeLeft TimeLeft { get; } = new(
            FilePace.Expected(pace, media.Duration, polish.RunsWith != PolishProvider.None, cleanAgain));

        public TranscribeFileRunCounts Counts { get; private set; } = new(TimeSpan.Zero, media.Duration, IsPolishing: cleanAgain);

        public string? TranscribingLeft { get; private set; }

        public string? CleaningLeft { get; private set; }

        public void Note(TranscribeFileRunCounts counts)
        {
            Counts = counts;
            if (!counts.IsPolishing && !counts.IsFindingSpeakers && !counts.IsLoadingModel && counts.AudioTotal is { } total)
            {
                TranscribingLeft = TimeLeft.Transcribing(counts.AudioDone, total, _clock.Elapsed) is { } left ? FilePace.LeftText(left) : null;
            }

            if (counts is { IsPolishing: true, SectionsTotal: { } sections })
            {
                CleaningLeft = TimeLeft.Cleaning(counts.SectionsDone ?? 0, sections, _clock.Elapsed) is { } left ? FilePace.LeftText(left) : null;
            }
        }

        public void Dispose() => Stop.Dispose();
    }

    private void ShowFileWorking(TranscribeFilePageView page)
    {
        if (_fileJob is not { } job)
        {
            return;
        }

        // Cleaning again leaves the speech model alone, so a dictation may start beside it.
        var footer = TranscribeFileText.Footer(
            TranscribeFileMoment.During, job.Polish.RunsWith, job.Polish.IsHosted, pausesDictation: !job.CleanAgain);
        page.WorkingStep.Show(TranscribeFileText.Working(
            job.Counts,
            job.Media.Name,
            job.Media.Duration,
            polishing: job.Polish.RunsWith != PolishProvider.None,
            job.CleanAgain,
            job.TimeLeft.Title,
            job.TranscribingLeft,
            job.CleaningLeft,
            job.Stop.IsCancellationRequested,
            footer));
        page.ShowFooter(footer);
    }

    private async Task StartFileRunAsync()
    {
        if (_filePage.IsRunning || _fileMedia is not { } media || _filePage.HasDocument)
        {
            return;
        }

        // AI polish was changed since the page was drawn. The new one is shown, and waits for a press of its own.
        var polish = CurrentFilePolish();
        if (polish != _shownFilePolish)
        {
            RefreshTranscribeFilePage();
            return;
        }

        if (_transcribeFileUatMock is { } mock)
        {
            StartFileMockRun(mock);
            RefreshTranscribeFilePage();
            return;
        }

        var check = MediaFileHandoffPolicy.ValidateIncomingFilePath(media.Path);
        if (!check.IsValid || check.ResolvedPath is null)
        {
            FileImportJourney().NoteStartRefused("cannot_read");
            ShowFileProblem(TranscribeFileProblemKind.CannotRead);
            return;
        }

        var speech = CurrentFileSpeechModel();
        if (!HasFileSpeechModel(speech))
        {
            FileImportJourney().NoteStartRefused("engine_not_ready");
            ShowFileProblem(TranscribeFileProblemKind.ModelNotInstalled);
            return;
        }

        if (TranscribeFile is not { } transcribe)
        {
            FileImportJourney().NoteStartRefused("engine_not_ready");
            ShowMessage(Loc.T("Not ready yet"), Loc.T("Transcription is still starting. Try again in a moment."), InfoBarSeverity.Informational);
            return;
        }

        var engine = speech.Chosen ?? DictationFileEngine();
        // A language of its own needs the model named: dictation's engine keeps its own language.
        var request = new FileRunRequest(
            check.ResolvedPath, _fileLanguage is null ? speech.Chosen : engine, _fileLanguage, polish.Consent);
        EnsurePickedFileForStagedStart();
        var journey = FileImportJourney();
        var followsDictation = FileTranscriptionPolishPresentation.DoesFollowDictationPolishPolicy(
            GetCurrentPolishReadiness(), polish.Consent.Enabled);
        if (BeginFileJob(new FileJob(media, polish, FileMemory.PaceOf(engine), cleanAgain: false)) is not { } job)
        {
            return;
        }

        var (progress, wasAdmitted) = BeginTrackedFileTranscriptionRun(journey, followsDictation, job);
        FileTranscriptionResult result;
        try
        {
            result = await transcribe(request, progress, job.Stop.Token).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            result = job.Stop.IsCancellationRequested
                ? new(FileTranscriptionOutcome.Cancelled, string.Empty, 0, TimeSpan.Zero)
                : new(FileTranscriptionOutcome.Failed, string.Empty, 0, TimeSpan.Zero);
        }

        if (!EndFileJob(job))
        {
            return;
        }

        TakeFileResult(result, job, journey, wasAdmitted(), followsDictation);
    }

    private FileJob? BeginFileJob(FileJob job)
    {
        if (!_filePage.StartRun())
        {
            job.Dispose();
            return null;
        }

        _fileJob = job;
        _fileProblem = null;
        RefreshTranscribeFilePage();
        return job;
    }

    // False when the window closed under it. Nothing else can take the job's place: a new one waits for this.
    private bool EndFileJob(FileJob job)
    {
        if (!ReferenceEquals(_fileJob, job))
        {
            return false;
        }

        _fileJob = null;
        job.Dispose();
        return !_shuttingDownProductWindows;
    }

    private void StopFileRun()
    {
        if (_fileJob is not { } job || job.Stop.IsCancellationRequested)
        {
            return;
        }

        FileImportJourney().NoteStopped();
        job.Stop.Cancel();
        // The page stays on Working until the job has settled.
        RefreshTranscribeFilePage();
    }

    private void ShowFileProgress(FileJob job, FileTranscriptionProgress progress)
    {
        if (!ReferenceEquals(_fileJob, job))
        {
            return;
        }

        job.Note(new TranscribeFileRunCounts(
            progress.AudioDone,
            progress.AudioTotal ?? job.Media.Duration,
            progress.LoadingModel is not null,
            progress.IsFindingSpeakers,
            progress.IsPolishing,
            progress.WordsSoFar,
            progress.SpeakersFound,
            progress.SectionActive,
            progress.SectionsDone,
            progress.SectionsTotal,
            progress.Turns));
        if (TranscribeFileView is { } page)
        {
            ShowFileWorking(page);
        }
    }

    private void TakeFileResult(
        FileTranscriptionResult result, FileJob job, FileImportJourneyTracker journey, bool admitted, bool followsDictation)
    {
        if (result.Outcome == FileTranscriptionOutcome.Refused)
        {
            journey.NoteRefusal(FileTranscriptionStepState.ClassifyStartRefusal(result.Refusal));
            _filePage.EndRun(hasWords: false, stopped: false);
            ShowFileProblem(result.Refusal is { Refusal: SessionHoldRefusal.Dictation }
                ? TranscribeFileProblemKind.DictationRunning
                : TranscribeFileProblemKind.OtherHolder);
            return;
        }

        var hasWords = !string.IsNullOrWhiteSpace(result.Text);
        // A Stop during the cleanup still completes, with the words as they were heard.
        var stopped = result.Outcome == FileTranscriptionOutcome.Cancelled ||
            (result.Outcome == FileTranscriptionOutcome.Completed && result.Error?.Code == AppErrorCode.Cancelled) ||
            (result.Outcome == FileTranscriptionOutcome.Completed && !result.WasPolished && job.Stop.IsCancellationRequested);
        RecordTranscribeFileResultJourney(journey, result, admitted, followsDictation, hasWords);
        if (App.PaceSampleOf(result) is { } sample)
        {
            FileMemory.Remember(sample);
        }

        _transcribeFileGuardGeneration++;
        _transcribeFileSaveGuard.RecordResult(
            isCompleted: result.Outcome == FileTranscriptionOutcome.Completed,
            isCancelled: result.Outcome == FileTranscriptionOutcome.Cancelled,
            displayedText: hasWords ? result.Text : null,
            savedHistoryEntryId: result.SavedHistoryEntryId,
            rawTranscriptText: hasWords ? result.Text : null,
            cleanedVersionSaved: result.SavedHistoryEntryId.HasValue);
        _filePage.EndRun(hasWords, stopped);
        if (hasWords)
        {
            HoldFileDocument(result, job, result.Outcome == FileTranscriptionOutcome.Failed
                ? Loc.T("Transcription stopped part way. The words so far are below.")
                : null);
        }

        TranscribeFileProblemKind? problem = result.Outcome switch
        {
            FileTranscriptionOutcome.Completed or FileTranscriptionOutcome.Empty when !hasWords && !stopped => TranscribeFileProblemKind.NoSpeech,
            FileTranscriptionOutcome.Completed when !stopped && !result.WasPolished && result.PolishFallbackReason is not null =>
                TranscribeFileProblemKind.PolishFailed,
            FileTranscriptionOutcome.Failed when hasWords => null,
            FileTranscriptionOutcome.Failed when result.UnloadableModel is not null => TranscribeFileProblemKind.ModelDidNotLoad,
            FileTranscriptionOutcome.Failed when result.FileUnreadable => TranscribeFileProblemKind.CannotRead,
            FileTranscriptionOutcome.Failed => TranscribeFileProblemKind.Failed,
            _ => null,
        };
        FinishFileRun(problem, stopped);
    }

    /// <summary>The page, the pop-up and the card for a run that has settled.</summary>
    private void FinishFileRun(TranscribeFileProblemKind? problem, bool stopped)
    {
        if (!_wasTranscribeFileScreenVisible && !stopped)
        {
            ShowFileFinishedCard(needsAttention: problem is not null && (problem != TranscribeFileProblemKind.PolishFailed || !_filePage.HasDocument));
        }

        if (problem is { } kind)
        {
            ShowFileProblem(kind);
            return;
        }

        RefreshTranscribeFilePage();
    }

    // On the window when it is up, else on the pill: the page promised to say when it is ready.
    private void ShowFileFinishedCard(bool needsAttention)
    {
        var title = needsAttention ? Loc.T("Your file needs attention") : FileTranscriptionSaveGuard.ReadyHeading;
        var name = _fileMedia?.Name ?? string.Empty;
        ShowMessage(title, name, needsAttention ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
        var open = new Button { Content = Loc.T("Open") };
        AutomationProperties.SetName(open, Loc.Format("Open {0}", name));
        open.Click += (_, _) => OpenPage("settings-transcribe-file");
        OperationInfoBar.ActionButton = open;
        if ((!AppWindow.IsVisible || !_windowInFront) && !_overlayWindow.IsActiveNonPreview)
        {
            SetSessionStatus(DictationStatus.Advisory(title, new PillAction(Loc.T("Open"), PillActionKind.OpenFileTranscription)));
        }
    }

    private void ShowFileProblem(TranscribeFileProblemKind kind)
    {
        var engine = CurrentFileSpeechModel().Chosen ?? DictationFileEngine();
        _fileProblem = TranscribeFileProblems.For(kind, _filePage.HasDocument, SpeechModels.For(engine).Name);
        RefreshTranscribeFilePage();
        if (_wasTranscribeFileScreenVisible)
        {
            _ = AskAboutFileProblemAsync();
        }
    }

    /// <summary>The pop-up for the problem on the page. Closing it leaves the quiet line with "Show help".</summary>
    private async Task AskAboutFileProblemAsync()
    {
        if (_fileProblem is not { } problem || WindowRoot.XamlRoot is not { } root)
        {
            return;
        }

        var media = _fileMedia;
        var answer = await TranscribeFileProblemDialog.AskAsync(
            root,
            WindowRoot.ActualTheme,
            problem,
            media is null ? null : TranscribeFileText.Facts(media),
            // Listening is what helps when no speech was found.
            problem.Secondary == TranscribeFileProblemAction.ChangeModel && problem.Primary == TranscribeFileProblemAction.ChooseAnotherFile
                ? _filePlayer
                : null,
            async dialog => await TryShowContentDialogAsync(dialog).ConfigureAwait(true) ?? ContentDialogResult.None).ConfigureAwait(true);
        // The file or its problem changed while the pop-up was up: the answer is about something that is gone.
        if (_shuttingDownProductWindows || !ReferenceEquals(problem, _fileProblem) || !ReferenceEquals(media, _fileMedia) || _filePage.IsRunning)
        {
            return;
        }

        switch (answer)
        {
            case TranscribeFileProblemAction.ChooseAnotherFile:
                await PickTranscribeFileAsync().ConfigureAwait(true);
                break;
            case TranscribeFileProblemAction.TryAgain:
                await StartFileRunAsync().ConfigureAwait(true);
                break;
            case TranscribeFileProblemAction.ChangeModel:
                OpenFileChoice(TranscribeFileSubPage.SpeechModel);
                break;
            case TranscribeFileProblemAction.CleanAgain:
                // On to Set up, where the person sees what it will run with and presses the button.
                MoveFilePage(_filePage.ChangePolish);
                break;
            case TranscribeFileProblemAction.ReadItNow:
                _fileProblem = null;
                RefreshTranscribeFilePage();
                break;
            case null:
                break;
        }
    }

    private async Task CleanFileAgainAsync()
    {
        if (_filePage.IsRunning || !_filePage.HasDocument || _fileDocument is not { } document || _fileMedia is not { } media)
        {
            return;
        }

        var polish = CurrentFilePolish();
        if (polish != _shownFilePolish)
        {
            RefreshTranscribeFilePage();
            return;
        }

        if (polish.RunsWith == PolishProvider.None)
        {
            // Nothing is thrown away and History keeps its version: the page shows the words as they were heard.
            document.View = document.HasCleanedVersion ? TranscribeFileTextView.Original : document.View;
            _filePage.Go(TranscribeFileStep.Done);
            RefreshTranscribeFilePage();
            return;
        }

        // What was shown is what runs, whatever is changed in the settings from here on.
        var isSameAi = HoldFilePolish?.Invoke(polish.Consent);
        await RefreshTranscribeFileHistoryPresenceAsync().ConfigureAwait(true);
        if (_isRepolishing)
        {
            ShowMessage(Loc.T("Not ready yet"), Loc.T("History is writing a new version. Try again when it finishes."), InfoBarSeverity.Informational);
            return;
        }

        var wasStopped = _filePage.IsStopped;
        if (!ReferenceEquals(document, _fileDocument) ||
            BeginFileJob(new FileJob(
                media, polish, document.Result.SpeechModel is { } engine ? FileMemory.PaceOf(engine) : null, cleanAgain: true)) is not { } job)
        {
            return;
        }

        FileImportJourney().NoteRepolished();
        var turns = document.Result.Speakers?.Turns;
        job.Note(job.Counts with
        {
            AudioDone = media.Duration ?? document.Result.AudioDone,
            Words = document.Result.WordsRead,
            Speakers = document.Speakers is > 0 and var heard ? heard : null,
            Turns = turns,
        });
        var (kept, why) = _transcribeFileSaveGuard.IsSavedToHistory && _transcribeFileSaveGuard.HistoryEntryId is { } entry
            ? await CleanSavedFileAgainAsync(job, document, entry, isSameAi).ConfigureAwait(true)
            : await CleanUnsavedFileAgainAsync(job, document).ConfigureAwait(true);
        var stopped = job.Stop.IsCancellationRequested;
        if (!EndFileJob(job))
        {
            return;
        }

        _filePage.EndRun(hasWords: true, stopped: wasStopped && !kept);
        document.Notice = why ?? (kept ? null : Loc.T("The earlier version is still here."));
        if (kept)
        {
            document.View = TranscribeFileTextView.Cleaned;
        }

        FinishFileRun(kept || stopped ? null : TranscribeFileProblemKind.PolishFailed, stopped);
    }

    /// <summary>A transcript in History goes through History's own re-polish, and what it saved is what the page shows.</summary>
    private async Task<(bool Kept, string? Why)> CleanSavedFileAgainAsync(
        FileJob job, FileDocument document, Guid entryId, Func<string?, bool, bool>? isSameAi)
    {
        _isRepolishing = true;
        UpdateHistorySelectionDependentButtons();
        try
        {
            var run = new HistoryRepolishRun(OnPart: part => DispatcherQueue.TryEnqueue(() =>
            {
                // Before each part goes out, so a run that is stopped or fails later still says where the words went.
                document.NoteSent(
                    job.Polish,
                    FileTranscriptionPolishPresentation.IsCloudOrHostedProvider(job.Polish.Dictation, job.Polish.IsHosted));
                if (ReferenceEquals(_fileJob, job))
                {
                    job.Note(job.Counts with { SectionActive = part.Part, SectionsDone = part.Part - 1, SectionsTotal = part.Parts });
                    if (TranscribeFileView is { } page)
                    {
                        ShowFileWorking(page);
                    }
                }
            }), IsSameAi: isSameAi);
            var written = await _session.History.PrepareRepolishAsync(entryId, run, job.Stop.Token).ConfigureAwait(true);
            while (written.Question is { } question && !_session.Closing)
            {
                if (!await AskToRepolishLongEntryAsync(question).ConfigureAwait(true))
                {
                    await job.Stop.CancelAsync().ConfigureAwait(true);
                    return (false, null);
                }

                written = await _session.History
                    .PrepareRepolishAsync(entryId, run with { Approved = question }, job.Stop.Token).ConfigureAwait(true);
            }

            // Stop pressed after the last part was written still keeps the earlier version.
            if (written.Proposal is not { } proposal || job.Stop.IsCancellationRequested)
            {
                return (false, written.Status is HistoryRepolishStatus.Stopped or HistoryRepolishStatus.Written
                    ? null
                    : RepolishFailureText(written.Status));
            }

            // History asks with both versions side by side. Here nobody is asked, so a version cleaned only in part never
            // takes the place of a whole one.
            if (proposal.Note is not null && document.Result is { WasPolished: true, PolishFallbackReason: null })
            {
                return (false, Loc.T("AI Polish could not clean every part, so the version you had was kept."));
            }

            var kept = await _session.History.KeepRepolishAsync(proposal).ConfigureAwait(true);
            if (!kept.Succeeded || kept.Entry is not { } entry)
            {
                return (false, RepolishFailureText(kept.Status));
            }

            var provider = HistoryDiaryPresentation.ParsePolishProviderId(proposal.ProviderId) ?? job.Polish.Dictation;
            document.Replace(
                document.Result with
                {
                    Text = entry.Text,
                    Speakers = entry.Speakers ?? document.Result.Speakers,
                    WasPolished = true,
                    PolishFallbackReason = proposal.Note,
                    PolishProviderId = proposal.ProviderId,
                    PolishModelId = proposal.ModelId,
                    PolishUsedCloud = FileTranscriptionPolishPresentation.IsCloudOrHostedProvider(provider, job.Polish.IsHosted),
                },
                job.Polish,
                sentToCloud: false);
            _transcribeFileGuardGeneration++;
            _transcribeFileSaveGuard.RecordResult(
                isCompleted: true, isCancelled: false, displayedText: entry.Text, savedHistoryEntryId: entryId);
            _ = NotifyHistoryChangedAsync();
            return (true, null);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return (false, job.Stop.IsCancellationRequested ? null : RepolishFailureText(HistoryRepolishStatus.Failed));
        }
        finally
        {
            _isRepolishing = false;
            UpdateHistorySelectionDependentButtons();
        }
    }

    private async Task<(bool Kept, string? Why)> CleanUnsavedFileAgainAsync(FileJob job, FileDocument document)
    {
        if (CleanFileTranscriptAgain is not { } clean)
        {
            return (false, Loc.T("Transcription is still starting. Try again in a moment."));
        }

        try
        {
            var cleaned = await clean(
                document.Result,
                job.Polish.Consent,
                new Progress<FileTranscriptionProgress>(progress => ShowFileProgress(job, progress)),
                job.Stop.Token).ConfigureAwait(true);
            document.NoteSent(job.Polish, cleaned.SentToCloud);
            if (cleaned.Status != FileCleanAgainStatus.Cleaned)
            {
                return (false, cleaned.Reason);
            }

            document.Replace(cleaned.Result, job.Polish, cleaned.SentToCloud);
            _transcribeFileGuardGeneration++;
            _transcribeFileSaveGuard.RecordResult(
                isCompleted: true,
                isCancelled: false,
                displayedText: cleaned.Result.Text,
                savedHistoryEntryId: cleaned.Result.SavedHistoryEntryId,
                rawTranscriptText: cleaned.Result.UnpolishedText ?? cleaned.Result.Text,
                cleanedVersionSaved: false);
            await RefreshTranscribeFileHistoryPresenceAsync().ConfigureAwait(true);
            return (true, null);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return (false, null);
        }
    }

    private void StartFileMockRun(FileTranscriptionPolishMockData mock)
    {
        if (_fileMedia is not { } media ||
            BeginFileJob(new FileJob(media, CurrentFilePolish(), pace: null, cleanAgain: false)) is not { } job)
        {
            return;
        }

        EnsurePickedFileForStagedStart();
        var journey = FileImportJourney();
        journey.NoteStartRequested();
        EndFileJob(job);
        TakeFileResult(
            new FileTranscriptionResult(
                FileTranscriptionOutcome.Completed,
                mock.CleanedText,
                Pieces: 3,
                mock.Duration,
                EngineId: "uat-mock",
                DetectedLanguage: "en",
                RawText: mock.OriginalText,
                TimingSidecar: mock.TimingSidecar,
                UnpolishedText: mock.OriginalText,
                WasPolished: mock.WasPolished,
                PolishFallbackReason: mock.FallbackReason),
            job,
            journey,
            admitted: true,
            followsDictation: true);
    }
}
