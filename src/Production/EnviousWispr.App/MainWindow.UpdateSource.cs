using EnviousWispr.Core.Distribution;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>The update card and messages in a direct download, which updates from our website and not from the Microsoft Store. Ref: #42.</summary>
public sealed partial class MainWindow
{
    /// <summary>Whether this copy can look for updates and install them: a Store copy or a direct one.</summary>
    private bool CanUpdate => _installOrigin.CanUpdate();

    /// <summary>Replaces the card's Store wording, and hides the Store options, which do nothing here.</summary>
    private void ShowDirectDownloadUpdateSource()
    {
        if (!_installOrigin.UpdatesFromWebsite() ||
            _settingsPageView?.AppUpdatesLicensesSectionView is not { } section)
        {
            return;
        }

        section.UpdateSourceText.Text = UpdateSourcePresentation.DirectDownloadSourceText;
        AutomationProperties.SetHelpText(section.CheckForUpdatesButton, UpdateSourcePresentation.DirectCheckHelpText);
        AutomationProperties.SetHelpText(section.ApplyUpdateButton, UpdateSourcePresentation.DirectInstallHelpText);
        section.StoreUpdateOptions.Visibility = Visibility.Collapsed;
    }

    /// <summary>Says that the download began when Update now was pressed on the banner, on whatever page that was.</summary>
    /// <remarks>Called again while the same install goes on; it speaks once.</remarks>
    private void ShowDirectDownloadStarted()
    {
        if (_installOrigin.UpdatesFromWebsite() && _updateApplyTriggeredFromBanner && !_updateInstallInProgress)
        {
            ShowMessage(
                UpdateSourcePresentation.DirectDownloadingTitle,
                UpdateSourcePresentation.InstallingText(_installOrigin, _latestOfferedUpdateVersion),
                InfoBarSeverity.Informational);
        }
    }

    /// <summary>Says on every page that Setup opens now: the download may have ended while the person was elsewhere.</summary>
    private void ShowDirectHandOver(UpdateOperationStatus status)
    {
        if (!IsStoreCopy && status == UpdateOperationStatus.Installing)
        {
            ShowMessage(
                UpdateSourcePresentation.DirectHandOverTitle,
                UpdateSourcePresentation.DirectHandOverText,
                InfoBarSeverity.Informational);
        }
    }
}
