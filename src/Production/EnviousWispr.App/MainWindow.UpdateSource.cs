using EnviousWispr.Core.Distribution;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>The update card and messages in a direct download, which updates from our website and not from the Microsoft Store. Ref: #42.</summary>
public sealed partial class MainWindow
{
    // Whether a direct copy has its download and checks it now. Dictation waits then, so the card may not say otherwise.
    private bool _directUpdateVerifying;

    // Where a direct copy is with an offer it fetches by itself, and whether the banner waits because of it.
    private QuietUpdateStage? _quietUpdateStage;
    private bool _updateCuesHeld;

    /// <summary>Whether this window has the keyboard, asked of Windows: a window that was refused the front does not know it.</summary>
    internal bool IsInFront =>
        WindowsForegroundTargetProvider.ForegroundWindow()?.Value == WinRT.Interop.WindowNative.GetWindowHandle(this);

    /// <summary>Whether the person has the update banner before them now. First-run setup covers it.</summary>
    internal bool IsUpdateBannerInFront =>
        _settings.HasCompletedOnboarding && _updateBannerCard?.Visibility == Visibility.Visible && IsInFront;

    /// <summary>Whether a meeting summary is being written, on the page or behind it. An update nobody pressed waits for it.</summary>
    internal bool IsWritingMeetingSummary => _meetingSummaries.IsWritingAny;

    /// <summary>Whether this copy can look for updates and install them: a Store copy or a direct one.</summary>
    private bool CanUpdate => _installOrigin.CanUpdate();

    /// <summary>Replaces the card's Store wording, the two switches' included.</summary>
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
        section.InstallUpdatesAutomaticallyDescriptionText.Text = UpdateSourcePresentation.DirectAutomaticText;
        section.InstallUpdatesAutomaticallyHelpFlyoutText.Text = UpdateSourcePresentation.DirectAutomaticHelpText;
        AutomationProperties.SetHelpText(section.InstallUpdatesAutomaticallyToggle, UpdateSourcePresentation.DirectAutomaticHelpText);
        section.ShowTrayUpdateAlertHelpFlyoutText.Text = UpdateSourcePresentation.DirectTrayBadgeHelpText;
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

    /// <summary>Keeps where a direct copy is with an offer it fetches by itself. The next answer that is shown draws it.</summary>
    internal void SetQuietUpdateStage(QuietUpdateStage? stage, bool cuesHeld)
    {
        _quietUpdateStage = stage;
        _updateCuesHeld = cuesHeld;
    }

    /// <summary>The card's sentence for an offer that is fetched by itself, or null when the card says what it always said.</summary>
    private string? QuietUpdateSentence(UpdateOperationResult result) =>
        result.Status == UpdateOperationStatus.UpdateAvailable && _quietUpdateStage is { } stage
            ? UpdateSourcePresentation.QuietUpdateText(stage, result.Version)
            : null;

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
