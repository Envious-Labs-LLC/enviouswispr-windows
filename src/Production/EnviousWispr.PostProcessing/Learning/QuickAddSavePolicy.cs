using EnviousWispr.Core.Learning;

namespace EnviousWispr.PostProcessing.Learning;

public sealed record QuickAddSaveDecision(
    QuickAddSaveKind EffectiveKind,
    QuickAddSaveKind DisplayedKind,
    bool SelfLearningEnabled,
    bool HardSwapEnabled,
    bool CheckerWouldAsk,
    string Hint,
    string? RestrictionNotice);

/// <summary>
/// Resolves Quick Add SaveKind availability, smart default, and explanatory copy
/// mirroring macOS <c>QuickAddPanelModel</c> (#5075, #5100).
/// </summary>
public static class QuickAddSavePolicy
{
    public const string SelfLearningLabel = "Self-Learning";
    public const string HardSwapLabel = "Hard swap";

    public const string SelfLearningHint =
        "Checked against the sentence first, so it only changes when you meant your word.";

    public const string HardSwapHint =
        "Replaces what you said every time without asking first.";

    public const string DictionaryOffNotice =
        "Enable Dictionary is off, so words are saved as Hard swaps for when you turn it back on.";

    public const string FixLearnedWordsOffNotice =
        "Fix words it learned is off in Settings.";

    public const string BlockedPairNotice =
        "This pair is in Blocked words, so Self-Learning is turned off for it.";

    public const string ExactMatchNotice =
        "Enter a mishearing different from the written word to use Self-Learning, or save as a Hard swap.";

    public static QuickAddSaveDecision Evaluate(
        string? spokenForm,
        string? replacement,
        bool dictionaryEnabled,
        bool fixLearnedWordsEnabled,
        bool isPairBlocked = false,
        bool createdFromEdits = false,
        QuickAddSaveKind? preferredKind = null)
    {
        if (createdFromEdits)
        {
            return new QuickAddSaveDecision(
                EffectiveKind: QuickAddSaveKind.SelfLearning,
                DisplayedKind: QuickAddSaveKind.SelfLearning,
                SelfLearningEnabled: true,
                HardSwapEnabled: false,
                CheckerWouldAsk: true,
                Hint: SelfLearningHint,
                RestrictionNotice: null);
        }

        var cleanSpoken = spokenForm?.Trim() ?? string.Empty;
        var cleanReplacement = replacement?.Trim() ?? string.Empty;
        var checkerWouldAsk = cleanSpoken.Length > 0 &&
            cleanReplacement.Length > 0 &&
            LearnedWordCandidates.CheckerWouldAsk(cleanReplacement, cleanSpoken);

        var selfLearningEnabled = dictionaryEnabled &&
            fixLearnedWordsEnabled &&
            !isPairBlocked &&
            checkerWouldAsk;

        var defaultKind = selfLearningEnabled
            ? QuickAddSaveKind.SelfLearning
            : QuickAddSaveKind.HardSwap;

        var effectiveKind = preferredKind switch
        {
            QuickAddSaveKind.SelfLearning => selfLearningEnabled
                ? QuickAddSaveKind.SelfLearning
                : QuickAddSaveKind.HardSwap,
            QuickAddSaveKind.HardSwap => QuickAddSaveKind.HardSwap,
            _ => defaultKind,
        };

        string? notice = null;
        if (!dictionaryEnabled)
        {
            notice = DictionaryOffNotice;
        }
        else if (!fixLearnedWordsEnabled)
        {
            notice = FixLearnedWordsOffNotice;
        }
        else if (isPairBlocked)
        {
            notice = BlockedPairNotice;
        }
        else if (cleanSpoken.Length > 0 && cleanReplacement.Length > 0 && !checkerWouldAsk)
        {
            notice = ExactMatchNotice;
        }

        var hint = effectiveKind == QuickAddSaveKind.SelfLearning
            ? SelfLearningHint
            : HardSwapHint;

        return new QuickAddSaveDecision(
            EffectiveKind: effectiveKind,
            DisplayedKind: effectiveKind,
            SelfLearningEnabled: selfLearningEnabled,
            HardSwapEnabled: true,
            CheckerWouldAsk: checkerWouldAsk,
            Hint: hint,
            RestrictionNotice: notice);
    }
}
