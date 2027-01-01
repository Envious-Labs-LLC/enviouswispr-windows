using System.ComponentModel;
using System.Diagnostics;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace EnviousWispr.App.Services;

internal enum SubtitleSaveOutcome
{
    Succeeded,
    Cancelled,
    Unavailable,
    WriteFailed,
}

internal sealed record SubtitleSaveResult(
    SubtitleSaveOutcome Outcome,
    string? DestinationPath = null,
    string? ErrorTitle = null,
    string? ErrorMessage = null,
    SubtitleUnavailableReason? UnavailableReason = null);

/// <summary>Handles WinUI file save pickers and Explorer reveal for History and file exports.</summary>
internal static class WindowsHistoryExportService
{
    public static async Task<StorageFile?> PickSaveFileAsync(
        Window window,
        string suggestedFileName,
        string defaultExtension,
        string fileTypeLabel)
    {
        var picker = new FileSavePicker
        {
            SuggestedFileName = suggestedFileName,
            DefaultFileExtension = defaultExtension,
        };
        picker.FileTypeChoices.Add(fileTypeLabel, [defaultExtension]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
        return await picker.PickSaveFileAsync();
    }

    public static async Task<HistoryAudioExportResult> ExportCardAudioWithPickerAsync(
        Window window,
        DictationHistoryEntry entry,
        IDictationAudioArchive archive,
        Func<Guid, CancellationToken, Task<DictationHistoryEntry?>> getEntryAsync,
        CancellationToken cancellationToken)
    {
        var file = await PickSaveFileAsync(
            window,
            HistoryExportNaming.SuggestBaseFileName(entry),
            ".wav",
            Loc.T("WAV audio"));
        if (file is null || cancellationToken.IsCancellationRequested)
        {
            return new HistoryAudioExportResult(HistoryAudioExportOutcome.Cancelled);
        }

        var approvedStamp = ExportFileStamp.Capture(file.Path);
        var result = await HistoryAudioExportWorkflow.ExportAdmittedAudioAsync(
            entry.Id,
            file.Path,
            approvedStamp,
            archive,
            getEntryAsync,
            cleanupEmptyPlaceholderOnFailure: true,
            cancellationToken: cancellationToken).ConfigureAwait(true);

        if (result.Outcome == HistoryAudioExportOutcome.Succeeded && result.DestinationPath is { } savedPath)
        {
            _ = TryRevealInExplorer(savedPath);
        }

        return result;
    }

    public static Task<SubtitleSaveResult> ExportCardSubtitlesWithPickerAsync(
        Window window,
        DictationHistoryEntry fallbackEntry,
        ITranscriptTimingStore? timingStore,
        SubtitleFormat format,
        Func<Guid, CancellationToken, Task<DictationHistoryEntry?>> getEntryAsync,
        CancellationToken cancellationToken)
    {
        var suggestedName = !string.IsNullOrWhiteSpace(fallbackEntry.SourceFilePath)
            ? Path.GetFileName(fallbackEntry.SourceFilePath)
            : HistoryExportNaming.SuggestBaseFileName(fallbackEntry);

        return ExportSubtitlesWithPickerAsync(
            window,
            suggestedName,
            format,
            async ct =>
            {
                if (timingStore is null)
                {
                    return SubtitleOutcome.Fail<SubtitleExportResult>(SubtitleUnavailableReason.MissingOrInvalidTiming);
                }

                var latestEntry = await getEntryAsync(fallbackEntry.Id, ct).ConfigureAwait(true) ?? fallbackEntry;
                var rawText = !string.IsNullOrWhiteSpace(latestEntry.OriginalText) ? latestEntry.OriginalText : latestEntry.Text;
                var cleanedText = latestEntry.WasPolished ? latestEntry.Text : null;
                var sidecar = await timingStore.LoadAsync(fallbackEntry.Id, rawText, ct).ConfigureAwait(true);
                if (sidecar is null)
                {
                    return SubtitleOutcome.Fail<SubtitleExportResult>(SubtitleUnavailableReason.MissingOrInvalidTiming);
                }

                return SubtitleExporter.Export(
                    rawText,
                    cleanedText,
                    sidecar,
                    latestEntry.WasPolished ? SubtitleTextMode.Cleaned : SubtitleTextMode.Original,
                    format,
                    speakers: latestEntry.Speakers is { } labels
                        ? SpeakerSubtitles.Segments(labels, cleaned: latestEntry.WasPolished)
                        : null);
            },
            cancellationToken);
    }

    public static async Task<SubtitleSaveResult> ExportSubtitlesWithPickerAsync(
        Window window,
        string suggestedName,
        SubtitleFormat format,
        Func<CancellationToken, Task<SubtitleOutcome<SubtitleExportResult>>> prepareAsync,
        CancellationToken cancellationToken)
    {
        SubtitleOutcome<SubtitleExportResult> built;
        try
        {
            built = await prepareAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new SubtitleSaveResult(SubtitleSaveOutcome.Cancelled);
        }

        if (!built.Succeeded || built.Value is null)
        {
            var reason = built.FailureReason ?? SubtitleUnavailableReason.MissingOrInvalidTiming;
            return new SubtitleSaveResult(
                SubtitleSaveOutcome.Unavailable,
                ErrorTitle: Loc.T("Subtitles unavailable"),
                ErrorMessage: reason.ToUserMessage(),
                UnavailableReason: reason);
        }

        var suggestedStem = SubtitleExporter.SuggestDefaultStem(suggestedName, Loc.T("Transcript"));
        var file = await PickSaveFileAsync(
            window,
            suggestedStem,
            format.FileExtension(),
            format.PickerLabel());
        if (file is null || cancellationToken.IsCancellationRequested)
        {
            return new SubtitleSaveResult(SubtitleSaveOutcome.Cancelled);
        }

        var approvedStamp = ExportFileStamp.Capture(file.Path);
        var writeResult = await StagedTextExportWorkflow.WriteStagedBytesAsync(
            file.Path,
            approvedStamp,
            built.Value.Bytes,
            cleanupEmptyPlaceholderOnFailure: true,
            cancellationToken: cancellationToken).ConfigureAwait(true);

        if (writeResult.Outcome == HistoryAudioExportOutcome.Cancelled)
        {
            return new SubtitleSaveResult(SubtitleSaveOutcome.Cancelled);
        }

        if (writeResult.Outcome == HistoryAudioExportOutcome.Succeeded && writeResult.DestinationPath is { } savedPath)
        {
            _ = TryRevealInExplorer(savedPath);
            return new SubtitleSaveResult(SubtitleSaveOutcome.Succeeded, DestinationPath: savedPath);
        }

        return new SubtitleSaveResult(
            SubtitleSaveOutcome.WriteFailed,
            ErrorTitle: writeResult.ErrorTitle ?? Loc.T("Subtitles could not be saved"),
            ErrorMessage: writeResult.ErrorMessage ?? Loc.T("Windows could not save the subtitle file at that location. Choose another folder and try again."));
    }

    public static bool TryRevealInExplorer(string fullPath)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{fullPath}\"")
            {
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception exception) when (
            exception is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return false;
        }
    }
}
