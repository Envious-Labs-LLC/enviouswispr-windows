using EnviousWispr.Services.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Pages.Settings;

/// <summary>Lazy modular section control for <see cref="SettingsPageView"/> Privacy tab.</summary>
public sealed partial class AppPrivacySectionView : UserControl
{
    public AppPrivacySectionView(MainWindow host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        InitializeComponent();
    }

    internal MainWindow Host { get; }

    private void PrivacyDetailsLink_Click(object sender, RoutedEventArgs e) =>
        _ = DesktopWebLink.OpenAsync(new Uri("https://github.com/Envious-Labs-LLC/enviouswispr-windows/blob/main/PRIVACY.md"));

    private void SettingRow_Tapped(object sender, TappedRoutedEventArgs e) => Host.SettingRow_Tapped(sender, e);
}
