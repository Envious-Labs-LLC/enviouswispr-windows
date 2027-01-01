using EnviousWispr.App.Services;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;

namespace EnviousWispr.App;

/// <summary>The Transcribe a File page: choose, stage, watch it go, stop, copy, save, or export subtitles. Ref: #211, macOS #2648, #4706, #5044.</summary>
/// <remarks>
/// THE WINDOW HOLDS NO ENGINE. It hands the chosen path to <see cref="TranscribeFile"/>, which the app supplies, and
/// draws what comes back; the job, the engine and the dictation's claim on it are the app's.
/// </remarks>
public sealed partial class MainWindow
{
    private CancellationTokenSource? _transcribeFileRun;
    private bool _transcribeFilePolishing;
    private int _transcribeFileCopyVersion;
    private bool _transcribeFileDropZoneHovering;
    private bool _transcribeFileDropZoneDragActive;
    private string? _stagedTranscribeFilePath;
    private string? _lastTranscribedFilePath;
    private FileTranscriptionResult? _lastTranscribeFileResult;
    private readonly FileTranscriptionSaveGuard _transcribeFileSaveGuard = new();
    private int _transcribeFileGuardGeneration;
    private Task? _transcribeFilePresenceRefresh;
    private bool _isConfirmingDiscardTranscribe;
    private bool _isExportingFileSubtitles;
    private bool? _transcribeFileLocalPolishPreference;
    private (PolishProvider Provider, bool IsHostedOllama, string? ModelId)? _transcribeFileCloudOptInTarget;
    private bool _isUpdatingTranscribeFilePolishToggle;
    private FileTranscriptionResultViewMode _activeTranscribeFileView = FileTranscriptionResultViewMode.Cleaned;
    private FileTranscriptionPolishMockData? _transcribeFileUatMock;

    /// <summary>Runs one file through the app's transcription; null until the app has an engine to offer.</summary>
    public Func<Presentation.TranscribeFile.FileRunRequest, IProgress<FileTranscriptionProgress>, CancellationToken, Task<FileTranscriptionResult>>? TranscribeFile { get; set; }

    /// <summary>Reports completed shape-only Transcribe a File attempt metrics to the host observability pipeline.</summary>
    public Action<FileImportJourneySummary>? CaptureFileImportJourney { get; set; }

    internal void ApplyTranscribeFilePolishUatMock(FileTranscriptionPolishMockData mock)
    {
        ArgumentNullException.ThrowIfNull(mock);
        _transcribeFileUatMock = mock;
        OpenPage("settings-transcribe-file");
        if (mock.ShowStagedViewOnly)
        {
            _stagedTranscribeFilePath = mock.FileName;
            SyncTranscribeFileStateToView();
            return;
        }

        _stagedTranscribeFilePath = null;
        ShowTranscribeFileResult(CreateMockTranscribeFileResult(mock), mock.FileName);
    }

    public void ReceiveIncomingTranscribeFile(string rawPath, bool hasCompletedOnboarding = true)
    {
        if (!hasCompletedOnboarding || OnboardingView?.Visibility == Visibility.Visible)
        {
            SetOnboardingReliabilityNotice(Loc.T("Finish setting up EnviousWispr"),
                Loc.T("Finish setting up EnviousWispr, then open the file again."));
            return;
        }

        if (_transcribeFileRun is not null)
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

        BeginPickedFileJourney(FileImportJourneySource.Incoming);
        _stagedTranscribeFilePath = check.ResolvedPath;
        OpenPage("settings-transcribe-file");
        SyncTranscribeFileStateToView();
    }

    internal async void TranscribeFileChooseButton_Click(object sender, RoutedEventArgs e) =>
        await PickAndStartFileTranscriptionAsync().ConfigureAwait(true);

    internal async void TranscribeFileStartButton_Click(object sender, RoutedEventArgs e)
    {
        var stagedPath = _stagedTranscribeFilePath;
        if (string.IsNullOrWhiteSpace(stagedPath))
        {
            SyncTranscribeFileStateToView();
            return;
        }

        if (_transcribeFileRun is not null)
        {
            FileImportJourney().NoteStartRefused("engine_busy");
            ShowMessage(
                Loc.T("Not ready yet"),
                Loc.T("A file transcription is already running. Try again when it finishes."),
                InfoBarSeverity.Informational);
            return;
        }

        if (_transcribeFileUatMock is { } uatMock &&
            string.Equals(stagedPath, uatMock.FileName, StringComparison.Ordinal))
        {
            EnsurePickedFileForStagedStart();
            _stagedTranscribeFilePath = null;
            SyncTranscribeFileStateToView();
            FileImportJourney().NoteStartRequested();
            ShowTranscribeFileResult(CreateMockTranscribeFileResult(uatMock), stagedPath, FileImportJourney(), admittedInRun: true, followsDictation: true);
            return;
        }

        var check = MediaFileHandoffPolicy.ValidateIncomingFilePath(stagedPath);
        if (!check.IsValid || check.ResolvedPath is null)
        {
            FileImportJourney().NoteStartRefused("cannot_read");
            _stagedTranscribeFilePath = null;
            SyncTranscribeFileStateToView();
            ShowMessage(
                check.ErrorTitle ?? Loc.T("File unavailable"),
                check.ErrorMessage ?? Loc.T("That file is no longer available on disk."),
                InfoBarSeverity.Warning);
            return;
        }

        EnsurePickedFileForStagedStart();
        var startJourney = FileImportJourney();
        startJourney.NoteStartRequested();
        if (!await ConfirmDiscardUnsavedTranscribeFileAsync().ConfigureAwait(true))
        {
            startJourney.NoteRefusal("discard_cancelled");
            return;
        }

        _stagedTranscribeFilePath = null;
        SyncTranscribeFileStateToView();
        await StartFileTranscriptionAsync(check.ResolvedPath, check.ResolvedPath, startAlreadyRequested: true).ConfigureAwait(true);
    }

    internal void TranscribeFileClearStagedButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_stagedTranscribeFilePath))
        {
            FileImportJourney().NoteBackMove();
        }

        _stagedTranscribeFilePath = null;
        SyncTranscribeFileStateToView();
    }

    internal async void TranscribeFileDropZone_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_stagedTranscribeFilePath is not null)
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source && IsInsideInteractiveChildButton(source))
        {
            return;
        }

        e.Handled = true;
        await PickAndStartFileTranscriptionAsync().ConfigureAwait(true);
    }

    private async Task PickAndStartFileTranscriptionAsync()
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
        var file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            return;
        }

        await ConfirmDiscardAndStartPickedFileAsync(file.Path, FileImportJourneySource.File).ConfigureAwait(true);
    }

    internal void TranscribeFileDropZone_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            _transcribeFileDropZoneDragActive = true;
            UpdateTranscribeDropZoneVisualState();
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = Loc.T("Drop audio or video file to transcribe");
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.IsContentVisible = true;
        }
        else
        {
            _transcribeFileDropZoneDragActive = false;
            UpdateTranscribeDropZoneVisualState();
            e.AcceptedOperation = DataPackageOperation.None;
        }
    }

    internal void TranscribeFileDropZone_DragLeave(object sender, DragEventArgs e)
    {
        _transcribeFileDropZoneDragActive = false;
        UpdateTranscribeDropZoneVisualState();
    }

    internal async void TranscribeFileDropZone_Drop(object sender, DragEventArgs e)
    {
        _transcribeFileDropZoneDragActive = false;
        _transcribeFileDropZoneHovering = false;
        UpdateTranscribeDropZoneVisualState();

        if (!e.DataView.Contains(StandardDataFormats.StorageItems) || AbortIfTranscribeFileBusy())
        {
            return;
        }

        var items = await e.DataView.GetStorageItemsAsync();
        if (items.Count == 0)
        {
            return;
        }

        if (items[0] is Windows.Storage.StorageFile file)
        {
            var ext = Path.GetExtension(file.Path);
            if (!MediaFileHandoffPolicy.IsSupportedExtension(ext))
            {
                NoteUploadRefusalIfUnpicked(FileImportJourneySource.Drop, "unsupported_format");
                var display = string.IsNullOrWhiteSpace(ext) ? Loc.T("This file type") : $"'{ext}'";
                ShowMessage(Loc.T("Unsupported file type"), Loc.Format("{0} is not a supported audio or video format.", display), InfoBarSeverity.Warning);
                return;
            }

            await ConfirmDiscardAndStartPickedFileAsync(file.Path, FileImportJourneySource.Drop).ConfigureAwait(true);
        }
    }

    private bool AbortIfTranscribeFileBusy()
    {
        if (TranscribeFile is not null && _transcribeFileRun is null)
        {
            return false;
        }

        ShowMessage(Loc.T("Not ready yet"), _transcribeFileRun is null ? Loc.T("Transcription is still starting. Try again in a moment.") : Loc.T("A file transcription is already running. Try again when it finishes."), InfoBarSeverity.Informational);
        return true;
    }

    private async Task ConfirmDiscardAndStartPickedFileAsync(string filePath, FileImportJourneySource source)
    {
        if (AbortIfTranscribeFileBusy() || !await ConfirmDiscardUnsavedTranscribeFileAsync().ConfigureAwait(true) || AbortIfTranscribeFileBusy())
        {
            return;
        }

        BeginPickedFileJourney(source);
        _stagedTranscribeFilePath = null;
        SyncTranscribeFileStateToView();
        await StartFileTranscriptionAsync(filePath).ConfigureAwait(true);
    }

    private async Task StartFileTranscriptionAsync(string filePath, string? restoreStagedOnRefusal = null, bool startAlreadyRequested = false)
    {
        if (TranscribeFile is not { } transcribe || _transcribeFileRun is not null)
        {
            RecordFileStartRefusal(_transcribeFileRun is not null ? "engine_busy" : "engine_not_ready", startAlreadyRequested);
            if (!string.IsNullOrWhiteSpace(restoreStagedOnRefusal))
            {
                _stagedTranscribeFilePath = restoreStagedOnRefusal;
                SyncTranscribeFileStateToView();
            }

            ShowMessage(Loc.T("Not ready yet"), _transcribeFileRun is null ? Loc.T("Transcription is still starting. Try again in a moment.") : Loc.T("A file transcription is already running. Try again when it finishes."), InfoBarSeverity.Informational);
            return;
        }

        using var run = new CancellationTokenSource();
        _transcribeFileRun = run;
        _stagedTranscribeFilePath = null;
        SyncTranscribeFileStateToView();
        TranscribeFileChooseButton.IsEnabled = false;
        TranscribeFileCancelButton.Visibility = Visibility.Visible;
        TranscribeFileProgress.Value = 0;
        TranscribeFileProgress.IsIndeterminate = true;
        TranscribeFileProgress.Visibility = Visibility.Visible;
        SetTranscribeFileStep(FileTranscriptionStepState.StartStep);
        _transcribeFileWorkingText = Loc.Format("Working on {0}...", Path.GetFileName(filePath));
        _transcribeFileLoadingModel = false;
        ShowTranscribeFileStatus(_transcribeFileWorkingText);
        BringTranscribeFileStopIntoView();
        var polishConsent = BuildCurrentFilePolishConsent();
        var model = CurrentFileSpeechModel().Chosen;
        var followsDictation = FileTranscriptionPolishPresentation.DoesFollowDictationPolishPolicy(
            GetCurrentPolishReadiness(), IsEffectiveOllamaModelHosted(), polishConsent.Enabled);
        var runJourney = FileImportJourney();
        var (trackedProgress, wasAdmitted) = BeginTrackedFileTranscriptionRun(runJourney, followsDictation, startAlreadyRequested);
        FileTranscriptionResult? result = null;
        try
        {
            result = await transcribe(new(filePath, model, Language: null, polishConsent), trackedProgress, run.Token).ConfigureAwait(true);
            ShowTranscribeFileResult(result, filePath, runJourney, wasAdmitted(), followsDictation);
        }
        finally
        {
            _transcribeFileRun = null;
            _transcribeFilePolishing = false;
            if (result?.Outcome == FileTranscriptionOutcome.Refused && !string.IsNullOrWhiteSpace(restoreStagedOnRefusal))
            {
                _stagedTranscribeFilePath = restoreStagedOnRefusal;
            }

            // The choice was for this file. A start that never happened keeps it for the next try.
            if (result?.Outcome != FileTranscriptionOutcome.Refused)
            {
                _fileSpeechModel = null;
            }

            TranscribeFileChooseButton.IsEnabled = true;
            TranscribeFileCancelButton.Visibility = Visibility.Collapsed;
            TranscribeFileProgress.Visibility = Visibility.Collapsed;
            SyncTranscribeFileStateToView();
            UpdateTranscribeDropZoneVisualState();
        }
    }

    internal void TranscribeFileCancelButton_Click(object sender, RoutedEventArgs e)
    {
        FileImportJourney().NoteStopped();
        _transcribeFileRun?.Cancel();
        SetTranscribeFileStep(FileTranscriptionStepState.ChooseFileStep);
        ShowTranscribeFileStatus(Loc.T("Stopping after the piece in progress..."));
    }

    private void ShowTranscribeFileProgress(FileTranscriptionProgress progress)
    {
        // THE JOB HAS THE SESSION: the last file's words go now, and not before - a refused start keeps them.
        EmitAndClearDisplayedResultJourney(FileImportJourneyEnd.NewFile);
        _transcribeFileSaveGuard.Clear();
        ApplyTranscribeFileSaveNoticeUi();
        TranscribeFileResultPanel.Visibility = Visibility.Collapsed;
        SetTranscribeFileStep(FileTranscriptionStepState.StepForProgress(progress));
        _transcribeFilePolishing = progress.IsPolishing;
        if (progress.IsPolishing)
        {
            TranscribeFileProgress.IsIndeterminate = true;
            ShowTranscribeFileStatus(FileTranscriptionPolishPresentation.PolishingStatusText);
            return;
        }

        if (ShowTranscribeFileFindingSpeakers(progress) || ShowTranscribeFileBeforeFirstPiece(progress))
        {
            return;
        }

        if (progress.AudioTotal is { TotalSeconds: > 0 } total)
        {
            var fraction = Math.Clamp(progress.AudioDone / total, 0, 1);
            TranscribeFileProgress.IsIndeterminate = false;
            TranscribeFileProgress.Value = fraction;
            ShowTranscribeFileStatus(Loc.Format("Transcribed {0} of {1}", Minutes(progress.AudioDone), Minutes(total)));
        }
        else
        {
            ShowTranscribeFileStatus(Loc.Format("Transcribed {0}", Minutes(progress.AudioDone)));
        }
    }

    private void ShowTranscribeFileResult(FileTranscriptionResult result, string filePath, FileImportJourneyTracker? runJourney = null, bool? admittedInRun = null, bool followsDictation = true)
    {
        // A START THAT WAS REFUSED CHANGES NOTHING ELSE ON THE PAGE: the words from the last file stay where they were.
        if (result.Outcome == FileTranscriptionOutcome.Refused)
        {
            (runJourney ?? FileImportJourney()).NoteRefusal(FileTranscriptionStepState.ClassifyStartRefusal(result.Refusal));
            SetTranscribeFileStep(FileTranscriptionStepState.StepForOutcome(result.Outcome));
            ShowTranscribeFileStatus(RefusalSentence(result.Refusal));
            return;
        }

        _lastTranscribeFileResult = result;
        _lastTranscribedFilePath = filePath;
        _activeTranscribeFileView = FileTranscriptionResultViewMode.Cleaned;
        var completedCleanly = result.Outcome == FileTranscriptionOutcome.Completed && !string.IsNullOrWhiteSpace(result.Text);
        SetTranscribeFileStep(FileTranscriptionStepState.StepForOutcome(result.Outcome), isDone: completedCleanly);

        var (status, showText) = result.Outcome switch
        {
            FileTranscriptionOutcome.Completed => (Loc.Format("Done: {0} of audio.", Minutes(result.AudioDone)), true),
            FileTranscriptionOutcome.Empty => (Loc.T("No speech was found in that file."), false),
            FileTranscriptionOutcome.Cancelled when string.IsNullOrWhiteSpace(result.Text) => (Loc.T("Stopped."), false),
            FileTranscriptionOutcome.Cancelled => (Loc.T("Stopped. The words so far are below."), true),
            FileTranscriptionOutcome.Failed when result.UnloadableModel is { } unloadable =>
                (FileSpeechModelPresentation.CouldNotLoadText(unloadable), false),
            FileTranscriptionOutcome.Failed when string.IsNullOrWhiteSpace(result.Text) && result.FileUnreadable =>
                (FileTranscriptionResult.UnreadableFileSentence, false),
            FileTranscriptionOutcome.Failed when string.IsNullOrWhiteSpace(result.Text) =>
                (Loc.T("That file could not be transcribed. Choose Dictation Settings -> Engine to check the engine."), false),
            FileTranscriptionOutcome.Failed => (Loc.T("Transcription stopped part way. The words so far are below."), true),
            _ => (Loc.T("That file could not be transcribed."), false),
        };
        RecordTranscribeFileResultJourney(runJourney ?? FileImportJourney(), result, admittedInRun, followsDictation, showText);
        ShowTranscribeFileStatus(status);
        TranscribeFileResultPanel.Visibility = showText ? Visibility.Visible : Visibility.Collapsed;
        ApplyCurrentTranscribeFileView(showText);
        _transcribeFileSaveGuard.RecordResult(
            isCompleted: result.Outcome == FileTranscriptionOutcome.Completed,
            isCancelled: result.Outcome == FileTranscriptionOutcome.Cancelled,
            displayedText: showText ? result.Text : null,
            savedHistoryEntryId: result.SavedHistoryEntryId,
            rawTranscriptText: showText ? result.Text : null,
            cleanedVersionSaved: result.SavedHistoryEntryId.HasValue);
        ApplyTranscribeFileSaveNoticeUi();
        ResetTranscribeFileCopyVisual();
        SyncTranscribeFileStateToView();
    }

    internal void TranscribeFileCleanWithPolishToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingTranscribeFilePolishToggle || TranscribeFileCleanWithPolishToggle is not { IsEnabled: true } toggle)
        {
            return;
        }

        var readiness = GetCurrentPolishReadiness();
        var isOllamaHosted = IsEffectiveOllamaModelHosted();
        var activeModelId = EffectiveFilePolishModelId(readiness.Provider);
        if (_transcribeFileUatMock is null &&
            FileTranscriptionPolishPresentation.IsCloudOrHostedProvider(readiness.Provider, isOllamaHosted))
        {
            _transcribeFileCloudOptInTarget = toggle.IsOn ? (readiness.Provider, isOllamaHosted, activeModelId) : null;
        }
        else
        {
            _transcribeFileLocalPolishPreference = toggle.IsOn;
        }

        var state = ResolveTranscribeFileToggleState(readiness, isOllamaHosted, activeModelId);
        FileImportJourney().NotePolishChoiceChanged();
        UpdateTranscribeFilePrivacyBannerUi(state, isOllamaHosted);
    }

    internal void TranscribeFileResultCleanedTab_Click(object sender, RoutedEventArgs e) =>
        SwitchTranscribeFileView(FileTranscriptionResultViewMode.Cleaned);

    internal void TranscribeFileResultOriginalTab_Click(object sender, RoutedEventArgs e) =>
        SwitchTranscribeFileView(FileTranscriptionResultViewMode.Original);

    private void SwitchTranscribeFileView(FileTranscriptionResultViewMode mode)
    {
        if (_activeTranscribeFileView == mode || _lastTranscribeFileResult is not { } result)
        {
            return;
        }

        _activeTranscribeFileView = mode;
        ApplyCurrentTranscribeFileView(!string.IsNullOrWhiteSpace(result.Text));
        ResetTranscribeFileCopyVisual();
        SyncTranscribeFileStateToView();
    }

    internal void UpdateTranscribeFilePolishToggleUi()
    {
        UpdateTranscribeFileModelCard();

        if (TranscribeFilePolishCard is not null)
        {
            TranscribeFilePolishCard.Visibility = _transcribeFileRun is null
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        var readiness = GetCurrentPolishReadiness();
        var isOllamaHosted = IsEffectiveOllamaModelHosted();
        var activeModelId = EffectiveFilePolishModelId(readiness.Provider);
        var state = ResolveTranscribeFileToggleState(readiness, isOllamaHosted, activeModelId);

        if (TranscribeFileCleanWithPolishToggle is not null && TranscribeFileCleanWithPolishHelperText is not null)
        {
            _isUpdatingTranscribeFilePolishToggle = true;
            try
            {
                TranscribeFileCleanWithPolishToggle.IsEnabled = state.IsEnabled;
                TranscribeFileCleanWithPolishToggle.IsOn = state.IsChecked;
            }
            finally
            {
                _isUpdatingTranscribeFilePolishToggle = false;
            }

            TranscribeFileCleanWithPolishHelperText.Text = state.HelperText;
        }

        FileImportJourney().NoteScreenVisibility(
            _wasTranscribeFileScreenVisible,
            IsTranscribeFilePolishSetupActive(),
            FileTranscriptionPolishPresentation.ClassifyPolishBlockCategory(readiness));
        UpdateTranscribeFilePrivacyBannerUi(state, isOllamaHosted);
    }

    private bool IsEffectiveOllamaModelHosted() =>
        IsSelectedOllamaModelHosted() ||
        (!string.IsNullOrWhiteSpace(_cloudPolishNotice) &&
         _settings?.Preferences.Polish.Provider == PolishProvider.Ollama);

    private string? EffectiveFilePolishModelId(PolishProvider provider)
    {
        var model = !string.IsNullOrWhiteSpace(_selectedPolishModelId)
            ? _selectedPolishModelId.Trim()
            : _settings?.Preferences.Polish.ModelId?.Trim();
        return string.IsNullOrWhiteSpace(model) ? null : model;
    }

    private FileTranscriptionPolishToggleState ResolveTranscribeFileToggleState(
        HistoryPolishReadiness readiness,
        bool isOllamaHosted,
        string? activeModelId)
    {
        var isMockMode = _transcribeFileUatMock is not null;
        bool? preference = !isMockMode &&
            FileTranscriptionPolishPresentation.IsCloudOrHostedProvider(readiness.Provider, isOllamaHosted)
            ? (_transcribeFileCloudOptInTarget is { } optIn &&
               optIn.Provider == readiness.Provider &&
               optIn.IsHostedOllama == isOllamaHosted &&
               string.Equals(optIn.ModelId, activeModelId, StringComparison.OrdinalIgnoreCase))
            : _transcribeFileLocalPolishPreference;
        return FileTranscriptionPolishPresentation.DescribeToggleState(
            readiness,
            preference,
            isMockMode,
            isOllamaHosted);
    }

    private bool? _transcribeFilePrivacyIsLocalOnly;

    private void UpdateTranscribeFilePrivacyBannerUi(
        FileTranscriptionPolishToggleState toggleState,
        bool isOllamaHosted)
    {
        if (TranscribeFilePrivacyTitleText is null || TranscribeFilePrivacyBodyText is null)
        {
            return;
        }

        var notice = FileTranscriptionPolishPresentation.DescribePrivacyNotice(
            toggleState,
            _lastTranscribeFileResult?.PolishUsedCloud == true,
            _lastTranscribeFileResult?.PolishProviderId,
            isOllamaHosted);
        TranscribeFilePrivacyTitleText.Text = notice.Title;
        TranscribeFilePrivacyBodyText.Text = notice.Body;

        _transcribeFilePrivacyIsLocalOnly = notice.IsLocalOnly;
        PaintTranscribeFilePrivacyBanner();
    }

    private void PaintTranscribeFilePrivacyBanner()
    {
        if (TranscribeFilePrivacyTitleText is null || _transcribeFilePrivacyIsLocalOnly is not { } isLocalOnly)
        {
            return;
        }

        TranscribeFilePrivacyBanner.Background = ResolveWindowThemeBrush(
            isLocalOnly ? "BrandAccentLightBrush" : "BrandWarningSoftBrush");

        var foreground = ResolveWindowThemeBrush(isLocalOnly ? "BrandSuccessBrush" : "BrandWarningBrush");
        TranscribeFilePrivacyTitleText.Foreground = foreground;
        TranscribeFilePrivacyIcon.Foreground = foreground;
    }

    private FileTranscriptionPolishConsent BuildCurrentFilePolishConsent()
    {
        var readiness = GetCurrentPolishReadiness();
        var isOllamaHosted = IsEffectiveOllamaModelHosted();
        var activeModelId = EffectiveFilePolishModelId(readiness.Provider);
        var state = ResolveTranscribeFileToggleState(readiness, isOllamaHosted, activeModelId);
        if (!state.IsEnabled || !state.IsChecked)
        {
            return FileTranscriptionPolishConsent.Disabled;
        }

        var allowCloud = _transcribeFileUatMock is null &&
            FileTranscriptionPolishPresentation.IsCloudOrHostedProvider(readiness.Provider, isOllamaHosted);
        return new FileTranscriptionPolishConsent(
            Enabled: true,
            AllowCloud: allowCloud,
            ApprovedProvider: readiness.Provider,
            ApprovedModelId: activeModelId);
    }

    private void ApplyCurrentTranscribeFileView(bool showText)
    {
        if (!showText || _lastTranscribeFileResult is not { } result)
        {
            TranscribeFileResultText.Text = string.Empty;
            ShowTranscribeFileSpeakers(null, asHeard: false);
            if (TranscribeFileResultViewControls is not null)
            {
                TranscribeFileResultViewControls.Visibility = Visibility.Collapsed;
            }

            if (TranscribeFilePolishNoticeBanner is not null)
            {
                TranscribeFilePolishNoticeBanner.Visibility = Visibility.Collapsed;
            }

            return;
        }

        var hasOriginal = FileTranscriptionPolishPresentation.HasAlternateOriginalView(
            result.WasPolished,
            result.Text,
            result.UnpolishedText);
        if (!hasOriginal)
        {
            _activeTranscribeFileView = FileTranscriptionResultViewMode.Cleaned;
        }

        var asHeard = _activeTranscribeFileView == FileTranscriptionResultViewMode.Original && hasOriginal;
        TranscribeFileResultText.Text = asHeard ? result.UnpolishedText! : result.Text;
        ShowTranscribeFileSpeakers(result, asHeard);

        var banner = FileTranscriptionPolishPresentation.DescribeResultBanner(
            result.WasPolished,
            result.Text,
            result.UnpolishedText,
            _activeTranscribeFileView,
            result.PolishFallbackReason);
        if (TranscribeFileResultViewControls is not null)
        {
            TranscribeFileResultViewControls.Visibility = banner.ShowViewTabs ? Visibility.Visible : Visibility.Collapsed;
        }

        if (TranscribeFileResultCleanedTab is not null && TranscribeFileResultOriginalTab is not null)
        {
            var activeStyle = Application.Current.Resources["BrandQuietActiveButtonStyle"] as Style;
            var quietStyle = Application.Current.Resources["BrandQuietButtonStyle"] as Style;
            ApplyChosenState(TranscribeFileResultCleanedTab, _activeTranscribeFileView == FileTranscriptionResultViewMode.Cleaned, activeStyle, quietStyle);
            ApplyChosenState(TranscribeFileResultOriginalTab, _activeTranscribeFileView == FileTranscriptionResultViewMode.Original, activeStyle, quietStyle);
        }

        if (TranscribeFilePolishStatusChip is not null && TranscribeFilePolishStatusText is not null)
        {
            TranscribeFilePolishStatusText.Text = banner.StatusChipText;
            var chipStyleKey = banner.IsSuccessChip ? "BrandSuccessChipStyle" : "BrandNeutralChipStyle";
            var textStyleKey = banner.IsSuccessChip ? "BrandSuccessChipTextStyle" : "BrandNeutralChipTextStyle";
            if (Application.Current.Resources[chipStyleKey] is Style chipStyle)
            {
                TranscribeFilePolishStatusChip.Style = chipStyle;
            }

            if (Application.Current.Resources[textStyleKey] is Style textStyle)
            {
                TranscribeFilePolishStatusText.Style = textStyle;
            }
        }

        if (TranscribeFilePolishNoticeBanner is not null && TranscribeFilePolishNoticeText is not null)
        {
            TranscribeFilePolishNoticeText.Text = banner.FallbackMessage ?? string.Empty;
            TranscribeFilePolishNoticeBanner.Visibility = banner.ShowFallbackBanner ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static FileTranscriptionResult CreateMockTranscribeFileResult(FileTranscriptionPolishMockData mock) => new(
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
        PolishFallbackReason: mock.FallbackReason);

    private void SyncTranscribeFileStateToView()
    {
        if (TranscribeFilePromptPanel is not null && TranscribeFileStagedPanel is not null)
        {
            if (_stagedTranscribeFilePath is { } staged && _transcribeFileRun is null)
            {
                TranscribeFilePromptPanel.Visibility = Visibility.Collapsed;
                TranscribeFileStagedPanel.Visibility = Visibility.Visible;
                if (TranscribeFileStagedNameText is not null)
                {
                    TranscribeFileStagedNameText.Text = Path.GetFileName(staged);
                }

                if (TranscribeFileResultPanel?.Visibility != Visibility.Visible)
                {
                    SetTranscribeFileStep(FileTranscriptionStepState.ChooseFileStep);
                }
            }
            else
            {
                TranscribeFileStagedPanel.Visibility = Visibility.Collapsed;
                TranscribeFilePromptPanel.Visibility = Visibility.Visible;
            }
        }

        UpdateTranscribeFilePolishToggleUi();

        if (TranscribeFileExportSubtitlesButton is not null)
        {
            var ready = CanExportCurrentFileSubtitles();
            TranscribeFileExportSubtitlesButton.IsEnabled = ready && !_isExportingFileSubtitles;
        }

        if (_transcribeFileSaveGuard.HasDocument &&
            TranscribeFileResultPanel?.Visibility == Visibility.Visible)
        {
            _ = RefreshAndApplyTranscribeFileHistoryNoticeAsync();
        }
    }

    private (string RawText, string? CleanedText, SubtitleTextMode Mode) GetCurrentSubtitleTarget(
        FileTranscriptionResult result)
    {
        var hasAlternate = FileTranscriptionPolishPresentation.HasAlternateOriginalView(
            result.WasPolished,
            result.Text,
            result.UnpolishedText);
        if (_activeTranscribeFileView == FileTranscriptionResultViewMode.Original && hasAlternate)
        {
            return (result.UnpolishedText!, null, SubtitleTextMode.Original);
        }

        if (hasAlternate)
        {
            return (result.UnpolishedText!, result.Text, SubtitleTextMode.Cleaned);
        }

        return (result.Text, null, SubtitleTextMode.Original);
    }

    private bool CanExportCurrentFileSubtitles()
    {
        if (_lastTranscribeFileResult is not { } result || string.IsNullOrWhiteSpace(result.Text) || result.TimingSidecar is null)
        {
            return false;
        }

        var (rawText, cleanedText, mode) = GetCurrentSubtitleTarget(result);
        return SubtitleExporter.GetImportCapabilities(
            rawText,
            cleanedText,
            result.TimingSidecar,
            mode).CanExport;
    }

    private void ShowTranscribeFileStatus(string text) =>
        SetLiveRegion(TranscribeFileStatusText, text, Visibility.Visible);

    internal async void TranscribeFileCopyButton_Click(object sender, RoutedEventArgs e)
    {
        var text = CurrentTranscribeFileDocument();
        _displayedResultJourney?.NoteCopyPressed();
        ClearTranscribeFileCopyAnswer();
        var copied = await WindowsClipboardText.TryCopyAsync(text).ConfigureAwait(true);
        if (_shuttingDownProductWindows)
        {
            return;
        }

        // Again: an earlier press may have answered while this one waited.
        ClearTranscribeFileCopyAnswer();
        if (!copied)
        {
            ShowMessage(Loc.T("Not copied"), ClipboardBusyMessage, InfoBarSeverity.Error);
            return;
        }

        // A result that replaced this one while the copy waited was not copied.
        if (!string.Equals(CurrentTranscribeFileDocument(), text, StringComparison.Ordinal))
        {
            return;
        }

        var version = ++_transcribeFileCopyVersion;
        if (TranscribeFileCopyIcon is not null && TranscribeFileCopyText is not null)
        {
            TranscribeFileCopyIcon.Glyph = "\uE73E";
            TranscribeFileCopyText.Text = Loc.T("Copied");
            AnnounceCopied(TranscribeFileCopyText);
        }

        _ = ResetTranscribeFileCopyBadgeAfterDelayAsync(version);
    }

    internal async void TranscribeFileSaveButton_Click(object sender, RoutedEventArgs e)
    {
        var resultJourney = _displayedResultJourney;
        var suggestedStem = SubtitleExporter.SuggestDefaultStem(Path.GetFileName(_lastTranscribedFilePath), Loc.T("Transcript"));
        var picker = new FileSavePicker { SuggestedFileName = suggestedStem, DefaultFileExtension = ".txt" };
        picker.FileTypeChoices.Add(Loc.T("Text"), [".txt"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        if (file is null)
        {
            return;
        }

        try
        {
            await File.WriteAllTextAsync(file.Path, CurrentTranscribeFileDocument()).ConfigureAwait(true);
            RecordDisplayedResultSaved(resultJourney, file.Name);
            ShowMessage(Loc.T("Saved"), Loc.T("The transcript was saved."), InfoBarSeverity.Success);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowMessage(Loc.T("Not saved"), Loc.T("The transcript could not be written there. Choose another place."), InfoBarSeverity.Error);
        }
    }

    internal async void TranscribeFileExportSrtMenuItem_Click(object sender, RoutedEventArgs e) =>
        await ExportCurrentTranscribeFileSubtitlesAsync(SubtitleFormat.Srt).ConfigureAwait(true);

    internal async void TranscribeFileExportVttMenuItem_Click(object sender, RoutedEventArgs e) =>
        await ExportCurrentTranscribeFileSubtitlesAsync(SubtitleFormat.Vtt).ConfigureAwait(true);

    private async Task ExportCurrentTranscribeFileSubtitlesAsync(SubtitleFormat format)
    {
        if (_isExportingFileSubtitles || _lastTranscribeFileResult is not { } snapshot)
        {
            return;
        }

        var resultJourney = _displayedResultJourney;
        _isExportingFileSubtitles = true;
        SyncTranscribeFileStateToView();
        try
        {
            var suggestedName = !string.IsNullOrWhiteSpace(_lastTranscribedFilePath)
                ? Path.GetFileName(_lastTranscribedFilePath)
                : Loc.T("Transcript");
            var (rawText, cleanedText, mode) = GetCurrentSubtitleTarget(snapshot);
            var saveResult = await WindowsHistoryExportService.ExportSubtitlesWithPickerAsync(
                this,
                suggestedName,
                format,
                _ => Task.FromResult(SubtitleExporter.Export(
                    rawText,
                    cleanedText,
                    snapshot.TimingSidecar,
                    mode,
                    format, speakers: SubtitleSpeakers(snapshot, mode))),
                CancellationToken.None).ConfigureAwait(true);

            if (saveResult.Outcome == SubtitleSaveOutcome.Succeeded)
            {
                RecordDisplayedResultSaved(resultJourney, format == SubtitleFormat.Srt ? ".srt" : ".vtt");
                ShowMessage(Loc.T("Saved"), Loc.T("The subtitle file was saved."), InfoBarSeverity.Success);
            }
            else if (saveResult.Outcome != SubtitleSaveOutcome.Cancelled)
            {
                ShowMessage(
                    saveResult.ErrorTitle ?? Loc.T("Subtitles could not be saved"),
                    saveResult.ErrorMessage ?? Loc.T("Windows could not save the subtitle file."),
                    saveResult.Outcome == SubtitleSaveOutcome.Unavailable ? InfoBarSeverity.Warning : InfoBarSeverity.Error);
            }
        }
        finally
        {
            _isExportingFileSubtitles = false;
            SyncTranscribeFileStateToView();
        }
    }

    internal void TranscribeFileGoToReviewButton_Click(object sender, RoutedEventArgs e)
    {
        TranscribeFileResultPanel?.StartBringIntoView();
        TranscribeFileResultScrollViewer?.ChangeView(null, 0, null);
        if (TranscribeFileResultText is not null && TranscribeFileResultText.Focus(FocusState.Programmatic))
        {
            return;
        }

        TranscribeFileCopyButton?.Focus(FocusState.Programmatic);
    }

    internal async void TranscribeFileNewButton_Click(object sender, RoutedEventArgs e)
    {
        if (_transcribeFileRun is not null)
        {
            return;
        }

        if (!await ConfirmDiscardUnsavedTranscribeFileAsync().ConfigureAwait(true))
        {
            return;
        }

        ResetTranscribeFileWorkspace();
    }

    private void ResetTranscribeFileWorkspace()
    {
        EmitJourneysForStartOver();
        _stagedTranscribeFilePath = null;
        _lastTranscribeFileResult = null;
        _lastTranscribedFilePath = null;
        _activeTranscribeFileView = FileTranscriptionResultViewMode.Cleaned;
        _transcribeFileGuardGeneration++;
        _transcribeFileSaveGuard.Clear();
        ApplyTranscribeFileSaveNoticeUi();
        ApplyCurrentTranscribeFileView(showText: false);
        ResetTranscribeFileCopyVisual();
        TranscribeFileResultPanel.Visibility = Visibility.Collapsed;
        SetLiveRegion(TranscribeFileStatusText, string.Empty, Visibility.Collapsed);
        SetTranscribeFileStep(FileTranscriptionStepState.ChooseFileStep);
        SyncTranscribeFileStateToView();
        UpdateTranscribeDropZoneVisualState();
    }
}
