using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Pages.Settings;

/// <summary>Lazy modular section control for <see cref="SettingsPageView"/>.</summary>
public sealed partial class TranscribeFileSectionView : UserControl
{
    public TranscribeFileSectionView(MainWindow host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        InitializeComponent();
    }

    internal MainWindow Host { get; }

    private void TranscribeFileResultTurns_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is Grid { Children: [Border bar, StackPanel { Children: [StackPanel { Children: [Button { Content: TextBlock name } rename, ..] }, ..] }] } &&
            sender.ItemsSourceView.GetAt(args.Index) is SpeakerTurnRow row)
        {
            var colour = row.Colour + 1 ?? 0;
            bar.Style = (Style)Resources[$"SpeakerBar{colour}Style"];
            name.Style = (Style)Resources[$"SpeakerName{colour}Style"];
            // Words nobody in particular is given have no name to change.
            rename.IsHitTestVisible = row.Colour is not null;
            rename.IsTabStop = row.Colour is not null;
            rename.Tag = row.Voice;
            ToolTipService.SetToolTip(rename, row.Colour is null ? null : SpeakerTranscriptPresentation.RenameName);
            NameTurn(args.Element, row);
        }
    }

    /// <summary>Writes a turn's speaker on a row that is already drawn.</summary>
    internal static void NameTurn(UIElement element, SpeakerTurnRow row)
    {
        if (element is Grid { Children: [_, StackPanel { Children: [StackPanel { Children: [Button { Content: TextBlock name } rename, ..] }, ..] }] })
        {
            name.Text = row.Name;
            AutomationProperties.SetName(rename, row.Colour is null ? row.Name : $"{SpeakerTranscriptPresentation.RenameName}, {row.Name}");
        }
    }

    private void TranscribeFileSpeakerPeople_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is Grid { Children: [Border dot, TextBlock, TextBox box] } &&
            sender.ItemsSourceView.GetAt(args.Index) is SpeakerPersonRow person)
        {
            dot.Style = (Style)Resources[$"SpeakerBar{person.Colour + 1}Style"];
            box.Tag = person;
            box.Text = person.Typed;
            AutomationProperties.SetName(box, $"{SpeakerTranscriptPresentation.NamePlaceholder}, {person.DefaultName}");
        }
    }

    private void TranscribeFileSpeakerName_Click(object sender, RoutedEventArgs e) => Host.TranscribeFileSpeakerName_Click(sender, e);

    private void TranscribeFileSpeakerBox_KeyDown(object sender, KeyRoutedEventArgs e) => Host.TranscribeFileSpeakerBox_KeyDown(sender, e);

    private void TranscribeFileSpeakerBox_LostFocus(object sender, RoutedEventArgs e) => Host.TranscribeFileSpeakerBox_LostFocus(sender, e);

    private void TranscribeFileSpeakersMoreButton_Click(object sender, RoutedEventArgs e) => Host.TranscribeFileSpeakersMoreButton_Click(sender, e);

    private void SettingRow_Tapped(object sender, TappedRoutedEventArgs e) => Host.SettingRow_Tapped(sender, e);

    private void TranscribeFileCancelButton_Click(object sender, RoutedEventArgs e) => Host.TranscribeFileCancelButton_Click(sender, e);

    private void TranscribeFileChooseButton_Click(object sender, RoutedEventArgs e) => Host.TranscribeFileChooseButton_Click(sender, e);

    private void TranscribeFileCleanWithPolishToggle_Toggled(object sender, RoutedEventArgs e) => Host.TranscribeFileCleanWithPolishToggle_Toggled(sender, e);

    private void TranscribeFileClearStagedButton_Click(object sender, RoutedEventArgs e) => Host.TranscribeFileClearStagedButton_Click(sender, e);

    private void TranscribeFileCopyButton_Click(object sender, RoutedEventArgs e) => Host.TranscribeFileCopyButton_Click(sender, e);

    private void TranscribeFileDropZone_DragLeave(object sender, DragEventArgs e) => Host.TranscribeFileDropZone_DragLeave(sender, e);

    private void TranscribeFileDropZone_DragOver(object sender, DragEventArgs e) => Host.TranscribeFileDropZone_DragOver(sender, e);

    private void TranscribeFileDropZone_Drop(object sender, DragEventArgs e) => Host.TranscribeFileDropZone_Drop(sender, e);

    private void TranscribeFileDropZone_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => Host.TranscribeFileDropZone_PointerCaptureLost(sender, e);

    private void TranscribeFileDropZone_PointerEntered(object sender, PointerRoutedEventArgs e) => Host.TranscribeFileDropZone_PointerEntered(sender, e);

    private void TranscribeFileDropZone_PointerExited(object sender, PointerRoutedEventArgs e) => Host.TranscribeFileDropZone_PointerExited(sender, e);

    private void TranscribeFileDropZone_PointerPressed(object sender, PointerRoutedEventArgs e) => Host.TranscribeFileDropZone_PointerPressed(sender, e);

    private void TranscribeFileExportSrtMenuItem_Click(object sender, RoutedEventArgs e) => Host.TranscribeFileExportSrtMenuItem_Click(sender, e);

    private void TranscribeFileExportVttMenuItem_Click(object sender, RoutedEventArgs e) => Host.TranscribeFileExportVttMenuItem_Click(sender, e);

    private void TranscribeFileGoToReviewButton_Click(object sender, RoutedEventArgs e) => Host.TranscribeFileGoToReviewButton_Click(sender, e);

    private void TranscribeFileNewButton_Click(object sender, RoutedEventArgs e) => Host.TranscribeFileNewButton_Click(sender, e);

    private void TranscribeFileResultCleanedTab_Click(object sender, RoutedEventArgs e) => Host.TranscribeFileResultCleanedTab_Click(sender, e);

    private void TranscribeFileResultOriginalTab_Click(object sender, RoutedEventArgs e) => Host.TranscribeFileResultOriginalTab_Click(sender, e);

    private void TranscribeFileSaveButton_Click(object sender, RoutedEventArgs e) => Host.TranscribeFileSaveButton_Click(sender, e);

    private void TranscribeFileModelChangeButton_Click(object sender, RoutedEventArgs e) => Host.TranscribeFileModelChangeButton_Click(sender, e);

    private void TranscribeFileStartButton_Click(object sender, RoutedEventArgs e) => Host.TranscribeFileStartButton_Click(sender, e);
}
