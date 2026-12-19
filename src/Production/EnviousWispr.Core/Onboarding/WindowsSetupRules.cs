using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Onboarding;

public sealed record SpeechCatalogRuleEntry(
    string DisplayName,
    FinalAsrEngine Engine,
    string SizeLabel,
    long SizeBytes,
    string LanguagesSummary);

public sealed record PolishCatalogRuleEntry(
    string DisplayName,
    string SizeLabel,
    long SizeBytes);

public sealed record SpeechSetupRule(
    string Id,
    bool EffectiveLanguageInParakeet,
    string PrimaryModelId,
    string PrimaryLabel,
    string? SecondaryModelId,
    string? SecondaryLabel,
    string? ParakeetUnavailableReasonTemplate);

public sealed record PolishRuleCondition(
    double? MinRamGb = null,
    double? RamLessThanGb = null,
    int? MinPhysicalCores = null,
    int? PhysicalCoresAtMost = null,
    bool? DiscreteGpuRequired = null,
    double? MinDedicatedVramGb = null,
    double? MinDedicatedVramOrDefaultGb = null,
    double? DefaultVramIfUnknownGb = null,
    bool? LockedNonEnglish = null);

public sealed record PolishUpgradeCondition(
    double MinRamGb,
    double MinDedicatedVramGb);

public enum RuleMatchMode
{
    All,
    Any,
}

public sealed record PolishSetupRule(
    string Id,
    int Tier,
    RuleMatchMode MatchMode,
    IReadOnlyList<PolishRuleCondition> Conditions,
    string PrimaryModelId,
    string PrimaryTag,
    string? SecondaryModelId,
    string? SecondaryTag,
    PolishUpgradeCondition? UpgradedSecondaryCondition = null,
    string? UpgradedSecondaryModelId = null,
    string? UpgradedSecondaryTag = null,
    string? SecondaryAdvisory = null,
    bool SecondaryPromoted = false,
    bool ParallelDownloads = false,
    bool LowSpecPolishAdvisory = false);

/// <summary>Schema-validated data-driven setup rules loaded from the bundled setup-rules.json resource.</summary>
public sealed record WindowsSetupRules(
    int SchemaVersion,
    string Version,
    int Revision,
    double ParallelDownloadsMinRamGb,
    IReadOnlyDictionary<string, SpeechCatalogRuleEntry> SpeechCatalog,
    IReadOnlyDictionary<string, PolishCatalogRuleEntry> PolishCatalog,
    IReadOnlyList<SpeechSetupRule> SpeechRules,
    IReadOnlyList<PolishSetupRule> PolishRules)
{
    public const int ExpectedSchemaVersion = 1;
    public const string EmbeddedResourceLogicalName = "onboarding/setup-rules.json";

    public static IReadOnlySet<string> AllowedSpeechModelIds { get; } = new ReadOnlySet<string>(
        new HashSet<string>(StringComparer.Ordinal)
        {
            ParakeetModelIds.Final,
            WhisperModelIds.Final,
        });

    public static IReadOnlySet<string> AllowedPolishModelIds { get; } = new ReadOnlySet<string>(
        new HashSet<string>(EgOneModelCatalog.AllIds, StringComparer.Ordinal));

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        Converters =
        {
            new JsonStringEnumConverter(JsonNamingPolicy.CamelCase),
        },
    };

    private static readonly object CurrentLock = new();
    private static WindowsSetupRules? _current;

    public static WindowsSetupRules Current
    {
        get
        {
            var current = Volatile.Read(ref _current);
            if (current is not null)
            {
                return current;
            }

            lock (CurrentLock)
            {
                current = _current;
                if (current is null)
                {
                    current = LoadDefaultOrFallback();
                    Volatile.Write(ref _current, current);
                }

                return current;
            }
        }
    }

    public static bool TryAdoptSnapshot(WindowsSetupRules candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        Validate(candidate);

        lock (CurrentLock)
        {
            var current = _current ?? LoadDefaultOrFallback();
            if (candidate.Revision <= current.Revision)
            {
                Volatile.Write(ref _current, current);
                return false;
            }

            Volatile.Write(ref _current, candidate);
            return true;
        }
    }

    internal static void ResetToEmbeddedForTesting()
    {
        lock (CurrentLock)
        {
            Volatile.Write(ref _current, LoadDefaultOrFallback());
        }
    }

    /// <summary>
    /// Formats a download byte count cleanly: sizes &gt;= 1000 MB display in 1-decimal GB
    /// (e.g. "3.0 GB", "1.4 GB") while sizes &lt; 1000 MB display as whole megabytes (e.g. "638 MB").
    /// </summary>
    public static string FormatDownloadLabel(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 MB";
        }

        const long bytesPerMiB = 1024L * 1024L;
        var mebibytes = (bytes + bytesPerMiB - 1L) / bytesPerMiB;
        if (mebibytes < 1000L)
        {
            return $"{mebibytes.ToString(CultureInfo.InvariantCulture)} MB";
        }

        const double bytesPerGiB = 1024d * 1024d * 1024d;
        var gigabytes = Math.Max(1.0, Math.Ceiling((bytes / bytesPerGiB) * 10d) / 10d);
        return $"{gigabytes.ToString("0.0", CultureInfo.InvariantCulture)} GB";
    }

    /// <summary>
    /// Formats a megabyte count cleanly: values &gt;= 1000 MB display in 1-decimal GB
    /// instead of raw four-digit MB strings such as "3015 MB" or "1388 MB".
    /// </summary>
    public static string FormatDownloadMegabytes(long megabytes)
    {
        if (megabytes <= 0)
        {
            return "0 MB";
        }

        if (megabytes < 1000L)
        {
            return $"{megabytes.ToString(CultureInfo.InvariantCulture)} MB";
        }

        var gigabytes = Math.Max(1.0, Math.Ceiling((megabytes / 1024d) * 10d) / 10d);
        return $"{gigabytes.ToString("0.0", CultureInfo.InvariantCulture)} GB";
    }

    /// <summary>
    /// Normalizes a catalog or manifest size label into 1-decimal GB when &gt;= 1000 MB
    /// or whole MB when &lt; 1000 MB, falling back to <paramref name="fallbackBytes"/> if blank.
    /// </summary>
    public static string FormatDownloadLabel(string? rawLabel, long fallbackBytes = 0)
    {
        if (string.IsNullOrWhiteSpace(rawLabel))
        {
            return fallbackBytes > 0 ? FormatDownloadLabel(fallbackBytes) : "0 MB";
        }

        var trimmed = rawLabel.Trim();
        if (trimmed.EndsWith(" MB", StringComparison.OrdinalIgnoreCase) &&
            double.TryParse(
                trimmed[..^3].Trim(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var mbValue))
        {
            if (mbValue >= 1000d)
            {
                return FormatDownloadMegabytes((long)Math.Ceiling(mbValue));
            }

            return $"{Math.Max(0L, (long)Math.Ceiling(mbValue)).ToString(CultureInfo.InvariantCulture)} MB";
        }

        if (trimmed.EndsWith(" GB", StringComparison.OrdinalIgnoreCase) &&
            double.TryParse(
                trimmed[..^3].Trim(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var gbValue))
        {
            var rounded = Math.Round(gbValue, 1, MidpointRounding.ToEven);
            return $"{rounded.ToString("0.0", CultureInfo.InvariantCulture)} GB";
        }

        return fallbackBytes > 0 ? FormatDownloadLabel(fallbackBytes) : trimmed;
    }

    public static WindowsSetupRules LoadEmbeddedStrict()
    {
        var assembly = typeof(WindowsSetupRules).Assembly;
        using var stream = assembly.GetManifestResourceStream(EmbeddedResourceLogicalName)
            ?? throw new InvalidOperationException(
                $"Embedded setup rules resource '{EmbeddedResourceLogicalName}' was not found.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    public static WindowsSetupRules Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        var rules = JsonSerializer.Deserialize<WindowsSetupRules>(json, JsonOptions)
            ?? throw new InvalidOperationException("Failed to deserialize setup rules.");
        Validate(rules);
        return rules;
    }

    public static WindowsSetupRules CreateBuiltInFallback() => new(
        SchemaVersion: ExpectedSchemaVersion,
        Version: "1.0.0",
        Revision: 1,
        ParallelDownloadsMinRamGb: 16d,
        SpeechCatalog: new Dictionary<string, SpeechCatalogRuleEntry>(StringComparer.Ordinal)
        {
            [ParakeetModelIds.Final] = new("Parakeet", FinalAsrEngine.Parakeet, "638 MB", 667_974_615L, "25 languages"),
            [WhisperModelIds.Final] = new("Whisper", FinalAsrEngine.Whisper, "548 MB", 574_041_195L, "99+ languages"),
        },
        PolishCatalog: new Dictionary<string, PolishCatalogRuleEntry>(StringComparer.Ordinal)
        {
            [EgOneModelCatalog.FullId] = new("EG-1", "3.12 GB", 3_161_421_632L),
            [EgOneModelCatalog.MiniId] = new("EG-1 Mini", "1.45 GB", 1_454_782_528L),
            [EgOneModelCatalog.MicroId] = new("EG-1 Micro", "542 MB", 541_898_336L),
        },
        SpeechRules:
        [
            new(
                Id: "speech-parakeet-supported",
                EffectiveLanguageInParakeet: true,
                PrimaryModelId: ParakeetModelIds.Final,
                PrimaryLabel: "Recommended",
                SecondaryModelId: WhisperModelIds.Final,
                SecondaryLabel: "99+ languages",
                ParakeetUnavailableReasonTemplate: null),
            new(
                Id: "speech-whisper-only",
                EffectiveLanguageInParakeet: false,
                PrimaryModelId: WhisperModelIds.Final,
                PrimaryLabel: "Recommended for {language}",
                SecondaryModelId: null,
                SecondaryLabel: null,
                ParakeetUnavailableReasonTemplate: "Doesn't support {language}"),
        ],
        PolishRules:
        [
            new(
                Id: "tier-6-low-spec",
                Tier: 6,
                MatchMode: RuleMatchMode.Any,
                Conditions: [new(RamLessThanGb: 8d), new(PhysicalCoresAtMost: 2)],
                PrimaryModelId: EgOneModelCatalog.MicroId,
                PrimaryTag: "Lightest local option",
                SecondaryModelId: null,
                SecondaryTag: null,
                SecondaryAdvisory: "Consider Cloud API polish or skipping local AI polish on this PC.",
                SecondaryPromoted: false,
                ParallelDownloads: false,
                LowSpecPolishAdvisory: true),
            new(
                Id: "tier-1-discrete-vram6-ram24",
                Tier: 1,
                MatchMode: RuleMatchMode.All,
                Conditions: [new(DiscreteGpuRequired: true, MinDedicatedVramGb: 6d, MinRamGb: 24d)],
                PrimaryModelId: EgOneModelCatalog.FullId,
                PrimaryTag: "Recommended for your PC",
                SecondaryModelId: EgOneModelCatalog.MiniId,
                SecondaryTag: "Smaller download",
                ParallelDownloads: true,
                LowSpecPolishAdvisory: false),
            new(
                Id: "tier-2-discrete-vram4-or-heavy-cpu",
                Tier: 2,
                MatchMode: RuleMatchMode.Any,
                Conditions:
                [
                    new(DiscreteGpuRequired: true, MinDedicatedVramOrDefaultGb: 4d, DefaultVramIfUnknownGb: 4d, MinRamGb: 16d),
                    new(MinRamGb: 32d, MinPhysicalCores: 8),
                ],
                PrimaryModelId: EgOneModelCatalog.MiniId,
                PrimaryTag: "Recommended for your PC",
                SecondaryModelId: EgOneModelCatalog.MicroId,
                SecondaryTag: "Smaller download",
                UpgradedSecondaryCondition: new(MinRamGb: 24d, MinDedicatedVramGb: 6d),
                UpgradedSecondaryModelId: EgOneModelCatalog.FullId,
                UpgradedSecondaryTag: "Even better results",
                ParallelDownloads: true,
                LowSpecPolishAdvisory: false),
            new(
                Id: "tier-3-16gb-quad-plus",
                Tier: 3,
                MatchMode: RuleMatchMode.All,
                Conditions: [new(MinRamGb: 16d, MinPhysicalCores: 4)],
                PrimaryModelId: EgOneModelCatalog.MiniId,
                PrimaryTag: "Recommended for your PC",
                SecondaryModelId: EgOneModelCatalog.MicroId,
                SecondaryTag: "Smaller download",
                ParallelDownloads: true,
                LowSpecPolishAdvisory: false),
            new(
                Id: "tier-3-low-core-fallback",
                Tier: 3,
                MatchMode: RuleMatchMode.All,
                Conditions: [new(MinRamGb: 16d)],
                PrimaryModelId: EgOneModelCatalog.MicroId,
                PrimaryTag: "Recommended for your PC",
                SecondaryModelId: EgOneModelCatalog.MiniId,
                SecondaryTag: "Even better results",
                ParallelDownloads: false,
                LowSpecPolishAdvisory: false),
            new(
                Id: "tier-4-12to16gb-locked-non-english",
                Tier: 4,
                MatchMode: RuleMatchMode.All,
                Conditions: [new(MinRamGb: 12d, RamLessThanGb: 16d, LockedNonEnglish: true)],
                PrimaryModelId: EgOneModelCatalog.MiniId,
                PrimaryTag: "Recommended for your PC",
                SecondaryModelId: EgOneModelCatalog.MicroId,
                SecondaryTag: "Smaller download",
                ParallelDownloads: false,
                LowSpecPolishAdvisory: false),
            new(
                Id: "tier-4-12to16gb-english-or-auto",
                Tier: 4,
                MatchMode: RuleMatchMode.All,
                Conditions: [new(MinRamGb: 12d, RamLessThanGb: 16d, LockedNonEnglish: false)],
                PrimaryModelId: EgOneModelCatalog.MicroId,
                PrimaryTag: "Recommended for your PC",
                SecondaryModelId: EgOneModelCatalog.MiniId,
                SecondaryTag: "Even better results",
                ParallelDownloads: false,
                LowSpecPolishAdvisory: false),
            new(
                Id: "tier-5-10to12gb-locked-non-english",
                Tier: 5,
                MatchMode: RuleMatchMode.All,
                Conditions: [new(MinRamGb: 10d, RamLessThanGb: 12d, MinPhysicalCores: 4, LockedNonEnglish: true)],
                PrimaryModelId: EgOneModelCatalog.MicroId,
                PrimaryTag: "Recommended for your PC",
                SecondaryModelId: EgOneModelCatalog.MiniId,
                SecondaryTag: "Even better results",
                SecondaryAdvisory: "Strong secondary choice for non-English accuracy; uses extra memory on 10 to 12 GB PCs.",
                SecondaryPromoted: true,
                ParallelDownloads: false,
                LowSpecPolishAdvisory: false),
            new(
                Id: "tier-5-8to12gb",
                Tier: 5,
                MatchMode: RuleMatchMode.All,
                Conditions: [new(MinRamGb: 8d, RamLessThanGb: 12d)],
                PrimaryModelId: EgOneModelCatalog.MicroId,
                PrimaryTag: "Recommended for your PC",
                SecondaryModelId: EgOneModelCatalog.MiniId,
                SecondaryTag: "Even better results",
                SecondaryAdvisory: "Uses extra memory on 8 to 12 GB PCs.",
                SecondaryPromoted: false,
                ParallelDownloads: false,
                LowSpecPolishAdvisory: false),
        ]);

    public static (WindowsSetupRules Rules, bool IsBuiltInFallback) LoadBundledOrFallback()
    {
        try
        {
            return (LoadEmbeddedStrict(), IsBuiltInFallback: false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or IOException)
        {
            return (CreateBuiltInFallback(), IsBuiltInFallback: true);
        }
    }

    private static WindowsSetupRules LoadDefaultOrFallback() => LoadBundledOrFallback().Rules;

    private static void Validate(WindowsSetupRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);

        if (rules.SchemaVersion != ExpectedSchemaVersion)
        {
            throw new InvalidOperationException($"Unsupported setup-rules schema version {rules.SchemaVersion}.");
        }

        if (string.IsNullOrWhiteSpace(rules.Version) || rules.Revision < 1)
        {
            throw new InvalidOperationException("Setup rules must specify a valid version and revision.");
        }

        if (!double.IsFinite(rules.ParallelDownloadsMinRamGb) || rules.ParallelDownloadsMinRamGb <= 0d)
        {
            throw new InvalidOperationException("Setup rules must specify a positive finite parallel download RAM threshold.");
        }

        if (rules.SpeechCatalog is null ||
            rules.PolishCatalog is null ||
            rules.SpeechRules is null ||
            rules.PolishRules is null)
        {
            throw new InvalidOperationException("Setup rules catalogs and rule lists are required.");
        }

        if (!rules.SpeechCatalog.ContainsKey(ParakeetModelIds.Final) ||
            !rules.SpeechCatalog.ContainsKey(WhisperModelIds.Final))
        {
            throw new InvalidOperationException("Speech catalog must include Parakeet and Whisper model definitions.");
        }

        foreach (var (modelId, entry) in rules.SpeechCatalog)
        {
            if (!AllowedSpeechModelIds.Contains(modelId))
            {
                throw new InvalidOperationException($"Speech catalog contains unshipped model ID '{modelId}'.");
            }

            if (entry is null ||
                string.IsNullOrWhiteSpace(entry.DisplayName) ||
                !Enum.IsDefined(entry.Engine) ||
                entry.SizeBytes <= 0 ||
                string.IsNullOrWhiteSpace(entry.SizeLabel) ||
                string.IsNullOrWhiteSpace(entry.LanguagesSummary))
            {
                throw new InvalidOperationException($"Speech catalog entry '{modelId}' is invalid.");
            }

            var expectedEngine = string.Equals(modelId, WhisperModelIds.Final, StringComparison.Ordinal)
                ? FinalAsrEngine.Whisper
                : FinalAsrEngine.Parakeet;
            if (entry.Engine != expectedEngine)
            {
                throw new InvalidOperationException($"Speech catalog entry '{modelId}' has mismatched engine '{entry.Engine}'.");
            }
        }

        foreach (var egOneId in EgOneModelCatalog.AllIds)
        {
            if (!rules.PolishCatalog.ContainsKey(egOneId))
            {
                throw new InvalidOperationException($"Polish catalog is missing required model '{egOneId}'.");
            }
        }

        foreach (var (modelId, entry) in rules.PolishCatalog)
        {
            if (!AllowedPolishModelIds.Contains(modelId))
            {
                throw new InvalidOperationException($"Polish catalog contains unshipped model ID '{modelId}'.");
            }

            if (entry is null ||
                string.IsNullOrWhiteSpace(entry.DisplayName) ||
                entry.SizeBytes <= 0 ||
                string.IsNullOrWhiteSpace(entry.SizeLabel))
            {
                throw new InvalidOperationException($"Polish catalog entry '{modelId}' is invalid.");
            }
        }

        if (rules.SpeechRules.Count == 0 || rules.PolishRules.Count == 0)
        {
            throw new InvalidOperationException("Setup rules must define non-empty speech and polish rule sets.");
        }

        var hasParakeetRule = false;
        var hasWhisperRule = false;
        foreach (var rule in rules.SpeechRules)
        {
            if (rule is null ||
                string.IsNullOrWhiteSpace(rule.Id) ||
                string.IsNullOrWhiteSpace(rule.PrimaryLabel))
            {
                throw new InvalidOperationException("Speech rule must declare non-empty id and primary label.");
            }

            if (!rules.SpeechCatalog.ContainsKey(rule.PrimaryModelId) ||
                (rule.SecondaryModelId is not null && !rules.SpeechCatalog.ContainsKey(rule.SecondaryModelId)))
            {
                throw new InvalidOperationException($"Speech rule '{rule.Id}' references unknown model ID.");
            }

            if (!rule.EffectiveLanguageInParakeet &&
                (string.Equals(rule.PrimaryModelId, ParakeetModelIds.Final, StringComparison.Ordinal) ||
                 string.Equals(rule.SecondaryModelId, ParakeetModelIds.Final, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"Whisper-only speech rule '{rule.Id}' cannot recommend Parakeet.");
            }

            if (rule.EffectiveLanguageInParakeet)
            {
                hasParakeetRule = true;
            }
            else
            {
                hasWhisperRule = true;
            }
        }

        if (!hasParakeetRule || !hasWhisperRule)
        {
            throw new InvalidOperationException("Speech rules must cover both Parakeet-supported and Whisper-only languages.");
        }

        foreach (var rule in rules.PolishRules)
        {
            if (rule is null ||
                string.IsNullOrWhiteSpace(rule.Id) ||
                rule.Tier < 1 ||
                !Enum.IsDefined(rule.MatchMode) ||
                string.IsNullOrWhiteSpace(rule.PrimaryTag))
            {
                throw new InvalidOperationException("Polish rule has invalid metadata.");
            }

            if (rule.Conditions is null || rule.Conditions.Count == 0)
            {
                throw new InvalidOperationException($"Polish rule '{rule.Id}' must declare at least one condition.");
            }

            foreach (var condition in rule.Conditions)
            {
                ValidatePolishCondition(rule.Id, condition);
            }

            if (rule.UpgradedSecondaryCondition is { } upgrade &&
                (!double.IsFinite(upgrade.MinRamGb) ||
                 upgrade.MinRamGb < 0d ||
                 !double.IsFinite(upgrade.MinDedicatedVramGb) ||
                 upgrade.MinDedicatedVramGb < 0d))
            {
                throw new InvalidOperationException($"Polish rule '{rule.Id}' has invalid upgrade condition.");
            }

            if (!rules.PolishCatalog.ContainsKey(rule.PrimaryModelId) ||
                (rule.SecondaryModelId is not null && !rules.PolishCatalog.ContainsKey(rule.SecondaryModelId)) ||
                (rule.UpgradedSecondaryModelId is not null && !rules.PolishCatalog.ContainsKey(rule.UpgradedSecondaryModelId)))
            {
                throw new InvalidOperationException($"Polish rule '{rule.Id}' references unknown model ID.");
            }
        }
    }

    private static void ValidatePolishCondition(string ruleId, PolishRuleCondition? condition)
    {
        if (condition is null)
        {
            throw new InvalidOperationException($"Polish rule '{ruleId}' contains a null condition.");
        }

        if ((condition.MinRamGb is { } minRam && (!double.IsFinite(minRam) || minRam < 0d)) ||
            (condition.RamLessThanGb is { } maxRam && (!double.IsFinite(maxRam) || maxRam <= 0d)) ||
            (condition.MinPhysicalCores is { } minCores && minCores < 0) ||
            (condition.PhysicalCoresAtMost is { } maxCores && maxCores < 0) ||
            (condition.MinDedicatedVramGb is { } minVram && (!double.IsFinite(minVram) || minVram < 0d)) ||
            (condition.MinDedicatedVramOrDefaultGb is { } minOrDefault && (!double.IsFinite(minOrDefault) || minOrDefault < 0d)) ||
            (condition.DefaultVramIfUnknownGb is { } defaultVram && (!double.IsFinite(defaultVram) || defaultVram < 0d)))
        {
            throw new InvalidOperationException($"Polish rule '{ruleId}' contains an invalid numeric threshold.");
        }
    }
}
