using EnviousWispr.App.Pages;
using EnviousWispr.App.Services;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;
using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace EnviousWispr.App;

/// <summary>The Transcribe a File page: which file is in hand, which step is shown, and the way between them. Ref: #211, #924.</summary>
/// <remarks>
/// THE WINDOW HOLDS NO ENGINE. It hands the chosen path to <see cref="TranscribeFile"/>, which the app supplies, and
/// draws what comes back. <see cref="_filePage"/> alone says which step is on; nothing reads that from a control.
/// </remarks>
public sealed partial class MainWindow
{
    private readonly TranscribeFilePageState _filePage = new();
    private readonly FileTranscriptionSaveGuard _transcribeFileSaveGuard = new();
    private TranscribeFileMedia? _fileMedia;
    private string? _fileReadingName;
    private TranscribeFileProblem? _fileProblem;
    private CancellationTokenSource? _fileReading;
    private FilePageMemory? _filePageMemory;
    private int _transcribeFileGuardGeneration;
    private Task? _transcribeFilePresenceRefresh;
    private bool _isConfirmingDiscardTranscribe;
    private FileTranscriptionPolishMockData? _transcribeFileUatMock;

    /// <summary>Runs one file through the app's transcription; null until the app has an engine to offer.</summary>
    public Func<FileRunRequest, IProgress<FileTranscriptionProgress>, CancellationToken, Task<FileTranscriptionResult>>? TranscribeFile { get; set; }

    /// <summary>Reports completed shape-only Transcribe a File attempt metrics to the host observability pipeline.</summary>
    public Action<FileImportJourneySummary>? CaptureFileImportJourney { get; set; }

    private FilePageMemory FileMemory => _filePageMemory ??= new FilePageMemory(_dataDirectory);

    private TranscribeFilePageView? TranscribeFileView => _settingsPageView?.TranscribeFileSectionView?.TranscribeFilePage;

    internal void ApplyTranscribeFilePolishUatMock(FileTranscriptionPolishMockData mock)
    {
        ArgumentNullException.ThrowIfNull(mock);
        _transcribeFileUatMock = mock;
        HoldFile(new TranscribeFileMedia(
            mock.FileName, mock.FileName, (long)mock.Duration.TotalSeconds * 32_000, mock.Duration, "PCM", 16_000, Channels: 1, HasVideo: false));
        OpenPage("settings-transcribe-file");
        if (!mock.ShowStagedViewOnly)
        {
            StartFileMockRun(mock);
        }

        RefreshTranscribeFilePage();
    }

    public void ReceiveIncomingTranscribeFile(string rawPath, bool hasCompletedOnboarding = true)
    {
        if (!hasCompletedOnboarding || OnboardingView?.Visibility == Visibility.Visible)
        {
            SetOnboardingReliabilityNotice(Loc.T("Finish setting up EnviousWispr"),
                Loc.T("Finish setting up EnviousWispr, then open the file again."));
            return;
        }

        if (_filePage.IsRunning)
        {
            OpenPage("settings-transcribe-file");
            ShowMessage(
                Loc.T("Transcription in progress"),
                Loc.T("Finish or stop the current file transcription before opening another file."),
                InfoBarSeverity.Warning);
            return;
        }

        var check = MediaFileHandoffPolicy.ValidateIncomingFilePath(rawPath);
        if (!check.IsValid || check.ResolvedPath is null)
        {
            NoteUploadRefusalIfUnpicked(FileImportJourneySource.Incoming, "cannot_read");
            ShowMessage(
                check.ErrorTitle ?? Loc.T("Could not open file"),
                check.ErrorMessage ?? Loc.T("That file could not be opened."),
                InfoBarSeverity.Warning);
            return;
        }

        OpenPage("settings-transcribe-file");
        _ = ReplaceFileAsync(check.ResolvedPath, FileImportJourneySource.Incoming);
    }

    private async Task PickTranscribeFileAsync()
    {
        if (AbortIfTranscribeFileBusy())
        {
            return;
        }

        var picker = new FileOpenPicker();
        foreach (var type in MediaFileHandoffPolicy.SupportedExtensions)
        {
            picker.FileTypeFilter.Add(type);
        }

        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        if (await picker.PickSingleFileAsync() is { } file)
        {
            await ReplaceFileAsync(file.Path, FileImportJourneySource.File).ConfigureAwait(true);
        }
    }

    private bool AbortIfTranscribeFileBusy()
    {
        if (!_filePage.IsRunning)
        {
            return false;
        }

        ShowMessage(Loc.T("Not ready yet"), Loc.T("A file transcription is already running. Try again when it finishes."), InfoBarSeverity.Informational);
        return true;
    }

    /// <summary>The one way a file comes in, from the picker, a drop or another app: unsaved words are asked about first.</summary>
    private async Task ReplaceFileAsync(string path, FileImportJourneySource source)
    {
        var held = _fileMedia;
        if (AbortIfTranscribeFileBusy() || !await ConfirmDiscardUnsavedTranscribeFileAsync().ConfigureAwait(true) ||
            AbortIfTranscribeFileBusy() || _shuttingDownProductWindows)
        {
            return;
        }

        // Another file came in while the question was open, so this answer was about a transcript that is gone.
        if (!ReferenceEquals(held, _fileMedia))
        {
            return;
        }

        EmitAndClearDisplayedResultJourney(FileImportJourneyEnd.NewFile);
        LetGoOfFile();
        _filePage.Clear();
        _fileReadingName = Path.GetFileName(path);
        var reading = _fileReading = new CancellationTokenSource();
        RefreshTranscribeFilePage();
        TranscribeFileMedia? media;
        try
        {
            media = await FileMediaReader.ReadFactsAsync(path, reading.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!ReferenceEquals(reading, _fileReading) || _shuttingDownProductWindows)
        {
            return;
        }

        _fileReadingName = null;
        if (media is null)
        {
            NoteUploadRefusalIfUnpicked(source, "cannot_read");
            ShowFileProblem(TranscribeFileProblemKind.CannotRead);
            return;
        }

        BeginPickedFileJourney(source);
        HoldFile(media);
        RefreshTranscribeFilePage();
        _ = ReadFilePictureAsync(media, reading.Token);
    }

    private void HoldFile(TranscribeFileMedia media)
    {
        _fileMedia = media;
        _fileReadingName = null;
        _filePage.ChooseFile();
        FileImportJourney().NoteStepReached(FileImportJourneyStep.SetUp);
    }

    /// <summary>Everything about the file in hand goes: its words, its choices, its sound and what is still being read.</summary>
    private void LetGoOfFile()
    {
        _fileReading?.Cancel();
        _fileReading = null;
        _fileReadingName = null;
        _fileMedia = null;
        _fileProblem = null;
        _fileSpeechModel = null;
        _fileLanguage = null;
        _filePolishOff = false;
        _fileDocument = null;
        _transcribeFileGuardGeneration++;
        _transcribeFileSaveGuard.Clear();
        CloseFilePlayer(forget: true);
        TranscribeFileView?.SetupStep.SetPeaks(null);
        TranscribeFileView?.SetupStep.SetStill(null);
    }

    /// <summary>"New transcription", or the file's own X.</summary>
    private async Task StartOverWithFileAsync()
    {
        if (_filePage.IsRunning || !await ConfirmDiscardUnsavedTranscribeFileAsync().ConfigureAwait(true) || _filePage.IsRunning)
        {
            return;
        }

        EmitJourneysForStartOver();
        LetGoOfFile();
        _filePage.Clear();
        RefreshTranscribeFilePage();
    }

    private void EnsureTranscribeFileSectionReady()
    {
        EnsureSettingsPageLoaded();
        if (_settingsPageView is null)
        {
            return;
        }

        _settingsPageView.EnsureTranscribeFileSectionView(out var created);
        if (created && TranscribeFileView is { } page)
        {
            WireTranscribeFilePage(page);
            if (_fileMedia is { } media && _fileReading is { } reading)
            {
                _ = ReadFilePictureAsync(media, reading.Token);
            }
        }
    }

    private void WireTranscribeFilePage(TranscribeFilePageView page)
    {
        page.StepRequested += step => MoveFilePage(() => _filePage.Go(step), back: step < _filePage.Step);
        WireTranscribeFileDrop(page);

        page.StartStep.ChooseRequested += async (_, _) => await PickTranscribeFileAsync().ConfigureAwait(true);
        page.StartStep.ContinueRequested += (_, _) => MoveFilePage(_filePage.Continue);
        page.StartStep.RemoveRequested += async (_, _) => await StartOverWithFileAsync().ConfigureAwait(true);
        page.StartStep.HelpRequested += (_, _) => _ = AskAboutFileProblemAsync();

        page.SetupStep.ChangeFileRequested += async (_, _) => await PickTranscribeFileAsync().ConfigureAwait(true);
        page.SetupStep.RemoveRequested += async (_, _) => await StartOverWithFileAsync().ConfigureAwait(true);
        page.SetupStep.SubPageRequested += (_, sub) => OpenFileChoice(sub);
        page.SetupStep.SpeechChosen += (_, engine) => ChooseFileSpeechModel(engine);
        page.SetupStep.LanguageChosen += (_, code) => ChooseFileLanguage(code);
        page.SetupStep.PolishChosen += (_, on) => ChooseFilePolish(on);
        page.SetupStep.OpenPolishSettingsRequested += (_, _) => OpenPage("settings-ai-polish");
        page.SetupStep.ProblemHelpRequested += (_, _) => _ = AskAboutFileProblemAsync();

        page.WorkingStep.StopRequested += (_, _) => StopFileRun();

        WireTranscribeFileDone(page.DoneStep);
        AttachFilePlayer(page);
    }

    private void MoveFilePage(Func<bool> move, bool back = false)
    {
        if (!move())
        {
            return;
        }

        if (back)
        {
            FileImportJourney().NoteBackMove();
        }

        RefreshTranscribeFilePage();
    }

    /// <summary>
    /// Draws the page as things are now. Called after every change, here or in the speech model, AI Polish and History
    /// settings it depends on.
    /// </summary>
    internal void RefreshTranscribeFilePage()
    {
        if (_settings is null || _shuttingDownProductWindows)
        {
            return;
        }

        FileImportJourney().NoteScreenVisibility(
            _wasTranscribeFileScreenVisible,
            IsTranscribeFilePolishSetupActive(),
            FileTranscriptionPolishPresentation.ClassifyPolishBlockCategory(GetCurrentPolishReadiness()));
        if (TranscribeFileView is not { } page)
        {
            return;
        }

        page.Show(_filePage);
        switch (_filePage.Step)
        {
            case TranscribeFileStep.SetUp:
                ShowFileSetup(page);
                break;
            case TranscribeFileStep.Working:
                ShowFileWorking(page);
                break;
            case TranscribeFileStep.Done:
                ShowFileDone(page);
                break;
            default:
                var polish = CurrentFilePolish();
                page.StartStep.Show(
                    TranscribeFileText.Footer(TranscribeFileMoment.Before, polish.RunsWith, polish.IsHosted),
                    _fileMedia is { } media ? TranscribeFileText.Facts(media) : null,
                    _fileReadingName,
                    _fileProblem);
                page.ShowFooter(null);
                break;
        }

        SyncFilePlayer();
    }

    private bool IsTranscribeFilePolishSetupActive() =>
        !_filePage.HasDocument && _filePage.Step is (TranscribeFileStep.ChooseFile or TranscribeFileStep.SetUp);
}
