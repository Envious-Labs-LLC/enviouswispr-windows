using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Pages.Settings;

/// <summary>Lazy modular section control for <see cref="SettingsPageView"/>.</summary>
public sealed partial class AppAppearanceSectionView : UserControl
{
    public AppAppearanceSectionView(MainWindow host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        InitializeComponent();
    }

    internal MainWindow Host { get; }

    private void DarkThemeSegmentButton_Click(object sender, RoutedEventArgs e) => Host.DarkThemeSegmentButton_Click(sender, e);

    private void LightThemeSegmentButton_Click(object sender, RoutedEventArgs e) => Host.LightThemeSegmentButton_Click(sender, e);

    private void OpenStartupSettingsButton_Click(object sender, RoutedEventArgs e) => Host.OpenStartupSettingsButton_Click(sender, e);

    private void SettingRow_Tapped(object sender, TappedRoutedEventArgs e) => Host.SettingRow_Tapped(sender, e);

    private void StartAtLoginToggle_Toggled(object sender, RoutedEventArgs e) => Host.StartAtLoginToggle_Toggled(sender, e);

    private void SystemThemeSegmentButton_Click(object sender, RoutedEventArgs e) => Host.SystemThemeSegmentButton_Click(sender, e);
}
