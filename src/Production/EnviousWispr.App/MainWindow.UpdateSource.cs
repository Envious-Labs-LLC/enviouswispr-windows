using EnviousWispr.Core.Distribution;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>The update card and messages in a direct download, which updates from our website and not from the Microsoft Store. Ref: #42.</summary>
public sealed partial class MainWindow
{
    // Whether a direct copy has its download and checks it now. Dictation waits then, so the card may not say otherwise.
    private bool _directUpdateVerifying;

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

    /// <summary>Says that a direct copy checks its download, and that dictation waits, until the outcome is known.</summary>
    public void SetUpdateVerificationInProgress()
    {
        _directUpdateVerifying = true;
        if (_updateApplyTriggeredFromBanner)
        {
            ShowMessage(
                UpdateSourcePresentation.DirectDownloadingTitle,
                UpdateSourcePresentation.DirectVerifyingText,
                InfoBarSeverity.Informational);
        }

        SetUpdateInstallInProgress();
    }

    /// <summary>What the card says while an install goes on.</summary>
    private string InstallInProgressText() => _directUpdateVerifying
        ? UpdateSourcePresentation.DirectVerifyingText
        : UpdateSourcePresentation.InstallingText(_installOrigin, _latestOfferedUpdateVersion);

    /// <summary>Says after the app opened again that the update did not install.</summary>
    public void ShowUpdateNotInstalled() => ShowMessage(
        UpdateSourcePresentation.DirectNotInstalledTitle,
        UpdateSourcePresentation.DirectNotInstalledText,
        InfoBarSeverity.Warning);

    /// <summary>Says on every page that the app closes now: the download may have ended while the person was elsewhere.</summary>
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
