using EnviousWispr.Core.Audio;

namespace EnviousWispr.Presentation;

/// <summary>Unified presentation model for a single calm permission row in Settings and Onboarding.</summary>
public readonly record struct PermissionRowState(
    bool ShowAllowedBadge,
    bool ShowActionButton,
    string StatusText,
    string ActionLabel,
    string ActionAccessibleName,
    string AllowedAccessibleName);

/// <summary>Shared formatting rules aligning App Settings &gt; Permissions and Onboarding Permissions rows.</summary>
public static class PermissionRowPresentation
{
    public const string MicrophoneAllowedLabel = "Allowed";
    public const string MicrophoneActionLabel = "Open settings";
    public const string MicrophoneActionAccessibleName = "Open microphone privacy settings";
    public const string MicrophoneAllowedAccessibleName = "Microphone permission: Allowed";

    private const string SettingsAllowedFallback = "Needed to capture your voice for dictation.";
    private const string OnboardingAllowedFallback = "Needed to record your voice for dictation. EnviousWispr listens only while recording.";
    private const string BlockedFallback = "Microphone access is turned off for desktop apps in Windows Privacy Settings.";

    /// <summary>Computes the single-row permission state for Settings &gt; Permissions.</summary>
    public static PermissionRowState ForSettingsMicrophone(MicrophoneReadiness readiness, MicrophoneConsent consent)
    {
        ArgumentNullException.ThrowIfNull(readiness);
        var allowed = consent == MicrophoneConsent.Allowed;
        var detail = string.IsNullOrWhiteSpace(readiness.Sentence)
            ? (allowed ? SettingsAllowedFallback : BlockedFallback)
            : readiness.Sentence;

        return BuildRowState(allowed, detail);
    }

    /// <summary>Computes the single-row permission state for the Onboarding Permissions screen.</summary>
    public static PermissionRowState ForOnboardingMicrophone(MicrophoneReadiness? readiness, MicrophoneConsent consent)
    {
        var allowed = consent != MicrophoneConsent.Blocked;
        var detail = !string.IsNullOrWhiteSpace(readiness?.Sentence)
            ? readiness.Sentence
            : (allowed ? OnboardingAllowedFallback : BlockedFallback);

        return BuildRowState(allowed, detail);
    }

    private static PermissionRowState BuildRowState(bool allowed, string detail) =>
        new(
            ShowAllowedBadge: allowed,
            ShowActionButton: !allowed,
            StatusText: detail,
            ActionLabel: MicrophoneActionLabel,
            ActionAccessibleName: MicrophoneActionAccessibleName,
            AllowedAccessibleName: MicrophoneAllowedAccessibleName);
}
