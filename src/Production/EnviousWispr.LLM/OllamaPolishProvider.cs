using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.LLM;

public sealed record OllamaPolishOptions(
    string? Endpoint,
    string ModelId,
    TimeSpan? RequestTimeout = null,

    // Asked before each request is sent; false once the saved choice names another place. Ref: #652.
    Func<bool>? StillChosen = null,

    // How long Ollama holds the model in memory after a request; it goes by the last one it was sent, so this
    // is asked for each request. Null for the resident time.
    Func<string>? KeepAlive = null)
{
    public const string ResidentKeepAlive = "60m";

    public TimeSpan EffectiveRequestTimeout => RequestTimeout ?? TimeSpan.FromSeconds(15);
}

public sealed class OllamaPolishProvider : IPolishProvider, IPromptCompletionProvider, IMishearingAdvisor
{
    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];

    private readonly OllamaApiClient _apiClient;
    private readonly OllamaPolishOptions _options;
    private readonly TimeSpan _requestTimeout;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly Lock _warmupLock = new();
    private CancellationTokenSource? _activeWarmupCts;
    private bool _disposed;

    public OllamaPolishProvider(
        OllamaPolishOptions options,
        HttpMessageHandler? messageHandler = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TimeSpan? readinessTimeout = null,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _requestTimeout = options.EffectiveRequestTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_requestTimeout, TimeSpan.Zero);
        _apiClient = new OllamaApiClient(
            options.Endpoint,
            messageHandler,
            readinessTimeout);
        _delay = delay ?? Task.Delay;
        _clock = clock ?? TimeProvider.System;
    }

    public string ProviderId => "ollama";

    public IModelCatalog ModelCatalog => _apiClient;

    public Task<OllamaDiscoveryResult> ProbeHealthAsync(
        CancellationToken cancellationToken = default) =>
        _apiClient.DiscoverAsync(cancellationToken);

    public Task<OllamaModelReadinessResult> ProbeModelAsync(
        CancellationToken cancellationToken = default) =>
        _apiClient.ProbeModelAsync(_options.ModelId, cancellationToken);

    public async Task<EnviousWispr.Core.Polish.OllamaWarmupOutcome> WarmUpAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationTokenSource? previous;
        lock (_warmupLock)
        {
            previous = _activeWarmupCts;
            _activeWarmupCts = linked;
        }

        TryCancel(previous);
        try
        {
            await _requestGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                return await _apiClient.WarmUpAsync(_options.ModelId, linked.Token).ConfigureAwait(false);
            }
            finally
            {
                _requestGate.Release();
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            return EnviousWispr.Core.Polish.OllamaWarmupOutcome.Cancelled;
        }
        finally
        {
            lock (_warmupLock)
            {
                if (ReferenceEquals(_activeWarmupCts, linked))
                {
                    _activeWarmupCts = null;
                }
            }
        }
    }

    private void CancelActiveWarmup()
    {
        CancellationTokenSource? active;
        lock (_warmupLock)
        {
            active = _activeWarmupCts;
            _activeWarmupCts = null;
        }

        TryCancel(active);
    }

    private static void TryCancel(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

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

        CancelActiveWarmup();
        var timer = Stopwatch.StartNew();
        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var readiness = await _apiClient.ProbeModelAsync(
                _options.ModelId,
                cancellationToken).ConfigureAwait(false);
            if (readiness.Readiness != OllamaModelReadiness.Ready || readiness.Model is null)
            {
                return Fallback(
                    request.Input,
                    PolishAttemptStatus.Unavailable,
                    readiness.Error ?? new AppError(
                        AppErrorCode.PolishProviderUnavailable,
                        AppErrorStage.LocalPolish,
                        CanRetry: true),
                    timer);
            }

            var maxWords = readiness.Model.IsRemote
                ? PolishChunker.MaximumCloudWordsPerChunk
                : PolishChunker.MaximumLocalWordsPerChunk;
            var maxUtf8Bytes = PolishChunker.MaximumBytesForWords(maxWords);
            var pieces = PolishChunker.SplitByBudget(request.Input.Text, maxWords, maxUtf8Bytes);
            var expectedLanguage = request.DetectedLanguage ?? request.RecognitionLanguage;
            // ONE LIMIT FOR ALL THE PIECES, SO IT GROWS WITH THE TEXT, by the built-in engine's own rule (#665):
            // a few-minute dictation in several pieces had the 15 seconds of one short sentence.
            using var deadline = new CancellationTokenSource(
                EgOnePolishProvider.ResolveInferenceTimeout(_requestTimeout, request.Input.Text.Length), _clock);
            using var attemptTimeout =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

            var effectiveExpectedLanguage = readiness.Model.IsRemote && request.TranslationTarget is not null
                ? request.TranslationTarget.Code
                : expectedLanguage;

            if (pieces.Count <= 1)
            {
                var singleResult = await PolishSegmentAsync(
                    request.Input,
                    request.Vocabulary,
                    request.NameLanguage ? request.RecognitionLanguage : null,
                    request.TargetAppName,
                    effectiveExpectedLanguage,
                    request.TranslationTarget,
                    readiness.Model,
                    timer,
                    applyLeadingMarkerRepair: true,
                    attemptTimeout.Token,
                    cancellationToken).ConfigureAwait(false);
                timer.Stop();
                return singleResult;
            }

            var assembled = new System.Text.StringBuilder(request.Input.Text.Length);
            foreach (var piece in pieces)
            {
                if (string.IsNullOrWhiteSpace(piece.Text))
                {
                    assembled.Append(piece.Text).Append(piece.SeparatorAfter);
                    continue;
                }

                var pieceInput = new ProcessedText(request.Input.SessionId, piece.Text);
                var pieceResult = await PolishSegmentAsync(
                    pieceInput,
                    request.Vocabulary,
                    request.NameLanguage ? request.RecognitionLanguage : null,
                    request.TargetAppName,
                    effectiveExpectedLanguage,
                    request.TranslationTarget,
                    readiness.Model,
                    timer,
                    applyLeadingMarkerRepair: false,
                    attemptTimeout.Token,
                    cancellationToken).ConfigureAwait(false);
                if (pieceResult.UsedFallback)
                {
                    return Fallback(
                        request.Input,
                        pieceResult.Status,
                        pieceResult.Error?.Code ?? AppErrorCode.PolishFailed,
                        timer,
                        pieceResult.Error?.CanRetry ?? true);
                }

                assembled.Append(pieceResult.Output.Text).Append(piece.SeparatorAfter);
            }

            var finalText = LeadingMarkerRepair.Repair(
                request.Input.Text,
                assembled.ToString(),
                effectiveExpectedLanguage);
            if (!EgOnePolishProvider.IsSafeOutput(
                    request.Input.Text,
                    finalText,
                    allowCrossScriptCompact: readiness.Model.IsRemote && request.TranslationTarget is not null))
            {
                return Fallback(
                    request.Input,
                    PolishAttemptStatus.Failed,
                    AppErrorCode.PolishEmptyResponse,
                    timer,
                    canRetry: false);
            }

            timer.Stop();
            var unchanged = string.Equals(request.Input.Text, finalText, StringComparison.Ordinal);
            return new PolishResult(
                new ProcessedText(request.Input.SessionId, finalText),
                unchanged
                    ? PolishAttemptStatus.Unchanged
                    : PolishAttemptStatus.Polished,
                ElapsedMilliseconds: timer.ElapsedMilliseconds,
                WasTranslated: readiness.Model.IsRemote && request.TranslationTarget is not null && !unchanged);
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private async Task<PolishResult> PolishSegmentAsync(
        ProcessedText segmentInput,
        IReadOnlyList<string>? vocabulary,
        string? recognitionLanguage,
        string? targetAppName,
        string? expectedLanguage,
        DictationTranslationTarget? translationTarget,
        OllamaModelInfo model,
        Stopwatch timer,
        bool applyLeadingMarkerRepair,
        CancellationToken timeoutToken,
        CancellationToken callerCancellationToken)
    {
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var output = await SendOnceAsync(
                        segmentInput.Text,
                        vocabulary,
                        recognitionLanguage,
                        targetAppName,
                        translationTarget,
                        model,
                        timeoutToken).ConfigureAwait(false);
                    if (LooksLikeCodeOutput(output))
                    {
                        return Fallback(
                            segmentInput,
                            PolishAttemptStatus.Failed,
                            AppErrorCode.PolishFailed,
                            timer,
                            canRetry: false);
                    }

                    output = CleanOutput(output);
                    if (output is null)
                    {
                        return Fallback(
                            segmentInput,
                            PolishAttemptStatus.Failed,
                            AppErrorCode.PolishEmptyResponse,
                            timer,
                            canRetry: false);
                    }

                    if (applyLeadingMarkerRepair)
                    {
                        output = LeadingMarkerRepair.Repair(segmentInput.Text, output, expectedLanguage);
                    }

                    if (!EgOnePolishProvider.IsSafeOutput(
                            segmentInput.Text,
                            output,
                            allowCrossScriptCompact: model.IsRemote && translationTarget is not null))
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
                        WasTranslated: model.IsRemote && translationTarget is not null && !unchanged);
                }
                catch (OllamaPolishException exception) when (
                    exception.CanRetry && attempt < RetryDelays.Length)
                {
                    await _delay(RetryDelays[attempt], timeoutToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    exception is HttpRequestException or IOException &&
                    attempt < RetryDelays.Length)
                {
                    await _delay(RetryDelays[attempt], timeoutToken).ConfigureAwait(false);
                }
                catch (OllamaPolishException exception)
                {
                    return Fallback(
                        segmentInput,
                        StatusFor(exception.ErrorCode),
                        exception.ErrorCode,
                        timer,
                        exception.CanRetry);
                }
                catch (Exception exception) when (exception is HttpRequestException or IOException)
                {
                    return Fallback(
                        segmentInput,
                        PolishAttemptStatus.Unavailable,
                        AppErrorCode.PolishProviderUnavailable,
                        timer);
                }
            }
        }
        catch (OperationCanceledException) when (!callerCancellationToken.IsCancellationRequested)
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
        catch (JsonException)
        {
            return Fallback(
                segmentInput,
                PolishAttemptStatus.Failed,
                AppErrorCode.PolishBadRequest,
                timer,
                canRetry: false);
        }
    }

    // The window a summary is run with, and the first Ollama that can be told not to cut what overflows it (#700).
    private const int WholePromptContextTokens = 8_192;
    private static readonly Version OldestVersionForWholePrompts = new(0, 12, 6);

    public async Task<PromptCompletionResult> CompletePromptAsync(
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(systemPrompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(userMessage);

        CancelActiveWarmup();
        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var readiness = await _apiClient.ProbeModelAsync(_options.ModelId, cancellationToken)
                .ConfigureAwait(false);
            if (readiness.Readiness != OllamaModelReadiness.Ready || readiness.Model is null)
            {
                return new PromptCompletionResult(
                    PromptCompletionStatus.Unavailable,
                    Error: readiness.Error ?? new AppError(
                        AppErrorCode.PolishProviderUnavailable,
                        AppErrorStage.MeetingSummary,
                        CanRetry: true));
            }

            // A version that cannot be read is refused too: an older Ollama cuts a long meeting and says nothing.
            if (await _apiClient.ReadVersionAsync(cancellationToken).ConfigureAwait(false) is not { } version ||
                version < OldestVersionForWholePrompts)
            {
                return new PromptCompletionResult(
                    PromptCompletionStatus.Unavailable,
                    Error: new AppError(AppErrorCode.PolishServerOutdated, AppErrorStage.MeetingSummary, CanRetry: true));
            }

            using var timeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCancellation.CancelAfter(_requestTimeout);

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var reply = await SendOnceAsync(
                        userMessage,
                        systemPrompt,
                        userMessage,
                        readiness.Model,
                        timeoutCancellation.Token,
                        wholePrompt: true).ConfigureAwait(false);
                    var trimmed = reply.Trim();
                    if (string.IsNullOrWhiteSpace(trimmed))
                    {
                        return new PromptCompletionResult(
                            PromptCompletionStatus.Empty,
                            Error: new AppError(AppErrorCode.PolishEmptyResponse, AppErrorStage.MeetingSummary, CanRetry: false));
                    }

                    return new PromptCompletionResult(PromptCompletionStatus.Succeeded, trimmed);
                }
                catch (OllamaPolishException exception) when (
                    exception.CanRetry && attempt < RetryDelays.Length)
                {
                    await _delay(RetryDelays[attempt], timeoutCancellation.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    exception is HttpRequestException or IOException &&
                    attempt < RetryDelays.Length)
                {
                    await _delay(RetryDelays[attempt], timeoutCancellation.Token).ConfigureAwait(false);
                }
                catch (OllamaPolishException exception)
                {
                    var status = exception.ErrorCode switch
                    {
                        AppErrorCode.PolishInputTooLarge => PromptCompletionStatus.InputTooLarge,
                        AppErrorCode.PolishOutputTruncated => PromptCompletionStatus.OutputTruncated,
                        AppErrorCode.PolishEmptyResponse => PromptCompletionStatus.Empty,
                        AppErrorCode.PolishTimedOut => PromptCompletionStatus.TimedOut,
                        AppErrorCode.Cancelled => PromptCompletionStatus.Cancelled,
                        AppErrorCode.PolishEndpointInvalid or
                            AppErrorCode.PolishProviderUnavailable or
                            AppErrorCode.PolishModelUnavailable or
                            AppErrorCode.PolishRemoteModelDisallowed => PromptCompletionStatus.Unavailable,
                        _ => PromptCompletionStatus.Failed,
                    };
                    return new PromptCompletionResult(
                        status,
                        Error: new AppError(exception.ErrorCode, AppErrorStage.MeetingSummary, exception.CanRetry));
                }
                catch (Exception exception) when (exception is HttpRequestException or IOException)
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
        catch (JsonException)
        {
            return new PromptCompletionResult(
                PromptCompletionStatus.Failed,
                Error: new AppError(AppErrorCode.PolishBadRequest, AppErrorStage.MeetingSummary, CanRetry: false));
        }
        finally
        {
            _requestGate.Release();
        }
    }

    /// <summary>Asks the local model what a word is likely to be misheard as.</summary>
    /// <remarks>
    /// The same shape as the cloud providers': probe, one call, parse, and no retries, because
    /// nothing is at stake in a suggestion and the user is looking at the screen while it runs.
    ///
    /// A model that is not installed or not running is reported as Failed rather than NotSupported.
    /// The distinction matters to the person reading the message - NotSupported means "this choice
    /// can never do this", which is a reason to switch, while Failed means "it did not work this
    /// time", which is a reason to check Ollama is running and press it again.
    /// </remarks>
    public async Task<MishearingAdvice> SuggestAsync(
        string spokenForm,
        IReadOnlyList<string> existing,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(existing);
        if (string.IsNullOrWhiteSpace(spokenForm))
        {
            return MishearingAdvice.None(MishearingAdviceStatus.NothingUsable);
        }

        CancelActiveWarmup();
        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var readiness = await _apiClient.ProbeModelAsync(_options.ModelId, cancellationToken)
                .ConfigureAwait(false);
            if (readiness.Readiness != OllamaModelReadiness.Ready || readiness.Model is null)
            {
                return MishearingAdvice.None(MishearingAdviceStatus.Failed);
            }

            if (readiness.Model.IsRemote)
            {
                return MishearingAdvice.None(MishearingAdviceStatus.NotSupported);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_requestTimeout);

            string reply;
            try
            {
                reply = await SendOnceAsync(
                    spokenForm,
                    AliasSuggestionPrompt.SystemPrompt,
                    AliasSuggestionPrompt.BuildUserMessage(spokenForm, existing),
                    readiness.Model,
                    timeout.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is OllamaPolishException or HttpRequestException or OperationCanceledException
                    or JsonException)
            {
                return MishearingAdvice.None(MishearingAdviceStatus.Failed);
            }

            var suggestions = AliasSuggestions.Parse(reply, spokenForm, existing);
            return suggestions.Count == 0
                ? MishearingAdvice.None(MishearingAdviceStatus.NothingUsable)
                : new MishearingAdvice(MishearingAdviceStatus.Suggested, suggestions);
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private async Task<string> SendOnceAsync(
        string transcript,
        IReadOnlyList<string>? vocabulary,
        string? recognitionLanguage,
        string? targetAppName,
        DictationTranslationTarget? translationTarget,
        OllamaModelInfo model,
        CancellationToken cancellationToken)
    {
        if (model.IsRemote)
        {
            var wordCount = transcript.Split(
                (char[]?)null,
                StringSplitOptions.RemoveEmptyEntries).Length;
            return await SendOnceAsync(
                transcript,
                CloudPolishPrompt.BuildSystemPrompt(
                    recognitionLanguage,
                    wordCount,
                    targetAppName,
                    translationTarget),
                CloudPolishPrompt.BuildUserMessage(transcript, translationTarget),
                model,
                cancellationToken).ConfigureAwait(false);
        }

        return await SendOnceAsync(
            transcript,
            OllamaLocalPrompt.BuildSystemPrompt(vocabulary, recognitionLanguage, targetAppName),
            OllamaLocalPrompt.BuildUserMessage(transcript, vocabulary),
            model,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// One call to the local model, with the instruction supplied by the caller.
    /// </summary>
    /// <remarks>
    /// The prompt used to be read from a constant inside this method, which meant the only thing
    /// this model could ever be asked was to clean a transcript. Passing it in changes nothing about
    /// the polish path - it hands over exactly the constants that were hard-coded here - and lets
    /// the same connection answer a different question.
    ///
    /// <paramref name="transcript"/> stays a separate argument from the user message because it
    /// sizes the reply budget, and the two are not the same string once the caller is asking a
    /// question rather than submitting text to be rewritten.
    /// </remarks>
    private async Task<string> SendOnceAsync(
        string transcript,
        string systemPrompt,
        string userMessage,
        OllamaModelInfo model,
        CancellationToken cancellationToken,
        bool wholePrompt = false)
    {
        if (_options.StillChosen?.Invoke() == false)
        {
            throw new OllamaPolishException(AppErrorCode.Cancelled, canRetry: false);
        }

        var endpoint = _apiClient.Endpoint ??
            throw new OllamaPolishException(AppErrorCode.PolishEndpointInvalid, canRetry: false);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, "api/chat"));
        var floor = model.SupportsThinking == false ? 256 : 2_048;
        // An East Asian character costs about a token of its own; a third of one cut the reply off (#665).
        var eastAsian = transcript.Count(character => character >= '\u2E80');
        var maximumOutputTokens = Math.Max(eastAsian + (transcript.Length - eastAsian) / 3 + 100, floor);
        var options = new Dictionary<string, object>
        {
            ["num_predict"] = maximumOutputTokens,
            ["temperature"] = 0,
        };
        var body = new Dictionary<string, object?>
        {
            ["model"] = model.Id,
            ["messages"] = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userMessage },
            },
            ["stream"] = false,
            ["keep_alive"] = _options.KeepAlive?.Invoke() ?? OllamaPolishOptions.ResidentKeepAlive,
            ["options"] = options,
        };
        if (wholePrompt)
        {
            // Ollama's own window is as small as 4,096 tokens, and it drops the middle of a longer prompt.
            options["num_ctx"] = WholePromptContextTokens;
            body["truncate"] = false;
            body["shift"] = false;
        }

        if (model.SupportsThinking == true)
        {
            body["think"] = "low";
        }

        request.Content = JsonContent.Create(body);
        using var response = await _apiClient.SendAsync(request, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            if (wholePrompt &&
                response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge &&
                SaysTooLong(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)))
            {
                throw new OllamaPolishException(AppErrorCode.PolishInputTooLarge, canRetry: false);
            }

            throw Classify(response.StatusCode);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(
            stream,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        if (root.TryGetProperty("done_reason", out var doneReason) &&
            doneReason.ValueKind == JsonValueKind.String &&
            !string.Equals(doneReason.GetString(), "stop", StringComparison.OrdinalIgnoreCase))
        {
            throw new OllamaPolishException(
                AppErrorCode.PolishOutputTruncated,
                canRetry: false);
        }

        if (!root.TryGetProperty("message", out var message) ||
            message.ValueKind != JsonValueKind.Object ||
            !message.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(content.GetString()))
        {
            throw new OllamaPolishException(AppErrorCode.PolishEmptyResponse, canRetry: false);
        }

        return content.GetString()!;
    }

    // Ollama's words for a prompt longer than the window, one for each of its runners.
    private static bool SaysTooLong(string answer) =>
        answer.Contains("exceeds the context length", StringComparison.OrdinalIgnoreCase) ||
        answer.Contains("longer than the context length", StringComparison.OrdinalIgnoreCase) ||
        answer.Contains("exceeds the available context", StringComparison.OrdinalIgnoreCase);

    private static OllamaPolishException Classify(HttpStatusCode statusCode) =>
        (int)statusCode switch
        {
            401 => new(AppErrorCode.PolishApiKeyRejected, canRetry: false),
            402 => new(AppErrorCode.PolishQuotaExceeded, canRetry: false),
            403 => new(AppErrorCode.PolishAccessDenied, canRetry: false),
            404 => new(AppErrorCode.PolishModelUnavailable, canRetry: false),
            408 or 409 => new(AppErrorCode.PolishProviderServerError, canRetry: true),
            429 => new(AppErrorCode.PolishRateLimited, canRetry: true),
            >= 500 and <= 599 => new(AppErrorCode.PolishProviderServerError, canRetry: true),
            >= 400 and <= 499 => new(AppErrorCode.PolishBadRequest, canRetry: false),
            _ => new(AppErrorCode.PolishFailed, canRetry: false),
        };

    internal static bool LooksLikeCodeOutput(string output)
    {
        var trimmed = output.TrimStart();
        return trimmed.StartsWith("```", StringComparison.Ordinal) ||
            trimmed.StartsWith("~~~", StringComparison.Ordinal);
    }

    internal static string? CleanOutput(string? content)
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
        AppErrorCode.PolishTimedOut => PolishAttemptStatus.TimedOut,
        AppErrorCode.PolishEndpointInvalid or
            AppErrorCode.PolishProviderUnavailable or
            AppErrorCode.PolishModelUnavailable or
            AppErrorCode.PolishRemoteModelDisallowed => PolishAttemptStatus.Unavailable,
        _ => PolishAttemptStatus.Failed,
    };

    private static PolishResult Fallback(
        ProcessedText input,
        PolishAttemptStatus status,
        AppError error,
        Stopwatch timer) =>
        Fallback(input, status, error.Code, timer, error.CanRetry);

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
            new AppError(errorCode, AppErrorStage.LocalPolish, canRetry),
            timer.ElapsedMilliseconds);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            CancelActiveWarmup();
            await _apiClient.DisposeAsync().ConfigureAwait(false);
        }

        GC.SuppressFinalize(this);
    }
}

internal sealed class OllamaPolishException(AppErrorCode errorCode, bool canRetry) : Exception
{
    public AppErrorCode ErrorCode { get; } = errorCode;

    public bool CanRetry { get; } = canRetry;
}
