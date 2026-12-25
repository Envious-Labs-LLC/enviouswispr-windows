using System.Globalization;
using System.Text;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.History;

namespace EnviousWispr.PostProcessing;

/// <summary>One decoded audio chunk with its chunk-relative ASR timings shifted onto file time.</summary>
public sealed record TimedTranscriptPiece(
    string Text,
    int StartMs,
    int EndMs,
    IReadOnlyList<TranscriptTokenTiming>? ShiftedTokens = null);

/// <summary>
/// Builds a validated <see cref="TranscriptTimingSidecar"/> from ASR word/subword timings and
/// chunk boundaries captured during file transcription (#5044).
/// </summary>
public static class TranscriptTimingSidecarBuilder
{
    private const char SentencePieceBoundary = '\u2581';

    public static TranscriptTimingSidecar? BuildFromTokenTimings(
        string rawText,
        IReadOnlyList<TranscriptTokenTiming>? tokens,
        int? mediaEndMs = null)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return null;
        }

        var trimmed = rawText.Trim();
        var fallbackEnd = ResolveMediaEndFallback(tokens, mediaEndMs);
        if (fallbackEnd <= 0)
        {
            return null;
        }

        var piece = new TimedTranscriptPiece(trimmed, 0, fallbackEnd, tokens);
        return Build(trimmed, [piece], fallbackEnd);
    }

    public static TranscriptTimingSidecar? Build(
        string rawText,
        IReadOnlyList<TimedTranscriptPiece> pieces,
        int? mediaEndMs = null)
    {
        if (string.IsNullOrWhiteSpace(rawText) || pieces is null || pieces.Count == 0)
        {
            return null;
        }

        var effectiveMediaEnd = ResolveEffectiveMediaEnd(pieces, mediaEndMs);
        var spans = new List<TranscriptTimingSpan>();
        var rawCursor = 0;

        foreach (var piece in pieces)
        {
            if (string.IsNullOrWhiteSpace(piece.Text))
            {
                continue;
            }

            var pieceText = piece.Text.Trim();
            var matchIdx = rawText.IndexOf(pieceText, rawCursor, StringComparison.Ordinal);
            if (matchIdx < 0 && rawCursor < rawText.Length)
            {
                matchIdx = rawText.IndexOf(pieceText, rawCursor, StringComparison.OrdinalIgnoreCase);
            }

            if (matchIdx < 0)
            {
                continue;
            }

            var pieceEndOffset = matchIdx + pieceText.Length;
            rawCursor = pieceEndOffset;

            var clampedStartMs = Math.Clamp(piece.StartMs, 0, effectiveMediaEnd - 1);
            var clampedEndMs = Math.Clamp(piece.EndMs, clampedStartMs + 1, effectiveMediaEnd);

            var pieceSpans = BuildSpansForPiece(
                pieceText,
                matchIdx,
                clampedStartMs,
                clampedEndMs,
                piece.ShiftedTokens);

            if (pieceSpans.Count > 0)
            {
                spans.AddRange(pieceSpans);
            }
            else
            {
                spans.Add(new TranscriptTimingSpan(
                    matchIdx,
                    pieceEndOffset,
                    clampedStartMs,
                    clampedEndMs,
                    TranscriptTimingProvenance.Segment,
                    TrackId: 0));
            }
        }

        if (spans.Count == 0)
        {
            return null;
        }

        var normalized = NormalizeSpans(spans, rawText.Length, effectiveMediaEnd);
        if (normalized.Count == 0)
        {
            return null;
        }

        var sidecar = new TranscriptTimingSidecar(
            TranscriptTimingSidecar.CurrentVersion,
            TranscriptTimingSidecar.ComputeTextSha256(rawText),
            effectiveMediaEnd,
            normalized);
        return sidecar.ValidatedForText(rawText);
    }

    private static int ResolveMediaEndFallback(
        IReadOnlyList<TranscriptTokenTiming>? tokens,
        int? mediaEndMs)
    {
        if (mediaEndMs is > 0)
        {
            return Math.Min(mediaEndMs.Value, TranscriptTimingSidecar.MaxSupportedTimestampMs);
        }

        var maxTokenEnd = 0;
        if (tokens is not null)
        {
            foreach (var token in tokens)
            {
                var ms = (int)Math.Round(token.End.TotalMilliseconds);
                if (ms > maxTokenEnd)
                {
                    maxTokenEnd = ms;
                }
            }
        }

        return Math.Min(Math.Max(0, maxTokenEnd), TranscriptTimingSidecar.MaxSupportedTimestampMs);
    }

    private static int ResolveEffectiveMediaEnd(
        IReadOnlyList<TimedTranscriptPiece> pieces,
        int? mediaEndMs)
    {
        var maxPieceEnd = 1;
        foreach (var piece in pieces)
        {
            if (piece.EndMs > maxPieceEnd)
            {
                maxPieceEnd = piece.EndMs;
            }

            if (piece.ShiftedTokens is not null)
            {
                foreach (var token in piece.ShiftedTokens)
                {
                    var endMs = (int)Math.Round(token.End.TotalMilliseconds);
                    if (endMs > maxPieceEnd)
                    {
                        maxPieceEnd = endMs;
                    }
                }
            }
        }

        var chosen = mediaEndMs is > 0 ? Math.Max(mediaEndMs.Value, maxPieceEnd) : maxPieceEnd;
        return Math.Clamp(chosen, 1, TranscriptTimingSidecar.MaxSupportedTimestampMs);
    }

    private static List<TranscriptTimingSpan> BuildSpansForPiece(
        string pieceText,
        int baseUtf16Offset,
        int pieceStartMs,
        int pieceEndMs,
        IReadOnlyList<TranscriptTokenTiming>? shiftedTokens)
    {
        if (shiftedTokens is null || shiftedTokens.Count == 0)
        {
            return [];
        }

        var matches = AlignTokensMonotonically(pieceText, pieceStartMs, pieceEndMs, shiftedTokens);
        if (matches.Count == 0)
        {
            return [];
        }

        var mergedWords = MergeSubwordsIntoWordAnchors(pieceText, matches);
        return FillGapsWithinPiece(pieceText, baseUtf16Offset, pieceStartMs, pieceEndMs, mergedWords);
    }

    private static List<TokenMatch> AlignTokensMonotonically(
        string pieceText,
        int pieceStartMs,
        int pieceEndMs,
        IReadOnlyList<TranscriptTokenTiming> tokens)
    {
        var matches = new List<TokenMatch>(tokens.Count);
        var cursor = 0;

        foreach (var token in tokens)
        {
            if (token is null || token.End < token.Start || IsControlOrSpecialToken(token.Text))
            {
                continue;
            }

            var compact = StripNonPrintingCharacters(token.Text);
            if (compact.Length == 0)
            {
                continue;
            }

            var startMs = Math.Clamp((int)Math.Round(token.Start.TotalMilliseconds), pieceStartMs, pieceEndMs - 1);
            var endMs = Math.Clamp((int)Math.Round(token.End.TotalMilliseconds), startMs, pieceEndMs);
            if (!TryFindCompactMatch(pieceText, compact, cursor, out var matchStart, out var matchEnd))
            {
                continue;
            }

            cursor = matchEnd;
            matches.Add(new TokenMatch(matchStart, matchEnd, startMs, endMs, EndMeasured: token.EndMeasured));
        }

        return matches;
    }

    private static bool IsControlOrSpecialToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var trimmed = raw.Trim();
        return (trimmed.StartsWith("<|", StringComparison.Ordinal) && trimmed.EndsWith("|>", StringComparison.Ordinal))
            || (trimmed.StartsWith("[_", StringComparison.Ordinal) && trimmed.EndsWith(']'));
    }

    private static string StripNonPrintingCharacters(string raw)
    {
        var builder = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (ch == SentencePieceBoundary || char.IsWhiteSpace(ch))
            {
                continue;
            }

            builder.Append(ch);
        }

        return builder.ToString();
    }

    private static bool TryFindCompactMatch(
        string pieceText,
        string compactToken,
        int startOffset,
        out int matchStart,
        out int matchEnd)
    {
        const int maxSearchWindow = 96;
        var len = pieceText.Length;
        var nonWhitespaceChecked = 0;
        var i = startOffset;

        while (i < len && nonWhitespaceChecked < maxSearchWindow)
        {
            if (char.IsWhiteSpace(pieceText[i]))
            {
                i++;
                continue;
            }

            if (TryMatchFrom(pieceText, compactToken, i, ignoreCase: false, out matchEnd)
                || TryMatchFrom(pieceText, compactToken, i, ignoreCase: true, out matchEnd))
            {
                matchStart = i;
                return true;
            }

            i++;
            nonWhitespaceChecked++;
        }

        matchStart = 0;
        matchEnd = 0;
        return false;
    }

    private static bool TryMatchFrom(
        string pieceText,
        string compactToken,
        int startIdx,
        bool ignoreCase,
        out int endIdx)
    {
        var p = startIdx;
        var t = 0;
        while (t < compactToken.Length && p < pieceText.Length)
        {
            if (char.IsWhiteSpace(pieceText[p]))
            {
                p++;
                continue;
            }

            var pc = pieceText[p];
            var tc = compactToken[t];
            var equal = ignoreCase
                ? char.ToLowerInvariant(pc) == char.ToLowerInvariant(tc)
                : pc == tc;
            if (!equal)
            {
                endIdx = 0;
                return false;
            }

            p++;
            t++;
        }

        endIdx = p;
        return t == compactToken.Length;
    }

    private static List<TokenMatch> MergeSubwordsIntoWordAnchors(
        string pieceText,
        List<TokenMatch> rawMatches)
    {
        var merged = new List<TokenMatch>(rawMatches.Count);
        foreach (var match in rawMatches)
        {
            if (merged.Count == 0)
            {
                merged.Add(match);
                continue;
            }

            var last = merged[^1];
            var touches = !HasWhitespaceBetween(pieceText, last.End, match.Start);
            var isClosingPunct = IsPureClosingPunctuation(pieceText, match.Start, match.End);
            var crossesSpaceFreeTokens = !isClosingPunct &&
                ContainsSpaceFreeScript(pieceText, last.Start, match.End);

            if (touches && !crossesSpaceFreeTokens)
            {
                merged[^1] = new TokenMatch(
                    last.Start,
                    match.End,
                    Math.Min(last.StartMs, match.StartMs),
                    Math.Max(last.EndMs, match.EndMs),
                    match.StartMs,
                    last.EndMeasured && match.EndMeasured);
            }
            else
            {
                merged.Add(match);
            }
        }

        return merged;
    }

    private static bool ContainsSpaceFreeScript(string text, int start, int end)
    {
        var slice = text.AsSpan(Math.Max(0, start), Math.Max(0, Math.Min(text.Length, end) - Math.Max(0, start)));
        foreach (var rune in slice.EnumerateRunes())
        {
            var v = rune.Value;
            if ((v >= 0x4E00 && v <= 0x9FFF)
                || (v >= 0x3400 && v <= 0x4DBF)
                || (v >= 0x3040 && v <= 0x309F)
                || (v >= 0x30A0 && v <= 0x30FF)
                || (v >= 0xAC00 && v <= 0xD7AF)
                || (v >= 0xF900 && v <= 0xFAFF)
                || (v >= 0x20000 && v <= 0x2FA1F)
                || (v >= 0x0E00 && v <= 0x0EFF)
                || (v >= 0x1000 && v <= 0x109F)
                || (v >= 0x1780 && v <= 0x17FF))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPureClosingPunctuation(string text, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            var ch = text[i];
            if (char.IsLetterOrDigit(ch))
            {
                return false;
            }

            if (ch is not ('.' or ',' or '?' or '!' or ';' or ':' or '"' or '\'' or ')' or ']' or '}'
                or '\u201D' or '\u2019' or '\u3002' or '\uFF01' or '\uFF1F' or '\u3001' or '\uFF0C'
                or '\uFF1B' or '\uFF1A' or '\uFF09' or '\u300D' or '\u300F' or '\u3011' or '\u300B'))
            {
                return false;
            }
        }

        return end > start;
    }

    private static bool HasWhitespaceBetween(string text, int start, int end)
    {
        for (var i = Math.Max(0, start); i < Math.Min(text.Length, end); i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static List<TranscriptTimingSpan> FillGapsWithinPiece(
        string pieceText,
        int baseUtf16Offset,
        int pieceStartMs,
        int pieceEndMs,
        List<TokenMatch> anchors)
    {
        var words = TokenizeNonWhitespaceSlices(pieceText);
        var spans = new List<TranscriptTimingSpan>(words.Count);
        var anchorIdx = 0;

        for (var w = 0; w < words.Count; w++)
        {
            var word = words[w];
            while (anchorIdx < anchors.Count && anchors[anchorIdx].End <= word.Start)
            {
                anchorIdx++;
            }

            var overlapping = new List<TokenMatch>();
            var probe = anchorIdx;
            while (probe < anchors.Count && anchors[probe].Start < word.End)
            {
                var anchor = anchors[probe];
                if (anchor.End > word.Start)
                {
                    overlapping.Add(anchor);
                }

                probe++;
            }

            if (overlapping.Count == 0)
            {
                AddEstimatedGapSpan(
                    spans,
                    baseUtf16Offset + word.Start,
                    baseUtf16Offset + word.End,
                    pieceStartMs,
                    pieceEndMs,
                    anchorIdx < anchors.Count ? anchors[anchorIdx].StartMs : pieceEndMs);
                continue;
            }

            if (overlapping.Count == 1)
            {
                var anchor = overlapping[0];
                var nextAnchorStart = anchorIdx + 1 < anchors.Count ? anchors[anchorIdx + 1].Start : int.MaxValue;
                var endWord = w;
                while (endWord + 1 < words.Count
                    && words[endWord + 1].Start < anchor.End
                    && words[endWord + 1].End <= nextAnchorStart)
                {
                    endWord++;
                }

                if (endWord > w)
                {
                    var s = Math.Clamp(anchor.StartMs, pieceStartMs, pieceEndMs - 1);
                    var e = Math.Clamp(Math.Max(s + 1, anchor.EndMs), s + 1, pieceEndMs);
                    spans.Add(new TranscriptTimingSpan(
                        baseUtf16Offset + words[w].Start,
                        baseUtf16Offset + words[endWord].End,
                        s,
                        e,
                        TranscriptTimingProvenance.Segment,
                        TrackId: 0));
                    w = endWord;
                }
                else
                {
                    AddWordSpan(spans, baseUtf16Offset + word.Start, baseUtf16Offset + word.End, pieceStartMs, pieceEndMs, anchor);
                }

                continue;
            }

            // Preserve multiple distinct timed anchors within a space-free CJK/compound phrase.
            var sliceCursor = word.Start;
            for (var k = 0; k < overlapping.Count; k++)
            {
                var anchor = overlapping[k];
                var aStart = Math.Max(word.Start, anchor.Start);
                var aEnd = Math.Min(word.End, anchor.End);
                if (aStart > sliceCursor)
                {
                    AddEstimatedGapSpan(
                        spans,
                        baseUtf16Offset + sliceCursor,
                        baseUtf16Offset + aStart,
                        pieceStartMs,
                        pieceEndMs,
                        anchor.StartMs);
                }

                if (aEnd > aStart)
                {
                    AddWordSpan(spans, baseUtf16Offset + aStart, baseUtf16Offset + aEnd, pieceStartMs, pieceEndMs, anchor);
                    sliceCursor = aEnd;
                }
            }

            if (sliceCursor < word.End)
            {
                var nextStart = probe < anchors.Count ? anchors[probe].StartMs : pieceEndMs;
                AddEstimatedGapSpan(
                    spans,
                    baseUtf16Offset + sliceCursor,
                    baseUtf16Offset + word.End,
                    pieceStartMs,
                    pieceEndMs,
                    nextStart);
            }
        }

        return spans;
    }

    private static void AddWordSpan(
        List<TranscriptTimingSpan> spans,
        int utf16Start,
        int utf16End,
        int pieceStartMs,
        int pieceEndMs,
        TokenMatch anchor)
    {
        var s = Math.Clamp(anchor.StartMs, pieceStartMs, pieceEndMs - 1);
        var e = Math.Clamp(Math.Max(s + 1, anchor.EndMs), s + 1, pieceEndMs);
        var lastOnset = anchor.LastSubwordStartMs >= 0 ? anchor.LastSubwordStartMs : anchor.StartMs;
        // A measured end is left alone by export; only an estimated one may be shortened there.
        var estimated = !anchor.EndMeasured && lastOnset < e;
        spans.Add(new TranscriptTimingSpan(
            utf16Start,
            utf16End,
            s,
            e,
            TranscriptTimingProvenance.Word,
            TrackId: 0,
            EndEstimatedFromNextOnset: estimated ? true : null,
            EstimatedEndAnchorStartMs: anchor.EndMeasured ? null : Math.Clamp(lastOnset, s, e)));
    }

    private static void AddEstimatedGapSpan(
        List<TranscriptTimingSpan> spans,
        int utf16Start,
        int utf16End,
        int pieceStartMs,
        int pieceEndMs,
        int nextBoundaryMs)
    {
        var leftEnd = spans.Count > 0 ? spans[^1].EndMs : pieceStartMs;
        var rightStart = nextBoundaryMs <= leftEnd
            ? Math.Min(pieceEndMs, Math.Max(leftEnd + 1, pieceEndMs))
            : nextBoundaryMs;
        var estStart = Math.Clamp(leftEnd, pieceStartMs, pieceEndMs - 1);
        var estEnd = Math.Clamp(Math.Max(estStart + 1, rightStart), estStart + 1, pieceEndMs);
        spans.Add(new TranscriptTimingSpan(
            utf16Start,
            utf16End,
            estStart,
            estEnd,
            TranscriptTimingProvenance.Estimated,
            TrackId: 0));
    }

    private static List<Utf16Slice> TokenizeNonWhitespaceSlices(string text)
    {
        var slices = new List<Utf16Slice>();
        var i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            if (i >= text.Length)
            {
                break;
            }

            var start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            slices.Add(new Utf16Slice(start, i));
        }

        return slices;
    }

    private static List<TranscriptTimingSpan> NormalizeSpans(
        List<TranscriptTimingSpan> rawSpans,
        int textLength,
        int mediaEndMs)
    {
        var result = new List<TranscriptTimingSpan>(rawSpans.Count);
        var utf16Cursor = 0;

        foreach (var span in rawSpans)
        {
            if (span.Utf16Start < utf16Cursor || span.Utf16Start >= span.Utf16End || span.Utf16End > textLength)
            {
                continue;
            }

            var startMs = Math.Clamp(span.StartMs, 0, mediaEndMs - 1);
            var endMs = Math.Clamp(span.EndMs, startMs + 1, mediaEndMs);
            if (endMs <= startMs)
            {
                continue;
            }

            int? anchor = span.EndEstimatedFromNextOnset == true && span.EstimatedEndAnchorStartMs is { } onset
                ? Math.Clamp(onset, startMs, endMs)
                : null;
            result.Add(span with
            {
                StartMs = startMs,
                EndMs = endMs,
                EstimatedEndAnchorStartMs = anchor,
            });
            utf16Cursor = span.Utf16End;
        }

        return result;
    }

    private readonly record struct TokenMatch(
        int Start,
        int End,
        int StartMs,
        int EndMs,
        int LastSubwordStartMs = -1,
        bool EndMeasured = false);

    private readonly record struct Utf16Slice(int Start, int End);
}
