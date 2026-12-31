using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>Setup's "Compare speech models" cards.</summary>
public sealed partial class MainWindow
{
    private void DrawOnboardingSpeechCompare()
    {
        var rec = _onboardingRecommendation ?? ComputeOnboardingRecommendation(_onboarding.Choices.LanguageCode);
        _onboardingRecommendation = rec;
        var selectedEngine = _onboarding.Choices.SpeechEngine;
        var parakeetAllowed = rec.Speech.IsParakeetAvailable;

        _onboardingIsUpdatingCards = true;
        try
        {
            OnboardingParakeetCompareCard.IsEnabled = parakeetAllowed;
            OnboardingWhisperCompareCard.IsEnabled = true;
            OnboardingParakeetCompareCard.IsChecked = selectedEngine == FinalAsrEngine.Parakeet && parakeetAllowed;
            OnboardingWhisperCompareCard.IsChecked = selectedEngine == FinalAsrEngine.Whisper ||
                (selectedEngine == FinalAsrEngine.Parakeet && !parakeetAllowed);
        }
        finally
        {
            _onboardingIsUpdatingCards = false;
        }

        OnboardingParakeetCompareRecommendedBadge.Visibility = rec.Speech.PrimaryEngine == FinalAsrEngine.Parakeet
            ? Visibility.Visible
            : Visibility.Collapsed;
        OnboardingWhisperCompareRecommendedBadge.Visibility = rec.Speech.PrimaryEngine == FinalAsrEngine.Whisper
            ? Visibility.Visible
            : Visibility.Collapsed;

        OnboardingParakeetCompareTimeText.Text = rec.Speech.ParakeetHeroTimeText;
        OnboardingWhisperCompareTimeText.Text = rec.Speech.WhisperHeroTimeText;

        var hasParakeetAdvisory = !parakeetAllowed || !string.IsNullOrWhiteSpace(rec.Speech.ParakeetUnavailableReason);
        var parakeetStatusText = hasParakeetAdvisory
            ? (rec.Speech.ParakeetUnavailableReason ?? Loc.Format("Doesn't support {0}", rec.EffectiveLanguageEntry is { } asked ? LanguageScreenNames.InSentence(asked.Code, asked.DisplayName) : Loc.T("this language")))
            : ModelStateFor(FinalAsrEngine.Parakeet).IsInstalled
                ? Loc.T("Installed \u00B7 25 languages")
                : Loc.T("25 European languages");
        OnboardingParakeetCompareStatusBadgeText.Text = parakeetStatusText;
        ApplyOnboardingStyle(
            OnboardingParakeetCompareStatusBadge,
            hasParakeetAdvisory ? "BrandWarningChipStyle" : ModelStateFor(FinalAsrEngine.Parakeet).IsInstalled ? "BrandSuccessChipStyle" : "BrandNeutralChipStyle");
        ApplyOnboardingStyle(
            OnboardingParakeetCompareStatusBadgeText,
            hasParakeetAdvisory ? "BrandWarningChipTextStyle" : ModelStateFor(FinalAsrEngine.Parakeet).IsInstalled ? "BrandSuccessChipTextStyle" : "BrandNeutralChipTextStyle");

        var parakeetSize = FormatSpeechBundleSize(FinalAsrEngine.Parakeet, ModelStateFor(FinalAsrEngine.Parakeet).BundleSizeText);
        OnboardingParakeetCompareSizeText.Text = ModelStateFor(FinalAsrEngine.Parakeet).IsInstalled
            ? Loc.T("Ready on this PC")
            : Loc.Format("Download: {0}", parakeetSize);
        OnboardingParakeetCompareDetailText.Text = rec.Speech.ParakeetSpeedNote;

        OnboardingWhisperCompareStatusBadgeText.Text = ModelStateFor(FinalAsrEngine.Whisper).IsInstalled
            ? Loc.T("Installed \u00B7 99+ languages")
            : Loc.T("99+ languages");
        ApplyOnboardingStyle(
            OnboardingWhisperCompareStatusBadge,
            ModelStateFor(FinalAsrEngine.Whisper).IsInstalled ? "BrandSuccessChipStyle" : "BrandAccentChipStyle");
        ApplyOnboardingStyle(
            OnboardingWhisperCompareStatusBadgeText,
            ModelStateFor(FinalAsrEngine.Whisper).IsInstalled ? "BrandSuccessChipTextStyle" : "BrandAccentChipTextStyle");

        var whisperSize = FormatSpeechBundleSize(FinalAsrEngine.Whisper, ModelStateFor(FinalAsrEngine.Whisper).BundleSizeText);
        OnboardingWhisperCompareSizeText.Text = ModelStateFor(FinalAsrEngine.Whisper).IsInstalled
            ? Loc.T("Ready on this PC")
            : Loc.Format("Download: {0}", whisperSize);
        OnboardingWhisperCompareDetailText.Text = rec.Speech.WhisperSpeedNote;

        DrawOnboardingCohereCompare(
            FinalAsrEngine.CohereLarge,
            rec,
            OnboardingCohereLargeCompareCard,
            OnboardingCohereLargeCompareRecommendedBadge,
            OnboardingCohereLargeCompareStatusBadge,
            OnboardingCohereLargeCompareStatusBadgeText,
            OnboardingCohereLargeCompareSizeText);
        DrawOnboardingCohereCompare(
            FinalAsrEngine.CohereSmall,
            rec,
            OnboardingCohereSmallCompareCard,
            OnboardingCohereSmallCompareRecommendedBadge,
            OnboardingCohereSmallCompareStatusBadge,
            OnboardingCohereSmallCompareStatusBadgeText,
            OnboardingCohereSmallCompareSizeText);
    }

    private void DrawOnboardingCohereCompare(
        FinalAsrEngine engine,
        WindowsSetupRecommendation rec,
        RadioButton card,
        Border recommendedBadge,
        Border statusBadge,
        TextBlock statusText,
        TextBlock sizeText)
    {
        var language = rec.EffectiveLanguageEntry;
        var supported = language is null || LanguageCatalog.IsSupported(engine, language.LockCode);
        var state = ModelStateFor(engine);

        _onboardingIsUpdatingCards = true;
        try
        {
            card.IsEnabled = supported;
            card.IsChecked = _onboarding.Choices.SpeechEngine == engine;
        }
        finally
        {
            _onboardingIsUpdatingCards = false;
        }

        recommendedBadge.Visibility = rec.Speech.PrimaryEngine == engine ? Visibility.Visible : Visibility.Collapsed;
        statusText.Text = !supported
            ? Loc.Format("Doesn't support {0}", LanguageScreenNames.InSentence(language!.Code, language.DisplayName))
            : state.IsInstalled
                ? Loc.T("Installed \u00B7 14 languages")
                : Loc.T("14 languages");
        ApplyOnboardingStyle(
            statusBadge,
            !supported ? "BrandWarningChipStyle" : state.IsInstalled ? "BrandSuccessChipStyle" : "BrandNeutralChipStyle");
        ApplyOnboardingStyle(
            statusText,
            !supported ? "BrandWarningChipTextStyle" : state.IsInstalled ? "BrandSuccessChipTextStyle" : "BrandNeutralChipTextStyle");
        sizeText.Text = state.IsInstalled
            ? Loc.T("Ready on this PC")
            : Loc.Format("Download: {0}", FormatSpeechBundleSize(engine, state.BundleSizeText));
    }
}
