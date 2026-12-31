using EnviousWispr.Core.Distribution;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The exact sentences of the update card and the update messages in a copy installed from our website.</summary>
public sealed class UpdateSourceSentencesTests
{
    [Fact]
    public void ADirectCopySaysExactlyThis()
    {
        const InstallOrigin Direct = InstallOrigin.DirectDownload;
        Assert.Equal("You have version 1.2.2.", UpdateSourcePresentation.InstalledSentence(Direct, "1.2.2"));
        Assert.Equal(
            "EnviousWispr looks for a new version about once an hour. It installs one only when you choose Install update, unless you turn on automatic updates. Your settings, history, and models stay on this PC.",
            UpdateSourcePresentation.DirectDownloadSourceText);
        Assert.Equal(
            "Downloads new versions in the background and installs them while you are away.",
            UpdateSourcePresentation.DirectAutomaticText);
        Assert.Equal(
            "When on, EnviousWispr downloads a new version in the background, but not on a metered connection. It installs it after 5 minutes without input, or after an hour if an app keeps the screen on. It waits while an EnviousWispr window is open, something is recording, or an app is full screen. The app then opens again in the notification area.",
            UpdateSourcePresentation.DirectAutomaticHelpText);
        Assert.Equal(
            "Shows an update badge on the tray icon and menu while an update is waiting. When off, the tray icon stays plain and you can still install updates from the tray menu or Settings.",
            UpdateSourcePresentation.DirectTrayBadgeHelpText);
        Assert.Equal(
            "Version 1.2.3 is downloading in the background. It installs while you are away and no EnviousWispr window is open.",
            UpdateSourcePresentation.QuietUpdateText(QuietUpdateStage.Downloading, "1.2.3"));
        Assert.Equal(
            "Version 1.2.3 is available. It downloads when this PC is no longer on a metered connection, or when you choose Install update.",
            UpdateSourcePresentation.QuietUpdateText(QuietUpdateStage.WaitingForUnmeteredNetwork, "1.2.3"));
        Assert.Equal(
            "Version 1.2.3 is ready. It installs while you are away and no EnviousWispr window is open, or when you choose Install update.",
            UpdateSourcePresentation.QuietUpdateText(QuietUpdateStage.Ready, "1.2.3"));
        Assert.Equal("Update available", UpdateSourcePresentation.NoticeTitle);
        Assert.Equal(
            "EnviousWispr 1.2.3 is available. Click here to see it.",
            UpdateSourcePresentation.NoticeText("1.2.3"));
        Assert.Equal("Checking for updates\u2026", UpdateSourcePresentation.CheckingText(Direct));
        Assert.Equal(
            "Downloading version 1.2.3. You can keep dictating. EnviousWispr closes when the download is ready.",
            UpdateSourcePresentation.InstallingText(Direct, "1.2.3"));
        Assert.Equal("Checking the download. Dictation is paused for a moment.", UpdateSourcePresentation.DirectVerifyingText);
        Assert.Equal(
            "EnviousWispr closes now, updates, and opens again. If it does not, open it from the Start menu or run the installer from enviouswispr.com/windows. Your settings and history stay on this PC.",
            Status(Direct, UpdateOperationStatus.Installing));
        Assert.Equal(
            "EnviousWispr could not check for updates. Your current version is unchanged. Try again later.",
            Status(Direct, UpdateOperationStatus.Failed));
        Assert.Equal(
            "The download did not finish. Your current version is unchanged. Try again later.",
            Status(Direct, UpdateOperationStatus.DownloadFailed));
        Assert.Equal(
            "EnviousWispr did not install the update, because the file could not be confirmed as ours. Your current version is unchanged. Get the installer from enviouswispr.com/windows.",
            Status(Direct, UpdateOperationStatus.Unverified));
        Assert.Equal(
            "The update did not finish. Your current version is unchanged. Check that this PC has free disk space and try again, or get the installer from enviouswispr.com/windows.",
            Status(Direct, UpdateOperationStatus.NotInstalled));
    }

    private static string Status(InstallOrigin origin, UpdateOperationStatus status) =>
        UpdateSourcePresentation.StatusText(origin, new UpdateOperationResult(status, "1.2.3"), "1.2.2");
}
