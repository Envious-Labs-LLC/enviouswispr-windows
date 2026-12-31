using System.Diagnostics;
using System.Net;
using System.Text.Json;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Networking;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.LLM;

public abstract class CloudPolishProviderBase : IPolishProvider, IPromptCompletionProvider, IMishearingAdvisor
{
    internal const int ChunkedPolishThresholdCharacters = 12_000;
    internal const int MaximumChunkCharacters = 10_000;
    internal static readonly TimeSpan MaximumScaledTimeout = TimeSpan.FromSeconds(180);

    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];

    // A TAKE IS WAITING AND NOTHING ANSWERED (#652): with no network the words were held back four seconds.
    // A service that did answer, and a meeting summary, keep the longer pauses above.
    private static readonly TimeSpan[] UnreachedRetryDelays =
        [TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(400)];

    private readonly IApiKeyStore _apiKeyStore;
    private readonly HttpClient _httpClient;
    private readonly TimeSpan _requestTimeout;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private bool _disposed;

    protected CloudPolishProviderBase(
        IApiKeyStore apiKeyStore,
        CloudPolishOptions options,
        HttpMessageHandler? messageHandler = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ArgumentNullException.ThrowIfNull(apiKeyStore);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ModelId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(
            options.EffectiveRequestTimeout,
            TimeSpan.Zero);
        _apiKeyStore = apiKeyStore;
        Options = options;
        _requestTimeout = options.EffectiveRequestTimeout;
        _httpClient = SharedHttpClients.CreateClient(
            options.StillChosen is { } stillChosen
                ? new OnlyWhileChosenHandler(stillChosen, messageHandler ?? SharedHttpClients.GetHandler())
                : messageHandler,
            HttpClientProfile.Default,
            Timeout.InfiniteTimeSpan);
        _delay = delay ?? Task.Delay;
    }

    protected CloudPolishOptions Options { get; }

    protected HttpClient HttpClient => _httpClient;

    public abstract string ProviderId { get; }

    public string ModelId => Options.ModelId;

    internal static TimeSpan ResolveTimeout(TimeSpan configuredTimeout, int characterCount)
    {
        if (configuredTimeout < TimeSpan.FromSeconds(20) || characterCount <= 0)
        {
            return configuredTimeout;
        }

        var baseSeconds = configuredTimeout.TotalSeconds;
        var effectiveCap = Math.Max(baseSeconds, MaximumScaledTimeout.TotalSeconds);
        var scaledSeconds = Math.Clamp(
            baseSeconds + (characterCount / 500.0),
            baseSeconds,
            effectiveCap);
        return TimeSpan.FromSeconds(scaledSeconds);
    }

    internal static IReadOnlyList<(string Text, string SeparatorAfter)> SplitForPolish(
        string text,
        int maxChunkCharacters = MaximumChunkCharacters) =>
        PolishChunker.Split(
                text,
                maxChunkCharacters,
                PolishChunker.MaximumCloudWordsPerChunk,
                PolishChunker.MaximumUtf8BytesPerChunk)
            .Select(piece => (piece.Text, piece.SeparatorAfter))
            .ToArray();

    public async Task<PolishResult> TryPolishAsync(
        PolishRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Input);
        if (string.IsNullOrWhiteSpace(request.Input.Text))
        {
            return new PolishResult(request.Input, PolishAttemptStatus.Unchanged);
        }

        var timer = Stopwatch.StartNew();
        var authorization = await AcquireAuthorizationAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(authorization.Secret))
        {
            return Fallback(
                request.Input,
                authorization.FallbackStatus,
                authorization.FallbackError,
                timer,
                authorization.CanRetry);
        }

        if (request.Input.Text.Length <= ChunkedPolishThresholdCharacters &&
            PolishChunker.CountWords(request.Input.Text.AsSpan()) <= PolishChunker.MaximumCloudWordsPerChunk &&
            System.Text.Encoding.UTF8.GetByteCount(request.Input.Text) <= PolishChunker.MaximumUtf8BytesPerChunk)
        {
            var singleResult = await PolishSegmentAsync(
                authorization.Secret,
                request.Input,
                request.RecognitionLanguage,
                request.TargetAppName,
                request.AllowFastPolish,
                request.TranslationTarget,
                timer,
                cancellationToken,
                request.SectionCount).ConfigureAwait(false);
            timer.Stop();
            return singleResult;
        }

        var pieces = SplitForPolish(request.Input.Text, MaximumChunkCharacters);
        var builder = new System.Text.StringBuilder(request.Input.Text.Length);
        foreach (var (chunkText, separatorAfter) in pieces)
        {
            if (string.IsNullOrWhiteSpace(chunkText))
            {
                builder.Append(chunkText).Append(separatorAfter);
                continue;
            }

            var chunkInput = new ProcessedText(request.Input.SessionId, chunkText);
            var chunkResult = await PolishSegmentAsync(
                authorization.Secret,
                chunkInput,
                request.RecognitionLanguage,
                request.TargetAppName,
                request.AllowFastPolish,
                request.TranslationTarget,
                timer,
                cancellationToken).ConfigureAwait(false);
            if (chunkResult.UsedFallback)
            {
                // Any failed/truncated chunk reverts cleanly to the full original input.
                return Fallback(
                    request.Input,
                    chunkResult.Status,
                    chunkResult.Error?.Code ?? AppErrorCode.PolishFailed,
                    timer,
                    chunkResult.Error?.CanRetry ?? true);
            }

            builder.Append(chunkResult.Output.Text).Append(separatorAfter);
        }

        timer.Stop();
        var assembled = builder.ToString();
        var unchanged = string.Equals(request.Input.Text, assembled, StringComparison.Ordinal);
        return new PolishResult(
            new ProcessedText(request.Input.SessionId, assembled),
            unchanged
                ? PolishAttemptStatus.Unchanged
                : PolishAttemptStatus.Polished,
            ElapsedMilliseconds: timer.ElapsedMilliseconds,
            WasTranslated: request.TranslationTarget is not null && !unchanged);
    }

    private protected virtual Task<PolishAuthorization> AcquireAuthorizationAsync(CancellationToken cancellationToken)
    {
        ApiKeyReadResult keyResult;
        try
        {
            keyResult = _apiKeyStore.Read(Options.Provider);
        }
        catch (Exception exception) when (exception is not (StackOverflowException or OutOfMemoryException))
        {
            return Task.FromResult(PolishAuthorization.Fail(
                PolishAttemptStatus.Unavailable,
                AppErrorCode.PolishCredentialUnreadable,
                canRetry: false));
        }

        if (keyResult.Status != ApiKeyReadStatus.Found || string.IsNullOrWhiteSpace(keyResult.Value))
        {
            var code = keyResult.Status == ApiKeyReadStatus.Missing
                ? AppErrorCode.PolishCredentialMissing
                : AppErrorCode.PolishCredentialUnreadable;
            return Task.FromResult(PolishAuthorization.Fail(
                PolishAttemptStatus.Unavailable,
                code,
                canRetry: false));
        }

        return Task.FromResult(PolishAuthorization.Ready(keyResult.Value));
    }

    private protected readonly record struct PolishAuthorization(
        string? Secret,
        PolishAttemptStatus FallbackStatus,
        AppErrorCode FallbackError,
        bool CanRetry)
    {
        public static PolishAuthorization Ready(string secret) =>
            new(secret, PolishAttemptStatus.Polished, AppErrorCode.PolishFailed, CanRetry: false);

        public static PolishAuthorization Fail(
            PolishAttemptStatus fallbackStatus,
            AppErrorCode fallbackError,
            bool canRetry = false) =>
            new(null, fallbackStatus, fallbackError, canRetry);
    }

    protected virtual bool SupportsFastPolish => false;

    protected virtual Task<FastSendResult> SendFastOnceAsync(
        string apiKey,
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken) =>
        Task.FromResult(new FastSendResult(FastSendStatus.Missed, Reason: "unsupported"));

    protected virtual Task<string?> SendStandardFallbackOnceAsync(
        string apiKey,
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken) =>
        SendOnceAsync(apiKey, systemPrompt, userMessage, cancellationToken);

    private async Task<PolishResult> PolishSegmentAsync(
        string apiKey,
        ProcessedText segmentInput,
        string? recognitionLanguage,
        string? targetAppName,
        bool allowFastPolish,
        DictationTranslationTarget? translationTarget,
        Stopwatch timer,
        CancellationToken cancellationToken,
        int sectionCount = 0)
    {
        var segmentTimeout = ResolveTimeout(_requestTimeout, segmentInput.Text.Length);
        var wordCount = segmentInput.Text.Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries).Length;
        var systemPrompt = CloudPolishPrompt.BuildSystemPrompt(
            recognitionLanguage,
            wordCount,
            targetAppName,
            translationTarget);
        if (sectionCount > 1)
        {
            systemPrompt += SectionEnvelope.Instruction(sectionCount);
        }

        var userMessage = CloudPolishPrompt.BuildUserMessage(segmentInput.Text, translationTarget);

        using var timeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        timeoutCancellation.CancelAfter(segmentTimeout);

        try
        {
            var useStandardFallback = false;
            if (allowFastPolish && Options.FasterPolish && SupportsFastPolish)
            {
                if (FastModeRefusals.Contains(Options.Provider, Options.ModelId))
                {
                    useStandardFallback = true;
                }
                else
                {
                    var fastBudget = FastAttemptRunner.ResolveFastBudget(segmentTimeout);
                    var fastResult = await FastAttemptRunner.RunAsync(
                        fastBudget,
                        fastToken => SendFastOnceAsync(apiKey, systemPrompt, userMessage, fastToken),
                        _delay,
                        timeoutCancellation.Token).ConfigureAwait(false);

                    if (fastResult.Status == FastSendStatus.Refused)
                    {
                        FastModeRefusals.Record(Options.Provider, Options.ModelId);
                        useStandardFallback = true;
                    }
                    else if (fastResult.Status is FastSendStatus.ServedFast or FastSendStatus.AnsweredStandard)
                    {
                        var fastOutput = CleanOutput(fastResult.Output);
                        if (fastOutput is not null &&
                            EgOnePolishProvider.IsSafeOutput(
                                segmentInput.Text,
                                fastOutput,
                                allowCrossScriptCompact: translationTarget is not null))
                        {
                            var fastUnchanged = string.Equals(segmentInput.Text, fastOutput, StringComparison.Ordinal);
                            return new PolishResult(
                                new ProcessedText(segmentInput.SessionId, fastOutput),
                                fastUnchanged
                                    ? PolishAttemptStatus.Unchanged
                                    : PolishAttemptStatus.Polished,
                                ElapsedMilliseconds: timer.ElapsedMilliseconds,
                                WasTranslated: translationTarget is not null && !fastUnchanged);
                        }

                        useStandardFallback = true;
                    }
                    else
                    {
                        useStandardFallback = true;
                    }
                }
            }

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var output = useStandardFallback
                        ? await SendStandardFallbackOnceAsync(
                            apiKey,
                            systemPrompt,
                            userMessage,
                            timeoutCancellation.Token).ConfigureAwait(false)
                        : await SendOnceAsync(
                            apiKey,
                            systemPrompt,
                            userMessage,
                            timeoutCancellation.Token).ConfigureAwait(false);
                    output = CleanOutput(output);
                    if (output is null ||
                        !EgOnePolishProvider.IsSafeOutput(
                            segmentInput.Text,
                            output,
                            allowCrossScriptCompact: translationTarget is not null))
                    {
                        return Fallback(
                            segmentInput,
                            PolishAttemptStatus.Failed,
                            AppErrorCode.PolishEmptyResponse,
                            timer,
                            canRetry: false);
                    }

                    var unchanged = string.Equals(segmentInput.Text, output, StringComparison.Ordinal);
                    return new PolishResult(
                        new ProcessedText(segmentInput.SessionId, output),
                        unchanged
                            ? PolishAttemptStatus.Unchanged
                            : PolishAttemptStatus.Polished,
                        ElapsedMilliseconds: timer.ElapsedMilliseconds,
                        WasTranslated: translationTarget is not null && !unchanged);
                }
                catch (CloudPolishException exception) when (
                    exception.CanRetry && attempt < RetryDelays.Length)
                {
                    await _delay(RetryDelays[attempt], timeoutCancellation.Token)
                        .ConfigureAwait(false);
                }
                catch (HttpRequestException) when (attempt < UnreachedRetryDelays.Length)
                {
                    await _delay(UnreachedRetryDelays[attempt], timeoutCancellation.Token)
                        .ConfigureAwait(false);
                }
                catch (CloudPolishException exception)
                {
                    return Fallback(
                        segmentInput,
                        StatusFor(exception.ErrorCode),
                        exception.ErrorCode,
                        timer,
                        exception.CanRetry);
                }
                catch (HttpRequestException)
                {
                    return Fallback(
                        segmentInput,
                        PolishAttemptStatus.Unavailable,
                        AppErrorCode.PolishProviderUnavailable,
                        timer);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Fallback(
                segmentInput,
                PolishAttemptStatus.TimedOut,
                AppErrorCode.PolishTimedOut,
                timer);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is JsonException or IOException or InvalidOperationException)
        {
            return Fallback(
                segmentInput,
                PolishAttemptStatus.Failed,
                AppErrorCode.PolishBadRequest,
                timer,
                canRetry: false);
        }
    }

    public async Task<PromptCompletionResult> CompletePromptAsync(
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(systemPrompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(userMessage);

        var authorization = await AcquireAuthorizationAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(authorization.Secret))
        {
            return new PromptCompletionResult(
                PromptCompletionStatus.CredentialMissing,
                Error: new AppError(authorization.FallbackError, AppErrorStage.MeetingSummary, authorization.CanRetry));
        }

        var budget = ResolveTimeout(_requestTimeout, userMessage.Length);
        using var timeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCancellation.CancelAfter(budget);

        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var output = await SendOnceAsync(
                        authorization.Secret,
                        systemPrompt,
                        userMessage,
                        timeoutCancellation.Token).ConfigureAwait(false);
                    var trimmed = output?.Trim();
                    if (string.IsNullOrWhiteSpace(trimmed))
                    {
                        return new PromptCompletionResult(
                            PromptCompletionStatus.Empty,
                            Error: new AppError(AppErrorCode.PolishEmptyResponse, AppErrorStage.MeetingSummary, CanRetry: false));
                    }

                    return new PromptCompletionResult(PromptCompletionStatus.Succeeded, trimmed);
                }
                catch (CloudPolishException exception) when (
                    exception.CanRetry && attempt < RetryDelays.Length)
                {
                    await _delay(RetryDelays[attempt], timeoutCancellation.Token).ConfigureAwait(false);
                }
                catch (HttpRequestException) when (attempt < RetryDelays.Length)
                {
                    await _delay(RetryDelays[attempt], timeoutCancellation.Token).ConfigureAwait(false);
                }
                catch (CloudPolishException exception)
                {
                    return new PromptCompletionResult(
                        MapCloudCompletionStatus(exception.ErrorCode),
                        Error: new AppError(exception.ErrorCode, AppErrorStage.MeetingSummary, exception.CanRetry));
                }
                catch (HttpRequestException)
                {
                    return new PromptCompletionResult(
                        PromptCompletionStatus.Unavailable,
                        Error: new AppError(AppErrorCode.PolishProviderUnavailable, AppErrorStage.MeetingSummary, CanRetry: true));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new PromptCompletionResult(
                PromptCompletionStatus.Cancelled,
                Error: new AppError(AppErrorCode.Cancelled, AppErrorStage.MeetingSummary, CanRetry: false));
        }
        catch (OperationCanceledException)
        {
            return new PromptCompletionResult(
                PromptCompletionStatus.TimedOut,
                Error: new AppError(AppErrorCode.PolishTimedOut, AppErrorStage.MeetingSummary, CanRetry: true));
        }
        catch (Exception exception) when (exception is JsonException or IOException or InvalidOperationException)
        {
            return new PromptCompletionResult(
                PromptCompletionStatus.Failed,
                Error: new AppError(AppErrorCode.PolishBadRequest, AppErrorStage.MeetingSummary, CanRetry: false));
        }
    }

    private static PromptCompletionStatus MapCloudCompletionStatus(AppErrorCode errorCode) => errorCode switch
    {
        AppErrorCode.PolishInputTooLarge => PromptCompletionStatus.InputTooLarge,
        AppErrorCode.PolishOutputTruncated => PromptCompletionStatus.OutputTruncated,
        AppErrorCode.PolishEmptyResponse => PromptCompletionStatus.Empty,
        AppErrorCode.PolishTimedOut => PromptCompletionStatus.TimedOut,
        AppErrorCode.PolishCredentialMissing or
            AppErrorCode.PolishCredentialUnreadable or
            AppErrorCode.PolishChatGptPlanSessionExpired => PromptCompletionStatus.CredentialMissing,
        AppErrorCode.PolishProviderUnavailable => PromptCompletionStatus.Unavailable,
        AppErrorCode.Cancelled => PromptCompletionStatus.Cancelled,
        AppErrorCode.PolishApiKeyRejected or
            AppErrorCode.PolishAccessDenied or
            AppErrorCode.PolishQuotaExceeded or
            AppErrorCode.PolishModelUnavailable or
            AppErrorCode.PolishContentBlocked or
            AppErrorCode.PolishBadRequest or
            AppErrorCode.PolishChatGptPlanLimitReached or
            AppErrorCode.PolishChatGptPlanNotEligible or
            AppErrorCode.PolishChatGptPlanUseDisabled or
            AppErrorCode.PolishChatGptPlanAuthDenied => PromptCompletionStatus.Rejected,
        _ => PromptCompletionStatus.Failed,
    };

    /// <summary>
    /// Refuses to ask a cloud model what a word is likely to be misheard as.
    /// </summary>
    /// <remarks>
    /// IT USED TO ASK, AND THAT SENT THE DICTIONARY OUT. The suggestion prompt carries the spelling
    /// somebody typed AND the aliases they have already saved for it, which is their custom
    /// dictionary by another name. The Permissions page promises "dictionaries, snippets, and history
    /// stay on this PC", and a button that quietly posts them to a vendor breaks that promise as
    /// squarely as the polish path did.
    ///
    /// IT SURVIVED THE FIRST FIX BECAUSE IT IS CALLED SOMETHING ELSE. The test holding the cloud path
    /// to that promise looked for the word "Vocabulary"; this route is named "mishearing advice". A
    /// guard written around one spelling of a thing guards the spelling.
    ///
    /// THE FEATURE IS NOT LOST, IT IS LOCAL. EG-1 and Ollama both implement this and both run on
    /// this machine, which is where a question about somebody's own dictionary belongs. A cloud
    /// provider answers NotSupported, which is the same answer the app already handles for any
    /// option that cannot do this.
    ///
    /// WHAT THE OLD IMPLEMENTATION EXPLAINED, KEPT BECAUSE IT IS STILL TRUE OF THE LOCAL ONES:
    /// it reuses <see cref="SendOnceAsync"/> and nothing else from the polish path. That method is
    /// the one seam that is genuinely about talking to this vendor - the URL, the request shape, the
    /// place the answer lives in the response - and every subclass already has it right. Everything
    /// above it is polish policy: fallback text, safety comparison against the original, retries
    /// tuned for a user who is mid-dictation. None of that applies to a button press.
    ///
    /// NO RETRIES HERE, ON PURPOSE. Polishing retries because the alternative is the user losing the
    /// benefit of words they have already spoken. Nothing is at stake in a suggestion, the user is
    /// looking at the screen, and the honest answer to a failed ask is to say so immediately rather
    /// than to sit for another four seconds first.
    ///
    /// EVERY FAILURE IS THE SAME FAILURE TO THE PERSON WAITING. A missing key, a refused connection,
    /// a rate limit and a timeout all mean the suggestion did not arrive, so they are caught
    /// together rather than sorted into messages nobody can act on differently.
    /// </remarks>
    public Task<MishearingAdvice> SuggestAsync(
        string spokenForm,
        IReadOnlyList<string> existing,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(MishearingAdvice.None(MishearingAdviceStatus.NotSupported));

    protected abstract Task<string?> SendOnceAsync(
        string apiKey,
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken);

    protected static async Task<string> ReadErrorBodyAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        var body = await content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return body.Length <= 65_536 ? body : body[..65_536];
    }

    private protected static CloudPolishException ClassifyCommonStatus(
        HttpStatusCode statusCode,
        string body,
        bool ambiguousRateOrQuota = false)
    {
        var code = (int)statusCode;
        return code switch
        {
            401 => new(AppErrorCode.PolishApiKeyRejected, canRetry: false),
            403 => new(AppErrorCode.PolishAccessDenied, canRetry: false),
            404 => new(AppErrorCode.PolishModelUnavailable, canRetry: false),
            408 or 409 => new(AppErrorCode.PolishProviderServerError, canRetry: true),
            429 when !ambiguousRateOrQuota && body.Contains(
                "insufficient_quota",
                StringComparison.OrdinalIgnoreCase) =>
                new(AppErrorCode.PolishQuotaExceeded, canRetry: false),
            429 => new(AppErrorCode.PolishRateLimited, canRetry: true),
            >= 500 and <= 599 => new(AppErrorCode.PolishProviderServerError, canRetry: true),
            >= 400 and <= 499 => new(AppErrorCode.PolishBadRequest, canRetry: false),
            _ => new(AppErrorCode.PolishFailed, canRetry: false),
        };
    }

    protected static string? CleanOutput(string? content)
    {
        // PREAMBLE STRIPPING LIVES IN ONE PLACE NOW, AND IT IS NOT HERE. This ran before the shared
        // guard and without the person's own words, so it deleted a heading somebody actually
        // dictated - "Here is the plan:" - and nothing downstream could tell it had happened.
        // PolishOutputGuard.StripPreamble knows what was said and is the only place allowed to
        // remove a line because of how it looks.
        var result = content?.Trim();
        return string.IsNullOrWhiteSpace(result) ? null : result;
    }

    private static PolishAttemptStatus StatusFor(AppErrorCode errorCode) => errorCode switch
    {
        AppErrorCode.PolishInputTooLarge => PolishAttemptStatus.InputTooLarge,
        AppErrorCode.PolishTimedOut => PolishAttemptStatus.TimedOut,
        AppErrorCode.PolishCredentialMissing or
            AppErrorCode.PolishCredentialUnreadable or
            AppErrorCode.PolishProviderUnavailable => PolishAttemptStatus.Unavailable,
        _ => PolishAttemptStatus.Failed,
    };

    private static PolishResult Fallback(
        ProcessedText input,
        PolishAttemptStatus status,
        AppErrorCode errorCode,
        Stopwatch timer,
        bool canRetry = true)
    {
        timer.Stop();
        return new PolishResult(
            input,
            status,
            new AppError(errorCode, AppErrorStage.CloudPolish, canRetry),
            timer.ElapsedMilliseconds);
    }

    public ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            _httpClient.Dispose();
        }

        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// The last step before the person's words leave this PC: once the choice that built the provider has
/// moved, nothing more is sent. A retry, the next piece of a long text and the next part of a meeting
/// summary all pass here. Ref: #652.
/// </summary>
internal sealed class OnlyWhileChosenHandler(Func<bool> stillChosen, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        stillChosen()
            ? base.SendAsync(request, cancellationToken)
            : throw new CloudPolishException(AppErrorCode.Cancelled, canRetry: false);
}

internal sealed class CloudPolishException(AppErrorCode errorCode, bool canRetry) : Exception
{
    public AppErrorCode ErrorCode { get; } = errorCode;

    public bool CanRetry { get; } = canRetry;
}
