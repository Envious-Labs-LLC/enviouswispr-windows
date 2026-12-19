using System.Text;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Pipeline;

/// <summary>One sentence/paragraph-aligned chunk and the separator that followed it in the source transcript.</summary>
public sealed record FilePolishChunk(string Text, string TrailingSeparator);

/// <summary>Combined AI Polish post-pass output for a completed file transcription.</summary>
public sealed record FileTranscriptionPolishOutcome(
    string DisplayText,
    string OriginalText,
    bool WasPolished,
    string? FallbackReason = null,
    string? ProviderId = null,
    string? ModelId = null);

/// <summary>
/// Chunked post-processing AI Polish runner for Transcribe a File: respects sentence/paragraph boundaries,
/// enforces <see cref="PolishOutputGuard"/> per chunk, and falls back deterministically without losing words.
/// </summary>
public sealed class FileTranscriptionPolishPostProcessor
{
    public const int DefaultLocalChunkWordLimit = 300;
    public const int DefaultCloudChunkWordLimit = 500;
    public static readonly TimeSpan DefaultPerChunkTimeout = TimeSpan.FromSeconds(45);

    private readonly PolishExecutor _polishExecutor;
    private readonly DeterministicTextPipeline? _deterministicPipeline;

    public FileTranscriptionPolishPostProcessor(
        PolishExecutor polishExecutor,
        DeterministicTextPipeline? deterministicPipeline = null)
    {
        ArgumentNullException.ThrowIfNull(polishExecutor);
        _polishExecutor = polishExecutor;
        _deterministicPipeline = deterministicPipeline;
    }

    public static int ChunkWordLimitForSetup(PolishSetup? setup)
    {
        if (setup is null || !setup.UsesLocalRuntime)
        {
            return DefaultCloudChunkWordLimit;
        }

        if (string.Equals(setup.Provider.ProviderId, "eg-one", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(setup.ModelId) &&
            EgOneModelCatalog.TryNormalize(setup.ModelId, out var normalizedModelId))
        {
            return normalizedModelId switch
            {
                EgOneModelCatalog.MicroId => 200,
                EgOneModelCatalog.MiniId => 500,
                _ => DefaultLocalChunkWordLimit,
            };
        }

        return DefaultLocalChunkWordLimit;
    }

    public static IReadOnlyList<FilePolishChunk> SplitIntoChunks(
        string text,
        int maxWordsPerChunk = DefaultCloudChunkWordLimit)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var wordLimit = Math.Max(1, maxWordsPerChunk);
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        var paragraphs = SplitParagraphs(normalized);
        var chunks = new List<FilePolishChunk>();

        for (var pIndex = 0; pIndex < paragraphs.Count; pIndex++)
        {
            var paragraph = paragraphs[pIndex];
            var isLastParagraph = pIndex == paragraphs.Count - 1;
            var paragraphSeparator = isLastParagraph ? string.Empty : "\n\n";
            var sentences = SplitSentences(paragraph);
            var packed = PackUnitsIntoChunks(sentences, wordLimit);

            for (var cIndex = 0; cIndex < packed.Count; cIndex++)
            {
                var isLastInParagraph = cIndex == packed.Count - 1;
                var separator = isLastInParagraph ? paragraphSeparator : " ";
                chunks.Add(new FilePolishChunk(packed[cIndex], separator));
            }
        }

        return chunks;
    }

    public async Task<FileTranscriptionPolishOutcome> PolishAsync(
        string deterministicText,
        string? detectedLanguage,
        PolishSetup? setup,
        DeterministicTextRequest? deterministicContext = null,
        TimeSpan? perChunkTimeout = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(deterministicText) || setup is null)
        {
            return new FileTranscriptionPolishOutcome(deterministicText, deterministicText, WasPolished: false);
        }

        var wordLimit = ChunkWordLimitForSetup(setup);
        var chunks = SplitIntoChunks(deterministicText, wordLimit);
        if (chunks.Count == 0)
        {
            return new FileTranscriptionPolishOutcome(deterministicText, deterministicText, WasPolished: false);
        }

        var chunkTimeout = perChunkTimeout is { Ticks: > 0 } customTimeout
            ? customTimeout
            : DefaultPerChunkTimeout;
        var builder = new StringBuilder(deterministicText.Length + 64);
        var polishedChunkCount = 0;
        var fallbackCount = 0;
        string? failureReason = null;
        var abortRemainingChunks = false;

        for (var i = 0; i < chunks.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunk = chunks[i];
            if (abortRemainingChunks)
            {
                builder.Append(chunk.Text);
                builder.Append(chunk.TrailingSeparator);
                fallbackCount++;
                continue;
            }

            var chunkResult = await PolishSingleChunkAsync(
                chunk.Text,
                detectedLanguage,
                setup,
                deterministicContext,
                chunkTimeout,
                cancellationToken).ConfigureAwait(false);

            builder.Append(chunkResult.Text);
            builder.Append(chunk.TrailingSeparator);
            if (chunkResult.Succeeded)
            {
                polishedChunkCount++;
            }
            else
            {
                fallbackCount++;
                failureReason ??= chunkResult.Reason;
                if (chunkResult.TerminalFailure)
                {
                    abortRemainingChunks = true;
                }
            }
        }

        var combined = builder.ToString().Trim();
        if (polishedChunkCount == 0 || string.IsNullOrWhiteSpace(combined))
        {
            return new FileTranscriptionPolishOutcome(
                deterministicText,
                deterministicText,
                WasPolished: false,
                FallbackReason: failureReason ?? "AI Polish could not run, so your original transcript was kept.");
        }

        var partialNotice = fallbackCount > 0
            ? "Some sections could not be polished and keep their original wording."
            : null;
        if (string.Equals(combined, deterministicText.Trim(), StringComparison.Ordinal))
        {
            return new FileTranscriptionPolishOutcome(
                deterministicText,
                deterministicText,
                WasPolished: false,
                FallbackReason: partialNotice);
        }

        return new FileTranscriptionPolishOutcome(
            combined,
            deterministicText,
            WasPolished: true,
            FallbackReason: partialNotice,
            ProviderId: setup.Provider.ProviderId,
            ModelId: setup.ModelId);
    }

    private async Task<ChunkPolishAttempt> PolishSingleChunkAsync(
        string chunkText,
        string? detectedLanguage,
        PolishSetup setup,
        DeterministicTextRequest? deterministicContext,
        TimeSpan chunkTimeout,
        CancellationToken callerCancellationToken)
    {
        var sessionId = deterministicContext?.Transcript.SessionId ?? DictationSessionId.Create();
        var input = new ProcessedText(sessionId, chunkText);
        using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(callerCancellationToken);
        chunkCts.CancelAfter(chunkTimeout);

        PolishResult? polishResult;
        try
        {
            polishResult = await _polishExecutor
                .TryPolishAsync(setup, input, detectedLanguage, chunkCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerCancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new ChunkPolishAttempt(
                chunkText,
                Succeeded: false,
                Reason: "AI Polish timed out, so your original transcript was kept.",
                TerminalFailure: false);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return new ChunkPolishAttempt(
                chunkText,
                Succeeded: false,
                Reason: "AI Polish encountered an error, so your original transcript was kept.",
                TerminalFailure: false);
        }

        if (polishResult is null)
        {
            return new ChunkPolishAttempt(
                chunkText,
                Succeeded: false,
                Reason: "AI Polish could not run, so your original transcript was kept.",
                TerminalFailure: true);
        }

        if (polishResult.UsedFallback ||
            polishResult.Status != PolishAttemptStatus.Polished ||
            string.IsNullOrWhiteSpace(polishResult.Output.Text))
        {
            var reason = DescribeAttemptFailure(polishResult);
            var isTerminal = IsTerminalPolishFailure(polishResult);
            return new ChunkPolishAttempt(chunkText, Succeeded: false, reason, isTerminal);
        }

        var review = PolishOutputGuard.Review(
            chunkText,
            polishResult.Output.Text,
            inferQuestionFromOpening: true,
            isTranslation: false);
        if (review.Verdict != PolishOutputVerdict.Accepted || string.IsNullOrWhiteSpace(review.Text))
        {
            return new ChunkPolishAttempt(
                chunkText,
                Succeeded: false,
                Reason: "AI Polish response was skipped by the safety check, keeping your original transcript.",
                TerminalFailure: false);
        }

        var finalChunkText = review.Text.Trim();
        if (_deterministicPipeline is not null && deterministicContext is not null)
        {
            var chunkRequest = deterministicContext with
            {
                Options = deterministicContext.Options with { CasualModeEnabled = false },
                Transcript = deterministicContext.Transcript with
                {
                    SessionId = sessionId,
                    Text = chunkText,
                    DetectedLanguage = detectedLanguage ?? deterministicContext.Transcript.DetectedLanguage,
                },
            };
            var deterministicSeed = new DeterministicTextResult(
                input,
                [],
                IsDegraded: false)
            {
                DeterministicText = chunkText,
            };
            var applied = await _deterministicPipeline
                .ApplyPolishedTextAsync(chunkRequest, deterministicSeed, finalChunkText, callerCancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(applied.Output.Text))
            {
                finalChunkText = applied.Output.Text.Trim();
            }
        }

        return new ChunkPolishAttempt(finalChunkText, Succeeded: true, Reason: null, TerminalFailure: false);
    }

    private static string DescribeAttemptFailure(PolishResult result)
    {
        if (result.Status == PolishAttemptStatus.TimedOut || result.Error?.Code == AppErrorCode.PolishTimedOut)
        {
            return "AI Polish timed out, so your original transcript was kept.";
        }

        return result.Error?.Code switch
        {
            AppErrorCode.PolishCredentialMissing or AppErrorCode.PolishCredentialUnreadable =>
                "AI Polish credentials are missing, so your original transcript was kept.",
            AppErrorCode.PolishApiKeyRejected or AppErrorCode.PolishAccessDenied =>
                "AI Polish rejected the current credentials, so your original transcript was kept.",
            AppErrorCode.PolishModelUnavailable or AppErrorCode.PolishEndpointInvalid or AppErrorCode.PolishRemoteModelDisallowed =>
                "The selected AI Polish model is unavailable right now, so your original transcript was kept.",
            AppErrorCode.PolishQuotaExceeded or AppErrorCode.PolishRateLimited =>
                "AI Polish hit a provider usage limit, so your original transcript was kept.",
            _ => "AI Polish could not run, so your original transcript was kept.",
        };
    }

    private static bool IsTerminalPolishFailure(PolishResult result) =>
        result.Error?.Code is AppErrorCode.PolishCredentialMissing
            or AppErrorCode.PolishCredentialUnreadable
            or AppErrorCode.PolishApiKeyRejected
            or AppErrorCode.PolishAccessDenied
            or AppErrorCode.PolishModelUnavailable
            or AppErrorCode.PolishEndpointInvalid
            or AppErrorCode.PolishRemoteModelDisallowed
            or AppErrorCode.PolishProviderUnavailable;

    private static List<string> SplitParagraphs(string normalized)
    {
        var paragraphs = new List<string>();
        var current = new StringBuilder();
        var lines = normalized.Split('\n');
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                if (current.Length > 0)
                {
                    paragraphs.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            if (current.Length > 0)
            {
                current.Append(' ');
            }

            current.Append(trimmed);
        }

        if (current.Length > 0)
        {
            paragraphs.Add(current.ToString());
        }

        return paragraphs;
    }

    private static List<string> SplitSentences(string paragraph)
    {
        var sentences = new List<string>();
        var start = 0;
        var length = paragraph.Length;

        for (var i = 0; i < length; i++)
        {
            var ch = paragraph[i];
            if (ch is not ('.' or '!' or '?' or '。' or '！' or '？'))
            {
                continue;
            }

            var end = i + 1;
            while (end < length && paragraph[end] is '"' or '\'' or ')' or ']' or '”' or '’')
            {
                end++;
            }

            if (end < length && !char.IsWhiteSpace(paragraph[end]) && ch is '.' or '!' or '?')
            {
                continue;
            }

            var piece = paragraph[start..end].Trim();
            if (piece.Length > 0)
            {
                sentences.Add(piece);
            }

            while (end < length && char.IsWhiteSpace(paragraph[end]))
            {
                end++;
            }

            start = end;
            i = Math.Max(i, end - 1);
        }

        if (start < length)
        {
            var tail = paragraph[start..].Trim();
            if (tail.Length > 0)
            {
                sentences.Add(tail);
            }
        }

        return sentences;
    }

    private static List<string> PackUnitsIntoChunks(IReadOnlyList<string> units, int maxWordsPerChunk)
    {
        var packed = new List<string>();
        var current = new StringBuilder();
        var currentWords = 0;

        foreach (var unit in units)
        {
            var unitWordCount = CountWords(unit);
            if (unitWordCount > maxWordsPerChunk)
            {
                if (current.Length > 0)
                {
                    packed.Add(current.ToString());
                    current.Clear();
                    currentWords = 0;
                }

                packed.AddRange(SplitOversizedUnit(unit, maxWordsPerChunk));
                continue;
            }

            if (current.Length > 0 && currentWords + unitWordCount > maxWordsPerChunk)
            {
                packed.Add(current.ToString());
                current.Clear();
                currentWords = 0;
            }

            if (current.Length > 0)
            {
                current.Append(' ');
            }

            current.Append(unit);
            currentWords += unitWordCount;
        }

        if (current.Length > 0)
        {
            packed.Add(current.ToString());
        }

        return packed;
    }

    private static IEnumerable<string> SplitOversizedUnit(string unit, int maxWordsPerChunk)
    {
        var words = unit.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length <= 1)
        {
            var maxChars = Math.Max(64, maxWordsPerChunk * 4);
            for (var start = 0; start < unit.Length; start += maxChars)
            {
                yield return unit.Substring(start, Math.Min(maxChars, unit.Length - start));
            }

            yield break;
        }

        for (var i = 0; i < words.Length; i += maxWordsPerChunk)
        {
            var take = Math.Min(maxWordsPerChunk, words.Length - i);
            yield return string.Join(' ', words, i, take);
        }
    }

    private static int CountWords(string value)
    {
        var count = 0;
        var inWord = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                count++;
            }
        }

        return Math.Max(count, value.Length > 0 ? 1 : 0);
    }

    private sealed record ChunkPolishAttempt(
        string Text,
        bool Succeeded,
        string? Reason,
        bool TerminalFailure);
}
