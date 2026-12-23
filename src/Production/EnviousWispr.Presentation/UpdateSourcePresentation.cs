using EnviousWispr.Core.Distribution;

namespace EnviousWispr.Presentation;

/// <summary>What the Updates card says, by where this copy came from.</summary>
/// <remarks>
/// A DIRECT DOWNLOAD DOES NOT UPDATE ITSELF YET. Installing a download without a person choosing it needs
/// a signature to check, and these builds are unsigned and sent only to testers, so the card says who has
/// the next one instead of offering a button that leads nowhere.
/// </remarks>
public static class UpdateSourcePresentation
{
    public const string DirectDownloadSourceText =
        "Newer test builds come from the person who sent you this one. Installing a newer build keeps your settings, history, and models.";

    /// <summary>The card's resting sentence, before any check.</summary>
    public static string InstalledSentence(InstallOrigin origin, string? version) => origin switch
    {
        InstallOrigin.MicrosoftStore => $"Version {version} is installed from the Microsoft Store.",
        InstallOrigin.DirectDownload => $"You have test version {version}. It does not update itself.",
        _ => "This copy of EnviousWispr was not installed from the Microsoft Store, so it cannot check for updates.",
    };
}
