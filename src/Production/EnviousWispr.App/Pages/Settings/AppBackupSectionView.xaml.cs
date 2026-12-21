using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Pages.Settings;

/// <summary>Lazy modular section control for <see cref="SettingsPageView"/>.</summary>
public sealed partial class AppBackupSectionView : UserControl
{
    public AppBackupSectionView(MainWindow host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        InitializeComponent();
    }

    internal MainWindow Host { get; }

    private void DeleteAllDataButton_Click(object sender, RoutedEventArgs e) => Host.DeleteAllDataButton_Click(sender, e);

    private void ExportMyDataButton_Click(object sender, RoutedEventArgs e) => Host.ExportMyDataButton_Click(sender, e);

    private void ExportProfileButton_Click(object sender, RoutedEventArgs e) => Host.ExportProfileButton_Click(sender, e);

    private void ImportProfileButton_Click(object sender, RoutedEventArgs e) => Host.ImportProfileButton_Click(sender, e);
}
