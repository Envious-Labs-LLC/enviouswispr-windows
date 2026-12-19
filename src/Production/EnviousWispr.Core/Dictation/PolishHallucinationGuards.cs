using System.Collections.Frozen;
using System.Text;

namespace EnviousWispr.Core.Dictation;

/// <summary>
/// Context passed to <see cref="PolishOutputGuard.Review(string, string, PolishGuardContext)"/>
/// so hallucination guards know whether language changes were explicitly requested and what
/// source language was heard.
/// </summary>
/// <param name="IsTranslationRequested">True when the user explicitly invoked translation (e.g. Record and translate).</param>
/// <param name="SourceLanguageHint">Optional BCP-47/Whisper language hint for the spoken transcript.</param>
/// <param name="InferQuestionFromOpening">True when opening English interrogatives imply a question without a question mark.</param>
public sealed record PolishGuardContext(
    bool IsTranslationRequested = false,
    string? SourceLanguageHint = null,
    bool InferQuestionFromOpening = true)
{
    public static PolishGuardContext Default { get; } = new();
}

/// <summary>
/// Deterministic macOS-parity hallucination guards that catch unexpected language drift and
/// question-to-answer conversions without false-triggering on proper nouns, loanwords, or
/// legitimate grammar cleanup.
/// </summary>
public static class PolishHallucinationGuards
{
    private const int MinLettersForCrossScriptSource = 4;
    private const int MinNovelNonLatinLettersForDrift = 5;
    private const int MinLatinLettersForCrossScriptTarget = 12;
    private const int MinLatinLettersForLanguageCheck = 12;

    private static readonly string[] TrackedLatinLanguages =
    [
        "en", "es", "fr", "de", "it", "pt", "nl",
    ];

    private static readonly HashSet<string> QuestionFillers = new(StringComparer.Ordinal)
    {
        "um", "uh", "uhm", "erm", "so", "like", "well", "okay", "ok",
    };

    private static readonly HashSet<string> QuestionAuxiliaryStarts = new(StringComparer.Ordinal)
    {
        "should", "can", "do", "does", "did", "is", "are", "was", "were",
        "could", "would", "has", "have", "will",
    };

    private static readonly HashSet<string> QuestionWhWords = new(StringComparer.Ordinal)
    {
        "how", "what", "where", "when", "who", "why", "which",
    };

    private static readonly HashSet<string> QuestionWhQuantifiers = new(StringComparer.Ordinal)
    {
        "many", "much", "long", "often",
    };

    private static readonly HashSet<string> QuestionWhContractions = new(StringComparer.Ordinal)
    {
        "what's", "where's", "when's", "who's", "why's", "how's",
        "what're", "where're", "who're",
        "how'd", "what'd", "where'd", "when'd", "why'd", "who'd",
    };

    private static readonly string[] IndirectQuestionPreambles =
    [
        "i was wondering if",
        "i'm wondering if",
        "wondering if",
        "whether we should",
        "do you know if",
        "is there a",
        "are we",
    ];

    private static readonly FrozenSet<string> MidSentenceProperNounArticles = new HashSet<string>(StringComparer.Ordinal)
    {
        "el", "los", "las", "le", "les", "du", "des", "der", "das", "den", "il", "gli", "o", "os", "as", "het", "de", "la", "van",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> AllCapsCollisionWords = new HashSet<string>(StringComparer.Ordinal)
    {
        "EST", "OS", "AS", "DI", "AI", "IT", "IS", "IN", "ON", "OR", "DO", "AT", "NO", "US", "AM",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> InformalQuestionTokens = new HashSet<string>(StringComparer.Ordinal)
    {
        "u", "ur", "r", "pls", "plz", "thx", "ty", "idk", "imo", "imho", "btw", "asap", "ok", "okay",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, FrozenSet<string>> ExclusiveLatinWords = BuildExclusiveLatinWords();
    private static readonly FrozenDictionary<string, (string[] Languages, double Weight)> SharedLatinWords = BuildSharedLatinWords();
    private static readonly FrozenDictionary<string, string[]> EnglishContractionExpansions = BuildEnglishContractionExpansions();

    internal readonly record struct DriftAssessment(bool SameDominantScript, bool HasDrift);

    /// <summary>
    /// Returns true when <paramref name="output"/> drifted into a different script or language
    /// relative to <paramref name="input"/> (and optional <paramref name="sourceLanguageHint"/>)
    /// when no translation was requested.
    /// </summary>
    public static bool HasLanguageDrift(
        string input,
        string output,
        string? sourceLanguageHint = null) =>
        AssessDrift(input, output, sourceLanguageHint).HasDrift;

    internal static DriftAssessment AssessDrift(
        string input,
        string output,
        string? sourceLanguageHint = null)
    {
        if (string.IsNullOrWhiteSpace(input) || string.IsNullOrWhiteSpace(output))
        {
            return default;
        }

        var inScripts = CountScripts(input);
        var outScripts = CountScripts(output);
        if (inScripts.TotalLetters == 0 || outScripts.TotalLetters == 0)
        {
            return default;
        }

        var sameDominantScript = SameDominantScript(inScripts, outScripts);
        var hasDrift = HasCrossScriptDrift(inScripts, outScripts) ||
                       HasSameScriptLatinDrift(input, output, inScripts, outScripts, sourceLanguageHint);
        return new DriftAssessment(sameDominantScript, hasDrift);
    }

    /// <summary>
    /// Returns true when <paramref name="input"/> is clearly a question and <paramref name="output"/>
    /// answered it instead of preserving the question as a question.
    /// </summary>
    public static bool IsQuestionToAnswerConversion(
        string input,
        string output,
        bool inferQuestionFromOpening = true) =>
        IsQuestionToAnswerConversion(input, output, inferQuestionFromOpening, sourceLanguageHint: null, out _);

    internal static bool IsQuestionToAnswerConversion(
        string input,
        string output,
        bool inferQuestionFromOpening,
        string? sourceLanguageHint,
        out DriftAssessment? drift)
    {
        drift = null;
        if (string.IsNullOrEmpty(input) || string.IsNullOrEmpty(output))
        {
            return false;
        }

        if (!LooksLikeQuestion(input, inferQuestionFromOpening))
        {
            return false;
        }

        if (!LooksLikeQuestion(output, inferQuestionFromOpening))
        {
            return true;
        }

        // Compute script/language classification at most once with full context so cross-script or
        // foreign-language translations ending in '?' route to RefusedLanguageDrift cleanly.
        drift = AssessDrift(input, output, sourceLanguageHint);
        if (!drift.Value.SameDominantScript || drift.Value.HasDrift)
        {
            return false;
        }

        if (HasUnpromptedAnswerAfterQuestion(input, output))
        {
            return true;
        }

        return HasWhQuestionConvertedToDeclarativeWithQuestionMark(input, output);
    }

    internal static bool LooksLikeQuestion(string text, bool inferFromOpening = true)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (text.Contains('?') || text.Contains('\uFF1F') || text.Contains('\u00BF'))
        {
            return true;
        }

        if (!inferFromOpening)
        {
            return false;
        }

        var tokens = NormalizeQuestionTokens(text);
        var start = SkipLeadingQuestionFillers(tokens);
        if (start >= tokens.Length)
        {
            return false;
        }

        var firstWord = TrimOuterPunctuation(tokens[start]);
        if (QuestionAuxiliaryStarts.Contains(firstWord) || QuestionWhContractions.Contains(firstWord))
        {
            return true;
        }

        if (QuestionWhWords.Contains(firstWord))
        {
            var secondWord = start + 1 < tokens.Length
                ? TrimOuterPunctuation(tokens[start + 1])
                : string.Empty;
            if (QuestionAuxiliaryStarts.Contains(secondWord) || QuestionWhQuantifiers.Contains(secondWord))
            {
                return true;
            }
        }

        var prefixCount = Math.Min(5, tokens.Length - start);
        var joined = string.Join(' ', tokens, start, prefixCount);
        foreach (var preamble in IndirectQuestionPreambles)
        {
            if (joined.StartsWith(preamble, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasUnpromptedAnswerAfterQuestion(string input, string output)
    {
        var questionEnd = FindLastQuestionMarkIndex(output);
        if (questionEnd < 0)
        {
            return false;
        }

        var afterQuestion = output[(questionEnd + 1)..];
        if (ExtractNormalizedContentTokens(afterQuestion).Count == 0)
        {
            return false;
        }

        var inputTokens = ExtractNormalizedContentTokens(input, expandContractions: true);
        if (inputTokens.Count == 0)
        {
            return false;
        }

        return inputTokens.SequenceEqual(
            ExtractNormalizedContentTokens(output[..questionEnd], expandContractions: true),
            StringComparer.Ordinal);
    }

    private static bool HasWhQuestionConvertedToDeclarativeWithQuestionMark(string input, string output)
    {
        var inputTokens = NormalizeQuestionTokens(input);
        var start = SkipLeadingQuestionFillers(inputTokens);
        if (start >= inputTokens.Length)
        {
            return false;
        }

        var firstInputWord = TrimOuterPunctuation(inputTokens[start]);
        var isWhOpening = QuestionWhWords.Contains(firstInputWord) || QuestionWhContractions.Contains(firstInputWord);
        if (!isWhOpening)
        {
            return false;
        }

        var outputTokens = NormalizeQuestionTokens(output);
        var outStart = SkipLeadingQuestionFillers(outputTokens);
        if (outStart >= outputTokens.Length)
        {
            return false;
        }

        // If the output still opens interrogatively (Wh-word, auxiliary, or indirect preamble),
        // or still carries a Wh-word anywhere, it was legitimately reworded rather than answered.
        var outFirst = TrimOuterPunctuation(outputTokens[outStart]);
        if (QuestionAuxiliaryStarts.Contains(outFirst) ||
            QuestionWhWords.Contains(outFirst) ||
            QuestionWhContractions.Contains(outFirst))
        {
            return false;
        }

        foreach (var rawToken in outputTokens)
        {
            var token = TrimOuterPunctuation(rawToken);
            if (QuestionWhWords.Contains(token) || QuestionWhContractions.Contains(token))
            {
                return false;
            }
        }

        var inputSet = new HashSet<string>(ExtractNormalizedContentTokens(input), StringComparer.Ordinal);
        var outputContent = ExtractNormalizedContentTokens(output);
        var novelWords = 0;
        foreach (var token in outputContent)
        {
            if (!inputSet.Contains(token) && !InformalQuestionTokens.Contains(token))
            {
                novelWords++;
            }
        }

        return novelWords > 0;
    }

    private static bool HasCrossScriptDrift(ScriptCounts input, ScriptCounts output)
    {
        // Case 0: Japanese Kana vs Chinese Han-only drift within CJK.
        if (input.JapaneseKana >= 4 && (double)input.JapaneseKana / input.TotalLetters >= 0.20 &&
            output.JapaneseKana == 0 && output.Cjk >= 6)
        {
            return true;
        }

        if (input.Cjk >= 6 && input.JapaneseKana == 0 &&
            output.JapaneseKana >= 4 && (double)output.JapaneseKana / output.TotalLetters >= 0.20)
        {
            return true;
        }

        // Case 1: Input was predominantly one script (Latin or non-Latin) and output dropped most of it
        // while switching strongly into a different script.
        var inputDominant = input.DominantScript();
        if (inputDominant is not null)
        {
            var (script, inCount) = inputDominant.Value;
            var requiredRatio = inCount >= 6 ? 0.35 : 0.50;
            if (inCount >= MinLettersForCrossScriptSource &&
                (double)inCount / input.TotalLetters >= requiredRatio)
            {
                var outCount = output.GetCount(script);
                var retainedLittle = outCount <= Math.Max(1, inCount / 5) &&
                                     (double)outCount / output.TotalLetters < 0.15;
                if (retainedLittle)
                {
                    var outputDominant = output.DominantScript();
                    if (outputDominant is not null && outputDominant.Value.Script != script)
                    {
                        var (outScript, outDomCount) = outputDominant.Value;
                        var minOut = outScript == ScriptBucket.Latin
                            ? MinLatinLettersForCrossScriptTarget
                            : 6;
                        if (outDomCount >= minOut &&
                            (double)outDomCount / output.TotalLetters >= 0.40 &&
                            (outScript != ScriptBucket.Latin || outDomCount > input.GetCount(ScriptBucket.Latin) + 4))
                        {
                            return true;
                        }
                    }
                }
            }
        }

        // Case 2: Latin input gained substantial novel non-Latin script (for instance English translated
        // to Japanese while keeping Latin technical terms like Kubernetes and OAuth).
        if (input.Latin >= 6 &&
            (double)input.Latin / input.TotalLetters >= 0.50)
        {
            foreach (var script in NonLatinScripts)
            {
                var inScriptCount = input.GetCount(script);
                var outScriptCount = output.GetCount(script);
                if (inScriptCount <= 2 && outScriptCount >= MinNovelNonLatinLettersForDrift)
                {
                    var ratio = (double)outScriptCount / output.TotalLetters;
                    if (ratio >= 0.20 || (outScriptCount >= 8 && output.Latin <= input.Latin))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool HasSameScriptLatinDrift(
        string input,
        string output,
        ScriptCounts inScripts,
        ScriptCounts outScripts,
        string? sourceLanguageHint)
    {
        if (outScripts.Latin < MinLatinLettersForLanguageCheck ||
            (double)outScripts.Latin / outScripts.TotalLetters < 0.60)
        {
            return false;
        }

        var inProfile = AnalyzeLatinText(input);
        var outProfile = AnalyzeLatinText(output);
        if (outProfile.DominantLanguage is not { } actualLang)
        {
            return false;
        }

        var normalizedHint = NormalizeLanguageCode(sourceLanguageHint);
        string? expectedLang = null;

        if (inProfile.DominantLanguage is { } detectedIn)
        {
            expectedLang = detectedIn;
        }
        else if (normalizedHint is not null)
        {
            // Never use a stale/mis-tagged hint to reject output when the input itself already
            // looks significantly like the output's language.
            var actualScoreInInput = inProfile.ScoreFor(actualLang);
            var actualRatioInInput = inProfile.TokenCount > 0
                ? actualScoreInInput / inProfile.TokenCount
                : 0.0;
            if (actualScoreInInput < 1.5 && actualRatioInInput < 0.15)
            {
                expectedLang = normalizedHint;
            }
        }

        if (expectedLang is null || string.Equals(expectedLang, actualLang, StringComparison.Ordinal))
        {
            return false;
        }

        // Require strong output separation over the expected language.
        var actualOutScore = outProfile.ScoreFor(actualLang);
        var expectedOutScore = outProfile.ScoreFor(expectedLang);
        if (actualOutScore < expectedOutScore * 1.8 + 1.0)
        {
            return false;
        }

        // Confirm input did not already carry significant presence of the output's language.
        var actualInScore = inProfile.ScoreFor(actualLang);
        var expectedInScore = inProfile.ScoreFor(expectedLang);
        if (actualInScore >= 2.0 || (expectedInScore > 0 && actualInScore * 1.5 >= expectedInScore))
        {
            return false;
        }

        // Never refuse when most output tokens already existed verbatim in the input (proper nouns / loanwords).
        if (HasHighTokenOverlap(inProfile.Tokens, outProfile.Tokens))
        {
            return false;
        }

        // Check input letter floor only when input could not be classified from Latin text alone.
        if (inProfile.DominantLanguage is null && inScripts.TotalLetters < 4)
        {
            return false;
        }

        return true;
    }

    private static bool HasHighTokenOverlap(List<string> inputTokens, List<string> outputTokens)
    {
        if (inputTokens.Count == 0 || outputTokens.Count == 0)
        {
            return false;
        }

        var inputSet = new HashSet<string>(inputTokens, StringComparer.Ordinal);
        var shared = 0;
        foreach (var token in outputTokens)
        {
            if (inputSet.Contains(token))
            {
                shared++;
            }
        }

        return (double)shared / outputTokens.Count >= 0.70;
    }

    private static LatinTextProfile AnalyzeLatinText(string text)
    {
        var rawTokens = ExtractLatinWordTokens(text);
        var scores = new Dictionary<string, double>(TrackedLatinLanguages.Length, StringComparer.Ordinal);
        foreach (var lang in TrackedLatinLanguages)
        {
            scores[lang] = 0.0;
        }

        var normalizedTokens = new List<string>(rawTokens.Count);
        var spanishAccentBonus = 0.0;
        var germanSharpSBonus = 0.0;
        var portugueseNasalBonus = 0.0;
        var frenchAccentBonus = 0.0;
        var dutchDigraphBonus = 0.0;

        for (var i = 0; i < rawTokens.Count; i++)
        {
            var tokenInfo = rawTokens[i];
            var lower = tokenInfo.Lower;
            normalizedTokens.Add(lower);

            if (AllCapsCollisionWords.Contains(tokenInfo.Original))
            {
                continue;
            }

            if (tokenInfo.IsMidSentenceTitleCase && MidSentenceProperNounArticles.Contains(lower))
            {
                continue;
            }

            if (string.Equals(tokenInfo.Original, "I", StringComparison.Ordinal))
            {
                scores["en"] += 1.0;
                continue;
            }

            if (tokenInfo.HasSpanishExclusiveMarker)
            {
                spanishAccentBonus += 1.5;
            }

            if (tokenInfo.HasGermanSharpS)
            {
                germanSharpSBonus += 1.5;
            }

            if (tokenInfo.HasPortugueseNasal)
            {
                portugueseNasalBonus += 1.0;
            }

            if (tokenInfo.HasFrenchAccent && frenchAccentBonus < 0.5)
            {
                frenchAccentBonus += 0.25;
            }

            if (tokenInfo.HasDutchIjDigraph && dutchDigraphBonus < 1.0)
            {
                dutchDigraphBonus += 0.5;
            }

            ScoreToken(lower, scores);

            // Handle multi-word polite markers that disambiguate Romance languages cleanly.
            if (i + 1 < rawTokens.Count)
            {
                var next = rawTokens[i + 1].Lower;
                if (string.Equals(lower, "por", StringComparison.Ordinal) &&
                    string.Equals(next, "favor", StringComparison.Ordinal))
                {
                    scores["es"] += 0.8;
                    scores["pt"] += 0.8;
                }
                else if (string.Equals(lower, "per", StringComparison.Ordinal) &&
                         string.Equals(next, "favore", StringComparison.Ordinal))
                {
                    scores["it"] += 1.2;
                }
            }
        }

        // Check inverted Spanish punctuation marks outside word tokens.
        if (text.Contains('\u00BF') || text.Contains('\u00A1'))
        {
            spanishAccentBonus += 1.5;
        }

        scores["es"] += Math.Min(3.0, spanishAccentBonus);
        scores["de"] += Math.Min(3.0, germanSharpSBonus);
        scores["pt"] += Math.Min(2.0, portugueseNasalBonus);
        scores["fr"] += frenchAccentBonus;
        scores["nl"] += dutchDigraphBonus;

        string? bestLang = null;
        var bestScore = 0.0;
        var secondScore = 0.0;
        foreach (var (lang, score) in scores)
        {
            if (score > bestScore)
            {
                secondScore = bestScore;
                bestScore = score;
                bestLang = lang;
            }
            else if (score > secondScore)
            {
                secondScore = score;
            }
        }

        var tokenCount = normalizedTokens.Count;
        string? dominant = null;
        if (bestLang is not null && tokenCount >= 3)
        {
            var ratio = bestScore / tokenCount;
            var meetsMinimum = tokenCount <= 5
                ? bestScore >= 2.0 && ratio >= 0.40
                : bestScore >= 2.8 && ratio >= 0.22;
            var clearMargin = bestScore >= secondScore * 1.5 + 0.5;
            if (meetsMinimum && clearMargin)
            {
                dominant = bestLang;
            }
        }

        return new LatinTextProfile(dominant, tokenCount, scores, normalizedTokens);
    }

    private static void ScoreToken(string lower, Dictionary<string, double> scores)
    {
        foreach (var (lang, words) in ExclusiveLatinWords)
        {
            if (words.Contains(lower))
            {
                scores[lang] += 1.0;
                return;
            }
        }

        if (SharedLatinWords.TryGetValue(lower, out var shared))
        {
            foreach (var lang in shared.Languages)
            {
                scores[lang] += shared.Weight;
            }

            return;
        }

        // French and Italian apostrophe elisions (e.g. l'application, d'accord, j'ai, qu'on, un'altra).
        if (lower.Contains('\''))
        {
            if (lower.StartsWith("c'est", StringComparison.Ordinal) ||
                lower.StartsWith("j'", StringComparison.Ordinal) ||
                lower.StartsWith("qu'", StringComparison.Ordinal) ||
                lower.StartsWith("n'", StringComparison.Ordinal) ||
                lower.StartsWith("s'il", StringComparison.Ordinal))
            {
                scores["fr"] += 1.0;
            }
            else if (lower.StartsWith("c'\u00E8", StringComparison.Ordinal) ||
                     lower.StartsWith("un'", StringComparison.Ordinal))
            {
                scores["it"] += 1.0;
            }
            else if (lower.StartsWith("l'", StringComparison.Ordinal) ||
                     lower.StartsWith("d'", StringComparison.Ordinal))
            {
                scores["fr"] += 0.5;
                scores["it"] += 0.5;
            }
        }
    }

    private static List<LatinToken> ExtractLatinWordTokens(string text)
    {
        var tokens = new List<LatinToken>();
        var normalized = text.Replace('\u2019', '\'').Replace('\u2018', '\'');
        var i = 0;
        var sentenceBoundaryPending = true;

        while (i < normalized.Length)
        {
            var ch = normalized[i];
            if (ch is '.' or '!' or '?' or '\uFF1F' or '\u00BF' or '\u00A1' or '\n' or '\r' or ':')
            {
                sentenceBoundaryPending = true;
                i++;
                continue;
            }

            if (!IsWordChar(ch))
            {
                i++;
                continue;
            }

            var start = i;
            var hasDigit = false;
            var hasNonLatinLetter = false;
            while (i < normalized.Length && (IsWordChar(normalized[i]) || (normalized[i] == '\'' && i + 1 < normalized.Length && IsWordChar(normalized[i + 1]))))
            {
                if (char.IsDigit(normalized[i]))
                {
                    hasDigit = true;
                }
                else if (normalized[i] != '\'' && !IsLatinLetter(normalized[i]))
                {
                    hasNonLatinLetter = true;
                }

                i++;
            }

            var end = i;
            var attachedToTechSeparator =
                (start > 0 && IsTechSeparator(normalized[start - 1])) ||
                (end < normalized.Length && IsTechSeparator(normalized[end]));

            var slice = normalized[start..end];
            var wasSentenceStart = sentenceBoundaryPending;
            sentenceBoundaryPending = false;

            if (hasDigit || hasNonLatinLetter || attachedToTechSeparator || slice.Length == 0)
            {
                continue;
            }

            var original = slice;
            var lower = slice.ToLowerInvariant();
            var isMidSentenceTitleCase = !wasSentenceStart && IsTitleCase(original);

            tokens.Add(new LatinToken(
                Original: original,
                Lower: lower,
                IsMidSentenceTitleCase: isMidSentenceTitleCase,
                HasSpanishExclusiveMarker: lower.Contains('\u00F1'),
                HasGermanSharpS: lower.Contains('\u00DF'),
                HasPortugueseNasal: lower.Contains('\u00E3') || lower.Contains('\u00F5'),
                HasFrenchAccent: HasAnyFrenchAccent(lower),
                HasDutchIjDigraph: lower.Contains("ij", StringComparison.Ordinal)));
        }

        return tokens;
    }

    private static bool HasAnyFrenchAccent(string lower)
    {
        foreach (var ch in lower)
        {
            if (ch is '\u00E0' or '\u00E2' or '\u00E7' or '\u00E8' or '\u00E9' or '\u00EA' or '\u00EB' or '\u00EE' or '\u00EF' or '\u00F4' or '\u00F9' or '\u00FB' or '\u0153')
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsWordChar(char ch) => char.IsLetterOrDigit(ch);

    private static bool IsTechSeparator(char ch) => ch is '/' or '\\' or '@' or '_';

    private static bool IsTitleCase(string token)
    {
        if (token.Length < 2 || !char.IsUpper(token[0]))
        {
            return false;
        }

        for (var i = 1; i < token.Length; i++)
        {
            if (char.IsLower(token[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLatinLetter(char ch) =>
        ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or
            (>= '\u00C0' and <= '\u00D6') or (>= '\u00D8' and <= '\u00F6') or (>= '\u00F8' and <= '\u024F') or
            (>= '\u1E00' and <= '\u1EFF');

    private static ScriptCounts CountScripts(string text)
    {
        int latin = 0, cjk = 0, kana = 0, hangul = 0, cyrillic = 0, arabic = 0, devanagari = 0, hebrew = 0, greek = 0, thai = 0, other = 0, total = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (!Rune.IsLetter(rune))
            {
                continue;
            }

            total++;
            var v = rune.Value;
            if (v is (>= 0x0041 and <= 0x005A) or (>= 0x0061 and <= 0x007A) or
                (>= 0x00C0 and <= 0x00D6) or (>= 0x00D8 and <= 0x00F6) or (>= 0x00F8 and <= 0x024F) or
                (>= 0x1E00 and <= 0x1EFF))
            {
                latin++;
            }
            else if (v is (>= 0x3040 and <= 0x30FF) or (>= 0x31F0 and <= 0x31FF) or (>= 0xFF65 and <= 0xFF9F))
            {
                cjk++;
                kana++;
            }
            else if (v is (>= 0x4E00 and <= 0x9FFF) or (>= 0x3400 and <= 0x4DBF) or (>= 0xF900 and <= 0xFAFF))
            {
                cjk++;
            }
            else if (v is (>= 0xAC00 and <= 0xD7AF) or (>= 0x1100 and <= 0x11FF) or (>= 0x3130 and <= 0x318F))
            {
                hangul++;
            }
            else if (v is (>= 0x0400 and <= 0x052F))
            {
                cyrillic++;
            }
            else if (v is (>= 0x0600 and <= 0x06FF) or (>= 0x0750 and <= 0x077F) or (>= 0x08A0 and <= 0x08FF) or (>= 0xFB50 and <= 0xFDFF) or (>= 0xFE70 and <= 0xFEFF))
            {
                arabic++;
            }
            else if (v is (>= 0x0900 and <= 0x097F))
            {
                devanagari++;
            }
            else if (v is (>= 0x0590 and <= 0x05FF))
            {
                hebrew++;
            }
            else if (v is (>= 0x0370 and <= 0x03FF))
            {
                greek++;
            }
            else if (v is (>= 0x0E00 and <= 0x0E7F))
            {
                thai++;
            }
            else
            {
                other++;
            }
        }

        return new ScriptCounts(latin, cjk, kana, hangul, cyrillic, arabic, devanagari, hebrew, greek, thai, other, total);
    }

    private static bool SameDominantScript(ScriptCounts left, ScriptCounts right)
    {
        var leftDom = left.DominantScript();
        var rightDom = right.DominantScript();
        return leftDom is not null && rightDom is not null && leftDom.Value.Script == rightDom.Value.Script;
    }

    private static string? NormalizeLanguageCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim().ToLowerInvariant();
        if (trimmed is "" or "auto" or "automatic")
        {
            return null;
        }

        var separator = trimmed.AsSpan().IndexOfAny('-', '_');
        var primary = separator > 0 ? trimmed[..separator] : trimmed;
        return primary.Length == 0 ? null : primary;
    }

    private static string[] NormalizeQuestionTokens(string text) =>
        text.Trim()
            .Replace('\u2019', '\'')
            .Replace('\u2018', '\'')
            .ToLowerInvariant()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static int SkipLeadingQuestionFillers(string[] tokens)
    {
        var start = 0;
        while (start < tokens.Length && QuestionFillers.Contains(TrimOuterPunctuation(tokens[start])))
        {
            start++;
        }

        return start;
    }

    private static List<string> ExtractNormalizedContentTokens(string text, bool expandContractions = false)
    {
        var tokens = NormalizeQuestionTokens(text);
        var result = new List<string>(tokens.Length);
        foreach (var raw in tokens)
        {
            var trimmed = TrimOuterPunctuation(raw);
            if (trimmed.Length == 0 || QuestionFillers.Contains(trimmed))
            {
                continue;
            }

            if (expandContractions && EnglishContractionExpansions.TryGetValue(trimmed, out var expanded))
            {
                result.AddRange(expanded);
            }
            else
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    private static int FindLastQuestionMarkIndex(string text)
    {
        var ascii = text.LastIndexOf('?');
        var fullWidth = text.LastIndexOf('\uFF1F');
        return Math.Max(ascii, fullWidth);
    }

    private static string TrimOuterPunctuation(string token)
    {
        var start = 0;
        while (start < token.Length && char.IsPunctuation(token[start]))
        {
            start++;
        }

        var end = token.Length;
        while (end > start && char.IsPunctuation(token[end - 1]))
        {
            end--;
        }

        return token[start..end];
    }

    private static FrozenDictionary<string, FrozenSet<string>> BuildExclusiveLatinWords() =>
        new Dictionary<string, FrozenSet<string>>(StringComparer.Ordinal)
        {
            ["en"] = new HashSet<string>(StringComparer.Ordinal)
            {
                "the", "and", "that", "this", "these", "those", "with", "for", "are", "were",
                "been", "being", "have", "has", "would", "could", "should", "can", "cannot",
                "you", "your", "yours", "they", "their", "theirs", "them", "we", "our", "ours",
                "she", "her", "hers", "his", "him", "its", "what", "which", "where", "when",
                "who", "whom", "whose", "why", "how", "from", "into", "about", "because",
                "before", "after", "between", "through", "during", "without", "against",
                "around", "while", "there", "here", "just", "only", "very", "more", "most",
                "some", "any", "every", "each", "other", "another", "please", "thanks", "thank",
                "yes", "not", "but", "than", "then", "now", "today", "tomorrow", "yesterday",
                "already", "always", "never", "really", "actually", "going", "need", "think",
                "know", "good", "morning", "my", "mine", "all", "both", "few", "many", "much",
                "such", "same", "own", "until", "unless", "though", "although", "since",
                "maybe", "probably", "at", "if",
                "i'm", "i've", "i'll", "i'd", "you're", "you've", "you'll", "you'd",
                "we're", "we've", "we'll", "we'd", "they're", "they've", "they'll", "they'd",
                "he's", "she's", "it's", "that's", "there's", "here's", "what's", "who's",
                "where's", "when's", "why's", "how's", "don't", "doesn't", "didn't", "isn't",
                "aren't", "wasn't", "weren't", "haven't", "hasn't", "hadn't", "won't",
                "wouldn't", "can't", "couldn't", "shouldn't", "mustn't", "let's",
            }.ToFrozenSet(StringComparer.Ordinal),

            ["es"] = new HashSet<string>(StringComparer.Ordinal)
            {
                "el", "los", "las", "del", "yo", "t\u00FA", "usted", "ustedes", "nosotros",
                "nosotras", "ellos", "ellas", "esto", "eso", "esos", "esas", "aquel", "aquella",
                "mis", "tus", "sus", "nuestro", "nuestra", "nuestros", "nuestras", "y", "pero",
                "sino", "aunque", "mientras", "cuando", "donde", "d\u00F3nde", "c\u00F3mo",
                "qu\u00E9", "qui\u00E9n", "qui\u00E9nes", "cu\u00E1l", "cu\u00E1les",
                "cu\u00E1ndo", "cu\u00E1nto", "cu\u00E1ntos", "muy", "m\u00E1s", "tambi\u00E9n",
                "tampoco", "siempre", "ahora", "hoy", "ma\u00F1ana", "ayer", "despu\u00E9s",
                "luego", "entonces", "adem\u00E1s", "hacia", "hasta", "seg\u00FAn", "s\u00ED",
                "gracias", "hola", "buenos", "buenas", "d\u00EDas", "tardes", "noches",
                "eres", "estoy", "est\u00E1n", "estamos", "estaba", "fueron", "tener",
                "tengo", "tiene", "tienen", "tenemos", "hacer", "hago", "hace", "hacen",
                "puedo", "puede", "pueden", "puedes", "quiero", "quiere", "quieren",
                "hab\u00EDa", "hemos", "deben", "debemos", "deber\u00EDa",
                "deber\u00EDamos", "voy", "creo", "pienso", "necesito", "necesita",
                "necesitamos", "unos", "unas", "mucho", "muchos", "muchas", "aqu\u00ED",
                "all\u00ED", "ah\u00ED", "as\u00ED", "todav\u00EDa", "a\u00FAn", "enviar",
                "env\u00EDame", "conmigo", "contigo", "alguien", "nadie", "ning\u00FAn",
                "ninguna", "alg\u00FAn", "alguna", "cada", "cualquier", "demasiado", "bastante",
                "mismo", "misma", "poco", "otro", "otra", "otros", "otras",
            }.ToFrozenSet(StringComparer.Ordinal),

            ["fr"] = new HashSet<string>(StringComparer.Ordinal)
            {
                "les", "du", "au", "aux", "je", "ils", "elles", "nous", "vous",
                "mon", "ma", "mes", "ta", "tes", "sa", "ses", "notre", "votre", "vos", "leur",
                "leurs", "cet", "cette", "ces", "celui", "celle", "ceux", "celles", "o\u00F9",
                "mais", "donc", "parce", "puisque", "lorsque", "quand", "pourquoi", "quoi",
                "quel", "quels", "quelles", "tr\u00E8s", "moins", "aussi", "toujours",
                "jamais", "maintenant", "aujourd'hui", "demain", "apr\u00E8s", "depuis",
                "pendant", "avec", "sans", "dans", "chez", "vers", "oui", "merci", "bonjour",
                "bonsoir", "salut", "veuillez", "est", "sont", "suis", "sommes", "\u00EAtes",
                "\u00E9tais", "\u00E9tait", "\u00E9t\u00E9", "\u00EAtre", "avoir", "avons",
                "avez", "avait", "avaient", "faire", "fais", "fait", "peut", "peux", "pouvons",
                "pouvez", "peuvent", "veut", "veux", "voulons", "voulez", "veulent", "doit",
                "dois", "devons", "devez", "doivent", "aller", "vais", "allons", "allez",
                "vont", "faut", "pense", "devrions", "voil\u00E0", "voici", "ici", "alors",
                "ensuite", "puis", "d\u00E9j\u00E0", "vraiment", "seulement", "tout", "tous",
                "toute", "toutes", "rien", "quelque", "autre", "autres", "m\u00EAme", "m\u00EAmes",
                "une", "c'est", "j'ai", "n'est", "qu'il", "qu'elle", "qu'on", "qu'est",
                "l'on", "s'il", "j'esp\u00E8re", "m'envoyer", "pour",
            }.ToFrozenSet(StringComparer.Ordinal),

            ["de"] = new HashSet<string>(StringComparer.Ordinal)
            {
                "ich", "wir", "ihr", "euch", "mich", "mir", "dich", "dir", "ihm", "ihn",
                "ihnen", "ihre", "ihrer", "ihres", "ihrem", "ihren", "mein", "meine", "meinen",
                "meinem", "meiner", "meines", "dein", "deine", "seine", "seinen", "seiner",
                "seinem", "unser", "unsere", "unserer", "unserem", "euer", "eure", "der",
                "dem", "ein", "eine", "einen", "einem", "einer", "eines", "kein",
                "keine", "keinen", "keinem", "keiner", "und", "oder", "aber", "sondern", "denn",
                "weil", "dass", "obwohl", "damit", "wenn", "wann", "warum", "wieso", "weshalb",
                "woher", "wohin", "welche", "welcher", "welches", "welchen", "welchem", "nicht",
                "nichts", "etwas", "viele", "wenige", "mehr", "sehr", "auch", "noch", "schon",
                "immer", "nie", "niemals", "jetzt", "heute", "gestern", "dort", "dann",
                "deshalb", "trotzdem", "au\u00DFerdem", "ausserdem", "eigentlich", "vielleicht",
                "wirklich", "einfach", "bitte", "danke", "hallo", "guten", "mit", "von", "vom",
                "zu", "zum", "zur", "auf", "f\u00FCr", "fuer", "\u00FCber", "ueber", "unter",
                "durch", "bei", "beim", "nach", "aus", "vor", "seit", "gegen", "ohne",
                "zwischen", "w\u00E4hrend", "waehrend", "gegen\u00FCber", "ist", "sind", "seid",
                "wird", "wirst", "wurde", "wurden", "habe", "haben", "habt",
                "hatte", "hatten", "h\u00E4tte", "h\u00E4tten", "kann", "k\u00F6nnen",
                "k\u00F6nnte", "k\u00F6nnten", "muss", "m\u00FCssen", "musste", "m\u00FCsste",
                "soll", "sollen", "sollte", "sollten", "darf", "d\u00FCrfen", "m\u00F6gen",
                "m\u00F6chte", "m\u00F6chten", "w\u00FCrde", "w\u00FCrden", "gibt", "geben",
                "geht", "gehen", "machen", "macht", "gemacht", "gesagt", "w\u00E4re",
                "w\u00E4ren", "gewesen", "seien", "diese", "dieser", "dieses", "diesen",
                "diesem", "schicken", "denke", "sie",
            }.ToFrozenSet(StringComparer.Ordinal),

            ["it"] = new HashSet<string>(StringComparer.Ordinal)
            {
                "il", "gli", "dello", "della", "dei", "degli", "delle", "allo", "alla",
                "agli", "dal", "dallo", "dalla", "dai", "dagli", "dalle", "nel",
                "nello", "nella", "nei", "negli", "nelle", "sul", "sullo", "sulla", "sui",
                "sugli", "sulle", "uno", "io", "lui", "lei", "noi", "voi", "loro", "mio", "mia",
                "miei", "mie", "tuo", "tua", "suo", "sua", "nostro", "nostra", "vostro",
                "vostra", "questo", "questa", "questi", "queste", "quello", "quella", "quelli",
                "ed", "oppure", "per\u00F2", "perch\u00E9", "che", "chi", "cosa",
                "dove", "quando", "quanto", "quanti", "quale", "quali", "niente", "nulla",
                "tutto", "tutti", "tutte", "molto", "molti", "molte", "pi\u00F9", "anche",
                "ancora", "adesso", "oggi", "domani", "ieri", "qui", "qua", "l\u00EC",
                "gi\u00E0", "proprio", "soltanto", "davvero", "grazie", "prego", "ciao",
                "buongiorno", "buonasera", "senza", "fra", "dopo", "prima", "fino", "verso",
                "sopra", "sotto", "dentro", "fuori", "sono", "sei", "\u00E8", "siamo", "siete",
                "erano", "stato", "stata", "essere", "avere", "abbiamo", "avete", "hanno",
                "aveva", "faccio", "facciamo", "fatto", "pu\u00F2", "puoi",
                "possiamo", "possono", "devo", "dobbiamo", "devono", "voglio", "vuole",
                "vogliamo", "vogliono", "bisogna", "c'\u00E8", "l'ho", "l'ha", "un'altra",
                "invia", "inviarmi", "di",
            }.ToFrozenSet(StringComparer.Ordinal),

            ["pt"] = new HashSet<string>(StringComparer.Ordinal)
            {
                "um", "uma", "umas", "dos", "nas", "ao", "aos", "\u00E0",
                "\u00E0s", "pelo", "pela", "pelos", "pelas", "num", "numa", "eu", "voc\u00EA",
                "voc\u00EAs", "ele", "ela", "eles", "elas", "n\u00F3s", "meu", "minha", "meus",
                "minhas", "nosso", "nossa", "nossos", "nossas", "isso", "isto", "aquilo",
                "aquele", "aquela", "por\u00E9m", "todavia", "embora", "enquanto", "muito",
                "muita", "muitos", "muitas", "pouco", "tamb\u00E9m", "agora", "hoje",
                "amanh\u00E3", "ontem", "depois", "ent\u00E3o", "ainda", "j\u00E1", "n\u00E3o",
                "sim", "obrigado", "obrigada", "ol\u00E1", "oi", "tudo", "bem", "bom", "boa",
                "at\u00E9", "ap\u00F3s", "\u00E9", "s\u00E3o", "sou", "foi", "foram",
                "ter", "tenho", "tem", "temos", "t\u00EAm", "tinha", "tinham", "fazer",
                "fa\u00E7o", "faz", "fazemos", "fazem", "feito", "pode",
                "podem", "quero", "quer", "querem", "preciso", "precisa",
                "precisamos", "h\u00E1", "havia", "devem", "devemos", "vamos", "vou",
                "vai", "v\u00E3o", "acho", "penso", "aqui", "assim", "mesmo", "mesma", "outro",
                "outra", "outros", "outras", "toda", "todos", "todas", "o", "os", "as",
            }.ToFrozenSet(StringComparer.Ordinal),

            ["nl"] = new HashSet<string>(StringComparer.Ordinal)
            {
                "het", "een", "ik", "jij", "jullie", "wij", "hij", "zij", "ze", "mijn", "jouw",
                "zijn", "haar", "hun", "dit", "deze", "dat", "maar", "omdat", "hoewel",
                "wanneer", "waarom", "waar", "wat", "welke", "niet", "niets", "geen",
                "veel", "weinig", "minder", "ook", "nog", "altijd", "nooit", "nu", "vandaag",
                "gisteren", "daar", "dus", "toch", "misschien", "eigenlijk", "gewoon", "echt",
                "heel", "graag", "alsjeblieft", "alstublieft", "dank", "bedankt", "met",
                "voor", "naar", "uit", "aan", "bij", "onder", "tussen", "zonder", "tegen",
                "sinds", "tijdens", "bent", "waren", "geweest", "wordt",
                "werd", "heb", "hebt", "heeft", "hebben", "hadden", "kan", "kunt",
                "kunnen", "kon", "konden", "zal", "zult", "zullen", "zou", "zouden", "moet",
                "moeten", "moest", "mag", "mogen", "mocht", "wil", "wilt", "willen", "wilde",
                "wouden", "gaat", "gaan", "ging", "doen", "doet", "deed", "gedaan", "zegt",
                "zeggen", "zei", "gezegd", "maakt", "maken", "gemaakt", "mooi", "goed", "slecht",
                "groot", "klein", "nieuw", "nieuwe", "ander", "andere", "kun", "iemand",
                "niemand", "iets", "sturen", "verplaatsen", "van",
            }.ToFrozenSet(StringComparer.Ordinal),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static FrozenDictionary<string, (string[] Languages, double Weight)> BuildSharedLatinWords()
    {
        var map = new Dictionary<string, (string[], double)>(StringComparer.Ordinal)
        {
            ["is"] = (["en", "nl"], 0.6),
            ["of"] = (["en", "nl"], 0.6),
            ["had"] = (["en", "nl"], 0.5),
            ["want"] = (["en", "nl"], 0.5),
            ["will"] = (["en", "de"], 0.5),
            ["so"] = (["en", "de"], 0.5),
            ["an"] = (["en", "de"], 0.5),
            ["on"] = (["en", "fr"], 0.5),
            ["was"] = (["en", "de", "nl"], 0.4),
            ["in"] = (["en", "de", "it", "nl"], 0.35),
            ["die"] = (["de", "nl"], 0.6),
            ["des"] = (["fr", "de"], 0.5),
            ["den"] = (["de", "nl"], 0.4),
            ["als"] = (["de", "nl"], 0.5),
            ["wie"] = (["de", "nl"], 0.5),
            ["hier"] = (["fr", "de", "nl"], 0.4),
            ["morgen"] = (["de", "nl"], 0.5),
            ["alle"] = (["de", "nl", "it"], 0.4),
            ["alles"] = (["de", "nl"], 0.5),
            ["da"] = (["pt", "de", "it"], 0.4),
            ["das"] = (["de", "pt"], 0.6),
            ["uns"] = (["de", "pt"], 0.5),
            ["werden"] = (["de", "nl"], 0.6),
            ["worden"] = (["de", "nl"], 0.6),
            ["le"] = (["fr", "it"], 0.6),
            ["quelle"] = (["fr", "it"], 0.6),
            ["posso"] = (["it", "pt"], 0.6),
            ["deve"] = (["it", "pt"], 0.6),
            ["somos"] = (["es", "pt"], 0.6),
            ["queremos"] = (["es", "pt"], 0.6),
            ["podemos"] = (["es", "pt"], 0.6),
            ["es"] = (["es", "de"], 0.6),
            ["la"] = (["es", "fr", "it"], 0.4),
            ["de"] = (["es", "fr", "pt", "nl"], 0.4),
            ["que"] = (["es", "fr", "pt"], 0.45),
            ["en"] = (["es", "fr", "nl"], 0.4),
            ["con"] = (["es", "it"], 0.6),
            ["una"] = (["es", "it"], 0.6),
            ["un"] = (["es", "fr"], 0.5),
            ["por"] = (["es", "pt"], 0.6),
            ["para"] = (["es", "pt"], 0.6),
            ["esta"] = (["es", "pt"], 0.6),
            ["est\u00E1"] = (["es", "pt"], 0.6),
            ["desde"] = (["es", "pt"], 0.6),
            ["antes"] = (["es", "pt"], 0.6),
            ["entre"] = (["es", "fr", "pt"], 0.45),
            ["sobre"] = (["es", "pt"], 0.6),
            ["qual"] = (["it", "pt"], 0.6),
            ["non"] = (["fr", "it"], 0.5),
            ["nos"] = (["fr", "pt"], 0.5),
            ["tu"] = (["es", "fr", "it", "pt"], 0.3),
            ["e"] = (["it", "pt"], 0.5),
            ["sempre"] = (["it", "pt"], 0.5),
        };
        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static readonly ScriptBucket[] NonLatinScripts =
    [
        ScriptBucket.Cjk,
        ScriptBucket.Hangul,
        ScriptBucket.Cyrillic,
        ScriptBucket.Arabic,
        ScriptBucket.Devanagari,
        ScriptBucket.Hebrew,
        ScriptBucket.Greek,
        ScriptBucket.Thai,
    ];

    private static FrozenDictionary<string, string[]> BuildEnglishContractionExpansions() =>
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["i'm"] = ["i", "am"],
            ["i've"] = ["i", "have"],
            ["i'll"] = ["i", "will"],
            ["i'd"] = ["i", "would"],
            ["you're"] = ["you", "are"],
            ["you've"] = ["you", "have"],
            ["you'll"] = ["you", "will"],
            ["you'd"] = ["you", "would"],
            ["we're"] = ["we", "are"],
            ["we've"] = ["we", "have"],
            ["we'll"] = ["we", "will"],
            ["we'd"] = ["we", "would"],
            ["they're"] = ["they", "are"],
            ["they've"] = ["they", "have"],
            ["they'll"] = ["they", "will"],
            ["they'd"] = ["they", "would"],
            ["he's"] = ["he", "is"],
            ["he'll"] = ["he", "will"],
            ["he'd"] = ["he", "would"],
            ["she's"] = ["she", "is"],
            ["she'll"] = ["she", "will"],
            ["she'd"] = ["she", "would"],
            ["it's"] = ["it", "is"],
            ["it'll"] = ["it", "will"],
            ["that's"] = ["that", "is"],
            ["there's"] = ["there", "is"],
            ["here's"] = ["here", "is"],
            ["what's"] = ["what", "is"],
            ["what're"] = ["what", "are"],
            ["where's"] = ["where", "is"],
            ["where're"] = ["where", "are"],
            ["when's"] = ["when", "is"],
            ["who's"] = ["who", "is"],
            ["who're"] = ["who", "are"],
            ["why's"] = ["why", "is"],
            ["how's"] = ["how", "is"],
            ["isn't"] = ["is", "not"],
            ["aren't"] = ["are", "not"],
            ["wasn't"] = ["was", "not"],
            ["weren't"] = ["were", "not"],
            ["don't"] = ["do", "not"],
            ["doesn't"] = ["does", "not"],
            ["didn't"] = ["did", "not"],
            ["can't"] = ["can", "not"],
            ["cannot"] = ["can", "not"],
            ["couldn't"] = ["could", "not"],
            ["shouldn't"] = ["should", "not"],
            ["wouldn't"] = ["would", "not"],
            ["won't"] = ["will", "not"],
            ["hasn't"] = ["has", "not"],
            ["haven't"] = ["have", "not"],
            ["hadn't"] = ["had", "not"],
            ["mustn't"] = ["must", "not"],
            ["needn't"] = ["need", "not"],
            ["let's"] = ["let", "us"],
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private enum ScriptBucket
    {
        Latin,
        Cjk,
        Hangul,
        Cyrillic,
        Arabic,
        Devanagari,
        Hebrew,
        Greek,
        Thai,
        Other,
    }

    private readonly record struct ScriptCounts(
        int Latin,
        int Cjk,
        int JapaneseKana,
        int Hangul,
        int Cyrillic,
        int Arabic,
        int Devanagari,
        int Hebrew,
        int Greek,
        int Thai,
        int Other,
        int TotalLetters)
    {
        public int GetCount(ScriptBucket script) => script switch
        {
            ScriptBucket.Latin => Latin,
            ScriptBucket.Cjk => Cjk,
            ScriptBucket.Hangul => Hangul,
            ScriptBucket.Cyrillic => Cyrillic,
            ScriptBucket.Arabic => Arabic,
            ScriptBucket.Devanagari => Devanagari,
            ScriptBucket.Hebrew => Hebrew,
            ScriptBucket.Greek => Greek,
            ScriptBucket.Thai => Thai,
            _ => Other,
        };

        public (ScriptBucket Script, int Count)? DominantScript()
        {
            if (TotalLetters == 0)
            {
                return null;
            }

            var bestScript = ScriptBucket.Latin;
            var bestCount = Latin;
            Check(ScriptBucket.Cjk, Cjk, ref bestScript, ref bestCount);
            Check(ScriptBucket.Hangul, Hangul, ref bestScript, ref bestCount);
            Check(ScriptBucket.Cyrillic, Cyrillic, ref bestScript, ref bestCount);
            Check(ScriptBucket.Arabic, Arabic, ref bestScript, ref bestCount);
            Check(ScriptBucket.Devanagari, Devanagari, ref bestScript, ref bestCount);
            Check(ScriptBucket.Hebrew, Hebrew, ref bestScript, ref bestCount);
            Check(ScriptBucket.Greek, Greek, ref bestScript, ref bestCount);
            Check(ScriptBucket.Thai, Thai, ref bestScript, ref bestCount);
            Check(ScriptBucket.Other, Other, ref bestScript, ref bestCount);
            return bestCount > 0 ? (bestScript, bestCount) : null;

            static void Check(ScriptBucket bucket, int count, ref ScriptBucket best, ref int max)
            {
                if (count > max)
                {
                    max = count;
                    best = bucket;
                }
            }
        }
    }

    private readonly record struct LatinToken(
        string Original,
        string Lower,
        bool IsMidSentenceTitleCase,
        bool HasSpanishExclusiveMarker,
        bool HasGermanSharpS,
        bool HasPortugueseNasal,
        bool HasFrenchAccent,
        bool HasDutchIjDigraph);

    private sealed record LatinTextProfile(
        string? DominantLanguage,
        int TokenCount,
        Dictionary<string, double> Scores,
        List<string> Tokens)
    {
        public double ScoreFor(string language) =>
            Scores.TryGetValue(language, out var score) ? score : 0.0;
    }
}
