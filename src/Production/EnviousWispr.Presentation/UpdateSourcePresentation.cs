using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Presentation;

/// <summary>Where a website copy is with an update it fetches by itself.</summary>
public enum QuietUpdateStage
{
    Downloading,
    WaitingForUnmeteredNetwork,
    Ready,
}

/// <summary>What the Updates card and the update messages say, by where this copy came from.</summary>
/// <remarks>
/// A DIRECT COPY NEVER READS THE WORD STORE. The Microsoft Store does not update it, so every sentence that names the
/// Store has its own version here; the sentences that are the same for both come from <see cref="UpdateUrgencyPolicy"/>.
/// </remarks>
public static class UpdateSourcePresentation
{
    public static string DirectDownloadSourceText =>
        Loc.T("EnviousWispr looks for a new version about once an hour. It installs one only when you choose Install update, unless you turn on automatic updates. Your settings, history, and models stay on this PC.");

    /// <summary>The row under Install updates automatically.</summary>
    public static string DirectAutomaticText =>
        Loc.T("Downloads new versions in the background and installs them while you are away.");

    /// <summary>The help flyout of Install updates automatically, and what a screen reader adds to its switch.</summary>
    public static string DirectAutomaticHelpText =>
        Loc.T("When on, EnviousWispr downloads a new version in the background, but not on a metered connection. It installs it after 5 minutes without input, or after an hour if an app keeps the screen on. It waits while an EnviousWispr window is open, something is recording, or an app is full screen. The app then opens again in the notification area.");

    /// <summary>The help flyout of Show update badge in system tray.</summary>
    public static string DirectTrayBadgeHelpText =>
        Loc.T("Shows an update badge on the tray icon and menu while an update is waiting. When off, the tray icon stays plain and you can still install updates from the tray menu or Settings.");

    /// <summary>The card's sentence while a website copy fetches or holds an update by itself.</summary>
    public static string QuietUpdateText(QuietUpdateStage stage, string? version)
    {
        var shown = UpdateUrgencyPolicy.FormatDisplayVersion(version);
        return stage switch
        {
            QuietUpdateStage.Downloading => Loc.Format("Version {0} is downloading in the background. It installs while you are away and no EnviousWispr window is open.", shown),
            QuietUpdateStage.WaitingForUnmeteredNetwork => Loc.Format("Version {0} is available. It downloads when this PC is no longer on a metered connection, or when you choose Install update.", shown),
            QuietUpdateStage.Ready => Loc.Format("Version {0} is ready. It installs while you are away and no EnviousWispr window is open, or when you choose Install update.", shown),
            _ => throw new ArgumentOutOfRangeException(nameof(stage)),
        };
    }

    /// <summary>The title of the one notification about a new version.</summary>
    public static string NoticeTitle => Loc.T("Update available");

    /// <summary>What the one notification about a new version says.</summary>
    public static string NoticeText(string? version) =>
        Loc.Format("EnviousWispr {0} is available. Click here to see it.", UpdateUrgencyPolicy.FormatDisplayVersion(version));

    /// <summary>The last sentence before the app closes for the update.</summary>
    public static string DirectHandOverText =>
        Loc.T("EnviousWispr closes now, updates, and opens again. If it does not, open it from the Start menu or run the installer from enviouswispr.com/windows. Your settings and history stay on this PC.");

    /// <summary>What a screen reader adds to Check for updates in a direct copy.</summary>
    public static string DirectCheckHelpText =>
        Loc.T("Asks enviouswispr.com whether a newer version is available. Checking never interrupts a dictation.");

    /// <summary>What a screen reader adds to Install update in a direct copy.</summary>
    public static string DirectInstallHelpText =>
        Loc.T("Downloads the new version while you keep working. EnviousWispr closes when the download is ready, and opens again in the new version.");

    /// <summary>What replaces the downloading sentence once the download is there: from then on the session is held.</summary>
    public static string DirectVerifyingText => Loc.T("Checking the download. Dictation is paused for a moment.");

    public static string DirectDownloadingTitle => Loc.T("Updating EnviousWispr");

    public static string DirectHandOverTitle => Loc.T("Update ready");

    public static string DirectNotInstalledTitle => Loc.T("Update not installed");

    /// <summary>What the version that stays says after an update that failed, before or after the app closed.</summary>
    public static string DirectNotInstalledText =>
        Loc.T("The update did not finish. Your current version is unchanged. Check that this PC has free disk space and try again, or get the installer from enviouswispr.com/windows.");

    private static string DirectCheckFailedText =>
        Loc.T("EnviousWispr could not check for updates. Your current version is unchanged. Try again later.");

    private static string DirectDownloadFailedText =>
        Loc.T("The download did not finish. Your current version is unchanged. Try again later.");

    private static string DirectUnverifiedText =>
        Loc.T("EnviousWispr did not install the update, because the file could not be confirmed as ours. Your current version is unchanged. Get the installer from enviouswispr.com/windows.");

    /// <summary>The card's resting sentence, before any check.</summary>
    public static string InstalledSentence(InstallOrigin origin, string? version) => origin switch
    {
        InstallOrigin.MicrosoftStore => Loc.Format("Version {0} is installed from the Microsoft Store.", version),
        InstallOrigin.DirectDownload => Loc.Format("You have version {0}.", version),
        _ => Loc.T("This copy of EnviousWispr was not installed from the Microsoft Store, so it cannot check for updates."),
    };

    /// <summary>The card's sentence while a check runs.</summary>
    public static string CheckingText(InstallOrigin origin) => origin == InstallOrigin.DirectDownload
        ? Loc.T("Checking for updates…")
        : Loc.T("Checking the Microsoft Store for updates…");

    /// <summary>The card's sentence after Install update: the Store is asked, or a direct copy downloads.</summary>
    public static string InstallingText(InstallOrigin origin, string? version) => origin == InstallOrigin.DirectDownload
        ? Loc.Format("Downloading version {0}. You can keep dictating. EnviousWispr closes when the download is ready.", UpdateUrgencyPolicy.FormatDisplayVersion(version))
        : Loc.T("Asking the Microsoft Store to install the update…");

    /// <summary>The card's sentence for the outcome of a check or an install.</summary>
    public static string StatusText(
        InstallOrigin origin,
        UpdateOperationResult result,
        string? currentVersion,
        int? uatBehindOverride = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        return (origin == InstallOrigin.DirectDownload ? DirectStatusText(result.Status) : null)
            ?? UpdateUrgencyPolicy.BuildSettingsUpdateStatusText(result, currentVersion, uatBehindOverride);
    }

    /// <summary>The message for an outcome that ends an Update now pressed on the banner, or null when it has none.</summary>
    public static (string Title, string Message, bool IsWarning)? OutcomeNotice(
        InstallOrigin origin,
        UpdateOperationStatus status) => (origin, status) switch
        {
            (InstallOrigin.DirectDownload, UpdateOperationStatus.NotPackaged or UpdateOperationStatus.Failed) =>
                (Loc.T("Update not started"), DirectCheckFailedText, true),
            (InstallOrigin.DirectDownload, UpdateOperationStatus.DownloadFailed) =>
                (Loc.T("Update not downloaded"), DirectDownloadFailedText, true),
            (InstallOrigin.DirectDownload, UpdateOperationStatus.Unverified) =>
                (DirectNotInstalledTitle, DirectUnverifiedText, true),
            (InstallOrigin.DirectDownload, UpdateOperationStatus.NotInstalled) =>
                (DirectNotInstalledTitle, DirectNotInstalledText, true),
            _ => UpdateUrgencyPolicy.ResolveBannerOutcomeNotice(status, origin == InstallOrigin.MicrosoftStore),
        };

    /// <summary>A direct copy's own sentence, or null where it says what a Store copy says.</summary>
    private static string? DirectStatusText(UpdateOperationStatus status) => status switch
    {
        UpdateOperationStatus.Installing => DirectHandOverText,
        UpdateOperationStatus.NotPackaged or UpdateOperationStatus.Failed => DirectCheckFailedText,
        UpdateOperationStatus.DownloadFailed => DirectDownloadFailedText,
        UpdateOperationStatus.Unverified => DirectUnverifiedText,
        UpdateOperationStatus.NotInstalled => DirectNotInstalledText,
        UpdateOperationStatus.BusyDictating or
            UpdateOperationStatus.BusyTranscribingFile or
            UpdateOperationStatus.BusyRecordingMeeting or
            UpdateOperationStatus.NoUpdate or
            UpdateOperationStatus.UpdateAvailable or
            UpdateOperationStatus.Cancelled => null,
    };
}
