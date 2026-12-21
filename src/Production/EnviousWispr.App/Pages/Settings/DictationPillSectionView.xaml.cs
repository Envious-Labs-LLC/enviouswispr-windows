using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Pages.Settings;

/// <summary>Lazy modular section control for <see cref="SettingsPageView"/>.</summary>
public sealed partial class DictationPillSectionView : UserControl
{
    public DictationPillSectionView(MainWindow host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        InitializeComponent();
    }

    internal MainWindow Host { get; }

    private void BottomPositionSegmentButton_Click(object sender, RoutedEventArgs e) => Host.BottomPositionSegmentButton_Click(sender, e);

    private void ConfigureLivePreviewLink_Click(object sender, RoutedEventArgs e) => Host.ConfigureLivePreviewLink_Click(sender, e);

    private void OpenLivePreviewFromPillButton_Click(object sender, RoutedEventArgs e) => Host.OpenLivePreviewFromPillButton_Click(sender, e);

    private void PillStyleCardChecked(object sender, RoutedEventArgs e) => Host.PillStyleCardChecked(sender, e);

    private void RecordingPillCardsGrid_SizeChanged(object sender, SizeChangedEventArgs e) => Host.RecordingPillCardsGrid_SizeChanged(sender, e);

    private void TopPositionSegmentButton_Click(object sender, RoutedEventArgs e) => Host.TopPositionSegmentButton_Click(sender, e);
}
