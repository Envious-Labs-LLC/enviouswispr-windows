using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Pages.Settings;

/// <summary>Lazy modular section control for <see cref="SettingsPageView"/>.</summary>
public sealed partial class DictationEngineSectionView : UserControl
{
    public DictationEngineSectionView(MainWindow host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        InitializeComponent();
        DescribeSpeechModels();
        // The column names go when the rows stop having columns.
        ParakeetModelRow.CompactChanged += compact =>
            SpeechModelColumnHeader.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
    }

    private void DescribeSpeechModels()
    {
        foreach (var (row, engine) in new[]
        {
            (ParakeetModelRow, FinalAsrEngine.Parakeet),
            (CohereLargeModelRow, FinalAsrEngine.CohereLarge),
            (CohereSmallModelRow, FinalAsrEngine.CohereSmall),
            (WhisperModelRow, FinalAsrEngine.Whisper),
        })
        {
            var summary = EnginePolishPresentation.DescribeEngine(engine);
            var choice = EnginePolishPresentation.DescribeModelChoice(engine);
            row.Describe(engine, summary.Name, summary.IconGlyph, choice.Tagline, choice.Languages);
            row.Chosen += Host.SpeechModelChosen;
            row.DownloadRequested += Host.SpeechModelDownload;
            row.CancelRequested += () => Host.CancelModelDownloadButton_Click(row, new RoutedEventArgs());
        }
    }

    internal MainWindow Host { get; }

    private void ActiveEngineSummaryCard_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => Host.ActiveEngineSummaryCard_PointerCaptureLost(sender, e);

    private void ActiveEngineSummaryCard_PointerEntered(object sender, PointerRoutedEventArgs e) => Host.ActiveEngineSummaryCard_PointerEntered(sender, e);

    private void ActiveEngineSummaryCard_PointerExited(object sender, PointerRoutedEventArgs e) => Host.ActiveEngineSummaryCard_PointerExited(sender, e);

    private void ActiveEngineSummaryCard_Tapped(object sender, TappedRoutedEventArgs e) => Host.ActiveEngineSummaryCard_Tapped(sender, e);

    private void AutoStopToggle_Toggled(object sender, RoutedEventArgs e) => Host.AutoStopToggle_Toggled(sender, e);

    private void CancelGraphicsRuntimeDownloadButton_Click(object sender, RoutedEventArgs e) => Host.CancelGraphicsRuntimeDownloadButton_Click(sender, e);

    private void ChangeEngineButton_Click(object sender, RoutedEventArgs e) => Host.ChangeEngineButton_Click(sender, e);

    private void ConfigureSpokenPunctuationButton_Click(object sender, RoutedEventArgs e) => Host.ConfigureSpokenPunctuationButton_Click(sender, e);

    private void DownloadGraphicsRuntimeButton_Click(object sender, RoutedEventArgs e) => Host.DownloadGraphicsRuntimeButton_Click(sender, e);

    private void PickParakeetLanguageButton_Click(object sender, RoutedEventArgs e) => Host.PickParakeetLanguageButton_Click(sender, e);

    private void RemoveGraphicsRuntimeButton_Click(object sender, RoutedEventArgs e) => Host.RemoveGraphicsRuntimeButton_Click(sender, e);

    private void ResetLanguageToAutoButton_Click(object sender, RoutedEventArgs e) => Host.ResetLanguageToAutoButton_Click(sender, e);

    private void SettingRow_Tapped(object sender, TappedRoutedEventArgs e) => Host.SettingRow_Tapped(sender, e);

    private void WhisperLanguageButton_Click(object sender, RoutedEventArgs e) => Host.WhisperLanguageButton_Click(sender, e);
}
