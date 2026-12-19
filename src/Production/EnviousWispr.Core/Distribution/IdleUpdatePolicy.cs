namespace EnviousWispr.Core.Distribution;

/// <summary>Pure eligibility rules for automatic idle Microsoft Store update installation.</summary>
public static class IdleUpdatePolicy
{
    private const string UnknownVersionKey = "(pending)";

    public static string NormalizeVersionKey(string? version) =>
        string.IsNullOrWhiteSpace(version) ? UnknownVersionKey : version.Trim();

    public static bool IsVersionSuppressed(string? availableVersion, string? suppressedVersionKey) =>
        !string.IsNullOrEmpty(suppressedVersionKey) &&
        string.Equals(NormalizeVersionKey(availableVersion), suppressedVersionKey, StringComparison.OrdinalIgnoreCase);

    public static bool TryBuildShellAppsFolderTarget(
        string? packageFamilyName,
        string applicationId,
        out string target)
    {
        if (string.IsNullOrWhiteSpace(packageFamilyName) || string.IsNullOrWhiteSpace(applicationId))
        {
            target = string.Empty;
            return false;
        }

        target = $@"shell:AppsFolder\{packageFamilyName.Trim()}!{applicationId.Trim()}";
        return true;
    }

    public static bool ShouldAutoApply(
        bool isStoreInstalled,
        bool autoInstallEnabled,
        bool updateAvailable,
        string? availableVersion,
        string? suppressedVersionKey,
        bool isExitRequested,
        bool isDisposed,
        bool hasInFlightInstall,
        bool isMeetingRecording,
        bool isSilentInstallSupported = true)
    {
        if (!isStoreInstalled ||
            !autoInstallEnabled ||
            !updateAvailable ||
            isExitRequested ||
            isDisposed ||
            hasInFlightInstall ||
            isMeetingRecording ||
            !isSilentInstallSupported)
        {
            return false;
        }

        return !IsVersionSuppressed(availableVersion, suppressedVersionKey);
    }
}
