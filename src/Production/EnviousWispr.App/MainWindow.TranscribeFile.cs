using EnviousWispr.App.Services;
using EnviousWispr.Core.History;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation;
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

    /// <summary>Runs one file through the app's transcription; null until the app has an engine to offer.</summary>
    public Func<string, IProgress<FileTranscriptionProgress>, CancellationToken, Task<FileTranscriptionResult>>? TranscribeFile { get; set; }

    public void ReceiveIncomingTranscribeFile(string rawPath, bool hasCompletedOnboarding = true)
    {
        if (!hasCompletedOnboarding || OnboardingView?.Visibility == Visibility.Visible)
        {
            SetOnboardingReliabilityNotice(
                "Finish setting up EnviousWispr",
                "Finish setting up EnviousWispr, then open the file again.");
            return;
        }

        if (_transcribeFileRun is not null)
        {
            OpenPage("settings-transcribe-file");
            ShowMessage(
                "Transcription in progress",
                "Finish or stop the current file transcription before opening another file.",
                InfoBarSeverity.Warning);
            return;
        }

        var check = MediaFileHandoffPolicy.ValidateIncomingFilePath(rawPath);
        if (!check.IsValid || check.ResolvedPath is null)
        {
            ShowMessage(
                check.ErrorTitle ?? "Could not open file",
                check.ErrorMessage ?? "That file could not be opened.",
                InfoBarSeverity.Warning);
            return;
        }

        _stagedTranscribeFilePath = check.ResolvedPath;
        OpenPage("settings-transcribe-file");
        SyncTranscribeFileStateToView();
    }

    internal async void TranscribeFileChooseButton_Click(object sender, RoutedEventArgs e)
    {
        await PickAndStartFileTranscriptionAsync().ConfigureAwait(true);
    }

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
            ShowMessage(
                "Not ready yet",
                "A file transcription is already running. Try again when it finishes.",
                InfoBarSeverity.Informational);
            return;
        }

        var check = MediaFileHandoffPolicy.ValidateIncomingFilePath(stagedPath);
        if (!check.IsValid || check.ResolvedPath is null)
        {
            _stagedTranscribeFilePath = null;
            SyncTranscribeFileStateToView();
            ShowMessage(
                check.ErrorTitle ?? "File unavailable",
                check.ErrorMessage ?? "That file is no longer available on disk.",
                InfoBarSeverity.Warning);
            return;
        }

        if (!await ConfirmDiscardUnsavedTranscribeFileAsync().ConfigureAwait(true))
        {
            return;
        }

        _stagedTranscribeFilePath = null;
        SyncTranscribeFileStateToView();
        await StartFileTranscriptionAsync(check.ResolvedPath, restoreStagedOnRefusal: check.ResolvedPath)
            .ConfigureAwait(true);
    }

    internal void TranscribeFileClearStagedButton_Click(object sender, RoutedEventArgs e)
    {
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

    internal void TranscribeFileDropZone_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _transcribeFileDropZoneHovering = true;
        UpdateTranscribeDropZoneVisualState();
    }

    internal void TranscribeFileDropZone_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _transcribeFileDropZoneHovering = false;
        UpdateTranscribeDropZoneVisualState();
    }

    private async Task PickAndStartFileTranscriptionAsync()
    {
        if (TranscribeFile is not { } || _transcribeFileRun is not null)
        {
            ShowMessage("Not ready yet", "Transcription is still starting. Try again in a moment.", InfoBarSeverity.Informational);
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

        if (!await ConfirmDiscardUnsavedTranscribeFileAsync().ConfigureAwait(true))
        {
            return;
        }

        _stagedTranscribeFilePath = null;
        SyncTranscribeFileStateToView();
        await StartFileTranscriptionAsync(file.Path).ConfigureAwait(true);
    }

    internal void TranscribeFileDropZone_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            _transcribeFileDropZoneDragActive = true;
            UpdateTranscribeDropZoneVisualState();
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Drop audio or video file to transcribe";
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.IsContentVisible = true;
        }
        else
        {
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
        UpdateTranscribeDropZoneVisualState();

        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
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
                var display = string.IsNullOrWhiteSpace(ext) ? "This file type" : $"'{ext}'";
                ShowMessage("Unsupported file type", $"{display} is not a supported audio or video format.", InfoBarSeverity.Warning);
                return;
            }

            if (!await ConfirmDiscardUnsavedTranscribeFileAsync().ConfigureAwait(true))
            {
                return;
            }

            _stagedTranscribeFilePath = null;
            SyncTranscribeFileStateToView();
            await StartFileTranscriptionAsync(file.Path).ConfigureAwait(true);
        }
    }

    private async Task StartFileTranscriptionAsync(string filePath, string? restoreStagedOnRefusal = null)
    {
        if (TranscribeFile is not { } transcribe || _transcribeFileRun is not null)
        {
            if (!string.IsNullOrWhiteSpace(restoreStagedOnRefusal))
            {
                _stagedTranscribeFilePath = restoreStagedOnRefusal;
                SyncTranscribeFileStateToView();
            }

            ShowMessage("Not ready yet", "Transcription is still starting. Try again in a moment.", InfoBarSeverity.Informational);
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
        ShowTranscribeFileStatus($"Working on {Path.GetFileName(filePath)}...");
        FileTranscriptionResult? result = null;
        try
        {
            result = await transcribe(filePath, new Progress<FileTranscriptionProgress>(ShowTranscribeFileProgress), run.Token)
                .ConfigureAwait(true);
            ShowTranscribeFileResult(result, filePath);
        }
        finally
        {
            _transcribeFileRun = null;
            if (result?.Outcome == FileTranscriptionOutcome.Refused && !string.IsNullOrWhiteSpace(restoreStagedOnRefusal))
            {
                _stagedTranscribeFilePath = restoreStagedOnRefusal;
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
        _transcribeFileRun?.Cancel();
        SetTranscribeFileStep(FileTranscriptionStepState.ChooseFileStep);
        ShowTranscribeFileStatus("Stopping after the piece in progress...");
    }

    private void ShowTranscribeFileProgress(FileTranscriptionProgress progress)
    {
        // THE JOB HAS THE SESSION: the last file's words go now, and not before - a refused start keeps them.
        _transcribeFileSaveGuard.Clear();
        ApplyTranscribeFileSaveNoticeUi();
        TranscribeFileResultPanel.Visibility = Visibility.Collapsed;
        SetTranscribeFileStep(FileTranscriptionStepState.StepForProgress(progress));
        if (progress.PiecesDone == 0)
        {
            return;
        }

        if (progress.AudioTotal is { TotalSeconds: > 0 } total)
        {
            var fraction = Math.Clamp(progress.AudioDone / total, 0, 1);
            TranscribeFileProgress.IsIndeterminate = false;
            TranscribeFileProgress.Value = fraction;
            ShowTranscribeFileStatus($"Transcribed {Minutes(progress.AudioDone)} of {Minutes(total)}");
        }
        else
        {
            ShowTranscribeFileStatus($"Transcribed {Minutes(progress.AudioDone)}");
        }
    }

    private void ShowTranscribeFileResult(FileTranscriptionResult result, string filePath)
    {
        // A START THAT WAS REFUSED CHANGES NOTHING ELSE ON THE PAGE: the words from the last file stay where they were.
        if (result.Outcome == FileTranscriptionOutcome.Refused)
        {
            SetTranscribeFileStep(FileTranscriptionStepState.StepForOutcome(result.Outcome));
            ShowTranscribeFileStatus(RefusalSentence(result.Refusal));
            return;
        }

        _lastTranscribeFileResult = result;
        _lastTranscribedFilePath = filePath;
        var completedCleanly = result.Outcome == FileTranscriptionOutcome.Completed && !string.IsNullOrWhiteSpace(result.Text);
        SetTranscribeFileStep(FileTranscriptionStepState.StepForOutcome(result.Outcome), isDone: completedCleanly);

        var (status, showText) = result.Outcome switch
        {
            FileTranscriptionOutcome.Completed => ($"Done: {Minutes(result.AudioDone)} of audio.", true),
            FileTranscriptionOutcome.Empty => ("No speech was found in that file.", false),
            FileTranscriptionOutcome.Cancelled => ("Stopped. The words so far are below.", !string.IsNullOrWhiteSpace(result.Text)),
            FileTranscriptionOutcome.Failed when string.IsNullOrWhiteSpace(result.Text) =>
                ("That file could not be transcribed. Choose Dictation Settings -> Engine to check the engine.", false),
            FileTranscriptionOutcome.Failed => ("Transcription stopped part way. The words so far are below.", true),
            _ => ("That file could not be transcribed.", false),
        };
        ShowTranscribeFileStatus(status);
        TranscribeFileResultText.Text = showText ? result.Text : string.Empty;
        TranscribeFileResultPanel.Visibility = showText ? Visibility.Visible : Visibility.Collapsed;
        _transcribeFileSaveGuard.RecordResult(
            isCompleted: result.Outcome == FileTranscriptionOutcome.Completed,
            isCancelled: result.Outcome == FileTranscriptionOutcome.Cancelled,
            displayedText: showText ? result.Text : null,
            savedHistoryEntryId: result.SavedHistoryEntryId,
            rawTranscriptText: result.Text,
            cleanedVersionSaved: result.SavedHistoryEntryId.HasValue);
        ApplyTranscribeFileSaveNoticeUi();
        ResetTranscribeFileCopyVisual();
        SyncTranscribeFileStateToView();
    }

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

    private bool CanExportCurrentFileSubtitles()
    {
        if (_lastTranscribeFileResult is not { } result || string.IsNullOrWhiteSpace(result.Text) || result.TimingSidecar is null)
        {
            return false;
        }

        return SubtitleExporter.GetImportCapabilities(
            result.Text,
            cleanedText: null,
            result.TimingSidecar,
            SubtitleTextMode.Original).CanExport;
    }

    private void SetTranscribeFileStep(int step, bool isDone = false)
    {
        if (TranscribeStep1Badge is null)
        {
            return;
        }

        var accentSolidBrush = (Brush)Application.Current.Resources["BrandAccentSolidBrush"];
        var accentBrush = (Brush)Application.Current.Resources["BrandAccentBrush"];
        var onAccentBrush = (Brush)Application.Current.Resources["BrandOnAccentBrush"];
        var dividerBrush = (Brush)Application.Current.Resources["BrandDividerBrush"];
        var tertiaryBrush = (Brush)Application.Current.Resources["BrandTextTertiaryBrush"];
        var successBrush = (Brush)Application.Current.Resources["BrandSuccessBrush"];
        var secondaryBrush = (Brush)Application.Current.Resources["BrandTextSecondaryBrush"];
        var transparentBrush = (Brush)Application.Current.Resources["BrandHitTestBrush"];
        var textFont = new FontFamily("Segoe UI Variable Text, Segoe UI");
        var symbolFont = new FontFamily("Segoe Fluent Icons");

        var activeStep = FileTranscriptionStepState.ClampStep(step);
        var steps = new (Border? Container, Border? Badge, TextBlock? Num, TextBlock? Label, string NumberText)[]
        {
            (TranscribeStep1Container, TranscribeStep1Badge, TranscribeStep1Num, TranscribeStep1Label, "1"),
            (TranscribeStep2Container, TranscribeStep2Badge, TranscribeStep2Num, TranscribeStep2Label, "2"),
            (TranscribeStep3Container, TranscribeStep3Badge, TranscribeStep3Num, TranscribeStep3Label, "3"),
        };

        for (var i = 0; i < steps.Length; i++)
        {
            var (container, badge, num, label, numberText) = steps[i];
            if (badge is null || num is null || label is null)
            {
                continue;
            }

            var stepNum = i + 1;
            var isStepCompleted = stepNum < activeStep || (isDone && stepNum == 3);
            var isStepActive = stepNum == activeStep;

            if (container is not null)
            {
                container.BorderBrush = isStepActive ? accentSolidBrush : transparentBrush;
            }

            if (isStepCompleted)
            {
                badge.Background = successBrush;
                num.FontFamily = symbolFont;
                num.FontSize = 14;
                num.FontWeight = FontWeights.Bold;
                num.Text = "\uE73E";
                num.Foreground = onAccentBrush;
                label.Foreground = isStepActive ? accentBrush : secondaryBrush;
                label.FontWeight = isStepActive ? FontWeights.SemiBold : FontWeights.Normal;
            }
            else if (isStepActive)
            {
                badge.Background = accentSolidBrush;
                num.FontFamily = textFont;
                num.FontSize = 14;
                num.FontWeight = FontWeights.Bold;
                num.Text = numberText;
                num.Foreground = onAccentBrush;
                label.Foreground = accentBrush;
                label.FontWeight = FontWeights.SemiBold;
            }
            else
            {
                badge.Background = dividerBrush;
                num.FontFamily = textFont;
                num.FontSize = 14;
                num.FontWeight = FontWeights.Bold;
                num.Text = numberText;
                num.Foreground = tertiaryBrush;
                label.Foreground = tertiaryBrush;
                label.FontWeight = FontWeights.Normal;
            }
        }
    }

    private void UpdateTranscribeDropZoneVisualState()
    {
        if (TranscribeFileDropZone is null || TranscribeFileDashedBorder is null)
        {
            return;
        }

        var highlighted = (_transcribeFileDropZoneHovering || _transcribeFileDropZoneDragActive) && _transcribeFileRun is null;
        if (highlighted)
        {
            TranscribeFileDashedBorder.Stroke = (Brush)Application.Current.Resources["BrandAccentBrush"];
            TranscribeFileDropZone.Background = (Brush)Application.Current.Resources["BrandAccentLightBrush"];
        }
        else
        {
            TranscribeFileDashedBorder.ClearValue(Microsoft.UI.Xaml.Shapes.Shape.StrokeProperty);
            TranscribeFileDropZone.ClearValue(Panel.BackgroundProperty);
        }
    }

    private static bool IsInsideInteractiveChildButton(DependencyObject source)
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (current is Button or TextBox)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    /// <summary>Why a file could not start, in macOS's words where macOS has them. Ref: #211.</summary>
    private static string RefusalSentence(SessionHoldAttempt? refusal) => refusal switch
    {
        { Refusal: SessionHoldRefusal.Dictation } => "A dictation is running. Try again when it finishes.",
        { HeldBy: SessionHolder.UpdateApply } => "EnviousWispr is updating. Try again when it finishes.",
        { HeldBy: SessionHolder.LastDictationReuse } => "EnviousWispr is pasting your last dictation. Try again in a moment.",
        { HeldBy: SessionHolder.FileTranscription } => "Another file is being transcribed right now.",
        { HeldBy: SessionHolder.DataDeletion } => "EnviousWispr is deleting your data and will close.",
        { HeldBy: SessionHolder.GraphicsRuntimeSwitch } => "EnviousWispr is moving dictation to your graphics card. Try again in a moment.",
        { HeldBy: SessionHolder.SpeechEngineSwitch } => "EnviousWispr is updating its speech engine. Try again in a moment.",
        { HeldBy: SessionHolder.SavedDictationPaste } => "EnviousWispr is pasting your dictation. Try again in a moment.",
        _ => "EnviousWispr is closing.",
    };

    private void ShowTranscribeFileStatus(string text)
    {
        SetLiveRegion(TranscribeFileStatusText, text, Visibility.Visible);
    }

    internal void TranscribeFileCopyButton_Click(object sender, RoutedEventArgs e)
    {
        var package = new DataPackage();
        package.SetText(TranscribeFileResultText.Text);
        Clipboard.SetContent(package);
        Clipboard.Flush();

        var version = ++_transcribeFileCopyVersion;
        if (TranscribeFileCopyIcon is not null && TranscribeFileCopyText is not null)
        {
            TranscribeFileCopyIcon.Glyph = "\uE73E";
            TranscribeFileCopyText.Text = "Copied";
        }

        _ = ResetTranscribeFileCopyBadgeAfterDelayAsync(version);
    }

    private async Task ResetTranscribeFileCopyBadgeAfterDelayAsync(int expectedVersion)
    {
        await Task.Delay(2000).ConfigureAwait(true);
        if (_shuttingDownProductWindows || _transcribeFileCopyVersion != expectedVersion)
        {
            return;
        }

        ResetTranscribeFileCopyVisual();
    }

    private void ResetTranscribeFileCopyVisual()
    {
        _transcribeFileCopyVersion++;
        if (TranscribeFileCopyIcon is not null && TranscribeFileCopyText is not null)
        {
            TranscribeFileCopyIcon.Glyph = "\uE8C8";
            TranscribeFileCopyText.Text = "Copy";
        }
    }

    internal async void TranscribeFileSaveButton_Click(object sender, RoutedEventArgs e)
    {
        var suggestedStem = SubtitleExporter.SuggestDefaultStem(
            Path.GetFileName(_lastTranscribedFilePath),
            "Transcript");
        var picker = new FileSavePicker
        {
            SuggestedFileName = suggestedStem,
            DefaultFileExtension = ".txt",
        };
        picker.FileTypeChoices.Add("Text", [".txt"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        if (file is null)
        {
            return;
        }

        try
        {
            await File.WriteAllTextAsync(file.Path, TranscribeFileResultText.Text).ConfigureAwait(true);
            ShowMessage("Saved", "The transcript was saved.", InfoBarSeverity.Success);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowMessage("Not saved", "The transcript could not be written there. Choose another place.", InfoBarSeverity.Error);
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

        _isExportingFileSubtitles = true;
        SyncTranscribeFileStateToView();
        try
        {
            var suggestedName = !string.IsNullOrWhiteSpace(_lastTranscribedFilePath)
                ? Path.GetFileName(_lastTranscribedFilePath)
                : "Transcript";
            var saveResult = await WindowsHistoryExportService.ExportSubtitlesWithPickerAsync(
                this,
                suggestedName,
                format,
                _ => Task.FromResult(SubtitleExporter.Export(
                    snapshot.Text,
                    cleanedText: null,
                    snapshot.TimingSidecar,
                    SubtitleTextMode.Original,
                    format)),
                CancellationToken.None).ConfigureAwait(true);

            if (saveResult.Outcome == SubtitleSaveOutcome.Succeeded)
            {
                ShowMessage("Saved", "The subtitle file was saved.", InfoBarSeverity.Success);
            }
            else if (saveResult.Outcome != SubtitleSaveOutcome.Cancelled)
            {
                ShowMessage(
                    saveResult.ErrorTitle ?? "Subtitles could not be saved",
                    saveResult.ErrorMessage ?? "Windows could not save the subtitle file.",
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
        _stagedTranscribeFilePath = null;
        _lastTranscribeFileResult = null;
        _lastTranscribedFilePath = null;
        _transcribeFileGuardGeneration++;
        _transcribeFileSaveGuard.Clear();
        ApplyTranscribeFileSaveNoticeUi();
        ResetTranscribeFileCopyVisual();
        TranscribeFileResultText.Text = string.Empty;
        TranscribeFileResultPanel.Visibility = Visibility.Collapsed;
        SetLiveRegion(TranscribeFileStatusText, string.Empty, Visibility.Collapsed);
        SetTranscribeFileStep(FileTranscriptionStepState.ChooseFileStep);
        SyncTranscribeFileStateToView();
        UpdateTranscribeDropZoneVisualState();
    }

    private async Task RefreshTranscribeFileHistoryPresenceAsync()
    {
        if (_transcribeFilePresenceRefresh is { IsCompleted: false } existing)
        {
            await existing.ConfigureAwait(true);
            return;
        }

        var refreshTask = ExecuteTranscribeFilePresenceRefreshAsync();
        _transcribeFilePresenceRefresh = refreshTask;
        try
        {
            await refreshTask.ConfigureAwait(true);
        }
        finally
        {
            if (ReferenceEquals(_transcribeFilePresenceRefresh, refreshTask))
            {
                _transcribeFilePresenceRefresh = null;
            }
        }
    }

    private async Task ExecuteTranscribeFilePresenceRefreshAsync()
    {
        var generation = ++_transcribeFileGuardGeneration;
        if (!_transcribeFileSaveGuard.HasDocument ||
            _transcribeFileSaveGuard.HistoryEntryId is not { } entryId ||
            ReadHistoryEntryText is not { } readHistory)
        {
            return;
        }

        string? persisted;
        try
        {
            persisted = await readHistory(entryId, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            return;
        }

        if (_shuttingDownProductWindows || generation != _transcribeFileGuardGeneration)
        {
            return;
        }

        _transcribeFileSaveGuard.UpdateHistoryPresence(persisted);
    }

    private async Task RefreshAndApplyTranscribeFileHistoryNoticeAsync()
    {
        await RefreshTranscribeFileHistoryPresenceAsync().ConfigureAwait(true);
        if (!_shuttingDownProductWindows)
        {
            ApplyTranscribeFileSaveNoticeUi();
        }
    }

    private void ApplyTranscribeFileSaveNoticeUi()
    {
        if (TranscribeFileResultHeadingText is not null)
        {
            TranscribeFileResultHeadingText.Text = _transcribeFileSaveGuard.DoneHeading ?? "Transcript";
        }

        if (TranscribeFileUnsavedNoticeBar is null || TranscribeFileUnsavedNoticeText is null)
        {
            return;
        }

        var notice = _transcribeFileSaveGuard.HistorySaveNotice;
        var showNotice = !string.IsNullOrWhiteSpace(notice);
        TranscribeFileUnsavedNoticeBar.Visibility = showNotice ? Visibility.Visible : Visibility.Collapsed;
        SetLiveRegion(
            TranscribeFileUnsavedNoticeText,
            notice ?? string.Empty,
            showNotice ? Visibility.Visible : Visibility.Collapsed);

        if (TranscribeFileGoToReviewButton is not null)
        {
            TranscribeFileGoToReviewButton.Visibility = _transcribeFileSaveGuard.ShowGoToReviewAction
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private async Task<bool> ConfirmDiscardUnsavedTranscribeFileAsync()
    {
        if (_isConfirmingDiscardTranscribe)
        {
            return false;
        }

        _isConfirmingDiscardTranscribe = true;
        try
        {
            await RefreshAndApplyTranscribeFileHistoryNoticeAsync().ConfigureAwait(true);
            if (!_transcribeFileSaveGuard.StartOverDiscardsUnsavedWork)
            {
                return true;
            }

            var xamlRoot = WindowRoot.XamlRoot ?? Content?.XamlRoot;
            if (xamlRoot is null)
            {
                return false;
            }

            var dialog = new ContentDialog
            {
                XamlRoot = xamlRoot,
                RequestedTheme = WindowRoot.ActualTheme,
                Title = FileTranscriptionSaveGuard.DiscardDialogTitle,
                Content = new TextBlock
                {
                    Text = _transcribeFileSaveGuard.DiscardWarning,
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = FileTranscriptionSaveGuard.DiscardDialogConfirmLabel,
                PrimaryButtonStyle = Application.Current.Resources["BrandDestructiveButtonStyle"] as Style,
                CloseButtonText = FileTranscriptionSaveGuard.DiscardDialogCancelLabel,
                DefaultButton = ContentDialogButton.Close,
            };
            return await dialog.ShowAsync().AsTask().ConfigureAwait(true) == ContentDialogResult.Primary;
        }
        finally
        {
            _isConfirmingDiscardTranscribe = false;
        }
    }

    private static string Minutes(TimeSpan span) =>
        span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes} min {span.Seconds} s" : $"{Math.Max(0, (int)Math.Round(span.TotalSeconds))} s";
}
