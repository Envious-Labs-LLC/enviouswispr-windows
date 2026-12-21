using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Pages.Settings;

/// <summary>Lazy modular section control for <see cref="SettingsPageView"/>.</summary>
public sealed partial class DictationClipboardSectionView : UserControl
{
    public DictationClipboardSectionView(MainWindow host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        InitializeComponent();
    }

    internal MainWindow Host { get; }

    private void SettingRow_Tapped(object sender, TappedRoutedEventArgs e) => Host.SettingRow_Tapped(sender, e);
}
