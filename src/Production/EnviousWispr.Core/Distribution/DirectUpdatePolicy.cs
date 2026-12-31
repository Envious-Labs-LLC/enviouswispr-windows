using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace EnviousWispr.Core.Distribution;

/// <summary>The Setup file that update.json points a direct copy to.</summary>
/// <param name="Version">The offered version.</param>
/// <param name="Address">Where Setup is downloaded from; its host is on the list.</param>
/// <param name="Size">The exact length of Setup in bytes.</param>
/// <param name="Sha256">What the complete file hashes to. It says that a download is whole, never that the file is ours.</param>
public sealed record DirectUpdateOffer(UpdateVersion Version, Uri Address, long Size, string Sha256);

/// <summary>The rules by which a copy installed from our website finds and accepts a newer Setup. Ref: #42.</summary>
/// <remarks>
/// AN ADDRESS IS NEVER PROOF. update.json and the hosts below only say where to look. What makes a file ours is the
/// signature that Windows verified, the publisher in it and the version in it, all read from the file that is unpacked.
/// That is also why a test may point the check at another address.
/// </remarks>
public static class DirectUpdatePolicy
{
    /// <summary>Replaces the address of update.json for a test. HTTPS only.</summary>
    public const string ManifestAddressVariable = "ENVIOUSWISPR_UPDATE_MANIFEST_URL";

    /// <summary>Our publisher ID, which the signing service writes into every certificate it issues to us.</summary>
    public const string PublisherId = "1.3.6.1.4.1.311.97.442094287.370325647.157228167.873663346";

    public const string UserAgent = "EnviousWispr";

    public const int MaximumRedirects = 5;

    public const int MaximumManifestBytes = 64 * 1024;

    public const long MaximumSetupBytes = 1024L * 1024 * 1024;

    /// <summary>What a download is called until it is complete, and the note beside it that lets it go on later.</summary>
    /// <remarks>The names the downloader writes. Both stay after a cut, and after a restart, until the file is whole.</remarks>
    public const string PartialSuffix = ".partial";
    public const string ResumeSuffix = ".resume.json";

    // What 1.0.0 and 1.0.1 called an unfinished download. Nothing can go on from it.
    private const string OldPartialSuffix = ".part";

    // A version part above this cannot be written into a Windows file's version, so no Setup of ours can carry it.
    private const int MaximumVersionPart = ushort.MaxValue;
    private const int MaximumVersionLength = 64;
    private const int Sha256HexLength = 64;
    private const string FolderName = "updates";
    private const string SetupPrefix = "EnviousWispr-";
    private const string SetupSuffix = "-Setup.exe";
    private const string WebsiteHost = "enviouswispr.com";
    private const string ReleaseHost = "github.com";
    private const string ReleaseFileHostSuffix = ".githubusercontent.com";

    /// <summary>The longest one look may take. The answer comes over three hosts, which a slow line does not manage in 5 seconds.</summary>
    public static TimeSpan CheckLimit { get; } = TimeSpan.FromSeconds(20);

    /// <summary>How long a download may bring no data before it is given up.</summary>
    public static TimeSpan StallLimit { get; } = TimeSpan.FromSeconds(60);

    /// <summary>How long the sentence before the hand-over stays readable.</summary>
    public static TimeSpan HandOverNotice { get; } = TimeSpan.FromSeconds(3);

    public static Uri DefaultManifestAddress { get; } = new("https://enviouswispr.com/windows/update.json");

    /// <summary>Whether a copy with this origin can look for updates and install them.</summary>
    public static bool CanUpdate(this InstallOrigin origin) =>
        origin is InstallOrigin.MicrosoftStore or InstallOrigin.DirectDownload;

    /// <summary>Whether this copy gets its updates from our website. A Store or development copy never does.</summary>
    public static bool UpdatesFromWebsite(this InstallOrigin origin) => origin == InstallOrigin.DirectDownload;

    /// <summary>The folder that downloaded Setup files are kept in.</summary>
    public static string UpdatesDirectory(string parentDirectory) => Path.Combine(parentDirectory, FolderName);

    /// <summary>Where update.json is read; null when the test address is not HTTPS, and the check then fails.</summary>
    public static Uri? ResolveManifestAddress(string? testAddress)
    {
        if (string.IsNullOrWhiteSpace(testAddress))
        {
            return DefaultManifestAddress;
        }

        return Uri.TryCreate(testAddress.Trim(), UriKind.Absolute, out var address) && address.Scheme == Uri.UriSchemeHttps
            ? address
            : null;
    }

    /// <summary>Whether a request may go to this address. Asked before every request, so for every redirect too.</summary>
    /// <param name="address">The address about to be asked.</param>
    /// <param name="testHost">The host of the test address, when there is one.</param>
    public static bool IsAllowedAddress([NotNullWhen(true)] Uri? address, string? testHost = null)
    {
        if (address is not { IsAbsoluteUri: true } || address.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        var host = address.IdnHost;
        return string.Equals(host, WebsiteHost, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, ReleaseHost, StringComparison.OrdinalIgnoreCase) ||
            (host.Length > ReleaseFileHostSuffix.Length &&
                host.EndsWith(ReleaseFileHostSuffix, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(testHost) && string.Equals(host, testHost, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Reads update.json; null when any field is missing, malformed or outside the limits.</summary>
    /// <remarks>
    /// THE SHA-256 SAYS ONLY THAT A DOWNLOAD IS WHOLE. It comes from the same place as the address, so it proves nothing
    /// about whose file it is; the signature does that, on the file itself.
    /// </remarks>
    public static DirectUpdateOffer? ParseManifest(ReadOnlyMemory<byte> json, string? testHost = null)
    {
        if (json.Length > MaximumManifestBytes)
        {
            return null;
        }

        try
        {
            // Some Windows tools start a text file with a mark that is not JSON.
            var mark = Encoding.UTF8.Preamble;
            using var document = JsonDocument.Parse(json.Span.StartsWith(mark) ? json[mark.Length..] : json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                ReadText(root, "version") is not { Length: <= MaximumVersionLength } versionText ||
                !UpdateUrgencyPolicy.TryParseVersion(versionText, out var version) ||
                !FitsAWindowsFileVersion(version) ||
                !Uri.TryCreate(ReadText(root, "url"), UriKind.Absolute, out var address) ||
                !IsAllowedAddress(address, testHost) ||
                !root.TryGetProperty("size", out var sizeField) ||
                sizeField.ValueKind != JsonValueKind.Number ||
                !sizeField.TryGetInt64(out var size) ||
                size is < 1 or > MaximumSetupBytes ||
                ReadText(root, "sha256") is not { Length: Sha256HexLength } sha256 ||
                !sha256.All(char.IsAsciiHexDigit))
            {
                return null;
            }

            return new DirectUpdateOffer(version, address, size, sha256);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Not JSON, or a string whose escapes are not text.
            return null;
        }
    }

    /// <summary>What an offer means for this copy: newer, or nothing newer, or no answer when this copy's own version is unreadable.</summary>
    public static UpdateOperationResult Decide(string? installedVersion, DirectUpdateOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        if (!UpdateUrgencyPolicy.TryParseVersion(installedVersion, out var installed))
        {
            return new UpdateOperationResult(UpdateOperationStatus.Failed);
        }

        // A TEST VERSION GOES ONLY TO A COPY THAT IS ONE. A released copy is not moved onto a prerelease.
        return offer.Version > installed && (!offer.Version.IsPreRelease || installed.IsPreRelease)
            ? new UpdateOperationResult(UpdateOperationStatus.UpdateAvailable, offer.Version.ToDisplayString())
            : new UpdateOperationResult(UpdateOperationStatus.NoUpdate, installedVersion);
    }

    /// <summary>Setup's file name, built from a parsed version and never from text that came over the network.</summary>
    public static string SetupFileName(UpdateVersion version) => SetupPrefix + version.ToDisplayString() + SetupSuffix;

    /// <summary>The update package and the updater, both taken out of the verified Setup.</summary>
    public const string PackageFileName = "EnviousWispr-Update.nupkg";

    public const string UpdaterFileName = "EnviousWispr-Update.exe";

    /// <summary>What the app is started with after an update: the version that asked for it.</summary>
    public static string UpdatingFromArgument(string? version) => "--updating-from=" + version;

    /// <summary>What the app is also started with after an update that nobody watched: it comes back without its window.</summary>
    public const string InBackgroundArgument = "--in-background";

    /// <summary>Whether this start follows an update that installed itself, so nobody asked for a window.</summary>
    public static bool StartedInBackground(IEnumerable<string> arguments) =>
        arguments.Contains(InBackgroundArgument, StringComparer.Ordinal);

    /// <summary>What the app is started with after an update, by the updater or by this copy when the updater did not start.</summary>
    public static IReadOnlyList<string> RestartArguments(string? version, bool inBackground) =>
        inBackground ? [UpdatingFromArgument(version), InBackgroundArgument] : [UpdatingFromArgument(version)];

    /// <summary>Whether this start follows an update that left the version that asked for it in place.</summary>
    public static bool UpdateDidNotInstall(IEnumerable<string> arguments, string? running) =>
        arguments.Contains(UpdatingFromArgument(running), StringComparer.Ordinal);

    /// <summary>What the updater is told: wait until this app has ended, install the package, and open the app again.</summary>
    /// <param name="inBackground">Nobody is at the PC: the updater shows nothing, and the app comes back without its window.</param>
    public static IReadOnlyList<string> ApplyArguments(
        string installFolder,
        string packagePath,
        int appProcessId,
        string? version,
        bool inBackground = false) =>
    [
        "--rootDir",
        installFolder,
        "apply",
        .. inBackground ? ["--silent"] : Array.Empty<string>(),
        "--waitPid",
        appProcessId.ToString(CultureInfo.InvariantCulture),
        "--package",
        packagePath,
        "--",
        .. RestartArguments(version, inBackground),
    ];

    /// <summary>Whether a file in the updates folder is one this feature wrote and no longer needs.</summary>
    /// <remarks>An unfinished download of a newer version is still needed: the next one goes on from it.</remarks>
    public static bool IsLeftover(string fileName, UpdateVersion running)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        if (fileName is PackageFileName or UpdaterFileName)
        {
            return true;
        }

        return fileName.EndsWith(OldPartialSuffix, StringComparison.Ordinal)
            ? TryReadSetupVersion(fileName[..^OldPartialSuffix.Length], out _)
            : TryReadDownloadVersion(fileName, out var version) && version <= running;
    }

    /// <summary>Whether a file in the updates folder is a download, whole or not, of another version than the offered one.</summary>
    public static bool IsOfAnotherVersion(string fileName, UpdateVersion offered)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        return TryReadDownloadVersion(fileName, out var version) && version.CompareTo(offered) != 0;
    }

    /// <summary>Whether the signer certificate names our publisher ID. The whole ID must match, not the start of a longer one.</summary>
    public static bool IsOurPublisher(IEnumerable<string> signerUsages)
    {
        ArgumentNullException.ThrowIfNull(signerUsages);
        return signerUsages.Contains(PublisherId, StringComparer.Ordinal);
    }

    /// <summary>Whether a signed file is the offered version and newer than this copy, so an old Setup of ours is refused too.</summary>
    public static bool IsOfferedVersion(string? productVersion, UpdateVersion offered, UpdateVersion running) =>
        UpdateUrgencyPolicy.TryParseVersion(productVersion, out var actual) &&
        actual.CompareTo(offered) == 0 &&
        actual > running;

    /// <summary>The version of a Setup, or of an unfinished one or the note beside it.</summary>
    private static bool TryReadDownloadVersion(string fileName, out UpdateVersion version)
    {
        foreach (var suffix in new[] { PartialSuffix, ResumeSuffix })
        {
            if (fileName.EndsWith(suffix, StringComparison.Ordinal))
            {
                return TryReadSetupVersion(fileName[..^suffix.Length], out version);
            }
        }

        return TryReadSetupVersion(fileName, out version);
    }

    private static bool TryReadSetupVersion(string fileName, out UpdateVersion version)
    {
        version = default;
        return fileName.Length > SetupPrefix.Length + SetupSuffix.Length &&
            fileName.StartsWith(SetupPrefix, StringComparison.Ordinal) &&
            fileName.EndsWith(SetupSuffix, StringComparison.Ordinal) &&
            UpdateUrgencyPolicy.TryParseVersion(fileName[SetupPrefix.Length..^SetupSuffix.Length], out version) &&
            string.Equals(SetupFileName(version), fileName, StringComparison.Ordinal);
    }

    private static bool FitsAWindowsFileVersion(UpdateVersion version) =>
        version is
        {
            Major: <= MaximumVersionPart,
            Minor: <= MaximumVersionPart,
            Patch: <= MaximumVersionPart,
            Revision: <= MaximumVersionPart,
        };

    private static string? ReadText(JsonElement root, string name) =>
        root.TryGetProperty(name, out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
}
