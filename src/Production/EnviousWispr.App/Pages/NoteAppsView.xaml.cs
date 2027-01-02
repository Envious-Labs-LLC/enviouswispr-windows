using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Pages;

/// <summary>The Note Apps tab of <see cref="MeetingsPageView"/>: the apps, and where each client's notes go.</summary>
public sealed partial class NoteAppsView : UserControl
{
    public NoteAppsView(MainWindow host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        InitializeComponent();
        // Said instead of its label: "Everyone else" alone does not tell what the switch does.
        AutomationProperties.SetName(NoteEveryoneElseToggle, NoteClientsText.EveryoneElseSwitchName);
    }

    internal MainWindow Host { get; }

    private void NoteAppsObsidianButton_Click(object sender, RoutedEventArgs e) =>
        Host.NoteAppsObsidianButton_Click(sender, e);

    private void NoteAppsNotionButton_Click(object sender, RoutedEventArgs e) =>
        Host.NoteAppsNotionButton_Click(sender, e);

    private void NoteAppsOneNoteButton_Click(object sender, RoutedEventArgs e) =>
        Host.NoteAppsOneNoteButton_Click(sender, e);

    private void NoteEveryoneElseEditButton_Click(object sender, RoutedEventArgs e) =>
        Host.NoteEveryoneElseEditButton_Click(sender, e);

    // Raised by a click, the keyboard and a screen reader alike.
    private void NoteEveryoneElseToggle_Toggled(object sender, RoutedEventArgs e) =>
        Host.NoteEveryoneElseToggle_Toggled(sender, e);

    private void SettingRow_Tapped(object sender, TappedRoutedEventArgs e) =>
        Host.SettingRow_Tapped(sender, e);
}
