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
    string? ModelId = null,
    bool UsedCloud = false,
    AppErrorCode? StoppedBy = null,
    // Some part came back rewritten, even if it reads as it did.
    bool Rewritten = false);

/// <summary>
/// Chunked post-processing AI Polish runner for Transcribe a File: respects sentence/paragraph boundaries,
/// enforces <see cref="PolishOutputGuard"/> per chunk, and falls back deterministically without losing words.
/// </summary>
public sealed class FileTranscriptionPolishPostProcessor
{
    public const int DefaultLocalChunkWordLimit = 300;
    public const int DefaultCloudChunkWordLimit = 500;
    public static readonly TimeSpan DefaultPerChunkTimeout = TimeSpan.FromSeconds(45);

    public static int DefaultCharacterLimitForWords(int maxWordsPerChunk) =>
        Math.Clamp(Math.Max(1, maxWordsPerChunk) * 8, 80, 3000);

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

    /// <param name="acrossParagraphs">
    /// One part may hold several paragraphs, and every break stays as it is written: a meeting has a paragraph per
    /// turn, which would otherwise be a request per turn. Ref: #703.
    /// </param>
    public static IReadOnlyList<FilePolishChunk> SplitIntoChunks(
        string text,
        int maxWordsPerChunk = DefaultCloudChunkWordLimit,
        int? maxCharactersPerChunk = null,
        bool acrossParagraphs = false)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var wordLimit = Math.Max(1, maxWordsPerChunk);
        var charLimit = maxCharactersPerChunk is > 0
            ? maxCharactersPerChunk.Value
            : DefaultCharacterLimitForWords(wordLimit);
        var normalized = acrossParagraphs
            ? text.Trim()
            : text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
        var paragraphRanges = acrossParagraphs ? [(0, normalized.Length)] : SplitParagraphRanges(normalized);
        var chunks = new List<FilePolishChunk>();

        for (var pIndex = 0; pIndex < paragraphRanges.Count; pIndex++)
        {
            var (paraStart, paraEnd) = paragraphRanges[pIndex];
            var isLastParagraph = pIndex == paragraphRanges.Count - 1;
            var paragraphSeparator = isLastParagraph ? string.Empty : "\n\n";
            var sentenceSlices = SplitSentenceSlices(normalized, paraStart, paraEnd);
            var packed = PackSlicesIntoChunks(normalized, sentenceSlices, wordLimit, charLimit);

            for (var cIndex = 0; cIndex < packed.Count; cIndex++)
            {
                var (chunkStart, chunkEnd) = packed[cIndex];
                var chunkText = normalized[chunkStart..chunkEnd];
                var isLastInParagraph = cIndex == packed.Count - 1;
                var separator = isLastInParagraph
                    ? paragraphSeparator
                    : normalized[chunkEnd..packed[cIndex + 1].Start];
                chunks.Add(new FilePolishChunk(chunkText, separator));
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
        DeterministicTextResult? deterministicMetadata = null,
        Action<string, string?>? onRemoteDispatch = null,
        IReadOnlyList<FilePolishChunk>? parts = null,
        Func<int, Task>? beforePart = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(deterministicText) || setup is null)
        {
            return new FileTranscriptionPolishOutcome(deterministicText, deterministicText, WasPolished: false);
        }

        var wordLimit = ChunkWordLimitForSetup(setup);
        var chunks = parts ?? SplitIntoChunks(deterministicText, wordLimit);
        if (chunks.Count == 0)
        {
            return new FileTranscriptionPolishOutcome(deterministicText, deterministicText, WasPolished: false);
        }

        var chunkTimeout = perChunkTimeout is { Ticks: > 0 } customTimeout
            ? customTimeout
            : DefaultPerChunkTimeout;
        var builder = new StringBuilder(deterministicText.Length + 64);
        var succeededChunkCount = 0;
        var modifiedChunkCount = 0;
        var rewrittenChunkCount = 0;
        var fallbackCount = 0;
        var cloudDispatchAttempted = false;
        string? failureReason = null;
        var abortRemainingChunks = false;
        AppErrorCode? stoppedBy = null;

        void NoteRemoteDispatch()
        {
            if (!setup.UsesLocalRuntime)
            {
                cloudDispatchAttempted = true;
                onRemoteDispatch?.Invoke(setup.Provider.ProviderId, setup.ModelId);
            }
        }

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

            if (beforePart is not null)
            {
                await beforePart(i).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            var chunkResult = await PolishSingleChunkAsync(
                chunk.Text,
                detectedLanguage,
                setup,
                deterministicContext,
                deterministicMetadata,
                NoteRemoteDispatch,
                chunkTimeout,
                cancellationToken).ConfigureAwait(false);

            builder.Append(chunkResult.Text);
            builder.Append(chunk.TrailingSeparator);
            if (chunkResult.Succeeded)
            {
                succeededChunkCount++;
                if (chunkResult.Rewritten)
                {
                    rewrittenChunkCount++;
                }

                if (chunkResult.WasModified)
                {
                    modifiedChunkCount++;
                }
            }
            else
            {
                fallbackCount++;
                failureReason ??= chunkResult.Reason;
                if (chunkResult.TerminalFailure)
                {
                    abortRemainingChunks = true;
                    stoppedBy = chunkResult.ErrorCode;
                }
            }
        }

        var combined = builder.ToString().Trim();
        var usedCloud = !setup.UsesLocalRuntime && cloudDispatchAttempted;
        if (succeededChunkCount == 0 || string.IsNullOrWhiteSpace(combined))
        {
            return new FileTranscriptionPolishOutcome(
                deterministicText,
                deterministicText,
                WasPolished: false,
                FallbackReason: failureReason ?? "AI Polish could not run, so your original transcript was kept.",
                ProviderId: usedCloud ? setup.Provider.ProviderId : null,
                ModelId: usedCloud ? setup.ModelId : null,
                UsedCloud: usedCloud);
        }

        var partialNotice = fallbackCount > 0
            ? "Some sections could not be polished and keep their original wording."
            : null;
        var normalizedOriginal = deterministicText.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        if (modifiedChunkCount == 0 || string.Equals(combined, normalizedOriginal, StringComparison.Ordinal))
        {
            var unchangedFailure = fallbackCount > 0
                ? (failureReason ?? partialNotice)
                : null;
            return new FileTranscriptionPolishOutcome(
                deterministicText,
                deterministicText,
                WasPolished: false,
                FallbackReason: unchangedFailure,
                ProviderId: usedCloud ? setup.Provider.ProviderId : null,
                ModelId: usedCloud ? setup.ModelId : null,
                UsedCloud: usedCloud,
                Rewritten: rewrittenChunkCount > 0);
        }

        return new FileTranscriptionPolishOutcome(
            combined,
            deterministicText,
            WasPolished: true,
            FallbackReason: partialNotice,
            ProviderId: setup.Provider.ProviderId,
            ModelId: setup.ModelId,
            UsedCloud: usedCloud,
            StoppedBy: stoppedBy);
    }

    private async Task<ChunkPolishAttempt> PolishSingleChunkAsync(
        string chunkText,
        string? detectedLanguage,
        PolishSetup setup,
        DeterministicTextRequest? deterministicContext,
        DeterministicTextResult? deterministicMetadata,
        Action noteRemoteDispatch,
        TimeSpan chunkTimeout,
        CancellationToken callerCancellationToken)
    {
        var sessionId = deterministicContext?.Transcript.SessionId ?? DictationSessionId.Create();
        var input = new ProcessedText(sessionId, chunkText);
        using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(callerCancellationToken);
        chunkCts.CancelAfter(chunkTimeout);

        PolishGuardedResult polishExecution;
        try
        {
            polishExecution = await _polishExecutor
                .TryPolishGuardedAsync(
                    setup,
                    input,
                    detectedLanguage,
                    targetAppName: null,
                    recognitionLanguage: deterministicContext?.Transcript.RecognitionLanguage,
                    chunkCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerCancellationToken.IsCancellationRequested)
        {
            noteRemoteDispatch();
            throw;
        }
        catch (OperationCanceledException)
        {
            noteRemoteDispatch();
            return new ChunkPolishAttempt(
                chunkText,
                Succeeded: false,
                WasModified: false,
                Reason: "AI Polish timed out, so your original transcript was kept.",
                TerminalFailure: false);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            noteRemoteDispatch();
            return new ChunkPolishAttempt(
                chunkText,
                Succeeded: false,
                WasModified: false,
                Reason: "AI Polish encountered an error, so your original transcript was kept.",
                TerminalFailure: false);
        }

        var polishResult = polishExecution.Attempt;
        var review = polishExecution.Review;
        if (polishResult is null)
        {
            return new ChunkPolishAttempt(
                chunkText,
                Succeeded: false,
                WasModified: false,
                Reason: "AI Polish could not run, so your original transcript was kept.",
                TerminalFailure: true);
        }

        if (!IsPreSendLocalCredentialError(polishResult))
        {
            noteRemoteDispatch();
        }

        if (!review.Accepted || string.IsNullOrWhiteSpace(review.Text))
        {
            return new ChunkPolishAttempt(
                chunkText,
                Succeeded: false,
                WasModified: false,
                Reason: "AI Polish response was skipped by the safety check, keeping your original transcript.",
                TerminalFailure: false);
        }

        if (polishResult.UsedFallback || string.IsNullOrWhiteSpace(polishResult.Output.Text))
        {
            var reason = DescribeAttemptFailure(polishResult);
            var isTerminal = IsTerminalPolishFailure(polishResult);
            return new ChunkPolishAttempt(chunkText, Succeeded: false, WasModified: false, reason, isTerminal, polishResult.Error?.Code);
        }

        if (polishResult.Status == PolishAttemptStatus.Unchanged)
        {
            return new ChunkPolishAttempt(
                chunkText,
                Succeeded: true,
                WasModified: false,
                Reason: null,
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
                CleanupLanguage = deterministicMetadata?.CleanupLanguage,
                EnglishVeto = deterministicMetadata?.EnglishVeto ?? false,
                TextLanguage = deterministicMetadata?.TextLanguage,
                LearnLanguage = deterministicMetadata?.LearnLanguage,
                ConfidenceBucket = deterministicMetadata?.ConfidenceBucket ?? DictationConfidenceBucket.None,
                ItnRoute = deterministicMetadata?.ItnRoute,
            };
            var applied = await _deterministicPipeline
                .ApplyPolishedTextAsync(chunkRequest, deterministicSeed, finalChunkText, callerCancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(applied.Output.Text))
            {
                finalChunkText = applied.Output.Text.Trim();
            }
        }

        var modified = !string.Equals(finalChunkText, chunkText.Trim(), StringComparison.Ordinal);
        return new ChunkPolishAttempt(finalChunkText, Succeeded: true, WasModified: modified, Reason: null, TerminalFailure: false, Rewritten: true);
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
            AppErrorCode.PolishApiKeyRejected
                or AppErrorCode.PolishAccessDenied
                or AppErrorCode.PolishChatGptPlanAuthDenied
                or AppErrorCode.PolishChatGptPlanSessionExpired
                or AppErrorCode.PolishChatGptPlanNotEligible
                or AppErrorCode.PolishChatGptPlanUseDisabled =>
                "AI Polish rejected the current credentials, so your original transcript was kept.",
            AppErrorCode.PolishModelUnavailable or AppErrorCode.PolishEndpointInvalid or AppErrorCode.PolishRemoteModelDisallowed =>
                "The selected AI Polish model is unavailable right now, so your original transcript was kept.",
            AppErrorCode.PolishQuotaExceeded
                or AppErrorCode.PolishRateLimited
                or AppErrorCode.PolishChatGptPlanLimitReached =>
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
            or AppErrorCode.PolishProviderUnavailable
            or AppErrorCode.PolishQuotaExceeded
            or AppErrorCode.PolishRateLimited
            or AppErrorCode.PolishChatGptPlanLimitReached
            or AppErrorCode.PolishChatGptPlanNotEligible
            or AppErrorCode.PolishChatGptPlanUseDisabled
            or AppErrorCode.PolishChatGptPlanSessionExpired
            or AppErrorCode.PolishChatGptPlanAuthDenied;

    private static bool IsPreSendLocalCredentialError(PolishResult result) =>
        result.Error?.Code is AppErrorCode.PolishCredentialMissing
            or AppErrorCode.PolishCredentialUnreadable
            or AppErrorCode.PolishChatGptPlanUseDisabled;

    private static List<(int Start, int End)> SplitParagraphRanges(string normalized)
    {
        var ranges = new List<(int Start, int End)>();
        var paraStart = 0;
        var index = 0;
        while (index < normalized.Length)
        {
            if (normalized[index] == '\n')
            {
                var probe = index + 1;
                while (probe < normalized.Length && (normalized[probe] == ' ' || normalized[probe] == '\t'))
                {
                    probe++;
                }

                if (probe < normalized.Length && normalized[probe] == '\n')
                {
                    var paraEnd = index;
                    while (paraEnd > paraStart && (normalized[paraEnd - 1] == ' ' || normalized[paraEnd - 1] == '\t'))
                    {
                        paraEnd--;
                    }

                    if (paraEnd > paraStart)
                    {
                        ranges.Add((paraStart, paraEnd));
                    }

                    index = probe + 1;
                    while (index < normalized.Length && (normalized[index] == ' ' || normalized[index] == '\t' || normalized[index] == '\n'))
                    {
                        index++;
                    }

                    paraStart = index;
                    continue;
                }
            }

            index++;
        }

        if (paraStart < normalized.Length)
        {
            var finalEnd = normalized.Length;
            while (finalEnd > paraStart && char.IsWhiteSpace(normalized[finalEnd - 1]))
            {
                finalEnd--;
            }

            if (finalEnd > paraStart)
            {
                ranges.Add((paraStart, finalEnd));
            }
        }

        return ranges;
    }

    private static List<(int Start, int End)> SplitSentenceSlices(string normalized, int rangeStart, int rangeEnd)
    {
        var sentences = new List<(int Start, int End)>();
        var start = rangeStart;
        while (start < rangeEnd && char.IsWhiteSpace(normalized[start]))
        {
            start++;
        }

        for (var i = start; i < rangeEnd; i++)
        {
            var ch = normalized[i];
            if (ch is not ('.' or '!' or '?' or '。' or '！' or '？'))
            {
                continue;
            }

            var end = i + 1;
            while (end < rangeEnd && normalized[end] is '"' or '\'' or ')' or ']' or '”' or '’')
            {
                end++;
            }

            if (end < rangeEnd && !char.IsWhiteSpace(normalized[end]) && ch is '.' or '!' or '?')
            {
                continue;
            }

            if (end > start)
            {
                sentences.Add((start, end));
            }

            while (end < rangeEnd && char.IsWhiteSpace(normalized[end]))
            {
                end++;
            }

            start = end;
            i = Math.Max(i, end - 1);
        }

        if (start < rangeEnd)
        {
            var tailEnd = rangeEnd;
            while (tailEnd > start && char.IsWhiteSpace(normalized[tailEnd - 1]))
            {
                tailEnd--;
            }

            if (tailEnd > start)
            {
                sentences.Add((start, tailEnd));
            }
        }

        return sentences;
    }

    private static List<(int Start, int End)> PackSlicesIntoChunks(
        string normalized,
        IReadOnlyList<(int Start, int End)> units,
        int maxWordsPerChunk,
        int maxCharactersPerChunk)
    {
        var packed = new List<(int Start, int End)>();
        var currentStart = -1;
        var currentEnd = -1;
        var currentWords = 0;

        foreach (var (unitStart, unitEnd) in units)
        {
            var unitWordCount = CountWords(normalized, unitStart, unitEnd);
            var unitCharCount = unitEnd - unitStart;
            if (unitWordCount > maxWordsPerChunk || unitCharCount > maxCharactersPerChunk)
            {
                if (currentStart >= 0)
                {
                    packed.Add((currentStart, currentEnd));
                    currentStart = -1;
                    currentEnd = -1;
                    currentWords = 0;
                }

                packed.AddRange(SplitOversizedSlice(normalized, unitStart, unitEnd, maxWordsPerChunk, maxCharactersPerChunk));
                continue;
            }

            if (currentStart >= 0 &&
                (currentWords + unitWordCount > maxWordsPerChunk || unitEnd - currentStart > maxCharactersPerChunk))
            {
                packed.Add((currentStart, currentEnd));
                currentStart = -1;
                currentEnd = -1;
                currentWords = 0;
            }

            if (currentStart < 0)
            {
                currentStart = unitStart;
            }

            currentEnd = unitEnd;
            currentWords += unitWordCount;
        }

        if (currentStart >= 0)
        {
            packed.Add((currentStart, currentEnd));
        }

        return packed;
    }

    private static IEnumerable<(int Start, int End)> SplitOversizedSlice(
        string normalized,
        int unitStart,
        int unitEnd,
        int maxWordsPerChunk,
        int maxCharactersPerChunk)
    {
        var wordBounds = new List<(int Start, int End)>();
        var pos = unitStart;
        while (pos < unitEnd)
        {
            while (pos < unitEnd && char.IsWhiteSpace(normalized[pos]))
            {
                pos++;
            }

            if (pos >= unitEnd)
            {
                break;
            }

            var wStart = pos;
            while (pos < unitEnd && !char.IsWhiteSpace(normalized[pos]))
            {
                pos++;
            }

            wordBounds.Add((wStart, pos));
        }

        if (wordBounds.Count <= 1)
        {
            foreach (var slice in SliceByCharacterLimit(normalized, unitStart, unitEnd, maxCharactersPerChunk))
            {
                yield return slice;
            }

            yield break;
        }

        var batchStart = -1;
        var batchEnd = -1;
        var batchWords = 0;
        foreach (var (wStart, wEnd) in wordBounds)
        {
            if (wEnd - wStart > maxCharactersPerChunk)
            {
                if (batchStart >= 0)
                {
                    yield return (batchStart, batchEnd);
                    batchStart = -1;
                    batchEnd = -1;
                    batchWords = 0;
                }

                foreach (var slice in SliceByCharacterLimit(normalized, wStart, wEnd, maxCharactersPerChunk))
                {
                    yield return slice;
                }

                continue;
            }

            if (batchStart >= 0 &&
                (batchWords + 1 > maxWordsPerChunk || wEnd - batchStart > maxCharactersPerChunk))
            {
                yield return (batchStart, batchEnd);
                batchStart = -1;
                batchEnd = -1;
                batchWords = 0;
            }

            if (batchStart < 0)
            {
                batchStart = wStart;
            }

            batchEnd = wEnd;
            batchWords++;
        }

        if (batchStart >= 0)
        {
            yield return (batchStart, batchEnd);
        }
    }

    private static IEnumerable<(int Start, int End)> SliceByCharacterLimit(
        string normalized,
        int start,
        int end,
        int maxCharactersPerChunk)
    {
        var charLimit = Math.Max(16, maxCharactersPerChunk);
        var cursor = start;
        while (cursor < end)
        {
            var nextEnd = Math.Min(end, cursor + charLimit);
            if (nextEnd < end &&
                nextEnd - cursor > 1 &&
                char.IsHighSurrogate(normalized[nextEnd - 1]) &&
                char.IsLowSurrogate(normalized[nextEnd]))
            {
                nextEnd--;
            }

            yield return (cursor, nextEnd);
            cursor = nextEnd;
        }
    }

    private static int CountWords(string value, int start, int end)
    {
        var count = 0;
        var inWord = false;
        for (var i = start; i < end; i++)
        {
            if (char.IsWhiteSpace(value[i]))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                count++;
            }
        }

        return Math.Max(count, end > start ? 1 : 0);
    }

    private sealed record ChunkPolishAttempt(
        string Text,
        bool Succeeded,
        bool WasModified,
        string? Reason,
        bool TerminalFailure,
        AppErrorCode? ErrorCode = null,
        bool Rewritten = false);
}
