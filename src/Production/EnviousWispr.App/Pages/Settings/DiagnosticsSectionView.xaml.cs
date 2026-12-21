using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Pages.Settings;

/// <summary>Lazy modular section control for <see cref="SettingsPageView"/>.</summary>
public sealed partial class DiagnosticsSectionView : UserControl
{
    public DiagnosticsSectionView(MainWindow host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        InitializeComponent();
    }

    internal MainWindow Host { get; }

    private void ExportDiagnosticsButton_Click(object sender, RoutedEventArgs e) => Host.ExportDiagnosticsButton_Click(sender, e);

    private void PillPreviewComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => Host.PillPreviewComboBox_SelectionChanged(sender, e);

    private void PillPreviewDismissButton_Click(object sender, RoutedEventArgs e) => Host.PillPreviewDismissButton_Click(sender, e);

    private void PillPreviewHoldOpenToggle_Toggled(object sender, RoutedEventArgs e) => Host.PillPreviewHoldOpenToggle_Toggled(sender, e);

    private void PillPreviewNextButton_Click(object sender, RoutedEventArgs e) => Host.PillPreviewNextButton_Click(sender, e);

    private void PillPreviewPlayButton_Click(object sender, RoutedEventArgs e) => Host.PillPreviewPlayButton_Click(sender, e);

    private void PillReviewModeToggle_Toggled(object sender, RoutedEventArgs e) => Host.PillReviewModeToggle_Toggled(sender, e);

    private void RunSetupAgainButton_Click(object sender, RoutedEventArgs e) => Host.RunSetupAgainButton_Click(sender, e);

    private void RunSpeedCheckButton_Click(object sender, RoutedEventArgs e) => Host.RunSpeedCheckButton_Click(sender, e);

    private void SettingRow_Tapped(object sender, TappedRoutedEventArgs e) => Host.SettingRow_Tapped(sender, e);
}
