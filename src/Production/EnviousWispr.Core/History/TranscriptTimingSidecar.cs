using System.Security.Cryptography;
using System.Text;

namespace EnviousWispr.Core.History;

/// <summary>Origin of a timed subtitle alignment span (#5044).</summary>
public enum TranscriptTimingProvenance
{
    /// <summary>Timed directly from ASR word/subword tokens.</summary>
    Word,

    /// <summary>Timed from an ASR segment or audio chunk interval.</summary>
    Segment,

    /// <summary>Derived by interpolating between neighboring timed anchors.</summary>
    Estimated,
}

/// <summary>Millisecond alignment binding a UTF-16 slice of transcript text to media timestamps.</summary>
public sealed record TranscriptTimingSpan(
    int Utf16Start,
    int Utf16End,
    int StartMs,
    int EndMs,
    TranscriptTimingProvenance Provenance,
    byte? TrackId = null,
    bool? EndEstimatedFromNextOnset = null,
    int? EstimatedEndAnchorStartMs = null);

/// <summary>
/// Versioned timing sidecar persisted under <c>transcripts/.timings/&lt;entryId&gt;.json</c> so SRT
/// and WebVTT export preserves word/segment synchronization without altering the History row schema (#5044).
/// </summary>
public sealed record TranscriptTimingSidecar(
    int Version,
    string TextSha256,
    int? MediaEndMs,
    IReadOnlyList<TranscriptTimingSpan> Spans)
{
    public const int CurrentVersion = 1;

    /// <summary>Maximum 2-digit hour timestamp (<c>99:59:59.999</c>) allowed by SRT/WebVTT (#5044).</summary>
    public const int MaxSupportedTimestampMs = 359_999_999;

    public static string ComputeTextSha256(string rawText)
    {
        ArgumentNullException.ThrowIfNull(rawText);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(rawText));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>Validates version, SHA-256 binding, ordered non-overlapping UTF-16 spans, and media bounds.</summary>
    public TranscriptTimingSidecar? ValidatedForText(string? rawText)
    {
        if (string.IsNullOrEmpty(rawText) || Version != CurrentVersion || Spans is null || Spans.Count == 0)
        {
            return null;
        }

        if (!string.Equals(TextSha256, ComputeTextSha256(rawText), StringComparison.Ordinal))
        {
            return null;
        }

        if (MediaEndMs is { } limit && (limit <= 0 || limit > MaxSupportedTimestampMs))
        {
            return null;
        }

        var textLength = rawText.Length;
        var cursor = 0;
        foreach (var span in Spans)
        {
            if (span is null
                || span.Utf16Start < cursor
                || span.Utf16Start >= span.Utf16End
                || span.Utf16End > textLength
                || span.StartMs < 0
                || span.EndMs <= span.StartMs
                || span.EndMs > MaxSupportedTimestampMs)
            {
                return null;
            }

            if (MediaEndMs is { } mediaLimit && span.EndMs > mediaLimit)
            {
                return null;
            }

            cursor = span.Utf16End;
        }

        return this;
    }

    /// <summary>Clamps spans against a positive media duration ceiling while preserving valid bounds.</summary>
    public TranscriptTimingSidecar ClampedToMediaEndMs(int? limitMs)
    {
        if (limitMs is not > 0 || Spans is null || Spans.Count == 0)
        {
            return this;
        }

        var effectiveLimit = Math.Min(limitMs.Value, MaxSupportedTimestampMs);
        var clamped = new List<TranscriptTimingSpan>(Spans.Count);
        foreach (var span in Spans)
        {
            if (span.StartMs < 0 || span.StartMs >= effectiveLimit)
            {
                continue;
            }

            var endMs = Math.Min(span.EndMs, effectiveLimit);
            if (endMs <= span.StartMs)
            {
                continue;
            }

            int? clampedAnchor = span.EndEstimatedFromNextOnset == true && span.EstimatedEndAnchorStartMs is { } anchor
                ? Math.Clamp(anchor, span.StartMs, endMs)
                : null;
            clamped.Add(span with { EndMs = endMs, EstimatedEndAnchorStartMs = clampedAnchor });
        }

        return clamped.Count == 0
            ? this
            : this with { MediaEndMs = effectiveLimit, Spans = clamped };
    }
}

/// <summary>Durable companion store for <see cref="TranscriptTimingSidecar"/> metadata.</summary>
public interface ITranscriptTimingStore
{
    bool HasSidecar(Guid entryId);

    Task<TranscriptTimingSidecar?> LoadAsync(
        Guid entryId,
        string expectedText,
        CancellationToken cancellationToken = default);

    Task SaveAsync(
        Guid entryId,
        TranscriptTimingSidecar sidecar,
        CancellationToken cancellationToken = default);

    void Delete(Guid entryId);

    void DeleteBatch(IEnumerable<Guid> entryIds);

    void DeleteAll();
}
