using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Core.Speakers;

namespace EnviousWispr.LLM.EgM;

public sealed record EgMSummaryTemplateSpec(
    string Key,
    string Name,
    IReadOnlyList<string> Sections,
    string? ActionSectionTitle = null,
    string Guidance = "")
{
    public IReadOnlyList<string> MarkdownHeadings =>
        Sections.Select(section => $"## {section}").ToArray();

    public IReadOnlySet<string> OptionalLowercasedHeadings =>
        Sections
            .Select(section => $"## {section.ToLowerInvariant()}")
            .Where(heading => !string.Equals(heading, "## overview", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
}

public sealed record EgMSummaryParticipant(
    string? Name,
    string? Email = null,
    string? EmailDomain = null,
    bool IsSelf = false,
    bool IsOrganizer = false,
    bool Declined = false);

public sealed record EgMSummaryPromptFacts(
    DateTimeOffset StartedAt,
    long RecordedDurationMs = 0,
    string? CallAppName = null,
    string? CalendarTitle = null,
    IReadOnlyList<EgMSummaryParticipant>? Participants = null,
    int? ScheduledDurationMinutes = null,
    string? UserName = null,
    string? UserContext = null,
    string? SelfEmailDomain = null,
    bool SelfIsOrganizer = false,
    IReadOnlyList<string>? CallPartyNames = null);

public enum EgMSummaryProgressStage
{
    StartingEngine = 0,
    ReadingTranscript = 1,
    WritingSummary = 2,
    CheckingDetails = 3,
}

public sealed record EgMSummaryProgress(
    EgMSummaryProgressStage Stage,
    double Fraction,
    int? Part = null,
    int? TotalParts = null)
{
    public double ClampedFraction { get; } = Math.Clamp(Fraction, 0.02, 0.98);
}

public enum EgMSummaryFailureReason
{
    None = 0,
    EmptyTranscript = 1,
    WindowTooSmall = 2,
    InputTooLarge = 3,
    TooLong = 4,
    OutputTruncated = 5,
    Empty = 6,
    TimedOut = 7,
    ProviderUnavailable = 8,
    Rejected = 9,
    Cancelled = 10,
    Failed = 11,
}

public sealed record EgMSummaryHeaderSplit(
    string? Title,
    string? Subtitle,
    string Summary);

public sealed record EgMSummaryMessage(string Role, string Content);

public sealed record EgMSummaryRecipeStageCall(
    string Stage,
    IReadOnlyList<EgMSummaryMessage> Messages,
    string SystemPrompt,
    string UserMessage);

public sealed record EgMSummaryGenerationRequest(
    string Transcript,
    string Notes = "",
    string? RawFacts = null,
    EgMSummaryPromptFacts? Facts = null,
    string? CallWithLine = null,
    IReadOnlyList<MeetingCallParty>? CallParties = null,
    IReadOnlyDictionary<int, string>? SpeakerNames = null,
    IReadOnlyList<MeetingTranscriptTurn>? Turns = null,
    string? UserName = null,
    string? UserContext = null,
    string? CustomVocabularyHint = null,
    IReadOnlyList<CustomWordEntry>? CustomWords = null,
    string? LanguageCode = null,
    bool HasUserTypedTitle = false,
    string? ExistingTitle = null,
    EgMSummaryTemplateSpec? Template = null,
    int ContextTokens = 16_384,
    int OutputReserveTokens = 2_304,
    bool? AllowHighlightsFallback = null,
    TimeSpan? CallTimeout = null,
    IProgress<EgMSummaryProgress>? Progress = null)
{
    public bool EffectiveAllowHighlightsFallback => AllowHighlightsFallback ?? (Template is null);

    public TimeSpan EffectiveCallTimeout => CallTimeout ?? TimeSpan.FromSeconds(900);
}

public sealed record EgMSummaryGenerationResult(
    bool Succeeded,
    string? SummaryText,
    string? SuggestedTitle,
    string? Subtitle,
    bool InParts,
    bool UsedHighlightsFallback,
    EgMSummaryFailureReason FailureReason = EgMSummaryFailureReason.None,
    EgMSummaryFailureReason? RecoverySourceFailure = null,
    AppError? Error = null,
    EgMRuntimeMode? RuntimeMode = null,
    EgMStartFailure StartFailure = EgMStartFailure.None,
    IReadOnlyList<EgMLoraAdapterInfo>? VerifiedLoraAdapters = null,
    int ModelCallCount = 0,
    bool AuditRan = false,
    string? LanguageCode = null,
    long ElapsedMilliseconds = 0)
{
    public IReadOnlyList<EgMLoraAdapterInfo> EffectiveVerifiedLoraAdapters =>
        VerifiedLoraAdapters ?? [];

    public static EgMSummaryGenerationResult Success(
        string summaryText,
        string? suggestedTitle,
        string? subtitle,
        bool inParts,
        int modelCallCount,
        bool auditRan,
        string languageCode,
        long elapsedMilliseconds,
        EgMRuntimeMode? runtimeMode = null,
        IReadOnlyList<EgMLoraAdapterInfo>? verifiedLoraAdapters = null) =>
        new(
            Succeeded: true,
            SummaryText: summaryText,
            SuggestedTitle: suggestedTitle,
            Subtitle: subtitle,
            InParts: inParts,
            UsedHighlightsFallback: false,
            FailureReason: EgMSummaryFailureReason.None,
            RecoverySourceFailure: null,
            Error: null,
            RuntimeMode: runtimeMode,
            StartFailure: EgMStartFailure.None,
            VerifiedLoraAdapters: verifiedLoraAdapters,
            ModelCallCount: modelCallCount,
            AuditRan: auditRan,
            LanguageCode: languageCode,
            ElapsedMilliseconds: elapsedMilliseconds);

    public static EgMSummaryGenerationResult HighlightsRecovery(
        string highlightsMarkdown,
        EgMSummaryFailureReason sourceFailure,
        int modelCallCount,
        bool auditRan,
        string languageCode,
        long elapsedMilliseconds,
        EgMRuntimeMode? runtimeMode = null,
        IReadOnlyList<EgMLoraAdapterInfo>? verifiedLoraAdapters = null) =>
        new(
            Succeeded: true,
            SummaryText: highlightsMarkdown,
            SuggestedTitle: null,
            Subtitle: null,
            InParts: false,
            UsedHighlightsFallback: true,
            FailureReason: EgMSummaryFailureReason.None,
            RecoverySourceFailure: sourceFailure,
            Error: null,
            RuntimeMode: runtimeMode,
            StartFailure: EgMStartFailure.None,
            VerifiedLoraAdapters: verifiedLoraAdapters,
            ModelCallCount: modelCallCount,
            AuditRan: auditRan,
            LanguageCode: languageCode,
            ElapsedMilliseconds: elapsedMilliseconds);

    public static EgMSummaryGenerationResult Failed(
        EgMSummaryFailureReason reason,
        AppError? error = null,
        EgMRuntimeMode? runtimeMode = null,
        EgMStartFailure startFailure = EgMStartFailure.None,
        IReadOnlyList<EgMLoraAdapterInfo>? verifiedLoraAdapters = null,
        int modelCallCount = 0,
        bool auditRan = false,
        string? languageCode = null,
        long elapsedMilliseconds = 0) =>
        new(
            Succeeded: false,
            SummaryText: null,
            SuggestedTitle: null,
            Subtitle: null,
            InParts: false,
            UsedHighlightsFallback: false,
            FailureReason: reason,
            RecoverySourceFailure: null,
            Error: error,
            RuntimeMode: runtimeMode,
            StartFailure: startFailure,
            VerifiedLoraAdapters: verifiedLoraAdapters,
            ModelCallCount: modelCallCount,
            AuditRan: auditRan,
            LanguageCode: languageCode,
            ElapsedMilliseconds: elapsedMilliseconds);
}

/// <summary>
/// C# port of the macOS <c>v5.2m</c> grounded summarization recipe (<c>EGMSummaryRecipe.swift</c>)
/// with Windows transcript clock/speaker normalization, title-lock handling, source-generated
/// EcoQoS-safe regexes, and deterministic <see cref="MeetingSummaryHighlights"/> fallback.
/// </summary>
public static partial class EgMSummaryRecipe
{
    public const int MaxTitleLength = 80;
    public const int MaxSubtitleLength = 240;
    public const int FactsMaxCharacters = 1_200;
    public const int RenderedFactsMaxCharacters = 2_400;
    public const int FactsMaxPeople = 25;
    public const int MinimumInputTokens = 1_000;

    private static readonly Dictionary<string, string> LanguageNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["en"] = "English",
            ["es"] = "Spanish",
            ["fr"] = "French",
            ["de"] = "German",
            ["it"] = "Italian",
            ["pt"] = "Portuguese",
            ["nl"] = "Dutch",
            ["ja"] = "Japanese",
            ["zh"] = "Chinese",
            ["hi"] = "Hindi",
            ["hinglish"] = "Hindi (or Hinglish matching the transcript)",
            ["ko"] = "Korean",
            ["ru"] = "Russian",
            ["pl"] = "Polish",
            ["uk"] = "Ukrainian",
        };

    private static readonly HashSet<string> BackchannelNoise = new(StringComparer.OrdinalIgnoreCase)
    {
        "yeah", "yep", "yup", "kay", "'kay", "okay", "ok",
        "mm-hmm", "mmhmm", "uh-huh", "uhhuh", "mhm",
        "um", "uh", "hmm", "hm", "ah", "oh", "eh",
    };

    private const string MiniExtraRules =
        "\n7. SELF-IDENTITY, TONE & SPEAKER SEPARATION: 'You' in the transcript IS the user reading this summary, " +
        "and 'User's personal notes' were written by 'You' in first person ('I', 'me', 'my', or short subjectless notes). " +
        "Lead bullets with the concrete fact, topic, or decision directly (e.g. 'Next session moved to Jan 5') " +
        "instead of repetitive openers like 'You noted that...', 'You discussed...', or 'You reflected on...'. " +
        "Whenever referring to the user, ALWAYS write 'You' or 'your' (second person); " +
        "NEVER refer to the user in third person by their own name from 'About you', nor as 'the interviewer', 'the host', 'the user', or 'the speaker'. " +
        "Every speaker label ('You', 'Speaker 1', or a participant name) is a STRICTLY SEPARATE person: " +
        "NEVER merge two speakers' employers, career histories, observations, or commitments." +
        "\n8. STRICT ACRONYM RULE: NEVER expand an acronym or abbreviation (such as NSC, NSE, EY, OXM, TCM, AE) " +
        "unless the exact full expansion is spoken aloud verbatim in the transcript." +
        "\n9. COMPLETE BULLETS & REAL ACTION ITEMS ONLY: NEVER emit a blank or dangling `- [ ]` checkbox with no text after it. " +
        "Include ONLY genuine FUTURE follow-up tasks to be done after the meeting (never past-tense events, personal impressions, or call-logistics notes such as 'Joined early', 'Was told...', or 'Finished questions').";

    private const string MapV51PromptTemplate =
        "Part {part_idx} of {total_parts} of a long meeting ({lang_name}, <= 240 words). Extract ONLY strictly verified grounded facts; omit uncertain items.\n" +
        "Never guess owners or unmentioned names. Preserve exact number qualifiers (target vs current, exception vs SLA, deadline type) and note ANY later reversal or unvoted status. No [T#]/[N#] tags.\n\n" +
        "### Observed Speakers\n" +
        "- Speaker label -> spoken name/role/company ONLY if explicitly spoken\n" +
        "### Superseded / Rejected Options\n" +
        "- Earlier option -> replaced/dropped\n" +
        "### Verified Facts & Exact Qualifiers\n" +
        "- Concrete values + exact qualifier\n" +
        "### Explicit Unconditional Agreements vs Pending Proposals\n" +
        "- Distinguish confirmed/chair-passed decisions vs unvoted/conditional proposals\n" +
        "### Action Items\n" +
        "- Future task + committed owner ONLY if explicitly accepted aloud (else unassigned)\n" +
        "### Open Questions & User Notes\n" +
        "- Unresolved items and grounding for user notes";

    private static readonly Dictionary<string, int> EnglishUnits =
        new(StringComparer.Ordinal)
        {
            ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4,
            ["five"] = 5, ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9,
            ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12, ["thirteen"] = 13, ["fourteen"] = 14,
            ["fifteen"] = 15, ["sixteen"] = 16, ["seventeen"] = 17, ["eighteen"] = 18, ["nineteen"] = 19,
        };

    private static readonly Dictionary<string, int> EnglishTens =
        new(StringComparer.Ordinal)
        {
            ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40, ["fifty"] = 50,
            ["sixty"] = 60, ["seventy"] = 70, ["eighty"] = 80, ["ninety"] = 90,
        };

    private static readonly Dictionary<string, double> UnitMultipliers =
        new(StringComparer.Ordinal)
        {
            ["k"] = 1_000,
            ["\u5343"] = 1_000,
            ["\u4E07"] = 10_000,
            ["m"] = 1_000_000,
            ["million"] = 1_000_000,
            ["\u043C\u043B\u043D"] = 1_000_000,
            ["\u043C"] = 1_000_000,
            ["milliard"] = 1_000_000_000,
        };

    private static readonly string[] TitlePrefixes =
        ["meeting title:", "title:", "meeting title - ", "title - "];

    private static readonly string[] SubtitlePrefixes =
    [
        "meeting subtitle:", "subtitle:", "meeting subheader:", "subheader:", "sub-header:",
        "meeting subtitle - ", "subtitle - ", "meeting subheader - ", "subheader - ",
    ];

    private static readonly (string Open, string Close)[] HeaderWrappers =
    [
        ("\"", "\""),
        ("\u201C", "\u201D"),
        ("\u201E", "\u201C"),
        ("\u00AB", "\u00BB"),
        ("'", "'"),
        ("**", "**"),
    ];

    private static readonly IReadOnlyDictionary<string, HashSet<string>> LatinStopwords =
        new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["en"] = new(StringComparer.Ordinal)
            {
                "the", "and", "that", "have", "for", "not", "with", "you", "this", "but",
                "from", "they", "will", "would", "there", "their", "what", "about", "which", "when",
            },
            ["es"] = new(StringComparer.Ordinal)
            {
                "el", "la", "los", "las", "que", "para", "con", "una", "por", "pero",
                "como", "esta", "este", "estos", "también", "nosotros", "cuando", "porque", "sobre", "tiene",
            },
            ["fr"] = new(StringComparer.Ordinal)
            {
                "le", "la", "les", "des", "une", "que", "pour", "avec", "dans", "pas",
                "nous", "vous", "mais", "sur", "est", "sont", "cette", "aussi", "quand", "donc",
            },
            ["de"] = new(StringComparer.Ordinal)
            {
                "der", "die", "das", "und", "ist", "nicht", "mit", "für", "auf", "eine",
                "ein", "wir", "sie", "aber", "auch", "noch", "nach", "oder", "wenn", "werden",
            },
            ["it"] = new(StringComparer.Ordinal)
            {
                "il", "la", "che", "per", "con", "una", "sono", "non", "abbiamo", "questo",
                "questa", "anche", "come", "quando", "perché", "siamo", "loro", "quindi", "tutto", "più",
            },
            ["pt"] = new(StringComparer.Ordinal)
            {
                "que", "para", "com", "uma", "não", "por", "mais", "como", "também", "você",
                "isso", "esta", "este", "quando", "porque", "muito", "sobre", "vamos", "estão", "fazer",
            },
            ["nl"] = new(StringComparer.Ordinal)
            {
                "het", "een", "van", "dat", "niet", "voor", "met", "zijn", "maar", "ook",
                "aan", "hebben", "deze", "onze", "worden", "naar", "moeten", "wat", "wanneer", "omdat",
            },
            ["pl"] = new(StringComparer.Ordinal)
            {
                "nie", "jest", "tak", "ale", "czy", "jak", "dla", "przez", "tego", "można",
                "będzie", "tylko", "jeszcze", "teraz", "bardzo", "wszystko", "kiedy", "ponieważ", "nasz", "mamy",
            },
        };

    // Source-generated regexes only (no RegexOptions.Compiled anywhere at runtime; EcoQoS-safe).
    [GeneratedRegex(@"^\[T\d+\]\s*", RegexOptions.Multiline, matchTimeoutMilliseconds: 5000)]
    private static partial Regex TPrefixRegex();

    [GeneratedRegex(@"\n(?=\[T\d+\])", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex TurnSplitRegex();

    [GeneratedRegex(@"\n\s*\n|\n(?=\[T\d+\])|\n(?=\[\d{1,3}:\d{2}(?::\d{2})?\])", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex ParaSplitRegex();

    [GeneratedRegex(@"^\[\d{1,3}:\d{2}(?::\d{2})?\]\s*", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex LeadingClockPrefixRegex();

    [GeneratedRegex(@"^\[T(\d+)\]\s*(.*)$", RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex LeadingTagRegex();

    [GeneratedRegex(@"^([^:\n]{1,64}):\s*(.*)$", RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex SpeakerLineRegex();

    [GeneratedRegex(@"^Speaker\s+(\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex GenericSpeakerNumberRegex();

    [GeneratedRegex(@"^[\s.,!?;:\-\u2014\u2026'\""]+$", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex PunctOnlyRegex();

    [GeneratedRegex(@"^[\s.,!?;:\-\u2014\u2026\""]+|[\s.,!?;:\-\u2014\u2026\""]+$", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex EdgePunctRegex();

    [GeneratedRegex(@"^\[N(\d+)\]\s*(.*)$", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex LeadingNoteRegex();

    [GeneratedRegex(@"<think>.*?</think>\s*", RegexOptions.Singleline, matchTimeoutMilliseconds: 5000)]
    private static partial Regex ThinkBlockRegex();

    [GeneratedRegex(@"<\|?thought\|?>.*?<channel\|>\s*", RegexOptions.Singleline, matchTimeoutMilliseconds: 5000)]
    private static partial Regex ChannelThinkRegex();

    [GeneratedRegex(@"^(\s*[-*]\s+)\[[xX]\]\s+", RegexOptions.Multiline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex CheckboxDoneRegex();

    [GeneratedRegex(@"^\s*(?:[-*+]\s*)?\[[ xX]?\]\s*$", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex EmptyCheckboxLineRegex();

    [GeneratedRegex(
        @"^(?:[-*]\s*(?:\[[ xX]\]\s*)?)?(?:no\s+(?:firm|final|explicit|concrete|new|open|unresolved)?\s*(?:decisions?|votes?|agreements?|action\s+items?|tasks?|follow[- ]ups?|questions?)\b.*|none(?:\s+(?:recorded|noted|mentioned|identified|agreed|assigned|found))?\.?|n/?a\.?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 2000)]
    private static partial Regex EmptyNegativeSectionBodyRegex();

    [GeneratedRegex(
        @"^No\s+(?:firm|final|explicit)\s+decisions?\s+(?:exists?|were\s+(?:made|recorded)|appear)[^.\n]*\.\s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 2000)]
    private static partial Regex LeadingOverviewNoDecisionRegex();

    [GeneratedRegex(@"^(\s*[-*]\s+)\[[ xX]\]\s+", RegexOptions.Multiline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex InlineCheckboxPrefixRegex();

    [GeneratedRegex(@"\d+(?:[.,\s]\d{3})*(?:[.,]\d+)?", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex NumTokenRegex();

    [GeneratedRegex(@"^\d+\.\s+", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ListNumPrefixRegex();

    [GeneratedRegex(@"^\[N\d+\]\s*(?:[-*]\s*(?:\[[ xX]\]\s*)?)?", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex NotePrefixRegex();

    [GeneratedRegex(@"(\d)\s*\u043A(?![\u0430-\u044F\u0451a-z])", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex CyrillicKRegex();

    [GeneratedRegex(@"(?<=\d)[,\s](?=\d{3}\b)", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex ThousandCommaSpaceRegex();

    [GeneratedRegex(@"(?<=\d)\.(?=\d{3}\b)", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex EuroThousandDotRegex();

    [GeneratedRegex(@"(?<=\d),(?=\d+\b)", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex EuroDecimalCommaRegex();

    [GeneratedRegex(@"\b(\d+)\.0+\b", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex TrailingZeroWholeRegex();

    [GeneratedRegex(@"\b(\d+\.\d*[1-9])0+\b", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex TrailingZeroFracRegex();

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*(k|\u5343|\u4E07|m|million|milliard|\u043C\u043B\u043D|\u043C)\b", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex UnitExpansionRegex();

    [GeneratedRegex(@"[a-z]+|\d+(?:\.\d+)?", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex EnglishWordTokenRegex();

    [GeneratedRegex(@"^\d+\.\d{1,2}$", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex TwoDecimalsRegex();

    [GeneratedRegex(@"^0\d+$", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex LeadingZeroDigitsRegex();

    [GeneratedRegex(@"^\d+$", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DigitsOnlyRegex();

    [GeneratedRegex(@"\d+(?:[.,/:-]\d+)*", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex NoteNumberAnchorRegex();

    [GeneratedRegex(@"\n{3,}", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex TripleNewlineRegex();

    [GeneratedRegex(@"\bok\b", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex OkWordRegex();

    [GeneratedRegex(@"\b\u043E\u043A\b", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex CyrillicOkWordRegex();

    [GeneratedRegex(@"todo:\s*na", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex TodoNaRegex();

    [GeneratedRegex(@"\p{L}+", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex LatinWordRegex();

    // MARK: - Language & token estimators

    public static string DetectLanguageCode(string transcript, string? callerLanguageCode = null)
    {
        var explicitCode = NormalizeLanguageCode(callerLanguageCode);
        if (explicitCode is not null)
        {
            return explicitCode;
        }

        if (string.IsNullOrWhiteSpace(transcript))
        {
            return "en";
        }

        var sample = transcript.Length <= 20_000 ? transcript : transcript[..20_000];
        int hangul = 0, kana = 0, cjk = 0, devanagari = 0, arabic = 0, hebrew = 0, thai = 0, greek = 0, cyrillic = 0, ukSpecific = 0, latin = 0;

        foreach (var ch in sample)
        {
            if (ch is (>= '\uAC00' and <= '\uD7AF') or (>= '\u1100' and <= '\u11FF') or (>= '\u3130' and <= '\u318F'))
            {
                hangul++;
            }
            else if (ch is (>= '\u3040' and <= '\u309F') or (>= '\u30A0' and <= '\u30FF'))
            {
                kana++;
            }
            else if (ch is (>= '\u4E00' and <= '\u9FFF') or (>= '\u3400' and <= '\u4DBF'))
            {
                cjk++;
            }
            else if (ch is >= '\u0900' and <= '\u097F')
            {
                devanagari++;
            }
            else if (ch is >= '\u0600' and <= '\u06FF')
            {
                arabic++;
            }
            else if (ch is >= '\u0590' and <= '\u05FF')
            {
                hebrew++;
            }
            else if (ch is >= '\u0E00' and <= '\u0E7F')
            {
                thai++;
            }
            else if (ch is >= '\u0370' and <= '\u03FF')
            {
                greek++;
            }
            else if (ch is >= '\u0400' and <= '\u04FF')
            {
                cyrillic++;
                if (ch is '\u0456' or '\u0406' or '\u0457' or '\u0407' or '\u0454' or '\u0404' or '\u0491' or '\u0490')
                {
                    ukSpecific++;
                }
            }
            else if (char.IsLetter(ch))
            {
                latin++;
            }
        }

        var maxNonLatin = Math.Max(
            Math.Max(Math.Max(hangul, kana + cjk), Math.Max(devanagari, arabic)),
            Math.Max(Math.Max(hebrew, thai), Math.Max(greek, cyrillic)));
        if (maxNonLatin >= 6 && maxNonLatin * 3 >= latin)
        {
            if (hangul == maxNonLatin) return "ko";
            if (kana + cjk == maxNonLatin) return kana >= 3 ? "ja" : "zh";
            if (devanagari == maxNonLatin) return "hi";
            if (cyrillic == maxNonLatin) return ukSpecific >= 2 ? "uk" : "ru";
            if (arabic == maxNonLatin) return "ar";
            if (hebrew == maxNonLatin) return "he";
            if (thai == maxNonLatin) return "th";
            if (greek == maxNonLatin) return "el";
        }

        return DetectLatinLanguage(sample);
    }

    public static string? NormalizeLanguageCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim().Replace('_', '-').ToLowerInvariant();
        if (trimmed is LanguageCatalog.AutomaticCode or "automatic")
        {
            return null;
        }

        if (string.Equals(trimmed, "hinglish", StringComparison.Ordinal))
        {
            return "hinglish";
        }

        if (LanguageCatalog.TryGetEntry(trimmed, out var entry))
        {
            return entry.LockCode switch
            {
                "yue" => "zh",
                "nb" or "nn" => "no",
                var code => code,
            };
        }

        var dash = trimmed.IndexOf('-');
        var baseCode = dash > 0 ? trimmed[..dash] : trimmed;
        return baseCode switch
        {
            "yue" => "zh",
            "nb" or "nn" => "no",
            _ when baseCode.Length >= 2 && baseCode.Length <= 8 && baseCode.All(char.IsAsciiLetter) => baseCode,
            _ => null,
        };
    }

    public static string ResolveLanguageName(string? code)
    {
        var normalized = string.IsNullOrWhiteSpace(code) ? "en" : code.Trim().ToLowerInvariant();
        if (LanguageNames.TryGetValue(normalized, out var known))
        {
            return known;
        }

        if (LanguageCatalog.TryGetEntry(normalized, out var entry) && !string.IsNullOrWhiteSpace(entry.EnglishName))
        {
            return entry.EnglishName;
        }

        try
        {
            var culture = CultureInfo.GetCultureInfo(normalized);
            var englishName = culture.IsNeutralCulture ? culture.EnglishName : culture.Parent.EnglishName;
            if (!string.IsNullOrWhiteSpace(englishName))
            {
                var paren = englishName.IndexOf(" (", StringComparison.Ordinal);
                return paren > 0 ? englishName[..paren] : englishName;
            }
        }
        catch (CultureNotFoundException)
        {
        }

        return string.IsNullOrWhiteSpace(code) ? "English" : code.Trim();
    }

    private static string DetectLatinLanguage(string sample)
    {
        var scores = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var lang in LatinStopwords.Keys)
        {
            scores[lang] = 0;
        }

        foreach (Match match in LatinWordRegex().Matches(sample.ToLowerInvariant()))
        {
            var word = match.Value;
            foreach (var (lang, stopwords) in LatinStopwords)
            {
                if (stopwords.Contains(word))
                {
                    scores[lang] += 2;
                }
            }
        }

        foreach (var ch in sample)
        {
            switch (ch)
            {
                case '\u00DF': // German sharp s
                    scores["de"] += 3;
                    break;
                case '\u00E4' or '\u00F6' or '\u00FC' or '\u00C4' or '\u00D6' or '\u00DC':
                    scores["de"] += 1;
                    break;
                case '\u00F1' or '\u00D1' or '\u00BF' or '\u00A1':
                    scores["es"] += 3;
                    break;
                case '\u00E3' or '\u00F5' or '\u00C3' or '\u00D5':
                    scores["pt"] += 3;
                    break;
                case '\u0142' or '\u0141' or '\u0105' or '\u0119' or '\u015B' or '\u017A' or '\u017C' or '\u0107' or '\u0144':
                    scores["pl"] += 3;
                    break;
                case '\u00E8' or '\u00EA' or '\u0153' or '\u00E7':
                    scores["fr"] += 1;
                    break;
            }
        }

        var enScore = scores["en"];
        var bestLang = "en";
        var bestScore = enScore;
        foreach (var (lang, score) in scores)
        {
            if (string.Equals(lang, "en", StringComparison.Ordinal))
            {
                continue;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestLang = lang;
            }
        }

        return bestLang != "en" && bestScore >= 4 && bestScore >= enScore + 2
            ? bestLang
            : "en";
    }

    public static int EstimateTallyTokens(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        int asciiC = 0, digits = 0, latin = 0, other = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var cp = rune.Value;
            if (cp is >= 0x30 and <= 0x39)
            {
                digits++;
            }
            else if (cp < 0x80)
            {
                asciiC++;
            }
            else if (cp < 0x250)
            {
                latin++;
            }
            else
            {
                other++;
            }
        }

        return (asciiC + 2) / 3 + digits + (latin + 1) / 2 + other;
    }

    public static int EstimateGemmaTokens(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return 0;
        }

        var asciiChars = 0;
        var total = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            total++;
            if (rune.Value < 128)
            {
                asciiChars++;
            }
        }

        var nonAscii = total - asciiChars;
        return (int)(asciiChars / 3.6 + nonAscii / 1.35) + 16;
    }

    // MARK: - Transcript / notes normalization & chunking

    public static string FormatTurnsForRecipe(
        IReadOnlyList<MeetingTranscriptTurn> turns,
        IReadOnlyDictionary<int, string>? speakerNames = null)
    {
        ArgumentNullException.ThrowIfNull(turns);
        if (turns.Count == 0)
        {
            return string.Empty;
        }

        var lines = new List<string>(turns.Count);
        foreach (var turn in turns)
        {
            var text = turn.Text?.Trim();
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            string speaker;
            if (turn.Voice == SpeakerTurn.Both)
            {
                speaker = "Both";
            }
            else if (turn.Track == MeetingTrackKind.Microphone &&
                     (turn.Voice is null || turn.Voice == MeetingSpeakerLabel.You))
            {
                // Keep "You" for the user's microphone lines so v5.2m self-identity holds.
                speaker = "You";
            }
            else if (turn.Voice is { } voice &&
                     speakerNames is not null &&
                     speakerNames.TryGetValue(voice, out var typedName) &&
                     !string.IsNullOrWhiteSpace(typedName))
            {
                speaker = typedName.Trim();
            }
            else if (turn.Voice is { } numericVoice)
            {
                speaker = string.Create(CultureInfo.InvariantCulture, $"Speaker {numericVoice}");
            }
            else
            {
                speaker = turn.Track.SpeakerLabel();
            }

            lines.Add($"{speaker}: {text}");
        }

        return string.Join('\n', lines);
    }

    private static bool IsBackchannelNoise(string body)
    {
        var trimmed = body.Trim();
        if (trimmed.Length == 0 || PunctOnlyRegex().IsMatch(trimmed))
        {
            return true;
        }

        var norm = EdgePunctRegex().Replace(trimmed, string.Empty).ToLowerInvariant();
        if (BackchannelNoise.Contains(norm))
        {
            return true;
        }

        var withoutLeadingQuote = norm.TrimStart('\'');
        return BackchannelNoise.Contains(withoutLeadingQuote);
    }

    public static string EnsureTaggedTurns(
        string transcript,
        IReadOnlyDictionary<int, string>? speakerNames = null)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        var normalizedNewlines = transcript
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        if (normalizedNewlines.Length == 0)
        {
            return string.Empty;
        }

        string? typedSelfName = null;
        if (speakerNames is not null &&
            speakerNames.TryGetValue(MeetingSpeakerLabel.You, out var selfRaw) &&
            !string.IsNullOrWhiteSpace(selfRaw))
        {
            var candidate = selfRaw.Trim();
            var sharedWithOtherSpeaker = speakerNames.Any(pair =>
                pair.Key != MeetingSpeakerLabel.You &&
                string.Equals(pair.Value?.Trim(), candidate, StringComparison.OrdinalIgnoreCase));
            if (!sharedWithOtherSpeaker)
            {
                typedSelfName = candidate;
            }
        }

        var paragraphs = ParaSplitRegex()
            .Split(normalizedNewlines)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToArray();

        var kept = new List<(int Tid, string Spk, string Body)>(paragraphs.Length);
        for (var idx = 0; idx < paragraphs.Length; idx++)
        {
            var paragraph = paragraphs[idx];
            int tid;
            string rest;
            var tagMatch = LeadingTagRegex().Match(paragraph);
            if (tagMatch.Success && int.TryParse(tagMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTid))
            {
                tid = parsedTid;
                rest = tagMatch.Groups[2].Value.Trim();
            }
            else
            {
                tid = idx + 1;
                rest = paragraph;
            }

            // Strip Windows transcript clock prefixes like "[00:00] You: hello" before speaker parsing.
            rest = LeadingClockPrefixRegex().Replace(rest, string.Empty).TrimStart();

            string spk;
            string body;
            var speakerMatch = SpeakerLineRegex().Match(rest);
            if (speakerMatch.Success)
            {
                spk = NormalizeSpeakerLabel(speakerMatch.Groups[1].Value.Trim(), speakerNames, typedSelfName);
                body = speakerMatch.Groups[2].Value.Trim();
            }
            else
            {
                spk = string.Empty;
                body = rest;
            }

            if (IsBackchannelNoise(body))
            {
                continue;
            }

            kept.Add((tid, spk, body));
        }

        var merged = new List<(int Tid, string Spk, string Body)>(kept.Count);
        var i = 0;
        while (i < kept.Count)
        {
            var (tid, spk, body) = kept[i];
            if (merged.Count > 0 &&
                spk.Length > 0 &&
                string.Equals(merged[^1].Spk, spk, StringComparison.Ordinal) &&
                merged[^1].Body.Length + 1 + body.Length <= 900)
            {
                merged[^1] = (merged[^1].Tid, merged[^1].Spk, merged[^1].Body + " " + body);
                i++;
                continue;
            }

            if (merged.Count > 0 && merged[^1].Spk.Length > 0)
            {
                var prevBodyTrimmed = merged[^1].Body.Trim();
                var lastChar = prevBodyTrimmed.Length > 0 ? prevBodyTrimmed[^1] : '\0';
                var prevEndsSentence = lastChar is '.' or '?' or '!';
                var wordCount = body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
                if (!prevEndsSentence &&
                    wordCount <= 3 &&
                    i + 1 < kept.Count &&
                    string.Equals(kept[i + 1].Spk, merged[^1].Spk, StringComparison.Ordinal) &&
                    merged[^1].Body.Length + 1 + kept[i + 1].Body.Length <= 900)
                {
                    merged[^1] = (merged[^1].Tid, merged[^1].Spk, merged[^1].Body + " " + kept[i + 1].Body);
                    merged.Add((tid, spk, body));
                    i += 2;
                    continue;
                }
            }

            merged.Add((tid, spk, body));
            i++;
        }

        return string.Join(
            '\n',
            merged.Select(item =>
                item.Spk.Length == 0
                    ? string.Create(CultureInfo.InvariantCulture, $"[T{item.Tid}] {item.Body}")
                    : string.Create(CultureInfo.InvariantCulture, $"[T{item.Tid}] {item.Spk}: {item.Body}")));
    }

    private static string NormalizeSpeakerLabel(
        string rawLabel,
        IReadOnlyDictionary<int, string>? speakerNames,
        string? typedSelfName)
    {
        if (typedSelfName is not null &&
            string.Equals(rawLabel, typedSelfName, StringComparison.OrdinalIgnoreCase))
        {
            return "You";
        }

        if (speakerNames is null || speakerNames.Count == 0)
        {
            return rawLabel;
        }

        var genericMatch = GenericSpeakerNumberRegex().Match(rawLabel);
        if (genericMatch.Success &&
            int.TryParse(genericMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var voice) &&
            speakerNames.TryGetValue(voice, out var mapped) &&
            !string.IsNullOrWhiteSpace(mapped))
        {
            return mapped.Trim();
        }

        return rawLabel;
    }

    public static string EnsureTaggedNotes(string notes)
    {
        ArgumentNullException.ThrowIfNull(notes);
        var normalizedNewlines = notes
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        if (normalizedNewlines.Length == 0)
        {
            return string.Empty;
        }

        var lines = normalizedNewlines
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToArray();

        return string.Join(
            '\n',
            lines.Select((line, index) =>
                LeadingNoteRegex().IsMatch(line)
                    ? line
                    : string.Create(CultureInfo.InvariantCulture, $"[N{index + 1}] {line}")));
    }

    public static string StripTurnPrefixes(string taggedTranscript)
    {
        ArgumentNullException.ThrowIfNull(taggedTranscript);
        return TPrefixRegex().Replace(taggedTranscript, string.Empty).Trim();
    }

    private static List<string> SplitTurns(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return [];
        }

        return TurnSplitRegex()
            .Split(trimmed)
            .Select(turn => turn.Trim())
            .Where(turn => turn.Length > 0)
            .ToList();
    }

    public static IReadOnlyList<string> ChunkTaggedTurns(
        string taggedTranscript,
        int chunkTokenBudget,
        int overlapTurns = 1)
    {
        ArgumentNullException.ThrowIfNull(taggedTranscript);
        var turns = SplitTurns(taggedTranscript);
        if (turns.Count == 0)
        {
            return [];
        }

        if (EstimateTallyTokens(taggedTranscript) <= chunkTokenBudget)
        {
            return [taggedTranscript];
        }

        var chunks = new List<string>();
        var i = 0;
        while (i < turns.Count)
        {
            var current = new List<string>();
            var currentTokens = 0;
            var j = i;
            while (j < turns.Count)
            {
                var turnTokens = EstimateTallyTokens(turns[j]) + 1;
                if (current.Count > 0 && currentTokens + turnTokens > chunkTokenBudget)
                {
                    break;
                }

                current.Add(turns[j]);
                currentTokens += turnTokens;
                j++;
            }

            chunks.Add(string.Join('\n', current));
            if (j >= turns.Count)
            {
                break;
            }

            i = Math.Max(i + 1, j - overlapTurns);
        }

        return chunks;
    }

    public static (string Left, string Right)? SplitChunkInHalf(string chunkText)
    {
        ArgumentNullException.ThrowIfNull(chunkText);
        var turns = SplitTurns(chunkText);
        if (turns.Count >= 2)
        {
            var costs = turns.Select(EstimateTallyTokens).ToArray();
            var target = costs.Sum() / 2.0;
            var acc = 0;
            var mid = 1;
            for (var k = 1; k < turns.Count; k++)
            {
                acc += costs[k - 1];
                mid = k;
                if (acc >= target)
                {
                    break;
                }
            }

            return (
                string.Join('\n', turns.Take(mid)),
                string.Join('\n', turns.Skip(mid)));
        }

        var words = chunkText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 20)
        {
            var mid = words.Length / 2;
            return (
                string.Join(' ', words.Take(mid)),
                string.Join(' ', words.Skip(mid)));
        }

        return null;
    }

    // MARK: - Grounded calendar facts, speaker metadata & custom vocabulary

    public static string FormatVocabularyHint(IReadOnlyList<CustomWordEntry>? words)
    {
        if (words is null || words.Count == 0)
        {
            return string.Empty;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var picked = new List<string>();
        var charCount = 0;
        foreach (var word in words)
        {
            var preferredCategory = word.Category is WordCategory.Brand
                or WordCategory.Person
                or WordCategory.Acronym
                or WordCategory.Domain;
            if (!preferredCategory && word.Origin != CustomWordOrigin.User)
            {
                continue;
            }

            var canonical = word.Replacement.Trim();
            if (canonical.Length < 2)
            {
                continue;
            }

            if (!seen.Add(canonical))
            {
                continue;
            }

            var added = picked.Count == 0 ? canonical.Length : canonical.Length + 2;
            if (charCount + added > 280 || picked.Count >= 35)
            {
                break;
            }

            picked.Add(canonical);
            charCount += added;
        }

        return string.Join(", ", picked);
    }

    public static string BuildFactsBlock(
        EgMSummaryPromptFacts? facts,
        string? callWithLine = null,
        IReadOnlyList<MeetingCallParty>? callParties = null,
        string? userName = null,
        string? userContext = null,
        IReadOnlyDictionary<int, string>? speakerNames = null,
        TimeZoneInfo? timeZone = null)
    {
        var effectiveUserName = FirstNonEmpty(
            userName,
            facts?.UserName,
            speakerNames is not null && speakerNames.TryGetValue(MeetingSpeakerLabel.You, out var selfLabel)
                ? selfLabel
                : null);
        var effectiveUserContext = FirstNonEmpty(userContext, facts?.UserContext);
        var effectiveCallWith = ResolveCallWithNames(callWithLine, callParties, facts?.CallPartyNames);

        if (facts is null &&
            effectiveUserName is null &&
            effectiveUserContext is null &&
            effectiveCallWith is null)
        {
            return string.Empty;
        }

        var head = new List<string>
        {
            "Meeting facts (from the user's calendar and the app, not from the conversation):",
        };

        if (facts is not null)
        {
            var tz = timeZone ?? TimeZoneInfo.Local;
            var localStart = TimeZoneInfo.ConvertTime(facts.StartedAt, tz);
            var started = $"Started: {localStart.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}";
            if (facts.RecordedDurationMs > 0)
            {
                var minutes = Math.Max(1L, (facts.RecordedDurationMs + 30_000L) / 60_000L);
                started += string.Create(CultureInfo.InvariantCulture, $", recorded {minutes} minute{(minutes == 1 ? string.Empty : "s")}");
            }

            if (facts.ScheduledDurationMinutes is { } scheduled and > 0)
            {
                started += string.Create(CultureInfo.InvariantCulture, $", scheduled {scheduled} minute{(scheduled == 1 ? string.Empty : "s")}");
            }

            head.Add(started);
            if (!string.IsNullOrWhiteSpace(facts.CallAppName))
            {
                head.Add($"Call app: {facts.CallAppName.Trim()}");
            }
        }

        if (effectiveCallWith is not null)
        {
            head.Add($"Call with: {effectiveCallWith}");
        }

        if (facts is not null && !string.IsNullOrWhiteSpace(facts.CalendarTitle))
        {
            head.Add($"Calendar event: {Clip(facts.CalendarTitle.Trim(), 200)}");
        }

        if (effectiveUserName is not null ||
            !string.IsNullOrWhiteSpace(facts?.SelfEmailDomain) ||
            facts?.SelfIsOrganizer == true)
        {
            var selfMarks = new List<string>();
            if (!string.IsNullOrWhiteSpace(facts?.SelfEmailDomain))
            {
                selfMarks.Add(facts.SelfEmailDomain.Trim());
            }

            if (facts?.SelfIsOrganizer == true)
            {
                selfMarks.Add("organizer");
            }

            var nameBase = effectiveUserName is not null ? Clip(effectiveUserName, 80) : "you, the user";
            var identity = selfMarks.Count == 0
                ? nameBase
                : $"{nameBase} ({string.Join(", ", selfMarks)})";
            head.Add($"About you: {identity}");
        }

        if (effectiveUserContext is not null)
        {
            head.Add($"Optional work profile (ignore completely unless corroborated by this conversation): {Clip(effectiveUserContext, 160)}");
        }

        var people = facts?.Participants?.Select(FormatParticipant).ToArray() ?? [];
        if (people.Length == 0)
        {
            return string.Join('\n', head);
        }

        var named = Math.Min(people.Length, FactsMaxPeople);
        while (true)
        {
            var listed = people.Take(named).ToList();
            var more = people.Length - listed.Count;
            if (more > 0)
            {
                listed.Add(named == 0
                    ? string.Create(CultureInfo.InvariantCulture, $"{more} people")
                    : string.Create(CultureInfo.InvariantCulture, $"and {more} more"));
            }

            var block = string.Join('\n', head.Append("Invited: " + string.Join(", ", listed)));
            if (block.Length <= FactsMaxCharacters || named == 0)
            {
                return block;
            }

            named--;
        }
    }

    private static string? ResolveCallWithNames(
        string? callWithLine,
        IReadOnlyList<MeetingCallParty>? callParties,
        IReadOnlyList<string>? factCallPartyNames)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddName(string? candidate)
        {
            var clean = MeetingCallerFormatter.CleanLabel(candidate);
            if (clean is null || MeetingCallerFormatter.LooksLikePhoneNumber(clean))
            {
                return;
            }

            if (clean.Length > MeetingCallerFormatter.MaxSummaryNameLength)
            {
                clean = clean[..MeetingCallerFormatter.MaxSummaryNameLength].TrimEnd();
            }

            if (clean.Length > 0 && seen.Add(clean) && names.Count < MeetingCallerFormatter.MaxSummaryNames)
            {
                names.Add(clean);
            }
        }

        if (!string.IsNullOrWhiteSpace(callWithLine))
        {
            var trimmed = callWithLine.Trim();
            if (trimmed.StartsWith("Call with:", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed["Call with:".Length..].Trim();
            }

            foreach (var part in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                AddName(part);
            }
        }

        if (callParties is not null)
        {
            foreach (var party in MeetingCallerFormatter.NormalizeParties(callParties))
            {
                AddName(party.Name);
            }
        }

        if (factCallPartyNames is not null)
        {
            foreach (var name in factCallPartyNames)
            {
                AddName(name);
            }
        }

        return names.Count == 0 ? null : string.Join(", ", names);
    }

    private static string FormatParticipant(EgMSummaryParticipant person)
    {
        if (person.IsSelf)
        {
            return person.Declined ? "you, the user (declined)" : "you, the user";
        }

        var label = Clip((person.Name ?? person.Email ?? string.Empty).Trim(), 80);
        var marks = new List<string>();
        if (person.Name is not null && !string.IsNullOrWhiteSpace(person.EmailDomain))
        {
            marks.Add(person.EmailDomain.Trim());
        }

        if (person.IsOrganizer)
        {
            marks.Add("organizer");
        }

        if (person.Declined)
        {
            marks.Add("declined");
        }

        return marks.Count == 0 ? label : $"{label} ({string.Join(", ", marks)})";
    }

    private static string Clip(string text, int limit) =>
        text.Length <= limit ? text : string.Concat(text.AsSpan(0, Math.Max(0, limit - 1)), "\u2026");

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }

    private sealed class ParsedFacts
    {
        public string StartedLine = string.Empty;
        public string CallApp = string.Empty;
        public string CallWith = string.Empty;
        public string CalendarTitle = string.Empty;
        public string AboutYou = string.Empty;
        public string WorkProfile = string.Empty;
        public string RawInvited = string.Empty;
    }

    private static ParsedFacts ParseFactsBlock(string rawFacts)
    {
        var parsed = new ParsedFacts();
        if (string.IsNullOrWhiteSpace(rawFacts))
        {
            return parsed;
        }

        var normalized = rawFacts.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        foreach (var rawLine in normalized.Split('\n'))
        {
            var s = rawLine.Trim();
            if (s.StartsWith("Started:", StringComparison.Ordinal))
            {
                var rest = s["Started:".Length..].Trim();
                parsed.StartedLine = FormatStartedWithWeekday(rest);
            }
            else if (s.StartsWith("Call app:", StringComparison.Ordinal))
            {
                var app = s["Call app:".Length..].Trim();
                if (app.Length > 0) parsed.CallApp = app;
            }
            else if (s.StartsWith("Call with:", StringComparison.Ordinal))
            {
                var party = s["Call with:".Length..].Trim();
                if (party.Length > 0) parsed.CallWith = party;
            }
            else if (s.StartsWith("Calendar event:", StringComparison.Ordinal))
            {
                var title = s["Calendar event:".Length..].Trim();
                if (title.Length > 0) parsed.CalendarTitle = title;
            }
            else if (s.StartsWith("About you:", StringComparison.Ordinal))
            {
                var about = s["About you:".Length..].Trim();
                if (about.Length > 0) parsed.AboutYou = about;
            }
            else if (s.StartsWith("Optional work profile", StringComparison.Ordinal))
            {
                var colon = s.IndexOf(':');
                if (colon >= 0)
                {
                    var profile = s[(colon + 1)..].Trim();
                    if (profile.Length > 0) parsed.WorkProfile = profile;
                }
            }
            else if (s.StartsWith("Invited:", StringComparison.Ordinal))
            {
                var invited = s["Invited:".Length..].Trim();
                if (invited.Length > 0) parsed.RawInvited = invited;
            }
        }

        return parsed;
    }

    private static string FormatStartedWithWeekday(string startedBody)
    {
        if (startedBody.Length < 16)
        {
            return startedBody;
        }

        var prefix16 = startedBody[..16];
        if (!DateTime.TryParseExact(
                prefix16,
                "yyyy-MM-dd HH:mm",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date))
        {
            return startedBody;
        }

        return $"{date.ToString("dddd", CultureInfo.InvariantCulture)}, {startedBody}";
    }

    private static List<string> CollectSpeakerLabels(string cleanTx)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<string>();
        foreach (var raw in cleanTx.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var match = SpeakerLineRegex().Match(line);
            if (!match.Success)
            {
                continue;
            }

            var label = match.Groups[1].Value.Trim();
            if (label.Length == 0 || label.Length > 48)
            {
                continue;
            }

            if (seen.Add(label))
            {
                ordered.Add(label);
                if (ordered.Count >= 25)
                {
                    break;
                }
            }
        }

        return ordered;
    }

    public static string RenderGroundedFactsBlock(
        string rawFacts,
        string cleanTx,
        string customVocabularyHint = "")
    {
        ArgumentNullException.ThrowIfNull(rawFacts);
        ArgumentNullException.ThrowIfNull(cleanTx);

        var parsed = ParseFactsBlock(rawFacts);
        var lines = new List<string>
        {
            "Meeting facts & metadata (use to spell names, companies, roles, and dates accurately, and to identify 'You' vs other speakers; NEVER claim an unmentioned invitee spoke):",
        };

        if (parsed.StartedLine.Length > 0) lines.Add($"Started: {parsed.StartedLine}");
        if (parsed.CallApp.Length > 0) lines.Add($"Call app: {parsed.CallApp}");
        if (parsed.CallWith.Length > 0)
        {
            lines.Add($"Call with (the other party on this phone call): {parsed.CallWith}");
        }

        if (parsed.CalendarTitle.Length > 0)
        {
            var t = parsed.CalendarTitle.Length > 200
                ? parsed.CalendarTitle[..199] + "..."
                : parsed.CalendarTitle;
            lines.Add($"Calendar event: {t}");
        }

        if (parsed.AboutYou.Length > 0)
        {
            lines.Add($"About you ('You' in transcript & personal notes): {parsed.AboutYou}");
        }

        if (parsed.WorkProfile.Length > 0)
        {
            lines.Add($"Optional day-job profile (IGNORE completely on personal or unrelated calls without corroborating evidence): {parsed.WorkProfile}");
        }

        if (parsed.RawInvited.Length > 0)
        {
            lines.Add($"Calendar invitees: {parsed.RawInvited}");
        }

        var speakers = CollectSpeakerLabels(cleanTx);
        if (speakers.Count > 0)
        {
            var hasYou = speakers.Any(s => string.Equals(s, "You", StringComparison.OrdinalIgnoreCase));
            var others = speakers.Where(s => !string.Equals(s, "You", StringComparison.OrdinalIgnoreCase)).ToArray();
            var mapParts = new List<string>();
            if (hasYou)
            {
                mapParts.Add("'You' = the user reading this summary (ALWAYS write 'You'/'your', never the user's own name in third person, never 'the interviewer'/'the host'/'the user')");
            }

            if (others.Length > 0)
            {
                mapParts.Add($"Other speaker(s) on call: {string.Join(", ", others)}");
            }

            if (mapParts.Count > 0)
            {
                lines.Add("Transcript speaker map: " + string.Join("; ", mapParts));
            }
        }

        var vocab = customVocabularyHint.Trim();
        if (vocab.Length > 0)
        {
            lines.Add($"Preferred spellings from user's dictionary (apply ONLY if those terms were spoken in the call): {vocab}");
        }

        if (lines.Count == 1)
        {
            return string.Empty;
        }

        var joined = string.Join('\n', lines);
        return joined.Length <= RenderedFactsMaxCharacters
            ? joined
            : joined[..RenderedFactsMaxCharacters];
    }

    // MARK: - Prompts (v5.2m)

    private static string ExtractEndingWindow(string cleanTx, int maxTokens = 2000)
    {
        var lines = cleanTx
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .ToArray();
        if (lines.Length <= 8)
        {
            return string.Empty;
        }

        var targetLines = Math.Max(8, lines.Length / 5);
        var selected = new List<string>();
        var tokSum = 0;
        for (var i = lines.Length - 1; i >= Math.Max(0, lines.Length - targetLines); i--)
        {
            var line = lines[i];
            var lineTokens = EstimateGemmaTokens(line);
            if (tokSum + lineTokens > maxTokens && selected.Count > 0)
            {
                break;
            }

            selected.Add(line);
            tokSum += lineTokens;
        }

        selected.Reverse();
        return string.Join('\n', selected);
    }

    private static string TemplateHeadingList(EgMSummaryTemplateSpec template) =>
        string.Join(", ", template.MarkdownHeadings.Select(h => $"`{h}`"));

    private static string TemplateFocusSuffix(EgMSummaryTemplateSpec? template)
    {
        if (template is null || string.IsNullOrWhiteSpace(template.Guidance))
        {
            return string.Empty;
        }

        return $"\nTEMPLATE FOCUS ({template.Name}, subordinate to rules 1-9 above): {template.Guidance}";
    }

    private static string HeaderSubtitleInstruction(string languagePhrase) =>
        $"Start with 2 lines {languagePhrase} (keep labels in English): " +
        "\"Title: \" (call type and who/client if known, e.g. \"Therapy with Edward\"; no dates) and " +
        "\"Subtitle: \" (1-2 sentence takeaway on what was discussed, decided, or planned).";

    private static string HeaderSubtitleRule(string langName) =>
        HeaderSubtitleInstruction($"in pure {langName} native script") +
        " Make Title: immediately recognizable as call kind plus verified person/client (for example 'Therapy with Edward', 'Internal EY Sync with Olivia', 'NewtonX Interview with Bryan', 'Release Check-in with Sam'; if solo or unnamed, use call kind + topic; NEVER invent names or guess 'Speaker 1'; no dates). " +
        "Make Subtitle: 1 to 2 crisp, fact-first plain sentences (~12 to 28 words, <= 200 chars, NO bullets, NO [T#]/[N#] tags, NO unverified numbers, do NOT repeat Title) summarizing what was discussed, decided, or planned.";

    public static string BuildV52mSystemPrompt(
        string langCode,
        bool hasNotes,
        EgMSummaryTemplateSpec? template = null)
    {
        var langName = ResolveLanguageName(langCode);
        var actionHeadingLabel = template is not null
            ? (template.ActionSectionTitle is { Length: > 0 } actionTitle ? $"`## {actionTitle}`" : "a future-tasks section")
            : "`## Action items`";
        var observationTarget = template is null ? "`## Key points`" : "the matching topic section";

        var notesClause = hasNotes
            ? $"USER NOTES PROTECTION & CLASSIFICATION: 'User's personal notes' were typed by You in first person ('I', 'me', 'my', or short subjectless lines). Preserve EVERY substantive note item accurately, keeping exact numbers, status ('[ ]' open vs '[x]' done, NEVER emit '[x]' unless '[x]' appears in [N#]), and gating conditions (e.g., 'finance ok', 'no commit'). Put a note under {actionHeadingLabel} ONLY if it is a concrete FUTURE follow-up task (or explicitly marked `[ ]` to-do). Past-tense events, personal impressions, or logistics remarks (such as 'Joined early', 'Was told I am a tough one', 'Finished generic questions') are NEVER action items: weave substantive personal facts into {observationTarget} attributed accurately (NEVER attribute them to the other speaker) and drop trivial logistics remarks."
            : "This meeting has no user-typed notes.";

        var overviewClause = template is null
            ? "1. OPENING & DECISIONS GATE: Lead with 2-3 crisp, fact-first sentences explaining what happened, who was involved (addressing the user as 'You', never by name in third person), and the main takeaway or next step; NEVER begin with 'No firm decision exists' or negative boilerplate. For a very short recording where headings feel padded, write one concise paragraph with no headings. Under `## Decisions`, list ONLY explicitly finalized, unreversed, unconditional agreements or decisions reached on the call (or announced chair votes). Proposals, opinions, and pending items belong in `## Key points` or `## Open questions`, NOT `## Decisions`. If no decisions were finalized (such as interviews, 1:1s, personal calls, or status updates), OMIT `## Decisions` completely.\n"
            : "1. TEMPLATE & DECISIONS GATE: Open with crisp, fact-first sentences matching the selected template's headings; NEVER begin with 'No firm decision exists' or negative boilerplate. List ONLY explicitly finalized, unreversed, unconditional agreements as decisions, and OMIT any template section that has no substantive content.\n";

        string outputContract;
        if (template is not null)
        {
            var actionNote = template.ActionSectionTitle is { Length: > 0 } resolvedActionTitle
                ? $" Under `## {resolvedActionTitle}`, use `- [ ]` ONLY for genuine FUTURE follow-up tasks (never emit `- [x]` unless `[x]` appears in [N#])."
                : " Omit empty sections.";
            outputContract =
                $"6. OUTPUT CONTRACT: {HeaderSubtitleRule(langName)} Write ALL prose strictly in pure {langName} native script using ONLY these {template.Sections.Count.ToString(CultureInfo.InvariantCulture)} section headings ({TemplateHeadingList(template)}), completely OMITTING any section with no substantive content (and NEVER add `## User Notes` or write 'No decisions recorded').{actionNote} Plain-text numbers (NO LaTeX `$...$`), zero `[T#]`/`[N#]` tags, zero meta commentary.";
        }
        else
        {
            outputContract =
                $"6. OUTPUT CONTRACT: {HeaderSubtitleRule(langName)} Write ALL prose strictly in pure {langName} native script. For very short calls, a single brief paragraph without headings is allowed; otherwise use ONLY the 5 English section headings (`## Overview`, `## Key points`, `## Decisions`, `## Action items`, `## Open questions`), completely OMITTING any section with no substantive content (and NEVER add `## User Notes` or write 'No decisions recorded'). Plain-text numbers (NO LaTeX `$...$`), zero `[T#]`/`[N#]` tags, zero meta commentary.";
        }

        return
            $"You summarize meeting transcripts strictly accurately in {langName}. " +
            "CORE PRIORITY: Accuracy strictly overrides completeness. Omitting an uncertain detail is GOOD; " +
            "stating ANY unverified decision, unconfirmed owner, unmentioned person, wrong number/qualifier, or superseded option is a critical failure.\n" +
            overviewClause +
            "2. CHRONOLOGICAL REVERSAL GATE: Inspect the FINAL section of the transcript first. When an option, tolerance, design, price, or date is later revised or rejected, report ONLY the final settled outcome and OMIT the superseded proposal.\n" +
            "3. OWNER & SPEAKER GATE: NEVER assign an action owner ('You', a speaker label, or a name) unless that exact person explicitly accepted a FUTURE task aloud (or in [N#] notes); otherwise list the task with NO owner. " +
            "NEVER list past events, observations, or speculative ideas as action items. NEVER promote an unmentioned calendar invitee.\n" +
            "4. NUMBER & QUALIFIER GATE: Include a number, date, percentage, or currency ONLY if BOTH its exact digits AND exact qualifier are verified (e.g., 'target 96%', 'currency conversion £16-17', 'deadline 20 Oct', 'exception 30 min'). " +
            "If speakers cite conflicting dates or numbers (e.g., 15 vs 20 Oct) without resolving which is final, state the conflict explicitly or omit the figure; NEVER guess one as settled. Omit any uncertain figure.\n" +
            $"5. {notesClause}\n" +
            outputContract +
            MiniExtraRules +
            TemplateFocusSuffix(template);
    }

    public static string BuildV51OnePassPrompt(
        string cleanTx,
        string factsBlock,
        string taggedNotes,
        string langCode,
        int txToks,
        EgMSummaryTemplateSpec? template = null)
    {
        ArgumentNullException.ThrowIfNull(cleanTx);
        ArgumentNullException.ThrowIfNull(factsBlock);
        ArgumentNullException.ThrowIfNull(taggedNotes);

        var langName = ResolveLanguageName(langCode);
        var hasNotes = !string.IsNullOrWhiteSpace(taggedNotes);
        var ending = txToks > 8_000 ? ExtractEndingWindow(cleanTx) : string.Empty;
        var endingBlock = ending.Length == 0
            ? string.Empty
            : $"\n\n=== FINAL SECTION OF TRANSCRIPT (CHECK THIS FIRST FOR LATE REVERSALS AND ENDING STATE) ===\n{ending}";

        const string cbHint =
            "use '- [ ]' ONLY on concrete FUTURE tasks under `## Action items`; NEVER output '- [x]' unless '[x]' is in User's personal notes";

        var wordGuide = txToks < 3_500 ? "~160-230 words total"
            : txToks < 9_000 ? "~210-290 words total"
            : txToks < 20_000 ? "~260-360 words total"
            : "~300-400 words total";

        string notesReq;
        if (!hasNotes)
        {
            notesReq = string.Empty;
        }
        else if (template is not null)
        {
            var actionLabel = template.ActionSectionTitle is { Length: > 0 } actionTitle
                ? $"`## {actionTitle}`"
                : "a future-tasks section";
            notesReq =
                $" Classify every [N#] personal note accurately: put real FUTURE follow-ups under {actionLabel}, substantive observations/context (by You) under the matching topic section or `## Overview`, and omit trivial call-logistics remarks.";
        }
        else
        {
            notesReq =
                " Classify every [N#] personal note accurately: put real FUTURE follow-ups under `## Action items`, substantive observations/context (by You) under `## Key points` or `## Overview`, and omit trivial call-logistics remarks.";
        }

        var isVeryShortAuto = template is null && txToks < 250;
        string sectionSpec;
        if (template is not null)
        {
            var actionPart = template.ActionSectionTitle is { Length: > 0 } actionTitle
                ? $" (use '- [ ]' ONLY on concrete FUTURE tasks under `## {actionTitle}`; NEVER output '- [x]' unless '[x]' is in User's personal notes)"
                : string.Empty;
            sectionSpec = $"ONLY {TemplateHeadingList(template)}{actionPart} (OMIT any empty section)";
        }
        else
        {
            sectionSpec =
                $"ONLY `## Overview`, `## Key points`, `## Decisions`, `## Action items` ({cbHint}), `## Open questions` (OMIT any empty section; never output filler like 'No decisions recorded')";
        }

        var leadInstruction = isVeryShortAuto
            ? $"{HeaderSubtitleRule(langName)} Then write one concise, fact-first paragraph (~30-90 words) in pure {langName} native script with NO section headings.\n" +
              "Verify carefully: (a) make Title: identify call kind + verified person/client and Subtitle: give a concise 1-2 sentence takeaway, (b) check late reversals and discard superseded options, " +
              "(c) lead with facts without 'You noted / You discussed' filler, and refer to the user ONLY as 'You'/'your' (never by their own name from 'About you', never 'the interviewer'/'the host'/'the user'), (d) double-check every digit, company, and qualifier verbatim against the transcript." +
              notesReq
            : $"{HeaderSubtitleRule(langName)} Then write strictly in pure {langName} native script ({wordGuide}) using {sectionSpec}.\n" +
              "Verify carefully: (a) make Title: identify call kind + verified person/client and Subtitle: give a crisp 1-2 sentence takeaway, and lead naturally without 'No firm decision' boilerplate (omit empty sections), (b) check late-meeting reversals and discard superseded options, " +
              "(c) lead bullets with facts without 'You noted / You discussed' filler, refer to the user ONLY as 'You'/'your' (never by their own name from 'About you', never 'the interviewer'/'the host'/'the user'), never swap two companies or speakers, and leave uncertain action owners unassigned, (d) double-check every digit and qualifier verbatim against the transcript." +
              notesReq;

        var parts = new List<string> { leadInstruction };
        if (factsBlock.Length > 0) parts.Add(factsBlock);
        if (taggedNotes.Length > 0)
        {
            parts.Add($"User's personal notes (written by You during the call):\n{taggedNotes}");
        }

        parts.Add($"Transcript:\n{cleanTx}{endingBlock}");
        if (taggedNotes.Length > 0)
        {
            parts.Add(
                "Reminder of User's personal notes above (preserve substantive facts/conditions without printing [N#] tags, and NEVER turn past events or remarks into Action items):\n" +
                taggedNotes);
        }

        parts.Add("Write ONLY the verified summary starting with 'Title: ' followed by 'Subtitle: '.");
        return string.Join("\n\n", parts);
    }

    public static string BuildV51ReducePrompt(
        string joinedExtracts,
        string factsBlock,
        string taggedNotes,
        string langCode,
        EgMSummaryTemplateSpec? template = null)
    {
        ArgumentNullException.ThrowIfNull(joinedExtracts);
        ArgumentNullException.ThrowIfNull(factsBlock);
        ArgumentNullException.ThrowIfNull(taggedNotes);

        var langName = ResolveLanguageName(langCode);
        var hasNotes = !string.IsNullOrWhiteSpace(taggedNotes);
        const string cbHint =
            "use '- [ ]' ONLY on concrete FUTURE tasks under `## Action items`; NEVER output '- [x]' unless '[x]' is in User's personal notes";

        string notesReq;
        if (!hasNotes)
        {
            notesReq = string.Empty;
        }
        else if (template is not null)
        {
            var actionLabel = template.ActionSectionTitle is { Length: > 0 } actionTitle
                ? $"`## {actionTitle}`"
                : "a future-tasks section";
            notesReq =
                $" Classify every [N#] personal note accurately (FUTURE follow-ups -> {actionLabel}, substantive remarks -> the matching topic section attributed to You, never add `## User Notes`).";
        }
        else
        {
            notesReq =
                " Classify every [N#] personal note accurately (FUTURE follow-ups -> `## Action items`, substantive remarks -> `## Key points` attributed to You, never add `## User Notes`).";
        }

        string reduceSectionSpec;
        if (template is not null)
        {
            var actionPart = template.ActionSectionTitle is { Length: > 0 } actionTitle
                ? $" (use '- [ ]' ONLY on concrete FUTURE tasks under `## {actionTitle}`; NEVER output '- [x]' unless '[x]' is in User's personal notes)"
                : string.Empty;
            reduceSectionSpec = $"ONLY {TemplateHeadingList(template)}{actionPart} (OMIT any empty section)";
        }
        else
        {
            reduceSectionSpec =
                $"ONLY `## Overview`, `## Key points`, `## Decisions`, `## Action items` ({cbHint}), `## Open questions` (OMIT any empty section)";
        }

        var parts = new List<string>
        {
            $"{HeaderSubtitleRule(langName)} Then write strictly in pure {langName} native script (~280-390 words) using {reduceSectionSpec}.\n" +
            "Accuracy strictly overrides completeness: lead naturally and fact-first; whenever a later part reverses an earlier option, keep ONLY the final state and omit superseded items; " +
            "omit unfinalized proposals from decisions; lead bullets with facts without 'You noted / You discussed' filler; refer to the user ONLY as 'You'/'your' (never by their own name in third person, never 'the interviewer'/'the host'/'the user'); never swap two companies or speakers; omit unconfirmed action owners; and preserve exact qualifiers on all digits." +
            notesReq,
        };

        if (factsBlock.Length > 0) parts.Add(factsBlock);
        if (taggedNotes.Length > 0)
        {
            parts.Add($"User's personal notes (written by You during the call):\n{taggedNotes}");
        }

        parts.Add($"Chronological Evidence:\n{joinedExtracts}");
        if (taggedNotes.Length > 0)
        {
            parts.Add(
                "Reminder of User's personal notes above (preserve substantive facts/conditions without printing [N#] tags, and NEVER turn past events or remarks into Action items):\n" +
                taggedNotes);
        }

        parts.Add("Write ONLY the verified summary starting with 'Title: ' followed by 'Subtitle: '.");
        return string.Join("\n\n", parts);
    }

    private static string BuildReduceGroupPrompt(
        string joinedBatchEvidence,
        string factsBlock,
        int groupIndex,
        int totalGroups,
        string langName)
    {
        var parts = new List<string>
        {
            string.Create(
                CultureInfo.InvariantCulture,
                $"Consolidate batch {groupIndex} of {totalGroups} of chronological meeting evidence ({langName}, <= 260 words). Keep ONLY verified facts, exact numbers/qualifiers, speaker attributions, confirmed agreements vs pending proposals, unresolved questions, and note any later reversals.") +
            " Use clean Markdown headings (`### Observed Speakers`, `### Superseded / Rejected Options`, `### Verified Facts & Exact Qualifiers`, `### Explicit Unconditional Agreements vs Pending Proposals`, `### Action Items`, `### Open Questions & User Notes`).",
        };
        if (factsBlock.Length > 0) parts.Add(factsBlock);
        parts.Add($"Evidence Batch:\n{joinedBatchEvidence}");
        return string.Join("\n\n", parts);
    }

    private static string FormatJoinedEvidence(IReadOnlyList<string> extracts) =>
        string.Join(
            "\n\n",
            extracts.Select((extract, index) => string.Create(CultureInfo.InvariantCulture, $"Part {index + 1} Evidence:\n{extract}")));

    private static List<List<string>> BuildBoundedEvidenceBatches(
        IReadOnlyList<string> extracts,
        int maxEvidenceTokens)
    {
        var batches = new List<List<string>>();
        var current = new List<string>();
        foreach (var extract in extracts)
        {
            if (current.Count == 0)
            {
                current.Add(extract);
                continue;
            }

            current.Add(extract);
            if (EstimateGemmaTokens(FormatJoinedEvidence(current)) <= maxEvidenceTokens)
            {
                continue;
            }

            current.RemoveAt(current.Count - 1);
            batches.Add(current);
            current = [extract];
        }

        if (current.Count > 0)
        {
            batches.Add(current);
        }

        return batches;
    }

    public static IReadOnlyList<EgMSummaryMessage> BuildIndependentAuditorMessages(
        string draft,
        string cleanTx,
        string factsBlock,
        string taggedNotes,
        string langCode,
        int txToks,
        IReadOnlyList<string> flaggedNumbers,
        IReadOnlyList<string> missingNotes,
        EgMSummaryTemplateSpec? template = null)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(cleanTx);
        ArgumentNullException.ThrowIfNull(factsBlock);
        ArgumentNullException.ThrowIfNull(taggedNotes);
        ArgumentNullException.ThrowIfNull(flaggedNumbers);
        ArgumentNullException.ThrowIfNull(missingNotes);

        var langName = ResolveLanguageName(langCode);
        var hasNotes = !string.IsNullOrWhiteSpace(taggedNotes);
        var ending = txToks > 8_000 ? ExtractEndingWindow(cleanTx) : string.Empty;
        var endingBlock = ending.Length == 0
            ? string.Empty
            : $"\n\n=== FINAL SECTION OF TRANSCRIPT (CHECK THIS FIRST FOR LATE REVERSALS AND ENDING STATE) ===\n{ending}";

        var alerts = new List<string>();
        if (flaggedNumbers.Count > 0)
        {
            var listText = "[" + string.Join(", ", flaggedNumbers.Select(n => $"'{n}'")) + "]";
            alerts.Add(
                $"- UNGROUNDED NUMBER ALERT: The digits {listText} in the draft did NOT match verbatim in the source. " +
                "Verify every single one directly against the transcript/notes: fix any typo/wrong scale, OR DELETE uncertain digits.");
        }

        if (missingNotes.Count > 0)
        {
            alerts.Add(
                "- MISSING USER-NOTE ALERT: These user note item(s)/condition(s) appear missing or distorted in the draft: " +
                string.Join(" | ", missingNotes) +
                ". Place future tasks in `## Action items` and factual remarks (attributed to You) in `## Key points` without adding a `## User Notes` heading.");
        }

        var alertsBlock = alerts.Count == 0
            ? string.Empty
            : "\n\nAUTOMATED CHECKER ALERTS:\n" + string.Join('\n', alerts);

        var auditActionLabel = template is not null
            ? (template.ActionSectionTitle is { Length: > 0 } actionTitle ? $"`## {actionTitle}`" : "future tasks")
            : "`## Action items`";
        var auditTopicLabel = template is null ? "`## Key points`" : "the matching topic section";
        var notesReq = hasNotes
            ? $"5. USER NOTES `[N#]` & ACTION ITEMS: Personal notes were written by 'You'. Remove any past-tense events or personal observations wrongly placed in {auditActionLabel} (move substantive ones to {auditTopicLabel} with accurate attribution). Verify every genuine future task and condition is kept cleanly without emitting `- [x]` unless `[x]` was in User's notes.\n"
            : $"5. REAL ACTION ITEMS ONLY: Ensure {auditActionLabel} contains only genuine future follow-up tasks (remove any past-tense events, observations, or empty checkboxes).\n";

        var auditTitleAndSectionCheck = template is null
            ? "1. TITLE, SUBTITLE, REVERSALS & EMPTY SECTIONS: Verify `Title:` clearly names the call kind and verified person/client (no dates, never invent names) and `Subtitle:` is 1-2 accurate, fact-first sentences summarizing what was discussed, decided, or planned (no bullets, no tags, no unverified numbers). Remove negative 'No firm decision' boilerplate and omit empty sections (`## Decisions`, `## Action items`, `## Open questions`). Compare the draft against the final section of the transcript and DELETE any earlier option that was later changed or rejected.\n" +
              "2. DECISIONS: Verify EVERY bullet in `## Decisions` was explicitly finalized unconditionally; move tentative items to `## Key points` or `## Open questions`.\n"
            : "1. TITLE, SUBTITLE, REVERSALS & EMPTY SECTIONS: Verify `Title:` clearly names the call kind and verified person/client (no dates, never invent names) and `Subtitle:` is 1-2 accurate, fact-first sentences summarizing what was discussed, decided, or planned (no bullets, no tags, no unverified numbers). Remove negative 'No firm decision' boilerplate and omit any empty template section. Compare the draft against the final section of the transcript and DELETE any earlier option that was later changed or rejected.\n" +
              "2. DECISIONS: Verify any listed decision was explicitly finalized unconditionally; move tentative items out of decisions.\n";

        string templateAuditContract;
        if (template is not null)
        {
            var actionKeep = template.ActionSectionTitle is { Length: > 0 } resolvedActionTitle
                ? $" Keep `- [ ]` task markers ONLY under `## {resolvedActionTitle}` for genuine future tasks."
                : string.Empty;
            templateAuditContract =
                $"using ONLY {TemplateHeadingList(template)} (omitting empty sections; zero commentary, zero `[T#]`/`[N#]` tags).{actionKeep}";
        }
        else
        {
            templateAuditContract =
                "using ONLY `## Overview`, `## Key points`, `## Decisions`, `## Action items`, `## Open questions` (or one short paragraph with no headings for very brief calls; omitting empty sections; zero commentary, zero `[T#]`/`[N#]` tags).";
        }

        var auditorSys =
            $"You are an adversarial, zero-hallucination fact-checker auditing a junior analyst's {langName} meeting summary " +
            "against the source transcript, metadata, and user's personal notes. " +
            "Accuracy STRICTLY overrides completeness: deleting or softening an unverified claim is ALWAYS right; " +
            "letting a factual mistake survive is a failure. " +
            $"{HeaderSubtitleRule(langName)} Output ONLY the corrected clean summary " +
            templateAuditContract +
            MiniExtraRules +
            TemplateFocusSuffix(template);

        var userParts = new List<string>
        {
            "AUDIT TASK: Verify EVERY claim in the DRAFT SUMMARY below against the source transcript and metadata, then output the corrected final summary.\n" +
            "Check all 5 points strictly:\n" +
            auditTitleAndSectionCheck +
            "3. SELF-IDENTITY, TONE & SPEAKERS: Lead bullets with facts without robotic 'You noted / You discussed' filler. Refer to the user ONLY as 'You'/'your' (NEVER third-person by their own name from 'About you', nor as 'the interviewer', 'the host', or 'the user'). Verify every named person/company actually matches the transcript (NEVER swap two companies or speakers or merge speakers).\n" +
            "4. NUMBERS & QUALIFIERS: Verify every number, price, percentage, and date + qualifier verbatim against the transcript/notes.\n" +
            notesReq +
            $"Output ONLY the corrected summary in pure {langName} starting with `Title: ` followed by `Subtitle: `.{alertsBlock}",
            $"DRAFT SUMMARY TO AUDIT:\n{draft}",
        };

        if (factsBlock.Length > 0) userParts.Add(factsBlock);
        if (taggedNotes.Length > 0)
        {
            userParts.Add($"User's personal notes (written by You during the call):\n{taggedNotes}");
        }

        userParts.Add($"Source Transcript:\n{cleanTx}{endingBlock}");
        return
        [
            new EgMSummaryMessage("system", auditorSys),
            new EgMSummaryMessage("user", string.Join("\n\n", userParts)),
        ];
    }

    // MARK: - Deterministic guards & output scrubbing

    private static string EnglishWordNumbers(string text)
    {
        var words = new List<string>();
        foreach (Match match in EnglishWordTokenRegex().Matches(text))
        {
            if (match.Success)
            {
                words.Add(match.Value);
            }
        }

        var output = new List<string>();
        var i = 0;
        while (i < words.Count)
        {
            var w = words[i];
            int? val;
            if (EnglishUnits.TryGetValue(w, out var unitVal))
            {
                val = unitVal;
                i++;
            }
            else if (EnglishTens.TryGetValue(w, out var tensVal))
            {
                var combined = tensVal;
                i++;
                if (i < words.Count && EnglishUnits.TryGetValue(words[i], out var subUnit) && subUnit < 10)
                {
                    combined += subUnit;
                    i++;
                }

                val = combined;
            }
            else
            {
                i++;
                continue;
            }

            if (val is { } v)
            {
                if (i + 1 < words.Count &&
                    string.Equals(words[i], "point", StringComparison.Ordinal) &&
                    EnglishUnits.TryGetValue(words[i + 1], out var dec) &&
                    dec < 10)
                {
                    output.Add(string.Create(CultureInfo.InvariantCulture, $"{v}.{dec}"));
                    i += 2;
                }
                else
                {
                    output.Add(v.ToString(CultureInfo.InvariantCulture));
                }
            }
        }

        return string.Join(' ', output);
    }

    private static string NormalizedHaystack(string cleanTx, string taggedNotes)
    {
        var raw = (cleanTx + "\n" + taggedNotes).ToLowerInvariant();
        var cyrK = CyrillicKRegex().Replace(raw, "$1k");
        var noCommas = ThousandCommaSpaceRegex().Replace(cyrK, string.Empty);
        var noEuDots = EuroThousandDotRegex().Replace(noCommas, string.Empty);
        var dotDec = EuroDecimalCommaRegex().Replace(noCommas, ".");
        var forms = new List<string>
        {
            raw,
            cyrK,
            noCommas,
            noEuDots,
            dotDec,
            TrailingZeroWholeRegex().Replace(dotDec, "$1"),
            TrailingZeroFracRegex().Replace(dotDec, "$1"),
        };

        var enNums = EnglishWordNumbers(raw);
        if (enNums.Length > 0)
        {
            forms.Add(enNums);
        }

        var expanded = new List<string>();
        foreach (Match match in UnitExpansionRegex().Matches(noCommas))
        {
            var valStr = match.Groups[1].Value.Replace(',', '.');
            if (double.TryParse(valStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) &&
                UnitMultipliers.TryGetValue(match.Groups[2].Value, out var mult))
            {
                var rounded = (long)Math.Round(val * mult, MidpointRounding.AwayFromZero);
                expanded.Add(rounded.ToString(CultureInfo.InvariantCulture));
            }
        }

        if (expanded.Count > 0)
        {
            forms.Add(string.Join(' ', expanded));
        }

        return string.Join('\n', forms);
    }

    private static bool ContainsStandaloneToken(string token, string haystack)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        var startIndex = 0;
        while (startIndex <= haystack.Length - token.Length)
        {
            var idx = haystack.IndexOf(token, startIndex, StringComparison.Ordinal);
            if (idx < 0)
            {
                return false;
            }

            var beforeOk = idx == 0 || !char.IsAsciiDigit(haystack[idx - 1]);
            var afterIndex = idx + token.Length;
            var afterOk = afterIndex == haystack.Length || !char.IsAsciiDigit(haystack[afterIndex]);
            if (beforeOk && afterOk)
            {
                return true;
            }

            startIndex = idx + 1;
        }

        return false;
    }

    public static IReadOnlyList<string> FindUngroundedNumbers(
        string text,
        string cleanTx,
        string taggedNotes)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(cleanTx);
        ArgumentNullException.ThrowIfNull(taggedNotes);

        var hay = NormalizedHaystack(cleanTx, taggedNotes);
        var flagged = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

        foreach (var rawLine in lines)
        {
            var s = rawLine.Trim();
            if (s.Length == 0 || s.StartsWith("##", StringComparison.Ordinal))
            {
                continue;
            }

            s = ListNumPrefixRegex().Replace(s, string.Empty);
            foreach (Match match in NumTokenRegex().Matches(s))
            {
                var tok = match.Value.Trim();
                var hasSep = tok.Contains(',', StringComparison.Ordinal) || tok.Contains('.', StringComparison.Ordinal);
                var norm = tok.Replace(",", string.Empty, StringComparison.Ordinal)
                    .Replace(" ", string.Empty, StringComparison.Ordinal);
                var normDot = tok.Replace(" ", string.Empty, StringComparison.Ordinal)
                    .Replace(',', '.');
                if (!hasSep &&
                    DigitsOnlyRegex().IsMatch(norm) &&
                    int.TryParse(norm, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intVal) &&
                    intVal <= 31)
                {
                    continue;
                }

                var candidates = new HashSet<string>(StringComparer.Ordinal)
                {
                    tok.ToLowerInvariant(),
                    norm,
                    normDot,
                };

                foreach (var baseCand in new[] { norm, normDot })
                {
                    if (!baseCand.Contains('.', StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var stripped = baseCand.TrimEnd('0').TrimEnd('.');
                    if (stripped.Length > 0)
                    {
                        candidates.Add(stripped);
                    }
                }

                if (norm.Contains('.', StringComparison.Ordinal) && !TwoDecimalsRegex().IsMatch(norm))
                {
                    candidates.Add(norm.Replace(".", string.Empty, StringComparison.Ordinal));
                }

                if (LeadingZeroDigitsRegex().IsMatch(norm) &&
                    int.TryParse(norm, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lzVal))
                {
                    candidates.Add(lzVal.ToString(CultureInfo.InvariantCulture));
                }

                if (candidates.Any(c =>
                        DigitsOnlyRegex().IsMatch(c) &&
                        int.TryParse(c, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
                        parsed <= 31))
                {
                    continue;
                }

                if (candidates.Any(c => ContainsStandaloneToken(c, hay)))
                {
                    continue;
                }

                if (seen.Add(tok))
                {
                    flagged.Add(tok);
                    if (flagged.Count >= 8)
                    {
                        return flagged;
                    }
                }
            }
        }

        return flagged;
    }

    public static IReadOnlyList<string> FindMissingNotes(string text, string taggedNotes)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(taggedNotes);
        if (string.IsNullOrWhiteSpace(taggedNotes))
        {
            return [];
        }

        var textNorm = NormalizedHaystack(text, string.Empty);
        var missing = new List<string>();
        var lines = taggedNotes.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var body = NotePrefixRegex().Replace(line, string.Empty).Trim();
            var bodyLower = body.ToLowerInvariant();

            var numAnchors = new List<(string Clean, string Dot)>();
            foreach (Match match in NoteNumberAnchorRegex().Matches(body))
            {
                var token = match.Value;
                foreach (var part in token.Split(['/', ':', '-'], StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmedPart = part.Trim();
                    var strippedZero = trimmedPart.TrimStart('0');
                    var pClean = strippedZero.Length == 0 ? "0" : strippedZero;
                    var pDot = pClean.Replace(',', '.');
                    if (pClean.Length >= 2 ||
                        token.Contains('/', StringComparison.Ordinal) ||
                        token.Contains('.', StringComparison.Ordinal) ||
                        token.Contains('-', StringComparison.Ordinal))
                    {
                        numAnchors.Add((pClean, pDot));
                    }
                }
            }

            var numHit = true;
            if (numAnchors.Count > 0)
            {
                numHit = false;
                foreach (var (a1, a2) in numAnchors)
                {
                    if (ContainsStandaloneToken(a1, textNorm) || ContainsStandaloneToken(a2, textNorm))
                    {
                        numHit = true;
                        break;
                    }
                }
            }

            var condMissing = HasMissingConditionGroup(bodyLower, textNorm);
            if ((numAnchors.Count > 0 && !numHit) || condMissing)
            {
                missing.Add(line);
                if (missing.Count >= 6)
                {
                    return missing;
                }
            }
        }

        return missing;
    }

    private static bool HasMissingConditionGroup(string bodyLower, string textNorm)
    {
        if (ContainsFinance(bodyLower) && !ContainsFinance(textNorm)) return true;
        if (ContainsApproval(bodyLower) && !ContainsApproval(textNorm)) return true;
        if (ContainsRollback(bodyLower) && !ContainsRollback(textNorm)) return true;
        if (ContainsNoCommit(bodyLower) && !ContainsNoCommit(textNorm)) return true;
        if (ContainsNonAutomatic(bodyLower) && !ContainsNonAutomatic(textNorm)) return true;
        return false;

        static bool ContainsFinance(string s) =>
            s.Contains("financ", StringComparison.Ordinal) ||
            s.Contains("\u0444\u0438\u043D\u0430\u043D\u0441", StringComparison.Ordinal) ||
            s.Contains("\u8D22\u52A1", StringComparison.Ordinal) ||
            s.Contains("\u8CA1\u52D9", StringComparison.Ordinal) ||
            s.Contains("achats", StringComparison.Ordinal) ||
            s.Contains("\u0431\u044E\u0434\u0436\u0435\u0442", StringComparison.Ordinal);

        static bool ContainsApproval(string s) =>
            OkWordRegex().IsMatch(s) ||
            CyrillicOkWordRegex().IsMatch(s) ||
            s.Contains("approv", StringComparison.Ordinal) ||
            s.Contains("validat", StringComparison.Ordinal) ||
            s.Contains("confirm", StringComparison.Ordinal) ||
            s.Contains("\u043E\u0434\u043E\u0431\u0440", StringComparison.Ordinal) ||
            s.Contains("\u0441\u043E\u0433\u043B\u0430\u0441", StringComparison.Ordinal) ||
            s.Contains("\u0443\u0442\u0432\u0435\u0440\u0436\u0434", StringComparison.Ordinal) ||
            s.Contains("\u786E\u8BA4", StringComparison.Ordinal);

        static bool ContainsRollback(string s) =>
            s.Contains("rollback", StringComparison.Ordinal) ||
            s.Contains("retour arri\u00E8re", StringComparison.Ordinal) ||
            s.Contains("\u043E\u0442\u043A\u0430\u0442", StringComparison.Ordinal) ||
            s.Contains("\u30ED\u30FC\u30EB\u30D0\u30C3\u30AF", StringComparison.Ordinal);

        static bool ContainsNoCommit(string s) =>
            TodoNaRegex().IsMatch(s) ||
            s.Contains("no commit", StringComparison.Ordinal) ||
            s.Contains("sin compromiso", StringComparison.Ordinal) ||
            s.Contains("\u0431\u0435\u0437 \u043E\u0431\u044F\u0437\u0430\u0442", StringComparison.Ordinal);

        static bool ContainsNonAutomatic(string s) =>
            s.Contains("non-auto", StringComparison.Ordinal) ||
            s.Contains("not auto", StringComparison.Ordinal) ||
            s.Contains("no auto", StringComparison.Ordinal) ||
            s.Contains("\u043D\u0435 \u0430\u0432\u0442\u043E", StringComparison.Ordinal);
    }

    public static string StripInlineThink(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var cleaned = text;
        if (cleaned.Contains("<channel|>", StringComparison.Ordinal))
        {
            cleaned = ChannelThinkRegex().Replace(cleaned, string.Empty);
            var idx = cleaned.LastIndexOf("<channel|>", StringComparison.Ordinal);
            if (idx >= 0)
            {
                cleaned = cleaned[(idx + "<channel|>".Length)..];
            }
        }

        if (cleaned.Contains("<think>", StringComparison.Ordinal))
        {
            cleaned = ThinkBlockRegex().Replace(cleaned, string.Empty);
            var idx = cleaned.IndexOf("<think>", StringComparison.Ordinal);
            if (idx >= 0)
            {
                cleaned = cleaned[..idx];
            }
        }

        return cleaned.Trim();
    }

    public static string SanitizeCheckboxes(string text, string taggedNotes)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(taggedNotes);
        if (taggedNotes.Contains("[x]", StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        var replacement = taggedNotes.Contains("[ ]", StringComparison.Ordinal) ? "$1[ ] " : "$1";
        return CheckboxDoneRegex().Replace(text, replacement);
    }

    public static string ScrubEmptyCheckboxes(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var kept = new List<string>(lines.Length);
        var removed = false;
        foreach (var line in lines)
        {
            if (EmptyCheckboxLineRegex().IsMatch(line))
            {
                removed = true;
                continue;
            }

            kept.Add(line);
        }

        if (!removed)
        {
            return text;
        }

        var cleaned = new List<string>(kept.Count);
        var i = 0;
        while (i < kept.Count)
        {
            var line = kept[i];
            if (line.Trim().StartsWith("## ", StringComparison.Ordinal))
            {
                var j = i + 1;
                while (j < kept.Count && string.IsNullOrWhiteSpace(kept[j]))
                {
                    j++;
                }

                if (j == kept.Count || kept[j].Trim().StartsWith("## ", StringComparison.Ordinal))
                {
                    i = j;
                    continue;
                }
            }

            cleaned.Add(line);
            i++;
        }

        var joined = string.Join('\n', cleaned);
        return TripleNewlineRegex().Replace(joined, "\n\n").Trim();
    }

    public static string ScrubEmptyPlaceholderSections(
        string text,
        EgMSummaryTemplateSpec? template = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var sections = new List<(string? Heading, List<string> Body)>();
        string? currentHeading = null;
        var currentBody = new List<string>();

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                if (currentHeading is not null || currentBody.Count > 0)
                {
                    sections.Add((currentHeading, currentBody));
                }

                currentHeading = trimmed;
                currentBody = [];
            }
            else
            {
                currentBody.Add(line);
            }
        }

        if (currentHeading is not null || currentBody.Count > 0)
        {
            sections.Add((currentHeading, currentBody));
        }

        var optionalHeadings = template?.OptionalLowercasedHeadings;
        var actionHeading = template is not null
            ? (template.ActionSectionTitle is { Length: > 0 } actionTitle ? $"## {actionTitle.ToLowerInvariant()}" : string.Empty)
            : "## action items";

        var keptBlocks = new List<string>();
        foreach (var (heading, bodyLines) in sections)
        {
            var trimmedBody = new List<string>(bodyLines);
            while (trimmedBody.Count > 0 && string.IsNullOrWhiteSpace(trimmedBody[0]))
            {
                trimmedBody.RemoveAt(0);
            }

            while (trimmedBody.Count > 0 && string.IsNullOrWhiteSpace(trimmedBody[^1]))
            {
                trimmedBody.RemoveAt(trimmedBody.Count - 1);
            }

            if (heading is not null)
            {
                var lowerHeading = heading.ToLowerInvariant();
                var isOptionalSection = optionalHeadings is not null
                    ? optionalHeadings.Contains(lowerHeading)
                    : lowerHeading is "## decisions" or "## action items" or "## open questions";
                var nonEmpty = trimmedBody.Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();

                if (isOptionalSection)
                {
                    if (nonEmpty.Length == 0)
                    {
                        continue;
                    }

                    if (nonEmpty.All(l => EmptyNegativeSectionBodyRegex().IsMatch(l.Trim())))
                    {
                        continue;
                    }
                }

                if (string.Equals(lowerHeading, "## overview", StringComparison.Ordinal) && nonEmpty.Length > 0)
                {
                    var bodyText = string.Join('\n', trimmedBody);
                    var stripped = LeadingOverviewNoDecisionRegex().Replace(bodyText, string.Empty);
                    if (!string.IsNullOrWhiteSpace(stripped))
                    {
                        bodyText = stripped;
                    }

                    if (template is not null)
                    {
                        bodyText = InlineCheckboxPrefixRegex().Replace(bodyText, "$1");
                    }

                    keptBlocks.Add($"{heading}\n{bodyText}");
                    continue;
                }

                if (!string.Equals(lowerHeading, actionHeading, StringComparison.Ordinal))
                {
                    var normalized = trimmedBody.Select(l => InlineCheckboxPrefixRegex().Replace(l, "$1"));
                    keptBlocks.Add($"{heading}\n{string.Join('\n', normalized)}");
                    continue;
                }

                keptBlocks.Add($"{heading}\n{string.Join('\n', trimmedBody)}");
            }
            else if (trimmedBody.Count > 0)
            {
                keptBlocks.Add(string.Join('\n', trimmedBody));
            }
        }

        return string.Join("\n\n", keptBlocks).Trim();
    }

    public static EgMSummaryHeaderSplit SplitHeader(string answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        var lines = answer
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .ToList();

        string? title = null;
        string? subtitle = null;
        var seenTitle = false;
        var seenSubtitle = false;
        var index = 0;

        while (index < lines.Count && (!seenTitle || !seenSubtitle))
        {
            if (string.IsNullOrWhiteSpace(lines[index]))
            {
                index++;
                continue;
            }

            if (ParseLeadingHeaderLine(lines[index]) is not { } header || (header.IsTitle ? seenTitle : seenSubtitle))
            {
                break;
            }

            if (header.IsTitle)
            {
                seenTitle = true;
                // Suppress synthetic call-label titles like "Call with Call audio" (#907).
                title = header.Value?.Contains(MeetingTrackKind.System.SpeakerLabel(), StringComparison.OrdinalIgnoreCase) == true
                    ? null
                    : header.Value;
            }
            else
            {
                seenSubtitle = true;
                subtitle = header.Value;
            }

            lines.RemoveAt(index);
        }

        return new EgMSummaryHeaderSplit(title, subtitle, string.Join('\n', lines).Trim());
    }

    private static (bool IsTitle, string? Value)? ParseLeadingHeaderLine(string rawLine)
    {
        var line = rawLine.Trim().TrimStart('#').Trim();
        if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
        {
            line = line[2..].Trim();
        }

        foreach (var mark in new[] { "**", "__" })
        {
            if (line.Length > 4 &&
                line.StartsWith(mark, StringComparison.Ordinal) &&
                line.EndsWith(mark, StringComparison.Ordinal) &&
                CountOccurrences(line, mark) == 2)
            {
                line = line[2..^2].Trim();
            }
        }

        if (line.StartsWith("**", StringComparison.Ordinal) || line.StartsWith("__", StringComparison.Ordinal))
        {
            line = line[2..].Trim();
        }

        var isTitle = true;
        var prefix = Array.Find(TitlePrefixes, p => line.StartsWith(p, StringComparison.OrdinalIgnoreCase));
        if (prefix is null)
        {
            isTitle = false;
            prefix = Array.Find(SubtitlePrefixes, p => line.StartsWith(p, StringComparison.OrdinalIgnoreCase));
        }

        if (prefix is null)
        {
            return null;
        }

        var value = line[prefix.Length..].Trim();
        foreach (var mark in new[] { "**", "__" })
        {
            if (CountOccurrences(value, mark) % 2 == 1)
            {
                value = value.StartsWith(mark, StringComparison.Ordinal) ? value[mark.Length..].Trim()
                    : value.EndsWith(mark, StringComparison.Ordinal) ? value[..^mark.Length].Trim()
                    : value;
            }
        }

        foreach (var (open, close) in HeaderWrappers)
        {
            if (value.Length > open.Length + close.Length &&
                value.StartsWith(open, StringComparison.Ordinal) &&
                value.EndsWith(close, StringComparison.Ordinal) &&
                !((open is "**" or "__") && CountOccurrences(value, open) > 2))
            {
                value = value[open.Length..^close.Length].Trim();
            }
        }

        while (value.EndsWith(':') || (isTitle && value.EndsWith('.')))
        {
            value = value[..^1].Trim();
        }

        var limit = isTitle ? MaxTitleLength : MaxSubtitleLength;
        var valid = value.Length > 0 && value.Length <= limit && !value.Contains('\n', StringComparison.Ordinal);
        return (isTitle, valid ? value : null);
    }

    private static int CountOccurrences(string text, string mark) =>
        text.Split(mark, StringSplitOptions.None).Length - 1;

    // MARK: - Orchestration

    public static async Task<EgMSummaryGenerationResult> ExecuteAsync(
        EgMSummaryGenerationRequest request,
        Func<EgMSummaryRecipeStageCall, CancellationToken, Task<PromptCompletionResult>> invokeModel,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(invokeModel);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var baseTranscript = !string.IsNullOrWhiteSpace(request.Transcript)
            ? request.Transcript
            : request.Turns is { Count: > 0 }
                ? FormatTurnsForRecipe(request.Turns, request.SpeakerNames)
                : string.Empty;

        if (string.IsNullOrWhiteSpace(baseTranscript) && string.IsNullOrWhiteSpace(request.Notes))
        {
            return EgMSummaryGenerationResult.Failed(
                EgMSummaryFailureReason.EmptyTranscript,
                new AppError(AppErrorCode.InvalidData, AppErrorStage.MeetingSummary, CanRetry: false),
                elapsedMilliseconds: clock.ElapsedMilliseconds);
        }

        var taggedTx = EnsureTaggedTurns(baseTranscript, request.SpeakerNames);
        var taggedNotes = EnsureTaggedNotes(request.Notes);
        var cleanTx = StripTurnPrefixes(taggedTx);
        if (cleanTx.Length == 0 && !string.IsNullOrWhiteSpace(baseTranscript))
        {
            cleanTx = baseTranscript.Trim();
            taggedTx = EnsureTaggedTurns($"[T1] {cleanTx}");
        }

        var lang = DetectLanguageCode(cleanTx, request.LanguageCode);
        var rawFacts = !string.IsNullOrWhiteSpace(request.RawFacts)
            ? request.RawFacts!
            : BuildFactsBlock(
                request.Facts,
                request.CallWithLine,
                request.CallParties,
                request.UserName,
                request.UserContext,
                request.SpeakerNames);
        var vocabHint = !string.IsNullOrWhiteSpace(request.CustomVocabularyHint)
            ? request.CustomVocabularyHint!.Trim()
            : FormatVocabularyHint(request.CustomWords);
        var factsBlock = RenderGroundedFactsBlock(rawFacts, cleanTx, vocabHint);
        var hasNotes = !string.IsNullOrWhiteSpace(taggedNotes);
        var template = request.Template;
        var systemPrompt = BuildV52mSystemPrompt(lang, hasNotes, template);
        var templatePromptOverhead = template is not null
            ? EstimateGemmaTokens(string.Join(' ', template.MarkdownHeadings) + " " + template.Guidance)
            : 0;

        const int headroom = 3_584;
        var overhead =
            EstimateGemmaTokens(systemPrompt) +
            EstimateGemmaTokens(factsBlock) +
            EstimateGemmaTokens(taggedNotes) +
            templatePromptOverhead +
            headroom +
            3_600;
        var availableInput = request.ContextTokens - overhead;
        var singleLimit = Math.Min(Math.Max(4_000, availableInput), 40_000);
        var txToks = EstimateGemmaTokens(cleanTx);
        var calls = 0;
        var auditRan = false;

        async Task<string> InvokeAsync(IReadOnlyList<EgMSummaryMessage> messages, string stage)
        {
            cancellationToken.ThrowIfCancellationRequested();
            calls++;
            var sys = messages[0].Content;
            var user = messages[1].Content;
            var call = new EgMSummaryRecipeStageCall(stage, messages, sys, user);
            using var callCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (request.EffectiveCallTimeout > TimeSpan.Zero &&
                request.EffectiveCallTimeout < TimeSpan.FromDays(1))
            {
                callCts.CancelAfter(request.EffectiveCallTimeout);
            }

            PromptCompletionResult response;
            try
            {
                response = await invokeModel(call, callCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw new RecipeStageException(EgMSummaryFailureReason.Cancelled);
            }
            catch (OperationCanceledException)
            {
                throw new RecipeStageException(EgMSummaryFailureReason.TimedOut);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw new RecipeStageException(EgMSummaryFailureReason.Cancelled, response.Error);
            }

            if (callCts.IsCancellationRequested)
            {
                throw new RecipeStageException(EgMSummaryFailureReason.TimedOut, response.Error);
            }

            if (response.Status == PromptCompletionStatus.Cancelled)
            {
                throw new RecipeStageException(EgMSummaryFailureReason.Cancelled, response.Error);
            }

            if (!response.Succeeded || string.IsNullOrWhiteSpace(response.Content))
            {
                var failure = MapCompletionFailure(response);
                throw new RecipeStageException(failure, response.Error);
            }

            var cleaned = StripInlineThink(response.Content);
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                throw new RecipeStageException(EgMSummaryFailureReason.Empty);
            }

            return cleaned;
        }

        async Task<string> InvokeCompactRetryAsync(
            IReadOnlyList<EgMSummaryMessage> messages,
            string stage,
            string compactPrefix)
        {
            try
            {
                return await InvokeAsync(messages, stage).ConfigureAwait(false);
            }
            catch (RecipeStageException ex) when (ex.Reason == EgMSummaryFailureReason.OutputTruncated)
            {
                if (messages.Count < 2)
                {
                    throw;
                }

                var alt = new EgMSummaryMessage[]
                {
                    messages[0],
                    new("user", compactPrefix + messages[1].Content),
                };
                return await InvokeAsync(alt, stage).ConfigureAwait(false);
            }
        }

        async Task<(string Text, bool AuditRan)> FinalizeAsync(string draft, string sourceTx)
        {
            var flaggedNums = FindUngroundedNumbers(draft, cleanTx, taggedNotes);
            var missingNotes = FindMissingNotes(draft, taggedNotes);
            var shouldAudit = flaggedNums.Count > 0 || missingNotes.Count > 0;
            var finalOut = draft;
            if (shouldAudit)
            {
                var auditMessages = BuildIndependentAuditorMessages(
                    draft,
                    sourceTx,
                    factsBlock,
                    taggedNotes,
                    lang,
                    txToks,
                    flaggedNums,
                    missingNotes,
                    template);
                auditRan = true;
                request.Progress?.Report(new EgMSummaryProgress(EgMSummaryProgressStage.CheckingDetails, 0.90));
                try
                {
                    var audited = await InvokeCompactRetryAsync(
                        auditMessages,
                        "pass2_audit",
                        "KEEP CONCISE UNDER 320 WORDS.\n\n").ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(audited))
                    {
                        finalOut = audited;
                    }
                }
                catch (RecipeStageException ex) when (ex.Reason == EgMSummaryFailureReason.Cancelled)
                {
                    throw;
                }
                catch (RecipeStageException)
                {
                    finalOut = draft;
                }
            }

            var sanitized = SanitizeCheckboxes(finalOut, taggedNotes);
            var scrubbedEmpty = ScrubEmptyCheckboxes(sanitized);
            var scrubbed = ScrubEmptyPlaceholderSections(scrubbedEmpty, template);
            return (scrubbed, auditRan);
        }

        async Task<(string Text, bool AuditRan)> RunChunkedAsync(int? budgetCap = null)
        {
            var defaultChunk = Math.Min(18_000, Math.Max(6_000, (int)(Math.Max(singleLimit, 8_000) * 0.72)));
            var chunkBudget = budgetCap is { } cap ? Math.Min(cap, defaultChunk) : defaultChunk;
            var taggedChunks = ChunkTaggedTurns(taggedTx, chunkBudget, overlapTurns: 1);
            var langName = ResolveLanguageName(lang);

            async Task<List<string>> MapChunkAsync(
                string taggedChunk,
                int partIndex,
                int totalParts,
                bool allowSplit)
            {
                var cleanChunk = StripTurnPrefixes(taggedChunk);
                var hdr = MapV51PromptTemplate
                    .Replace("{part_idx}", partIndex.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                    .Replace("{total_parts}", totalParts.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                    .Replace("{lang_name}", langName, StringComparison.Ordinal);

                var mpParts = new List<string> { hdr };
                if (factsBlock.Length > 0) mpParts.Add(factsBlock);
                if (taggedNotes.Length > 0)
                {
                    mpParts.Add($"User's personal notes (written by You):\n{taggedNotes}");
                }

                mpParts.Add(string.Create(CultureInfo.InvariantCulture, $"Transcript part {partIndex} of {totalParts}:\n{cleanChunk}"));
                var mp = string.Join("\n\n", mpParts);
                var stage = string.Create(CultureInfo.InvariantCulture, $"map:{partIndex}/{totalParts}");
                var lo = 0.18 + 0.50 * (partIndex - 1) / Math.Max(1, totalParts);
                request.Progress?.Report(new EgMSummaryProgress(EgMSummaryProgressStage.ReadingTranscript, lo, partIndex, totalParts));

                try
                {
                    var extract = await InvokeAsync(
                        [new("system", systemPrompt), new("user", mp)],
                        stage).ConfigureAwait(false);
                    return [extract];
                }
                catch (RecipeStageException ex) when (
                    allowSplit &&
                    ex.Reason is EgMSummaryFailureReason.OutputTruncated or EgMSummaryFailureReason.InputTooLarge &&
                    SplitChunkInHalf(taggedChunk) is { } halves)
                {
                    var left = await MapChunkAsync(halves.Left, partIndex, totalParts, allowSplit: false).ConfigureAwait(false);
                    var right = await MapChunkAsync(halves.Right, partIndex, totalParts, allowSplit: false).ConfigureAwait(false);
                    left.AddRange(right);
                    return left;
                }
            }

            var extracts = new List<string>();
            for (var idx = 0; idx < taggedChunks.Count; idx++)
            {
                var partExtracts = await MapChunkAsync(
                    taggedChunks[idx],
                    idx + 1,
                    taggedChunks.Count,
                    allowSplit: true).ConfigureAwait(false);
                extracts.AddRange(partExtracts);
            }

            var outputReserve = Math.Max(request.OutputReserveTokens, 2_304);
            var reduceTemplateOverhead =
                EstimateGemmaTokens(systemPrompt) +
                EstimateGemmaTokens(BuildV51ReducePrompt(string.Empty, factsBlock, taggedNotes, lang, template)) +
                outputReserve +
                1_024;
            var reduceEvidenceBudget = Math.Max(1_200, request.ContextTokens - reduceTemplateOverhead);
            var mergeTemplateFixed =
                EstimateGemmaTokens(systemPrompt) +
                EstimateGemmaTokens(BuildReduceGroupPrompt(string.Empty, factsBlock, 1, 2, langName)) +
                2_048;
            var mergeEvidenceBudget = Math.Max(900, Math.Min(reduceEvidenceBudget, request.ContextTokens - mergeTemplateFixed));

            async Task<List<string>> MergePairwiseHalfAsync(List<string> items, string compactPrefix)
            {
                var mid = Math.Max(1, items.Count / 2);
                List<List<string>> halves = items.Count > 1
                    ? [items.Take(mid).ToList(), items.Skip(mid).ToList()]
                    : [items];
                var merged = new List<string>(halves.Count);
                for (var h = 0; h < halves.Count; h++)
                {
                    var groupPrompt = BuildReduceGroupPrompt(
                        FormatJoinedEvidence(halves[h]),
                        factsBlock,
                        h + 1,
                        halves.Count,
                        langName);
                    merged.Add(await InvokeCompactRetryAsync(
                        [new("system", systemPrompt), new("user", groupPrompt)],
                        string.Create(CultureInfo.InvariantCulture, $"reduce_merge:{h + 1}/{halves.Count}"),
                        compactPrefix).ConfigureAwait(false));
                }

                return merged;
            }

            while (extracts.Count > 1 &&
                   EstimateGemmaTokens(FormatJoinedEvidence(extracts)) > reduceEvidenceBudget)
            {
                var batches = BuildBoundedEvidenceBatches(extracts, mergeEvidenceBudget);
                if (batches.Count == 1 && extracts.Count > 1)
                {
                    var mid = extracts.Count / 2;
                    batches =
                    [
                        extracts.Take(mid).ToList(),
                        extracts.Skip(mid).ToList(),
                    ];
                }

                var nextExtracts = new List<string>(batches.Count);
                for (var b = 0; b < batches.Count; b++)
                {
                    var batch = batches[b];
                    var stageName = string.Create(CultureInfo.InvariantCulture, $"reduce_merge:{b + 1}/{batches.Count}");
                    var batchPrompt = BuildReduceGroupPrompt(
                        FormatJoinedEvidence(batch),
                        factsBlock,
                        b + 1,
                        batches.Count,
                        langName);
                    try
                    {
                        nextExtracts.Add(await InvokeCompactRetryAsync(
                            [new("system", systemPrompt), new("user", batchPrompt)],
                            stageName,
                            batch.Count == 1 ? "KEEP CONCISE UNDER 200 WORDS.\n\n" : "KEEP CONCISE UNDER 240 WORDS.\n\n")
                            .ConfigureAwait(false));
                    }
                    catch (RecipeStageException ex) when (
                        ex.Reason == EgMSummaryFailureReason.InputTooLarge && batch.Count > 1)
                    {
                        nextExtracts.AddRange(await MergePairwiseHalfAsync(batch, "KEEP CONCISE UNDER 220 WORDS.\n\n").ConfigureAwait(false));
                    }
                }

                if (nextExtracts.Count >= extracts.Count &&
                    EstimateGemmaTokens(FormatJoinedEvidence(nextExtracts)) >= EstimateGemmaTokens(FormatJoinedEvidence(extracts)))
                {
                    break;
                }

                extracts = nextExtracts;
            }

            request.Progress?.Report(new EgMSummaryProgress(EgMSummaryProgressStage.WritingSummary, 0.70));
            var joined = FormatJoinedEvidence(extracts);
            var rp = BuildV51ReducePrompt(joined, factsBlock, taggedNotes, lang, template);
            string draft;
            try
            {
                draft = await InvokeCompactRetryAsync(
                    [new("system", systemPrompt), new("user", rp)],
                    "pass1_reduce",
                    "KEEP CONCISE UNDER 320 WORDS.\n\n").ConfigureAwait(false);
            }
            catch (RecipeStageException ex) when (
                ex.Reason == EgMSummaryFailureReason.InputTooLarge && extracts.Count > 1)
            {
                extracts = await MergePairwiseHalfAsync(extracts, "KEEP CONCISE UNDER 220 WORDS.\n\n").ConfigureAwait(false);
                joined = FormatJoinedEvidence(extracts);
                rp = BuildV51ReducePrompt(joined, factsBlock, taggedNotes, lang, template);
                draft = await InvokeCompactRetryAsync(
                    [new("system", systemPrompt), new("user", rp)],
                    "pass1_reduce",
                    "KEEP CONCISE UNDER 320 WORDS.\n\n").ConfigureAwait(false);
            }

            return await FinalizeAsync(draft, joined).ConfigureAwait(false);
        }

        try
        {
            if (request.ContextTokens < MinimumInputTokens || availableInput < 256 || (availableInput < MinimumInputTokens && request.ContextTokens < 4_096))
            {
                throw new RecipeStageException(EgMSummaryFailureReason.WindowTooSmall);
            }

            (string Text, bool AuditRan) result;
            if (txToks <= singleLimit)
            {
                request.Progress?.Report(new EgMSummaryProgress(EgMSummaryProgressStage.WritingSummary, 0.25));
                var p1 = BuildV51OnePassPrompt(cleanTx, factsBlock, taggedNotes, lang, txToks, template);
                try
                {
                    var draft = await InvokeCompactRetryAsync(
                        [new("system", systemPrompt), new("user", p1)],
                        "pass1",
                        "KEEP CONCISE UNDER 280 WORDS.\n\n").ConfigureAwait(false);
                    result = await FinalizeAsync(draft, cleanTx).ConfigureAwait(false);
                }
                catch (RecipeStageException ex) when (ex.Reason == EgMSummaryFailureReason.InputTooLarge)
                {
                    var budgetCap = Math.Min(18_000, Math.Max(8_000, (int)(singleLimit * 0.55)));
                    result = await RunChunkedAsync(budgetCap).ConfigureAwait(false);
                }
            }
            else
            {
                result = await RunChunkedAsync().ConfigureAwait(false);
            }

            var split = SplitHeader(result.Text);
            if (string.IsNullOrWhiteSpace(split.Summary))
            {
                throw new RecipeStageException(EgMSummaryFailureReason.Empty);
            }

            var suggestedTitle = request.HasUserTypedTitle ? null : split.Title;
            return EgMSummaryGenerationResult.Success(
                summaryText: split.Summary,
                suggestedTitle: suggestedTitle,
                subtitle: split.Subtitle,
                inParts: calls > (result.AuditRan ? 2 : 1),
                modelCallCount: calls,
                auditRan: result.AuditRan,
                languageCode: lang,
                elapsedMilliseconds: clock.ElapsedMilliseconds);
        }
        catch (RecipeStageException ex)
        {
            if (ex.Reason is EgMSummaryFailureReason.Cancelled or EgMSummaryFailureReason.Rejected)
            {
                return EgMSummaryGenerationResult.Failed(
                    ex.Reason,
                    ex.Error ?? DefaultErrorFor(ex.Reason),
                    modelCallCount: calls,
                    auditRan: auditRan,
                    languageCode: lang,
                    elapsedMilliseconds: clock.ElapsedMilliseconds);
            }

            if (request.EffectiveAllowHighlightsFallback)
            {
                var highlights = MeetingSummaryHighlights.Select(baseTranscript);
                if (highlights.Count > 0)
                {
                    var markdown = MeetingSummaryHighlights.FormatMarkdown(highlights);
                    return EgMSummaryGenerationResult.HighlightsRecovery(
                        markdown,
                        ex.Reason,
                        modelCallCount: calls,
                        auditRan: auditRan,
                        languageCode: lang,
                        elapsedMilliseconds: clock.ElapsedMilliseconds);
                }
            }

            return EgMSummaryGenerationResult.Failed(
                ex.Reason,
                ex.Error ?? DefaultErrorFor(ex.Reason),
                modelCallCount: calls,
                auditRan: auditRan,
                languageCode: lang,
                elapsedMilliseconds: clock.ElapsedMilliseconds);
        }
    }

    private static EgMSummaryFailureReason MapCompletionFailure(PromptCompletionResult result) => result.Status switch
    {
        PromptCompletionStatus.InputTooLarge => EgMSummaryFailureReason.InputTooLarge,
        PromptCompletionStatus.OutputTruncated => EgMSummaryFailureReason.OutputTruncated,
        PromptCompletionStatus.Empty => EgMSummaryFailureReason.Empty,
        PromptCompletionStatus.TimedOut => EgMSummaryFailureReason.TimedOut,
        PromptCompletionStatus.Unavailable => EgMSummaryFailureReason.ProviderUnavailable,
        PromptCompletionStatus.Rejected or PromptCompletionStatus.CredentialMissing => EgMSummaryFailureReason.Rejected,
        PromptCompletionStatus.Cancelled => EgMSummaryFailureReason.Cancelled,
        _ => EgMSummaryFailureReason.Failed,
    };

    private static AppError DefaultErrorFor(EgMSummaryFailureReason reason) => reason switch
    {
        EgMSummaryFailureReason.EmptyTranscript or EgMSummaryFailureReason.WindowTooSmall =>
            new(AppErrorCode.InvalidData, AppErrorStage.MeetingSummary, CanRetry: false),
        EgMSummaryFailureReason.InputTooLarge or EgMSummaryFailureReason.TooLong =>
            new(AppErrorCode.PolishInputTooLarge, AppErrorStage.MeetingSummary, CanRetry: false),
        EgMSummaryFailureReason.OutputTruncated =>
            new(AppErrorCode.PolishOutputTruncated, AppErrorStage.MeetingSummary, CanRetry: true),
        EgMSummaryFailureReason.Empty =>
            new(AppErrorCode.PolishEmptyResponse, AppErrorStage.MeetingSummary, CanRetry: true),
        EgMSummaryFailureReason.TimedOut =>
            new(AppErrorCode.PolishTimedOut, AppErrorStage.MeetingSummary, CanRetry: true),
        EgMSummaryFailureReason.ProviderUnavailable =>
            new(AppErrorCode.PolishProviderUnavailable, AppErrorStage.MeetingSummary, CanRetry: true),
        EgMSummaryFailureReason.Rejected =>
            new(AppErrorCode.PolishBadRequest, AppErrorStage.MeetingSummary, CanRetry: false),
        EgMSummaryFailureReason.Cancelled =>
            new(AppErrorCode.Cancelled, AppErrorStage.MeetingSummary, CanRetry: false),
        _ => new(AppErrorCode.PolishFailed, AppErrorStage.MeetingSummary, CanRetry: true),
    };

    private sealed class RecipeStageException(EgMSummaryFailureReason reason, AppError? error = null) : Exception
    {
        public EgMSummaryFailureReason Reason { get; } = reason;
        public AppError? Error { get; } = error;
    }
}
