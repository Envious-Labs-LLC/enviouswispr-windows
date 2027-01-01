using System.Globalization;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Core.Distribution;

/// <summary>How strongly an available update should be surfaced in the window.</summary>
public enum UpdateUrgency
{
    None = 0,
    Normal = 1,
    RecommendedWhenTwoPlusBehind = 2,
}

/// <summary>Parsed 3-part SemVer or 4-part Windows Store package version.</summary>
public readonly record struct UpdateVersion(
    int Major,
    int Minor,
    int Patch,
    int Revision,
    string? PreRelease = null) : IComparable<UpdateVersion>
{
    /// <summary>Whether this version carries a SemVer prerelease suffix.</summary>
    public bool IsPreRelease => !string.IsNullOrEmpty(PreRelease);

    /// <summary>Formats a concise human-readable version string (omitting a zero 4th revision segment).</summary>
    public string ToDisplayString()
    {
        var baseText = Revision > 0
            ? $"{Major.ToString(CultureInfo.InvariantCulture)}.{Minor.ToString(CultureInfo.InvariantCulture)}.{Patch.ToString(CultureInfo.InvariantCulture)}.{Revision.ToString(CultureInfo.InvariantCulture)}"
            : $"{Major.ToString(CultureInfo.InvariantCulture)}.{Minor.ToString(CultureInfo.InvariantCulture)}.{Patch.ToString(CultureInfo.InvariantCulture)}";
        return IsPreRelease ? $"{baseText}-{PreRelease}" : baseText;
    }

    /// <summary>Formats the canonical 4-part Windows package version string.</summary>
    public string ToFourPartString() =>
        $"{Major.ToString(CultureInfo.InvariantCulture)}.{Minor.ToString(CultureInfo.InvariantCulture)}.{Patch.ToString(CultureInfo.InvariantCulture)}.{Revision.ToString(CultureInfo.InvariantCulture)}";

    public int CompareTo(UpdateVersion other)
    {
        var major = Major.CompareTo(other.Major);
        if (major != 0)
        {
            return major;
        }

        var minor = Minor.CompareTo(other.Minor);
        if (minor != 0)
        {
            return minor;
        }

        var patch = Patch.CompareTo(other.Patch);
        if (patch != 0)
        {
            return patch;
        }

        var revision = Revision.CompareTo(other.Revision);
        if (revision != 0)
        {
            return revision;
        }

        return ComparePreRelease(PreRelease, other.PreRelease);
    }

    public static bool operator <(UpdateVersion left, UpdateVersion right) => left.CompareTo(right) < 0;

    public static bool operator <=(UpdateVersion left, UpdateVersion right) => left.CompareTo(right) <= 0;

    public static bool operator >(UpdateVersion left, UpdateVersion right) => left.CompareTo(right) > 0;

    public static bool operator >=(UpdateVersion left, UpdateVersion right) => left.CompareTo(right) >= 0;

    internal int CompareCoreTo(UpdateVersion other)
    {
        var major = Major.CompareTo(other.Major);
        if (major != 0)
        {
            return major;
        }

        var minor = Minor.CompareTo(other.Minor);
        if (minor != 0)
        {
            return minor;
        }

        var patch = Patch.CompareTo(other.Patch);
        if (patch != 0)
        {
            return patch;
        }

        return Revision.CompareTo(other.Revision);
    }

    private static int ComparePreRelease(string? left, string? right)
    {
        var leftEmpty = string.IsNullOrEmpty(left);
        var rightEmpty = string.IsNullOrEmpty(right);
        if (leftEmpty && rightEmpty)
        {
            return 0;
        }

        if (leftEmpty)
        {
            return 1;
        }

        if (rightEmpty)
        {
            return -1;
        }

        var leftParts = left!.Split('.');
        var rightParts = right!.Split('.');
        var shared = Math.Min(leftParts.Length, rightParts.Length);
        for (var i = 0; i < shared; i++)
        {
            var cmp = ComparePreReleasePart(leftParts[i], rightParts[i]);
            if (cmp != 0)
            {
                return cmp;
            }
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    private static int ComparePreReleasePart(string left, string right)
    {
        long leftValue = 0;
        var leftNumeric = IsAsciiDigits(left) && long.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out leftValue);
        long rightValue = 0;
        var rightNumeric = IsAsciiDigits(right) && long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out rightValue);

        if (leftNumeric && rightNumeric)
        {
            return leftValue.CompareTo(rightValue);
        }

        if (leftNumeric != rightNumeric)
        {
            return leftNumeric ? -1 : 1;
        }

        return string.CompareOrdinal(left, right);
    }

    internal static bool IsAsciiDigits(string text)
    {
        if (text.Length == 0)
        {
            return false;
        }

        foreach (var ch in text)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Result of evaluating whether to display the calm in-window update banner.</summary>
public sealed record UpdatePromptAssessment(
    bool ShouldShowBanner,
    UpdateUrgency Urgency,
    int VersionsBehind,
    string? TargetVersion,
    string? DisplayVersion,
    string Title,
    string Message,
    string PrimaryActionLabel,
    string DismissActionLabel);

/// <summary>Pure version-comparison, 2+ versions behind urgency, and session-snooze rules for updates, and what a Store copy says about them.</summary>
/// <remarks>What a copy installed from our website says instead is in UpdateSourcePresentation, which falls back to this where the words are the same.</remarks>
public static class UpdateUrgencyPolicy
{
    public const int RecommendedBehindThreshold = 2;
    public const string UatBehindEnvironmentVariable = "ENVIOUSWISPR_UAT_UPDATE_BEHIND";
    public static string UpdateNowActionLabel => Loc.T("Update now");
    public static string LaterActionLabel => Loc.T("Later");
    private const string PendingKey = "(pending)";
    private const string DefaultFallbackVersion = "1.1.0.0";
    private const int MaxUatBehindCount = 99;

    public static bool TryParseVersion(string? raw, out UpdateVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
        {
            trimmed = trimmed[1..];
        }

        var plusIndex = trimmed.IndexOf('+', StringComparison.Ordinal);
        if (plusIndex >= 0)
        {
            trimmed = trimmed[..plusIndex];
        }

        string? preRelease = null;
        var dashIndex = trimmed.IndexOf('-', StringComparison.Ordinal);
        if (dashIndex >= 0)
        {
            preRelease = trimmed[(dashIndex + 1)..];
            trimmed = trimmed[..dashIndex];
            if (!IsValidPreRelease(preRelease))
            {
                return false;
            }
        }

        var segments = trimmed.Split('.');
        if (segments.Length is < 2 or > 4)
        {
            return false;
        }

        Span<int> numbers = stackalloc int[4];
        for (var i = 0; i < segments.Length; i++)
        {
            if (!UpdateVersion.IsAsciiDigits(segments[i]) ||
                !int.TryParse(segments[i], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ||
                parsed < 0)
            {
                return false;
            }

            numbers[i] = parsed;
        }

        version = new UpdateVersion(numbers[0], numbers[1], numbers[2], numbers[3], preRelease);
        return true;
    }

    public static bool TryCompareVersions(string? left, string? right, out int comparison)
    {
        if (!TryParseVersion(left, out var parsedLeft) || !TryParseVersion(right, out var parsedRight))
        {
            comparison = 0;
            return false;
        }

        comparison = parsedLeft.CompareTo(parsedRight);
        return true;
    }

    public static string? FormatDisplayVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        return TryParseVersion(version, out var parsed)
            ? parsed.ToDisplayString()
            : version.Trim();
    }

    public static int EstimateVersionsBehind(
        string? currentVersion,
        string? targetVersion,
        IReadOnlyCollection<string>? knownVersions = null)
    {
        if (!TryParseVersion(currentVersion, out var current) ||
            !TryParseVersion(targetVersion, out var target) ||
            target.CompareTo(current) <= 0)
        {
            return 0;
        }

        if (knownVersions is { Count: > 0 })
        {
            var eligible = new HashSet<UpdateVersion>();
            foreach (var candidate in knownVersions)
            {
                if (!TryParseVersion(candidate, out var parsed))
                {
                    continue;
                }

                if (parsed.CompareTo(current) > 0 && parsed.CompareTo(target) <= 0)
                {
                    eligible.Add(parsed);
                }
            }

            eligible.Add(target);
            return eligible.Count;
        }

        var preReleaseStep = current.IsPreRelease && !target.IsPreRelease && target.CompareCoreTo(current) > 0 ? 1 : 0;

        if (target.Major > current.Major)
        {
            return checked(
                (target.Major - current.Major) +
                (target.Minor > 0 ? 1 : 0) +
                (target.Patch > 0 ? 1 : 0) +
                (target.Revision > 0 ? 1 : 0) +
                preReleaseStep);
        }

        if (target.Minor > current.Minor)
        {
            return checked(
                (target.Minor - current.Minor) +
                (target.Patch > 0 ? 1 : 0) +
                (target.Revision > 0 ? 1 : 0) +
                preReleaseStep);
        }

        if (target.Patch > current.Patch)
        {
            return checked(
                (target.Patch - current.Patch) +
                (target.Revision > 0 ? 1 : 0) +
                preReleaseStep);
        }

        if (target.Revision > current.Revision)
        {
            return checked((target.Revision - current.Revision) + preReleaseStep);
        }

        return 1;
    }

    public static string NormalizeDismissKey(string? version) =>
        string.IsNullOrWhiteSpace(version) ? PendingKey : version.Trim();

    public static bool IsDismissedForVersion(string? targetVersion, string? dismissedVersionKey)
    {
        if (string.IsNullOrWhiteSpace(dismissedVersionKey))
        {
            return false;
        }

        var normalizedKey = dismissedVersionKey.Trim();
        if (string.Equals(normalizedKey, PendingKey, StringComparison.Ordinal))
        {
            return string.IsNullOrWhiteSpace(targetVersion) ||
                string.Equals(targetVersion.Trim(), PendingKey, StringComparison.Ordinal);
        }

        if (string.IsNullOrWhiteSpace(targetVersion))
        {
            return true;
        }

        if (TryCompareVersions(targetVersion, normalizedKey, out var comparison))
        {
            return comparison <= 0;
        }

        return string.Equals(targetVersion.Trim(), normalizedKey, StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryReadUatBehindCount(string? rawValue, out int behindCount)
    {
        behindCount = 0;
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return false;
        }

        if (!int.TryParse(rawValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ||
            parsed < 1)
        {
            return false;
        }

        behindCount = Math.Min(parsed, MaxUatBehindCount);
        return true;
    }

    public static string SynthesizeUatTargetVersion(string? currentVersion, int behindCount)
    {
        var clamped = Math.Clamp(behindCount, 1, MaxUatBehindCount);
        var baseline = TryParseVersion(currentVersion, out var parsed)
            ? parsed
            : new UpdateVersion(0, 19, 0, 0);
        return new UpdateVersion(baseline.Major, checked(baseline.Minor + clamped), 0, 0).ToFourPartString();
    }

    public static bool TryCreateUatUpdateResult(
        string? currentVersion,
        string? rawUatBehindValue,
        out UpdateOperationResult result)
    {
        if (!TryReadUatBehindCount(rawUatBehindValue, out var behindCount))
        {
            result = new UpdateOperationResult(UpdateOperationStatus.NotPackaged);
            return false;
        }

        var targetVersion = SynthesizeUatTargetVersion(currentVersion ?? DefaultFallbackVersion, behindCount);
        result = new UpdateOperationResult(UpdateOperationStatus.UpdateAvailable, targetVersion);
        return true;
    }

    public static string? ResolveBusyMessage(UpdateOperationStatus status) => status switch
    {
        UpdateOperationStatus.BusyDictating =>
            Loc.T("The update was deferred while you were dictating. When you're ready, choose Update now."),
        UpdateOperationStatus.BusyTranscribingFile =>
            Loc.T("The update was deferred while a file was being transcribed. When you're ready, choose Update now."),
        UpdateOperationStatus.BusyRecordingMeeting =>
            Loc.T("The update was deferred while a meeting was being recorded. When you're ready, choose Update now."),
        _ => null,
    };

    public static UpdatePromptAssessment Evaluate(
        bool updateOffered,
        string? currentVersion,
        string? targetVersion,
        string? dismissedVersionKey,
        UpdateOperationStatus latestStatus,
        bool installInProgress,
        int? uatBehindOverride = null,
        IReadOnlyCollection<string>? knownVersions = null)
    {
        if (!updateOffered ||
            installInProgress ||
            latestStatus is UpdateOperationStatus.NoUpdate
                or UpdateOperationStatus.NotPackaged
                or UpdateOperationStatus.Installing
                or UpdateOperationStatus.Cancelled
                or UpdateOperationStatus.Failed
                or UpdateOperationStatus.DownloadFailed
                or UpdateOperationStatus.Unverified
                or UpdateOperationStatus.NotInstalled)
        {
            return HiddenAssessment(targetVersion);
        }

        var (urgency, effectiveBehind, displayVersion) = ResolveUrgencyGap(
            currentVersion,
            targetVersion,
            latestStatus,
            uatBehindOverride,
            knownVersions);

        if (urgency == UpdateUrgency.None)
        {
            return HiddenAssessment(targetVersion);
        }

        if (IsDismissedForVersion(targetVersion, dismissedVersionKey))
        {
            return new UpdatePromptAssessment(
                ShouldShowBanner: false,
                Urgency: urgency,
                VersionsBehind: effectiveBehind,
                TargetVersion: targetVersion,
                DisplayVersion: displayVersion,
                Title: TitleFor(urgency),
                Message: string.Empty,
                PrimaryActionLabel: UpdateNowActionLabel,
                DismissActionLabel: LaterActionLabel);
        }

        return new UpdatePromptAssessment(
            ShouldShowBanner: true,
            Urgency: urgency,
            VersionsBehind: effectiveBehind,
            TargetVersion: targetVersion,
            DisplayVersion: displayVersion,
            Title: TitleFor(urgency),
            Message: BuildReadyMessage(urgency, effectiveBehind, displayVersion),
            PrimaryActionLabel: UpdateNowActionLabel,
            DismissActionLabel: LaterActionLabel);
    }

    public static string BuildSettingsUpdateStatusText(
        UpdateOperationResult result,
        string? currentVersion,
        int? uatBehindOverride = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.Status == UpdateOperationStatus.UpdateAvailable)
        {
            var (urgency, behind, displayVersion) = ResolveUrgencyGap(
                currentVersion,
                result.Version,
                result.Status,
                uatBehindOverride,
                knownVersions: null);
            if (urgency == UpdateUrgency.RecommendedWhenTwoPlusBehind)
            {
                return displayVersion is not null
                    ? Loc.Format("Update recommended: you are {0} versions behind. Version {1} is ready; choose Install update when you are not dictating.", behind, displayVersion)
                    : Loc.Format("Update recommended: you are {0} versions behind. Choose Install update when you are not dictating.", behind);
            }

            return displayVersion is not null
                ? Loc.Format("Version {0} is available. Choose Install update when you are not dictating.", displayVersion)
                : Loc.T("A newer version is available. Choose Install update when you are not dictating.");
        }

        return result.Status switch
        {
            UpdateOperationStatus.BusyDictating =>
                Loc.T("Finish or cancel your dictation, then choose Install update."),
            UpdateOperationStatus.BusyTranscribingFile =>
                Loc.T("A file is being transcribed. Let it finish or stop it, then choose Install update."),
            UpdateOperationStatus.BusyRecordingMeeting =>
                Loc.T("A meeting is being recorded. Stop or finish it, then choose Install update."),
            UpdateOperationStatus.NoUpdate =>
                Loc.Format("You have the latest version, {0}.", result.Version),
            UpdateOperationStatus.Installing =>
                Loc.T("The Microsoft Store installed the update. EnviousWispr closes now; open it again from the Start menu."),
            UpdateOperationStatus.Cancelled =>
                Loc.T("The update was not installed. Check for updates again when you are ready."),
            _ => Loc.T("The Microsoft Store could not finish that. Your current version is unchanged. Try again later."),
        };
    }

    private static (UpdateUrgency Urgency, int VersionsBehind, string? DisplayVersion) ResolveUrgencyGap(
        string? currentVersion,
        string? targetVersion,
        UpdateOperationStatus status,
        int? uatBehindOverride,
        IReadOnlyCollection<string>? knownVersions)
    {
        var displayVersion = FormatDisplayVersion(targetVersion);
        var behindCount = uatBehindOverride is { } forced && forced >= 1
            ? forced
            : EstimateVersionsBehind(currentVersion, targetVersion, knownVersions);

        if (behindCount == 0 && status is UpdateOperationStatus.UpdateAvailable
                or UpdateOperationStatus.BusyDictating
                or UpdateOperationStatus.BusyTranscribingFile
                or UpdateOperationStatus.BusyRecordingMeeting)
        {
            behindCount = string.IsNullOrWhiteSpace(targetVersion) ? 1 : 0;
        }

        if (behindCount <= 0 &&
            TryCompareVersions(currentVersion, targetVersion, out var cmp) &&
            cmp >= 0)
        {
            return (UpdateUrgency.None, 0, displayVersion);
        }

        var effectiveBehind = Math.Max(1, behindCount);
        var urgency = effectiveBehind >= RecommendedBehindThreshold
            ? UpdateUrgency.RecommendedWhenTwoPlusBehind
            : UpdateUrgency.Normal;
        return (urgency, effectiveBehind, displayVersion);
    }

    public static (string Title, string Message, bool IsWarning)? ResolveBannerOutcomeNotice(
        UpdateOperationStatus status,
        bool isStoreInstalled) => status switch
    {
        UpdateOperationStatus.NotPackaged => (
            Loc.T("Store install unavailable"),
            Loc.T("This copy was not installed from the Microsoft Store, so automatic Store updates are unavailable here."),
            false),
        UpdateOperationStatus.Failed => (
            Loc.T("Update not started"),
            isStoreInstalled
                ? Loc.T("The Microsoft Store could not finish the update. Your current version is unchanged. Try again later.")
                : Loc.T("This copy was not installed from the Microsoft Store, so automatic Store updates are unavailable here."),
            isStoreInstalled),
        UpdateOperationStatus.Cancelled => (
            Loc.T("Update paused"),
            Loc.T("The update was not installed. Check for updates again in App Settings when you are ready."),
            false),
        _ => null,
    };

    private static string TitleFor(UpdateUrgency urgency) => urgency switch
    {
        UpdateUrgency.RecommendedWhenTwoPlusBehind => Loc.T("Update recommended"),
        UpdateUrgency.Normal => Loc.T("Update available"),
        _ => string.Empty,
    };

    private static string BuildReadyMessage(UpdateUrgency urgency, int versionsBehind, string? displayVersion)
    {
        if (urgency == UpdateUrgency.RecommendedWhenTwoPlusBehind)
        {
            return displayVersion is not null
                ? Loc.Format("You are {0} versions behind. Version {1} is ready to install when you are not dictating.", versionsBehind, displayVersion)
                : Loc.Format("You are {0} versions behind. A newer version is ready to install when you are not dictating.", versionsBehind);
        }

        return displayVersion is not null
            ? Loc.Format("Version {0} is ready to install when you are not dictating.", displayVersion)
            : Loc.T("A newer version of EnviousWispr is ready to install when you are not dictating.");
    }

    private static UpdatePromptAssessment HiddenAssessment(string? targetVersion) =>
        new(
            ShouldShowBanner: false,
            Urgency: UpdateUrgency.None,
            VersionsBehind: 0,
            TargetVersion: targetVersion,
            DisplayVersion: FormatDisplayVersion(targetVersion),
            Title: string.Empty,
            Message: string.Empty,
            PrimaryActionLabel: UpdateNowActionLabel,
            DismissActionLabel: LaterActionLabel);

    private static bool IsValidPreRelease(string preRelease)
    {
        if (string.IsNullOrEmpty(preRelease))
        {
            return false;
        }

        var parts = preRelease.Split('.');
        foreach (var part in parts)
        {
            if (part.Length == 0)
            {
                return false;
            }

            foreach (var ch in part)
            {
                var isAsciiAlphaNumOrHyphen =
                    (ch is >= '0' and <= '9') ||
                    (ch is >= 'a' and <= 'z') ||
                    (ch is >= 'A' and <= 'Z') ||
                    ch == '-';
                if (!isAsciiAlphaNumOrHyphen)
                {
                    return false;
                }
            }
        }

        return true;
    }
}
