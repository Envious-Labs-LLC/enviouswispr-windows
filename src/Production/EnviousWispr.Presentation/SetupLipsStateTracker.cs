using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>
/// Tracks calm Setup lips baselines and one-shot animation takes (#5457):
/// Setup pages rest calmly on the soft breathing/idle rail (<see cref="RainbowLipsMood.Idle"/>),
/// firing a one-shot animation only on real moments (a non-baseline language match change,
/// an explicit speech or AI polish model pick, or earning Practice "It worked"), while Practice
/// Listening follows live voice (<see cref="RainbowLipsMood.Equalizer"/>).
/// </summary>
public sealed class SetupLipsStateTracker
{
    private string _spokenLanguageBaseline = LanguageCatalog.AutomaticCode;
    private FinalAsrEngine _speechEngine = FinalAsrEngine.Parakeet;
    private string? _speechModelId;
    private string _polishSignature = string.Empty;
    private bool _workedTriggeredForAttempt;

    /// <summary>Monotonic one-shot take counter; incremented only when a real celebration/ripple moment occurs.</summary>
    public long Take { get; private set; }

    /// <summary>The mood to play for the most recent <see cref="Take"/>.</summary>
    public RainbowLipsMood BurstMood { get; private set; } = RainbowLipsMood.Happy;

    /// <summary>Duration of the one-shot burst for <see cref="Take"/>.</summary>
    public double BurstDurationSeconds { get; private set; } = RainbowLipsMotion.BurstDurationSeconds;

    /// <summary>
    /// Resolves the resting mood for any Setup page: live voice during Practice Listening,
    /// otherwise calm <see cref="RainbowLipsMood.Idle"/> across every page and state.
    /// </summary>
    public static RainbowLipsMood ResolveMood(OnboardingStep step, OnboardingPracticeState practiceState) =>
        step == OnboardingStep.Practice && practiceState == OnboardingPracticeState.Listening
            ? RainbowLipsMood.Equalizer
            : RainbowLipsMood.Idle;

    /// <summary>Synchronizes initial baselines when onboarding starts or loads without arming any burst.</summary>
    public void SyncBaselines(
        string? languageCode,
        FinalAsrEngine speechEngine,
        string? speechModelId,
        OnboardingPolishChoiceKind polishChoice,
        string? egOneModelId,
        string? cloudModelId,
        OnboardingPracticeState practiceState)
    {
        _spokenLanguageBaseline = LanguageCatalog.NormalizeOrDefault(languageCode);
        _speechEngine = speechEngine;
        _speechModelId = speechModelId;
        _polishSignature = BuildPolishSignature(polishChoice, egOneModelId, cloudModelId);
        _workedTriggeredForAttempt = practiceState == OnboardingPracticeState.Worked;
    }

    /// <summary>
    /// Updates baselines calmly when arriving on a Setup screen so page transitions themselves never burst.
    /// </summary>
    public void SyncScreenArrival(
        OnboardingStep step,
        string? languageCode,
        FinalAsrEngine speechEngine,
        string? speechModelId,
        OnboardingPolishChoiceKind polishChoice,
        string? egOneModelId,
        string? cloudModelId,
        OnboardingPracticeState practiceState)
    {
        switch (step)
        {
            case OnboardingStep.Language:
                _spokenLanguageBaseline = LanguageCatalog.NormalizeOrDefault(languageCode);
                break;
            case OnboardingStep.SpeechPick or OnboardingStep.SpeechCompare:
                _speechEngine = speechEngine;
                _speechModelId = speechModelId;
                break;
            case OnboardingStep.PolishIntro or OnboardingStep.PolishPick or OnboardingStep.PolishSeeAll:
                _polishSignature = BuildPolishSignature(polishChoice, egOneModelId, cloudModelId);
                break;
            case OnboardingStep.Practice:
                _workedTriggeredForAttempt = practiceState == OnboardingPracticeState.Worked;
                break;
        }
    }

    /// <summary>
    /// Arms a one-shot greeting animation only when the matched language differs from the active baseline.
    /// </summary>
    public bool ObserveLanguageMatched(string? languageCode)
    {
        var normalized = LanguageCatalog.NormalizeOrDefault(languageCode);
        if (string.Equals(_spokenLanguageBaseline, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        _spokenLanguageBaseline = normalized;
        ArmBurst(RainbowLipsMood.Speaking, RainbowLipsMotion.GreetingBurstDurationSeconds);
        return true;
    }

    /// <summary>
    /// Arms a one-shot ripple only when the user explicitly selects a different speech model.
    /// </summary>
    public bool ObserveSpeechSelected(FinalAsrEngine speechEngine, string? speechModelId)
    {
        if (_speechEngine == speechEngine &&
            string.Equals(_speechModelId, speechModelId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        _speechEngine = speechEngine;
        _speechModelId = speechModelId;
        ArmBurst(RainbowLipsMood.Happy, RainbowLipsMotion.BurstDurationSeconds);
        return true;
    }

    /// <summary>
    /// Arms a one-shot ripple only when the user explicitly selects a different AI polish choice or model.
    /// </summary>
    public bool ObservePolishSelected(
        OnboardingPolishChoiceKind polishChoice,
        string? egOneModelId,
        string? cloudModelId)
    {
        var signature = BuildPolishSignature(polishChoice, egOneModelId, cloudModelId);
        if (string.Equals(_polishSignature, signature, StringComparison.Ordinal))
        {
            return false;
        }

        _polishSignature = signature;
        ArmBurst(RainbowLipsMood.Happy, RainbowLipsMotion.BurstDurationSeconds);
        return true;
    }

    /// <summary>
    /// Arms a one-shot celebratory grin the first time a Practice attempt reaches <see cref="OnboardingPracticeState.Worked"/>.
    /// </summary>
    public bool ObservePracticeState(OnboardingPracticeState practiceState)
    {
        if (practiceState != OnboardingPracticeState.Worked)
        {
            _workedTriggeredForAttempt = false;
            return false;
        }

        if (_workedTriggeredForAttempt)
        {
            return false;
        }

        _workedTriggeredForAttempt = true;
        ArmBurst(RainbowLipsMood.Triumph, RainbowLipsMotion.GrinBurstDurationSeconds);
        return true;
    }

    private void ArmBurst(RainbowLipsMood mood, double durationSeconds)
    {
        Take++;
        BurstMood = mood;
        BurstDurationSeconds = durationSeconds;
    }

    private static string BuildPolishSignature(
        OnboardingPolishChoiceKind polishChoice,
        string? egOneModelId,
        string? cloudModelId) =>
        $"{(int)polishChoice}|{egOneModelId ?? string.Empty}|{cloudModelId ?? string.Empty}";
}
