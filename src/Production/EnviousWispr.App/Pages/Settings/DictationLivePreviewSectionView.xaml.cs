using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Pages.Settings;

/// <summary>Lazy modular section control for <see cref="SettingsPageView"/> Live Preview tab.</summary>
public sealed partial class DictationLivePreviewSectionView : UserControl
{
    public DictationLivePreviewSectionView(MainWindow host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        InitializeComponent();
    }

    internal MainWindow Host { get; }

    private void ActiveLivePreviewEngineSummaryCard_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => Host.ActiveLivePreviewEngineSummaryCard_PointerCaptureLost(sender, e);

    private void ActiveLivePreviewEngineSummaryCard_PointerEntered(object sender, PointerRoutedEventArgs e) => Host.ActiveLivePreviewEngineSummaryCard_PointerEntered(sender, e);

    private void ActiveLivePreviewEngineSummaryCard_PointerExited(object sender, PointerRoutedEventArgs e) => Host.ActiveLivePreviewEngineSummaryCard_PointerExited(sender, e);

    private void ActiveLivePreviewEngineSummaryCard_Tapped(object sender, TappedRoutedEventArgs e) => Host.ActiveLivePreviewEngineSummaryCard_Tapped(sender, e);

    private void CancelLivePreviewWhisperDownloadButton_Click(object sender, RoutedEventArgs e) => Host.CancelLivePreviewWhisperDownloadButton_Click(sender, e);

    private void ChangeLivePreviewEngineButton_Click(object sender, RoutedEventArgs e) => Host.ChangeLivePreviewEngineButton_Click(sender, e);

    private void DownloadLivePreviewWhisperButton_Click(object sender, RoutedEventArgs e) => Host.DownloadLivePreviewWhisperButton_Click(sender, e);

    private void LivePreviewActionButton_Click(object sender, RoutedEventArgs e) => Host.LivePreviewActionButton_Click(sender, e);

    private void LivePreviewEngineCard_Checked(object sender, RoutedEventArgs e) => Host.LivePreviewEngineCard_Checked(sender, e);

    private void LivePreviewEngineCardsPanel_SizeChanged(object sender, SizeChangedEventArgs e) => Host.LivePreviewEngineCardsPanel_SizeChanged(sender, e);

    private void LivePreviewParakeetCardContainer_Tapped(object sender, TappedRoutedEventArgs e) => Host.LivePreviewParakeetCardContainer_Tapped(sender, e);

    private void LivePreviewToggle_Toggled(object sender, RoutedEventArgs e) => Host.LivePreviewToggle_Toggled(sender, e);

    private void LivePreviewWhisperCardContainer_Tapped(object sender, TappedRoutedEventArgs e) => Host.LivePreviewWhisperCardContainer_Tapped(sender, e);

    private void RemoveLivePreviewWhisperButton_Click(object sender, RoutedEventArgs e) => Host.RemoveLivePreviewWhisperButton_Click(sender, e);

    private void SettingRow_Tapped(object sender, TappedRoutedEventArgs e) => Host.SettingRow_Tapped(sender, e);
}
