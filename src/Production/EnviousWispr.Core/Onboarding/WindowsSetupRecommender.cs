using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Onboarding;

/// <summary>Content-free PC hardware and language inputs for setup recommendations.</summary>
public sealed record SetupHardwareSnapshot(
    double InstalledRamGb,
    GpuAccelerationKind GpuKind,
    double? DedicatedVramGb,
    int PhysicalCoreCount,
    int PerformanceCoreCount,
    ProcessorArchitectureKind Architecture,
    double? AvailableDiskGb,
    string? SelectedLanguageCode,
    string? SystemLanguageCode);

public sealed record SpeechRecommendation(
    string RuleId,
    string PrimaryModelId,
    FinalAsrEngine PrimaryEngine,
    string PrimaryDisplayName,
    string PrimaryLabel,
    string PrimarySizeLabel,
    long PrimarySizeBytes,
    string? SecondaryModelId,
    FinalAsrEngine? SecondaryEngine,
    string? SecondaryDisplayName,
    string? SecondaryLabel,
    string? SecondarySizeLabel,
    long? SecondarySizeBytes,
    bool IsParakeetAvailable,
    string? ParakeetUnavailableReason,
    string ParakeetSpeedNote,
    string WhisperSpeedNote,
    string HeroTimeText = "Fast local",
    string HeroSubtext = WindowsSetupRecommender.DefaultHeroSubtext,
    string HardwareBadgeText = "Runs locally on your CPU",
    string ParakeetHeroTimeText = "Fast local",
    string WhisperHeroTimeText = "99+ langs",
    string ParakeetHardwareBadgeText = "Runs locally on your CPU",
    string WhisperHardwareBadgeText = "Runs locally on your CPU");

public sealed record PolishRecommendation(
    string RuleId,
    int Tier,
    string PrimaryModelId,
    string PrimaryDisplayName,
    string PrimaryTag,
    string PrimarySizeLabel,
    long PrimarySizeBytes,
    string? SecondaryModelId,
    string? SecondaryDisplayName,
    string? SecondaryTag,
    string? SecondarySizeLabel,
    long? SecondarySizeBytes,
    string? SecondaryAdvisory,
    bool SecondaryPromoted,
    bool LowSpecPolishAdvisory,
    bool ParallelDownloads);

public sealed record WindowsSetupRecommendation(
    SpeechRecommendation Speech,
    PolishRecommendation Polish,
    LanguageEntry? EffectiveLanguageEntry,
    bool IsLockedNonEnglish,
    string RulesVersion,
    int RulesRevision);

/// <summary>Pure deterministic recommendation engine pairing setup-rules.json with Windows hardware profiling.</summary>
public static class WindowsSetupRecommender
{
    public const string DefaultHeroSubtext = "Private local transcription on this PC.";

    /// <summary>
    /// Languages Parakeet technically lists in its 25-language lock table that should still recommend
    /// Whisper during setup advice, following macOS 1e6ee7016, made because Parakeet dropped Greek's final
    /// sigma. Windows writes that letter since #550 (word error on 50 public Greek recordings, processor:
    /// 32.61% before, 21.96% after). The advice stays until Parakeet is compared with what Setup suggests.
    /// </summary>
    public static IReadOnlySet<string> ParakeetAdviceExclusions { get; } = new ReadOnlySet<string>(
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "el",
        });

    /// <summary>
    /// Languages Setup suggests Cohere for: the ones the macOS rules pick it for, each checked on Windows
    /// to be at least as accurate as Whisper (#519, 2026-12-24).
    /// </summary>
    public static IReadOnlySet<string> CohereSetupLanguages { get; } = new ReadOnlySet<string>(
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ar", "el", "ja", "ko", "vi", "zh",
        });

    /// <summary>
    /// What first-run Setup suggests. Settings keeps <see cref="Recommend"/>, so someone who has
    /// finished Setup sees no change.
    /// </summary>
    public static WindowsSetupRecommendation RecommendForSetup(
        SetupHardwareSnapshot snapshot,
        WindowsSetupRules? rules = null)
    {
        var recommendation = Recommend(snapshot, rules);
        if (recommendation.EffectiveLanguageEntry is not { } language ||
            !CohereSetupLanguages.Contains(language.LockCode))
        {
            return recommendation;
        }

        // Large as on macOS, for 16 GB and a graphics card of its own. A card we cannot tell gets Small.
        // The card must also hold Large beside the polish model Setup suggests (#549).
        var large = snapshot.GpuKind is GpuAccelerationKind.NvidiaCuda or GpuAccelerationKind.DiscreteVulkan &&
            snapshot.InstalledRamGb >= CohereLargeMinimumRamGb &&
            GraphicsMemoryNeeds.CardCanHold(
                snapshot.DedicatedVramGb,
                GraphicsMemoryNeeds.SpeechOnceLoaded(FinalAsrEngine.CohereLarge, WhisperModelPack.Quantized)
                    .GetValueOrDefault() + GraphicsMemoryNeeds.Polish(recommendation.Polish.PrimaryModelId),
                GraphicsMemoryNeeds.Speech(FinalAsrEngine.CohereLarge, WhisperModelPack.Quantized)
                    .GetValueOrDefault() + GraphicsMemoryNeeds.Polish(recommendation.Polish.PrimaryModelId));
        var model = large ? SpeechModels.CohereLarge : SpeechModels.CohereSmall;
        var sizeBytes = (large ? 1_434L : 368L) * 1024 * 1024;
        return recommendation with
        {
            Speech = recommendation.Speech with
            {
                RuleId = large ? "speech-cohere-large" : "speech-cohere-small",
                PrimaryModelId = model.ModelId,
                PrimaryEngine = model.Engine,
                PrimaryDisplayName = model.Name,
                PrimaryLabel = Loc.Format("Recommended for {0}", LanguageScreenNames.InSentence(language.Code, language.EnglishName)),
                PrimarySizeLabel = large ? "1.4 GB" : "368 MB",
                PrimarySizeBytes = sizeBytes,
                ParakeetUnavailableReason = ParakeetAdviceExclusions.Contains(language.LockCode)
                    ? Loc.Format("Parakeet is less accurate for {0}", LanguageScreenNames.InSentence(language.Code, language.EnglishName))
                    : recommendation.Speech.ParakeetUnavailableReason,
                HeroTimeText = EstimateSpeechHeroTime(model.Engine, snapshot),
                HardwareBadgeText = DescribeSpeechHardwareBadge(model.Engine, snapshot),
            },
        };
    }

    private const double CohereLargeMinimumRamGb = 16d;

    public static WindowsSetupRecommendation Recommend(
        SetupHardwareSnapshot snapshot,
        WindowsSetupRules? rules = null) => Recommend(snapshot, rules, words: null);

    /// <param name="words">
    /// Null in the app. A test names a language here for the rules file's sentences, because
    /// <see cref="Loc"/> is shared by every test in the process.
    /// </param>
    internal static WindowsSetupRecommendation Recommend(
        SetupHardwareSnapshot snapshot,
        WindowsSetupRules? rules,
        LocCatalog? words)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var activeRules = rules ?? WindowsSetupRules.Current;

        var selectedEntry = ResolveSelectedEntry(snapshot.SelectedLanguageCode);
        var isLockedNonEnglish = selectedEntry is not null &&
            !string.Equals(selectedEntry.LockCode, "en", StringComparison.Ordinal);

        var effectiveEntry = selectedEntry ?? ResolveSelectedEntry(
            SetupLanguageMetadata.ResolveSystemLanguageCode(snapshot.SystemLanguageCode));
        var isParakeetAdviceExcluded = effectiveEntry is not null &&
            ParakeetAdviceExclusions.Contains(effectiveEntry.LockCode);
        var isParakeetSupported = effectiveEntry is null ||
            LanguageCatalog.ParakeetSupportedCodes.Contains(effectiveEntry.LockCode);
        var recommendParakeet = isParakeetSupported && !isParakeetAdviceExcluded;

        var speech = EvaluateSpeech(snapshot, activeRules, effectiveEntry, isParakeetSupported, recommendParakeet, isParakeetAdviceExcluded, words);
        var polish = EvaluatePolish(snapshot, activeRules, isLockedNonEnglish, words);

        return new WindowsSetupRecommendation(
            Speech: speech,
            Polish: polish,
            EffectiveLanguageEntry: effectiveEntry,
            IsLockedNonEnglish: isLockedNonEnglish,
            RulesVersion: activeRules.Version,
            RulesRevision: activeRules.Revision);
    }

    public static string EstimateSpeechHeroTime(FinalAsrEngine engine, SetupHardwareSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return engine switch
        {
            FinalAsrEngine.Whisper => Loc.T("99+ langs"),
            FinalAsrEngine.Parakeet => Loc.T("Fast local"),
            FinalAsrEngine.CohereLarge => Loc.T("Most accurate"),
            FinalAsrEngine.CohereSmall => Loc.T("Fast local"),
        };
    }

    public static string DescribeSpeechHardwareBadge(FinalAsrEngine engine, SetupHardwareSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return engine switch
        {
            // The Parakeet that Setup installs runs on the processor, whatever the card.
            FinalAsrEngine.Parakeet => Loc.T("Runs locally on your CPU"),

            // Whisper also uses any maker's card once the card passes its check (#521).
            FinalAsrEngine.Whisper => snapshot.GpuKind == GpuAccelerationKind.None ? Loc.T("Runs locally on your CPU")
                : Loc.T("Runs on your PC"),

            // Cohere uses any maker's card.
            FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall => Loc.T("Runs on your PC"),
        };
    }

    private static LanguageEntry? ResolveSelectedEntry(string? rawCode)
    {
        if (string.IsNullOrWhiteSpace(rawCode) ||
            string.Equals(rawCode.Trim(), LanguageCatalog.AutomaticCode, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return LanguageCatalog.TryGetEntry(rawCode, out var entry) ? entry : null;
    }

    private static SpeechRecommendation EvaluateSpeech(
        SetupHardwareSnapshot snapshot,
        WindowsSetupRules rules,
        LanguageEntry? effectiveEntry,
        bool isParakeetSupported,
        bool recommendParakeet,
        bool isParakeetAdviceExcluded,
        LocCatalog? words)
    {
        var rule = rules.SpeechRules.FirstOrDefault(candidate => candidate.EffectiveLanguageInParakeet == recommendParakeet)
            ?? rules.SpeechRules[0];
        var languageDisplay = effectiveEntry is null
            ? Loc.T("your language")
            : LanguageScreenNames.InSentence(effectiveEntry.Code, effectiveEntry.EnglishName);

        var primaryCatalog = rules.SpeechCatalog[rule.PrimaryModelId];
        SpeechCatalogRuleEntry? secondaryCatalog = rule.SecondaryModelId is not null
            ? rules.SpeechCatalog[rule.SecondaryModelId]
            : null;

        var primaryLabel = RuleSentence(rule.PrimaryLabel, languageDisplay, words);
        var secondaryLabel = RuleSentence(rule.SecondaryLabel, languageDisplay, words);
        var parakeetUnavailableReason = isParakeetAdviceExcluded
            ? Loc.Format("Whisper is more accurate for {0}", languageDisplay)
            : RuleSentence(rule.ParakeetUnavailableReasonTemplate, languageDisplay, words);

        var parakeetSpeedNote = snapshot.GpuKind == GpuAccelerationKind.NvidiaCuda
            ? Loc.T("Fast local transcription across 25 European languages on this PC.")
            : Loc.T("Fast local transcription on your CPU across 25 European languages.");

        var whisperSpeedNote = snapshot.GpuKind switch
        {
            GpuAccelerationKind.None =>
                Loc.T("Runs locally on your CPU. Covers 99+ languages, though slower than Parakeet on CPU."),
            _ => Loc.T("Can use your graphics card after a quick check. Runs on your processor until then."),
        };

        var parakeetHeroTime = EstimateSpeechHeroTime(FinalAsrEngine.Parakeet, snapshot);
        var whisperHeroTime = EstimateSpeechHeroTime(FinalAsrEngine.Whisper, snapshot);
        var parakeetHardwareBadge = DescribeSpeechHardwareBadge(FinalAsrEngine.Parakeet, snapshot);
        var whisperHardwareBadge = DescribeSpeechHardwareBadge(FinalAsrEngine.Whisper, snapshot);
        var (primaryHeroTime, primaryHardwareBadge) = primaryCatalog.Engine switch
        {
            FinalAsrEngine.Whisper => (whisperHeroTime, whisperHardwareBadge),
            FinalAsrEngine.Parakeet => (parakeetHeroTime, parakeetHardwareBadge),
            FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall => (
                EstimateSpeechHeroTime(primaryCatalog.Engine, snapshot),
                DescribeSpeechHardwareBadge(primaryCatalog.Engine, snapshot)),
        };

        return new SpeechRecommendation(
            RuleId: rule.Id,
            PrimaryModelId: rule.PrimaryModelId,
            PrimaryEngine: primaryCatalog.Engine,
            PrimaryDisplayName: primaryCatalog.DisplayName,
            PrimaryLabel: primaryLabel,
            PrimarySizeLabel: WindowsSetupRules.FormatDownloadLabel(primaryCatalog.SizeLabel, primaryCatalog.SizeBytes),
            PrimarySizeBytes: primaryCatalog.SizeBytes,
            SecondaryModelId: rule.SecondaryModelId,
            SecondaryEngine: secondaryCatalog?.Engine,
            SecondaryDisplayName: secondaryCatalog?.DisplayName,
            SecondaryLabel: secondaryLabel,
            SecondarySizeLabel: secondaryCatalog is null
                ? null
                : WindowsSetupRules.FormatDownloadLabel(secondaryCatalog.SizeLabel, secondaryCatalog.SizeBytes),
            SecondarySizeBytes: secondaryCatalog?.SizeBytes,
            IsParakeetAvailable: isParakeetSupported,
            ParakeetUnavailableReason: parakeetUnavailableReason,
            ParakeetSpeedNote: parakeetSpeedNote,
            WhisperSpeedNote: whisperSpeedNote,
            HeroTimeText: primaryHeroTime,
            HeroSubtext: Loc.T("Private local transcription on this PC."),
            HardwareBadgeText: primaryHardwareBadge,
            ParakeetHeroTimeText: parakeetHeroTime,
            WhisperHeroTimeText: whisperHeroTime,
            ParakeetHardwareBadgeText: parakeetHardwareBadge,
            WhisperHardwareBadgeText: whisperHardwareBadge);
    }

    private static PolishRecommendation EvaluatePolish(
        SetupHardwareSnapshot snapshot,
        WindowsSetupRules rules,
        bool isLockedNonEnglish,
        LocCatalog? words)
    {
        var matchedRule = rules.PolishRules.FirstOrDefault(rule => MatchesPolishRule(rule, snapshot, isLockedNonEnglish))
            ?? rules.PolishRules[^1];

        var primaryCatalog = rules.PolishCatalog[matchedRule.PrimaryModelId];

        var secondaryId = matchedRule.SecondaryModelId;
        var secondaryTag = matchedRule.SecondaryTag;
        if (matchedRule.UpgradedSecondaryCondition is { } upgradeCondition &&
            matchedRule.UpgradedSecondaryModelId is not null &&
            (snapshot.InstalledRamGb >= upgradeCondition.MinRamGb ||
             (snapshot.DedicatedVramGb ?? 0d) >= upgradeCondition.MinDedicatedVramGb))
        {
            secondaryId = matchedRule.UpgradedSecondaryModelId;
            secondaryTag = matchedRule.UpgradedSecondaryTag;
        }

        PolishCatalogRuleEntry? secondaryCatalog = secondaryId is not null
            ? rules.PolishCatalog[secondaryId]
            : null;

        return new PolishRecommendation(
            RuleId: matchedRule.Id,
            Tier: matchedRule.Tier,
            PrimaryModelId: matchedRule.PrimaryModelId,
            PrimaryDisplayName: primaryCatalog.DisplayName,
            PrimaryTag: RuleSentence(matchedRule.PrimaryTag, "", words),
            PrimarySizeLabel: WindowsSetupRules.FormatDownloadLabel(primaryCatalog.SizeLabel, primaryCatalog.SizeBytes),
            PrimarySizeBytes: primaryCatalog.SizeBytes,
            SecondaryModelId: secondaryId,
            SecondaryDisplayName: secondaryCatalog?.DisplayName,
            SecondaryTag: RuleSentence(secondaryTag, "", words),
            SecondarySizeLabel: secondaryCatalog is null
                ? null
                : WindowsSetupRules.FormatDownloadLabel(secondaryCatalog.SizeLabel, secondaryCatalog.SizeBytes),
            SecondarySizeBytes: secondaryCatalog?.SizeBytes,
            SecondaryAdvisory: RuleSentence(matchedRule.SecondaryAdvisory, "", words),
            SecondaryPromoted: matchedRule.SecondaryPromoted,
            LowSpecPolishAdvisory: matchedRule.LowSpecPolishAdvisory,
            ParallelDownloads: matchedRule.ParallelDownloads);
    }

    private static bool MatchesPolishRule(
        PolishSetupRule rule,
        SetupHardwareSnapshot snapshot,
        bool isLockedNonEnglish) =>
        rule.MatchMode switch
        {
            RuleMatchMode.Any => rule.Conditions.Any(c => MatchesCondition(c, snapshot, isLockedNonEnglish)),
            _ => rule.Conditions.All(c => MatchesCondition(c, snapshot, isLockedNonEnglish)),
        };

    private static bool MatchesCondition(
        PolishRuleCondition condition,
        SetupHardwareSnapshot snapshot,
        bool isLockedNonEnglish)
    {
        if (condition.MinRamGb is { } minRam && snapshot.InstalledRamGb < minRam)
        {
            return false;
        }

        if (condition.RamLessThanGb is { } maxRamExclusive && snapshot.InstalledRamGb >= maxRamExclusive)
        {
            return false;
        }

        if (condition.MinPhysicalCores is { } minCores && snapshot.PhysicalCoreCount < minCores)
        {
            return false;
        }

        if (condition.PhysicalCoresAtMost is { } maxCores && snapshot.PhysicalCoreCount > maxCores)
        {
            return false;
        }

        if (condition.DiscreteGpuRequired == true &&
            snapshot.GpuKind is not (GpuAccelerationKind.NvidiaCuda or GpuAccelerationKind.DiscreteVulkan))
        {
            return false;
        }

        if (condition.MinDedicatedVramGb is { } minVram &&
            (snapshot.DedicatedVramGb ?? 0d) < minVram)
        {
            return false;
        }

        if (condition.MinDedicatedVramOrDefaultGb is { } minOrDefaultVram)
        {
            var effectiveVram = snapshot.DedicatedVramGb ?? condition.DefaultVramIfUnknownGb ?? 0d;
            if (effectiveVram < minOrDefaultVram)
            {
                return false;
            }
        }

        if (condition.LockedNonEnglish is { } lockedReq && isLockedNonEnglish != lockedReq)
        {
            return false;
        }

        return true;
    }

    // THE RULES FILE IS DATA, WRITTEN IN ENGLISH: ITS SENTENCES ARE TRANSLATED ON THE WAY OUT. They are
    // matched by their words, not by the rule's id, because a refreshed rules file can reword a rule: a
    // reworded or new sentence is then shown as written, never with the translation of what it used to say.
    [return: NotNullIfNotNull(nameof(text))]
    private static string? RuleSentence(string? text, string languageDisplay, LocCatalog? words)
    {
        if (text is null)
        {
            return null;
        }

        var sentence = text switch
        {
            "Recommended" => Loc.T("Recommended"),
            "99+ languages" => Loc.T("99+ languages"),
            "Recommended for {language}" => Loc.T("Recommended for {0}"),
            "Doesn't support {language}" => Loc.T("Doesn't support {0}"),
            "Recommended for your PC" => Loc.T("Recommended for your PC"),
            "Lightest local option" => Loc.T("Lightest local option"),
            "Smaller download" => Loc.T("Smaller download"),
            "Even better results" => Loc.T("Even better results"),
            "Consider Cloud API polish or skipping local AI polish on this PC." => Loc.T("Consider Cloud API polish or skipping local AI polish on this PC."),
            "Strong secondary choice for non-English accuracy; uses extra memory on 10 to 12 GB PCs." => Loc.T("Strong secondary choice for non-English accuracy; uses extra memory on 10 to 12 GB PCs."),
            "Uses extra memory on 8 to 12 GB PCs." => Loc.T("Uses extra memory on 8 to 12 GB PCs."),
            _ => null,
        };

        return sentence is null
            ? FormatTemplate(text, languageDisplay)
            : (words?.T(sentence) ?? sentence).Replace("{0}", languageDisplay, StringComparison.Ordinal);
    }

    private static string FormatTemplate(string template, string languageDisplay) =>
        template.Replace("{language}", languageDisplay, StringComparison.Ordinal);
}
