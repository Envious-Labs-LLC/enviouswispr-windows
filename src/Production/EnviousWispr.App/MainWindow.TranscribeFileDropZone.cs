using EnviousWispr.App.Pages;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace EnviousWispr.App;

/// <summary>A file dropped anywhere on the Transcribe a File page. Ref: #211, #924.</summary>
public sealed partial class MainWindow
{
    private void WireTranscribeFileDrop(TranscribeFilePageView page)
    {
        page.DropTarget.DragOver += TranscribeFile_DragOver;
        page.DropTarget.DragLeave += (_, _) => page.StartStep.SetDragOver(false);
        page.DropTarget.Drop += async (_, args) =>
        {
            page.StartStep.SetDragOver(false);
            await TakeDroppedFileAsync(args.DataView).ConfigureAwait(true);
        };
    }

    private void TranscribeFile_DragOver(object sender, DragEventArgs e)
    {
        var takes = !_filePage.IsRunning && e.DataView.Contains(StandardDataFormats.StorageItems);
        TranscribeFileView?.StartStep.SetDragOver(takes);
        e.AcceptedOperation = takes ? DataPackageOperation.Copy : DataPackageOperation.None;
        if (takes)
        {
            e.DragUIOverride.Caption = Loc.T("Drop audio or video file to transcribe");
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.IsContentVisible = true;
        }
    }

    private async Task TakeDroppedFileAsync(DataPackageView dropped)
    {
        if (!dropped.Contains(StandardDataFormats.StorageItems) || AbortIfTranscribeFileBusy())
        {
            return;
        }

        var items = await dropped.GetStorageItemsAsync();
        if (items.Count == 0 || items[0] is not Windows.Storage.StorageFile file)
        {
            return;
        }

        var type = Path.GetExtension(file.Path);
        if (!MediaFileHandoffPolicy.IsSupportedExtension(type))
        {
            NoteUploadRefusalIfUnpicked(FileImportJourneySource.Drop, "unsupported_format");
            var shown = string.IsNullOrWhiteSpace(type) ? Loc.T("This file type") : $"'{type}'";
            ShowMessage(Loc.T("Unsupported file type"), Loc.Format("{0} is not a supported audio or video format.", shown), InfoBarSeverity.Warning);
            return;
        }

        await ReplaceFileAsync(file.Path, FileImportJourneySource.Drop).ConfigureAwait(true);
    }
}
