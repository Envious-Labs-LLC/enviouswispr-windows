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
    }

    internal MainWindow Host { get; }

    private void ActiveEngineSummaryCard_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => Host.ActiveEngineSummaryCard_PointerCaptureLost(sender, e);

    private void ActiveEngineSummaryCard_PointerEntered(object sender, PointerRoutedEventArgs e) => Host.ActiveEngineSummaryCard_PointerEntered(sender, e);

    private void ActiveEngineSummaryCard_PointerExited(object sender, PointerRoutedEventArgs e) => Host.ActiveEngineSummaryCard_PointerExited(sender, e);

    private void ActiveEngineSummaryCard_Tapped(object sender, TappedRoutedEventArgs e) => Host.ActiveEngineSummaryCard_Tapped(sender, e);

    private void AutoStopToggle_Toggled(object sender, RoutedEventArgs e) => Host.AutoStopToggle_Toggled(sender, e);

    private void CancelGraphicsRuntimeDownloadButton_Click(object sender, RoutedEventArgs e) => Host.CancelGraphicsRuntimeDownloadButton_Click(sender, e);

    private void CancelModelDownloadButton_Click(object sender, RoutedEventArgs e) => Host.CancelModelDownloadButton_Click(sender, e);

    private void ChangeEngineButton_Click(object sender, RoutedEventArgs e) => Host.ChangeEngineButton_Click(sender, e);

    private void ConfigureSpokenPunctuationButton_Click(object sender, RoutedEventArgs e) => Host.ConfigureSpokenPunctuationButton_Click(sender, e);

    private void DownloadGraphicsRuntimeButton_Click(object sender, RoutedEventArgs e) => Host.DownloadGraphicsRuntimeButton_Click(sender, e);

    private void EngineCardChecked(object sender, RoutedEventArgs e) => Host.EngineCardChecked(sender, e);

    private void EngineCardClicked(object sender, RoutedEventArgs e) => Host.EngineCardClicked(sender, e);

    private void EngineCardsGrid_SizeChanged(object sender, SizeChangedEventArgs e) => Host.EngineCardsGrid_SizeChanged(sender, e);

    private void ParakeetDownloadButton_Click(object sender, RoutedEventArgs e) => Host.ParakeetDownloadButton_Click(sender, e);

    private void ParakeetEngineCardContainer_Tapped(object sender, TappedRoutedEventArgs e) => Host.ParakeetEngineCardContainer_Tapped(sender, e);

    private void ParakeetRemoveButton_Click(object sender, RoutedEventArgs e) => Host.ParakeetRemoveButton_Click(sender, e);

    private void PickParakeetLanguageButton_Click(object sender, RoutedEventArgs e) => Host.PickParakeetLanguageButton_Click(sender, e);

    private void RemoveGraphicsRuntimeButton_Click(object sender, RoutedEventArgs e) => Host.RemoveGraphicsRuntimeButton_Click(sender, e);

    private void ResetLanguageToAutoButton_Click(object sender, RoutedEventArgs e) => Host.ResetLanguageToAutoButton_Click(sender, e);

    private void SettingRow_Tapped(object sender, TappedRoutedEventArgs e) => Host.SettingRow_Tapped(sender, e);

    private void WhisperDownloadButton_Click(object sender, RoutedEventArgs e) => Host.WhisperDownloadButton_Click(sender, e);

    private void WhisperEngineCardContainer_Tapped(object sender, TappedRoutedEventArgs e) => Host.WhisperEngineCardContainer_Tapped(sender, e);

    private void WhisperLanguageButton_Click(object sender, RoutedEventArgs e) => Host.WhisperLanguageButton_Click(sender, e);

    private void WhisperRemoveButton_Click(object sender, RoutedEventArgs e) => Host.WhisperRemoveButton_Click(sender, e);
}
