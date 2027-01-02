using EnviousWispr.App.Services;
using EnviousWispr.Core.Localization;
using EnviousWispr.PostProcessing;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>Share on the Transcribe a File page. Ref: #924.</summary>
public sealed partial class MainWindow
{
    private WindowsShareService? _shareService;

    private void ShareFileTranscript()
    {
        if (_fileDocument is not { } document)
        {
            return;
        }

        _shareService ??= new WindowsShareService(this);
        if (!_shareService.TryShare(
                SubtitleExporter.SuggestDefaultStem(document.Media.Name, Loc.T("Transcript")), FileDocumentText(document)))
        {
            ShowMessage(Loc.T("Not shared"), Loc.T("Windows could not open sharing. Copy the transcript instead."), InfoBarSeverity.Error);
        }
    }
}
