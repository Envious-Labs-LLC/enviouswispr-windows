namespace EnviousWispr.Core.Distribution;

/// <summary>Where this copy of the app came from, which decides who updates it and which runtime it trusts. Ref #42.</summary>
public enum InstallOrigin
{
    /// <summary>A build run from a development checkout: nothing updates it.</summary>
    Development,

    /// <summary>The Microsoft Store package (or a sideloaded test package): the Store updates it.</summary>
    MicrosoftStore,

    /// <summary>The installer people download from our releases page.</summary>
    DirectDownload,
}

/// <summary>Reads the install origin from facts fixed before the app starts.</summary>
public static class InstallOrigins
{
    /// <summary>The build metadata key <c>scripts/package-direct.ps1</c> stamps into the app it packages.</summary>
    public const string MetadataKey = "EnviousWisprInstallOrigin";

    public const string DirectDownloadValue = "direct";

    /// <remarks>
    /// PACKAGE IDENTITY WINS. Only Windows grants it, so a copy that has it is the Store's to update
    /// whatever the build says. A build that names no origin is a development build.
    /// </remarks>
    public static InstallOrigin Resolve(bool hasPackageIdentity, string? embeddedOrigin)
    {
        if (hasPackageIdentity)
        {
            return InstallOrigin.MicrosoftStore;
        }

        return string.Equals(embeddedOrigin, DirectDownloadValue, StringComparison.Ordinal)
            ? InstallOrigin.DirectDownload
            : InstallOrigin.Development;
    }

    /// <summary>Whether people outside the team run this copy: it uses only the files it shipped with.</summary>
    public static bool IsReleased(this InstallOrigin origin) => origin != InstallOrigin.Development;

    /// <summary>The version a build carries, without the source revision the SDK appends after a plus sign.</summary>
    public static string? DisplayVersion(string? informationalVersion)
    {
        if (string.IsNullOrWhiteSpace(informationalVersion))
        {
            return null;
        }

        var trimmed = informationalVersion.Trim();
        var plus = trimmed.IndexOf('+', StringComparison.Ordinal);
        return plus > 0 ? trimmed[..plus] : trimmed;
    }
}
