using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Pages.Settings;

/// <summary>Lazy modular section control for <see cref="SettingsPageView"/> Keybinds.</summary>
public sealed partial class KeybindsSectionView : UserControl
{
    public KeybindsSectionView(MainWindow host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        InitializeComponent();
    }

    internal MainWindow Host { get; }

    private void ShortcutField_Click(object sender, RoutedEventArgs e) => Host.ShortcutField_Click(sender, e);

    private void HandsFreeGestureButton_Click(object sender, RoutedEventArgs e) => Host.HandsFreeGestureButton_Click(sender, e);

    private void ShortcutField_ShortcutChanged(object? sender, EventArgs e) => Host.ShortcutField_ShortcutChanged(sender, e);

    private void OpenAiPolishFromKeybindsLink_Click(object sender, RoutedEventArgs e) => Host.OpenAiPolishFromKeybindsLink_Click(sender, e);

    private void PushToTalkSegmentButton_Click(object sender, RoutedEventArgs e) => Host.PushToTalkSegmentButton_Click(sender, e);

    private void SettingRow_Tapped(object sender, TappedRoutedEventArgs e) => Host.SettingRow_Tapped(sender, e);

    private void ToggleSegmentButton_Click(object sender, RoutedEventArgs e) => Host.ToggleSegmentButton_Click(sender, e);
}
