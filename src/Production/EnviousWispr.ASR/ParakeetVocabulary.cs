namespace EnviousWispr.ASR;

internal sealed class ParakeetVocabulary
{
    private static readonly HashSet<string> FrenchEnglishBlocklistTokens = new(StringComparer.Ordinal)
    {
        " the", " The",
        " and", " And",
        " they",
        " you", " You",
        " with",
        " that", " That",
        " this", " This",
        " have",
        " from",
        " was", " Was",
        " were",
        " are",
        " been",
        " would",
        " could",
        " will",
        " their",
        " there",
        " when",
        " what",
        " where",
        " which",
        " who",
        " not",
        " But", " but",
        " So", " so",
        " It",
        " we", " We",
        " our",
        " your",
        " my",
        " him",
        " her",
        " them",
        " these",
    };

    // THE UNKNOWN PIECE IS GREEK'S FINAL SIGMA. No Parakeet alphabet has "ς", and the model writes its unknown
    // piece where the letter belongs. The shipped Ultra export adds this block to that piece's score so it is
    // never chosen; it is taken off only straight after a Greek letter. Ref: #550.
    private const float UnknownPieceBlock = -10_000f;

    // A real score is below this once the block is off. A file with a smaller block, or none, lands above it, and
    // one with a larger block never beats a real piece: both are chosen from exactly as before.
    private const float HighestUnblockedScore = 50f;

    private readonly bool[] _latinMask;
    private readonly bool[] _cyrillicMask;
    private readonly bool[] _greekMask;
    private readonly bool[] _frenchEnglishBlocklistMask;
    private readonly bool[] _endsInGreekLetter;
    private readonly int _unknownIndex;

    private ParakeetVocabulary(string[] tokens, int blankIndex)
    {
        Tokens = tokens;
        BlankIndex = blankIndex;
        _unknownIndex = Array.IndexOf(tokens, "<unk>");
        _endsInGreekLetter = Array.ConvertAll(tokens, EndsInGreek);
        _latinMask = BuildScriptMask(tokens, blankIndex, ParakeetScript.Latin);
        _cyrillicMask = BuildScriptMask(tokens, blankIndex, ParakeetScript.Cyrillic);
        _greekMask = BuildScriptMask(tokens, blankIndex, ParakeetScript.Greek);
        _frenchEnglishBlocklistMask = BuildFrenchEnglishBlocklistMask(tokens, blankIndex);
    }

    public string[] Tokens { get; }

    public int Size => Tokens.Length;

    public int BlankIndex { get; }

    public bool[]? MaskFor(ParakeetScript? script) => script switch
    {
        ParakeetScript.Latin => _latinMask,
        ParakeetScript.Cyrillic => _cyrillicMask,
        ParakeetScript.Greek => _greekMask,
        _ => null,
    };

    /// <summary>
    /// Returns the French-only English-exclusive word blocklist mask matching macOS <c>TdtDecoderV3</c> (#630/#840/#1678),
    /// or null for every other language so non-French Latin languages remain untouched.
    /// </summary>
    public bool[]? FrenchBlocklistMaskFor(string? effectiveLanguage) =>
        string.Equals(effectiveLanguage, "fr", StringComparison.OrdinalIgnoreCase)
            ? _frenchEnglishBlocklistMask
            : null;

    internal static ParakeetVocabulary FromTokens(string[] tokens, int blankIndex)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentOutOfRangeException.ThrowIfNegative(blankIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(blankIndex, tokens.Length);
        return new ParakeetVocabulary(tokens, blankIndex);
    }

    /// <summary>The softmax probability of one entry of <paramref name="logits"/>.</summary>
    internal static float Probability(ReadOnlySpan<float> logits, int index)
    {
        var chosen = logits[index];
        var sum = 0d;
        foreach (var logit in logits)
        {
            sum += Math.Exp(logit - chosen);
        }

        return (float)(1d / sum);
    }

    internal static int SelectToken(
        ReadOnlySpan<float> logits,
        int blankIndex,
        bool[]? allowedTokenMask) =>
        SelectToken(logits, blankIndex, allowedTokenMask, blockedTokenMask: null);

    internal static int SelectToken(
        ReadOnlySpan<float> logits,
        int blankIndex,
        bool[]? allowedTokenMask,
        bool[]? blockedTokenMask) =>
        Restrict(logits, IndexOfMaximum(logits), blankIndex, allowedTokenMask, blockedTokenMask);

    /// <summary>One greedy choice, told which piece the model wrote last.</summary>
    /// <remarks>The unknown piece is never swapped for a letter, mark or digit by the language lock.</remarks>
    internal int SelectAfter(
        ReadOnlySpan<float> logits,
        int previousToken,
        bool[]? allowedTokenMask,
        bool[]? blockedTokenMask)
    {
        var selected = IndexOfMaximum(logits);
        if (selected == _unknownIndex)
        {
            return selected;
        }

        var choice = Restrict(logits, selected, BlankIndex, allowedTokenMask, blockedTokenMask);
        if (_unknownIndex >= 0 && EndsInGreekLetter(previousToken))
        {
            // Measured against what would be written otherwise, so a piece the lock rules out does not hide it.
            var unblocked = logits[_unknownIndex] - UnknownPieceBlock;
            if (unblocked <= HighestUnblockedScore && unblocked > logits[choice])
            {
                return _unknownIndex;
            }
        }

        return choice;
    }

    internal bool IsUnknown(int token) => token == _unknownIndex;

    internal bool EndsInGreekLetter(int token) =>
        (uint)token < (uint)_endsInGreekLetter.Length && _endsInGreekLetter[token];

    // A separate accent mark belongs to the letter before it.
    private static bool EndsInGreek(string piece)
    {
        for (var index = piece.Length - 1; index >= 0; index--)
        {
            var letter = piece[index];
            if (char.GetUnicodeCategory(letter) == System.Globalization.UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            return letter is (>= '\u0370' and <= '\u03FF') or (>= '\u1F00' and <= '\u1FFF') && char.IsLetter(letter);
        }

        return false;
    }

    private static int Restrict(
        ReadOnlySpan<float> logits,
        int selected,
        int blankIndex,
        bool[]? allowedTokenMask,
        bool[]? blockedTokenMask)
    {
        if (selected == blankIndex)
        {
            return selected;
        }

        if (allowedTokenMask is not null &&
            ((uint)selected >= (uint)allowedTokenMask.Length || !allowedTokenMask[selected]))
        {
            var scriptFallback = FindBestAllowedToken(
                logits,
                blankIndex,
                allowedTokenMask,
                blockedTokenMask: null);
            if (scriptFallback >= 0)
            {
                selected = scriptFallback;
            }
        }

        if (blockedTokenMask is not null &&
            (uint)selected < (uint)blockedTokenMask.Length &&
            blockedTokenMask[selected])
        {
            var blocklistFallback = FindBestAllowedToken(
                logits,
                blankIndex,
                allowedTokenMask,
                blockedTokenMask);
            if (blocklistFallback >= 0)
            {
                selected = blocklistFallback;
            }
        }

        return selected;
    }

    private static int FindBestAllowedToken(
        ReadOnlySpan<float> logits,
        int blankIndex,
        bool[]? allowedTokenMask,
        bool[]? blockedTokenMask)
    {
        var limit = allowedTokenMask is not null
            ? Math.Min(logits.Length, allowedTokenMask.Length)
            : logits.Length;
        var bestIndex = -1;
        var bestValue = float.NegativeInfinity;
        for (var index = 0; index < limit; index++)
        {
            if (index == blankIndex)
            {
                continue;
            }

            if (allowedTokenMask is not null && !allowedTokenMask[index])
            {
                continue;
            }

            if (blockedTokenMask is not null &&
                (uint)index < (uint)blockedTokenMask.Length &&
                blockedTokenMask[index])
            {
                continue;
            }

            if (logits[index] > bestValue)
            {
                bestValue = logits[index];
                bestIndex = index;
            }
        }

        return bestIndex;
    }

    internal static bool IsControlToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var trimmed = token.AsSpan().Trim();
        return trimmed.Length >= 2 && trimmed[0] == '<' && trimmed[^1] == '>';
    }

    private static bool[] BuildScriptMask(string[] tokens, int blankIndex, ParakeetScript script)
    {
        var mask = new bool[tokens.Length];
        for (var index = 0; index < tokens.Length; index++)
        {
            if (index == blankIndex || IsControlToken(tokens[index]))
            {
                continue;
            }

            mask[index] = TokenLanguageFilter.Matches(tokens[index], script);
        }

        return mask;
    }

    private static bool[] BuildFrenchEnglishBlocklistMask(string[] tokens, int blankIndex)
    {
        var mask = new bool[tokens.Length];
        for (var index = 0; index < tokens.Length; index++)
        {
            if (index == blankIndex || IsControlToken(tokens[index]) || string.IsNullOrEmpty(tokens[index]))
            {
                continue;
            }

            var normalized = tokens[index].Replace('\u2581', ' ');
            mask[index] = FrenchEnglishBlocklistTokens.Contains(normalized);
        }

        return mask;
    }

    internal static int IndexOfMaximum(ReadOnlySpan<float> values)
    {
        var bestIndex = 0;
        var bestValue = float.NegativeInfinity;
        for (var index = 0; index < values.Length; index++)
        {
            if (values[index] > bestValue)
            {
                bestValue = values[index];
                bestIndex = index;
            }
        }

        return bestIndex;
    }

    public static ParakeetVocabulary Load(string path)
    {
        var byId = new Dictionary<int, string>();
        var maximumId = -1;
        foreach (var line in File.ReadLines(path))
        {
            if (line.Length == 0)
            {
                continue;
            }

            var separator = line.LastIndexOf(' ');
            if (separator < 0 ||
                !int.TryParse(
                    line.AsSpan(separator + 1),
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var id) ||
                id < 0)
            {
                throw new InvalidDataException("The Parakeet vocabulary is malformed.");
            }

            if (!byId.TryAdd(id, line[..separator].Replace('\u2581', ' ')))
            {
                throw new InvalidDataException("The Parakeet vocabulary contains a duplicate identifier.");
            }

            maximumId = Math.Max(maximumId, id);
        }

        if (maximumId < 0 || byId.Count != maximumId + 1)
        {
            throw new InvalidDataException("The Parakeet vocabulary is incomplete.");
        }

        var tokens = new string[maximumId + 1];
        foreach (var (id, token) in byId)
        {
            tokens[id] = token;
        }

        var blankIndex = Array.IndexOf(tokens, "<blk>");
        if (blankIndex < 0)
        {
            throw new InvalidDataException("The Parakeet vocabulary has no blank token.");
        }

        return new ParakeetVocabulary(tokens, blankIndex);
    }
}
