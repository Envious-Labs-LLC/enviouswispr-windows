namespace EnviousWispr.Presentation;

/// <summary>Resolved backdrop mode for the Sunlit Light Theme layer.</summary>
public enum SunlitBackdropMode
{
    /// <summary>Dark theme or high contrast is active; Sunlit stays collapsed so base surfaces remain untouched.</summary>
    Hidden = 0,

    /// <summary>Light theme is active with Reduce Transparency forced; render plain solid light surfaces.</summary>
    PlainLight = 1,

    /// <summary>Light theme is active with transparency and standard contrast; render the soft Sunlit wash.</summary>
    Sunlit = 2,
}

/// <summary>Deterministic visual directives derived from effective theme and accessibility flags.</summary>
public readonly record struct SunlitBackdropPlan(
    SunlitBackdropMode Mode,
    bool ShowSunlitBackdropLayer,
    bool UseTransparentHistoryPageBackground,
    bool SuppressOnboardingQuietSunlit)
{
    /// <summary>Gets whether the Sunlit gradient wash is actively displayed.</summary>
    public bool IsSunlitActive => Mode == SunlitBackdropMode.Sunlit;
}

/// <summary>Pure policy resolving when the Sunlit Light Theme backdrop and quiet onboarding wash appear.</summary>
public static class SunlitThemePresentation
{
    /// <summary>Optional UAT/runtime flag forcing plain Light fallback without altering Windows settings.</summary>
    public const string ReduceTransparencyEnvVar = "ENVIOUSWISPR_REDUCE_TRANSPARENCY";

    /// <summary>Optional UAT/runtime flag forcing high-contrast suppression check without altering Windows settings.</summary>
    public const string HighContrastEnvVar = "ENVIOUSWISPR_HIGH_CONTRAST";

    /// <summary>Computes the active Sunlit backdrop plan for the window's effective theme and system flags.</summary>
    public static SunlitBackdropPlan Resolve(
        bool isLightTheme,
        bool advancedEffectsEnabled,
        bool highContrastEnabled,
        bool forceReduceTransparency = false)
    {
        if (!isLightTheme || highContrastEnabled)
        {
            return new SunlitBackdropPlan(
                SunlitBackdropMode.Hidden,
                ShowSunlitBackdropLayer: false,
                UseTransparentHistoryPageBackground: false,
                SuppressOnboardingQuietSunlit: true);
        }

        if (!advancedEffectsEnabled || forceReduceTransparency)
        {
            return new SunlitBackdropPlan(
                SunlitBackdropMode.PlainLight,
                ShowSunlitBackdropLayer: false,
                UseTransparentHistoryPageBackground: false,
                SuppressOnboardingQuietSunlit: true);
        }

        return new SunlitBackdropPlan(
            SunlitBackdropMode.Sunlit,
            ShowSunlitBackdropLayer: true,
            UseTransparentHistoryPageBackground: true,
            SuppressOnboardingQuietSunlit: false);
    }

    /// <summary>Parses a boolean override flag from environment configuration.</summary>
    public static bool ParseFlagEnvironmentVariable(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "on" => true,
            _ => false,
        };
    }
}
