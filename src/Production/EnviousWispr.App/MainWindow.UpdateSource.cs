using EnviousWispr.Core.Distribution;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>The Check for Updates page in a direct download, which the Microsoft Store does not update. Ref: #42.</summary>
public sealed partial class MainWindow
{
    /// <summary>Replaces the page's Store wording and options, which do nothing in a direct download.</summary>
    private void ShowDirectDownloadUpdateSource()
    {
        if (_installOrigin != InstallOrigin.DirectDownload ||
            _settingsPageView?.AppUpdatesLicensesSectionView is not { } section)
        {
            return;
        }

        AutomationProperties.SetHelpText(section.CheckForUpdatesButton, UpdateSourcePresentation.CheckButtonHelpText);
        section.ApplyUpdateButton.Visibility = Visibility.Collapsed;
        section.UpdateSourceText.Text = UpdateSourcePresentation.UpdateSourceText;
        section.StoreUpdateOptions.Visibility = Visibility.Collapsed;
    }

    internal void CheckForUpdatesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_installOrigin == InstallOrigin.DirectDownload)
        {
            OpenReleasesPage();
            return;
        }

        UpdateCheckRequested?.Invoke();
    }

    private async void OpenReleasesPage()
    {
        var opened = false;
        try
        {
            opened = await Windows.System.Launcher.LaunchUriAsync(new Uri(UpdateSourcePresentation.ReleasesPageUrl));
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
        }

        if (!opened)
        {
            ShowMessage(
                UpdateSourcePresentation.PageDidNotOpenTitle,
                UpdateSourcePresentation.PageDidNotOpenMessage,
                InfoBarSeverity.Warning);
        }
    }
}
