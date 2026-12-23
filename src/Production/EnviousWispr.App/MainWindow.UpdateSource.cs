using EnviousWispr.Core.Distribution;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;

namespace EnviousWispr.App;

/// <summary>The Updates card in a direct download, which the Microsoft Store does not update. Ref: #42.</summary>
public sealed partial class MainWindow
{
    /// <summary>Replaces the card's Store wording, and hides the Store buttons and options, which do nothing here.</summary>
    private void ShowDirectDownloadUpdateSource()
    {
        if (_installOrigin != InstallOrigin.DirectDownload ||
            _settingsPageView?.AppUpdatesLicensesSectionView is not { } section)
        {
            return;
        }

        section.StoreUpdateActions.Visibility = Visibility.Collapsed;
        section.UpdateSourceText.Text = UpdateSourcePresentation.DirectDownloadSourceText;
        section.StoreUpdateOptions.Visibility = Visibility.Collapsed;
    }
}
