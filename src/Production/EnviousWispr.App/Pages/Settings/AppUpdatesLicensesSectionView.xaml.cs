using EnviousWispr.Services.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Pages.Settings;

/// <summary>Lazy modular section control for <see cref="SettingsPageView"/> Updates &amp; Licenses tab.</summary>
public sealed partial class AppUpdatesLicensesSectionView : UserControl
{
    public AppUpdatesLicensesSectionView(MainWindow host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        InitializeComponent();
    }

    internal MainWindow Host { get; }

    private void ApplyUpdateButton_Click(object sender, RoutedEventArgs e) => Host.ApplyUpdateButton_Click(sender, e);

    private void CheckForUpdatesButton_Click(object sender, RoutedEventArgs e) => Host.CheckForUpdatesButton_Click(sender, e);

    private void SourceLink_Click(object sender, RoutedEventArgs e) =>
        _ = DesktopWebLink.OpenAsync(new Uri("https://github.com/Envious-Labs-LLC/enviouswispr-windows"));

    private void SettingRow_Tapped(object sender, TappedRoutedEventArgs e) => Host.SettingRow_Tapped(sender, e);

    private void ViewGplLicenseButton_Click(object sender, RoutedEventArgs e) => Host.ViewGplLicenseButton_Click(sender, e);

    private void ViewThirdPartyNoticesButton_Click(object sender, RoutedEventArgs e) => Host.ViewThirdPartyNoticesButton_Click(sender, e);
}
