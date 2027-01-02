using System.Text;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.Core.Speakers;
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
    bool Rewritten = false,
    // For a transcript with speakers: each turn as it now reads, in order.
    IReadOnlyList<string>? Turns = null);

/// <summary>How far AI Polish has got with a transcript, counted in the sections it was cut into.</summary>
/// <param name="Active">The section being cleaned, from 1; the first one when several share a request.</param>
/// <param name="Done">Sections whose answer was taken. One that failed keeps its words and is not counted.</param>
public readonly record struct FilePolishSections(int Active, int Done, int Total);

/// <summary>A transcript with speakers, cut into what is sent: see <see cref="FileTranscriptionPolishPostProcessor.PlanTurns"/>.</summary>
/// <param name="Turns">The turns as they read now.</param>
/// <param name="Requests">Each request's sections, in the order said.</param>
public sealed record FileTurnPolishPlan(
    IReadOnlyList<string> Turns,
    IReadOnlyList<IReadOnlyList<FileTurnSection>> Requests);

/// <summary>A turn, or one cut of a long one, as it is sent.</summary>
public sealed record FileTurnSection(int Turn, string Text, string TrailingSeparator);

/// <summary>
/// Chunked post-processing AI Polish runner for Transcribe a File: respects sentence/paragraph boundaries,
/// enforces <see cref="PolishOutputGuard"/> per chunk, and falls back deterministically without losing words.
/// </summary>
public sealed class FileTranscriptionPolishPostProcessor
{
    public const int DefaultLocalChunkWordLimit = 300;
    public const int DefaultCloudChunkWordLimit = 500;
    public static readonly TimeSpan DefaultPerChunkTimeout = TimeSpan.FromSeconds(45);

    // A cloud provider cuts a request above this many UTF-8 bytes into two, which would break its sections.
    private const int MaximumGroupedRequestBytes = 7_424;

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

        // S1-mini is split where a dictation is: 200 words a part (#841).
        if (string.Equals(setup.Provider.ProviderId, EgOneModelCatalog.S1MiniId, StringComparison.OrdinalIgnoreCase))
        {
            return 200;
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
        Action<FilePolishSections>? onSections = null,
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

        var run = await RunRequestsAsync(
            [.. chunks.Select(chunk => (IReadOnlyList<string>)[chunk.Text])],
            detectedLanguage,
            setup,
            deterministicContext,
            deterministicMetadata,
            onRemoteDispatch,
            perChunkTimeout,
            beforePart,
            onSections,
            cancellationToken).ConfigureAwait(false);
        var builder = new StringBuilder(deterministicText.Length + 64);
        for (var i = 0; i < chunks.Count; i++)
        {
            builder.Append(run.Texts[i]).Append(chunks[i].TrailingSeparator);
        }

        return Outcome(deterministicText, builder.ToString().Trim(), run, setup);
    }

    /// <summary>
    /// What cleaning a transcript with speakers sends: every turn on its own, a long one cut, one too short to
    /// improve left out. Turns share a request only for a cloud model known to keep them apart. Ref: #836,
    /// macOS FileImportRunner.process(parts:).
    /// </summary>
    public static FileTurnPolishPlan PlanTurns(
        IReadOnlyList<string> turns,
        PolishSetup setup,
        string? language,
        int? maxWordsPerSection = null,
        int? maxCharactersPerSection = null)
    {
        ArgumentNullException.ThrowIfNull(turns);
        ArgumentNullException.ThrowIfNull(setup);
        var wordLimit = maxWordsPerSection ?? ChunkWordLimitForSetup(setup);
        var grouped = !setup.UsesLocalRuntime &&
            CloudSectionBatching.Allows(setup.Provider.ProviderId, setup.ModelId);
        var requests = new List<IReadOnlyList<FileTurnSection>>();
        var group = new List<FileTurnSection>();
        for (var turn = 0; turn < turns.Count; turn++)
        {
            if (!TranscriptFinalizer.HasMinimumPolishLength(turns[turn], language))
            {
                continue;
            }

            foreach (var chunk in SplitIntoChunks(turns[turn], wordLimit, maxCharactersPerSection))
            {
                var section = new FileTurnSection(turn, chunk.Text, chunk.TrailingSeparator);
                if (grouped && group.Count > 0 && !FitsOneRequest([.. group.Select(s => s.Text), section.Text], wordLimit))
                {
                    requests.Add(group);
                    group = [];
                }

                group.Add(section);
                if (!grouped)
                {
                    requests.Add(group);
                    group = [];
                }
            }
        }

        if (group.Count > 0)
        {
            requests.Add(group);
        }

        return new FileTurnPolishPlan(turns, requests);
    }

    private static bool FitsOneRequest(IReadOnlyList<string> sections, int wordLimit)
    {
        var envelope = SectionEnvelope.Wrap(sections);
        return envelope.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length <= wordLimit &&
            Encoding.UTF8.GetByteCount(envelope) <= MaximumGroupedRequestBytes;
    }

    /// <summary>Cleans a transcript with speakers as planned. A section that fails keeps its words.</summary>
    public async Task<FileTranscriptionPolishOutcome> PolishTurnsAsync(
        FileTurnPolishPlan plan,
        string? detectedLanguage,
        PolishSetup setup,
        DeterministicTextRequest? deterministicContext = null,
        TimeSpan? perRequestTimeout = null,
        DeterministicTextResult? deterministicMetadata = null,
        Action<string, string?>? onRemoteDispatch = null,
        Func<int, Task>? beforeRequest = null,
        Action<FilePolishSections>? onSections = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(setup);
        var heard = string.Join(SpeakerLabels.TurnSeparator, plan.Turns);
        if (plan.Requests.Count == 0)
        {
            return new FileTranscriptionPolishOutcome(heard, heard, WasPolished: false, Turns: plan.Turns);
        }

        var run = await RunRequestsAsync(
            [.. plan.Requests.Select(request => (IReadOnlyList<string>)[.. request.Select(section => section.Text)])],
            detectedLanguage,
            setup,
            deterministicContext,
            deterministicMetadata,
            onRemoteDispatch,
            perRequestTimeout,
            beforeRequest,
            onSections,
            cancellationToken).ConfigureAwait(false);

        var rebuilt = new StringBuilder[plan.Turns.Count];
        var index = 0;
        foreach (var section in plan.Requests.SelectMany(request => request))
        {
            (rebuilt[section.Turn] ??= new StringBuilder()).Append(run.Texts[index++]).Append(section.TrailingSeparator);
        }

        string[] turns = [.. plan.Turns.Select((text, turn) => rebuilt[turn] is { } made ? made.ToString().Trim() : text)];
        var outcome = Outcome(heard, string.Join(SpeakerLabels.TurnSeparator, turns), run, setup);
        return outcome with { Turns = outcome.WasPolished ? turns : plan.Turns };
    }

    private async Task<PolishRun> RunRequestsAsync(
        IReadOnlyList<IReadOnlyList<string>> requests,
        string? detectedLanguage,
        PolishSetup setup,
        DeterministicTextRequest? deterministicContext,
        DeterministicTextResult? deterministicMetadata,
        Action<string, string?>? onRemoteDispatch,
        TimeSpan? perRequestTimeout,
        Func<int, Task>? beforeRequest,
        Action<FilePolishSections>? onSections,
        CancellationToken cancellationToken)
    {
        var timeout = perRequestTimeout is { Ticks: > 0 } customTimeout ? customTimeout : DefaultPerChunkTimeout;
        var run = new PolishRun();
        var abortRemaining = false;
        var total = requests.Sum(request => request.Count);

        void NoteRemoteDispatch()
        {
            if (!setup.UsesLocalRuntime)
            {
                run.CloudDispatchAttempted = true;
                onRemoteDispatch?.Invoke(setup.Provider.ProviderId, setup.ModelId);
            }
        }

        for (var i = 0; i < requests.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sections = requests[i];
            if (abortRemaining)
            {
                run.Texts.AddRange(sections);
                run.Fallbacks += sections.Count;
                continue;
            }

            if (beforeRequest is not null)
            {
                await beforeRequest(i).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            var active = run.Texts.Count + 1;
            onSections?.Invoke(new FilePolishSections(active, run.Succeeded, total));
            IReadOnlyList<ChunkPolishAttempt> attempts = sections.Count == 1
                ?
                [
                    await PolishSingleChunkAsync(
                        sections[0],
                        detectedLanguage,
                        setup,
                        deterministicContext,
                        deterministicMetadata,
                        NoteRemoteDispatch,
                        timeout,
                        cancellationToken).ConfigureAwait(false),
                ]
                : await PolishGroupAsync(
                    sections,
                    detectedLanguage,
                    setup,
                    deterministicContext,
                    deterministicMetadata,
                    NoteRemoteDispatch,
                    timeout,
                    cancellationToken).ConfigureAwait(false);

            foreach (var attempt in attempts)
            {
                run.Texts.Add(attempt.Text);
                if (attempt.Succeeded)
                {
                    run.Succeeded++;
                    run.Rewritten += attempt.Rewritten ? 1 : 0;
                    run.Modified += attempt.WasModified ? 1 : 0;
                }
                else
                {
                    run.Fallbacks++;
                    run.FailureReason ??= attempt.Reason;
                    if (attempt.TerminalFailure)
                    {
                        abortRemaining = true;
                        run.StoppedBy = attempt.ErrorCode;
                    }
                }
            }

            onSections?.Invoke(new FilePolishSections(active, run.Succeeded, total));
        }

        return run;
    }

    private static FileTranscriptionPolishOutcome Outcome(
        string deterministicText,
        string combined,
        PolishRun run,
        PolishSetup setup)
    {
        var usedCloud = !setup.UsesLocalRuntime && run.CloudDispatchAttempted;
        if (run.Succeeded == 0 || string.IsNullOrWhiteSpace(combined))
        {
            return new FileTranscriptionPolishOutcome(
                deterministicText,
                deterministicText,
                WasPolished: false,
                FallbackReason: run.FailureReason ?? Loc.T("AI Polish could not run, so your original transcript was kept."),
                ProviderId: usedCloud ? setup.Provider.ProviderId : null,
                ModelId: usedCloud ? setup.ModelId : null,
                UsedCloud: usedCloud);
        }

        var partialNotice = run.Fallbacks > 0
            ? Loc.T("Some sections could not be polished and keep their original wording.")
            : null;
        var normalizedOriginal = deterministicText.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        if (run.Modified == 0 || string.Equals(combined, normalizedOriginal, StringComparison.Ordinal))
        {
            var unchangedFailure = run.Fallbacks > 0
                ? (run.FailureReason ?? partialNotice)
                : null;
            return new FileTranscriptionPolishOutcome(
                deterministicText,
                deterministicText,
                WasPolished: false,
                FallbackReason: unchangedFailure,
                ProviderId: usedCloud ? setup.Provider.ProviderId : null,
                ModelId: usedCloud ? setup.ModelId : null,
                UsedCloud: usedCloud,
                Rewritten: run.Rewritten > 0);
        }

        return new FileTranscriptionPolishOutcome(
            combined,
            deterministicText,
            WasPolished: true,
            FallbackReason: partialNotice,
            ProviderId: setup.Provider.ProviderId,
            ModelId: setup.ModelId,
            UsedCloud: usedCloud,
            StoppedBy: run.StoppedBy);
    }

    /// <summary>Several sections in one request. A reply that does not map leaves every one of them as heard.</summary>
    private async Task<IReadOnlyList<ChunkPolishAttempt>> PolishGroupAsync(
        IReadOnlyList<string> sections,
        string? detectedLanguage,
        PolishSetup setup,
        DeterministicTextRequest? deterministicContext,
        DeterministicTextResult? deterministicMetadata,
        Action noteRemoteDispatch,
        TimeSpan timeout,
        CancellationToken callerCancellationToken)
    {
        var sessionId = deterministicContext?.Transcript.SessionId ?? DictationSessionId.Create();
        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(callerCancellationToken);
        requestCts.CancelAfter(timeout);

        IReadOnlyList<ChunkPolishAttempt> All(string reason) =>
            [.. sections.Select(section => new ChunkPolishAttempt(section, false, false, reason, false))];

        PolishSectionsResult execution;
        try
        {
            execution = await _polishExecutor.TryPolishSectionsAsync(
                setup,
                sections,
                sessionId,
                detectedLanguage,
                deterministicContext?.Transcript.RecognitionLanguage,
                requestCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerCancellationToken.IsCancellationRequested)
        {
            noteRemoteDispatch();
            throw;
        }
        catch (OperationCanceledException)
        {
            noteRemoteDispatch();
            return All(Loc.T("AI Polish timed out, so your original transcript was kept."));
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            noteRemoteDispatch();
            return All(Loc.T("AI Polish encountered an error, so your original transcript was kept."));
        }

        var attempts = new List<ChunkPolishAttempt>(sections.Count);
        for (var i = 0; i < sections.Count; i++)
        {
            var review = execution.Reviews?[i] ??
                new PolishOutputReview(PolishOutputVerdict.Accepted, sections[i]);
            attempts.Add(await ResolveAsync(
                sections[i],
                sessionId,
                execution.Attempt,
                review,
                detectedLanguage,
                deterministicContext,
                deterministicMetadata,
                noteRemoteDispatch,
                callerCancellationToken).ConfigureAwait(false));
        }

        return attempts;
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
                Reason: Loc.T("AI Polish timed out, so your original transcript was kept."),
                TerminalFailure: false);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            noteRemoteDispatch();
            return new ChunkPolishAttempt(
                chunkText,
                Succeeded: false,
                WasModified: false,
                Reason: Loc.T("AI Polish encountered an error, so your original transcript was kept."),
                TerminalFailure: false);
        }

        return await ResolveAsync(
            chunkText,
            sessionId,
            polishExecution.Attempt,
            polishExecution.Review,
            detectedLanguage,
            deterministicContext,
            deterministicMetadata,
            noteRemoteDispatch,
            callerCancellationToken).ConfigureAwait(false);
    }

    /// <summary>One section's answer: kept, refused, or put through the deterministic steps again.</summary>
    private async Task<ChunkPolishAttempt> ResolveAsync(
        string chunkText,
        DictationSessionId sessionId,
        PolishResult? polishResult,
        PolishOutputReview review,
        string? detectedLanguage,
        DeterministicTextRequest? deterministicContext,
        DeterministicTextResult? deterministicMetadata,
        Action noteRemoteDispatch,
        CancellationToken callerCancellationToken)
    {
        using var dictation = DictationScope.Begin(sessionId.Value);
        var input = new ProcessedText(sessionId, chunkText);
        if (polishResult is null)
        {
            return new ChunkPolishAttempt(
                chunkText,
                Succeeded: false,
                WasModified: false,
                Reason: Loc.T("AI Polish could not run, so your original transcript was kept."),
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
                Reason: Loc.T("AI Polish response was skipped by the safety check, keeping your original transcript."),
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
            return Loc.T("AI Polish timed out, so your original transcript was kept.");
        }

        return result.Error?.Code switch
        {
            AppErrorCode.PolishCredentialMissing or AppErrorCode.PolishCredentialUnreadable =>
                Loc.T("AI Polish credentials are missing, so your original transcript was kept."),
            AppErrorCode.PolishApiKeyRejected
                or AppErrorCode.PolishAccessDenied
                or AppErrorCode.PolishChatGptPlanAuthDenied
                or AppErrorCode.PolishChatGptPlanSessionExpired
                or AppErrorCode.PolishChatGptPlanNotEligible
                or AppErrorCode.PolishChatGptPlanUseDisabled =>
                Loc.T("AI Polish rejected the current credentials, so your original transcript was kept."),
            AppErrorCode.PolishModelUnavailable or AppErrorCode.PolishEndpointInvalid or AppErrorCode.PolishRemoteModelDisallowed =>
                Loc.T("The selected AI Polish model is unavailable right now, so your original transcript was kept."),
            AppErrorCode.PolishQuotaExceeded
                or AppErrorCode.PolishRateLimited
                or AppErrorCode.PolishChatGptPlanLimitReached =>
                Loc.T("AI Polish hit a provider usage limit, so your original transcript was kept."),
            _ => Loc.T("AI Polish could not run, so your original transcript was kept."),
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

    private sealed class PolishRun
    {
        public List<string> Texts { get; } = [];
        public int Succeeded { get; set; }
        public int Modified { get; set; }
        public int Rewritten { get; set; }
        public int Fallbacks { get; set; }
        public string? FailureReason { get; set; }
        public AppErrorCode? StoppedBy { get; set; }
        public bool CloudDispatchAttempted { get; set; }
    }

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

    /// <summary>What stands between spaces.</summary>
    internal static int CountWords(string text) => CountWords(text, 0, text.Length);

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

public enum FileCleanAgainStatus
{
    /// <summary>The result is the new version.</summary>
    Cleaned,

    /// <summary>The person stopped it; the result is the one that was given.</summary>
    Stopped,

    /// <summary>AI Polish did not do it; the result is the one that was given.</summary>
    NotCleaned,
}

/// <param name="Result">The new version, or the given one, untouched, when there is none.</param>
/// <param name="Reason">Why there is no new version, in words, when there is something to say.</param>
/// <param name="SentToCloud">Words left this PC, also when nothing came of it.</param>
public sealed record FileCleanAgainResult(
    FileTranscriptionResult Result,
    FileCleanAgainStatus Status,
    string? Reason = null,
    bool SentToCloud = false);

/// <summary>AI Polish once more over a finished transcript that is not in History. Ref: #924.</summary>
/// <remarks>
/// ALWAYS FROM THE WORDS BEFORE AI POLISH, never from what an earlier polish made of them, as a saved entry is polished
/// again. The speaker turns and the names typed for them stay.
/// </remarks>
public static class FileCleanAgain
{
    /// <param name="polish">The file run's own polish of a whole text.</param>
    /// <param name="polishTurns">The file run's own polish of a transcript with speakers.</param>
    public static async Task<FileCleanAgainResult> RunAsync(
        FileTranscriptionResult given,
        Func<string, string?, CancellationToken, Task<FileTranscriptionPolishOutcome>> polish,
        Func<IReadOnlyList<string>, string?, CancellationToken, Task<FileTranscriptionPolishOutcome>> polishTurns,
        IProgress<FileTranscriptionProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(given);
        ArgumentNullException.ThrowIfNull(polish);
        ArgumentNullException.ThrowIfNull(polishTurns);
        var words = given.UnpolishedText ?? given.Text;
        if (string.IsNullOrWhiteSpace(words))
        {
            return new(given, FileCleanAgainStatus.NotCleaned);
        }

        var language = given.SpokenLanguage ?? given.DetectedLanguage;
        string[]? asHeard = given.Speakers is { } said
            ? [.. said.Turns.Select(turn => words[turn.Start..turn.End])]
            : null;
        FileTranscriptionPolishOutcome outcome;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new FileTranscriptionProgress(
                given.Pieces,
                given.AudioDone,
                given.AudioDone,
                IsPolishing: true,
                WordsSoFar: given.WordsRead,
                SpeakersFound: given.Speakers is { } voices ? FileTranscriptionJob.CountVoices(voices.Turns) : null,
                Turns: given.Speakers?.Turns));
            outcome = asHeard is not null
                ? await polishTurns(asHeard, language, cancellationToken).ConfigureAwait(false)
                : await polish(words, language, cancellationToken).ConfigureAwait(false);

            // A service can answer a stopped request with a failure, and a Stop may land as the last answer comes in.
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(given, FileCleanAgainStatus.Stopped);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return new(
                given,
                FileCleanAgainStatus.NotCleaned,
                Loc.T("AI Polish could not finish, so your original transcript was kept."));
        }

        // With no reason given, AI Polish read every word and found nothing to change: that is a version too.
        if (!outcome.WasPolished && outcome.FallbackReason is not null)
        {
            return new(given, FileCleanAgainStatus.NotCleaned, outcome.FallbackReason);
        }

        // This transcript is kept nowhere else: a version cleaned only in part never takes the place of a whole one.
        if (outcome.FallbackReason is not null && given is { WasPolished: true, PolishFallbackReason: null })
        {
            return new(
                given,
                FileCleanAgainStatus.NotCleaned,
                Loc.T("AI Polish could not clean every part, so the version you had was kept."));
        }

        var speakers = given.Speakers;
        if (speakers is not null && asHeard is not null)
        {
            // An answer without the same turns cannot be placed, so the turns read as they were heard.
            var shown = outcome.Turns is { } cleaned && cleaned.Count == asHeard.Length ? cleaned : asHeard;
            speakers = speakers with { Turns = [.. speakers.Turns.Select((turn, index) => turn with { Text = shown[index] })] };
        }

        return new(
            given with
            {
                Text = speakers is null ? outcome.DisplayText : SpeakerLabels.Join(speakers.Turns),
                UnpolishedText = words,
                WasPolished = outcome.WasPolished,
                PolishFallbackReason = outcome.FallbackReason,
                PolishProviderId = outcome.ProviderId,
                PolishModelId = outcome.ModelId,
                PolishUsedCloud = outcome.UsedCloud,
                Speakers = speakers,

                // Measured on the run that read the file, and already counted there.
                Times = null,

                // A Stop during the first clean-up no longer describes what is shown.
                Error = given.Outcome == FileTranscriptionOutcome.Completed ? null : given.Error,
            },
            FileCleanAgainStatus.Cleaned);
    }
}
