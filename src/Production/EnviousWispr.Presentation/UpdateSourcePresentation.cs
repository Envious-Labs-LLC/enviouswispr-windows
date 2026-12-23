using EnviousWispr.Core.Distribution;

namespace EnviousWispr.Presentation;

/// <summary>What the Check for Updates page says, by where this copy came from.</summary>
/// <remarks>
/// A DIRECT DOWNLOAD DOES NOT UPDATE ITSELF YET. Installing a download without a person choosing it needs
/// a signature to check, and these builds are unsigned, so the page sends them to the releases page.
/// </remarks>
public static class UpdateSourcePresentation
{
    public const string ReleasesPageUrl = "https://github.com/Envious-Labs-LLC/enviouswispr-windows/releases";

    public const string CheckButtonHelpText = "Opens the EnviousWispr releases page in your browser.";

    public const string UpdateSourceText =
        "Check for updates opens our releases page. Download and run the newest installer there; your settings, history, and models stay on this PC.";

    public const string PageDidNotOpenTitle = "The releases page did not open";

    public const string PageDidNotOpenMessage = "Open " + ReleasesPageUrl + " in your browser.";

    /// <summary>The page's resting sentence, before any check.</summary>
    public static string InstalledSentence(InstallOrigin origin, string? version) => origin switch
    {
        InstallOrigin.MicrosoftStore => $"Version {version} is installed from the Microsoft Store.",
        InstallOrigin.DirectDownload => $"You have version {version}. This copy does not update itself yet.",
        _ => "This copy of EnviousWispr was not installed from the Microsoft Store, so it cannot check for updates.",
    };
}
