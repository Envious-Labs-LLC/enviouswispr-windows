using System.ComponentModel;
using System.Diagnostics;
using EnviousWispr.Core.History;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace EnviousWispr.App.Services;

/// <summary>Handles WinUI file save pickers and Explorer reveal for History exports.</summary>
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
        HistoryAudioExportWorkflow workflow,
        IDictationAudioArchive archive,
        Func<Guid, CancellationToken, Task<DictationHistoryEntry?>> getEntryAsync,
        CancellationToken cancellationToken)
    {
        var file = await PickSaveFileAsync(
            window,
            HistoryExportNaming.SuggestBaseFileName(entry),
            ".wav",
            "WAV audio");
        if (file is null || cancellationToken.IsCancellationRequested)
        {
            return new HistoryAudioExportResult(HistoryAudioExportOutcome.Cancelled);
        }

        var approvedStamp = ExportFileStamp.Capture(file.Path);
        var result = await workflow.ExportAdmittedAudioAsync(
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
