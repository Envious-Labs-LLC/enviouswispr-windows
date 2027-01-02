using EnviousWispr.Core.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Pages;

/// <summary>The Summaries tab of <see cref="MeetingsPageView"/>: when to write one, which engine writes it, and who you are.</summary>
public sealed partial class MeetingSummariesView : UserControl
{
    public MeetingSummariesView()
    {
        InitializeComponent();
        MeetingSummaryKeyView.ApiKeyHelpText.Text =
            Loc.T("Stored securely in Windows Credential Manager. AI Polish and meeting summaries use the same saved key. Sent only to your chosen provider.");
        MeetingSummaryModelView.Describe(
            Loc.T("Model"),
            Loc.T("About the summary model"),
            Loc.T("Choose the model that writes your summaries."));
        MeetingSummaryOllamaPanel.OllamaCaveatText.Text =
            Loc.T("Local models stay on this PC; hosted models send the transcript, your notes and meeting details to Ollama's servers.");
    }

    /// <summary>The window, given by the page that holds this tab.</summary>
    internal MainWindow? Host { get; set; }

    /// <summary>Says how the chosen engine stands, aloud only when the words change.</summary>
    internal void SayStatus(string words) => MainWindow.SetLiveRegion(MeetingSummaryStatusChipText, words, Visibility.Visible);

    private void MeetingSummarySection_PointerEntered(object sender, PointerRoutedEventArgs e) =>
        Host?.ShowMeetingSummarySectionHover(true);

    private void MeetingSummarySection_PointerExited(object sender, PointerRoutedEventArgs e) =>
        Host?.ShowMeetingSummarySectionHover(false);

    private void MeetingSummaryModelView_DropDownOpened(object? sender, object e) =>
        Host?.MeetingSummaryModelView_DropDownOpened(sender, e);

    private void WriteSummaryWhenMeetingEndsToggle_Toggled(object sender, RoutedEventArgs e) =>
        Host?.WriteSummaryWhenMeetingEndsToggle_Toggled(sender, e);

    private void SettingRow_Tapped(object sender, TappedRoutedEventArgs e) =>
        Host?.SettingRow_Tapped(sender, e);

    private void MeetingSummarySection_Tapped(object sender, TappedRoutedEventArgs e) =>
        Host?.MeetingSummarySection_Tapped(sender, e);

    private void MeetingSummaryChangeButton_Click(object sender, RoutedEventArgs e) =>
        Host?.MeetingSummaryChangeButton_Click(sender, e);

    private void MeetingSummaryKeepEngineButton_Click(object sender, RoutedEventArgs e) =>
        Host?.MeetingSummaryKeepEngineButton_Click(sender, e);

    private void MeetingSummaryCredentialLinkButton_Click(object sender, RoutedEventArgs e) =>
        Host?.MeetingSummaryCredentialLinkButton_Click(sender, e);

    private void MeetingSummaryKeyView_SaveRequested(object sender, RoutedEventArgs e) =>
        Host?.MeetingSummaryKeyView_SaveRequested(sender, e);

    private void MeetingSummaryKeyView_RemoveRequested(object sender, RoutedEventArgs e) =>
        Host?.MeetingSummaryKeyView_RemoveRequested(sender, e);

    private void MeetingSummaryKeyView_GetKeyRequested(object sender, RoutedEventArgs e) =>
        Host?.MeetingSummaryKeyView_GetKeyRequested(sender, e);

    private void MeetingSummaryField_LostFocus(object sender, RoutedEventArgs e) =>
        Host?.MeetingSummaryField_LostFocus(sender, e);

    private void MeetingSummaryModelView_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        Host?.MeetingSummaryModelView_SelectionChanged(sender, e);

    private void MeetingSummaryModelView_RefreshRequested(object sender, RoutedEventArgs e) =>
        Host?.MeetingSummaryModelView_RefreshRequested(sender, e);

    private void MeetingSummaryOllamaPanel_ActionRequested(object sender, RoutedEventArgs e) =>
        Host?.MeetingSummaryOllamaPanel_ActionRequested(sender, e);

    private void MeetingSummaryOllamaPanel_SetupActionRequested(object sender, RoutedEventArgs e) =>
        Host?.MeetingSummaryOllamaPanel_SetupActionRequested(sender, e);

    private void MeetingSummaryOllamaPanel_CheckAgainRequested(object sender, RoutedEventArgs e) =>
        Host?.MeetingSummaryOllamaPanel_CheckAgainRequested(sender, e);

    private void MeetingSummaryOllamaPanel_SearchChanged(object sender, TextChangedEventArgs e) =>
        Host?.MeetingSummaryOllamaPanel_SearchChanged(sender, e);

    private void MeetingSummaryEgMDownloadButton_Click(object sender, RoutedEventArgs e) =>
        Host?.MeetingSummaryEgMDownloadButton_Click(sender, e);

    private void MeetingSummaryEgMCancelButton_Click(object sender, RoutedEventArgs e) =>
        Host?.MeetingSummaryEgMCancelButton_Click(sender, e);

    private void MeetingSummaryEgMRemoveButton_Click(object sender, RoutedEventArgs e) =>
        Host?.MeetingSummaryEgMRemoveButton_Click(sender, e);
}
