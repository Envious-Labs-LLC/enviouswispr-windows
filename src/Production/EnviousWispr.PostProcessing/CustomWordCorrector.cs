using System.Buffers;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Settings;
using EnviousWispr.PostProcessing.Learning;

namespace EnviousWispr.PostProcessing;

public sealed record WordCorrectionResult(string Text, int ReplacementCount)
{
    public IReadOnlyList<TextSpan> HardSwapSpans { get; init; } = [];
}

public static partial class CustomWordCorrector
{
    public const double SimilarityThreshold = 0.82;

    /// <summary>How close a heard word must be when the user asked for a generous match.</summary>
    public const double LooseSimilarityThreshold = 0.72;

    /// <summary>How close a heard word must be when the user asked for a mean one.</summary>
    public const double StrictSimilarityThreshold = 0.92;

    /// <summary>How close a heard PHRASE must be to a custom phrase before it is corrected.</summary>
    /// <remarks>
    /// A HIGHER BAR THAN A SINGLE WORD, and macOS uses the same number. More words means more ways to
    /// be accidentally similar - two unrelated three-word phrases share their shape far more often
    /// than two unrelated words share their spelling - so the same bar would correct sentences nobody
    /// was aiming at.
    /// </remarks>
    public const double MultiWordSimilarityThreshold = 0.85;

    /// <summary>Added to a phrase's bar when the phrase contains an everyday word.</summary>
    /// <remarks>
    /// "SOUTH BAY" AND "SOUTH DAY" DIFFER BY ONE LETTER AND BY EVERYTHING ELSE. A phrase carrying a
    /// word people say constantly is far likelier to appear by accident, so it has to be a closer
    /// match before anything is changed. A choice the user made themselves REPLACES this rather than
    /// adding to it: somebody who asked for a generous match on a phrase asked for it knowing what
    /// the phrase contains.
    /// </remarks>
    public const double StopWordPenalty = 0.05;

    public const double AmbiguityMargin = 0.05;

    /// <summary>Minimum surface length for lower-authority vocabulary pack fuzzy matching (macOS #992).</summary>
    public const int PackFuzzyMinLength = 7;

    /// <summary>Additive stricter similarity bump for lower-authority vocabulary pack fuzzy matching (macOS #992).</summary>
    public const double PackFuzzyThresholdBump = 0.05;

    /// <summary>
    /// How much closer a heard word must be to an imported contact name (#843). Smaller than the pack bump:
    /// that one set right a third as many misheard names, and setting names right is why they are imported.
    /// </summary>
    public const double ContactFuzzyThresholdBump = 0.02;

    private static readonly HashSet<string> ReservedTriggerWords =
        new(["emoji", "emoticon"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The everyday words that make a PHRASE need a closer match.</summary>
    /// <remarks>
    /// A SHORTER LIST THAN THE SINGLE-WORD ONE, AND macOS'S OWN. Reusing the 44-word set meant
    /// "drove from bostin" against "drive from boston" was refused here and accepted there, purely
    /// because "from" is in the larger list. These fourteen are the words the reference platform
    /// treats as common enough to raise the bar - copied rather than reasoned about, because a set
    /// that disagrees with macOS by one word disagrees with it on real sentences.
    /// </remarks>
    private static readonly HashSet<string> PhraseStopWords = new(
        [
            "the", "and", "or", "is", "to", "for", "in",
            "a", "at", "on", "of", "we", "you", "it",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> FuzzyStopWords = new(
        [
            "a", "an", "and", "are", "as", "at", "be", "but", "by", "for", "from",
            "he", "her", "his", "i", "in", "is", "it", "me", "my", "of", "on", "or",
            "our", "she", "so", "that", "the", "their", "them", "they", "this", "to",
            "up", "was", "we", "were", "with", "you", "your",
        ],
        StringComparer.OrdinalIgnoreCase);

    private const int IndexCacheCapacity = 8;
    private static readonly object IndexCacheLock = new();
    private static readonly List<CachedIndexEntry> IndexCache = new(IndexCacheCapacity);

    public static WordCorrectionResult Correct(
        string text,
        IReadOnlyList<CustomWordEntry> customWords) =>
        Correct(text, customWords, packWords: null, excludeLearnedAliases: false);

    public static WordCorrectionResult Correct(
        string text,
        IReadOnlyList<CustomWordEntry> customWords,
        IReadOnlyList<CustomWordEntry>? packWords) =>
        Correct(text, customWords, packWords, excludeLearnedAliases: false);

    public static WordCorrectionResult Correct(
        string text,
        IReadOnlyList<CustomWordEntry> customWords,
        IReadOnlyList<CustomWordEntry>? packWords,
        bool excludeLearnedAliases,
        bool reserveExcludedLearnedAliases = false,
        string? languageCode = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(customWords);
        if (text.Length == 0 || (customWords.Count == 0 && (packWords is null || packWords.Count == 0)))
        {
            return new WordCorrectionResult(text, 0);
        }

        var index = GetOrBuildIndex(customWords, packWords, excludeLearnedAliases, reserveExcludedLearnedAliases);
        if (index.IsEmpty)
        {
            return new WordCorrectionResult(text, 0);
        }

        // EVERYTHING IS DECIDED AGAINST WHAT THE PERSON ACTUALLY SAID, AND WRITTEN BACK ONCE.
        // Rewriting the text as we go made three separate things depend on order: two phrases that
        // overlap gave whichever row came first, a word written in by one row could be found and
        // rewritten again by the next, and the fuzzy pass read a sentence that already contained
        // words nobody had said - counting one span of the original twice.
        //
        // PHRASES ARE SETTLED POSITION BY POSITION, LEFT TO RIGHT, which is how macOS reads a
        // sentence. Resolving every exact phrase in the whole sentence before any near match let a
        // phrase starting LATER beat one starting earlier: with "north bae sun" and rules for
        // "north bay" and "bae sun", the exact "bae sun" won and macOS writes "North Bay". Leftmost
        // is a precedence rule there, not a coincidence, so two overlapping phrases that start in
        // different places are not a tie and are not treated as one.
        var claimed = new List<Span>();
        Match[]? tokens = null;
        var proposals = new List<Proposal>();

        SettleWords(text, index, claimed, proposals, ref tokens, languageCode);

        // IMPORTED NAMES COME LAST, over text no other word changed or recognises (#843). Sharing one matching
        // pool, hundreds of names made a typed word's near match look ambiguous or took over its spelling.
        if (index.ImportedNames is { } names)
        {
            var settled = proposals.Count;
            SettleWords(text, names, claimed, proposals, ref tokens, languageCode);
            if (proposals.Count > settled)
            {
                tokens ??= WordTokenRegex().Matches(text).ToArray();
                var kept = settled;
                for (var i = settled; i < proposals.Count; i++)
                {
                    if (!TouchesKnownSurface(text, tokens, index, proposals[i]))
                    {
                        proposals[kept++] = proposals[i];
                    }
                }

                proposals.RemoveRange(kept, proposals.Count - kept);
            }
        }

        if (proposals.Count == 0)
        {
            return new WordCorrectionResult(text, 0);
        }

        // LEFT TO RIGHT over non-overlapping settled spans to build output text, replacement count,
        // and final post-rewrite HardSwapSpans in one linear pass.
        proposals.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var rewritten = new StringBuilder(text.Length);
        var hardSwapSpans = new List<TextSpan>();
        var cursor = 0;
        var delta = 0;
        var replacementCount = 0;

        foreach (var proposal in proposals)
        {
            if (proposal.IsHardSwap)
            {
                hardSwapSpans.Add(new TextSpan(proposal.Start + delta, proposal.Replacement.Length));
            }

            if (!proposal.MutatesText)
            {
                continue;
            }

            rewritten.Append(text, cursor, proposal.Start - cursor);
            rewritten.Append(proposal.Replacement);
            delta += proposal.Replacement.Length - proposal.Length;
            cursor = proposal.Start + proposal.Length;
            replacementCount++;
        }

        if (replacementCount == 0)
        {
            return new WordCorrectionResult(text, 0)
            {
                HardSwapSpans = hardSwapSpans,
            };
        }

        rewritten.Append(text, cursor, text.Length - cursor);
        return new WordCorrectionResult(rewritten.ToString(), replacementCount)
        {
            HardSwapSpans = hardSwapSpans,
        };
    }

    private static void SettleWords(
        string text,
        CompiledWordIndex index,
        List<Span> claimed,
        List<Proposal> proposals,
        ref Match[]? tokens,
        string? languageCode)
    {
        if (index.HasLearnedCandidates)
        {
            // Dec 6 precedence: settle every non-learned Hard swap (compound, phrase, exact, fuzzy) before
            // any Self-Learning entry can claim overlapping text in either direction.
            RunCorrectionPasses(text, index, claimed, proposals, ref tokens, allowLearned: false, languageCode);
        }

        RunCorrectionPasses(text, index, claimed, proposals, ref tokens, allowLearned: true, languageCode);
    }

    /// <summary>What the other words recognise is theirs, even where it was already written right.</summary>
    /// <remarks>
    /// Asked about each change an imported name wants to make, never about the whole text: marking every known
    /// word first made a very long transcript many times slower.
    /// </remarks>
    private static bool TouchesKnownSurface(string text, Match[] tokens, CompiledWordIndex index, Proposal proposal)
    {
        // The first word that ends after the change starts.
        var low = 0;
        var high = tokens.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (tokens[middle].Index + tokens[middle].Length <= proposal.Start)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        var end = proposal.Start + proposal.Length;
        var from = Math.Max(0, low - index.KnownSurfaceWordCount + 1);
        for (var first = from; first < tokens.Length && tokens[first].Index < end; first++)
        {
            var maxRun = Math.Min(index.KnownSurfaceWordCount, tokens.Length - first);
            for (var run = 1; run <= maxRun; run++)
            {
                var start = tokens[first].Index;
                var stop = tokens[first + run - 1].Index + tokens[first + run - 1].Length;
                if (stop <= proposal.Start)
                {
                    continue;
                }

                var surface = CollapseSpaces(text.Substring(start, stop - start));
                if (index.KnownSurfaces.Contains(surface) ||
                    (EditAlignment.PossessiveStem(surface) is { } stem && index.KnownSurfaces.Contains(stem)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void RunCorrectionPasses(
        string text,
        CompiledWordIndex index,
        List<Span> claimed,
        List<Proposal> proposals,
        ref Match[]? tokens,
        bool allowLearned,
        string? languageCode)
    {
        // Pass 0 (#3893): N-gram compound canonical matching ("Chat G P T" -> "ChatGPT") across
        // whitespace-only boundaries, yielding to any strictly longer valid Hard-swap phrase at the same start.
        if (index.HasNoSpaceCanonicals)
        {
            tokens ??= WordTokenRegex().Matches(text).ToArray();
            CompoundNgramProposals(text, tokens, index, claimed, proposals, allowLearned, languageCode);
        }

        if (index.HasPhrases)
        {
            tokens ??= WordTokenRegex().Matches(text).ToArray();
            proposals.AddRange(PhraseProposals(text, tokens, index, claimed, allowLearned, languageCode));
        }

        // SINGLE WORDS AFTERWARDS, both exact and near, over whatever the phrases left.
        if (index.HasSingleWords)
        {
            ExactProposals(text, index, claimed, proposals, allowLearned);
        }

        if (index.HasFuzzyCandidates)
        {
            tokens ??= WordTokenRegex().Matches(text).ToArray();
            FuzzyProposals(text, tokens, index, claimed, proposals, allowLearned, languageCode);
        }
    }

    private static CompiledWordIndex GetOrBuildIndex(
        IReadOnlyList<CustomWordEntry> customWords,
        IReadOnlyList<CustomWordEntry>? packWords,
        bool excludeLearnedAliases,
        bool reserveExcludedLearnedAliases)
    {
        if (customWords is CustomWordEntry[] customArray && (packWords is null || packWords is CustomWordEntry[]))
        {
            var packArray = packWords as CustomWordEntry[];
            lock (IndexCacheLock)
            {
                for (var i = IndexCache.Count - 1; i >= 0; i--)
                {
                    var cached = IndexCache[i];
                    if (cached.Matches(customArray, packArray, excludeLearnedAliases, reserveExcludedLearnedAliases))
                    {
                        if (i != IndexCache.Count - 1)
                        {
                            IndexCache.RemoveAt(i);
                            IndexCache.Add(cached);
                        }

                        return cached.Index;
                    }
                }
            }

            var built = CompiledWordIndex.Build(
                customArray,
                packArray,
                excludeLearnedAliases,
                reserveExcludedLearnedAliases);
            lock (IndexCacheLock)
            {
                for (var i = 0; i < IndexCache.Count; i++)
                {
                    if (IndexCache[i].Matches(customArray, packArray, excludeLearnedAliases, reserveExcludedLearnedAliases))
                    {
                        return IndexCache[i].Index;
                    }
                }

                if (IndexCache.Count >= IndexCacheCapacity)
                {
                    IndexCache.RemoveAt(0);
                }

                IndexCache.Add(new CachedIndexEntry(
                    customArray,
                    (CustomWordEntry[])customArray.Clone(),
                    packArray,
                    packArray is { Length: > 0 } ? (CustomWordEntry[])packArray.Clone() : null,
                    excludeLearnedAliases,
                    reserveExcludedLearnedAliases,
                    built));
            }

            return built;
        }

        return CompiledWordIndex.Build(customWords, packWords, excludeLearnedAliases, reserveExcludedLearnedAliases);
    }

    /// <summary>Finds the single words written exactly as the list spells them.</summary>
    private static void ExactProposals(
        string text,
        CompiledWordIndex index,
        List<Span> claimed,
        List<Proposal> accepted,
        bool allowLearned)
    {
        var hits = new List<ExactHit>();

        // 1. Single O(text.Length) pass over maximal letter/number runs against exact alnum map.
        if (index.ExactAlnumSingleWords.Count > 0)
        {
            var pos = 0;
            while (pos < text.Length)
            {
                if (!IsWordChar(text[pos]))
                {
                    pos++;
                    continue;
                }

                var start = pos;
                pos++;
                while (pos < text.Length && IsWordChar(text[pos]))
                {
                    pos++;
                }

                var length = pos - start;
                var slice = text.Substring(start, length);
                if (index.ExactAlnumSingleWords.TryGetValue(slice, out var candidate) &&
                    (allowLearned || !candidate.IsLearned))
                {
                    hits.Add(new ExactHit(start, length, candidate));
                }
            }
        }

        // 2. Single O(text.Length) pass over Aho-Corasick trie for surfaces containing punctuation/hyphens.
        if (index.ExactComplexMatcher is not null)
        {
            index.ExactComplexMatcher.FindMatches(text, hits, allowLearned);
        }

        if (hits.Count == 0)
        {
            return;
        }

        if (hits.Count > 1)
        {
            hits.Sort(static (a, b) =>
            {
                var lenCmp = b.Candidate.Surface.Length.CompareTo(a.Candidate.Surface.Length);
                if (lenCmp != 0)
                {
                    return lenCmp;
                }

                var surfaceCmp = string.CompareOrdinal(a.Candidate.Surface, b.Candidate.Surface);
                return surfaceCmp != 0 ? surfaceCmp : a.Start.CompareTo(b.Start);
            });
        }

        foreach (var hit in hits)
        {
            if (IsClaimed(claimed, hit.Start, hit.Length))
            {
                continue;
            }

            var value = text.AsSpan(hit.Start, hit.Length);
            var alreadyExact = MemoryExtensions.Equals(value, hit.Candidate.Replacement.AsSpan(), StringComparison.Ordinal);
            if (!IsWholeWordWithPossessiveCheck(text, hit.Start, hit.Length, hit.Candidate.Replacement, alreadyExact))
            {
                continue;
            }

            if (alreadyExact)
            {
                if (hit.Candidate.IsHardSwap && hit.Candidate.IsAlias)
                {
                    claimed.Add(new Span(hit.Start, hit.Length));
                    accepted.Add(new Proposal(hit.Start, hit.Length, hit.Candidate.Replacement, IsHardSwap: true, MutatesText: false));
                }

                continue;
            }

            claimed.Add(new Span(hit.Start, hit.Length));
            accepted.Add(new Proposal(hit.Start, hit.Length, hit.Candidate.Replacement, hit.Candidate.IsHardSwap));
        }
    }

    /// <summary>Finds runs of words close enough to a custom phrase to be that phrase.</summary>
    private static List<Proposal> PhraseProposals(
        string text,
        Match[] tokens,
        CompiledWordIndex index,
        List<Span> claimed,
        bool allowLearned,
        string? languageCode)
    {
        var longest = index.LongestPhraseWordCount;
        var proposals = new List<Proposal>();
        for (var wordIndex = 0; wordIndex < tokens.Length; wordIndex++)
        {
            // EXACT FIRST ACROSS EVERY RUN LENGTH, AND ONLY THEN NEAR MATCHES.
            var settled = false;
            for (var run = Math.Min(longest, tokens.Length - wordIndex); run >= 2 && !settled; run--)
            {
                if (!Reachable(text, index, claimed, tokens, wordIndex, run, out var rivals, out var exactMap, out var here) ||
                    exactMap is null)
                {
                    continue;
                }

                if (TryAcceptExactPhrase(text, here.Start, here.Length, here.Phrase, exactMap, allowLearned, out var fullExact))
                {
                    if (fullExact.HasValue)
                    {
                        proposals.Add(fullExact.Value);
                    }

                    claimed.Add(new Span(here.Start, here.Length));
                    wordIndex += run - 1;
                    settled = true;
                    continue;
                }

                if (TryExtractPossessivePhraseStem(here, out var stemLength, out var stemWords))
                {
                    var stemPhrase = string.Join(' ', stemWords);
                    if (TryAcceptExactPhrase(text, here.Start, stemLength, stemPhrase, exactMap, allowLearned, out var stemExact))
                    {
                        if (stemExact.HasValue)
                        {
                            proposals.Add(stemExact.Value);
                        }

                        claimed.Add(new Span(here.Start, stemLength));
                        wordIndex += run - 1;
                        settled = true;
                    }
                }
            }

            if (settled)
            {
                continue;
            }

            for (var run = Math.Min(longest, tokens.Length - wordIndex); run >= 2; run--)
            {
                if (!Reachable(text, index, claimed, tokens, wordIndex, run, out var rivals, out _, out var found) ||
                    rivals.Length == 0)
                {
                    continue;
                }

                if (TryExtractPossessivePhraseStem(found, out var stemLength, out var stemWords))
                {
                    if (TryMatchNearPhrase(text, found.Start, found.Length, found.Phrase, found.Words, rivals, allowLearned, allowSimilarity: false, languageCode, out var exactAlreadyRight))
                    {
                        if (exactAlreadyRight.HasValue)
                        {
                            proposals.Add(exactAlreadyRight.Value);
                        }

                        claimed.Add(new Span(found.Start, found.Length));
                        wordIndex += run - 1;
                        break;
                    }

                    var stemPhrase = string.Join(' ', stemWords);
                    if (TryMatchNearPhrase(text, found.Start, stemLength, stemPhrase, stemWords, rivals, allowLearned, allowSimilarity: true, languageCode, out var stemNearProposal))
                    {
                        if (stemNearProposal.HasValue)
                        {
                            proposals.Add(stemNearProposal.Value);
                        }

                        claimed.Add(new Span(found.Start, stemLength));
                        wordIndex += run - 1;
                        break;
                    }

                    continue;
                }

                if (TryMatchNearPhrase(text, found.Start, found.Length, found.Phrase, found.Words, rivals, allowLearned, allowSimilarity: true, languageCode, out var nearProposal))
                {
                    if (nearProposal.HasValue)
                    {
                        proposals.Add(nearProposal.Value);
                    }

                    claimed.Add(new Span(found.Start, found.Length));
                    wordIndex += run - 1;
                    break;
                }
            }
        }

        return proposals;
    }

    private static bool TryAcceptExactPhrase(
        string text,
        int start,
        int length,
        string phrase,
        Dictionary<string, Candidate> exactMap,
        bool allowLearned,
        out Proposal? proposal)
    {
        proposal = null;
        if (!exactMap.TryGetValue(phrase, out var written) ||
            (!allowLearned && written.IsLearned))
        {
            return false;
        }

        var mutates = !phrase.Equals(written.Replacement, StringComparison.Ordinal);
        if (!IsWholeWordWithPossessiveCheck(text, start, length, written.Replacement, !mutates))
        {
            return false;
        }

        if (mutates || (written.IsHardSwap && written.IsAlias))
        {
            proposal = new Proposal(start, length, written.Replacement, written.IsHardSwap, MutatesText: mutates);
        }

        return true;
    }

    private static bool TryMatchNearPhrase(
        string text,
        int start,
        int length,
        string phrase,
        string[] words,
        CompiledCandidate[] rivals,
        bool allowLearned,
        bool allowSimilarity,
        string? languageCode,
        out Proposal? proposal)
    {
        proposal = null;

        // SAYING IT RIGHT IS A FACT ABOUT WHAT WAS SAID, so it is settled before any
        // competition between rules and against EVERY rule.
        var alreadyRight = false;
        Candidate? alreadyRightCandidate = null;
        foreach (var candidate in rivals)
        {
            if (!allowLearned && candidate.IsLearned)
            {
                continue;
            }

            if (phrase.Equals(candidate.Replacement, StringComparison.Ordinal))
            {
                alreadyRight = true;
                alreadyRightCandidate = candidate.Source;
                break;
            }
        }

        if (alreadyRight)
        {
            var canonical = alreadyRightCandidate?.Replacement ?? phrase;
            if (!IsWholeWordWithPossessiveCheck(text, start, length, canonical, alreadyExact: true))
            {
                return false;
            }

            if (alreadyRightCandidate is { IsHardSwap: true, IsAlias: true })
            {
                proposal = new Proposal(start, length, alreadyRightCandidate.Replacement, IsHardSwap: true, MutatesText: false);
            }

            return true;
        }

        if (!allowSimilarity)
        {
            return false;
        }

        var everyday = false;
        for (var w = 0; w < words.Length; w++)
        {
            if (PhraseStopWords.Contains(words[w]))
            {
                everyday = true;
                break;
            }
        }

        var phraseLower = phrase.ToLowerInvariant();
        var phraseRunes = TextSimilarity.ToRuneArray(phraseLower);
        var phraseMask = ComputeRuneMask(phraseRunes);

        CompiledCandidate? best = null;
        var bestScore = double.NegativeInfinity;
        CompiledCandidate? secondBestDifferent = null;
        var secondScore = double.NegativeInfinity;

        foreach (var candidate in rivals)
        {
            if (!allowLearned && candidate.IsLearned)
            {
                continue;
            }

            if (BlocksPhraseFuzzyApostropheSuffix(words, candidate))
            {
                continue;
            }

            var threshold = PhraseThreshold(candidate.Strictness, everyday);
            var maxLength = Math.Max(phraseRunes.Length, candidate.SurfaceRunes.Length);
            var maxAllowedDistance = MaxDistanceForThreshold(threshold, maxLength);
            if (Math.Abs(phraseRunes.Length - candidate.SurfaceRunes.Length) > maxAllowedDistance ||
                MaskLowerBoundDistance(phraseMask, candidate.CharMask) > maxAllowedDistance)
            {
                continue;
            }

            var score = TextSimilarity.LevenshteinSimilarity(
                phraseRunes.AsSpan(),
                candidate.SurfaceRunes.AsSpan(),
                maxAllowedDistance);
            if (score < threshold)
            {
                continue;
            }

            UpdateTopTwo(
                candidate,
                score,
                ref best,
                ref bestScore,
                ref secondBestDifferent,
                ref secondScore);
        }

        if (best is null)
        {
            return false;
        }

        if (secondBestDifferent is not null && bestScore - secondScore < AmbiguityMargin)
        {
            return false;
        }

        if (StaysAsSaid(words, best.Source, languageCode))
        {
            return false;
        }

        // Inflected English phrases are not mishearings; checked after ambiguity.
        if (IsInflection(phraseLower, best.SurfaceLower))
        {
            return false;
        }

        if (!IsWholeWordWithPossessiveCheck(text, start, length, best.Replacement, alreadyExact: false))
        {
            return false;
        }

        proposal = new Proposal(start, length, best.Replacement, best.IsHardSwap);
        return true;
    }

    private static bool TryExtractPossessivePhraseStem(
        Run run,
        out int stemLength,
        out string[] stemWords)
    {
        if (!TryExtractPossessiveWordsStem(run.Words, out stemWords))
        {
            stemLength = 0;
            return false;
        }

        stemLength = run.Length - (run.Words[^1].Length - stemWords[^1].Length);
        return stemLength > 0;
    }

    private static bool TryExtractPossessiveWordsStem(
        string[] words,
        out string[] stemWords)
    {
        if (words.Length == 0 || EditAlignment.PossessiveStem(words[^1]) is not { } stemLast)
        {
            stemWords = [];
            return false;
        }

        stemWords = (string[])words.Clone();
        stemWords[^1] = stemLast;
        return true;
    }

    private static bool IsWholeWordWithPossessiveCheck(
        string text,
        int start,
        int length,
        string replacement,
        bool alreadyExact)
    {
        var allowPossessive = alreadyExact || EditAlignment.PossessiveStem(replacement) is null;
        return LearnedWordCandidates.IsWholeWord(text, start, length, allowPossessive) &&
            // An address inside a longer one is somebody else's. Ref: #748.
            (!text.AsSpan(start, length).Contains('@') || SavedEmailAddresses.StandsAlone(text, start, length));
    }

    private static readonly string[] InflectionEndings = ["ing", "ers", "er", "ed", "es", "s"];

    internal static bool IsInflection(string heardPhraseLower, string candidateSurfaceLower)
    {
        var heardTokens = heardPhraseLower.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var knownTokens = candidateSurfaceLower.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (heardTokens.Length != knownTokens.Length ||
            heardTokens.SequenceEqual(knownTokens, StringComparer.Ordinal))
        {
            return false;
        }

        var inflected = 0;
        for (var i = 0; i < heardTokens.Length; i++)
        {
            var heard = heardTokens[i];
            var known = knownTokens[i];
            if (string.Equals(heard, known, StringComparison.Ordinal))
            {
                continue;
            }

            var matchedEnding = false;
            foreach (var ending in InflectionEndings)
            {
                if (heard.Length == known.Length + ending.Length &&
                    heard.StartsWith(known, StringComparison.Ordinal) &&
                    heard.EndsWith(ending, StringComparison.Ordinal))
                {
                    matchedEnding = true;
                    break;
                }
            }

            if (!matchedEnding)
            {
                return false;
            }

            inflected++;
        }

        return inflected == 1;
    }

    /// <summary>Pass 0 (#3893): joins adjacent whitespace-separated tokens matching a non-pack no-space canonical.</summary>
    private static void CompoundNgramProposals(
        string text,
        Match[] tokens,
        CompiledWordIndex index,
        List<Span> claimed,
        List<Proposal> proposals,
        bool allowLearned,
        string? languageCode)
    {
        for (var wordIndex = 0; wordIndex < tokens.Length; wordIndex++)
        {
            var maxRun = Math.Min(4, tokens.Length - wordIndex);
            for (var run = maxRun; run >= 2; run--)
            {
                if (!TryBuildWhitespaceSpan(text, claimed, tokens, wordIndex, run, out var start, out var length, out var words))
                {
                    continue;
                }

                // Restrict 4-token Pass 0 joins to spelled-letter sequences (e.g., "Chat G P T" -> "ChatGPT")
                // so ordinary 4-word prose is never speculatively glued into a custom word.
                if (run == 4 && !HasSpelledInitials(words))
                {
                    continue;
                }

                var spanLength = length;
                var candidateWords = words;
                var usedStem = false;
                var concat = string.Concat(candidateWords);
                if (concat.Length < 3 || !index.NoSpaceCanonicals.TryGetValue(concat, out var entry))
                {
                    if (!TryExtractPossessiveWordsStem(words, out var stemWords))
                    {
                        continue;
                    }

                    spanLength = length - (words[^1].Length - stemWords[^1].Length);
                    if (spanLength <= 0)
                    {
                        continue;
                    }

                    usedStem = true;
                    candidateWords = stemWords;
                    concat = string.Concat(candidateWords);
                    if (concat.Length < 3 || !index.NoSpaceCanonicals.TryGetValue(concat, out entry))
                    {
                        continue;
                    }
                }

                if (!allowLearned && entry.IsLearned)
                {
                    continue;
                }

                var canonical = entry.Canonical;
                // An imported name is never made out of words the language already knows ("has an"). Ref: #843.
                if (entry.IsContact && OrdinaryWords.AllListed(candidateWords, languageCode, wait: false))
                {
                    continue;
                }

                if (JoinsThroughStopword(candidateWords, canonical))
                {
                    continue;
                }

                // Dec 6 longest-match precedence: yield to a strictly longer exact Hard swap starting here
                // (or an eligible same-start explicit Hard swap on the full input when matched via stem).
                if (entry.IsHardSwap &&
                    TryFindConflictingHardSwapPhraseRun(text, tokens, wordIndex, usedStem ? run : run + 1, index, out var longerRun))
                {
                    wordIndex += longerRun - 1;
                    break;
                }

                var alreadyExact = MemoryExtensions.Equals(text.AsSpan(start, spanLength), canonical.AsSpan(), StringComparison.Ordinal);
                if (!IsWholeWordWithPossessiveCheck(text, start, spanLength, canonical, alreadyExact))
                {
                    continue;
                }

                if (alreadyExact)
                {
                    break;
                }

                proposals.Add(new Proposal(start, spanLength, canonical, entry.IsHardSwap, MutatesText: true));
                claimed.Add(new Span(start, spanLength));
                wordIndex += run - 1;
                break;
            }
        }
    }

    private static bool TryFindConflictingHardSwapPhraseRun(
        string text,
        Match[] tokens,
        int wordIndex,
        int minRun,
        CompiledWordIndex index,
        out int matchedRun)
    {
        matchedRun = 0;
        if (!index.HasPhrases || index.LongestPhraseWordCount < minRun)
        {
            return false;
        }

        var maxRun = Math.Min(index.LongestPhraseWordCount, tokens.Length - wordIndex);
        for (var longerRun = maxRun; longerRun >= minRun; longerRun--)
        {
            if (!index.PhrasesByLength.TryGetValue(longerRun, out var bucket))
            {
                continue;
            }

            if (TryBuildWhitespaceSpan(text, claimed: [], tokens, wordIndex, longerRun, out _, out _, out var words) &&
                bucket.ExactBySurface.TryGetValue(string.Join(' ', words), out var candidate) &&
                candidate.IsHardSwap)
            {
                matchedRun = longerRun;
                return true;
            }
        }

        return false;
    }

    private static bool HasSpelledInitials(string[] words)
    {
        var singleCharCount = 0;
        for (var i = 0; i < words.Length; i++)
        {
            if (words[i].Length == 1)
            {
                singleCharCount++;
            }
        }

        return singleCharCount >= 2;
    }

    /// <summary>#3893: true when a multi-token run contains an unspelled stopword.</summary>
    internal static bool WordsContainStopword(IReadOnlyList<string> words)
    {
        if (words.Count <= 1)
        {
            return false;
        }

        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            if (!PhraseStopWords.Contains(word))
            {
                continue;
            }

            if (word.Length == 1)
            {
                var spelledNeighbour =
                    (i > 0 && words[i - 1].Length == 1) ||
                    (i + 1 < words.Count && words[i + 1].Length == 1);
                if (spelledNeighbour)
                {
                    continue;
                }
            }

            return true;
        }

        return false;
    }

    /// <summary>#3893: Pass 0 refusal when joining across a stopword unless the tokens already say the canonical's words.</summary>
    internal static bool JoinsThroughStopword(IReadOnlyList<string> words, string canonical)
    {
        if (!WordsContainStopword(words))
        {
            return false;
        }

        var canonicalWords = CollapseSpaces(canonical).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (canonicalWords.Length != words.Count)
        {
            return true;
        }

        for (var i = 0; i < words.Count; i++)
        {
            if (!string.Equals(words[i], canonicalWords[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Reachable(
        string text,
        CompiledWordIndex index,
        List<Span> claimed,
        Match[] tokens,
        int wordIndex,
        int run,
        out CompiledCandidate[] rivals,
        out Dictionary<string, Candidate>? exactMap,
        out Run found)
    {
        rivals = [];
        exactMap = null;
        found = default;
        if (!index.PhrasesByLength.TryGetValue(run, out var bucket) ||
            !TryBuildWhitespaceSpan(text, claimed, tokens, wordIndex, run, out var start, out var length, out var words))
        {
            return false;
        }

        rivals = bucket.Candidates;
        exactMap = bucket.ExactBySurface;
        found = new Run(start, length, string.Join(' ', words), words);
        return true;
    }

    private static bool TryBuildWhitespaceSpan(
        string text,
        List<Span> claimed,
        Match[] tokens,
        int wordIndex,
        int run,
        out int start,
        out int length,
        out string[] words)
    {
        var slice = tokens.AsSpan(wordIndex, run);
        start = slice[0].Index;
        length = slice[run - 1].Index + slice[run - 1].Length - start;
        if (IsClaimed(claimed, start, length))
        {
            words = [];
            return false;
        }

        // Never join words across punctuation or line breaks (#3893): "open. AI" must not become "OpenAI".
        for (var w = 0; w < run - 1; w++)
        {
            var gapStart = slice[w].Index + slice[w].Length;
            var gapEnd = slice[w + 1].Index;
            for (var pos = gapStart; pos < gapEnd; pos++)
            {
                var ch = text[pos];
                if (ch != ' ' && ch != '\t')
                {
                    words = [];
                    return false;
                }
            }
        }

        words = new string[run];
        for (var word = 0; word < run; word++)
        {
            var tokenValue = slice[word].Value;
            if (ReservedTriggerWords.Contains(tokenValue))
            {
                words = [];
                return false;
            }

            words[word] = tokenValue;
        }

        return true;
    }

    private readonly record struct Run(int Start, int Length, string Phrase, string[] Words);

    /// <summary>Finds single words close enough to a custom word (then lower-authority pack words) to be that word.</summary>
    private static void FuzzyProposals(
        string text,
        Match[] tokens,
        CompiledWordIndex index,
        List<Span> claimed,
        List<Proposal> proposals,
        bool allowLearned,
        string? languageCode)
    {
        var nonPackPoolPenalty = LargeVocabularyPenalty(index.FuzzyPoolSize);
        var lowestPossibleNonPackThreshold = LooseSimilarityThreshold - 0.04 + nonPackPoolPenalty;
        var packAliasPoolPenalty = LargeVocabularyPenalty(index.PackAliasFuzzyPoolSize);
        var lowestPossiblePackAliasThreshold = SimilarityThreshold - 0.04 + packAliasPoolPenalty + PackFuzzyThresholdBump;
        var packCanonicalPoolPenalty = LargeVocabularyPenalty(index.PackCanonicalFuzzyPoolSize);
        var lowestPossiblePackCanonicalThreshold = SimilarityThreshold - 0.04 + packCanonicalPoolPenalty + PackFuzzyThresholdBump;

        foreach (var match in tokens)
        {
            var tokenLength = TryTrimPairedClosingSingleQuote(text, match.Index, match.Length, out var trimmedLength)
                ? trimmedLength
                : match.Length;
            if (IsClaimed(claimed, match.Index, tokenLength))
            {
                continue;
            }

            var token = tokenLength == match.Length
                ? match.Value
                : text.Substring(match.Index, tokenLength);

            if (EditAlignment.PossessiveStem(token) is { } stem)
            {
                var stemLength = stem.Length;
                if (stemLength > 0 &&
                    TryMatchFuzzyToken(
                        text,
                        match.Index,
                        stemLength,
                        stem,
                        index,
                        nonPackPoolPenalty,
                        lowestPossibleNonPackThreshold,
                        packAliasPoolPenalty,
                        lowestPossiblePackAliasThreshold,
                        packCanonicalPoolPenalty,
                        lowestPossiblePackCanonicalThreshold,
                        allowLearned,
                        languageCode,
                        out var stemProposal))
                {
                    claimed.Add(new Span(match.Index, stemLength));
                    proposals.Add(KeepPlural(stem, stemProposal));
                }

                continue;
            }

            if (TryMatchFuzzyToken(
                text,
                match.Index,
                tokenLength,
                token,
                index,
                nonPackPoolPenalty,
                lowestPossibleNonPackThreshold,
                packAliasPoolPenalty,
                lowestPossiblePackAliasThreshold,
                packCanonicalPoolPenalty,
                lowestPossiblePackCanonicalThreshold,
                allowLearned,
                languageCode,
                out var proposal))
            {
                claimed.Add(new Span(match.Index, tokenLength));
                proposals.Add(KeepPlural(token, proposal));
            }
        }
    }

    private static bool TryMatchFuzzyToken(
        string text,
        int start,
        int length,
        string token,
        CompiledWordIndex index,
        double nonPackPoolPenalty,
        double lowestPossibleNonPackThreshold,
        double packAliasPoolPenalty,
        double lowestPossiblePackAliasThreshold,
        double packCanonicalPoolPenalty,
        double lowestPossiblePackCanonicalThreshold,
        bool allowLearned,
        string? languageCode,
        out Proposal proposal)
    {
        proposal = default;
        if (token.Length < 5 ||
            ReservedTriggerWords.Contains(token) ||
            FuzzyStopWords.Contains(token) ||
            !LearnedWordCandidates.IsWholeWord(text, start, length, allowPossessive: true))
        {
            return false;
        }

        var tokenLower = token.ToLowerInvariant();
        var tokenRunes = TextSimilarity.ToRuneArray(tokenLower);
        var tokenLen = tokenRunes.Length;
        if (tokenLen < 5)
        {
            return false;
        }

        var tokenMask = ComputeRuneMask(tokenRunes);

        // Tier 1: user/non-pack fuzzy matching always runs first with its own unpenalized pool size.
        if (index.FuzzyPoolSize > 0 &&
            TryMatchFuzzyTier(
                token,
                tokenRunes,
                tokenLen,
                tokenMask,
                index.FuzzyByRuneLength,
                index.MinFuzzyRuneLength,
                index.MaxFuzzyRuneLength,
                nonPackPoolPenalty,
                lowestPossibleNonPackThreshold,
                thresholdBump: 0.0,
                suppressCaseOnly: false,
                allowLearned: allowLearned,
                out var userMatch) &&
            IsWholeWordWithPossessiveCheck(text, start, length, userMatch.Replacement, alreadyExact: false) &&
            !StaysAsSaid([token], userMatch.Source, languageCode))
        {
            proposal = new Proposal(start, length, userMatch.Replacement, userMatch.IsHardSwap);
            return true;
        }

        // Tier 2 (macOS #992): lower-authority pack fuzzy runs only after user fuzzy misses,
        // never rewrites a token already recognized by the user vocabulary, requires surface length >= 7,
        // adds +0.05 threshold bump, and suppresses case-only changes.
        if (!index.HasPackFuzzyCandidates || index.NonPackExactKeys.Contains(tokenLower))
        {
            return false;
        }

        if (index.PackAliasFuzzyPoolSize > 0 &&
            TryMatchFuzzyTier(
                token,
                tokenRunes,
                tokenLen,
                tokenMask,
                index.PackAliasFuzzyByRuneLength,
                index.MinPackAliasFuzzyRuneLength,
                index.MaxPackAliasFuzzyRuneLength,
                packAliasPoolPenalty,
                lowestPossiblePackAliasThreshold,
                thresholdBump: PackFuzzyThresholdBump,
                suppressCaseOnly: true,
                allowLearned: allowLearned,
                out var packAliasMatch) &&
            IsWholeWordWithPossessiveCheck(text, start, length, packAliasMatch.Replacement, alreadyExact: false) &&
            !StaysAsSaid([token], packAliasMatch.Source, languageCode))
        {
            proposal = new Proposal(start, length, packAliasMatch.Replacement);
            return true;
        }

        if (index.PackCanonicalFuzzyPoolSize > 0 &&
            TryMatchFuzzyTier(
                token,
                tokenRunes,
                tokenLen,
                tokenMask,
                index.PackCanonicalFuzzyByRuneLength,
                index.MinPackCanonicalFuzzyRuneLength,
                index.MaxPackCanonicalFuzzyRuneLength,
                packCanonicalPoolPenalty,
                lowestPossiblePackCanonicalThreshold,
                thresholdBump: PackFuzzyThresholdBump,
                suppressCaseOnly: true,
                allowLearned: allowLearned,
                out var packCanonicalMatch) &&
            IsWholeWordWithPossessiveCheck(text, start, length, packCanonicalMatch.Replacement, alreadyExact: false) &&
            !StaysAsSaid([token], packCanonicalMatch.Source, languageCode))
        {
            proposal = new Proposal(start, length, packCanonicalMatch.Replacement);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Words the person said are not rewritten on a guess: ordinary words never, and a listed name ("Stephen",
    /// "Marcos") only by a word the person saved themselves. Exact aliases and joins are not guesses. Ref: #655.
    /// </summary>
    private static bool StaysAsSaid(IReadOnlyCollection<string> words, Candidate source, string? languageCode) =>
        source.IsUsersOwn
            ? OrdinaryWords.AllOrdinary(words, languageCode, wait: false)
            : OrdinaryWords.AllListed(words, languageCode, wait: false);

    /// <summary>A plural of the word is not a mishearing of it: "two MacBooks" keeps its ending.</summary>
    private static Proposal KeepPlural(string token, Proposal proposal)
    {
        var word = proposal.Replacement;
        if (!token.StartsWith(word, StringComparison.OrdinalIgnoreCase) ||
            token[word.Length..].ToLowerInvariant() is not ("s" or "es"))
        {
            return proposal;
        }

        var plural = word + token[word.Length..];
        return proposal with { Replacement = plural, MutatesText = !string.Equals(plural, token, StringComparison.Ordinal) };
    }

    private static bool TryMatchFuzzyTier(
        string token,
        Rune[] tokenRunes,
        int tokenLen,
        ulong tokenMask,
        Dictionary<int, CompiledCandidate[]> byRuneLength,
        int minRuneLength,
        int maxRuneLength,
        double poolPenalty,
        double lowestPossibleThreshold,
        double thresholdBump,
        bool suppressCaseOnly,
        bool allowLearned,
        out CompiledCandidate matched)
    {
        matched = null!;
        var maxDeltaForToken = Math.Max(0, (int)Math.Floor((1.0 - lowestPossibleThreshold) * Math.Max(tokenLen, maxRuneLength) + 1e-9));
        var minCandidateLen = Math.Max(minRuneLength, tokenLen - maxDeltaForToken);
        var maxCandidateLen = Math.Min(maxRuneLength, tokenLen + maxDeltaForToken);

        CompiledCandidate? best = null;
        var bestScore = double.NegativeInfinity;
        CompiledCandidate? secondBestDifferent = null;
        var secondScore = double.NegativeInfinity;

        for (var candidateLen = minCandidateLen; candidateLen <= maxCandidateLen; candidateLen++)
        {
            if (!byRuneLength.TryGetValue(candidateLen, out var bucket))
            {
                continue;
            }

            var maxLen = Math.Max(tokenLen, candidateLen);
            foreach (var candidate in bucket)
            {
                if (!allowLearned && candidate.IsLearned)
                {
                    continue;
                }

                if (BlocksFuzzyApostropheSuffix(token, candidate))
                {
                    continue;
                }

                if (string.Equals(candidate.Replacement, token, StringComparison.Ordinal))
                {
                    continue;
                }

                var threshold = candidate.BaseThreshold - candidate.LengthAdjustment + poolPenalty + thresholdBump +
                    (candidate.Source.IsContact ? ContactFuzzyThresholdBump : 0);
                var maxAllowedDistance = MaxDistanceForThreshold(threshold, maxLen);
                if (Math.Abs(tokenLen - candidateLen) > maxAllowedDistance ||
                    MaskLowerBoundDistance(tokenMask, candidate.CharMask) > maxAllowedDistance)
                {
                    continue;
                }

                var score = TextSimilarity.LevenshteinSimilarity(
                    tokenRunes.AsSpan(),
                    candidate.SurfaceRunes.AsSpan(),
                    maxAllowedDistance);
                if (score < threshold)
                {
                    continue;
                }

                UpdateTopTwo(
                    candidate,
                    score,
                    ref best,
                    ref bestScore,
                    ref secondBestDifferent,
                    ref secondScore);
            }
        }

        if (best is null)
        {
            return false;
        }

        // TWO SURFACES THAT WRITE THE SAME WORD ARE NOT RIVALS.
        if (secondBestDifferent is not null && bestScore - secondScore < AmbiguityMargin)
        {
            return false;
        }

        if (suppressCaseOnly && string.Equals(token, best.Replacement, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        matched = best;
        return true;
    }

    private static bool TryTrimPairedClosingSingleQuote(string text, int start, int length, out int trimmedLength)
    {
        if (length >= 2)
        {
            var close = text[start + length - 1];
            var open = close switch
            {
                '\'' => '\'',
                '\u2019' => '\u2018',
                _ => '\0',
            };
            if (open != '\0' && start > 0 && text[start - 1] == open)
            {
                trimmedLength = length - 1;
                return true;
            }
        }

        trimmedLength = length;
        return false;
    }

    private static bool TryExtractNonPossessiveApostropheSuffix(ReadOnlySpan<char> token, out ReadOnlySpan<char> suffix)
    {
        var quoteIndex = token.LastIndexOfAny('\'', '\u2019');
        if (quoteIndex >= 1)
        {
            var tail = token[(quoteIndex + 1)..];
            if (IsNonPossessiveApostropheSuffix(quoteIndex, tail))
            {
                suffix = tail;
                return true;
            }
        }

        suffix = default;
        return false;
    }

    private static bool IsNonPossessiveApostropheSuffix(int quoteIndex, ReadOnlySpan<char> suffix)
    {
        if (suffix.Length > 2 || (suffix.Length == 1 && (suffix[0] == 's' || suffix[0] == 'S')))
        {
            return false;
        }

        foreach (var ch in suffix)
        {
            if (!char.IsLetter(ch))
            {
                return false;
            }
        }

        if (quoteIndex == 1)
        {
            return suffix.Equals("d", StringComparison.OrdinalIgnoreCase) ||
                   suffix.Equals("t", StringComparison.OrdinalIgnoreCase) ||
                   suffix.Equals("m", StringComparison.OrdinalIgnoreCase) ||
                   suffix.Equals("n", StringComparison.OrdinalIgnoreCase) ||
                   suffix.Equals("re", StringComparison.OrdinalIgnoreCase) ||
                   suffix.Equals("ve", StringComparison.OrdinalIgnoreCase) ||
                   suffix.Equals("ll", StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    private static bool BlocksFuzzyApostropheSuffix(ReadOnlySpan<char> token, CompiledCandidate candidate)
    {
        if (!TryExtractNonPossessiveApostropheSuffix(token, out var suffix))
        {
            return false;
        }

        return !EndsWithApostropheSuffix(candidate.SurfaceLower.AsSpan(), suffix) &&
               !EndsWithApostropheSuffix(candidate.Replacement.AsSpan(), suffix);
    }

    private static bool BlocksPhraseFuzzyApostropheSuffix(string[] words, CompiledCandidate candidate)
    {
        for (var i = 0; i < words.Length; i++)
        {
            if (!TryExtractNonPossessiveApostropheSuffix(words[i].AsSpan(), out var suffix))
            {
                continue;
            }

            if (!MatchesPhraseTokenApostropheSuffix(candidate.SurfaceLower.AsSpan(), i, words.Length, suffix) &&
                !MatchesPhraseTokenApostropheSuffix(candidate.Replacement.AsSpan(), i, words.Length, suffix))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesPhraseTokenApostropheSuffix(
        ReadOnlySpan<char> phrase,
        int wordIndex,
        int expectedWordCount,
        ReadOnlySpan<char> suffix)
    {
        var anyMatches = false;
        var alignedMatch = false;
        var pos = 0;
        var count = 0;
        while (pos < phrase.Length)
        {
            while (pos < phrase.Length && char.IsWhiteSpace(phrase[pos]))
            {
                pos++;
            }

            if (pos >= phrase.Length)
            {
                break;
            }

            var start = pos;
            while (pos < phrase.Length && !char.IsWhiteSpace(phrase[pos]))
            {
                pos++;
            }

            if (EndsWithApostropheSuffix(phrase[start..pos], suffix))
            {
                anyMatches = true;
                if (count == wordIndex)
                {
                    alignedMatch = true;
                }
            }

            count++;
        }

        return count == expectedWordCount ? alignedMatch : anyMatches;
    }

    private static bool EndsWithApostropheSuffix(ReadOnlySpan<char> value, ReadOnlySpan<char> suffix)
    {
        var quoteOffset = value.Length - suffix.Length - 1;
        return quoteOffset >= 0 &&
               (value[quoteOffset] == '\'' || value[quoteOffset] == '\u2019') &&
               value[(quoteOffset + 1)..].Equals(suffix, StringComparison.OrdinalIgnoreCase);
    }

    private static void UpdateTopTwo(
        CompiledCandidate candidate,
        double score,
        ref CompiledCandidate? best,
        ref double bestScore,
        ref CompiledCandidate? secondBestDifferent,
        ref double secondScore)
    {
        if (score > bestScore)
        {
            if (best is not null &&
                !string.Equals(best.Replacement, candidate.Replacement, StringComparison.OrdinalIgnoreCase))
            {
                secondBestDifferent = best;
                secondScore = bestScore;
            }

            best = candidate;
            bestScore = score;
        }
        else if (best is not null &&
                 !string.Equals(candidate.Replacement, best.Replacement, StringComparison.OrdinalIgnoreCase) &&
                 score > secondScore)
        {
            secondBestDifferent = candidate;
            secondScore = score;
        }
    }

    private static int MaxDistanceForThreshold(double threshold, int maxLength)
    {
        if (threshold >= 1.0)
        {
            return 0;
        }

        if (threshold <= 0.0)
        {
            return maxLength;
        }

        return Math.Max(0, (int)Math.Floor(((1.0 - threshold) * maxLength) + 1e-9));
    }

    private static ulong ComputeRuneMask(ReadOnlySpan<Rune> runes)
    {
        ulong mask = 0;
        foreach (var rune in runes)
        {
            var val = rune.Value;
            int bit;
            if (val is >= 'a' and <= 'z')
            {
                bit = val - 'a';
            }
            else if (val is >= '0' and <= '9')
            {
                bit = 26 + (val - '0');
            }
            else
            {
                bit = 36 + ((int)((uint)val * 2654435761u) % 28);
                if (bit < 36)
                {
                    bit = 36;
                }
            }

            mask |= 1UL << bit;
        }

        return mask;
    }

    private static int MaskLowerBoundDistance(ulong leftMask, ulong rightMask)
    {
        var onlyLeft = BitOperations.PopCount(leftMask & ~rightMask);
        var onlyRight = BitOperations.PopCount(rightMask & ~leftMask);
        return Math.Max(onlyLeft, onlyRight);
    }

    /// <summary>The bar a heard phrase must clear for a custom phrase at the given strictness.</summary>
    public static double PhraseThreshold(MatchStrictness strictness, bool hasEverydayWord) =>
        strictness switch
        {
            MatchStrictness.Loose => LooseSimilarityThreshold,
            MatchStrictness.Strict => StrictSimilarityThreshold,
            _ => MultiWordSimilarityThreshold + (hasEverydayWord ? StopWordPenalty : 0),
        };

    /// <summary>The bar a heard word must clear for a custom word at the given strictness.</summary>
    public static double BaseThreshold(MatchStrictness strictness) => strictness switch
    {
        MatchStrictness.Loose => LooseSimilarityThreshold,
        MatchStrictness.Strict => StrictSimilarityThreshold,
        _ => SimilarityThreshold,
    };

    public static double LargeVocabularyPenalty(int poolSize) =>
        Math.Min(0.06, Math.Max(0, ((poolSize - 100) / 500) * 0.02));

    public static double LengthAwareAdjustment(int candidateLength) =>
        Math.Min(0.04, Math.Max(0, candidateLength - 8) * 0.005);

    private static HashSet<string>? CollectReservedLearnedSurfaces(IReadOnlyList<CustomWordEntry> entries)
    {
        HashSet<string>? reserved = null;
        foreach (var entry in entries)
        {
            if (entry is null || !IsUsable(entry) || !entry.HasCheckerAliases)
            {
                continue;
            }

            foreach (var alias in entry.EffectiveLearnedAliases())
            {
                var surface = CollapseSpaces(alias);
                if (!string.IsNullOrEmpty(surface) && !ContainsReservedTrigger(surface))
                {
                    reserved ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    reserved.Add(surface);
                }
            }
        }

        return reserved;
    }

    private static void RegisterEntries(
        IReadOnlyList<CustomWordEntry> entries,
        Dictionary<string, Candidate> owners,
        bool overwriteExistingAliases,
        bool excludeLearnedAliases = false,
        HashSet<string>? skipSurfaces = null,
        bool includeCanonicalSelfEntries = true,
        bool isPack = false)
    {
        foreach (var entry in entries)
        {
            if (entry is null || !IsUsable(entry) || (excludeLearnedAliases && entry.IsPureAutoLearned))
            {
                continue;
            }

            var effectiveLearned = entry.EffectiveLearnedAliases();
            HashSet<string>? learnedAliases = effectiveLearned.Count > 0
                ? effectiveLearned.ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null;
            foreach (var alias in entry.Aliases)
            {
                var isLearnedAlias = entry.HasCheckerAliases &&
                    (learnedAliases is not null ? learnedAliases.Contains(alias) : entry.IsPureAutoLearned);
                if (isLearnedAlias &&
                    (excludeLearnedAliases || SavedEmailAddresses.IsNeverSwappedPlainly(alias, entry.Replacement)))
                {
                    continue;
                }

                var surface = CollapseSpaces(alias);
                if (skipSurfaces is not null && skipSurfaces.Contains(surface))
                {
                    continue;
                }

                if (ContainsReservedTrigger(surface))
                {
                    continue;
                }

                var isHardSwap = !isPack && !isLearnedAlias;
                if (owners.TryGetValue(surface, out var existing))
                {
                    if (!overwriteExistingAliases)
                    {
                        continue;
                    }

                    // A learned alias never hijacks an existing user Hard swap.
                    if (existing.IsHardSwap && isLearnedAlias)
                    {
                        continue;
                    }
                }

                owners[surface] = new Candidate(surface, entry.Replacement, entry.Strictness, isHardSwap, isLearnedAlias, IsAlias: true, IsUsersOwn(entry, isPack), IsContact(entry, isPack));
            }
        }

        if (!includeCanonicalSelfEntries)
        {
            return;
        }

        foreach (var entry in entries)
        {
            if (entry is null || !IsUsable(entry) || (excludeLearnedAliases && entry.IsPureAutoLearned))
            {
                continue;
            }

            var surface = CollapseSpaces(entry.Replacement);
            if (skipSurfaces is not null && skipSurfaces.Contains(surface))
            {
                continue;
            }

            var isLearnedSelf = entry.IsPureAutoLearned;
            var isHardSwap = !isPack && !isLearnedSelf;
            if ((WordCount(surface) == 1 || entry.Aliases.Count == 0) &&
                !ContainsReservedTrigger(surface) &&
                !owners.ContainsKey(surface))
            {
                owners[surface] = new Candidate(surface, entry.Replacement, entry.Strictness, isHardSwap, isLearnedSelf, IsAlias: false, IsUsersOwn(entry, isPack), IsContact(entry, isPack));
            }
        }
    }

    private static bool IsUsersOwn(CustomWordEntry entry, bool isPack) =>
        !isPack && !BuiltinWords.IsBuiltinEntryId(entry.Id) && !ContactWords.IsContactEntryId(entry.Id);

    private static bool IsContact(CustomWordEntry entry, bool isPack) =>
        !isPack && ContactWords.IsContactEntryId(entry.Id);

    private static bool IsUsable(CustomWordEntry entry) =>
        entry is not null &&
        !string.IsNullOrWhiteSpace(entry.SpokenForm) &&
        !string.IsNullOrWhiteSpace(entry.Replacement);

    private static bool IsWordChar(char c) =>
        char.IsLetter(c) || char.IsNumber(c);

    private static bool IsAllWordChars(string surface)
    {
        if (surface.Length == 0)
        {
            return false;
        }

        foreach (var c in surface)
        {
            if (!IsWordChar(c))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsReservedTrigger(string surface) =>
        surface.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(ReservedTriggerWords.Contains);

    private static int WordCount(string value) =>
        value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

    internal static string CollapseSpaces(string value) =>
        WhitespaceRegex().Replace(value.Trim(), " ");

    private static bool IsClaimed(List<Span> claimed, int start, int length) =>
        claimed.Any(span => start < span.Start + span.Length && span.Start < start + length);

    private readonly record struct NoSpaceEntry(string Canonical, bool IsHardSwap, bool IsLearned, bool IsContact);

    private sealed class CompiledWordIndex
    {
        public Dictionary<string, NoSpaceEntry> NoSpaceCanonicals { get; }

        public Dictionary<string, Candidate> ExactAlnumSingleWords { get; }

        public AhoCorasickMatcher? ExactComplexMatcher { get; }

        public Dictionary<int, PhraseBucket> PhrasesByLength { get; }

        public int LongestPhraseWordCount { get; }

        public Dictionary<int, CompiledCandidate[]> FuzzyByRuneLength { get; }

        public int FuzzyPoolSize { get; }

        public int MinFuzzyRuneLength { get; }

        public int MaxFuzzyRuneLength { get; }

        public HashSet<string> NonPackExactKeys { get; }

        public Dictionary<int, CompiledCandidate[]> PackAliasFuzzyByRuneLength { get; }

        public int PackAliasFuzzyPoolSize { get; }

        public int MinPackAliasFuzzyRuneLength { get; }

        public int MaxPackAliasFuzzyRuneLength { get; }

        public Dictionary<int, CompiledCandidate[]> PackCanonicalFuzzyByRuneLength { get; }

        public int PackCanonicalFuzzyPoolSize { get; }

        public int MinPackCanonicalFuzzyRuneLength { get; }

        public int MaxPackCanonicalFuzzyRuneLength { get; }

        public bool HasLearnedCandidates { get; }

        public bool HasNoSpaceCanonicals => NoSpaceCanonicals.Count > 0;

        public bool HasPhrases => PhrasesByLength.Count > 0;

        public bool HasSingleWords => ExactAlnumSingleWords.Count > 0 || ExactComplexMatcher is not null;

        public bool HasPackFuzzyCandidates => PackAliasFuzzyPoolSize > 0 || PackCanonicalFuzzyPoolSize > 0;

        public bool HasFuzzyCandidates => FuzzyPoolSize > 0 || HasPackFuzzyCandidates;

        public bool IsEmpty =>
            !HasNoSpaceCanonicals && !HasPhrases && !HasSingleWords && !HasFuzzyCandidates && ImportedNames is null;

        /// <summary>The imported contact names, matched apart from every other word. Null when there are none.</summary>
        public CompiledWordIndex? ImportedNames { get; private set; }

        /// <summary>Every spelling the other words know. Filled only when there are imported names.</summary>
        public HashSet<string> KnownSurfaces { get; } = new(StringComparer.OrdinalIgnoreCase);

        public int KnownSurfaceWordCount { get; private set; }

        private CompiledWordIndex(
            Dictionary<string, NoSpaceEntry> noSpaceCanonicals,
            Dictionary<string, Candidate> exactAlnumSingleWords,
            AhoCorasickMatcher? exactComplexMatcher,
            Dictionary<int, PhraseBucket> phrasesByLength,
            int longestPhraseWordCount,
            Dictionary<int, CompiledCandidate[]> fuzzyByRuneLength,
            int fuzzyPoolSize,
            int minFuzzyRuneLength,
            int maxFuzzyRuneLength,
            HashSet<string> nonPackExactKeys,
            Dictionary<int, CompiledCandidate[]> packAliasFuzzyByRuneLength,
            int packAliasFuzzyPoolSize,
            int minPackAliasFuzzyRuneLength,
            int maxPackAliasFuzzyRuneLength,
            Dictionary<int, CompiledCandidate[]> packCanonicalFuzzyByRuneLength,
            int packCanonicalFuzzyPoolSize,
            int minPackCanonicalFuzzyRuneLength,
            int maxPackCanonicalFuzzyRuneLength,
            bool hasLearnedCandidates)
        {
            NoSpaceCanonicals = noSpaceCanonicals;
            ExactAlnumSingleWords = exactAlnumSingleWords;
            ExactComplexMatcher = exactComplexMatcher;
            PhrasesByLength = phrasesByLength;
            LongestPhraseWordCount = longestPhraseWordCount;
            FuzzyByRuneLength = fuzzyByRuneLength;
            FuzzyPoolSize = fuzzyPoolSize;
            MinFuzzyRuneLength = minFuzzyRuneLength;
            MaxFuzzyRuneLength = maxFuzzyRuneLength;
            NonPackExactKeys = nonPackExactKeys;
            PackAliasFuzzyByRuneLength = packAliasFuzzyByRuneLength;
            PackAliasFuzzyPoolSize = packAliasFuzzyPoolSize;
            MinPackAliasFuzzyRuneLength = minPackAliasFuzzyRuneLength;
            MaxPackAliasFuzzyRuneLength = maxPackAliasFuzzyRuneLength;
            PackCanonicalFuzzyByRuneLength = packCanonicalFuzzyByRuneLength;
            PackCanonicalFuzzyPoolSize = packCanonicalFuzzyPoolSize;
            MinPackCanonicalFuzzyRuneLength = minPackCanonicalFuzzyRuneLength;
            MaxPackCanonicalFuzzyRuneLength = maxPackCanonicalFuzzyRuneLength;
            HasLearnedCandidates = hasLearnedCandidates;
        }

        public static CompiledWordIndex Build(
            IReadOnlyList<CustomWordEntry> customWords,
            IReadOnlyList<CustomWordEntry>? packWords,
            bool excludeLearnedAliases,
            bool reserveExcludedLearnedAliases)
        {
            var names = customWords.Where(word => word is not null && ContactWords.IsContactEntryId(word.Id)).ToArray();
            if (names.Length == 0)
            {
                return BuildOne(customWords, packWords, excludeLearnedAliases, reserveExcludedLearnedAliases);
            }

            var others = customWords.Where(word => word is not null && !ContactWords.IsContactEntryId(word.Id)).ToArray();
            var index = BuildOne(others, packWords, excludeLearnedAliases, reserveExcludedLearnedAliases);
            index.ImportedNames = BuildOne(names, null, excludeLearnedAliases, reserveExcludedLearnedAliases);
            foreach (var entry in others.Concat(packWords ?? []))
            {
                if (entry is null || !IsUsable(entry))
                {
                    continue;
                }

                foreach (var surface in entry.Aliases.Append(entry.Replacement).Select(CollapseSpaces))
                {
                    index.KnownSurfaces.Add(surface);
                    index.KnownSurfaceWordCount = Math.Max(index.KnownSurfaceWordCount, WordCount(surface));
                }
            }

            return index;
        }

        private static CompiledWordIndex BuildOne(
            IReadOnlyList<CustomWordEntry> customWords,
            IReadOnlyList<CustomWordEntry>? packWords,
            bool excludeLearnedAliases,
            bool reserveExcludedLearnedAliases)
        {
            var nonPackOwners = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
            RegisterEntries(
                customWords,
                nonPackOwners,
                overwriteExistingAliases: true,
                excludeLearnedAliases: excludeLearnedAliases,
                includeCanonicalSelfEntries: true,
                isPack: false);

            // Every recognized non-pack exact key (aliases + canonicals, including multi-word canonicals)
            // so lower-authority pack entries never hijack or rewrite user-owned words (#992).
            var nonPackExactKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var nonPackClaimedSurfaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in nonPackOwners.Keys)
            {
                nonPackClaimedSurfaces.Add(key);
                if (WordCount(key) == 1)
                {
                    nonPackExactKeys.Add(key.ToLowerInvariant());
                }
            }

            foreach (var entry in customWords)
            {
                if (entry is null || !IsUsable(entry) || (excludeLearnedAliases && entry.IsPureAutoLearned))
                {
                    continue;
                }

                var canonicalSurface = CollapseSpaces(entry.Replacement);
                if (canonicalSurface.Length > 0)
                {
                    nonPackClaimedSurfaces.Add(canonicalSurface);
                    if (WordCount(canonicalSurface) == 1)
                    {
                        nonPackExactKeys.Add(canonicalSurface.ToLowerInvariant());
                    }
                }
            }

            HashSet<string>? reservedLearned = null;
            if (packWords is { Count: > 0 } && excludeLearnedAliases && reserveExcludedLearnedAliases)
            {
                reservedLearned = CollectReservedLearnedSurfaces(customWords);
            }

            var packExactOwners = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
            if (packWords is { Count: > 0 })
            {
                var packSkipSurfaces = reservedLearned is null
                    ? nonPackClaimedSurfaces
                    : new HashSet<string>(nonPackClaimedSurfaces.Concat(reservedLearned), StringComparer.OrdinalIgnoreCase);
                // Isolated toggleable pack layer: pack aliases gap-fill exact slots only (never overwriting
                // user words, user canonicals, or reserved learned aliases), and pack canonicals are never
                // added as exact case-flattening self-entries (macOS #992).
                RegisterEntries(
                    packWords,
                    packExactOwners,
                    overwriteExistingAliases: false,
                    excludeLearnedAliases: false,
                    skipSurfaces: packSkipSurfaces,
                    includeCanonicalSelfEntries: false,
                    isPack: true);
            }

            var exactAlnum = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
            var exactComplex = new List<Candidate>();
            var phrasesGrouped = new Dictionary<int, List<CompiledCandidate>>();
            var exactPhrasesGrouped = new Dictionary<int, Dictionary<string, Candidate>>();
            var fuzzyGrouped = new Dictionary<int, List<CompiledCandidate>>();
            var longestPhrase = 0;
            var fuzzyPoolSize = 0;
            var minFuzzyLen = int.MaxValue;
            var maxFuzzyLen = 0;

            void AddExactAndUserFuzzy(IEnumerable<Candidate> candidates, bool includeInUserFuzzy)
            {
                var ordered = candidates
                    .OrderByDescending(candidate => WordCount(candidate.Surface))
                    .ThenByDescending(candidate => candidate.Surface.Length);
                foreach (var candidate in ordered)
                {
                    var wordCount = WordCount(candidate.Surface);
                    if (wordCount == 1)
                    {
                        if (IsAllWordChars(candidate.Surface))
                        {
                            exactAlnum.TryAdd(candidate.Surface, candidate);
                        }
                        else
                        {
                            exactComplex.Add(candidate);
                        }

                        if (includeInUserFuzzy && candidate.Surface.Length >= (candidate.IsContact ? PackFuzzyMinLength : 5))
                        {
                            var compiled = CompileCandidate(candidate);
                            AddToLengthBucket(fuzzyGrouped, compiled, ref fuzzyPoolSize, ref minFuzzyLen, ref maxFuzzyLen);
                        }
                    }
                    else if (wordCount > 1)
                    {
                        if (wordCount > longestPhrase)
                        {
                            longestPhrase = wordCount;
                        }

                        if (!exactPhrasesGrouped.TryGetValue(wordCount, out var exactMap))
                        {
                            exactMap = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
                            exactPhrasesGrouped[wordCount] = exactMap;
                        }

                        exactMap.TryAdd(candidate.Surface, candidate);

                        if (includeInUserFuzzy)
                        {
                            var compiled = CompileCandidate(candidate);
                            if (!phrasesGrouped.TryGetValue(wordCount, out var phraseList))
                            {
                                phraseList = new List<CompiledCandidate>();
                                phrasesGrouped[wordCount] = phraseList;
                            }

                            phraseList.Add(compiled);
                        }
                    }
                }
            }

            AddExactAndUserFuzzy(nonPackOwners.Values, includeInUserFuzzy: true);
            AddExactAndUserFuzzy(packExactOwners.Values, includeInUserFuzzy: false);

            // Lower-authority pack fuzzy pools (macOS #992): single-word pack aliases and deduplicated
            // single-word pack canonicals with rune length >= PackFuzzyMinLength (7).
            var packAliasFuzzyGrouped = new Dictionary<int, List<CompiledCandidate>>();
            var packAliasFuzzyPoolSize = 0;
            var minPackAliasFuzzyLen = int.MaxValue;
            var maxPackAliasFuzzyLen = 0;

            var packCanonicalFuzzyGrouped = new Dictionary<int, List<CompiledCandidate>>();
            var packCanonicalFuzzyPoolSize = 0;
            var minPackCanonicalFuzzyLen = int.MaxValue;
            var maxPackCanonicalFuzzyLen = 0;

            if (packWords is { Count: > 0 })
            {
                foreach (var candidate in packExactOwners.Values)
                {
                    if (WordCount(candidate.Surface) != 1)
                    {
                        continue;
                    }

                    var compiled = CompileCandidate(candidate);
                    if (compiled.SurfaceRunes.Length >= PackFuzzyMinLength)
                    {
                        AddToLengthBucket(
                            packAliasFuzzyGrouped,
                            compiled,
                            ref packAliasFuzzyPoolSize,
                            ref minPackAliasFuzzyLen,
                            ref maxPackAliasFuzzyLen);
                    }
                }

                var seenPackCanonicals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in packWords)
                {
                    if (entry is null || string.IsNullOrWhiteSpace(entry.Replacement))
                    {
                        continue;
                    }

                    var canonicalSurface = CollapseSpaces(entry.Replacement);
                    if (WordCount(canonicalSurface) != 1 ||
                        ContainsReservedTrigger(canonicalSurface) ||
                        nonPackClaimedSurfaces.Contains(canonicalSurface) ||
                        (reservedLearned is not null && reservedLearned.Contains(canonicalSurface)) ||
                        !seenPackCanonicals.Add(canonicalSurface))
                    {
                        continue;
                    }

                    var compiled = CompileCandidate(new Candidate(canonicalSurface, entry.Replacement, MatchStrictness.Default, IsHardSwap: false, IsLearned: false, IsUsersOwn: false));
                    if (compiled.SurfaceRunes.Length >= PackFuzzyMinLength)
                    {
                        AddToLengthBucket(
                            packCanonicalFuzzyGrouped,
                            compiled,
                            ref packCanonicalFuzzyPoolSize,
                            ref minPackCanonicalFuzzyLen,
                            ref maxPackCanonicalFuzzyLen);
                    }
                }
            }

            var phraseBuckets = new Dictionary<int, PhraseBucket>(exactPhrasesGrouped.Count);
            foreach (var (wordCount, exactMap) in exactPhrasesGrouped)
            {
                var fuzzyList = phrasesGrouped.TryGetValue(wordCount, out var list) ? list.ToArray() : [];
                phraseBuckets[wordCount] = new PhraseBucket(fuzzyList, exactMap);
            }

            // No-space compound namespace (non-pack only, macOS WordCorrector Pass 0):
            // Canonical is unconditional and last-writer wins (preferring non-learned); aliases gap-fill.
            var noSpaceCanonicals = new Dictionary<string, NoSpaceEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in customWords)
            {
                if (entry is null || !IsUsable(entry) || (excludeLearnedAliases && entry.IsPureAutoLearned))
                {
                    continue;
                }

                var canonicalSurface = CollapseSpaces(entry.Replacement);
                if (ContainsReservedTrigger(canonicalSurface))
                {
                    continue;
                }

                var canonicalNoSpace = canonicalSurface.Replace(" ", string.Empty, StringComparison.Ordinal);
                var entryLearnedSelf = entry.IsPureAutoLearned;
                if (canonicalNoSpace.Length >= 3)
                {
                    if (!noSpaceCanonicals.TryGetValue(canonicalNoSpace, out var existing) ||
                        existing.IsLearned ||
                        !entryLearnedSelf)
                    {
                        noSpaceCanonicals[canonicalNoSpace] = new NoSpaceEntry(
                            canonicalSurface,
                            IsHardSwap: !entryLearnedSelf,
                            IsLearned: entryLearnedSelf,
                            IsContact: ContactWords.IsContactEntryId(entry.Id));
                    }
                }

                var effectiveLearned = entry.EffectiveLearnedAliases();
                HashSet<string>? learnedAliases = effectiveLearned.Count > 0
                    ? effectiveLearned.ToHashSet(StringComparer.OrdinalIgnoreCase)
                    : null;
                foreach (var alias in entry.Aliases)
                {
                    var isLearnedAlias = entry.HasCheckerAliases &&
                        (learnedAliases is not null ? learnedAliases.Contains(alias) : entry.IsPureAutoLearned);
                    if (isLearnedAlias &&
                        (excludeLearnedAliases || SavedEmailAddresses.IsNeverSwappedPlainly(alias, entry.Replacement)))
                    {
                        continue;
                    }

                    var aliasSurface = CollapseSpaces(alias);
                    if (ContainsReservedTrigger(aliasSurface) ||
                        aliasSurface.Contains(' ', StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (aliasSurface.Length >= 3)
                    {
                        noSpaceCanonicals.TryAdd(
                            aliasSurface,
                            new NoSpaceEntry(canonicalSurface, IsHardSwap: !isLearnedAlias, IsLearned: isLearnedAlias, IsContact: ContactWords.IsContactEntryId(entry.Id)));
                    }
                }
            }

            var hasLearnedCandidates = nonPackOwners.Values.Any(c => c.IsLearned) ||
                noSpaceCanonicals.Values.Any(v => v.IsLearned);

            return new CompiledWordIndex(
                noSpaceCanonicals,
                exactAlnum,
                exactComplex.Count > 0 ? AhoCorasickMatcher.Build(exactComplex) : null,
                phraseBuckets,
                longestPhrase,
                ToArrayBuckets(fuzzyGrouped),
                fuzzyPoolSize,
                minFuzzyLen,
                maxFuzzyLen,
                nonPackExactKeys,
                ToArrayBuckets(packAliasFuzzyGrouped),
                packAliasFuzzyPoolSize,
                minPackAliasFuzzyLen,
                maxPackAliasFuzzyLen,
                ToArrayBuckets(packCanonicalFuzzyGrouped),
                packCanonicalFuzzyPoolSize,
                minPackCanonicalFuzzyLen,
                maxPackCanonicalFuzzyLen,
                hasLearnedCandidates);
        }

        private static CompiledCandidate CompileCandidate(Candidate candidate)
        {
            var surfaceLower = candidate.Surface.ToLowerInvariant();
            var runes = TextSimilarity.ToRuneArray(surfaceLower);
            return new CompiledCandidate(
                candidate.Surface,
                surfaceLower,
                candidate.Replacement,
                candidate.Strictness,
                runes,
                ComputeRuneMask(runes),
                BaseThreshold(candidate.Strictness),
                LengthAwareAdjustment(candidate.Surface.Length),
                candidate);
        }

        private static void AddToLengthBucket(
            Dictionary<int, List<CompiledCandidate>> grouped,
            CompiledCandidate compiled,
            ref int poolSize,
            ref int minLen,
            ref int maxLen)
        {
            var len = compiled.SurfaceRunes.Length;
            if (!grouped.TryGetValue(len, out var bucket))
            {
                bucket = new List<CompiledCandidate>();
                grouped[len] = bucket;
            }

            bucket.Add(compiled);
            poolSize++;
            if (len < minLen)
            {
                minLen = len;
            }

            if (len > maxLen)
            {
                maxLen = len;
            }
        }

        private static Dictionary<int, CompiledCandidate[]> ToArrayBuckets(
            Dictionary<int, List<CompiledCandidate>> grouped)
        {
            var result = new Dictionary<int, CompiledCandidate[]>(grouped.Count);
            foreach (var (len, list) in grouped)
            {
                result[len] = list.ToArray();
            }

            return result;
        }
    }

    private sealed class AhoCorasickMatcher
    {
        private sealed class Node
        {
            public Dictionary<char, int>? Children;
            public int Failure;
            public List<Candidate>? Outputs;
        }

        private readonly Node[] _nodes;

        private AhoCorasickMatcher(Node[] nodes)
        {
            _nodes = nodes;
        }

        public static AhoCorasickMatcher Build(List<Candidate> patterns)
        {
            var nodes = new List<Node> { new() };
            foreach (var pattern in patterns)
            {
                var state = 0;
                foreach (var c in pattern.Surface)
                {
                    var lower = char.ToLowerInvariant(c);
                    var children = nodes[state].Children ??= new Dictionary<char, int>();
                    if (!children.TryGetValue(lower, out var next))
                    {
                        next = nodes.Count;
                        nodes.Add(new Node());
                        children[lower] = next;
                    }

                    state = next;
                }

                (nodes[state].Outputs ??= new List<Candidate>(1)).Add(pattern);
            }

            var queue = new Queue<int>();
            if (nodes[0].Children is { } rootChildren)
            {
                foreach (var next in rootChildren.Values)
                {
                    nodes[next].Failure = 0;
                    queue.Enqueue(next);
                }
            }

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                var children = nodes[current].Children;
                if (children is null)
                {
                    continue;
                }

                foreach (var (ch, child) in children)
                {
                    queue.Enqueue(child);
                    var failure = nodes[current].Failure;
                    while (failure != 0 && (nodes[failure].Children is null || !nodes[failure].Children!.ContainsKey(ch)))
                    {
                        failure = nodes[failure].Failure;
                    }

                    if (nodes[failure].Children is not null && nodes[failure].Children!.TryGetValue(ch, out var fallback))
                    {
                        failure = fallback;
                    }

                    nodes[child].Failure = failure;
                    if (nodes[failure].Outputs is { Count: > 0 } inherited)
                    {
                        (nodes[child].Outputs ??= new List<Candidate>(inherited.Count)).AddRange(inherited);
                    }
                }
            }

            return new AhoCorasickMatcher(nodes.ToArray());
        }

        public void FindMatches(string text, List<ExactHit> hits, bool allowLearned)
        {
            Dictionary<Candidate, int>? lastEndByCandidate = null;
            var state = 0;
            for (var i = 0; i < text.Length; i++)
            {
                var ch = char.ToLowerInvariant(text[i]);
                while (state != 0 && (_nodes[state].Children is null || !_nodes[state].Children!.ContainsKey(ch)))
                {
                    state = _nodes[state].Failure;
                }

                if (_nodes[state].Children is not null && _nodes[state].Children!.TryGetValue(ch, out var next))
                {
                    state = next;
                }

                var outputs = _nodes[state].Outputs;
                if (outputs is null)
                {
                    continue;
                }

                var end = i + 1;
                if (end < text.Length && IsWordChar(text[end]))
                {
                    continue;
                }

                foreach (var candidate in outputs)
                {
                    if (!allowLearned && candidate.IsLearned)
                    {
                        continue;
                    }

                    var len = candidate.Surface.Length;
                    var start = end - len;
                    if (start < 0 || (start > 0 && IsWordChar(text[start - 1])))
                    {
                        continue;
                    }

                    lastEndByCandidate ??= new Dictionary<Candidate, int>(ReferenceEqualityComparer.Instance);
                    if (lastEndByCandidate.TryGetValue(candidate, out var lastEnd) && start < lastEnd)
                    {
                        continue;
                    }

                    lastEndByCandidate[candidate] = end;
                    hits.Add(new ExactHit(start, len, candidate));
                }
            }
        }
    }

    private sealed record PhraseBucket(
        CompiledCandidate[] Candidates,
        Dictionary<string, Candidate> ExactBySurface);

    private sealed record CompiledCandidate(
        string Surface,
        string SurfaceLower,
        string Replacement,
        MatchStrictness Strictness,
        Rune[] SurfaceRunes,
        ulong CharMask,
        double BaseThreshold,
        double LengthAdjustment,
        Candidate Source)
    {
        public bool IsHardSwap => Source.IsHardSwap;
        public bool IsLearned => Source.IsLearned;
    }

    private readonly record struct ExactHit(int Start, int Length, Candidate Candidate);

    private sealed record CachedIndexEntry(
        CustomWordEntry[] CustomWordsRef,
        CustomWordEntry[] CustomWordsSnapshot,
        CustomWordEntry[]? PackWordsRef,
        CustomWordEntry[]? PackWordsSnapshot,
        bool ExcludeLearnedAliases,
        bool ReserveExcludedLearnedAliases,
        CompiledWordIndex Index)
    {
        public bool Matches(
            CustomWordEntry[] customWords,
            CustomWordEntry[]? packWords,
            bool excludeLearnedAliases,
            bool reserveExcludedLearnedAliases)
        {
            if (ExcludeLearnedAliases != excludeLearnedAliases ||
                ReserveExcludedLearnedAliases != reserveExcludedLearnedAliases ||
                !ReferenceEquals(CustomWordsRef, customWords) ||
                CustomWordsSnapshot.Length != customWords.Length)
            {
                return false;
            }

            if ((PackWordsSnapshot?.Length ?? 0) != (packWords?.Length ?? 0))
            {
                return false;
            }

            for (var i = 0; i < customWords.Length; i++)
            {
                if (!ReferenceEquals(CustomWordsSnapshot[i], customWords[i]))
                {
                    return false;
                }
            }

            if (packWords is { Length: > 0 } && !ReferenceEquals(PackWordsRef, packWords))
            {
                if (PackWordsSnapshot is null || PackWordsSnapshot.Length != packWords.Length)
                {
                    return false;
                }

                for (var i = 0; i < packWords.Length; i++)
                {
                    if (!ReferenceEquals(PackWordsSnapshot[i], packWords[i]))
                    {
                        return false;
                    }
                }
            }

            return true;
        }
    }

    private sealed record Candidate(
        string Surface,
        string Replacement,
        MatchStrictness Strictness,
        bool IsHardSwap = true,
        bool IsLearned = false,
        bool IsAlias = true,
        bool IsUsersOwn = true,
        bool IsContact = false);

    /// <summary>Part of the original sentence that is spoken for, whether or not it is changed.</summary>
    private readonly record struct Span(int Start, int Length);

    /// <summary>A change or protected Hard swap in the original sentence.</summary>
    private readonly record struct Proposal(
        int Start,
        int Length,
        string Replacement,
        bool IsHardSwap = false,
        bool MutatesText = true);

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{N}'\u2019-]*", RegexOptions.CultureInvariant)]
    private static partial Regex WordTokenRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
