using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Core.Presentation;

public sealed record SettingsSearchFallbackStep(
    string ElementName,
    string? RevealHint = null);

public sealed record SettingsSearchEntry(
    string Id,
    string DisplayName,
    string SectionTitle,
    string PageTag,
    string? TabKey,
    string TargetElementName,
    string FallbackElementName,
    string Keywords,
    double ScoreAdjustment = 0,
    string? FallbackRevealHint = null,
    IReadOnlyList<SettingsSearchFallbackStep>? AdditionalFallbacks = null,
    string? TargetRevealHint = null)
{
    public IEnumerable<SettingsSearchFallbackStep> EnumerateFallbackSteps()
    {
        if (!string.IsNullOrWhiteSpace(FallbackElementName))
        {
            yield return new SettingsSearchFallbackStep(FallbackElementName, FallbackRevealHint);
        }

        if (AdditionalFallbacks is not null)
        {
            foreach (var step in AdditionalFallbacks)
            {
                if (!string.IsNullOrWhiteSpace(step.ElementName))
                {
                    yield return step;
                }
            }
        }
    }

    public string? ResolveRevealHint(string? landedElementName, bool landedOnTarget)
    {
        if (landedOnTarget)
        {
            return TargetRevealHint;
        }

        if (string.IsNullOrWhiteSpace(landedElementName))
        {
            return null;
        }

        foreach (var step in EnumerateFallbackSteps())
        {
            if (string.Equals(step.ElementName, landedElementName, StringComparison.Ordinal))
            {
                return step.RevealHint;
            }
        }

        return null;
    }

    public override string ToString() => DisplayName;
}

public sealed record SettingsSearchMatch(
    SettingsSearchEntry Entry,
    double Score);

/// <summary>
/// Full, ranked settings search catalog covering every page, section, and setting across the app
/// with invisible-character normalization, synonym matching, and exact XAML target metadata.
/// </summary>
public static class SettingsSearchCatalog
{
    public const int DefaultMaxResults = 12;

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "as", "at", "by", "during", "for", "from", "in",
        "into", "is", "of", "on", "or", "the", "to", "when", "while", "with",
    };

    private static readonly HashSet<string> GenericDomainWords = new(StringComparer.Ordinal)
    {
        "app", "dictate", "dictation", "option", "options", "record", "recording", "setting", "settings",
    };

    // What another language leaves out or counts for little, beside the English words: its own text
    // names products and Windows things in English too.
    private static readonly Dictionary<string, (string[] Stop, string[] Generic)> LanguageWords = new(StringComparer.Ordinal)
    {
        ["de"] = (
            ["der", "die", "das", "den", "dem", "ein", "eine", "und", "oder", "mit", "fur", "im", "zu", "zum", "zur", "von", "beim", "bei", "auf", "wenn", "ich"],
            ["diktat", "diktieren", "einstellung", "einstellungen", "aufnahme", "aufnehmen"]),
        ["es"] = (
            ["el", "la", "los", "las", "un", "una", "de", "del", "al", "y", "o", "con", "para", "en", "cuando", "por"],
            ["dictado", "dictar", "ajuste", "ajustes", "opcion", "opciones", "grabacion", "grabar"]),
        ["fr"] = (
            ["le", "la", "les", "l", "un", "une", "des", "du", "de", "d", "et", "ou", "avec", "pour", "dans", "au", "aux", "en", "quand", "sur"],
            ["dictee", "dicter", "reglage", "reglages", "enregistrement", "enregistrer"]),
    };

    private static readonly SettingsSearchEntry[] BuiltEntries = BuildEntries();

    private static readonly ConcurrentDictionary<string, LanguageIndex> Indexes = new(StringComparer.Ordinal);

    /// <summary>Every entry in English, as it is written; <see cref="Search"/> answers in the app's language.</summary>
    public static IReadOnlyList<SettingsSearchEntry> Entries => BuiltEntries;

    private static LanguageIndex IndexFor(LocCatalog words) =>
        Indexes.GetOrAdd(words.Language, _ => BuildIndex(words));

    private static LanguageIndex BuildIndex(LocCatalog words)
    {
        var stop = new HashSet<string>(StopWords, StringComparer.Ordinal);
        var generic = new HashSet<string>(GenericDomainWords, StringComparer.Ordinal);
        if (LanguageWords.TryGetValue(words.Language, out var own))
        {
            stop.UnionWith(own.Stop);
            generic.UnionWith(own.Generic);
        }

        var entries = BuiltEntries
            .Select((entry, position) =>
            {
                if (words.Language == LocCatalog.English.Language)
                {
                    return CreateIndexedEntry(entry, entry.Keywords, position);
                }

                return CreateIndexedEntry(Translate(entry, words), words.T(entry.Keywords), position);
            })
            .ToArray();
        return new LanguageIndex(entries, BuildTokenWeights(entries, stop, generic), stop, generic);
    }

    // The words a person reads. Ids, pages and element names stay as written.
    private static SettingsSearchEntry Translate(SettingsSearchEntry entry, LocCatalog words)
    {
        string? Hint(string? english) => english is null ? null : words.T(english);
        return entry with
        {
            DisplayName = words.T(entry.DisplayName),
            SectionTitle = words.T(entry.SectionTitle),
            FallbackRevealHint = Hint(entry.FallbackRevealHint),
            TargetRevealHint = Hint(entry.TargetRevealHint),
            AdditionalFallbacks = entry.AdditionalFallbacks?
                .Select(step => step with { RevealHint = Hint(step.RevealHint) })
                .ToArray(),
        };
    }

    /// <summary>
    /// Normalizes text by stripping invisible format characters and variation selectors, folding German
    /// sharp-s and diacritics, lowercasing, and splitting punctuation into single word spaces.
    /// </summary>
    public static string NormalizeText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var foldedSharpS = text
            .Replace("ß", "ss", StringComparison.Ordinal)
            .Replace("ẞ", "ss", StringComparison.Ordinal);

        var cleaned = new StringBuilder(foldedSharpS.Length);
        foreach (var rune in foldedSharpS.EnumerateRunes())
        {
            if (IsIgnoredInvisibleRune(rune))
            {
                continue;
            }

            cleaned.Append(rune.ToString());
        }

        if (cleaned.Length == 0)
        {
            return string.Empty;
        }

        var decomposed = cleaned.ToString().Normalize(NormalizationForm.FormD);
        var normalized = new StringBuilder(decomposed.Length);
        var pendingSpace = false;

        foreach (var rune in decomposed.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category == UnicodeCategory.NonSpacingMark || IsIgnoredInvisibleRune(rune))
            {
                continue;
            }

            if (Rune.IsLetterOrDigit(rune))
            {
                if (pendingSpace && normalized.Length > 0)
                {
                    normalized.Append(' ');
                }

                pendingSpace = false;
                var lower = rune.ToString().ToLowerInvariant();
                normalized.Append(lower);
            }
            else if (normalized.Length > 0)
            {
                pendingSpace = true;
            }
        }

        return normalized.ToString().Trim();
    }

    public static IReadOnlyList<SettingsSearchMatch> Search(string? query, int maxResults = DefaultMaxResults) =>
        SearchIn(Loc.Current, query, maxResults);

    internal static IReadOnlyList<SettingsSearchMatch> SearchIn(LocCatalog words, string? query, int maxResults = DefaultMaxResults)
    {
        if (maxResults <= 0)
        {
            return [];
        }

        var normalizedQuery = NormalizeText(query);
        if (string.IsNullOrEmpty(normalizedQuery))
        {
            return [];
        }

        var queryTokens = normalizedQuery
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (queryTokens.Length == 0)
        {
            return [];
        }

        var matches = new List<(SettingsSearchMatch Match, int OriginalIndex)>();

        // Someone using the app in another language may still type the English name or word, so each entry
        // is scored both ways and keeps its better score. What is shown is always the app's language.
        var index = IndexFor(words);
        var english = IndexFor(LocCatalog.English);
        foreach (var item in index.Entries)
        {
            var found = TryScore(index, item, normalizedQuery, queryTokens, out var score);
            if (!ReferenceEquals(index, english)
                && TryScore(english, english.Entries[item.OriginalIndex], normalizedQuery, queryTokens, out var englishScore)
                && (!found || englishScore > score))
            {
                found = true;
                score = englishScore;
            }

            if (found)
            {
                matches.Add((new SettingsSearchMatch(item.Entry, score), item.OriginalIndex));
            }
        }

        return matches
            .OrderByDescending(static pair => pair.Match.Score)
            .ThenBy(static pair => pair.OriginalIndex)
            .Take(maxResults)
            .Select(static pair => pair.Match)
            .ToArray();
    }

    private static bool TryScore(
        LanguageIndex index,
        IndexedEntry item,
        string normalizedQuery,
        string[] queryTokens,
        out double score)
    {
        score = 0;
        var title = item.TitleNormalized;
        var section = item.SectionNormalized;
        var keywords = item.KeywordsNormalized;

        if (string.Equals(title, normalizedQuery, StringComparison.Ordinal))
        {
            score += 360;
        }
        else if (title.StartsWith(normalizedQuery, StringComparison.Ordinal))
        {
            score += 220;
        }
        else if (title.Contains(normalizedQuery, StringComparison.Ordinal))
        {
            score += 125;
        }

        if (string.Equals(section, normalizedQuery, StringComparison.Ordinal))
        {
            score += 130;
        }

        if (keywords.Contains(normalizedQuery, StringComparison.Ordinal))
        {
            score += 65;
            if (queryTokens.Length > 1 && ContainsWholePhrase(keywords, normalizedQuery))
            {
                score += 45;
            }
        }

        var specificTokenCount = queryTokens.Count(t => !index.StopWords.Contains(t) && !index.GenericWords.Contains(t));
        var matchedTokenCount = 0;
        var matchedSpecificCount = 0;
        double maxRawTokenScore = 0;

        foreach (var token in queryTokens)
        {
            var rawTokenScore = ScoreToken(item, token);
            if (rawTokenScore > 0)
            {
                matchedTokenCount++;
                maxRawTokenScore = Math.Max(maxRawTokenScore, rawTokenScore);
                score += rawTokenScore * GetTokenWeight(index, token);
                if (!index.StopWords.Contains(token) && !index.GenericWords.Contains(token))
                {
                    matchedSpecificCount++;
                }
            }
        }

        if (matchedTokenCount == 0)
        {
            score = 0;
            return false;
        }

        if (matchedSpecificCount >= 2)
        {
            score += (matchedSpecificCount - 1) * 65.0;
            if (matchedSpecificCount == specificTokenCount)
            {
                score += 140.0;
            }
        }
        else if (queryTokens.Length > 1 && matchedTokenCount == queryTokens.Length)
        {
            score += 160.0;
        }
        else if (queryTokens.Length > 1 && maxRawTokenScore < 35 && matchedTokenCount < 2)
        {
            score = 0;
            return false;
        }

        score += item.Entry.ScoreAdjustment;
        return score > 0;
    }

    private static Dictionary<string, double> BuildTokenWeights(
        IndexedEntry[] entries,
        HashSet<string> stopWords,
        HashSet<string> genericWords)
    {
        var docCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in entries)
        {
            var uniqueTerms = new HashSet<string>(item.TitleWords, StringComparer.Ordinal);
            uniqueTerms.UnionWith(item.KeywordWords);
            uniqueTerms.UnionWith(item.SectionWords);
            foreach (var term in uniqueTerms)
            {
                docCounts[term] = docCounts.TryGetValue(term, out var count) ? count + 1 : 1;
            }
        }

        var totalDocs = (double)entries.Length;
        var logDenominator = Math.Log(totalDocs + 1.5);
        var weights = new Dictionary<string, double>(docCounts.Count, StringComparer.Ordinal);
        foreach (var (term, df) in docCounts)
        {
            var idf = logDenominator > 0
                ? Math.Log((totalDocs + 1.0) / (df + 0.5)) / logDenominator
                : 1.0;

            if (stopWords.Contains(term))
            {
                weights[term] = 0.12;
            }
            else if (genericWords.Contains(term))
            {
                weights[term] = 0.22 + (0.14 * idf);
            }
            else
            {
                weights[term] = 0.35 + (0.95 * idf);
            }
        }

        return weights;
    }

    private static double GetTokenWeight(LanguageIndex index, string token)
    {
        if (index.TokenWeights.TryGetValue(token, out var exactWeight))
        {
            return exactWeight;
        }

        if (index.StopWords.Contains(token))
        {
            return 0.12;
        }

        if (index.GenericWords.Contains(token))
        {
            return 0.26;
        }

        return 0.85;
    }

    private static double ScoreToken(IndexedEntry item, string token)
    {
        double best = 0;

        foreach (var word in item.TitleWords)
        {
            if (string.Equals(word, token, StringComparison.Ordinal))
            {
                best = Math.Max(best, 115);
            }
            else if (word.StartsWith(token, StringComparison.Ordinal))
            {
                best = Math.Max(best, 75);
            }
            else if (token.Length >= 3 && word.Contains(token, StringComparison.Ordinal))
            {
                best = Math.Max(best, 42);
            }
        }

        if (item.TitleNormalized.Contains(token, StringComparison.Ordinal))
        {
            best = Math.Max(best, 38);
        }

        foreach (var word in item.KeywordWords)
        {
            if (string.Equals(word, token, StringComparison.Ordinal))
            {
                best = Math.Max(best, 52);
            }
            else if (word.StartsWith(token, StringComparison.Ordinal))
            {
                best = Math.Max(best, 30);
            }
            else if (token.Length >= 4 && word.Contains(token, StringComparison.Ordinal))
            {
                best = Math.Max(best, 16);
            }
        }

        foreach (var word in item.SectionWords)
        {
            if (string.Equals(word, token, StringComparison.Ordinal))
            {
                best = Math.Max(best, 26);
            }
            else if (word.StartsWith(token, StringComparison.Ordinal))
            {
                best = Math.Max(best, 15);
            }
        }

        if (best == 0 && token.Length >= 4)
        {
            foreach (var word in item.TitleWords.Concat(item.KeywordWords))
            {
                if (IsWithinOneEdit(token, word))
                {
                    return 14;
                }
            }
        }

        return best;
    }

    private static bool IsWithinOneEdit(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 1 || Math.Min(a.Length, b.Length) < 3)
        {
            return false;
        }

        if (a.Length == b.Length)
        {
            var diffs = 0;
            var first = -1;
            var second = -1;
            for (var i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                {
                    diffs++;
                    if (diffs == 1)
                    {
                        first = i;
                    }
                    else if (diffs == 2)
                    {
                        second = i;
                    }
                    else
                    {
                        return false;
                    }
                }
            }

            return diffs == 1 || (diffs == 2 && second == first + 1 && a[first] == b[second] && a[second] == b[first]);
        }

        var shorter = a.Length < b.Length ? a : b;
        var longer = a.Length < b.Length ? b : a;
        var s = 0;
        var l = 0;
        var skipped = false;
        while (s < shorter.Length && l < longer.Length)
        {
            if (shorter[s] == longer[l])
            {
                s++;
                l++;
            }
            else
            {
                if (skipped)
                {
                    return false;
                }

                skipped = true;
                l++;
            }
        }

        return true;
    }

    private static bool ContainsWholePhrase(string haystack, string phrase)
    {
        var index = 0;
        while ((index = haystack.IndexOf(phrase, index, StringComparison.Ordinal)) >= 0)
        {
            var leftBoundary = index == 0 || haystack[index - 1] == ' ';
            var end = index + phrase.Length;
            var rightBoundary = end == haystack.Length || haystack[end] == ' ';
            if (leftBoundary && rightBoundary)
            {
                return true;
            }

            index++;
        }

        return false;
    }

    private static bool IsIgnoredInvisibleRune(Rune rune)
    {
        if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
        {
            return true;
        }

        var value = rune.Value;
        return (value >= 0xFE00 && value <= 0xFE0F)
            || (value >= 0xE0100 && value <= 0xE01EF);
    }

    private static IndexedEntry CreateIndexedEntry(SettingsSearchEntry entry, string keywords, int index)
    {
        var titleNormalized = NormalizeText(entry.DisplayName);
        var sectionNormalized = NormalizeText(entry.SectionTitle);
        var keywordsNormalized = NormalizeText(keywords);

        return new IndexedEntry(
            entry,
            index,
            titleNormalized,
            SplitWords(titleNormalized),
            sectionNormalized,
            SplitWords(sectionNormalized),
            keywordsNormalized,
            SplitWords(keywordsNormalized));
    }

    private static string[] SplitWords(string normalized) =>
        string.IsNullOrEmpty(normalized)
            ? []
            : normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

    private static SettingsSearchEntry[] BuildEntries() =>
    [
        // Dictation > Engine & Language
        new("dictation.engine", "Transcription Engine", "Dictation Settings", "settings-dictation", "engine", "EngineChooserPanel", "ChangeEngineButton", "speech recognition model parakeet whisper accuracy speed", ScoreAdjustment: 6, AdditionalFallbacks: [new("TranscriptionEngineSection")]),
        new("dictation.engine.parakeet", "Parakeet speech model", "Engine · Dictation Settings", "settings-dictation", "engine", "ParakeetModelRow", "ChangeEngineButton", "default english europe automatic offline speech", FallbackRevealHint: "Choose Change or click the model row to show speech models.", AdditionalFallbacks: [new("TranscriptionEngineSection", "Choose Change or click the model row to show speech models.")]),
        new("dictation.engine.whisper", "Whisper speech model", "Engine · Dictation Settings", "settings-dictation", "engine", "WhisperModelRow", "ChangeEngineButton", "multilingual speech languages global 99 languages", FallbackRevealHint: "Choose Change or click the model row to show speech models.", AdditionalFallbacks: [new("TranscriptionEngineSection", "Choose Change or click the model row to show speech models.")]),
        new("dictation.engine.cohere-large", "Cohere Large speech model", "Engine · Dictation Settings", "settings-dictation", "engine", "CohereLargeModelRow", "ChangeEngineButton", "accurate multilingual 14 languages offline speech", FallbackRevealHint: "Choose Change or click the model row to show speech models.", AdditionalFallbacks: [new("TranscriptionEngineSection", "Choose Change or click the model row to show speech models.")]),
        new("dictation.engine.cohere-small", "Cohere Small speech model", "Engine · Dictation Settings", "settings-dictation", "engine", "CohereSmallModelRow", "ChangeEngineButton", "small multilingual 14 languages offline speech", FallbackRevealHint: "Choose Change or click the model row to show speech models.", AdditionalFallbacks: [new("TranscriptionEngineSection", "Choose Change or click the model row to show speech models.")]),
        new("dictation.engine.language", "Spoken language", "Engine · Dictation Settings", "settings-dictation", "engine", "WhisperLanguageRow", "TranscriptionEngineSection", "dictation language whisper speech input language auto detect lock locale"),
        new("keybinds.auto-stop", "Stop recording when I stop speaking", "Engine · Dictation Settings", "settings-dictation", "engine", "AutoStopToggle", "TranscriptionEngineSection", "auto-stop on silence automatic stop timeout quiet seconds"),
        new("keybinds.auto-stop-seconds", "Seconds of silence before stopping", "Engine · Dictation Settings", "settings-dictation", "engine", "AutoStopSecondsBox", "AutoStopToggle", "pause duration silence timeout delay seconds before stopping auto stop", ScoreAdjustment: -4, FallbackRevealHint: "Turn on Stop recording when I stop speaking to show Seconds of silence before stopping."),
        new("dictation.cleanup.word-correction", "Word correction", "Dictionary", "dictionary", "your-words", "DictionaryEnabledToggle", "DictionaryEnabledToggle", "custom vocabulary dictionary spelling replacements"),
        new("dictation.cleanup.filler", "Remove filler words", "Engine · Dictation Settings", "settings-dictation", "engine", "FillerRemovalToggle", "DeterministicCleanupSection", "um uh hmm like filler word removal clean transcript"),
        new("dictation.cleanup.emoji", "Spoken emoji", "Engine · Dictation Settings", "settings-dictation", "engine", "EmojiFormatterToggle", "DeterministicCleanupSection", "smiley thumbs up format spoken emoji emoji formatting"),
        new("dictation.cleanup.spoken-punctuation", "Spoken punctuation", "Engine · Dictation Settings", "settings-dictation", "engine", "SpokenPunctuationToggle", "DeterministicCleanupSection", "comma period question mark exclamation new line"),
        new("dictation.cleanup.spoken-punctuation.configure", "Configure spoken punctuation", "Engine · Dictation Settings", "settings-dictation", "engine", "ConfigureSpokenPunctuationButton", "DeterministicCleanupSection", "configure voice commands punctuation words"),
        new("dictation.cleanup.english-spelling", "English spelling", "Engine · Dictation Settings", "settings-dictation", "engine", "EnglishSpellingComboBox", "DeterministicCleanupSection", "us uk american british canadian australian spelling color colour"),
        new("dictation.cleanup.casual-mode", "Casual mode", "Engine · Dictation Settings", "settings-dictation", "engine", "CasualModeToggle", "DeterministicCleanupSection", "lowercase no trailing period full stop informal"),

        // Dictation > Microphone
        new("dictation.mic.device", "Microphone", "Microphone · Dictation Settings", "settings-dictation", "microphone", "MicrophoneComboBox", "MicrophoneSection", "audio input device headset usb source mic", ScoreAdjustment: 5),
        new("dictation.mic.channel", "Microphone input channel", "Microphone · Dictation Settings", "settings-dictation", "microphone", "MicrophoneInputChannelRow", "MicrophoneComboBox", "mic is on channel input stereo interface mono splitter", FallbackRevealHint: "Choose a multi-channel microphone to show Microphone input channel.", AdditionalFallbacks: [new("MicrophoneSection", "Choose a multi-channel microphone to show Microphone input channel.")]),
        new("dictation.mic.other-audio", "Other audio during dictation", "Microphone · Dictation Settings", "settings-dictation", "microphone", "OtherAudioRow", "MicrophoneSection", "media during dictation duck lower turn down mute pause spotify youtube music video"),
        new("dictation.mic.readiness", "Microphone readiness", "Microphone · Dictation Settings", "settings-dictation", "microphone", "MicReadinessOffSegmentButton", "MicrophoneSection", "warm engine keep mic ready latency delay always 10s 30s 60s"),
        new("dictation.mic.silent-warnings", "Silent mic warnings", "Microphone · Dictation Settings", "settings-dictation", "microphone", "SilentMicWarningsToggle", "MicrophoneSection", "muted quiet input zero signal alert"),
        new("dictation.mic.test", "Test microphone", "Microphone · Dictation Settings", "settings-dictation", "microphone", "MicrophoneTestButton", "MicrophoneSection", "level meter check volume record playback"),
        new("dictation.mic.fast-bluetooth", "Fast Bluetooth Mode", "Microphone · Dictation Settings", "settings-dictation", "microphone", "FastBluetoothToggle", "MicrophoneSection", "airpods headset earbuds keep ready faster start delay", FallbackRevealHint: "Connect a Bluetooth headset to show Fast Bluetooth Mode.", AdditionalFallbacks: [new("MicrophoneSection", "Connect a Bluetooth headset to show Fast Bluetooth Mode.")]),
        new("dictation.mic.bluetooth-guide", "Bluetooth microphone guide", "Microphone · Dictation Settings", "settings-dictation", "microphone", "BluetoothGuideButton", "MicrophoneSection", "airpods hands free hfp quality headset guide"),
        new("dictation.mic.bluetooth-tips", "Show Bluetooth tips", "Microphone · Dictation Settings", "settings-dictation", "microphone", "ShowBluetoothTipsToggle", "MicrophoneSection", "bluetooth cold start warning notice banner"),

        // Dictation > Live Preview
        new("dictation.live-preview", "Live Preview", "Live Preview · Dictation Settings", "settings-dictation", "live-preview", "LivePreviewToggle", "LivePreviewSection", "real time streaming words on screen while speaking preview", ScoreAdjustment: 5),
        new("dictation.live-preview.models", "Live Preview model", "Live Preview · Dictation Settings", "settings-dictation", "live-preview", "LivePreviewEngineCardsPanel", "ChangeLivePreviewEngineButton", "parakeet whisper streaming model download", FallbackRevealHint: "Choose Change or click the preview model card to show Live Preview models.", AdditionalFallbacks: [new("LivePreviewSection", "Choose Change or click the preview model card to show Live Preview models.")]),

        // Dictation > Recording Pill
        new("dictation.pill.design", "Recording Pill", "Recording Pill · Dictation Settings", "settings-dictation", "pill", "RecordingPillCardsGrid", "RecordingPillSection", "capsule level rail reading well overlay floating bar design", ScoreAdjustment: 5),
        new("dictation.pill.position", "Recording Pill position", "Recording Pill · Dictation Settings", "settings-dictation", "pill", "TopPositionSegmentButton", "RecordingPillSection", "top bottom screen placement overlay"),

        // Dictation > Chimes
        new("dictation.sounds.enabled", "Recording chimes", "Chimes · Dictation Settings", "settings-dictation", "chimes", "PlayRecordingSoundsToggle", "SoundSection", "audio cues chimes sounds start stop feedback beep mute recording sounds"),
        new("dictation.sounds.theme", "Chime theme", "Chimes · Dictation Settings", "settings-dictation", "chimes", "ChimesGrid", "SoundSection", "chime tone style preview sound effects sound theme"),

        // Dictation > Clipboard
        new("dictation.clipboard.copy-only", "Copy instead of pasting", "Clipboard · Dictation Settings", "settings-dictation", "clipboard", "CopyInsteadOfPasteToggle", "ClipboardSection", "clipboard copy only manual paste no auto insert"),
        new("dictation.clipboard.return-window", "Return to start window", "Clipboard · Dictation Settings", "settings-dictation", "clipboard", "ReturnToStartWindowToggle", "ClipboardSection", "focus app window where dictation started"),
        new("dictation.clipboard.smart-insertion", "Smart insertion", "Clipboard · Dictation Settings", "settings-dictation", "clipboard", "SmartInsertionToggle", "ClipboardSection", "spacing capitalization punctuation around cursor context"),
        new("dictation.clipboard.screen-awareness", "Use what’s on screen", "Clipboard · Dictation Settings", "settings-dictation", "clipboard", "ScreenAwarenessToggle", "ClipboardSection", "screen reading window text email greeting sign off file names apps to skip privacy"),
        new("dictation.clipboard.exclude-history", "Exclude from clipboard history", "Clipboard · Dictation Settings", "settings-dictation", "clipboard", "ExcludeFromClipboardHistoryToggle", "ClipboardSection", "windows clipboard history privacy clear"),
        new("dictation.clipboard.remote-desktop", "Remote desktop & VM apps", "Clipboard · Dictation Settings", "settings-dictation", "clipboard", "RemoteDesktopPasteModeComboBox", "ClipboardSection", "rdp vmware virtualbox citrix parsec mstsc paste mode"),

        // Keybinds
        new("keybinds.recording", "Keybinds", "Keybinds", "settings-keybinds", null, "KeybindsSection", "KeybindsSection", "shortcut shortcuts hotkey hotkeys keyboard mouse button trigger", ScoreAdjustment: 8),
        new("keybinds.dictation-shortcut", "Dictation shortcut", "Keybinds", "settings-keybinds", null, "ChangeHotkeyButton", "KeybindsSection", "primary trigger shortcut hotkey record key ctrl win f8"),
        new("keybinds.mode", "Recording mode", "Keybinds", "settings-keybinds", null, "PushToTalkSegmentButton", "KeybindsSection", "push to talk toggle tap press hold"),
        new("keybinds.hands-free", "Hold Space for hands-free", "Keybinds", "settings-keybinds", null, "HandsFreeGestureButton", "KeybindsSection", "hands free lock spacebar push to talk"),
        new("keybinds.unpolished", "Record without AI Polish", "Keybinds", "settings-keybinds", null, "ChangeRecordUnpolishedHotkeyButton", "KeybindsSection", "unpolished raw transcript shortcut skip polish", ScoreAdjustment: -18),
        new("keybinds.translate", "Record and translate", "Keybinds", "settings-keybinds", null, "ChangeRecordTranslateHotkeyButton", "KeybindsSection", "translation shortcut output language translate"),
        new("keybinds.translate-language", "Translation target language", "Keybinds", "settings-keybinds", null, "RecordTranslateLanguageComboBox", "KeybindsSection", "translate language output french spanish german"),
        new("keybinds.cancel", "Cancel shortcut", "Keybinds", "settings-keybinds", null, "ChangeCancelHotkeyButton", "KeybindsSection", "abort discard recording hotkey"),
        new("keybinds.escape-recovery", "Escape key recovery", "Keybinds", "settings-keybinds", null, "EscapeRecoveryToggle", "KeybindsSection", "esc cancel restore safety backup"),
        new("keybinds.quick-add", "Add selected word to Dictionary", "Keybinds", "settings-keybinds", null, "ChangeQuickAddHotkeyButton", "KeybindsSection", "quick add shortcut add highlighted word dictionary hotkey"),
        new("keybinds.paste-last", "Paste last dictation shortcut", "Keybinds", "settings-keybinds", null, "ChangePasteLastHotkeyButton", "KeybindsSection", "re-paste recent transcript hotkey"),
        new("keybinds.copy-last", "Copy last dictation shortcut", "Keybinds", "settings-keybinds", null, "ChangeCopyLastHotkeyButton", "KeybindsSection", "copy recent transcript clipboard hotkey"),

        // Transcribe a File
        new("transcribe-file.main", "Transcribe a File", "Transcribe a File", "settings-transcribe-file", null, "TranscribeFilePage", "TranscribeFileSection", "audio video file import wav mp3 m4a ogg flac dropzone cleaned original ai polish", ScoreAdjustment: 5),
        new("transcribe-file.polish", "Clean up with AI Polish", "Transcribe a File", "settings-transcribe-file", null, "SetupStep", "TranscribeFilePage", "transcribe file clean up ai polish punctuation paragraphing toggle", ScoreAdjustment: -18),
        new("transcribe-file.review", "Cleaned & Original file review", "Transcribe a File", "settings-transcribe-file", null, "DoneViewStrip", "TranscribeFilePage", "cleaned original file transcript review diff compare tab unpolished", FallbackRevealHint: "Cleaned and Original tabs appear when AI Polish changes the finished transcript.", AdditionalFallbacks: [new("TranscribeFileSection", "Transcribe a file with Clean up with AI Polish turned on to show Cleaned and Original review.")]),
        new("transcribe-file.subtitles", "Export subtitles", "Transcribe a File", "settings-transcribe-file", null, "DoneStep", "TranscribeFilePage", "srt vtt captions timestamps subtitles transcript export file", FallbackRevealHint: "Transcribe a file to show Export subtitles.", AdditionalFallbacks: [new("TranscribeFileSection", "Transcribe a file to show Export subtitles.")]),

        // EnviousMeet
        new("meetings.main", "EnviousMeet", "EnviousMeet", "meetings", "general", "MeetingsViewHistoryButton", "MeetingsPage", "meeting calls dual track record audio speaker microphone", ScoreAdjustment: 6),
        new("meetings.pause-dictation", "Turn off dictation during meetings", "EnviousMeet", "meetings", "general", "PauseDictationDuringMeetingsToggle", "MeetingsPage", "pause dictation shortcut ignore while recording meeting"),
        new("meetings.live-words", "Show Live Preview while recording", "Transcription · EnviousMeet", "meetings", "models", "LiveWordsDuringMeetingsToggle", "MeetingsPage", "live words meeting transcript rolling speech preview", ScoreAdjustment: -6),
        new("meetings.call-detection", "When a call starts", "EnviousMeet", "meetings", "general", "CallDetectionAskButton", "MeetingsPage", "call detection detect calls zoom teams google meet slack webex discord ask auto start off"),
        new("meetings.recording-overlay", "Live recording overlay", "EnviousMeet", "meetings", "general", "LiveRecordingOverlayRow", "MeetingsPage", "overlay max stealth floating pill notes card window timer on screen during meeting"),
        new("meetings.record-only-my-voice", "Record only my voice", "EnviousMeet", "meetings", "general", "RecordOnlyMyVoiceRow", "MeetingsPage", "only microphone mic own side without call sound other people"),
        new("meetings.follow-call-mute", "Leave my voice out when I'm muted", "EnviousMeet", "meetings", "general", "FollowCallMuteRow", "MeetingsPage", "follow call mute muted silence mic track call app zoom teams meet"),
        new("meetings.audio-storage", "Recorded meetings", "EnviousMeet", "meetings", "general", "MeetingRecordingsHelpButton", "MeetingsPage", "manage storage meeting retention audio cleanup disk space"),
        new("meetings.transcript-engine", "Meeting transcript engine", "Transcription · EnviousMeet", "meetings", "models", "MeetingTranscriptEngineChangeButton", "MeetingsPage", "enviousmeet meeting transcript engine speech model whisper parakeet match dictation"),
        new("meetings.transcript-language", "Meeting transcript language", "Transcription · EnviousMeet", "meetings", "models", "MeetingTranscriptLanguageComboBox", "MeetingTranscriptEngineChangeButton", "enviousmeet meeting transcript language whisper parakeet auto detect translate locale", AdditionalFallbacks: [new("MeetingsPage")]),
        new("meetings.live-words-engine", "Meeting Live Preview engine", "Transcription · EnviousMeet", "meetings", "models", "MeetingLiveWordsEngineChangeButton", "MeetingsPage", "live words during the call parakeet whisper small download", ScoreAdjustment: -8),
        new("meetings.live-words-language", "Meeting Live Preview language", "Transcription · EnviousMeet", "meetings", "models", "MeetingLiveWordsLanguageComboBox", "MeetingsPage", "live words language during the call", ScoreAdjustment: -8),
        new("meetings.speaker-labels", "Meeting speaker labels", "Transcription · EnviousMeet", "meetings", "models", "MeetingSpeakerLabelsRow", "MeetingsPage", "who said what voices names", ScoreAdjustment: -8),
        new("meetings.auto-summary", "Write a summary when a meeting ends", "Summaries · EnviousMeet", "meetings", "summaries", "WriteSummaryWhenMeetingEndsToggle", "MeetingsPage", "automatic summary by itself after meeting ends enviousmeet"),
        new("meetings.summary-provider", "Meeting summary engine", "Summaries · EnviousMeet", "meetings", "summaries", "MeetingSummarySection", "MeetingSummaryChangeButton", "ai summary provider notes meeting recap eg-m egm local offline", ScoreAdjustment: -10, AdditionalFallbacks: [new("MeetingsPage")]),
        new("meetings.summary-model", "Meeting summary model", "Summaries · EnviousMeet", "meetings", "summaries", "MeetingSummaryModelRow", "MeetingSummaryChangeButton", "enviousmeet meeting summary model id cloud ollama", ScoreAdjustment: -12, FallbackRevealHint: "Choose OpenAI, Claude, Google Gemini or Ollama as the summary engine to pick its model.", AdditionalFallbacks: [new("MeetingSummarySection", "Choose OpenAI, Claude, Google Gemini or Ollama as the summary engine to pick its model."), new("MeetingsPage", "Choose OpenAI, Claude, Google Gemini or Ollama as the summary engine to pick its model.")]),
        new("meetings.about-you", "About you", "Summaries · EnviousMeet", "meetings", "summaries", "MeetingSummaryAboutYouFieldsPanel", "MeetingsPage", "your name role company meeting summary identity context"),
        new("meetings.call-apps", "Notice calls in", "Call Apps · EnviousMeet", "meetings", "call-apps", "MeetingsCallAppsHelpButton", "MeetingsPage", "zoom teams slack webex discord chrome edge meet browser calls"),
        new("meetings.note-apps", "Note Apps", "Note Apps · EnviousMeet", "meetings", "note-apps", "NoteAppsObsidianButton", "MeetingsPage", "send meeting notes to a notes app obsidian vault notion page"),
        new("meetings.obsidian", "Obsidian", "Note Apps · EnviousMeet", "meetings", "note-apps", "NoteAppsObsidianButton", "MeetingsPage", "obsidian vault folder markdown send meeting note"),
        new("meetings.notion", "Notion", "Note Apps · EnviousMeet", "meetings", "note-apps", "NoteAppsNotionButton", "MeetingsPage", "notion page workspace sign in send meeting note"),
        new("meetings.note-clients", "Clients", "Note Apps · EnviousMeet", "meetings", "note-apps", "NoteClientsCard", "MeetingsPage", "client person company folder send future meetings automatically"),
        new("meetings.note-everyone-else", "Everyone else", "Note Apps · EnviousMeet", "meetings", "note-apps", "NoteEveryoneElseRow", "MeetingsPage", "other meetings no client unknown people send notes automatically"),
        new("meetings.permissions", "Meeting permissions & privacy", "Permissions · EnviousMeet", "meetings", "permissions", "MeetingsPermissionsHelpButton", "MeetingsPage", "microphone wasapi loopback call audio privacy permissions"),

        // AI Polish
        new("ai-polish.main", "AI Polish", "AI Polish", "settings-ai-polish", null, "EnableAiPolishToggle", "AiPolishSection", "enable ai polish rewrite cleanup grammar format tone llm", ScoreAdjustment: 120),
        new("ai-polish.provider", "AI Polish provider", "AI Polish", "settings-ai-polish", null, "PolishProviderComboBox", "ChangePolishProviderButton", "provider model engine eg-1 s1-mini superwhisper ollama openai anthropic claude gemini", AdditionalFallbacks: [new("EnableAiPolishToggle", "Turn on Enable AI Polish to show AI Polish provider."), new("AiPolishSection", "Turn on Enable AI Polish to show AI Polish provider.")]),
        new("ai-polish.eg1", "Local EG-1 models", "AI Polish", "settings-ai-polish", null, "EgOneSettingsPanel", "ChangePolishProviderButton", "eg-1 eg1 on device offline local polish lightest balanced full mini micro size", FallbackRevealHint: "Choose EG-1 in AI Polish provider to show Local EG-1 models.", AdditionalFallbacks: [new("EnableAiPolishToggle", "Turn on Enable AI Polish, then choose EG-1, to show Local EG-1 models."), new("AiPolishSection", "Turn on Enable AI Polish, then choose EG-1, to show Local EG-1 models.")]),
        new("ai-polish.s1mini", "S1-mini by Superwhisper", "AI Polish", "settings-ai-polish", null, "S1MiniSettingsPanel", "ChangePolishProviderButton", "s1-mini s1 mini superwhisper on device offline local polish small english", FallbackRevealHint: "Choose S1-mini in AI Polish provider to show S1-mini.", AdditionalFallbacks: [new("EnableAiPolishToggle", "Turn on Enable AI Polish, then choose S1-mini, to show S1-mini."), new("AiPolishSection", "Turn on Enable AI Polish, then choose S1-mini, to show S1-mini.")]),
        new("ai-polish.s1mini-tone", "S1-mini tone", "AI Polish", "settings-ai-polish", null, "S1MiniToneRow", "ChangePolishProviderButton", "s1-mini tone styling casual semi-casual semi-formal formal", ScoreAdjustment: -10, FallbackRevealHint: "Choose S1-mini in AI Polish provider to show Tone.", AdditionalFallbacks: [new("EnableAiPolishToggle", "Turn on Enable AI Polish, then choose S1-mini, to show Tone."), new("AiPolishSection", "Turn on Enable AI Polish, then choose S1-mini, to show Tone.")]),
        new("ai-polish.s1mini-structure", "S1-mini structure", "AI Polish", "settings-ai-polish", null, "S1MiniStructureRow", "ChangePolishProviderButton", "s1-mini structure prose lists bullet points", ScoreAdjustment: -10, FallbackRevealHint: "Choose S1-mini in AI Polish provider to show Structure.", AdditionalFallbacks: [new("EnableAiPolishToggle", "Turn on Enable AI Polish, then choose S1-mini, to show Structure."), new("AiPolishSection", "Turn on Enable AI Polish, then choose S1-mini, to show Structure.")]),
        new("ai-polish.s1mini-context", "S1-mini context", "AI Polish", "settings-ai-polish", null, "S1MiniContextRow", "ChangePolishProviderButton", "s1-mini context general email greeting sign-off", ScoreAdjustment: -10, FallbackRevealHint: "Choose S1-mini in AI Polish provider to show Context.", AdditionalFallbacks: [new("EnableAiPolishToggle", "Turn on Enable AI Polish, then choose S1-mini, to show Context."), new("AiPolishSection", "Turn on Enable AI Polish, then choose S1-mini, to show Context.")]),
        new("ai-polish.ollama-endpoint", "Ollama endpoint", "AI Polish", "settings-ai-polish", null, "OllamaEndpointTextBoxRow", "ChangePolishProviderButton", "ollama url server host port endpoint local ai polish", ScoreAdjustment: -10, FallbackRevealHint: "Choose Ollama in AI Polish provider to show Ollama endpoint.", AdditionalFallbacks: [new("EnableAiPolishToggle", "Turn on Enable AI Polish, then choose Ollama, to show Ollama endpoint."), new("AiPolishSection", "Turn on Enable AI Polish, then choose Ollama, to show Ollama endpoint.")]),
        new("ai-polish.ollama-models", "Ollama models", "AI Polish", "settings-ai-polish", null, "OllamaModelsRow", "OllamaSettingsPanel", "ollama download pull local hosted chat model list", ScoreAdjustment: -10, FallbackRevealHint: "Start Ollama on this PC to show Ollama models.", AdditionalFallbacks: [new("ChangePolishProviderButton", "Choose Ollama in AI Polish provider to show Ollama models."), new("EnableAiPolishToggle", "Turn on Enable AI Polish, then choose Ollama, to show Ollama models."), new("AiPolishSection", "Turn on Enable AI Polish, then choose Ollama, to show Ollama models.")]),
        new("ai-polish.chatgpt", "ChatGPT sign-in", "AI Polish", "settings-ai-polish", null, "ChatGptPrimaryTitleText", "OpenAiChatGptPlanAuthCard", "chatgpt plan subscription account oauth openai sign in", FallbackRevealHint: "Choose ChatGPT plan to show ChatGPT sign-in.", AdditionalFallbacks: [new("ChangePolishProviderButton", "Choose OpenAI, then ChatGPT plan, to show ChatGPT sign-in."), new("EnableAiPolishToggle", "Turn on Enable AI Polish, choose OpenAI, then ChatGPT plan, to show ChatGPT sign-in."), new("AiPolishSection", "Turn on Enable AI Polish, choose OpenAI, then ChatGPT plan, to show ChatGPT sign-in.")]),
        new("ai-polish.api-key", "API key", "AI Polish", "settings-ai-polish", null, "ApiKeyPasswordBoxRow", "OpenAiApiKeyAuthCard", "openai anthropic claude gemini secret token credential password api key remove key clear key", ScoreAdjustment: 6, FallbackRevealHint: "Choose API key to show OpenAI API key.", AdditionalFallbacks: [new("ChangePolishProviderButton", "Choose OpenAI (then API key), Anthropic, or Gemini to show API key."), new("EnableAiPolishToggle", "Turn on Enable AI Polish, then choose a cloud provider, to show API key."), new("AiPolishSection", "Turn on Enable AI Polish, then choose a cloud provider, to show API key.")]),
        new("ai-polish.model", "Polish model", "AI Polish", "settings-ai-polish", null, "PolishModelPickerRow", "CloudModelsKeyRequiredRow", "gpt claude gemini ollama model selector", ScoreAdjustment: -18, FallbackRevealHint: "Save an API key or sign in with ChatGPT to load available models.", AdditionalFallbacks: [new("CloudModelsNotLoadedRow", "Choose Refresh models to load available models."), new("ChangePolishProviderButton", "Choose Ollama or a cloud provider to show Polish model."), new("EnableAiPolishToggle", "Turn on Enable AI Polish, then choose a provider, to show Polish model."), new("AiPolishSection", "Turn on Enable AI Polish, then choose a provider, to show Polish model.")]),
        new("ai-polish.faster", "Faster polish", "AI Polish", "settings-ai-polish", null, "FasterPolishRow", "PolishModelPickerRow", "fast speed low latency thinking reasoning toggle", ScoreAdjustment: -18, FallbackRevealHint: "Choose a supported fast cloud model to show Faster polish.", AdditionalFallbacks: [new("ChangePolishProviderButton", "Choose OpenAI or a supported cloud provider to show Faster polish."), new("EnableAiPolishToggle", "Turn on Enable AI Polish and a supported cloud provider to show Faster polish."), new("AiPolishSection", "Turn on Enable AI Polish and a supported cloud provider to show Faster polish.")]),
        new("ai-polish.output-language", "Dictation output language", "AI Polish", "settings-ai-polish", null, "DictationOutputLanguageCard", "AiPolishSection", "output translation language polish english"),

        // Dictionary
        new("dictionary.your-words", "Your Words", "Dictionary", "dictionary", "your-words", "OpenAddWordDialogButton", "DictPanelYourWords", "dictionary custom words vocabulary spellings jargon add import export contacts names vcard address book", ScoreAdjustment: 5),
        new("dictionary.packs", "Vocabulary Packs", "Packs · Dictionary", "dictionary", "packs", "VocabularyPacksList", "DictPanelPacks", "medical legal engineering domain packs bundled words"),
        new("dictionary.learn-from", "Learn from...", "Learn from... · Dictionary", "dictionary", "learn-from", "LearnFromEditsToggle", "DictPanelLearnFrom", "self learning automatic edits look-alike misheard words memory", ScoreAdjustment: 4),
        new("dictionary.blocked-words", "Blocked words", "Learn from... · Dictionary", "dictionary", "learn-from", "ManageBlockedWordsButton", "DictPanelLearnFrom", "unblock ignored look-alike pairs reset learning memory forget"),
        new("dictionary.fix-learned", "Fix learned words", "Learn from... · Dictionary", "dictionary", "learn-from", "FixLearnedWordsToggle", "DictPanelLearnFrom", "automatic correction mishearing memory apply"),
        new("dictionary.quick-add", "Quick Add Words", "Quick Add · Dictionary", "dictionary", "quick-add", "QuickAddOpenDialogButton", "DictPanelQuickAdd", "hard swap spoken written quick add alias shortcut", ScoreAdjustment: -6),

        // Snippets
        new("snippets.main", "Snippets", "Snippets", "snippets", null, "AddSnippetToolbarButton", "SnippetsPage", "text expansion templates boilerplates keyword trigger expand", ScoreAdjustment: 5),

        // App Settings
        new("app.appearance.theme", "Appearance & Theme", "Appearance · App Settings", "settings-app", "appearance", "SystemThemeSegmentButton", "AppearanceSection", "light dark system theme reduce motion animations colors"),
        new("app.appearance.language", "App language", "Appearance · App Settings", "settings-app", "appearance", "AppLanguageComboBox", "AppearanceSection", "interface language menus windows german french spanish english deutsch francais espanol"),
        new("app.appearance.startup", "Start at login", "Appearance · App Settings", "settings-app", "appearance", "StartAtLoginToggle", "AppearanceSection", "launch automatically windows startup sign in"),
        new("app.permissions", "Permissions", "Permissions · App Settings", "settings-app", "permissions", "PermissionsMicrophoneText", "PermissionsSection", "microphone privacy windows access consent status"),
        new("app.privacy.metrics", "Share usage metrics", "Privacy · App Settings", "settings-app", "privacy", "ShareUsageMetricsToggle", "PrivacySection", "telemetry analytics usage metrics anonymous opt out privacy"),
        new("app.privacy.crash-reports", "Send crash reports", "Privacy · App Settings", "settings-app", "privacy", "SendCrashReportsToggle", "PrivacySection", "sentry crash reporting errors restart privacy"),
        new("app.recordings.retention", "Recordings & History retention", "Recordings · App Settings", "settings-app", "recordings", "RetentionDaysComboBox", "HistorySettingsSection", "history retention days keep audio delete transcripts privacy", ScoreAdjustment: 4),
        new("app.recordings.storage", "Saved recordings storage", "Recordings · App Settings", "settings-app", "recordings", "FreeUpRecordingsSpaceButton", "HistorySettingsSection", "free up disk space delete audio wav recordings saved recordings storage"),
        new("app.backup.profile", "Portable profile backup", "Backup · App Settings", "settings-app", "backup", "PortableProfileSection", "PortableProfileSection", "export import transfer settings words snippets json backup"),
        new("app.backup.delete-all", "Delete all EnviousWispr data", "Backup · App Settings", "settings-app", "backup", "DeleteAllDataButton", "YourDataSection", "erase wipe reset factory delete user data export zip"),
        new("app.updates", "Updates & Licenses", "Updates & Licenses · App Settings", "settings-app", "updates-licenses", "CheckForUpdatesButton", "UpdatesSection", "check for updates microsoft store version release notes"),
        new("app.updates.auto-updates", "Install updates automatically", "Updates & Licenses · App Settings", "settings-app", "updates-licenses", "InstallUpdatesAutomaticallyToggle", "UpdatesSection", "background store auto update idle install"),
        new("app.updates.tray-updates", "Show update badge in system tray", "Updates & Licenses · App Settings", "settings-app", "updates-licenses", "ShowTrayUpdateAlertToggle", "UpdatesSection", "tray icon update notification alert dot"),
        new("app.licenses", "Open source licenses", "Updates & Licenses · App Settings", "settings-app", "updates-licenses", "ViewGplLicenseButton", "LicensesSection", "third party attributions legal notices licenses gplv3"),
        new("app.licenses.notices", "Third-party notices", "Updates & Licenses · App Settings", "settings-app", "updates-licenses", "ViewThirdPartyNoticesButton", "LicensesSection", "whisper mit third party attributions legal notices open source"),

        // Diagnostics, History, What's New
        new("diagnostics.main", "Diagnostics", "Diagnostics", "settings-diagnostics", null, "LocalDiagnosticsToggle", "DiagnosticsSection", "logs troubleshooting telemetry metrics crash reports retention", ScoreAdjustment: 4),
        new("diagnostics.speed-check", "Speed Check", "Diagnostics", "settings-diagnostics", null, "RunSpeedCheckButton", "DiagnosticsSection", "benchmark latency performance measure engine speed"),
        new("diagnostics.setup-again", "Closing film & Guided setup", "Diagnostics", "settings-diagnostics", null, "RunSetupAgainButton", "DiagnosticsSection", "onboarding walkthrough tour closing film run setup again"),
        new("diagnostics.pill-review", "Pill Review Mode", "Diagnostics", "settings-diagnostics", null, "PillReviewModeToggle", "DiagnosticsSection", "preview overlay states pill gallery test"),
        new("history.main", "History", "History", "history", null, "HistorySearchBox", "HistoryPage", "diary past dictations transcripts search filter audio export copy paste"),
        new("whats-new.main", "What's New", "What's New", "whats-new", null, "WhatsNewBuildInfoText", "WhatsNewPage", "release notes changelog version updates"),
    ];

    private sealed record LanguageIndex(
        IndexedEntry[] Entries,
        Dictionary<string, double> TokenWeights,
        HashSet<string> StopWords,
        HashSet<string> GenericWords);

    private sealed record IndexedEntry(
        SettingsSearchEntry Entry,
        int OriginalIndex,
        string TitleNormalized,
        string[] TitleWords,
        string SectionNormalized,
        string[] SectionWords,
        string KeywordsNormalized,
        string[] KeywordWords);
}
