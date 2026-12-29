using System.Buffers;
using System.Globalization;
using System.Text;
using EnviousWispr.Core.Dictation;

namespace EnviousWispr.PostProcessing;

/// <summary>The two payloads a repair produces, and what was done to reach them.</summary>
/// <param name="Insertion">The insertion adjusted to the caret's context - or the fallback, when no context was applied.</param>
/// <param name="Fallback">The fallback payload: the words as said, with a trailing space where they had none. Never context-adjusted.</param>
public sealed record CursorInsertionRepairResult(
    ProcessedText Insertion,
    ProcessedText Fallback,
    CursorRepairDisposition Disposition,
    bool RemovedDuplicateWord = false,
    bool DroppedDuplicatePeriod = false,
    bool AddedLeadingSpace = false,
    bool AddedTrailingSpace = false,
    bool RefusedInsideWord = false,
    bool LowercasedFirst = false,
    CaseRepairDecision CaseDecision = CaseRepairDecision.None,
    bool CandidateDeletesDictatedText = false);

/// <summary>A dictation that also ends the one before it.</summary>
/// <param name="Lead">The full stop, and the space after it where the language uses one.</param>
/// <param name="ReplacedSpaces">How many characters before the caret the lead takes the place of: the space after the last dictation, or none.</param>
/// <param name="Repair">The new words, repaired as the start of a sentence. The lead is not part of them.</param>
public sealed record FullStopJoin(string Lead, int ReplacedSpaces, CursorInsertionRepairResult Repair);

public static class CursorInsertionRepair
{
    /// <summary>Marks that close what stands before them, so no full stop goes in between.</summary>
    private const string ClosingMarks = ".,;:!?%)]}\u2026\u2019\u201D\u3001\u3002\u0964\uFF01\uFF0C\uFF1A\uFF1B\uFF1F\uFF09\u300D\u300F\u061F\u060C";

    private const int ObjectReplacementChar = 0xFFFC;

    private static readonly HashSet<string> UnsegmentedLanguageCodes =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "zh", "ja", "th", "lo", "km", "my",
        };

    public static CursorInsertionRepairResult Apply(
        ProcessedText input,
        CaretContext? context,
        string? languageCode) =>
        Apply(
            input,
            context,
            languageCode,
            protectedWords: null,
            smartInsertionEnabled: true,
            oracle: null);

    public static CursorInsertionRepairResult Apply(
        ProcessedText input,
        CaretContext? context,
        string? languageCode,
        IReadOnlyList<string>? protectedWords = null,
        bool smartInsertionEnabled = true,
        ISeamCasingOracle? oracle = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        var useSpaces = UsesWordSpacing(languageCode, input.Text);
        var fallback = input with { Text = FallbackPayload(input.Text, useSpaces) };

        if (!smartInsertionEnabled)
        {
            return Fallback(fallback, caseDecision: CaseRepairDecision.SkippedSmartInsertionDisabled);
        }

        if (context is null || !context.HasTextContext)
        {
            return Fallback(fallback);
        }

        if (useSpaces && IsInsideWord(context.Left, context.Right))
        {
            return Fallback(fallback, refusedInsideWord: true);
        }

        var leftAnchor = FindLeftAnchor(context.Left);
        if (leftAnchor.Rune is null && context.Right.Length > 0)
        {
            var boundaryDecision = leftAnchor.AtLineStart && HasNonFormatCharacters(context.Left)
                ? CaseRepairDecision.KeptLineStart
                : CaseRepairDecision.KeptNothingLeft;
            return Fallback(fallback, caseDecision: boundaryDecision);
        }

        if (context.IsScreenDerived && input.Text.IndexOfAny(['\r', '\n']) >= 0)
        {
            return Fallback(fallback);
        }

        var candidate = input.Text;
        var addedLeading = false;
        if (!context.IsScreenDerived &&
            useSpaces &&
            leftAnchor.Rune is { } anchor &&
            !leftAnchor.CrossedWhitespace &&
            !leftAnchor.IsOpener &&
            !EndsWithAttachingMark(context.Left) &&
            TryFindFirstVisibleRune(candidate, out var firstVisibleRune, out _) &&
            !Rune.IsWhiteSpace(firstVisibleRune))
        {
            candidate = " " + candidate;
            addedLeading = true;
        }

        var effectiveOracle = oracle ?? SeamCasingOracleRuntime.Shared;
        var protectedSet = protectedWords is { Count: > 0 }
            ? new HashSet<string>(protectedWords.Where(static w => !string.IsNullOrWhiteSpace(w)), StringComparer.OrdinalIgnoreCase)
            : null;
        // A new list item keeps the capital it was said with.
        var opensListItem = !context.IsScreenDerived && !context.IsUrlBarField &&
            EndsWithListDash(context.Left, context.LeftReachedDocumentStart);
        // A take that opens with a break starts its own line, whatever stands left of the cursor. Ref: #770.
        opensListItem |= EdgeLineBreaks.Leading(candidate).Length > 0;
        var (casedCandidate, lowercasedFirst, caseDecision) = opensListItem
            ? (candidate, false, CaseRepairDecision.KeptLineStart)
            : ApplyLeadingCase(
                candidate,
                context.Left,
                leftAnchor,
                context.IsScreenDerived,
                protectedSet,
                effectiveOracle,
                languageCode);
        candidate = casedCandidate;

        // Seam de-duplication intentionally runs AFTER leading continuation casing so "the " + "The Review is ready."
        // lowers "The" to "the" and removes the duplicate without wrongly retargeting casing onto "Review".
        var removedDuplicate = false;
        if (useSpaces &&
            leftAnchor.Rune is { } seam &&
            Rune.IsLetterOrDigit(seam) &&
            TryFindCompleteLeftToken(
                context.Left,
                context.LeftReachedDocumentStart,
                out var leftToken) &&
            TryDropDuplicateSeamToken(
                candidate,
                leftToken,
                leftAnchor.CrossedWhitespace,
                out var deduplicated))
        {
            candidate = deduplicated;
            removedDuplicate = true;
        }

        var droppedPeriod = TryDropDuplicatePeriod(
            candidate,
            context.Right,
            out var withoutDuplicatePeriod);
        if (droppedPeriod)
        {
            candidate = withoutDuplicatePeriod;
        }

        var addedTrailing = false;
        if (!context.IsUrlBarField &&
            useSpaces &&
            NeedsTrailingSpace(candidate, context.Right))
        {
            candidate += " ";
            addedTrailing = true;
        }

        var candidateDeletesDictatedText = removedDuplicate || droppedPeriod;
        return new CursorInsertionRepairResult(
            input with { Text = candidate },
            fallback,
            CursorRepairDisposition.ContextApplied,
            removedDuplicate,
            droppedPeriod,
            addedLeading,
            addedTrailing,
            RefusedInsideWord: false,
            LowercasedFirst: lowercasedFirst,
            CaseDecision: caseDecision,
            CandidateDeletesDictatedText: candidateDeletesDictatedText);
    }

    /// <summary>
    /// Puts <paramref name="mark"/> back after the previous dictation, which the caller has found right before the
    /// caret, and starts the new one after it. Null where that would not read right. Ref: macOS #5556.
    /// </summary>
    public static FullStopJoin? JoinAfterFullStop(
        ProcessedText input,
        CaretContext context,
        char mark,
        string? languageCode,
        IReadOnlyList<string>? protectedWords,
        ISeamCasingOracle? oracle)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(context);
        var words = input.Text.AsSpan().TrimStart();
        if (words.Length == 0 || ClosingMarks.Contains(words[0]))
        {
            return null;
        }

        var spaces = context.Left.EndsWith(' ') || context.Left.EndsWith('\u00A0') ? 1 : 0;
        var useSpaces = UsesWordSpacing(languageCode, input.Text);
        if (!useSpaces && spaces > 0)
        {
            // The text before is in another script, with its own way to end.
            return null;
        }

        // A take that opens with a line break needs no space before it.
        var lead = useSpaces && EdgeLineBreaks.Leading(input.Text).Length == 0 ? mark + " " : mark.ToString();
        var repair = Apply(
            input,
            context with { Left = context.Left[..^spaces] + lead },
            languageCode,
            protectedWords,
            smartInsertionEnabled: true,
            oracle);
        return repair.Disposition == CursorRepairDisposition.ContextApplied
            ? new FullStopJoin(lead, spaces, repair)
            : null;
    }

    private static (string Text, bool LowercasedFirst, CaseRepairDecision Decision) ApplyLeadingCase(
        string text,
        string leftWindow,
        LeftAnchor leftAnchor,
        bool isScreenDerived,
        IReadOnlySet<string>? protectedWords,
        ISeamCasingOracle oracle,
        string? languageCode)
    {
        var continuing = leftAnchor.Rune is { } anchor &&
            !leftAnchor.AtLineStart &&
            !leftAnchor.IsOpener &&
            (Rune.IsLetterOrDigit(anchor) || IsContinuer(anchor));

        if (!continuing)
        {
            if (leftAnchor.Rune is null)
            {
                var atLineStart = leftAnchor.AtLineStart && HasNonFormatCharacters(leftWindow);
                return (text, false, atLineStart ? CaseRepairDecision.KeptLineStart : CaseRepairDecision.KeptNothingLeft);
            }

            if (leftAnchor.IsOpener)
            {
                return (text, false, CaseRepairDecision.KeptAfterOpener);
            }

            if (IsSentenceTerminator(leftAnchor.Rune.Value))
            {
                return (text, false, CaseRepairDecision.KeptAfterTerminator);
            }

            return (text, false, CaseRepairDecision.KeptNonContinuation);
        }

        var baseCode = SeamCasingPolicies.NormalizeBaseCode(languageCode);
        if (baseCode is null || oracle.PolicyFor(baseCode) is null)
        {
            return (text, false, CaseRepairDecision.SkippedLanguageNotSupported);
        }

        var leadingBoundary = FindLeadingVisibleOffset(text);
        var leadingSegment = text[..leadingBoundary];
        var stripped = text[leadingBoundary..];
        if (string.IsNullOrEmpty(stripped))
        {
            return (text, false, CaseRepairDecision.AlreadyLower);
        }

        var cleanStripped = ArmBContextVeto.StripFormatCharacters(stripped);
        var bare = SeamCasingPolicies.ExtractBareFirstWord(cleanStripped);
        var guardFailure = SeamCasingPolicies.CheckDeterministicGuard(cleanStripped, bare, baseCode, protectedWords);
        if (guardFailure is { } skipped)
        {
            return (text, false, skipped);
        }

        var cleanLeft = ArmBContextVeto.StripFormatCharacters(leftWindow);
        var cleanLeading = ArmBContextVeto.StripFormatCharacters(leadingSegment);
        var taggerLeft = cleanLeft + cleanLeading;

        var verdict = oracle.Evaluate(bare, taggerLeft, cleanStripped, baseCode);
        if (verdict.Kind != SeamCasingVerdictKind.MayLower)
        {
            return (text, false, verdict.Decision);
        }

        if (isScreenDerived && taggerLeft.Length > 0 && !char.IsWhiteSpace(taggerLeft[^1]))
        {
            var separatedVerdict = oracle.Evaluate(bare, taggerLeft + " ", cleanStripped, baseCode);
            if (separatedVerdict.Kind != SeamCasingVerdictKind.MayLower)
            {
                return (text, false, separatedVerdict.Decision);
            }
        }

        var lowered = SeamCasingPolicies.LoweringLeadingUnit(text, baseCode);
        var changed = !string.Equals(lowered, text, StringComparison.Ordinal);
        return (lowered, changed, changed ? CaseRepairDecision.LowercasedFirst : CaseRepairDecision.AlreadyLower);
    }

    /// <summary>
    /// A piece of one dictation recognised on its own, following words that are mid-sentence: its
    /// first capital is lowered only where the rule at the cursor would lower it. Ref: #657.
    /// </summary>
    /// <remarks>
    /// A language with no word list keeps the older rule, lowering a plainly capitalised word. A
    /// language that could not be told keeps the capital. A file turns the older rule off with
    /// <paramref name="lowerWithoutWordList"/>: its pieces kept every capital before, names included.
    /// </remarks>
    public static string CasePieceAfter(
        string left,
        string piece,
        string? languageCode,
        ISeamCasingOracle oracle,
        bool lowerWithoutWordList)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentException.ThrowIfNullOrEmpty(piece);
        ArgumentNullException.ThrowIfNull(oracle);
        var baseCode = SeamCasingPolicies.NormalizeBaseCode(languageCode);
        if (baseCode is null)
        {
            return piece;
        }

        if (oracle.PolicyFor(baseCode) is null)
        {
            return lowerWithoutWordList ? LowerIfPlainlyCapitalised(piece) : piece;
        }

        var bare = SeamCasingPolicies.ExtractBareFirstWord(piece);
        return SeamCasingPolicies.CheckDeterministicGuard(piece, bare, baseCode, protectedWords: null) is null &&
            oracle.Evaluate(bare, left + " ", piece, baseCode).Kind == SeamCasingVerdictKind.MayLower
                ? SeamCasingPolicies.LoweringLeadingUnit(piece, baseCode)
                : piece;
    }

    /// <summary>Lowers a first word that is capitalised and nothing else: not a single letter, not an acronym.</summary>
    private static string LowerIfPlainlyCapitalised(string piece)
    {
        var end = 0;
        while (end < piece.Length && char.IsLetter(piece[end]))
        {
            end++;
        }

        return end < 2 || !char.IsUpper(piece[0]) || piece[1..end].Any(char.IsUpper)
            ? piece
            : char.ToLowerInvariant(piece[0]) + piece[1..];
    }

    /// <summary>A typed "- " that starts a line: what follows is a list item, not more of a sentence. Ref: macOS #5560.</summary>
    private static bool EndsWithListDash(string left, bool reachesDocumentStart)
    {
        var index = left.Length;
        while (index > 0 && left[index - 1] is ' ' or '\t' or '\u00A0')
        {
            index--;
        }

        if (index == left.Length || index == 0 || left[index - 1] != '-')
        {
            return false;
        }

        index--;
        while (index > 0 && left[index - 1] is ' ' or '\t' or '\u00A0')
        {
            index--;
        }

        return index == 0 ? reachesDocumentStart : left[index - 1] is '\n' or '\r';
    }

    /// <summary>"@", and a "#" or "$" that stands alone, belong to the word typed after them. "C#" does not.</summary>
    private static bool EndsWithAttachingMark(string left)
    {
        if (!TryDecodeLastVisible(left, left.Length, out var mark, out var start))
        {
            return false;
        }

        return mark.Value == '@' || (mark.Value is '#' or '$' &&
            (!TryDecodeLastVisible(left, start, out var before, out _) ||
                Rune.IsWhiteSpace(before) || IsOpeningPunctuation(before)));
    }

    /// <summary>The result when no context is applied: the fallback payload is both the insertion and the fallback.</summary>
    private static CursorInsertionRepairResult Fallback(
        ProcessedText fallback,
        bool refusedInsideWord = false,
        CaseRepairDecision caseDecision = CaseRepairDecision.None) => new(
        fallback,
        fallback,
        CursorRepairDisposition.FallbackPayload,
        RefusedInsideWord: refusedInsideWord,
        CaseDecision: caseDecision);

    /// <summary>The fallback payload: the words as said, with one trailing space in space-separated languages so a paste can continue a sentence. Not raw text, and never context-adjusted.</summary>
    private static string FallbackPayload(string text, bool usesWordSpacing) =>
        !usesWordSpacing || text.EndsWith(' ') || EdgeLineBreaks.Trailing(text).Length > 0 ? text : text + " ";

    private static bool UsesWordSpacing(string? languageCode, string payload)
    {
        if (!string.IsNullOrWhiteSpace(languageCode))
        {
            var separator = languageCode.IndexOfAny(['-', '_']);
            var baseCode = separator < 0 ? languageCode : languageCode[..separator];
            return !UnsegmentedLanguageCodes.Contains(baseCode);
        }

        return !LooksLikeUnsegmentedScript(payload);
    }

    private static bool LooksLikeUnsegmentedScript(string value)
    {
        var relevant = 0;
        var unsegmented = 0;
        for (var index = 0; index < value.Length;)
        {
            var rune = Decode(value, index, out var width);
            index += width;
            if (!Rune.IsLetterOrDigit(rune))
            {
                continue;
            }

            relevant++;
            if (IsUnsegmentedRune(rune))
            {
                unsegmented++;
            }
        }

        return relevant > 0 && unsegmented * 2 >= relevant;
    }

    private static bool IsUnsegmentedRune(Rune rune) =>
        rune.Value is >= 0x3040 and <= 0x30FF or
            >= 0x3400 and <= 0x9FFF or
            >= 0x0E00 and <= 0x0E7F or
            >= 0x0E80 and <= 0x0EFF or
            >= 0x1000 and <= 0x109F or
            >= 0x1780 and <= 0x17FF;

    private static bool IsInsideWord(string left, string right)
    {
        if (!TryDecodeLastVisible(left, left.Length, out var leftRune, out var leftStart) ||
            !TryDecodeFirstVisible(right, 0, out var rightRune, out var rightNext))
        {
            return false;
        }

        var leftOther = TryDecodeLastVisible(left, leftStart, out var prev, out _)
            ? prev
            : (Rune?)null;
        var rightOther = TryDecodeFirstVisible(right, rightNext, out var next, out _)
            ? next
            : (Rune?)null;
        return IsWordSide(leftRune, leftOther) && IsWordSide(rightRune, rightOther);
    }

    private static bool IsWordSide(Rune rune, Rune? otherSide)
    {
        if (rune.Value == ObjectReplacementChar)
        {
            return false;
        }

        if (Rune.IsLetterOrDigit(rune))
        {
            return true;
        }

        return IsWordConnector(rune) &&
            otherSide is { } other &&
            Rune.IsLetterOrDigit(other);
    }

    private static LeftAnchor FindLeftAnchor(string left)
    {
        var index = left.Length;
        var crossedWhitespace = false;
        while (index > 0)
        {
            var rune = DecodePrevious(left, index, out var width);
            var startIndex = index - width;
            if (IsInvisibleFormat(rune))
            {
                index = startIndex;
                continue;
            }

            if (IsNewline(rune))
            {
                return new LeftAnchor(null, crossedWhitespace, AtLineStart: true, IsOpener: false);
            }

            if (!Rune.IsWhiteSpace(rune))
            {
                var isOpener = IsOpeningPunctuation(rune) ||
                    (IsAmbiguousQuote(rune) && IsOpeningQuote(left, startIndex));
                return new LeftAnchor(rune, crossedWhitespace, AtLineStart: false, IsOpener: isOpener);
            }

            crossedWhitespace = true;
            index = startIndex;
        }

        return new LeftAnchor(null, crossedWhitespace, AtLineStart: true, IsOpener: false);
    }

    internal static bool IsOpeningQuote(string left, int quoteIndex)
    {
        if (!TryDecodeLastVisible(left, quoteIndex, out var preceding, out _))
        {
            return true;
        }

        return Rune.IsWhiteSpace(preceding) ||
            IsOpeningPunctuation(preceding) ||
            IsQuoteIntroducer(preceding);
    }

    internal static bool IsClosingQuoteAhead(string right, int quoteIndex, Rune quoteRune)
    {
        if (!IsAmbiguousQuote(quoteRune))
        {
            return false;
        }

        var nextIndex = quoteIndex + quoteRune.Utf16SequenceLength;
        if (!TryDecodeFirstVisible(right, nextIndex, out var following, out _))
        {
            return true;
        }

        return !Rune.IsLetterOrDigit(following);
    }

    private static bool TryFindCompleteLeftToken(
        string left,
        bool reachesDocumentStart,
        out string token)
    {
        token = string.Empty;
        var end = left.Length;
        while (end > 0)
        {
            var rune = DecodePrevious(left, end, out var width);
            if (!Rune.IsWhiteSpace(rune) && !IsInvisibleFormat(rune))
            {
                break;
            }

            end -= width;
        }

        var start = end;
        while (start > 0)
        {
            var rune = DecodePrevious(left, start, out var width);
            if (!IsTokenRune(rune) && !IsInvisibleFormat(rune))
            {
                break;
            }

            start -= width;
        }

        var trimmedStart = start;
        var reachedStartWithoutBoundary = trimmedStart == 0;
        var visibleBeforeStart = TryDecodeLastVisible(left, start, out _, out _);
        if (start == end || ((reachedStartWithoutBoundary || !visibleBeforeStart) && !reachesDocumentStart))
        {
            return false;
        }

        var raw = ArmBContextVeto.StripFormatCharacters(left[start..end]);
        if (!TryNormalizeToken(raw, out token) || token.Length != raw.Length)
        {
            token = string.Empty;
            return false;
        }

        return true;
    }

    private static bool TryDropDuplicateSeamToken(
        string text,
        string leftToken,
        bool documentOwnsSeparator,
        out string repaired)
    {
        repaired = text;
        var index = 0;
        while (index < text.Length)
        {
            var rune = Decode(text, index, out var width);
            if (!IsHorizontalWhitespace(rune) && !IsInvisibleFormat(rune))
            {
                break;
            }

            index += width;
        }

        var leadingWhitespaceEnd = index;
        if (index >= text.Length || IsNewline(Decode(text, index, out _)))
        {
            return false;
        }

        var tokenStart = index;
        while (index < text.Length)
        {
            var rune = Decode(text, index, out var width);
            if (!IsTokenRune(rune) && !IsInvisibleFormat(rune))
            {
                break;
            }

            index += width;
        }

        var rawToken = ArmBContextVeto.StripFormatCharacters(text[tokenStart..index]);
        if (!TryNormalizeToken(rawToken, out var token) ||
            token.Length != rawToken.Length ||
            !string.Equals(token, leftToken, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (index >= text.Length)
        {
            return false;
        }

        var separator = Decode(text, index, out var separatorWidth);
        if (!IsHorizontalWhitespace(separator))
        {
            return false;
        }

        index += separatorWidth;
        while (index < text.Length)
        {
            var rune = Decode(text, index, out var width);
            if (!IsHorizontalWhitespace(rune) && !IsInvisibleFormat(rune))
            {
                break;
            }

            index += width;
        }

        if (index >= text.Length || IsNewline(Decode(text, index, out _)))
        {
            return false;
        }

        var remainder = text[index..];
        if (!ContainsLetterOrDigit(remainder))
        {
            return false;
        }

        var leading = documentOwnsSeparator ? string.Empty : text[..leadingWhitespaceEnd];
        repaired = leading + remainder;
        return true;
    }

    private static bool TryDropDuplicatePeriod(
        string text,
        string right,
        out string repaired)
    {
        repaired = text;
        if (!TryDecodeFirstVisible(right, 0, out var firstRight, out _) || firstRight.Value != '.')
        {
            return false;
        }

        var end = text.Length;
        while (end > 0)
        {
            var rune = DecodePrevious(text, end, out var width);
            // A period on the line above is not doubled by one that follows the break (#770).
            if (rune.Value is '\n' or '\r')
            {
                return false;
            }

            if (!Rune.IsWhiteSpace(rune) && !IsInvisibleFormat(rune))
            {
                if (rune.Value != '.')
                {
                    return false;
                }

                repaired = text.Remove(end - width, width);
                return true;
            }

            end -= width;
        }

        return false;
    }

    private static bool NeedsTrailingSpace(string candidate, string right)
    {
        // Nothing is added after a break: the next words begin that line.
        if (candidate.EndsWith(' ') || EdgeLineBreaks.Trailing(candidate).Length > 0)
        {
            return false;
        }

        if (!TryFindFirstVisibleRuneIndex(right, 0, out var rightIndex, out var firstRight))
        {
            return true;
        }

        return !IsHorizontalWhitespace(firstRight) &&
            !IsTrailingSuppressor(firstRight) &&
            !IsClosingQuoteAhead(right, rightIndex, firstRight);
    }

    private static bool TryNormalizeToken(string raw, out string token)
    {
        var start = 0;
        var end = raw.Length;
        while (start < end)
        {
            var rune = Decode(raw, start, out var width);
            if (!IsWordConnector(rune))
            {
                break;
            }

            start += width;
        }

        while (end > start)
        {
            var rune = DecodePrevious(raw, end, out var width);
            if (!IsWordConnector(rune))
            {
                break;
            }

            end -= width;
        }

        token = raw[start..end];
        return token.Length > 0 && ContainsLetterOrDigit(token);
    }

    private static bool ContainsLetterOrDigit(string value)
    {
        for (var index = 0; index < value.Length;)
        {
            var rune = Decode(value, index, out var width);
            if (Rune.IsLetterOrDigit(rune))
            {
                return true;
            }

            index += width;
        }

        return false;
    }

    private static int FindLeadingVisibleOffset(string text)
    {
        var index = 0;
        while (index < text.Length)
        {
            var rune = Decode(text, index, out var width);
            if (!Rune.IsWhiteSpace(rune) && !IsInvisibleFormat(rune))
            {
                break;
            }

            index += width;
        }

        return index;
    }

    private static bool TryFindFirstVisibleRune(string value, out Rune rune, out int nextIndex) =>
        TryDecodeFirstVisible(value, 0, out rune, out nextIndex);

    private static bool TryFindFirstVisibleRuneIndex(string value, int startIndex, out int runeIndex, out Rune rune)
    {
        var index = startIndex;
        while (index < value.Length)
        {
            var decoded = Decode(value, index, out var width);
            if (!IsInvisibleFormat(decoded))
            {
                runeIndex = index;
                rune = decoded;
                return true;
            }

            index += width;
        }

        runeIndex = value.Length;
        rune = default;
        return false;
    }

    private static bool TryDecodeFirstVisible(string value, int startIndex, out Rune rune, out int nextIndex)
    {
        var index = startIndex;
        while (index < value.Length)
        {
            var decoded = Decode(value, index, out var width);
            index += width;
            if (!IsInvisibleFormat(decoded))
            {
                rune = decoded;
                nextIndex = index;
                return true;
            }
        }

        rune = default;
        nextIndex = value.Length;
        return false;
    }

    private static bool TryDecodeLastVisible(string value, int endIndex, out Rune rune, out int startIndex)
    {
        var index = endIndex;
        while (index > 0)
        {
            var decoded = DecodePrevious(value, index, out var width);
            index -= width;
            if (!IsInvisibleFormat(decoded))
            {
                rune = decoded;
                startIndex = index;
                return true;
            }
        }

        rune = default;
        startIndex = 0;
        return false;
    }

    private static bool HasNonFormatCharacters(string value)
    {
        for (var index = 0; index < value.Length;)
        {
            var rune = Decode(value, index, out var width);
            if (!IsInvisibleFormat(rune))
            {
                return true;
            }

            index += width;
        }

        return false;
    }

    private static bool IsInvisibleFormat(Rune rune) =>
        Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format;

    private static bool IsTokenRune(Rune rune) =>
        Rune.IsLetterOrDigit(rune) || IsWordConnector(rune);

    private static bool IsWordConnector(Rune rune) =>
        rune.Value is '\'' or 0x2019 or '-' or 0x2010 or 0x2011 or '_';

    private static bool IsHorizontalWhitespace(Rune rune) =>
        Rune.IsWhiteSpace(rune) && !IsNewline(rune);

    private static bool IsNewline(Rune rune) => rune.Value is '\r' or '\n';

    private static bool IsSentenceTerminator(Rune rune) =>
        rune.Value is '.' or '!' or '?';

    private static bool IsContinuer(Rune rune) =>
        rune.Value is ',' or ';' or ':' or '-' or 0x2014;

    private static bool IsOpeningPunctuation(Rune rune) =>
        rune.Value is '(' or '[' or '{' or 0x2018 or 0x201C;

    private static bool IsAmbiguousQuote(Rune rune) =>
        rune.Value is '"' or '\'';

    private static bool IsQuoteIntroducer(Rune rune) =>
        rune.Value is ':' or ';' or 0x2014 or 0x2013 or '-';

    private static bool IsTrailingSuppressor(Rune rune) =>
        rune.Value is '.' or '!' or '?' or ',' or ';' or ':' or ')' or ']' or '}' or
            0x2019 or 0x201D;

    private static Rune Decode(string value, int index, out int width)
    {
        var status = Rune.DecodeFromUtf16(value.AsSpan(index), out var rune, out width);
        if (status != OperationStatus.Done)
        {
            width = 1;
            return Rune.ReplacementChar;
        }

        return rune;
    }

    private static Rune DecodePrevious(string value, int endIndex, out int width)
    {
        var slice = value.AsSpan(0, endIndex);
        var status = Rune.DecodeLastFromUtf16(slice, out var rune, out width);
        if (status != OperationStatus.Done)
        {
            width = 1;
            return Rune.ReplacementChar;
        }

        return rune;
    }

    private readonly record struct LeftAnchor(Rune? Rune, bool CrossedWhitespace, bool AtLineStart, bool IsOpener);
}
