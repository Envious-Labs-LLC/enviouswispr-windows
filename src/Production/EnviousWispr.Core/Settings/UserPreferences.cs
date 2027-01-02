using EnviousWispr.Core.Polish;
using System.Text.Json;
using System.Text.Json.Serialization;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Presentation;

namespace EnviousWispr.Core.Settings;

[JsonConverter(typeof(FinalAsrEngineJsonConverter))]
public enum FinalAsrEngine
{
    Parakeet = 0,
    Whisper = 1,
    CohereLarge = 2,
    CohereSmall = 3,
}

/// <summary>Parses and serializes final ASR engine choices, normalizing legacy "Automatic" to Parakeet.</summary>
public static class FinalAsrEngineChoices
{
    public const string ParakeetPersistedValue = "Parakeet";
    public const string WhisperPersistedValue = "Whisper";
    public const string CohereLargePersistedValue = "CohereLarge";
    public const string CohereSmallPersistedValue = "CohereSmall";

    public static string ToPersistedValue(FinalAsrEngine engine) => engine switch
    {
        FinalAsrEngine.Parakeet => ParakeetPersistedValue,
        FinalAsrEngine.Whisper => WhisperPersistedValue,
        FinalAsrEngine.CohereLarge => CohereLargePersistedValue,
        FinalAsrEngine.CohereSmall => CohereSmallPersistedValue,
    };

    public static bool TryParse(string? value, out FinalAsrEngine engine)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            engine = default;
            return false;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "parakeet":
            case "automatic":
                engine = FinalAsrEngine.Parakeet;
                return true;
            case "whisper":
                engine = FinalAsrEngine.Whisper;
                return true;
            case "coherelarge":
                engine = FinalAsrEngine.CohereLarge;
                return true;
            case "coheresmall":
                engine = FinalAsrEngine.CohereSmall;
                return true;
            default:
                engine = default;
                return false;
        }
    }
}

public sealed class FinalAsrEngineJsonConverter : JsonConverter<FinalAsrEngine>
{
    public override FinalAsrEngine Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var value = reader.GetString();
            if (FinalAsrEngineChoices.TryParse(value, out var parsed))
            {
                return parsed;
            }

            throw new JsonException($"Invalid FinalAsrEngine value '{value}'.");
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number))
        {
            // Legacy schema numbered Automatic = 0, Parakeet = 1, Whisper = 2.
            return number switch
            {
                0 or 1 => FinalAsrEngine.Parakeet,
                2 => FinalAsrEngine.Whisper,
                // Never a cast: a number nobody wrote must not become one of the newer models.
                _ => throw new JsonException($"Invalid FinalAsrEngine value '{number}'."),
            };
        }

        throw new JsonException($"Unexpected token {reader.TokenType} when reading FinalAsrEngine.");
    }

    public override void Write(
        Utf8JsonWriter writer,
        FinalAsrEngine value,
        JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(FinalAsrEngineChoices.ToPersistedValue(value));
    }
}

/// <summary>Which local engine produces the display-only live preview while speaking (#127).</summary>
[JsonConverter(typeof(LivePreviewEngineChoiceJsonConverter))]
public enum LivePreviewEngineChoice
{
    Parakeet = 0,
    Whisper = 1,
}

public static class LivePreviewEngineChoices
{
    public const string ParakeetPersistedValue = "Parakeet";
    public const string WhisperPersistedValue = "Whisper";

    public static string ToPersistedValue(LivePreviewEngineChoice choice) => choice switch
    {
        LivePreviewEngineChoice.Whisper => WhisperPersistedValue,
        _ => ParakeetPersistedValue,
    };

    public static LivePreviewEngineChoice ParseOrDefault(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return LivePreviewEngineChoice.Parakeet;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "whisper" or "universal" or "multilingual" => LivePreviewEngineChoice.Whisper,
            _ => LivePreviewEngineChoice.Parakeet,
        };
    }
}

public sealed class LivePreviewEngineChoiceJsonConverter : JsonConverter<LivePreviewEngineChoice>
{
    public override LivePreviewEngineChoice Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.String => LivePreviewEngineChoices.ParseOrDefault(reader.GetString()),
            JsonTokenType.Number when reader.TryGetInt32(out var number) && number == (int)LivePreviewEngineChoice.Whisper =>
                LivePreviewEngineChoice.Whisper,
            _ => LivePreviewEngineChoice.Parakeet,
        };

    public override void Write(
        Utf8JsonWriter writer,
        LivePreviewEngineChoice value,
        JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(LivePreviewEngineChoices.ToPersistedValue(value));
    }
}

/// <summary>A mode this version does not know is shown as Max Stealth; the settings it came with are kept.</summary>
public sealed class MeetingOverlayModeJsonConverter : JsonConverter<MeetingOverlayMode>
{
    public override MeetingOverlayMode Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            reader.Skip();
        }

        return reader.TokenType == JsonTokenType.String &&
            Enum.TryParse<MeetingOverlayMode>(reader.GetString(), ignoreCase: true, out var mode) &&
            Enum.IsDefined(mode)
                ? mode
                : MeetingOverlayMode.MaxStealth;
    }

    public override void Write(Utf8JsonWriter writer, MeetingOverlayMode value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.ToString());
    }
}

public enum DictationRecordingMode
{
    PushToTalk,
    Toggle,
}

public enum PolishProvider
{
    None,
    EgOne,
    Ollama,
    OpenAI,
    Anthropic,
    Gemini,

    /// <summary>S1-mini by Superwhisper, run by the app as EG-1 is. Ref: #841.</summary>
    S1Mini,

    /// <summary>EG-M local meeting summary model (EnviousMeet summaries only, never dictation AI Polish).</summary>
    EgM,
}

public static class PolishProviderKinds
{
    /// <summary>True for a dictation polish model the app downloads and runs itself on this PC: EG-1 and S1-mini.</summary>
    public static bool IsBuiltInLocal(this PolishProvider provider) =>
        provider is PolishProvider.EgOne or PolishProvider.S1Mini;

    /// <summary>True for the local meeting summary model the app downloads and runs for EnviousMeet: EG-M.</summary>
    public static bool IsBuiltInMeetingSummaryLocal(this PolishProvider provider) =>
        provider == PolishProvider.EgM;
}

/// <summary>How long the local EG-1 polish model sits idle before releasing memory (ref: macOS #3853).</summary>
public enum PolishUnloadPolicy
{
    Never = 0,
    Immediately = 1,
    TwoMinutes = 2,
    FiveMinutes = 3,
    TenMinutes = 4,
    FifteenMinutes = 5,
    SixtyMinutes = 6,
}

/// <summary>How long the microphone capture engine stays warm after dictation ends (ref: macOS WarmEnginePolicy).</summary>
public enum MicrophoneWarmPolicy
{
    Off = 0,
    Seconds10 = 1,
    Seconds30 = 2,
    Seconds60 = 3,
    Always = 4,
}

/// <summary>Which window receives dictated text when focus moves between pressing the hotkey and releasing it.</summary>
public enum PasteTargetMode
{
    WhereDictationStarted = 0,
    WhereCursorIsAtRelease = 1,
}

/// <summary>How EnviousWispr delivers dictation into recognized remote desktop and VM viewer windows.</summary>
public enum RemoteDesktopPasteMode
{
    Off = 0,
    SendCtrlV = 1,
}

public enum AppTheme
{
    System,
    Light,
    Dark,
}

public enum OverlayPillPosition
{
    Top,
    Bottom,
}

public enum RecordingPillDesign
{
    Classic,
    ReadingWell,
    LevelRail,
}

public enum RecordingSoundPairing
{
    DustMote,
    VelvetHush,
    MutedConfirm,
    WhisperTick,
    RoundPebble,
    PaperTap,
    SoftHush,
    LowNod,
    CloudPop,
    VelvetTap,
    SatinShift,
    AirGlint,
}

/// <summary>Which spelling English dictation is delivered in. Ref: macOS #3124.</summary>
/// <remarks>
/// A PREFERENCE OF ITS OWN, NOT A LANGUAGE. The engines only ever receive "en" - Parakeet has no language input on
/// Windows and Whisper's language token carries no region - so British is applied to the words after
/// recognition, wherever the take is English: Parakeet's always, and Whisper's when it is locked to or detects
/// English. macOS folds the same choice into its language picker as "English (UK)"; Windows has no language picker
/// for its default engine, so here it is a setting beside the other text features.
/// </remarks>
public enum EnglishSpelling
{
    American,
    British,
}

public static class WhisperLanguageCodes
{
    public static string For(string? language) => LanguageCatalog.NormalizeOrDefault(language);

    /// <summary>The language a take is recognised in: a valid launch override pins it; otherwise the setting as it stands.</summary>
    /// <remarks>The override (ENVIOUSWISPR_ASR_LANGUAGE) is for tooling and journeys; an invalid one is ignored, as before.</remarks>
    public static string Current(string? setting, string? environmentOverride) =>
        TryNormalize(environmentOverride, out var overrideCode)
            ? overrideCode
            : LanguageCatalog.NormalizeOrDefault(setting);

    public static bool TryNormalize(string? value, out string code)
    {
        code = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (string.Equals(trimmed, LanguageCatalog.AutomaticCode, StringComparison.OrdinalIgnoreCase))
        {
            code = LanguageCatalog.AutomaticCode;
            return true;
        }

        if (LanguageCatalog.TryGetEntry(trimmed, out var entry))
        {
            code = entry.LockCode;
            return true;
        }

        return false;
    }
}

public sealed record DictationPreferences(
    FinalAsrEngine FinalEngine,
    string PushToTalkGesture,
    bool WordCorrectionEnabled,
    bool FillerRemovalEnabled,
    bool EmojiFormatterEnabled,
    bool SpokenPunctuationEnabled,
    [property: System.Text.Json.Serialization.JsonConverter(typeof(WhisperLanguageJsonConverter))]
    string WhisperLanguage = LanguageCatalog.AutomaticCode,
    DictationRecordingMode RecordingMode = DictationRecordingMode.PushToTalk,
    string CancelGesture = "Escape",
    bool EscapeRecoveryEnabled = false,
    string QuickAddGesture = "Ctrl+Alt+W",
    bool AutoStopEnabled = false,
    double AutoStopSilenceSeconds = 2.0,
    EnglishSpelling EnglishSpelling = EnglishSpelling.American,
    string PasteLastGesture = DictationPreferences.DefaultPasteLastGesture,
    string CopyLastGesture = "",
    bool CasualModeEnabled = false,
    bool LearnFromEditsEnabled = true,
    bool FixLearnedWordsEnabled = true,
    MicrophoneWarmPolicy WarmMicrophonePolicy = MicrophoneWarmPolicy.Seconds30,
    bool SilentMicWarningsEnabled = true,
    IReadOnlyDictionary<string, string>? SpokenPunctuationStartWords = null,
    bool EnglishPeriodWordEnabled = true,
    string RecordUnpolishedGesture = "",
    string RecordTranslateGesture = "",
    string TranslationTargetLanguage = Dictation.TranslationTargetCatalog.DefaultCode)
{
    public bool Equals(DictationPreferences? other) =>
        other is not null &&
        FinalEngine == other.FinalEngine &&
        string.Equals(PushToTalkGesture, other.PushToTalkGesture, StringComparison.Ordinal) &&
        WordCorrectionEnabled == other.WordCorrectionEnabled &&
        FillerRemovalEnabled == other.FillerRemovalEnabled &&
        EmojiFormatterEnabled == other.EmojiFormatterEnabled &&
        SpokenPunctuationEnabled == other.SpokenPunctuationEnabled &&
        string.Equals(WhisperLanguage, other.WhisperLanguage, StringComparison.Ordinal) &&
        RecordingMode == other.RecordingMode &&
        string.Equals(CancelGesture, other.CancelGesture, StringComparison.Ordinal) &&
        EscapeRecoveryEnabled == other.EscapeRecoveryEnabled &&
        string.Equals(QuickAddGesture, other.QuickAddGesture, StringComparison.Ordinal) &&
        AutoStopEnabled == other.AutoStopEnabled &&
        AutoStopSilenceSeconds.Equals(other.AutoStopSilenceSeconds) &&
        EnglishSpelling == other.EnglishSpelling &&
        string.Equals(PasteLastGesture, other.PasteLastGesture, StringComparison.Ordinal) &&
        string.Equals(CopyLastGesture, other.CopyLastGesture, StringComparison.Ordinal) &&
        CasualModeEnabled == other.CasualModeEnabled &&
        LearnFromEditsEnabled == other.LearnFromEditsEnabled &&
        FixLearnedWordsEnabled == other.FixLearnedWordsEnabled &&
        WarmMicrophonePolicy == other.WarmMicrophonePolicy &&
        SilentMicWarningsEnabled == other.SilentMicWarningsEnabled &&
        SpokenPunctuationRules.StartWordOverridesEqual(SpokenPunctuationStartWords, other.SpokenPunctuationStartWords) &&
        EnglishPeriodWordEnabled == other.EnglishPeriodWordEnabled &&
        string.Equals(RecordUnpolishedGesture, other.RecordUnpolishedGesture, StringComparison.Ordinal) &&
        string.Equals(RecordTranslateGesture, other.RecordTranslateGesture, StringComparison.Ordinal) &&
        string.Equals(TranslationTargetLanguage, other.TranslationTargetLanguage, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(FinalEngine);
        hash.Add(PushToTalkGesture, StringComparer.Ordinal);
        hash.Add(WordCorrectionEnabled);
        hash.Add(FillerRemovalEnabled);
        hash.Add(EmojiFormatterEnabled);
        hash.Add(SpokenPunctuationEnabled);
        hash.Add(WhisperLanguage, StringComparer.Ordinal);
        hash.Add(RecordingMode);
        hash.Add(CancelGesture, StringComparer.Ordinal);
        hash.Add(EscapeRecoveryEnabled);
        hash.Add(QuickAddGesture, StringComparer.Ordinal);
        hash.Add(AutoStopEnabled);
        hash.Add(AutoStopSilenceSeconds);
        hash.Add(EnglishSpelling);
        hash.Add(PasteLastGesture, StringComparer.Ordinal);
        hash.Add(CopyLastGesture, StringComparer.Ordinal);
        hash.Add(CasualModeEnabled);
        hash.Add(LearnFromEditsEnabled);
        hash.Add(FixLearnedWordsEnabled);
        hash.Add(WarmMicrophonePolicy);
        hash.Add(SilentMicWarningsEnabled);
        SpokenPunctuationRules.AddStartWordOverridesToHash(ref hash, SpokenPunctuationStartWords);
        hash.Add(EnglishPeriodWordEnabled);
        hash.Add(RecordUnpolishedGesture, StringComparer.Ordinal);
        hash.Add(RecordTranslateGesture, StringComparer.Ordinal);
        hash.Add(TranslationTargetLanguage, StringComparer.OrdinalIgnoreCase);
        return hash.ToHashCode();
    }
    /// <summary>Paste Last Dictation's default: Wispr Flow's Windows binding for the same action. Ref: #206.</summary>
    /// <remarks>
    /// Measured before it was chosen (issue #206): consuming the Z of Alt+Shift+Z let Windows' Alt+Shift layout toggle
    /// fire once in eight runs, and never with the masking key the hook sends; Ctrl+Alt+V is Paste Special in Office
    /// and AltGr+V is "@" in Hungarian. Copy Last has no default: the tray carries it until someone binds one.
    /// </remarks>
    public const string DefaultPasteLastGesture = "Alt+Shift+Z";

    /// <summary>
    /// The last-dictation shortcuts with any that would clash with a required key left unset.
    /// </summary>
    /// <remarks>
    /// FOR A FILE WRITTEN BEFORE THESE SHORTCUTS EXISTED. It gains the Alt+Shift+Z default on load, and somebody who
    /// had already given Alt+Shift+Z to recording, cancel or Add-a-word would then hold a file the validator refuses
    /// - which resets every setting they have. Their own binding wins; Paste Last starts unset. Ref: #206.
    /// </remarks>
    public DictationPreferences WithoutClashingLastDictationShortcuts()
    {
        var required = new[] { PushToTalkGesture, CancelGesture, QuickAddGesture }
            .Select(value => HotkeyGestureParser.Parse(value).Gesture)
            .ToArray();
        string Settled(string value) =>
            HotkeyGestureParser.ParseOptional(value).Gesture is { } gesture && required.Contains(gesture)
                ? string.Empty
                : value;

        var paste = Settled(PasteLastGesture);
        var copy = Settled(CopyLastGesture);
        if (!string.IsNullOrEmpty(copy) &&
            HotkeyGestureParser.ParseOptional(copy).Gesture == HotkeyGestureParser.ParseOptional(paste).Gesture)
        {
            copy = string.Empty;
        }

        return this with { PasteLastGesture = paste, CopyLastGesture = copy };
    }

    /// <remarks>
    /// CTRL+WIN IS THE RECORDING KEY A FRESH INSTALL STARTS ON: founder decision 2026-09-05 (#66), matching what people
    /// switching from other dictation apps already have in their fingers, and it unlocks the four gestures (hold, double
    /// tap, tap, triple tap) that an ordinary key cannot. Only a fresh install gets it: a saved profile keeps the key it
    /// has, so nobody's F8 changes under them. Verified through the real hook before it became the default (#226, #227).
    /// </remarks>
    public static DictationPreferences Default { get; } = new(
        FinalAsrEngine.Parakeet,
        "Ctrl+Win",
        WordCorrectionEnabled: true,
        FillerRemovalEnabled: true,
        EmojiFormatterEnabled: true,
        SpokenPunctuationEnabled: false,
        WhisperLanguage: LanguageCatalog.AutomaticCode,
        RecordingMode: DictationRecordingMode.PushToTalk,
        // OFF by default, and that is resolved from the founder's priority order rather than
        // chosen: priority one is that dictation works every time it physically can, and a switch
        // that can end a recording early must not be on for anyone who has not asked for it.
        CancelGesture: "Escape",
        // ON for a new install, as the Mac app ships it (#635). A saved profile keeps what it has: the
        // parameter's own default stays off, and the upgrade steps that build from this one pin it off.
        EscapeRecoveryEnabled: true,
        QuickAddGesture: "Ctrl+Alt+W");
}

public enum OpenAiAuthMode
{
    ChatGptPlan,
    ApiKey,
}

public sealed record PolishPreferences(
    PolishProvider Provider,
    string? ModelId,
    string? OllamaEndpoint = null,
    string? EgOneModelId = null,
    PolishUnloadPolicy UnloadPolicy = PolishUnloadPolicy.Never,
    bool OpenAiFasterPolish = false,
    bool AnthropicFasterPolish = false,
    OpenAiAuthMode OpenAiAuthMode = OpenAiAuthMode.ChatGptPlan,
    // THE MODEL LAST CHOSEN FOR EACH PROVIDER (#665). ModelId holds only the current one, so a look at
    // another provider used to lose it. EG-1 keeps its own field above.
    string? OpenAiModelId = null,
    string? AnthropicModelId = null,
    string? GeminiModelId = null,
    string? OllamaModelId = null,
    // S1-MINI'S OWN THREE SETTINGS (#841). Null is the default set. They travel with the provider and model.
    S1ControlSettings? S1Control = null)
{
    /// <summary>The model last chosen for this provider, or null when none was.</summary>
    public string? RememberedModel(PolishProvider provider) => provider switch
    {
        PolishProvider.OpenAI => OpenAiModelId,
        PolishProvider.Anthropic => AnthropicModelId,
        PolishProvider.Gemini => GeminiModelId,
        PolishProvider.Ollama => OllamaModelId,
        _ => null,
    };

    /// <summary>These preferences with the current choice, and the one before them, noted per provider.</summary>
    /// <remarks>
    /// The one before is noted too, so a settings file written before these fields needs no upgrade step: its
    /// choice is noted the moment something changes it.
    /// </remarks>
    public PolishPreferences Remembering(PolishPreferences previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        var before = previous.Noting(previous.Provider, previous.ModelId);
        return (this with
        {
            OpenAiModelId = OpenAiModelId ?? before.OpenAiModelId,
            AnthropicModelId = AnthropicModelId ?? before.AnthropicModelId,
            GeminiModelId = GeminiModelId ?? before.GeminiModelId,
            OllamaModelId = OllamaModelId ?? before.OllamaModelId,
        }).Noting(Provider, ModelId);
    }

    private PolishPreferences Noting(PolishProvider provider, string? modelId) => provider switch
    {
        _ when string.IsNullOrWhiteSpace(modelId) => this,
        PolishProvider.OpenAI => this with { OpenAiModelId = modelId },
        PolishProvider.Anthropic => this with { AnthropicModelId = modelId },
        PolishProvider.Gemini => this with { GeminiModelId = modelId },
        PolishProvider.Ollama => this with { OllamaModelId = modelId },
        _ => this,
    };

    public bool FasterPolishFor(PolishProvider provider) => provider switch
    {
        PolishProvider.OpenAI => OpenAiFasterPolish,
        PolishProvider.Anthropic => AnthropicFasterPolish,
        _ => false,
    };

    public bool EffectiveFasterPolishFor(PolishProvider provider) => provider switch
    {
        PolishProvider.OpenAI when OpenAiAuthMode == OpenAiAuthMode.ChatGptPlan => false,
        _ => FasterPolishFor(provider),
    };

    public PolishPreferences WithFasterPolish(PolishProvider provider, bool enabled) => provider switch
    {
        PolishProvider.OpenAI => this with { OpenAiFasterPolish = enabled },
        PolishProvider.Anthropic => this with { AnthropicFasterPolish = enabled },
        _ => this,
    };

    public static PolishPreferences Default { get; } = new(
        PolishProvider.None,
        ModelId: null,
        OllamaEndpoint: null,
        EgOneModelId: null,
        UnloadPolicy: PolishUnloadPolicy.Never);
}

public sealed record HistoryPreferences(bool IsEnabled, int RetentionDays)
{
    // Zero keeps every entry until the person deletes it, and it is what History starts with (#727).
    public static HistoryPreferences Default { get; } = new(IsEnabled: true, RetentionDays: 0);
}

public sealed record ObservabilityPreferences(
    bool LocalDiagnosticsEnabled,
    int DiagnosticRetentionDays,
    bool ShareAnonymousTelemetry,
    bool SendCrashReports = true)
{
    public static ObservabilityPreferences Default { get; } = new(
        LocalDiagnosticsEnabled: true,
        DiagnosticRetentionDays: 14,
        ShareAnonymousTelemetry: true,
        SendCrashReports: true);

    public bool ShareUsageMetrics => ShareAnonymousTelemetry;
}

/// <summary>A live words engine this build does not know reads as null, which follows dictation.</summary>
public sealed class MeetingLiveWordsEngineJsonConverter : JsonConverter<LivePreviewEngineChoice?>
{
    public override bool HandleNull => true;

    public override LivePreviewEngineChoice? Read(
        ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        reader.Skip();
        foreach (var choice in Enum.GetValues<LivePreviewEngineChoice>())
        {
            if (string.Equals(value, LivePreviewEngineChoices.ToPersistedValue(choice), StringComparison.OrdinalIgnoreCase))
            {
                return choice;
            }
        }

        return null;
    }

    public override void Write(Utf8JsonWriter writer, LivePreviewEngineChoice? value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value is { } choice ? LivePreviewEngineChoices.ToPersistedValue(choice) : null);
}

/// <summary>A live words language this build does not know reads as null, which follows dictation.</summary>
public sealed class MeetingLiveWordsLanguageJsonConverter : JsonConverter<string?>
{
    public override bool HandleNull => true;

    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        reader.Skip();
        return !string.IsNullOrWhiteSpace(value) && LanguageCatalog.TryNormalizeStoredCode(value, out var code) ? code : null;
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}

public enum OtherAudioBehavior
{
    Off = 0,
    TurnDown = 1,
    Mute = 2,
    Pause = 3,
}

public enum MeetingCallDetectionMode
{
    Off = 0,
    Ask = 1,
    AutoStart = 2,
}

public sealed record MeetingPreferences(
    PolishProvider SummaryProvider = PolishProvider.None,
    string? SummaryModelId = null,
    string? SummaryOllamaEndpoint = null,
    bool PauseDictationDuringMeetings = false,
    string? SummaryUserName = null,
    string? SummaryUserContext = null,
    // Nothing reads this any more, and only the move from settings version 52 reads RecordingNoticeAccepted. They
    // stay because a settings file that holds a name the app does not know is refused, and 1.1.0 saved both.
    bool ShowOnboardingIntro = true,
    MeetingCallDetectionMode CallDetectionMode = MeetingCallDetectionMode.Ask,
    bool LiveWordsEnabled = true,
    bool FollowCallMuteInMeetings = true,
    string? TranscriptEngineId = null,
    string? TranscriptLanguageCode = null,
    bool RecordingNoticeAccepted = false,
    // THE SUMMARY MODEL LAST NAMED FOR EACH SERVICE (#700), as polish keeps its own (#665). SummaryModelId
    // holds only the current one, so changing service used to hand the next one a name that was not its own.
    string? SummaryOpenAiModelId = null,
    string? SummaryAnthropicModelId = null,
    string? SummaryGeminiModelId = null,
    string? SummaryOllamaModelId = null,
    // Write a summary by itself when a meeting ends (#904). On for everybody who has not set it, as on the Mac
    // (#919); with no summary service chosen nothing is written or sent. This is the only place the default is decided.
    bool WriteSummaryWhenMeetingEnds = true,
    // Programs the person added as call apps (#913). They name folders on this PC, so they stay out of a profile.
    IReadOnlyList<AddedCallApp>? AddedCallApps = null,
    // The call apps switched off on the Call Apps tab, by CallAppCatalog.Switches id. Everything else is on, so a
    // call app a later version learns starts on. An added app carries its own switch.
    IReadOnlyList<string>? CallAppsOff = null,
    // Record the microphone and not the sound this PC plays. MeetingCoordinator reads it once, when a recording starts.
    bool RecordOnlyMyVoice = false,
    // The engine and language of the words shown while a meeting records. Null follows dictation; once chosen, dictation's
    // own Live Preview settings no longer reach meetings.
    [property: JsonConverter(typeof(MeetingLiveWordsEngineJsonConverter))]
    LivePreviewEngineChoice? LiveWordsEngine = null,
    [property: JsonConverter(typeof(MeetingLiveWordsLanguageJsonConverter))]
    string? LiveWordsLanguageCode = null,
    // What floats on the screen while a meeting is recorded.
    [property: JsonConverter(typeof(MeetingOverlayModeJsonConverter))]
    MeetingOverlayMode RecordingOverlayMode = MeetingOverlayMode.MaxStealth,
    // Where the person put it, in this PC's screen pixels, so it stays out of a profile. Null: the start place.
    MeetingOverlayPlace? RecordingOverlayPlace = null)
{
    [JsonIgnore]
    public IReadOnlyList<string> EffectiveCallAppsOff => CallAppsOff ?? [];

    [JsonIgnore]
    public IReadOnlyList<AddedCallApp> EffectiveAddedCallApps => AddedCallApps ?? [];

    /// <summary>The model named for this service before, or null when none was.</summary>
    public string? RememberedSummaryModel(PolishProvider provider) => provider switch
    {
        PolishProvider.OpenAI => SummaryOpenAiModelId,
        PolishProvider.Anthropic => SummaryAnthropicModelId,
        PolishProvider.Gemini => SummaryGeminiModelId,
        PolishProvider.Ollama => SummaryOllamaModelId,
        _ => null,
    };

    /// <summary>Whether any service has a model noted: never, in settings saved before they were.</summary>
    [JsonIgnore]
    public bool HasRememberedSummaryModel =>
        (SummaryOpenAiModelId ?? SummaryAnthropicModelId ?? SummaryGeminiModelId ?? SummaryOllamaModelId) is not null;

    /// <summary>These preferences, noting a change of summary service or model, and the choice before it.</summary>
    public MeetingPreferences Remembering(MeetingPreferences previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        // Settings taken in from elsewhere may name none, so what this PC already noted is kept.
        var kept = this with
        {
            SummaryOpenAiModelId = SummaryOpenAiModelId ?? previous.SummaryOpenAiModelId,
            SummaryAnthropicModelId = SummaryAnthropicModelId ?? previous.SummaryAnthropicModelId,
            SummaryGeminiModelId = SummaryGeminiModelId ?? previous.SummaryGeminiModelId,
            SummaryOllamaModelId = SummaryOllamaModelId ?? previous.SummaryOllamaModelId,
        };
        if (SummaryProvider == previous.SummaryProvider && SummaryModelId == previous.SummaryModelId)
        {
            return kept;
        }

        // The choice before this one is noted only where nothing is: an imported name is not written over.
        var noted = previous.SummaryModelId is { } before &&
            kept.RememberedSummaryModel(previous.SummaryProvider) is null
                ? kept.Noting(previous.SummaryProvider, before)
                : kept;
        // Noted even when blank: an emptied box means the service's default from now on.
        return noted.Noting(SummaryProvider, SummaryModelId);
    }

    private MeetingPreferences Noting(PolishProvider provider, string? modelId) => provider switch
    {
        PolishProvider.OpenAI => this with { SummaryOpenAiModelId = modelId },
        PolishProvider.Anthropic => this with { SummaryAnthropicModelId = modelId },
        PolishProvider.Gemini => this with { SummaryGeminiModelId = modelId },
        PolishProvider.Ollama => this with { SummaryOllamaModelId = modelId },
        _ => this,
    };

    public static MeetingPreferences Default { get; } = new();
}

public sealed record UserPreferences(
    DictationPreferences Dictation,
    PolishPreferences Polish,
    HistoryPreferences History,
    AppTheme Theme,
    bool LivePreviewEnabled = false,
    OverlayPillPosition OverlayPosition = OverlayPillPosition.Top,
    RecordingPillDesign PillDesignWithoutWords = RecordingPillDesign.Classic,
    RecordingPillDesign PillDesignWithWords = RecordingPillDesign.ReadingWell,
    bool PlayRecordingSounds = true,
    RecordingSoundPairing RecordingSoundPairing = RecordingSoundPairing.WhisperTick,
    bool CopyInsteadOfPaste = false,
    [property: JsonConverter(typeof(LivePreviewEngineChoiceJsonConverter))]
    LivePreviewEngineChoice LivePreviewEngine = LivePreviewEngineChoice.Parakeet,
    PasteTargetMode PasteTargetMode = PasteTargetMode.WhereDictationStarted,
    bool SmartInsertionEnabled = true,
    IReadOnlyDictionary<string, int>? InputChannelByDeviceId = null,
    OtherAudioBehavior OtherAudioBehavior = OtherAudioBehavior.Off,
    RemoteDesktopPasteMode RemoteDesktopPasteMode = RemoteDesktopPasteMode.Off,
    bool ExcludeDictationsFromClipboardHistory = true,
    bool ShowTrayUpdateAlert = true,
    MeetingPreferences? Meetings = null,
    bool ShowBluetoothTips = true,
    bool InstallUpdatesAutomatically = true,
    // Reads the window a dictation starts in: lays out emails and spells names as shown. Only with AI polish on.
    bool ScreenAwarenessEnabled = true,
    // Process names of apps whose windows are never read.
    IReadOnlyList<string>? ScreenSkippedApps = null)
{
    /// <summary>The most apps the skip list holds.</summary>
    public const int MaximumScreenSkippedApps = 100;

    [JsonIgnore]
    public MeetingPreferences EffectiveMeetings => Meetings ?? MeetingPreferences.Default;

    public static UserPreferences Default { get; } = new(
        DictationPreferences.Default,
        PolishPreferences.Default,
        HistoryPreferences.Default,
        AppTheme.System,
        LivePreviewEnabled: false,
        OverlayPosition: OverlayPillPosition.Top,
        PillDesignWithoutWords: RecordingPillDesign.Classic,
        PillDesignWithWords: RecordingPillDesign.ReadingWell,
        PlayRecordingSounds: true,
        RecordingSoundPairing: RecordingSoundPairing.WhisperTick,
        CopyInsteadOfPaste: false,
        LivePreviewEngine: LivePreviewEngineChoice.Parakeet,
        PasteTargetMode: PasteTargetMode.WhereDictationStarted,
        SmartInsertionEnabled: true,
        InputChannelByDeviceId: null,
        OtherAudioBehavior: OtherAudioBehavior.Off,
        RemoteDesktopPasteMode: RemoteDesktopPasteMode.Off,
        ExcludeDictationsFromClipboardHistory: true,
        ShowTrayUpdateAlert: true,
        Meetings: null,
        ShowBluetoothTips: true,
        InstallUpdatesAutomatically: true,
        ScreenAwarenessEnabled: true,
        ScreenSkippedApps: null);
}
