using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Meetings;

/// <summary>Describes a local speech engine choice available for EnviousMeet final transcription.</summary>
public sealed record MeetingTranscriptEngineOption(
    FinalAsrEngine Engine,
    string PersistedId,
    string DisplayName,
    bool IsInstalled);

/// <summary>Catalog, preference normalization, language compatibility, and fallback copy for EnviousMeet ASR routing.</summary>
public static class MeetingTranscriptEngineCatalog
{
    private const string MatchDictationToken = "match";
    private const string MatchDictationTokenDash = "match-dictation";
    private const string MatchDictationTokenAlias = "dictation";

    /// <summary>All local final speech engines shipped by EnviousWispr, in display order.</summary>
    public static IReadOnlyList<FinalAsrEngine> AllEngines { get; } =
        SpeechModels.All.Select(model => model.Engine).ToArray();

    /// <summary>Parses a persisted preference ID, runtime worker ID, or core model ID into a <see cref="FinalAsrEngine"/>.</summary>
    public static bool TryParseEngine(string? value, out FinalAsrEngine engine)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            engine = default;
            return false;
        }

        var trimmed = value.Trim();
        var modelToken = trimmed.Split(':', 2)[0];

        if (string.Equals(modelToken, FinalAsrEngineChoices.ParakeetPersistedValue, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(modelToken, ParakeetModelIds.Final, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(modelToken, ParakeetModelIds.LegacyV3, StringComparison.OrdinalIgnoreCase))
        {
            engine = FinalAsrEngine.Parakeet;
            return true;
        }

        if (string.Equals(modelToken, FinalAsrEngineChoices.WhisperPersistedValue, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(modelToken, WhisperModelIds.Final, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(modelToken, WhisperModelIds.Preview, StringComparison.OrdinalIgnoreCase))
        {
            engine = FinalAsrEngine.Whisper;
            return true;
        }

        // The stored choice or the model id of either Cohere size.
        foreach (var model in new[] { SpeechModels.CohereLarge, SpeechModels.CohereSmall })
        {
            if (string.Equals(modelToken, FinalAsrEngineChoices.ToPersistedValue(model.Engine), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(modelToken, model.ModelId, StringComparison.OrdinalIgnoreCase))
            {
                engine = model.Engine;
                return true;
            }
        }

        engine = default;
        return false;
    }

    /// <summary>Normalizes a user-configured <see cref="MeetingPreferences.TranscriptEngineId"/> value (null = match dictation).</summary>
    public static string? NormalizePreferenceEngineId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, MatchDictationToken, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, MatchDictationTokenDash, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, MatchDictationTokenAlias, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return TryParseEngine(trimmed, out var parsed)
            ? FinalAsrEngineChoices.ToPersistedValue(parsed)
            : trimmed;
    }

    /// <summary>Returns true if <paramref name="value"/> is null (match dictation) or names a recognized speech engine.</summary>
    public static bool IsValidPreferenceEngineId(string? value) =>
        value is null ||
        (!string.IsNullOrWhiteSpace(value) && TryParseEngine(value, out _));

    /// <summary>Normalizes a configured <see cref="MeetingPreferences.TranscriptLanguageCode"/> value (null = match dictation).</summary>
    public static string? NormalizePreferenceLanguageCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, MatchDictationToken, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, MatchDictationTokenDash, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, MatchDictationTokenAlias, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return LanguageCatalog.TryNormalizeStoredCode(trimmed, out var canonical)
            ? canonical
            : trimmed;
    }

    /// <summary>Returns true when <paramref name="value"/> is null (match dictation), "auto", or a canonical ISO language code.</summary>
    public static bool IsValidPreferenceLanguageCode(string? value) =>
        value is null || LanguageCatalog.IsCanonicalStoredCode(value);

    /// <summary>Resolves which <see cref="FinalAsrEngine"/> the preference or override requests, falling back to dictation.</summary>
    public static FinalAsrEngine ResolveRequestedEngine(string? configuredEngineId, FinalAsrEngine dictationEngine) =>
        TryParseEngine(configuredEngineId, out var parsed)
            ? parsed
            : dictationEngine;

    /// <summary>
    /// The engines a finished meeting tries, in order, when the one it wanted cannot start: the
    /// dictation engine first, and for a Cohere model then the other size, Whisper and Parakeet.
    /// </summary>
    public static IReadOnlyList<FinalAsrEngine> FallbackEngines(FinalAsrEngine target, FinalAsrEngine dictationEngine)
    {
        FinalAsrEngine[] forTarget = target switch
        {
            FinalAsrEngine.CohereLarge =>
                [dictationEngine, FinalAsrEngine.CohereSmall, FinalAsrEngine.Whisper, FinalAsrEngine.Parakeet],
            FinalAsrEngine.CohereSmall =>
                [dictationEngine, FinalAsrEngine.CohereLarge, FinalAsrEngine.Whisper, FinalAsrEngine.Parakeet],
            FinalAsrEngine.Parakeet or FinalAsrEngine.Whisper => [dictationEngine],
        };
        return forTarget.Where(engine => engine != target).Distinct().ToArray();
    }

    /// <summary>Resolves the effective meeting transcription language code ("auto" or canonical ISO code).</summary>
    public static string ResolveRequestedLanguageCode(string? configuredLanguageCode, string? dictationLanguageCode)
    {
        if (!string.IsNullOrWhiteSpace(configuredLanguageCode))
        {
            return LanguageCatalog.NormalizeOrDefault(configuredLanguageCode);
        }

        return LanguageCatalog.NormalizeOrDefault(dictationLanguageCode);
    }

    /// <summary>Returns the human-readable engine name for UI metadata, never returning raw internal model IDs when known.</summary>
    public static string DisplayNameForEngine(FinalAsrEngine engine) => SpeechModels.For(engine).Name;

    /// <summary>Returns a user-facing fallback explanation when the configured/requested engine could not be used.</summary>
    public static string BuildUnavailableFallbackNote(
        FinalAsrEngine usedEngine,
        FinalAsrEngine requestedEngine,
        bool notInstalled)
    {
        var usedName = DisplayNameForEngine(usedEngine);
        var requestedName = DisplayNameForEngine(requestedEngine);
        return notInstalled
            ? $"Used {usedName} because {requestedName} is not installed on this PC."
            : $"Used {usedName} because {requestedName} was unavailable.";
    }

    /// <summary>Returns a user-facing fallback explanation when the requested engine does not support the chosen language.</summary>
    public static string BuildUnsupportedLanguageFallbackNote(
        FinalAsrEngine usedEngine,
        FinalAsrEngine requestedEngine,
        string languageCode)
    {
        var usedName = DisplayNameForEngine(usedEngine);
        var requestedName = DisplayNameForEngine(requestedEngine);
        var languageName = LanguageCatalog.EnglishNameFor(languageCode);
        return $"Used {usedName} because {requestedName} does not support {languageName}.";
    }
}
