using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Pages;

/// <summary>The Transcription tab of <see cref="MeetingsPageView"/>: live words, the transcript and speaker labels.</summary>
public sealed partial class MeetingTranscriptionView : UserControl
{
    private MainWindow? _host;

    public MeetingTranscriptionView() => InitializeComponent();

    internal Settings.SpeechModelRowView[] TranscriptModelRows =>
        [MeetingParakeetModelRow, MeetingCohereLargeModelRow, MeetingCohereSmallModelRow, MeetingWhisperModelRow];

    /// <summary>The page makes this view from markup, so the window arrives after the constructor.</summary>
    internal void Attach(MainWindow host)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
        foreach (var (row, engine) in new[]
        {
            (MeetingParakeetModelRow, FinalAsrEngine.Parakeet),
            (MeetingCohereLargeModelRow, FinalAsrEngine.CohereLarge),
            (MeetingCohereSmallModelRow, FinalAsrEngine.CohereSmall),
            (MeetingWhisperModelRow, FinalAsrEngine.Whisper),
        })
        {
            var summary = EnginePolishPresentation.DescribeEngine(engine);
            var choice = EnginePolishPresentation.DescribeModelChoice(engine);
            row.Describe(engine, summary.Name, summary.IconGlyph, choice.Tagline, choice.Languages);
            row.Chosen += host.MeetingTranscriptModelChosen;
            row.DownloadRequested += host.MeetingTranscriptModelDownload;
            row.CancelRequested += host.CancelMeetingModelDownload;
        }

        MeetingLiveWordsParakeetChoice.Content = MeetingTranscriptionTab.LiveEngineName(LivePreviewEngineChoice.Parakeet);
        MeetingLiveWordsWhisperChoice.Content = MeetingTranscriptionTab.LiveEngineName(LivePreviewEngineChoice.Whisper);
    }

    internal void ShowLiveWordsNotice(string text)
    {
        if (MeetingLiveWordsNoticeText.Text == text)
        {
            return;
        }

        MeetingLiveWordsNoticeText.Text = text;
        MeetingLiveWordsNoticeText.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        FrameworkElementAutomationPeer.FromElement(MeetingLiveWordsNoticeText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    internal void ShowTranscriptNotice(string text)
    {
        if (MeetingTranscriptEngineProblemText.Text == text)
        {
            return;
        }

        MeetingTranscriptEngineProblemText.Text = text;
        MeetingTranscriptEngineProblemText.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        FrameworkElementAutomationPeer.FromElement(MeetingTranscriptEngineProblemText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void SettingRow_Tapped(object sender, TappedRoutedEventArgs e) => _host?.SettingRow_Tapped(sender, e);

    private void LiveWordsDuringMeetingsToggle_Toggled(object sender, RoutedEventArgs e) =>
        _host?.LiveWordsDuringMeetingsToggle_Toggled(sender, e);

    private void MeetingLiveWordsEngineChangeButton_Click(object sender, RoutedEventArgs e)
    {
        Flip(MeetingLiveWordsEngineChoicePanel);
        _host?.RefreshMeetingTranscriptionTab();
    }

    private void LiveWordsEngineChoice_Checked(object sender, RoutedEventArgs e) =>
        _host?.MeetingLiveWordsEngineChosen(
            ReferenceEquals(sender, MeetingLiveWordsParakeetChoice) ? LivePreviewEngineChoice.Parakeet
            : ReferenceEquals(sender, MeetingLiveWordsWhisperChoice) ? LivePreviewEngineChoice.Whisper
            : null);

    private void MeetingLiveWordsActionButton_Click(object sender, RoutedEventArgs e) => _host?.MeetingLiveWordsModelAction();

    private void MeetingLiveWordsLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        _host?.MeetingLiveWordsLanguageChosen(MeetingLiveWordsLanguageComboBox.SelectedIndex);

    private void MeetingTranscriptEngineChangeButton_Click(object sender, RoutedEventArgs e)
    {
        Flip(MeetingTranscriptEngineChoicePanel);
        _host?.RefreshMeetingTranscriptionTab();
    }

    private void MeetingMatchDictationChoice_Checked(object sender, RoutedEventArgs e) => _host?.MeetingTranscriptMatchesDictation();

    private void MeetingTranscriptEngineActionButton_Click(object sender, RoutedEventArgs e) => _host?.MeetingTranscriptModelAction();

    private void MeetingTranscriptLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        _host?.MeetingTranscriptLanguageChosen(MeetingTranscriptLanguageComboBox.SelectedIndex);

    private static void Flip(FrameworkElement panel) =>
        panel.Visibility = panel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
}
