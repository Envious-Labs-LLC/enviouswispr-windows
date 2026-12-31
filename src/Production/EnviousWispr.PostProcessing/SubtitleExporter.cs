using System.Globalization;
using System.Text;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.PostProcessing;

public enum SubtitleFormat
{
    Srt,
    Vtt,
}

public static class SubtitleFormatExtensions
{
    public static string FileExtension(this SubtitleFormat format) => format switch
    {
        SubtitleFormat.Srt => ".srt",
        SubtitleFormat.Vtt => ".vtt",
        _ => ".srt",
    };

    public static string PickerLabel(this SubtitleFormat format) => format switch
    {
        SubtitleFormat.Srt => Loc.T("SRT subtitles"),
        SubtitleFormat.Vtt => Loc.T("WebVTT subtitles"),
        _ => Loc.T("Subtitles"),
    };
}

public enum SubtitleTextMode
{
    Original,
    Cleaned,
}

public enum SubtitleUnavailableReason
{
    EmptyTranscript,
    IneligibleTranscript,
    MissingOrInvalidTiming,
    CleanedTimingUnavailable,
    OverlapPaginationExhausted,
    SpeakerNamesPreventFit,
}

public static class SubtitleUnavailableMessages
{
    public static string ToUserMessage(this SubtitleUnavailableReason reason) => reason switch
    {
        SubtitleUnavailableReason.EmptyTranscript => Loc.T("There is no speech text to export."),
        SubtitleUnavailableReason.IneligibleTranscript => Loc.T("Subtitle export is only available for transcribed files."),
        SubtitleUnavailableReason.MissingOrInvalidTiming => Loc.T("Timing is unavailable for parts of this transcript."),
        SubtitleUnavailableReason.CleanedTimingUnavailable => Loc.T("Timing is unavailable for this cleaned text. Try exporting Original."),
        SubtitleUnavailableReason.OverlapPaginationExhausted => Loc.T("Timing is too dense to split overlapping speakers cleanly."),
        SubtitleUnavailableReason.SpeakerNamesPreventFit => Loc.T("Speaker names do not fit cleanly in a brief overlapping moment. Try exporting without speaker names."),
        _ => Loc.T("Subtitles cannot be exported for this transcript."),
    };
}

public sealed record SubtitleSpeakerSegment(
    int Utf16Start,
    int Utf16End,
    string SpeakerKey,
    string? SpeakerName = null,
    int? StartMs = null,
    int? EndMs = null);

public sealed record SubtitleCue(int StartMs, int EndMs, IReadOnlyList<string> Lines);

public sealed record SubtitleCapabilities(bool CanExport, bool HasMultipleSpeakers = false)
{
    public static SubtitleCapabilities Unavailable { get; } = new(CanExport: false, HasMultipleSpeakers: false);
}

public sealed record SubtitleExportResult(
    SubtitleFormat Format,
    IReadOnlyList<SubtitleCue> Cues,
    string Text,
    byte[] Bytes,
    bool IncludesSpeakerNames,
    bool HasMultipleSpeakers);

public sealed record SubtitleOutcome<T>(
    bool Succeeded,
    T? Value = default,
    SubtitleUnavailableReason? FailureReason = null);

public static class SubtitleOutcome
{
    public static SubtitleOutcome<T> Ok<T>(T value) => new(true, value, null);

    public static SubtitleOutcome<T> Fail<T>(SubtitleUnavailableReason reason) => new(false, default, reason);
}

/// <summary>
/// Synchronized SRT and WebVTT subtitle formatter, word-diff timing projector, cue segmenter,
/// and grapheme-aware line wrapper (#5044 Windows parity).
/// </summary>
public static class SubtitleExporter
{
    public const int MaxLineGraphemes = 42;
    public const int MaxCjkLineGraphemes = 20;
    public const int MaxLinesPerCue = 2;
    public const int PreferredMinCueDurationMs = 1_000;
    public const int PreferredMaxCueDurationMs = 7_000;
    public const int PauseBreakGapMs = 600;
    private const int ParakeetClampedWordMs = 450;

    private static readonly HashSet<string> StrippedMediaAndSubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "aac", "aif", "aiff", "alac", "asf", "avi", "caf", "flac", "m2ts", "m4a", "m4v",
        "mkv", "mov", "mp3", "mp4", "mpeg", "mpg", "mts", "ogg", "opus", "srt", "ts",
        "txt", "vtt", "wav", "webm", "wma", "wmv", "3gp",
    };

    private static readonly char[] AdditionalWindowsInvalidChars = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];
    private static readonly HashSet<char> SentenceTerminators = ['.', '?', '!', '\u3002', '\uFF1F', '\uFF01'];
    private static readonly HashSet<char> ClauseTerminators = [',', ';', ':', '\u3001', '\uFF0C', '\uFF1B'];
    private static readonly HashSet<char> ClosingWrappers = ['"', '\'', '\u201D', '\u2019', ')', ']', '\u00BB', '\u300D', '\u300F', '\uFF09', '\u3011', '\u300B'];
    private static readonly HashSet<char> NoLineStartPunctuation =
    [
        '\u3002', '\uFF1F', '\uFF01', '\u3001', '\uFF0C', '\uFF1B', '\uFF1A',
        '.', ',', '?', '!', ';', ':', '\u201D', '\u2019', '\uFF09', '\u3011',
        '\u300B', '\u300D', '\u300F', ')', ']', '}',
    ];

    /// <summary>
    /// Strips trailing media/subtitle extensions repeatedly (for example <c>clip.wav</c> -> <c>clip</c>)
    /// so <c>FileSavePicker</c> suggests <c>clip.srt</c> instead of <c>clip.wav.srt</c>.
    /// </summary>
    public static string SuggestDefaultStem(string? name, string fallback = "Transcript")
    {
        var safeFallback = SanitizeFileNameStem(fallback, "Transcript");
        if (string.IsNullOrWhiteSpace(name))
        {
            return safeFallback;
        }

        var current = Path.GetFileName(name.Trim());
        while (!string.IsNullOrWhiteSpace(current))
        {
            var ext = Path.GetExtension(current);
            if (string.IsNullOrEmpty(ext))
            {
                break;
            }

            var bareExt = ext.TrimStart('.');
            if (!StrippedMediaAndSubtitleExtensions.Contains(bareExt))
            {
                break;
            }

            var stripped = Path.GetFileNameWithoutExtension(current).Trim();
            if (string.IsNullOrEmpty(stripped))
            {
                break;
            }

            current = stripped;
        }

        return SanitizeFileNameStem(current, safeFallback);
    }

    public static SubtitleCapabilities GetImportCapabilities(
        string? rawText,
        string? cleanedText,
        TranscriptTimingSidecar? sidecar,
        SubtitleTextMode mode = SubtitleTextMode.Cleaned,
        int? mediaEndMs = null,
        IReadOnlyList<SubtitleSpeakerSegment>? speakers = null)
    {
        var outcome = PrepareUnits(rawText, cleanedText, sidecar, mode, mediaEndMs, speakers);
        return outcome.Succeeded && outcome.Value is { } prepared
            ? new SubtitleCapabilities(CanExport: true, HasMultipleSpeakers: prepared.HasMultipleSpeakers)
            : SubtitleCapabilities.Unavailable;
    }

    /// <summary>
    /// Projects an already validated raw ASR timing sidecar onto deterministic post-processed text
    /// so stored sidecars verify directly against <see cref="DictationHistoryEntry.OriginalText"/> (#5044).
    /// </summary>
    public static TranscriptTimingSidecar? ProjectSidecarToCleanedText(
        TranscriptTimingSidecar? rawSidecar,
        string? rawText,
        string? cleanedText,
        string? language = null)
    {
        if (rawSidecar is null || string.IsNullOrWhiteSpace(rawText) || string.IsNullOrWhiteSpace(cleanedText))
        {
            return null;
        }

        var validatedRaw = rawSidecar.ValidatedForText(rawText);
        if (validatedRaw is null)
        {
            return null;
        }

        if (string.Equals(rawText, cleanedText, StringComparison.Ordinal))
        {
            return validatedRaw;
        }

        var cleanTokens = Tokenize(cleanedText);
        if (cleanTokens.Count == 0)
        {
            return null;
        }

        var placed = PlaceCleanedTokens(
            rawText,
            validatedRaw.Spans,
            cleanedText,
            cleanTokens,
            validatedRaw.MediaEndMs,
            speakers: null);
        if (!placed.Succeeded || placed.Value is null || placed.Value.Count == 0)
        {
            return null;
        }

        var projectedSpans = new List<TranscriptTimingSpan>(placed.Value.Count);
        foreach (var unit in placed.Value)
        {
            if (unit.Utf16Start < 0 || unit.Utf16End <= unit.Utf16Start || unit.Utf16End > cleanedText.Length)
            {
                continue;
            }

            if (projectedSpans.Count > 0 && unit.Utf16Start < projectedSpans[^1].Utf16End)
            {
                continue;
            }

            var startMs = Math.Max(0, unit.StartMs);
            var endMs = Math.Max(startMs + 1, unit.EndMs);
            projectedSpans.Add(new TranscriptTimingSpan(
                unit.Utf16Start,
                unit.Utf16End,
                startMs,
                endMs,
                unit.Provenance,
                unit.TrackId,
                unit.EndEstimatedFromNextOnset ? true : null,
                unit.EstimatedEndAnchorStartMs));
        }

        if (projectedSpans.Count == 0)
        {
            return null;
        }

        var effectiveEnd = validatedRaw.MediaEndMs is > 0
            ? Math.Max(validatedRaw.MediaEndMs.Value, projectedSpans[^1].EndMs)
            : projectedSpans[^1].EndMs;
        var candidate = new TranscriptTimingSidecar(
            TranscriptTimingSidecar.CurrentVersion,
            TranscriptTimingSidecar.ComputeTextSha256(cleanedText),
            Math.Min(effectiveEnd, TranscriptTimingSidecar.MaxSupportedTimestampMs),
            projectedSpans);
        return candidate.ClampedToMediaEndMs(effectiveEnd).ValidatedForText(cleanedText);
    }

    public static SubtitleOutcome<SubtitleExportResult> Export(
        string? rawText,
        string? cleanedText,
        TranscriptTimingSidecar? sidecar,
        SubtitleTextMode mode,
        SubtitleFormat format,
        bool includeSpeakerNames = true,
        int? mediaEndMs = null,
        IReadOnlyList<SubtitleSpeakerSegment>? speakers = null,
        string? language = null)
    {
        _ = language;
        var preparedOutcome = PrepareUnits(rawText, cleanedText, sidecar, mode, mediaEndMs, speakers);
        if (!preparedOutcome.Succeeded || preparedOutcome.Value is null)
        {
            return SubtitleOutcome.Fail<SubtitleExportResult>(
                preparedOutcome.FailureReason ?? SubtitleUnavailableReason.MissingOrInvalidTiming);
        }

        var prepared = preparedOutcome.Value;
        var emitSpeakers = includeSpeakerNames && prepared.HasMultipleSpeakers;
        var cueOutcome = BuildCues(prepared.Units, emitSpeakers, prepared.BoundMs);
        if (!cueOutcome.Succeeded)
        {
            if (emitSpeakers)
            {
                var fallbackCues = BuildCues(prepared.Units, includeSpeakerNames: false, prepared.BoundMs);
                if (fallbackCues.Succeeded && fallbackCues.Value is { Count: > 0 })
                {
                    return SubtitleOutcome.Fail<SubtitleExportResult>(SubtitleUnavailableReason.SpeakerNamesPreventFit);
                }
            }

            return SubtitleOutcome.Fail<SubtitleExportResult>(
                cueOutcome.FailureReason ?? SubtitleUnavailableReason.MissingOrInvalidTiming);
        }

        var cues = cueOutcome.Value!;
        if (cues.Count == 0)
        {
            return SubtitleOutcome.Fail<SubtitleExportResult>(SubtitleUnavailableReason.EmptyTranscript);
        }

        var serialized = Serialize(cues, format);
        var bytes = Encoding.UTF8.GetBytes(serialized);
        return SubtitleOutcome.Ok(new SubtitleExportResult(
            format,
            cues,
            serialized,
            bytes,
            emitSpeakers,
            prepared.HasMultipleSpeakers));
    }

    private static SubtitleOutcome<PreparedUnits> PrepareUnits(
        string? rawText,
        string? cleanedText,
        TranscriptTimingSidecar? sidecar,
        SubtitleTextMode mode,
        int? mediaEndMs,
        IReadOnlyList<SubtitleSpeakerSegment>? speakers)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return SubtitleOutcome.Fail<PreparedUnits>(SubtitleUnavailableReason.EmptyTranscript);
        }

        var targetText = mode == SubtitleTextMode.Cleaned && !string.IsNullOrWhiteSpace(cleanedText)
            ? cleanedText
            : rawText;
        var targetTokens = Tokenize(targetText);
        if (!HasSpeechTokens(targetTokens))
        {
            return SubtitleOutcome.Fail<PreparedUnits>(SubtitleUnavailableReason.EmptyTranscript);
        }

        var validatedSidecar = sidecar?.ValidatedForText(rawText);
        if (validatedSidecar is null)
        {
            return SubtitleOutcome.Fail<PreparedUnits>(SubtitleUnavailableReason.MissingOrInvalidTiming);
        }

        var boundMs = mediaEndMs is > 0
            ? Math.Min(mediaEndMs.Value, TranscriptTimingSidecar.MaxSupportedTimestampMs)
            : validatedSidecar.MediaEndMs;

        var isExactRaw = string.Equals(targetText, rawText, StringComparison.Ordinal);
        var placement = isExactRaw
            ? PlaceExactRawTokens(targetText, targetTokens, validatedSidecar.Spans, boundMs, speakers)
            : PlaceCleanedTokens(rawText, validatedSidecar.Spans, targetText, targetTokens, boundMs, speakers);
        if (!placement.Succeeded || placement.Value is null || placement.Value.Count == 0)
        {
            return SubtitleOutcome.Fail<PreparedUnits>(
                placement.FailureReason ?? SubtitleUnavailableReason.MissingOrInvalidTiming);
        }

        var units = placement.Value;
        ApplyPauseClamping(units);
        AttachTrailingPunctuationAcrossPauses(units);
        if (boundMs is > 0)
        {
            units = ClampUnitsToMediaBounds(units, boundMs.Value);
        }

        if (units.Count == 0)
        {
            return SubtitleOutcome.Fail<PreparedUnits>(SubtitleUnavailableReason.EmptyTranscript);
        }

        var hasMultiSpeakers = DetectMultipleSpeakers(units);
        return SubtitleOutcome.Ok(new PreparedUnits(units, boundMs, hasMultiSpeakers));
    }

    private static SubtitleOutcome<List<TimedUnit>> PlaceExactRawTokens(
        string text,
        List<TextToken> rawTokens,
        IReadOnlyList<TranscriptTimingSpan> spans,
        int? boundMs,
        IReadOnlyList<SubtitleSpeakerSegment>? speakers)
    {
        var anchorRanges = new List<(int Start, int End)>(spans.Count);
        foreach (var span in spans)
        {
            anchorRanges.Add((span.Utf16Start, span.Utf16End));
        }

        var subdivided = SubdivideTokensAtAnchorBoundaries(rawTokens, text, anchorRanges);
        return ResolveTokensAgainstAnchors(subdivided, spans, boundMs, speakers, SubtitleUnavailableReason.MissingOrInvalidTiming);
    }

    private static SubtitleOutcome<List<TimedUnit>> PlaceCleanedTokens(
        string rawText,
        IReadOnlyList<TranscriptTimingSpan> rawSpans,
        string cleanedText,
        List<TextToken> cleanedTokens,
        int? boundMs,
        IReadOnlyList<SubtitleSpeakerSegment>? speakers)
    {
        if (rawSpans.Count == 0)
        {
            return SubtitleOutcome.Fail<List<TimedUnit>>(SubtitleUnavailableReason.CleanedTimingUnavailable);
        }

        var rawTokens = SubdivideSpaceFreeRuns(Tokenize(rawText), rawText);
        cleanedTokens = SubdivideSpaceFreeRuns(cleanedTokens, cleanedText);
        if (rawTokens.Count == 0 || cleanedTokens.Count == 0)
        {
            return SubtitleOutcome.Fail<List<TimedUnit>>(SubtitleUnavailableReason.EmptyTranscript);
        }

        var rawAnchorRanges = new List<(int Start, int End)>(rawSpans.Count);
        foreach (var span in rawSpans)
        {
            rawAnchorRanges.Add((span.Utf16Start, span.Utf16End));
        }

        var resolvedRaw = ResolveTokensAgainstAnchors(
            SubdivideTokensAtAnchorBoundaries(rawTokens, rawText, rawAnchorRanges),
            rawSpans,
            boundMs,
            speakers: null,
            SubtitleUnavailableReason.CleanedTimingUnavailable);
        if (!resolvedRaw.Succeeded || resolvedRaw.Value is null || resolvedRaw.Value.Count == 0)
        {
            return SubtitleOutcome.Fail<List<TimedUnit>>(SubtitleUnavailableReason.CleanedTimingUnavailable);
        }

        var rawUnits = resolvedRaw.Value;
        var alignedPairs = AlignWordKeys(rawUnits, cleanedTokens);

        var placed = new TimedUnit?[cleanedTokens.Count];
        var matchedCleanIndices = new List<int>();
        foreach (var (rawIdx, cleanIdx) in alignedPairs)
        {
            var r = rawUnits[rawIdx];
            var tok = cleanedTokens[cleanIdx];
            var (speakerKey, speakerName) = ResolveSpeakerForOffset(tok.Utf16Start, speakers);
            placed[cleanIdx] = new TimedUnit(
                tok.Text,
                tok.Utf16Start,
                tok.Utf16End,
                r.StartMs,
                r.EndMs,
                r.Provenance,
                r.TrackId,
                speakerKey,
                speakerName,
                tok.EndsSentence,
                tok.EndsClause,
                tok.AttachedToPrevious,
                IsPureTrailingPunctuation(tok.Text),
                r.EndEstimatedFromNextOnset,
                r.EstimatedEndAnchorStartMs);
            matchedCleanIndices.Add(cleanIdx);
        }

        if (matchedCleanIndices.Count == 0 && rawUnits.Count > 0)
        {
            // Entire cleaned slice was rewritten (for example number or synonym expansion): keep original duration bounds.
            var startMs = rawUnits[0].StartMs;
            var endMs = Math.Max(startMs + 1, rawUnits[^1].EndMs);
            return SubtitleOutcome.Ok(
                DistributeTokensAcrossInterval(cleanedTokens, startMs, endMs, TranscriptTimingProvenance.Estimated, speakers));
        }

        var minFloorMs = rawUnits[0].StartMs;
        var maxCeilMs = boundMs is > 0 ? Math.Min(boundMs.Value, rawUnits[^1].EndMs) : rawUnits[^1].EndMs;
        if (maxCeilMs <= minFloorMs)
        {
            maxCeilMs = minFloorMs + 1;
        }

        InterpolateUnmatchedTokens(cleanedTokens, placed, minFloorMs, maxCeilMs, speakers);

        var result = new List<TimedUnit>(placed.Length);
        foreach (var unit in placed)
        {
            if (unit is not null)
            {
                result.Add(unit);
            }
        }

        return SubtitleOutcome.Ok(result);
    }

    private static void InterpolateUnmatchedTokens(
        List<TextToken> tokens,
        TimedUnit?[] placed,
        int minFloorMs,
        int maxCeilMs,
        IReadOnlyList<SubtitleSpeakerSegment>? speakers)
    {
        var idx = 0;
        while (idx < placed.Length)
        {
            if (placed[idx] is not null)
            {
                idx++;
                continue;
            }

            var runStart = idx;
            while (idx < placed.Length && placed[idx] is null)
            {
                idx++;
            }

            var runEnd = idx;
            var windowStart = runStart > 0 && placed[runStart - 1] is { } left
                ? left.EndMs
                : minFloorMs;
            var windowEnd = runEnd < placed.Length && placed[runEnd] is { } right
                ? right.StartMs
                : maxCeilMs;
            if (windowEnd <= windowStart)
            {
                windowEnd = windowStart + Math.Max(1, runEnd - runStart);
                if (runStart > 0 && placed[runStart - 1] is { } prev && prev.EndMs > prev.StartMs)
                {
                    windowStart = Math.Min(prev.EndMs, Math.Max(prev.StartMs, windowStart - 1));
                    windowEnd = Math.Max(windowStart + 1, windowEnd);
                }
            }

            var slice = tokens.GetRange(runStart, runEnd - runStart);
            var distributed = DistributeTokensAcrossInterval(slice, windowStart, windowEnd, TranscriptTimingProvenance.Estimated, speakers);
            for (var k = 0; k < distributed.Count; k++)
            {
                placed[runStart + k] = distributed[k];
            }
        }
    }

    private static SubtitleOutcome<List<TimedUnit>> ResolveTokensAgainstAnchors(
        List<TextToken> tokens,
        IReadOnlyList<TranscriptTimingSpan> spans,
        int? boundMs,
        IReadOnlyList<SubtitleSpeakerSegment>? speakers,
        SubtitleUnavailableReason failureReason)
    {
        if (tokens.Count == 0)
        {
            return SubtitleOutcome.Ok<List<TimedUnit>>([]);
        }

        if (spans.Count == 0)
        {
            return SubtitleOutcome.Fail<List<TimedUnit>>(failureReason);
        }

        var units = new List<TimedUnit>(tokens.Count);
        var spanIndex = 0;

        // First assign tokens whose UTF-16 ranges overlap directly with each span, distributing
        // multi-word Segment spans evenly across the span's millisecond interval.
        var tokensBySpan = new Dictionary<int, List<TextToken>>();
        var unaligned = new List<int>();

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            while (spanIndex < spans.Count && spans[spanIndex].Utf16End <= token.Utf16Start)
            {
                spanIndex++;
            }

            var matchedIdx = -1;
            var probe = spanIndex;
            while (probe < spans.Count && spans[probe].Utf16Start < token.Utf16End)
            {
                if (spans[probe].Utf16End > token.Utf16Start)
                {
                    matchedIdx = probe;
                    break;
                }

                probe++;
            }

            if (matchedIdx < 0)
            {
                unaligned.Add(i);
                continue;
            }

            if (!tokensBySpan.TryGetValue(matchedIdx, out var bucket))
            {
                bucket = [];
                tokensBySpan[matchedIdx] = bucket;
            }

            bucket.Add(token);
        }

        if (tokensBySpan.Count == 0)
        {
            return SubtitleOutcome.Fail<List<TimedUnit>>(failureReason);
        }

        var tempPlaced = new TimedUnit?[tokens.Count];
        var tokenIndexLookup = new Dictionary<int, int>(tokens.Count);
        for (var i = 0; i < tokens.Count; i++)
        {
            tokenIndexLookup[tokens[i].Utf16Start] = i;
        }

        foreach (var (sIdx, spanTokens) in tokensBySpan)
        {
            var span = spans[sIdx];
            var startMs = span.StartMs;
            var endMs = boundMs is > 0 ? Math.Min(span.EndMs, boundMs.Value) : span.EndMs;
            if (endMs <= startMs)
            {
                endMs = startMs + 1;
            }

            if (spanTokens.Count == 1)
            {
                var tok = spanTokens[0];
                var (speakerKey, speakerName) = ResolveSpeakerForOffset(tok.Utf16Start, speakers);
                var idx = tokenIndexLookup[tok.Utf16Start];
                tempPlaced[idx] = new TimedUnit(
                    tok.Text,
                    tok.Utf16Start,
                    tok.Utf16End,
                    startMs,
                    endMs,
                    span.Provenance,
                    span.TrackId,
                    speakerKey,
                    speakerName,
                    tok.EndsSentence,
                    tok.EndsClause,
                    tok.AttachedToPrevious,
                    IsPureTrailingPunctuation(tok.Text),
                    span.EndEstimatedFromNextOnset == true,
                    span.EstimatedEndAnchorStartMs);
            }
            else
            {
                var distributed = DistributeTokensAcrossInterval(spanTokens, startMs, endMs, span.Provenance, speakers, span.TrackId);
                for (var k = 0; k < spanTokens.Count; k++)
                {
                    var idx = tokenIndexLookup[spanTokens[k].Utf16Start];
                    tempPlaced[idx] = distributed[k];
                }
            }
        }

        if (unaligned.Count > 0)
        {
            var minStart = spans[0].StartMs;
            var maxEnd = boundMs is > 0 ? Math.Min(boundMs.Value, spans[^1].EndMs) : spans[^1].EndMs;
            InterpolateUnmatchedTokens(tokens, tempPlaced, minStart, Math.Max(minStart + 1, maxEnd), speakers);
        }

        foreach (var item in tempPlaced)
        {
            if (item is not null)
            {
                units.Add(item);
            }
        }

        return units.Count > 0
            ? SubtitleOutcome.Ok(units)
            : SubtitleOutcome.Fail<List<TimedUnit>>(failureReason);
    }

    private static List<TimedUnit> DistributeTokensAcrossInterval(
        List<TextToken> tokens,
        int startMs,
        int endMs,
        TranscriptTimingProvenance provenance,
        IReadOnlyList<SubtitleSpeakerSegment>? speakers,
        byte? trackId = null)
    {
        var result = new List<TimedUnit>(tokens.Count);
        if (tokens.Count == 0)
        {
            return result;
        }

        var safeEnd = Math.Max(startMs + 1, endMs);
        var duration = safeEnd - startMs;
        var totalWeight = 0;
        foreach (var tok in tokens)
        {
            totalWeight += Math.Max(1, tok.NonWhitespaceCount);
        }

        var elapsedWeight = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            var weight = Math.Max(1, tok.NonWhitespaceCount);
            var unitStart = startMs + (int)((long)duration * elapsedWeight / totalWeight);
            elapsedWeight += weight;
            var unitEnd = i == tokens.Count - 1
                ? safeEnd
                : startMs + (int)((long)duration * elapsedWeight / totalWeight);
            if (unitEnd <= unitStart)
            {
                unitEnd = Math.Min(safeEnd, unitStart + 1);
            }

            if (result.Count > 0 && unitStart < result[^1].StartMs)
            {
                unitStart = result[^1].StartMs;
                unitEnd = Math.Max(unitStart + 1, unitEnd);
            }

            var (speakerKey, speakerName) = ResolveSpeakerForOffset(tok.Utf16Start, speakers);
            result.Add(new TimedUnit(
                tok.Text,
                tok.Utf16Start,
                tok.Utf16End,
                unitStart,
                unitEnd,
                provenance,
                trackId,
                speakerKey,
                speakerName,
                tok.EndsSentence,
                tok.EndsClause,
                tok.AttachedToPrevious,
                IsPureTrailingPunctuation(tok.Text)));
        }

        return result;
    }

    private static List<(int RawIdx, int CleanIdx)> AlignWordKeys(
        List<TimedUnit> rawUnits,
        List<TextToken> cleanTokens)
    {
        var rawKeys = new string[rawUnits.Count];
        for (var i = 0; i < rawUnits.Count; i++)
        {
            rawKeys[i] = NormalizeWordKey(rawUnits[i].Text);
        }

        var cleanKeys = new string[cleanTokens.Count];
        for (var i = 0; i < cleanTokens.Count; i++)
        {
            cleanKeys[i] = NormalizeWordKey(cleanTokens[i].Text);
        }

        return AlignKeyRange(rawKeys, 0, rawKeys.Length, cleanKeys, 0, cleanKeys.Length, depth: 0);
    }

    private static List<(int RawIdx, int CleanIdx)> AlignKeyRange(
        string[] rawKeys,
        int rawStart,
        int rawEnd,
        string[] cleanKeys,
        int cleanStart,
        int cleanEnd,
        int depth)
    {
        var rawLen = rawEnd - rawStart;
        var cleanLen = cleanEnd - cleanStart;
        if (rawLen <= 0 || cleanLen <= 0)
        {
            return [];
        }

        if ((long)rawLen * cleanLen <= 150_000)
        {
            return ExactLcsRange(rawKeys, rawStart, rawEnd, cleanKeys, cleanStart, cleanEnd);
        }

        if (depth < 16)
        {
            var anchors = FindUniqueBigramLisAnchors(rawKeys, rawStart, rawEnd, cleanKeys, cleanStart, cleanEnd);
            if (anchors.Count > 0)
            {
                var anchored = new List<(int, int)>();
                var rCursor = rawStart;
                var cCursor = cleanStart;
                foreach (var (ar, ac) in anchors)
                {
                    if (ar > rCursor && ac > cCursor)
                    {
                        anchored.AddRange(AlignKeyRange(rawKeys, rCursor, ar, cleanKeys, cCursor, ac, depth + 1));
                    }

                    anchored.Add((ar, ac));
                    rCursor = ar + 1;
                    cCursor = ac + 1;
                }

                if (rCursor < rawEnd && cCursor < cleanEnd)
                {
                    anchored.AddRange(AlignKeyRange(rawKeys, rCursor, rawEnd, cleanKeys, cCursor, cleanEnd, depth + 1));
                }

                return anchored;
            }
        }

        return WindowedLcsAlign(rawKeys, rawStart, rawEnd, cleanKeys, cleanStart, cleanEnd);
    }

    private static List<(int RawIdx, int CleanIdx)> ExactLcsRange(
        string[] rawKeys,
        int rawStart,
        int rawEnd,
        string[] cleanKeys,
        int cleanStart,
        int cleanEnd)
    {
        var rows = rawEnd - rawStart;
        var cols = cleanEnd - cleanStart;
        var dp = new int[rows + 1, cols + 1];
        for (var i = rows - 1; i >= 0; i--)
        {
            for (var j = cols - 1; j >= 0; j--)
            {
                dp[i, j] = string.Equals(rawKeys[rawStart + i], cleanKeys[cleanStart + j], StringComparison.Ordinal)
                    ? dp[i + 1, j + 1] + 1
                    : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }

        var pairs = new List<(int, int)>();
        var r = 0;
        var c = 0;
        while (r < rows && c < cols)
        {
            if (string.Equals(rawKeys[rawStart + r], cleanKeys[cleanStart + c], StringComparison.Ordinal))
            {
                pairs.Add((rawStart + r, cleanStart + c));
                r++;
                c++;
            }
            else if (dp[r + 1, c] >= dp[r, c + 1])
            {
                r++;
            }
            else
            {
                c++;
            }
        }

        return pairs;
    }

    private static List<(int RawIdx, int CleanIdx)> FindUniqueBigramLisAnchors(
        string[] rawKeys,
        int rawStart,
        int rawEnd,
        string[] cleanKeys,
        int cleanStart,
        int cleanEnd)
    {
        if (rawEnd - rawStart < 2 || cleanEnd - cleanStart < 2)
        {
            return [];
        }

        var rawUnique = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var r = rawStart; r < rawEnd - 1; r++)
        {
            var k0 = rawKeys[r];
            var k1 = rawKeys[r + 1];
            if (k0.Length == 0 || k1.Length == 0)
            {
                continue;
            }

            var key = string.Concat(k0, "\0", k1);
            rawUnique[key] = rawUnique.ContainsKey(key) ? -1 : r;
        }

        var cleanCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var c = cleanStart; c < cleanEnd - 1; c++)
        {
            var k0 = cleanKeys[c];
            var k1 = cleanKeys[c + 1];
            if (k0.Length == 0 || k1.Length == 0)
            {
                continue;
            }

            var key = string.Concat(k0, "\0", k1);
            cleanCounts[key] = cleanCounts.TryGetValue(key, out var count) ? count + 1 : 1;
        }

        var candidates = new List<(int RawIdx, int CleanIdx)>();
        for (var c = cleanStart; c < cleanEnd - 1; c++)
        {
            var k0 = cleanKeys[c];
            var k1 = cleanKeys[c + 1];
            if (k0.Length == 0 || k1.Length == 0)
            {
                continue;
            }

            var key = string.Concat(k0, "\0", k1);
            if (cleanCounts.TryGetValue(key, out var count) && count == 1
                && rawUnique.TryGetValue(key, out var r) && r >= 0)
            {
                candidates.Add((r, c));
            }
        }

        if (candidates.Count == 0)
        {
            return [];
        }

        var tailIndices = new List<int>(candidates.Count);
        var prevIndices = new int[candidates.Count];
        for (var i = 0; i < candidates.Count; i++)
        {
            var rVal = candidates[i].RawIdx;
            var lo = 0;
            var hi = tailIndices.Count;
            while (lo < hi)
            {
                var mid = lo + ((hi - lo) / 2);
                if (candidates[tailIndices[mid]].RawIdx < rVal)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            prevIndices[i] = lo > 0 ? tailIndices[lo - 1] : -1;
            if (lo == tailIndices.Count)
            {
                tailIndices.Add(i);
            }
            else
            {
                tailIndices[lo] = i;
            }
        }

        var lis = new List<(int RawIdx, int CleanIdx)>(tailIndices.Count);
        for (var idx = tailIndices[^1]; idx >= 0; idx = prevIndices[idx])
        {
            lis.Add(candidates[idx]);
        }

        lis.Reverse();
        return lis;
    }

    private static List<(int RawIdx, int CleanIdx)> WindowedLcsAlign(
        string[] rawKeys,
        int rawStart,
        int rawEnd,
        string[] cleanKeys,
        int cleanStart,
        int cleanEnd)
    {
        const int RawChunkSize = 160;
        const int CleanWindowSize = 320;
        var pairs = new List<(int, int)>();
        var rCursor = rawStart;
        var cCursor = cleanStart;

        while (rCursor < rawEnd && cCursor < cleanEnd)
        {
            var rWindowEnd = Math.Min(rawEnd, rCursor + RawChunkSize);
            var cWindowEnd = Math.Min(cleanEnd, cCursor + CleanWindowSize);
            var localMatches = ExactLcsRange(rawKeys, rCursor, rWindowEnd, cleanKeys, cCursor, cWindowEnd);

            if (localMatches.Count >= 2 || (localMatches.Count == 1 && localMatches[0].CleanIdx - cCursor <= 16))
            {
                pairs.AddRange(localMatches);
                rCursor = localMatches[^1].RawIdx + 1;
                cCursor = localMatches[^1].CleanIdx + 1;
            }
            else
            {
                rCursor = rWindowEnd;
            }
        }

        return pairs;
    }

    private static string NormalizeWordKey(string surface)
    {
        var start = 0;
        var end = surface.Length - 1;
        while (start <= end && IsOuterPunctuation(surface[start]))
        {
            start++;
        }

        while (end >= start && IsOuterPunctuation(surface[end]))
        {
            end--;
        }

        var core = start <= end ? surface[start..(end + 1)] : surface;
        return core.ToLowerInvariant().Normalize(NormalizationForm.FormC);
    }

    private static bool IsOuterPunctuation(char ch) =>
        char.IsPunctuation(ch) && ch is not ('#' or '%' or '@' or '&' or '$' or '+');

    private static void ApplyPauseClamping(List<TimedUnit> units)
    {
        for (var i = 0; i < units.Count - 1; i++)
        {
            var cur = units[i];
            var next = units[i + 1];
            if (cur.Provenance != TranscriptTimingProvenance.Word || !cur.EndEstimatedFromNextOnset)
            {
                continue;
            }

            var anchorStart = Math.Clamp(cur.EstimatedEndAnchorStartMs ?? cur.StartMs, cur.StartMs, cur.EndMs);
            var startGap = next.StartMs - anchorStart;
            var endGap = next.StartMs - cur.EndMs;
            if (startGap >= PauseBreakGapMs + ParakeetClampedWordMs
                && endGap <= 200
                && (cur.EndMs - anchorStart) > ParakeetClampedWordMs + PauseBreakGapMs)
            {
                var clampedEnd = Math.Min(cur.EndMs, anchorStart + ParakeetClampedWordMs);
                units[i] = cur with
                {
                    EndMs = Math.Max(cur.StartMs + 1, clampedEnd),
                    EndEstimatedFromNextOnset = false,
                    EstimatedEndAnchorStartMs = null,
                };
            }
        }
    }

    private static void AttachTrailingPunctuationAcrossPauses(List<TimedUnit> units)
    {
        for (var i = 1; i < units.Count; i++)
        {
            var prev = units[i - 1];
            var cur = units[i];
            if (!string.Equals(cur.SpeakerKey, prev.SpeakerKey, StringComparison.Ordinal)
                || !ContainsSpeechCharacter(prev.Text)
                || !IsPureTrailingPunctuation(cur.Text)
                || cur.StartMs - prev.EndMs < PauseBreakGapMs)
            {
                continue;
            }

            units[i] = cur with
            {
                StartMs = prev.StartMs,
                EndMs = prev.EndMs,
                Provenance = prev.Provenance,
                AttachedToPrevious = true,
                IsAttachedPunctuation = true,
            };
        }
    }

    private static List<TimedUnit> ClampUnitsToMediaBounds(List<TimedUnit> units, int mediaEndMs)
    {
        var clamped = new List<TimedUnit>(units.Count);
        foreach (var unit in units)
        {
            var s = Math.Clamp(unit.StartMs, 0, Math.Max(0, mediaEndMs - 1));
            var e = Math.Clamp(unit.EndMs, s + 1, mediaEndMs);
            if (s < mediaEndMs && e > s)
            {
                clamped.Add(unit with { StartMs = s, EndMs = e });
            }
        }

        return clamped;
    }

    private static SubtitleOutcome<List<SubtitleCue>> BuildCues(
        List<TimedUnit> units,
        bool includeSpeakerNames,
        int? mediaEndMs)
    {
        if (units.Count == 0)
        {
            return SubtitleOutcome.Ok<List<SubtitleCue>>([]);
        }

        // TWO PEOPLE MAY SPEAK AT ONCE, so each speaker's cues are timed alone and may share the screen with the
        // other's. Timed in one line they push each other later and later, until a cue lasts a millisecond.
        var bySpeaker = units.GroupBy(unit => unit.SpeakerKey, StringComparer.Ordinal).ToList();
        if (bySpeaker.Count > 1)
        {
            var all = new List<SubtitleCue>();
            foreach (var speaker in bySpeaker)
            {
                var own = BuildCues([.. speaker], includeSpeakerNames, mediaEndMs);
                if (!own.Succeeded || own.Value is null)
                {
                    return own;
                }

                all.AddRange(own.Value);
            }

            return SubtitleOutcome.Ok<List<SubtitleCue>>([.. all.OrderBy(cue => cue.StartMs)]);
        }

        var prefixTable = BuildSpeakerPrefixes(includeSpeakerNames ? units : []);
        var planned = new List<PlannedCue>();
        var cursor = 0;
        var floorMs = 0;

        while (cursor < units.Count)
        {
            var candidate = new List<TimedUnit> { units[cursor] };
            var firstStart = Math.Max(floorMs, units[cursor].StartMs);
            var maxEnd = units[cursor].EndMs;
            var bestEndIdx = cursor + 1;

            while (bestEndIdx < units.Count)
            {
                var next = units[bestEndIdx];
                var nextAttachedClosing = IsAttachedClosingPunctuation(next);
                if (!string.Equals(next.SpeakerKey, units[cursor].SpeakerKey, StringComparison.Ordinal))
                {
                    break;
                }

                if (!nextAttachedClosing && next.StartMs - maxEnd >= PauseBreakGapMs)
                {
                    break;
                }

                var curSpanEnd = Math.Max(firstStart + 1, maxEnd);
                var nextSpanEnd = Math.Max(curSpanEnd, next.EndMs);
                var elapsedBeforeNext = curSpanEnd - firstStart;

                if (!nextAttachedClosing
                    && EndsBoundaryThroughClosingPunctuation(units, bestEndIdx - 1, sentenceOnly: true)
                    && elapsedBeforeNext >= PreferredMinCueDurationMs)
                {
                    break;
                }

                if (!nextAttachedClosing
                    && nextSpanEnd - firstStart > PreferredMaxCueDurationMs
                    && elapsedBeforeNext >= 1)
                {
                    break;
                }

                var proposed = new List<TimedUnit>(candidate.Count + 1);
                proposed.AddRange(candidate);
                proposed.Add(next);
                var proposedText = JoinSpeechText(proposed);
                var limit = MaxLineLimitForSpeech(proposedText);
                var proposedPrefix = includeSpeakerNames
                    ? prefixTable.GetValueOrDefault(units[cursor].SpeakerKey)
                    : null;
                if (WrapTwoLines(proposedText, proposedPrefix, limit, allowCharacterBreak: false) is null)
                {
                    break;
                }

                candidate = proposed;
                maxEnd = Math.Max(maxEnd, next.EndMs);
                bestEndIdx++;
            }

            if (bestEndIdx < units.Count && IsAttachedClosingPunctuation(units[bestEndIdx]))
            {
                var backIdx = candidate.Count - 1;
                while (backIdx > 0 && candidate[backIdx].AttachedToPrevious)
                {
                    backIdx--;
                }

                if (backIdx > 0)
                {
                    candidate.RemoveRange(backIdx, candidate.Count - backIdx);
                    bestEndIdx = cursor + candidate.Count;
                }
            }

            if (bestEndIdx < units.Count && candidate.Count > 2)
            {
                var maxCandidateEnd = MaxEndMs(candidate);
                if (maxCandidateEnd - firstStart > PreferredMaxCueDurationMs / 2
                    && FindPreferredSplitIndex(candidate, firstStart) is { } splitIdx)
                {
                    candidate.RemoveRange(splitIdx, candidate.Count - splitIdx);
                    bestEndIdx = cursor + candidate.Count;
                }
            }

            var speechText = JoinSpeechText(candidate);
            var speakerPrefix = includeSpeakerNames
                ? prefixTable.GetValueOrDefault(units[cursor].SpeakerKey)
                : null;
            var pages = WrapIntoCuePages(speechText, speakerPrefix, MaxLinesPerCue);
            var rawStart = Math.Max(floorMs, MinStartMs(candidate));
            var rawEnd = MaxEndMs(candidate);
            if (mediaEndMs is > 0)
            {
                rawEnd = Math.Min(rawEnd, mediaEndMs.Value);
            }

            var nextStartCap = bestEndIdx < units.Count
                ? Math.Max(rawStart + 1, units[bestEndIdx].StartMs)
                : Math.Max(rawStart + 1, rawEnd);
            var chunkEnd = Math.Max(rawStart + 1, Math.Min(rawEnd, nextStartCap));
            if (mediaEndMs is > 0)
            {
                rawStart = Math.Min(rawStart, mediaEndMs.Value - 1);
                chunkEnd = Math.Clamp(chunkEnd, rawStart + 1, mediaEndMs.Value);
            }

            if (pages.Count == 1)
            {
                planned.Add(new PlannedCue(rawStart, chunkEnd, pages[0]));
            }
            else if (pages.Count > 1)
            {
                var duration = Math.Max(pages.Count, chunkEnd - rawStart);
                for (var p = 0; p < pages.Count; p++)
                {
                    var ps = rawStart + (int)((long)duration * p / pages.Count);
                    var pe = Math.Max(ps + 1, rawStart + (int)((long)duration * (p + 1) / pages.Count));
                    if (mediaEndMs is > 0)
                    {
                        pe = Math.Min(pe, mediaEndMs.Value);
                    }

                    if (pe > ps)
                    {
                        planned.Add(new PlannedCue(ps, pe, pages[p]));
                    }
                }
            }

            floorMs = chunkEnd;
            cursor = bestEndIdx;
        }

        if (planned.Count == 0)
        {
            return SubtitleOutcome.Ok<List<SubtitleCue>>([]);
        }

        var cues = FinalizeCueTimings(planned, mediaEndMs);
        ExtendShortCuesIntoSilence(cues, mediaEndMs);
        return SubtitleOutcome.Ok(cues);
    }

    private static List<SubtitleCue> FinalizeCueTimings(List<PlannedCue> planned, int? mediaEndMs)
    {
        var cues = new List<SubtitleCue>(planned.Count);
        var floor = 0;

        for (var i = 0; i < planned.Count; i++)
        {
            var item = planned[i];
            var start = Math.Max(floor, item.PreferredStartMs);
            var remainingAfter = planned.Count - 1 - i;
            var maxAllowedEnd = mediaEndMs is > 0
                ? mediaEndMs.Value - remainingAfter
                : int.MaxValue;
            if (mediaEndMs is > 0 && start >= maxAllowedEnd)
            {
                start = Math.Max(floor, maxAllowedEnd - 1);
            }

            var nextStartCap = i + 1 < planned.Count
                ? Math.Max(start + 1, planned[i + 1].PreferredStartMs)
                : maxAllowedEnd;
            var maxDurationEnd = start <= int.MaxValue - PreferredMaxCueDurationMs
                ? start + PreferredMaxCueDurationMs
                : int.MaxValue;
            var end = Math.Max(start + 1, Math.Min(item.PreferredEndMs, Math.Min(nextStartCap, Math.Min(maxAllowedEnd, maxDurationEnd))));
            cues.Add(new SubtitleCue(start, end, item.Lines));
            floor = end;
        }

        return cues;
    }

    private static void ExtendShortCuesIntoSilence(List<SubtitleCue> cues, int? mediaEndMs)
    {
        for (var i = 0; i < cues.Count; i++)
        {
            var cue = cues[i];
            var desiredEnd = cue.StartMs + PreferredMinCueDurationMs;
            if (cue.EndMs >= desiredEnd)
            {
                continue;
            }

            var maxSafeEnd = i + 1 < cues.Count
                ? cues[i + 1].StartMs
                : (mediaEndMs is > 0 ? mediaEndMs.Value : cue.EndMs);
            if (mediaEndMs is > 0)
            {
                maxSafeEnd = Math.Min(maxSafeEnd, mediaEndMs.Value);
            }

            var extended = Math.Min(desiredEnd, maxSafeEnd);
            if (extended > cue.EndMs)
            {
                cues[i] = cue with { EndMs = extended };
            }
        }
    }

    private static int? FindPreferredSplitIndex(List<TimedUnit> candidate, int startFloor)
    {
        for (var i = candidate.Count - 1; i >= 1; i--)
        {
            if (IsAttachedClosingPunctuation(candidate[i]))
            {
                continue;
            }

            if (EndsBoundaryThroughClosingPunctuation(candidate, i - 1, sentenceOnly: true)
                && candidate[i - 1].EndMs - startFloor >= PreferredMinCueDurationMs)
            {
                return i;
            }
        }

        for (var i = candidate.Count - 1; i >= 1; i--)
        {
            if (IsAttachedClosingPunctuation(candidate[i]))
            {
                continue;
            }

            if (EndsBoundaryThroughClosingPunctuation(candidate, i - 1, sentenceOnly: false)
                && candidate[i - 1].EndMs - startFloor >= PreferredMinCueDurationMs)
            {
                return i;
            }
        }

        return null;
    }

    private static Dictionary<string, string> BuildSpeakerPrefixes(List<TimedUnit> units)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var unit in units)
        {
            if (string.IsNullOrWhiteSpace(unit.SpeakerName) || map.ContainsKey(unit.SpeakerKey))
            {
                continue;
            }

            var compacted = CompactSpeakerName(unit.SpeakerName.Trim(), MaxLineGraphemes / 2);
            map[unit.SpeakerKey] = $"{compacted}: ";
        }

        return map;
    }

    private static string CompactSpeakerName(string name, int maxChars)
    {
        var graphemes = SplitGraphemes(name);
        if (graphemes.Count <= maxChars)
        {
            return name;
        }

        var prefixLen = Math.Max(1, maxChars - 1);
        return string.Concat(graphemes.GetRange(0, prefixLen)).TrimEnd() + "\u2026";
    }

    private static List<string[]> WrapIntoCuePages(string speech, string? prefix, int maxLinesPerPage)
    {
        var trimmed = speech.Trim();
        if (string.IsNullOrEmpty(trimmed) || maxLinesPerPage <= 0)
        {
            return [];
        }

        var limit = MaxLineLimitForSpeech(trimmed);
        var activePrefix = string.IsNullOrEmpty(prefix) ? null : prefix;

        if (maxLinesPerPage == MaxLinesPerCue
            && WrapTwoLines(trimmed, activePrefix, limit, allowCharacterBreak: true) is { } singlePage)
        {
            return [singlePage];
        }

        if (activePrefix is null)
        {
            var lines = WrapGraphemesGreedy(SplitGraphemes(trimmed), limit);
            var pages = new List<string[]>();
            for (var i = 0; i < lines.Count; i += maxLinesPerPage)
            {
                var count = Math.Min(maxLinesPerPage, lines.Count - i);
                pages.Add(lines.GetRange(i, count).ToArray());
            }

            return pages;
        }

        var prefixCount = SplitGraphemes(activePrefix).Count;
        var line0Budget = Math.Max(1, limit - prefixCount);
        var remaining = SplitGraphemes(trimmed);
        var attributedPages = new List<string[]>();
        while (remaining.Count > 0)
        {
            var (line0, rest) = SliceLineGraphemes(remaining, line0Budget);
            var pageLines = new List<string>(maxLinesPerPage) { activePrefix + line0 };
            remaining = rest;
            while (pageLines.Count < maxLinesPerPage && remaining.Count > 0)
            {
                var (nextLine, after) = SliceLineGraphemes(remaining, limit);
                if (!string.IsNullOrEmpty(nextLine))
                {
                    pageLines.Add(nextLine);
                }

                remaining = after;
            }

            attributedPages.Add([.. pageLines]);
        }

        return attributedPages;
    }

    private static string[]? WrapTwoLines(
        string speech,
        string? prefix,
        int limit,
        bool allowCharacterBreak)
    {
        var full = (prefix ?? string.Empty) + speech;
        var graphemes = SplitGraphemes(full);
        if (graphemes.Count <= limit)
        {
            return [full];
        }

        var prefixLen = prefix is null ? 0 : SplitGraphemes(prefix).Count;
        var minIndex = prefixLen < limit ? Math.Max(1, prefixLen + 1) : 1;
        var canCharBreak = allowCharacterBreak && !speech.Contains(' ', StringComparison.Ordinal);
        if (BestTwoLineSplit(graphemes, limit, minIndex, canCharBreak) is not { } split)
        {
            return null;
        }

        var line1 = string.Concat(graphemes.GetRange(0, split.LeftEnd)).Trim();
        var line2 = string.Concat(graphemes.GetRange(split.RightStart, graphemes.Count - split.RightStart)).Trim();
        if (string.IsNullOrEmpty(line1) || string.IsNullOrEmpty(line2))
        {
            return null;
        }

        if (SplitGraphemes(line1).Count > limit || SplitGraphemes(line2).Count > limit)
        {
            return null;
        }

        return [line1, line2];
    }

    private static (int LeftEnd, int RightStart)? BestTwoLineSplit(
        List<string> graphemes,
        int limit,
        int minIndex,
        bool allowCharacterBreak)
    {
        var total = graphemes.Count;
        var lo = Math.Max(minIndex, total - limit);
        var hi = Math.Min(limit, total - 1);
        if (lo > hi)
        {
            return null;
        }

        var midpoint = total / 2;
        var bestScore = int.MaxValue;
        (int LeftEnd, int RightStart)? best = null;

        for (var idx = lo; idx <= hi; idx++)
        {
            if (graphemes[idx] != " " && graphemes[idx - 1] != " ")
            {
                continue;
            }

            var leftEnd = graphemes[idx - 1] == " " ? idx - 1 : idx;
            var rightStart = graphemes[idx] == " " ? idx + 1 : idx;
            if (leftEnd > limit || (total - rightStart) > limit)
            {
                continue;
            }

            var penalty = Math.Abs(leftEnd - midpoint);
            if (leftEnd > 0 && graphemes[leftEnd - 1].Length == 1)
            {
                var prev = graphemes[leftEnd - 1][0];
                if (SentenceTerminators.Contains(prev))
                {
                    penalty -= 100;
                }
                else if (ClauseTerminators.Contains(prev))
                {
                    penalty -= 40;
                }
            }

            if (penalty < bestScore)
            {
                bestScore = penalty;
                best = (leftEnd, rightStart);
            }
        }

        if (best is not null)
        {
            return best;
        }

        var bestScriptScore = int.MaxValue;
        int? bestScriptIdx = null;
        for (var idx = lo; idx <= hi; idx++)
        {
            var prev = graphemes[idx - 1];
            var next = graphemes[idx];
            if (prev == " " || next == " ")
            {
                continue;
            }

            if (!IsSpaceFreeScriptCluster(prev) && !IsSpaceFreeScriptCluster(next))
            {
                continue;
            }

            var penalty = Math.Abs(idx - midpoint);
            if (next.Length == 1 && NoLineStartPunctuation.Contains(next[0]))
            {
                penalty += 500;
            }

            if (prev.Length == 1 && SentenceTerminators.Contains(prev[0]))
            {
                penalty -= 100;
            }
            else if (prev.Length == 1 && ClauseTerminators.Contains(prev[0]))
            {
                penalty -= 40;
            }

            if (penalty < bestScriptScore)
            {
                bestScriptScore = penalty;
                bestScriptIdx = idx;
            }
        }

        if (bestScriptIdx is { } scriptSplit)
        {
            return (scriptSplit, scriptSplit);
        }

        if (!allowCharacterBreak)
        {
            return null;
        }

        var balanced = Math.Clamp(midpoint, lo, hi);
        return (balanced, balanced);
    }

    private static List<string> WrapGraphemesGreedy(List<string> graphemes, int limit)
    {
        var remaining = graphemes;
        var lines = new List<string>();
        while (remaining.Count > 0)
        {
            var (line, rest) = SliceLineGraphemes(remaining, limit);
            if (!string.IsNullOrEmpty(line))
            {
                lines.Add(line);
            }

            remaining = rest;
        }

        return lines;
    }

    private static (string Line, List<string> Remainder) SliceLineGraphemes(List<string> graphemes, int budget)
    {
        var safeBudget = Math.Max(1, budget);
        if (graphemes.Count <= safeBudget)
        {
            return (string.Concat(graphemes).Trim(), []);
        }

        var cut = safeBudget;
        for (var i = safeBudget; i > 0; i--)
        {
            if (graphemes[i] == " " || graphemes[i - 1] == " ")
            {
                cut = i;
                break;
            }
        }

        var trimmedCut = cut;
        while (trimmedCut > 0 && graphemes[trimmedCut - 1] == " ")
        {
            trimmedCut--;
        }

        if (trimmedCut == 0)
        {
            trimmedCut = Math.Min(safeBudget, graphemes.Count);
        }

        var line = string.Concat(graphemes.GetRange(0, trimmedCut)).Trim();
        var restStart = trimmedCut;
        while (restStart < graphemes.Count && graphemes[restStart] == " ")
        {
            restStart++;
        }

        var rest = graphemes.GetRange(restStart, graphemes.Count - restStart);
        return (line, rest);
    }

    private static List<string> SplitGraphemes(string text)
    {
        var result = new List<string>(text.Length);
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            result.Add(enumerator.GetTextElement());
        }

        return result;
    }

    private static int MaxLineLimitForSpeech(string speech)
    {
        foreach (var rune in speech.EnumerateRunes())
        {
            if (IsCjkOrSpaceFreeRune(rune))
            {
                return MaxCjkLineGraphemes;
            }
        }

        return MaxLineGraphemes;
    }

    private static bool IsSpaceFreeScriptCluster(string cluster)
    {
        foreach (var rune in cluster.EnumerateRunes())
        {
            if (IsCjkOrSpaceFreeRune(rune))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCjkOrSpaceFreeRune(Rune rune)
    {
        var v = rune.Value;
        return (v >= 0x4E00 && v <= 0x9FFF)
            || (v >= 0x3400 && v <= 0x4DBF)
            || (v >= 0x3040 && v <= 0x309F)
            || (v >= 0x30A0 && v <= 0x30FF)
            || (v >= 0xAC00 && v <= 0xD7AF)
            || (v >= 0xF900 && v <= 0xFAFF)
            || (v >= 0x20000 && v <= 0x2FA1F)
            || (v >= 0x0E00 && v <= 0x0EFF)
            || (v >= 0x1000 && v <= 0x109F)
            || (v >= 0x1780 && v <= 0x17FF);
    }

    private static List<TextToken> Tokenize(string text)
    {
        var tokens = new List<TextToken>();
        var i = 0;
        var currentStart = -1;
        var attachedToPrevious = false;

        while (i < text.Length)
        {
            var ch = text[i];
            if (char.IsWhiteSpace(ch))
            {
                if (currentStart >= 0)
                {
                    AppendToken(text, currentStart, i, attachedToPrevious, tokens);
                    currentStart = -1;
                }

                attachedToPrevious = false;
                i++;
                continue;
            }

            if (currentStart < 0)
            {
                currentStart = i;
            }

            if (ch is '\u3002' or '\uFF01' or '\uFF1F')
            {
                var next = i + 1;
                while (next < text.Length && (text[next] is '\u3002' or '\uFF01' or '\uFF1F' || ClosingWrappers.Contains(text[next])))
                {
                    next++;
                }

                AppendToken(text, currentStart, next, attachedToPrevious, tokens);
                currentStart = -1;
                attachedToPrevious = next < text.Length && !char.IsWhiteSpace(text[next]);
                i = next;
                continue;
            }

            i++;
        }

        if (currentStart >= 0)
        {
            AppendToken(text, currentStart, text.Length, attachedToPrevious, tokens);
        }

        return tokens;
    }

    private static void AppendToken(
        string source,
        int start,
        int end,
        bool attachedToPrevious,
        List<TextToken> tokens)
    {
        if (end <= start)
        {
            return;
        }

        var clean = source[start..end];
        var isSpeech = ContainsSpeechCharacter(clean);
        var endsSentence = EndsWithTarget(clean, SentenceTerminators);
        var endsClause = endsSentence || EndsWithTarget(clean, ClauseTerminators);
        tokens.Add(new TextToken(
            clean,
            start,
            end,
            end - start,
            isSpeech,
            endsSentence,
            endsClause,
            attachedToPrevious));
    }

    private static List<TextToken> SubdivideTokensAtAnchorBoundaries(
        List<TextToken> tokens,
        string text,
        List<(int Start, int End)> anchorRanges)
    {
        if (tokens.Count == 0 || anchorRanges.Count == 0)
        {
            return tokens;
        }

        var cutSet = new SortedSet<int>();
        foreach (var (s, e) in anchorRanges)
        {
            cutSet.Add(s);
            cutSet.Add(e);
        }

        var cuts = new List<int>(cutSet);
        var result = new List<TextToken>(tokens.Count);
        var cutCursor = 0;

        foreach (var token in tokens)
        {
            while (cutCursor < cuts.Count && cuts[cutCursor] <= token.Utf16Start)
            {
                cutCursor++;
            }

            var boundaries = new List<int> { token.Utf16Start };
            var probe = cutCursor;
            while (probe < cuts.Count && cuts[probe] < token.Utf16End)
            {
                var aligned = AlignToTextElementBoundary(text, cuts[probe]);
                if (aligned > boundaries[^1] && aligned < token.Utf16End)
                {
                    boundaries.Add(aligned);
                }

                probe++;
            }

            boundaries.Add(token.Utf16End);
            if (boundaries.Count <= 2)
            {
                result.Add(token);
                continue;
            }

            for (var p = 0; p < boundaries.Count - 1; p++)
            {
                AppendToken(
                    text,
                    boundaries[p],
                    boundaries[p + 1],
                    p > 0 || token.AttachedToPrevious,
                    result);
            }
        }

        return result;
    }

    private static List<TextToken> SubdivideSpaceFreeRuns(List<TextToken> tokens, string sourceText)
    {
        if (tokens.Count == 0)
        {
            return tokens;
        }

        var result = new List<TextToken>(tokens.Count);
        foreach (var token in tokens)
        {
            if (!IsSpaceFreeScriptCluster(token.Text))
            {
                result.Add(token);
                continue;
            }

            AppendSpaceFreeSubTokens(sourceText, token, result);
        }

        return result;
    }

    private static void AppendSpaceFreeSubTokens(
        string sourceText,
        TextToken token,
        List<TextToken> output)
    {
        var slice = token.Text;
        var baseOffset = token.Utf16Start;
        var elementIndices = StringInfo.ParseCombiningCharacters(slice);
        if (elementIndices.Length <= 1)
        {
            output.Add(token);
            return;
        }

        var emittedCount = 0;
        var i = 0;
        while (i < elementIndices.Length)
        {
            var segStart = elementIndices[i];
            var nextElemIdx = i + 1;
            var elemEnd = nextElemIdx < elementIndices.Length ? elementIndices[nextElemIdx] : slice.Length;
            var firstCluster = slice[segStart..elemEnd];

            if (!IsSpaceFreeScriptCluster(firstCluster) && !IsInlineClosingCluster(firstCluster))
            {
                while (nextElemIdx < elementIndices.Length)
                {
                    var probeStart = elementIndices[nextElemIdx];
                    var probeEnd = nextElemIdx + 1 < elementIndices.Length
                        ? elementIndices[nextElemIdx + 1]
                        : slice.Length;
                    var probe = slice[probeStart..probeEnd];
                    if (IsSpaceFreeScriptCluster(probe) || IsInlineClosingCluster(probe))
                    {
                        break;
                    }

                    elemEnd = probeEnd;
                    nextElemIdx++;
                }
            }

            while (nextElemIdx < elementIndices.Length)
            {
                var punctStart = elementIndices[nextElemIdx];
                var punctEnd = nextElemIdx + 1 < elementIndices.Length
                    ? elementIndices[nextElemIdx + 1]
                    : slice.Length;
                if (!IsInlineClosingCluster(slice[punctStart..punctEnd]))
                {
                    break;
                }

                elemEnd = punctEnd;
                nextElemIdx++;
            }

            AppendToken(
                sourceText,
                baseOffset + segStart,
                baseOffset + elemEnd,
                attachedToPrevious: emittedCount > 0 || token.AttachedToPrevious,
                output);
            emittedCount++;
            i = nextElemIdx;
        }
    }

    private static bool IsInlineClosingCluster(string cluster)
    {
        if (string.IsNullOrEmpty(cluster) || ContainsSpeechCharacter(cluster))
        {
            return false;
        }

        foreach (var ch in cluster)
        {
            if (!SentenceTerminators.Contains(ch)
                && !ClauseTerminators.Contains(ch)
                && !ClosingWrappers.Contains(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static int AlignToTextElementBoundary(string text, int utf16Offset)
    {
        var clamped = Math.Clamp(utf16Offset, 0, text.Length);
        if (clamped == 0 || clamped == text.Length)
        {
            return clamped;
        }

        if (char.IsLowSurrogate(text[clamped]) && char.IsHighSurrogate(text[clamped - 1]))
        {
            return clamped - 1;
        }

        return clamped;
    }

    private static bool ContainsSpeechCharacter(string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune) || IsCjkOrSpaceFreeRune(rune))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasSpeechTokens(List<TextToken> tokens)
    {
        foreach (var token in tokens)
        {
            if (token.IsSpeech)
            {
                return true;
            }
        }

        return false;
    }

    private static bool EndsWithTarget(string token, HashSet<char> targets)
    {
        for (var i = token.Length - 1; i >= 0; i--)
        {
            var ch = token[i];
            if (ClosingWrappers.Contains(ch))
            {
                continue;
            }

            return targets.Contains(ch);
        }

        return false;
    }

    private static bool IsPureTrailingPunctuation(string text)
    {
        if (string.IsNullOrEmpty(text) || ContainsSpeechCharacter(text))
        {
            return false;
        }

        var sawNonSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                continue;
            }

            sawNonSpace = true;
            if (!SentenceTerminators.Contains(ch)
                && !ClauseTerminators.Contains(ch)
                && !ClosingWrappers.Contains(ch)
                && ch is not ('\uFF1A' or '\u203A'))
            {
                return false;
            }
        }

        return sawNonSpace;
    }

    private static bool IsAttachedClosingPunctuation(TimedUnit unit) =>
        (unit.AttachedToPrevious || unit.IsAttachedPunctuation) && IsPureTrailingPunctuation(unit.Text);

    private static bool EndsBoundaryThroughClosingPunctuation(List<TimedUnit> units, int idx, bool sentenceOnly)
    {
        while (idx >= 0)
        {
            var matched = sentenceOnly ? units[idx].EndsSentence : units[idx].EndsClause;
            if (matched)
            {
                return true;
            }

            if (!IsAttachedClosingPunctuation(units[idx]))
            {
                return false;
            }

            idx--;
        }

        return false;
    }

    private static string JoinSpeechText(List<TimedUnit> units)
    {
        var builder = new StringBuilder();
        foreach (var unit in units)
        {
            if (builder.Length > 0 && !unit.AttachedToPrevious)
            {
                builder.Append(' ');
            }

            builder.Append(unit.Text);
        }

        return builder.ToString();
    }

    private static int MinStartMs(List<TimedUnit> units)
    {
        var min = int.MaxValue;
        foreach (var u in units)
        {
            if (u.StartMs < min)
            {
                min = u.StartMs;
            }
        }

        return min;
    }

    private static int MaxEndMs(List<TimedUnit> units)
    {
        var max = int.MinValue;
        foreach (var u in units)
        {
            if (u.EndMs > max)
            {
                max = u.EndMs;
            }
        }

        return max;
    }

    private static (string SpeakerKey, string? SpeakerName) ResolveSpeakerForOffset(
        int utf16Offset,
        IReadOnlyList<SubtitleSpeakerSegment>? speakers)
    {
        if (speakers is not null)
        {
            foreach (var segment in speakers)
            {
                if (utf16Offset >= segment.Utf16Start && utf16Offset < segment.Utf16End)
                {
                    var key = string.IsNullOrWhiteSpace(segment.SpeakerKey) ? "single" : segment.SpeakerKey;
                    var name = string.IsNullOrWhiteSpace(segment.SpeakerName) ? null : segment.SpeakerName.Trim();
                    return (key, name);
                }
            }
        }

        return ("single", null);
    }

    private static bool DetectMultipleSpeakers(List<TimedUnit> units)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var unit in units)
        {
            if (!string.IsNullOrWhiteSpace(unit.SpeakerName))
            {
                seen.Add(unit.SpeakerKey);
                if (seen.Count > 1)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string Serialize(List<SubtitleCue> cues, SubtitleFormat format)
    {
        var builder = new StringBuilder(cues.Count * 64);
        if (format == SubtitleFormat.Vtt)
        {
            builder.Append("WEBVTT\n\n");
        }

        for (var i = 0; i < cues.Count; i++)
        {
            if (i > 0)
            {
                builder.Append('\n');
            }

            var cue = cues[i];
            builder.Append((i + 1).ToString(CultureInfo.InvariantCulture)).Append('\n');
            builder.Append(FormatTimestamp(cue.StartMs, format))
                .Append(" --> ")
                .Append(FormatTimestamp(cue.EndMs, format))
                .Append('\n');

            for (var lineIdx = 0; lineIdx < cue.Lines.Count; lineIdx++)
            {
                var safe = SanitizePayloadLine(cue.Lines[lineIdx]);
                var escaped = format == SubtitleFormat.Vtt ? EscapeWebVtt(safe) : EscapeSrt(safe);
                builder.Append(escaped).Append('\n');
            }
        }

        return builder.ToString();
    }

    private static string FormatTimestamp(int ms, SubtitleFormat format)
    {
        var clamped = Math.Clamp(ms, 0, TranscriptTimingSidecar.MaxSupportedTimestampMs);
        var millis = clamped % 1000;
        var totalSeconds = clamped / 1000;
        var secs = totalSeconds % 60;
        var mins = (totalSeconds / 60) % 60;
        var hours = totalSeconds / 3600;
        var separator = format == SubtitleFormat.Srt ? ',' : '.';
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0:D2}:{1:D2}:{2:D2}{3}{4:D3}",
            hours,
            mins,
            secs,
            separator,
            millis);
    }

    private static string SanitizePayloadLine(string line) =>
        line.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ');

    private static string EscapeWebVtt(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);

    private static string EscapeSrt(string text) =>
        text.Replace("-->", "- ->", StringComparison.Ordinal)
            .Replace("<", "<\u200B", StringComparison.Ordinal)
            .Replace("{", "{\u200B", StringComparison.Ordinal);

    private static string SanitizeFileNameStem(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var platformInvalid = Path.GetInvalidFileNameChars();
        var buffer = new char[raw.Length];
        var len = 0;
        var lastSpace = true;
        foreach (var ch in raw)
        {
            var isBad = ch < ' '
                || Array.IndexOf(platformInvalid, ch) >= 0
                || Array.IndexOf(AdditionalWindowsInvalidChars, ch) >= 0;
            if (isBad || char.IsWhiteSpace(ch))
            {
                if (!lastSpace)
                {
                    buffer[len++] = ' ';
                    lastSpace = true;
                }

                continue;
            }

            buffer[len++] = ch;
            lastSpace = false;
        }

        var trimmed = new string(buffer, 0, len).Trim(' ', '.');
        return string.IsNullOrWhiteSpace(trimmed) ? fallback : trimmed;
    }

    private sealed record PreparedUnits(List<TimedUnit> Units, int? BoundMs, bool HasMultipleSpeakers);

    private sealed record PlannedCue(int PreferredStartMs, int PreferredEndMs, string[] Lines);

    private sealed record TextToken(
        string Text,
        int Utf16Start,
        int Utf16End,
        int NonWhitespaceCount,
        bool IsSpeech,
        bool EndsSentence,
        bool EndsClause,
        bool AttachedToPrevious);

    private sealed record TimedUnit(
        string Text,
        int Utf16Start,
        int Utf16End,
        int StartMs,
        int EndMs,
        TranscriptTimingProvenance Provenance,
        byte? TrackId,
        string SpeakerKey,
        string? SpeakerName,
        bool EndsSentence,
        bool EndsClause,
        bool AttachedToPrevious,
        bool IsAttachedPunctuation,
        bool EndEstimatedFromNextOnset = false,
        int? EstimatedEndAnchorStartMs = null);
}
