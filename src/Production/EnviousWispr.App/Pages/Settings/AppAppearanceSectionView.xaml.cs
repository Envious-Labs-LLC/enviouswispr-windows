using EnviousWispr.App.Localization;
using EnviousWispr.Core.Localization;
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
        ShowAppLanguage();
    }

    internal MainWindow Host { get; }

    private void DarkThemeSegmentButton_Click(object sender, RoutedEventArgs e) => Host.DarkThemeSegmentButton_Click(sender, e);

    private void LightThemeSegmentButton_Click(object sender, RoutedEventArgs e) => Host.LightThemeSegmentButton_Click(sender, e);

    private void OpenStartupSettingsButton_Click(object sender, RoutedEventArgs e) => Host.OpenStartupSettingsButton_Click(sender, e);

    private void SettingRow_Tapped(object sender, TappedRoutedEventArgs e) => Host.SettingRow_Tapped(sender, e);

    private void StartAtLoginToggle_Toggled(object sender, RoutedEventArgs e) => Host.StartAtLoginToggle_Toggled(sender, e);

    private void SystemThemeSegmentButton_Click(object sender, RoutedEventArgs e) => Host.SystemThemeSegmentButton_Click(sender, e);

    // The row is there only where the languages are offered; each is named in itself (#834).
    private void ShowAppLanguage()
    {
        if (!InterfaceLanguageStartup.Offered)
        {
            return;
        }

        AddLanguage(InterfaceLanguages.SystemDefault, Loc.T("System default"));
        foreach (var language in InterfaceLanguages.Shipped)
        {
            AddLanguage(language, InterfaceLanguages.OwnName(language));
        }

        SelectSavedChoice();
        AppLanguageBlock.Visibility = Visibility.Visible;
        ShowRelaunchOffer();
    }

    private void AddLanguage(string choice, string name) =>
        AppLanguageComboBox.Items.Add(new ComboBoxItem { Content = name, Tag = choice });

    private void SelectSavedChoice() =>
        AppLanguageComboBox.SelectedItem = AppLanguageComboBox.Items
            .Cast<ComboBoxItem>()
            .First(item => (string)item.Tag == InterfaceLanguageStartup.Choice);

    private void AppLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if ((AppLanguageComboBox.SelectedItem as ComboBoxItem)?.Tag is not string choice ||
            choice == InterfaceLanguageStartup.Choice)
        {
            return;
        }

        if (InterfaceLanguageStartup.Save(choice))
        {
            ShowRelaunchOffer();
            return;
        }

        // Back to what is saved, so the list never shows a choice that will not be there next time.
        SelectSavedChoice();
        Say(Loc.T("EnviousWispr could not save that choice. Try again."));
    }

    private async void AppLanguageRelaunchButton_Click(object sender, RoutedEventArgs e)
    {
        Hush();
        if (await Host.RelaunchToApplyLanguageAsync().ConfigureAwait(true) is { } refusal)
        {
            Say(refusal);
        }
    }

    // Offered only when a restart would change the language on screen.
    private void ShowRelaunchOffer()
    {
        AppLanguagePending.Visibility =
            InterfaceLanguageStartup.LanguageFor(InterfaceLanguageStartup.Choice) == Loc.Language
                ? Visibility.Collapsed
                : Visibility.Visible;
        Hush();
    }

    // The row under the list takes room only when it holds the offer or a sentence.
    private void Hush()
    {
        MainWindow.SetLiveRegion(AppLanguageNotice, string.Empty, Visibility.Collapsed);
        AppLanguageExtrasRow.Visibility = AppLanguagePending.Visibility;
    }

    private void Say(string sentence)
    {
        AppLanguageExtrasRow.Visibility = Visibility.Visible;
        MainWindow.SetLiveRegion(AppLanguageNotice, sentence, Visibility.Visible);
    }
}
