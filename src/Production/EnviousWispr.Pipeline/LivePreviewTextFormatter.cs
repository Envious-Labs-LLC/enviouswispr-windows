using System.Text;
using System.Text.RegularExpressions;

using EnviousWispr.Core.Preview;
using EnviousWispr.Core.Settings;
using EnviousWispr.PostProcessing;

using EnviousWispr.Core.Dictation;

namespace EnviousWispr.Pipeline;

/// <summary>
/// Formats display-only live preview text with Custom Words correction, British English respelling,
/// and 2,000-character tail bounding (macOS #1988, #3124; Windows #127).
/// </summary>
/// <remarks>
/// DISPLAY-ONLY. Output from this formatter is handed exclusively to <see cref="LivePreviewFrame"/>
/// for the recording overlay and main window preview surface; it never enters final ASR, deterministic
/// finalization, history, clipboard delivery, or diagnostic logs.
/// </remarks>
public static partial class LivePreviewTextFormatter
{
    private const int RegexTimeoutMilliseconds = 5_000;

    // Any sound, in any language: [Humming], (keyboard clacking), （笑）. The list a final text is cleaned with
    // names only the common ones, because a bracket in a final text can be the person's own. [1] is no sound.
    // MORE THAN SIX WORDS IS SPEECH: Whisper puts spoken words in brackets too, and no sound note seen was that long.
    [GeneratedRegex(
        @"\s*(?:(?:\[(?!\s*\d+\s*\])(?!\s*(?:[^\]\s]+\s+){6}[^\]\s])[^\]\r\n]{1,80}\]|\((?!\s*\d+\s*\))(?!\s*(?:[^)\s]+\s+){6}[^)\s])[^)\r\n]{1,80}\)|\uFF08(?!\s*(?:[^\uFF09\s]+\s+){6}[^\uFF09\s])[^\uFF09\r\n]{1,80}\uFF09)\s*)+",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: RegexTimeoutMilliseconds)]
    private static partial Regex SoundNotePattern();

    /// <summary>
    /// What a preview pass heard without the notes Whisper writes about sounds, or nothing when no word is left.
    /// </summary>
    /// <remarks>
    /// IT TAKES OUT NOTES AND NEVER SKIPS AUDIO. Asking for a clear voice before a pass also stopped the notes,
    /// and lost real words of soft whispers and of whispers over cabin noise.
    /// </remarks>
    public static string WithoutSoundNotes(string? heard)
    {
        if (string.IsNullOrWhiteSpace(heard))
        {
            return string.Empty;
        }

        try
        {
            var words = SoundNotePattern().Replace(heard, " ").Trim();
            return words.EnumerateRunes().Any(IsPartOfAWord) ? words : string.Empty;
        }
        catch (RegexMatchTimeoutException)
        {
            return heard;
        }
    }

    // \u0294 and \u0295 count as letters, and Whisper draws a face with them over typing and breath.
    private static bool IsPartOfAWord(Rune character) =>
        Rune.IsLetterOrDigit(character) && character.Value is not (0x0294 or 0x0295);

    public static string Format(
        string? rawText,
        bool wordCorrectionEnabled,
        IReadOnlyList<CustomWordEntry>? customWords,
        EnglishSpelling englishSpelling,
        string? detectedLanguage = null,
        string? recognitionLanguage = null,
        string? engineId = null,
        BritishSpellingConverter? britishConverter = null,
        IReadOnlyList<string>? enabledVocabularyPackIds = null,
        bool excludeLearnedAliases = false,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, VocabularyPackWordOverride>>? vocabularyPackOverrides = null)
    {
        var cleaned = WhisperNonSpeechFilter.Clean(rawText);
        if (cleaned.Length == 0)
        {
            return string.Empty;
        }

        var bounded = LivePreviewTextBound.Apply(cleaned);
        if (bounded.Length == 0)
        {
            return string.Empty;
        }

        var activeCustomWords = wordCorrectionEnabled && customWords is { Count: > 0 }
            ? (excludeLearnedAliases ? customWords : ExcludeUnlearnedCheckerAliases(customWords))
            : [];
        var activePackWords = wordCorrectionEnabled
            ? VocabularyPacks.ResolveEntries(enabledVocabularyPackIds, vocabularyPackOverrides)
            : [];
        if (activeCustomWords.Count > 0 || activePackWords.Count > 0)
        {
            bounded = LivePreviewTextBound.Apply(
                CustomWordCorrector.Correct(
                    bounded,
                    activeCustomWords,
                    activePackWords,
                    excludeLearnedAliases: excludeLearnedAliases,
                    languageCode: detectedLanguage).Text);
        }

        if (englishSpelling == EnglishSpelling.British &&
            IsEnglishPreview(detectedLanguage, recognitionLanguage, engineId))
        {
            var converter = britishConverter ?? BritishSpellingConverter.Shared;
            if (converter is not null)
            {
                var protectedCustomWords = excludeLearnedAliases
                    ? activeCustomWords.Where(entry => !entry.IsPureAutoLearned)
                    : activeCustomWords;
                var protectedWords = activeCustomWords.Count > 0 || activePackWords.Count > 0
                    ? BritishSpellingConverter.ProtectedWords(
                        protectedCustomWords.Select(entry => entry.Replacement)
                            .Concat(activePackWords.Select(entry => entry.Replacement)))
                    : null;
                bounded = LivePreviewTextBound.Apply(
                    converter.Convert(bounded, protectedWords).Text);
            }
        }

        return bounded;
    }

    private static IReadOnlyList<CustomWordEntry> ExcludeUnlearnedCheckerAliases(IReadOnlyList<CustomWordEntry> entries)
    {
        var hasUnlearnedChecker = false;
        for (var i = 0; i < entries.Count; i++)
        {
            if (!entries[i].LearnedAt.HasValue && entries[i].HasCheckerAliases)
            {
                hasUnlearnedChecker = true;
                break;
            }
        }

        if (!hasUnlearnedChecker)
        {
            return entries;
        }

        var filtered = new List<CustomWordEntry>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry.LearnedAt.HasValue || !entry.HasCheckerAliases)
            {
                filtered.Add(entry);
                continue;
            }

            var checkerSet = entry.EffectiveLearnedAliases().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var remainingAliases = entry.Aliases.Where(alias => !checkerSet.Contains(alias)).ToArray();
            filtered.Add(new CustomWordEntry(
                remainingAliases,
                entry.Replacement,
                entry.Strictness,
                entry.Category,
                entry.Id,
                origin: entry.Origin));
        }

        return filtered.ToArray();
    }

    public static bool IsEnglishPreview(
        string? detectedLanguage,
        string? recognitionLanguage = null,
        string? engineId = null)
    {
        var detected = detectedLanguage?.Trim();
        if (!string.IsNullOrEmpty(detected))
        {
            return IsEnglishCode(detected);
        }

        var requested = recognitionLanguage?.Trim();
        if (!string.IsNullOrEmpty(requested) &&
            !requested.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return IsEnglishCode(requested);
        }

        // Parakeet reports no language; choosing British spelling on Parakeet (or an engine without
        // a non-English language tag) applies British spelling as documented in pipeline.md.
        return engineId is null || !engineId.Contains("whisper", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsEnglishCode(string code) =>
        code.Equals("en", StringComparison.OrdinalIgnoreCase) ||
        code.StartsWith("en-", StringComparison.OrdinalIgnoreCase) ||
        code.StartsWith("en_", StringComparison.OrdinalIgnoreCase);
}
