using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Presentation;

/// <summary>Unified presentation model for a single calm permission row in Settings and Onboarding.</summary>
public readonly record struct PermissionRowState(
    bool ShowAllowedBadge,
    bool ShowActionButton,
    string StatusText,
    string ActionLabel);

/// <summary>Shared formatting rules aligning App Settings &gt; Permissions and Onboarding Permissions rows.</summary>
public static class PermissionRowPresentation
{
    public static string MicrophoneAllowedLabel => Loc.T("Allowed");
    public static string MicrophoneActionLabel => Loc.T("Open settings");

    private static string SettingsAllowedFallback => Loc.T("Needed to capture your voice for dictation.");
    private static string OnboardingAllowedFallback => Loc.T("Needed to record your voice for dictation. EnviousWispr listens only while recording.");
    private static string BlockedFallback => Loc.T("Microphone access is turned off for desktop apps in Windows Privacy Settings.");
    private static string UnknownFallback => Loc.T("Windows microphone access could not be verified.");

    /// <summary>Computes the single-row permission state for Settings &gt; Permissions.</summary>
    public static PermissionRowState ForSettingsMicrophone(MicrophoneReadiness readiness, MicrophoneConsent consent)
    {
        ArgumentNullException.ThrowIfNull(readiness);
        return BuildRowState(readiness, consent, SettingsAllowedFallback);
    }

    /// <summary>Computes the single-row permission state for the Onboarding Permissions screen.</summary>
    public static PermissionRowState ForOnboardingMicrophone(MicrophoneReadiness? readiness, MicrophoneConsent consent) =>
        BuildRowState(readiness, consent, OnboardingAllowedFallback);

    private static PermissionRowState BuildRowState(
        MicrophoneReadiness? readiness,
        MicrophoneConsent consent,
        string allowedFallback)
    {
        var allowed = consent == MicrophoneConsent.Allowed;
        var detail = !string.IsNullOrWhiteSpace(readiness?.Sentence)
            ? readiness.Sentence
            : consent switch
            {
                MicrophoneConsent.Allowed => allowedFallback,
                MicrophoneConsent.Blocked => BlockedFallback,
                _ => UnknownFallback,
            };

        return new PermissionRowState(
            ShowAllowedBadge: allowed,
            ShowActionButton: !allowed,
            StatusText: detail,
            ActionLabel: MicrophoneActionLabel);
    }
}
