using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Networking;

namespace EnviousWispr.LLM.EgM;

public sealed record EgMSummaryProviderExecutionInfo(
    EgMRuntimeMode RuntimeMode,
    EgMStartFailure StartFailure,
    IReadOnlyList<EgMLoraAdapterInfo> VerifiedLoraAdapters,
    bool UsedCpuFallback,
    int AttemptCount);

/// <summary>
/// EG-M meeting summary provider implementing <see cref="IEgMSummaryProvider"/>,
/// <see cref="IPromptCompletionProvider"/>, and structured <see cref="SummarizeAsync(EgMSummaryGenerationRequest, IPromptCompletionProvider?, CancellationToken)"/>
/// over the private per-attempt <see cref="EgMServerManager"/> and the <c>v5.2m</c> recipe in
/// <see cref="EgMSummaryRecipe"/>.
/// </summary>
public sealed class EgMSummaryProvider : IEgMSummaryProvider
{
    private readonly IEgMServerRuntime _runtime;
    private readonly EgMServerOptions _options;
    private readonly HttpClient _httpClient;
    private readonly TimeSpan _callTimeout;
    private readonly TimeSpan _slotPollInterval;
    private readonly bool _ownsRuntime;
    private bool _disposed;

    public EgMSummaryProvider(
        EgMServerOptions options,
        HttpMessageHandler? messageHandler = null,
        TimeSpan? callTimeout = null)
        : this(
            new EgMServerManager(options ?? throw new ArgumentNullException(nameof(options)), messageHandler),
            options,
            messageHandler,
            callTimeout,
            slotPollInterval: TimeSpan.FromMilliseconds(450),
            ownsRuntime: true)
    {
    }

    public EgMSummaryProvider(
        IEgMServerRuntime runtime,
        EgMServerOptions options,
        HttpMessageHandler? messageHandler = null,
        TimeSpan? callTimeout = null,
        bool ownsRuntime = true)
        : this(
            runtime,
            options,
            messageHandler,
            callTimeout,
            slotPollInterval: TimeSpan.FromMilliseconds(450),
            ownsRuntime)
    {
    }

    internal EgMSummaryProvider(
        IEgMServerRuntime runtime,
        EgMServerOptions options,
        HttpMessageHandler? messageHandler,
        TimeSpan? callTimeout,
        TimeSpan slotPollInterval,
        bool ownsRuntime = true)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(options);
        _runtime = runtime;
        _options = options;
        _callTimeout = callTimeout ?? EgMRuntimeDefaults.DefaultCallTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_callTimeout, TimeSpan.Zero);
        _slotPollInterval = slotPollInterval;
        _ownsRuntime = ownsRuntime;
        _httpClient = SharedHttpClients.CreateClient(
            messageHandler,
            HttpClientProfile.NoRedirectNoCookies,
            Timeout.InfiniteTimeSpan);
    }

    public string ProviderId => EgMRuntimeDefaults.ModelId;

    public EgMSummaryProviderExecutionInfo? LastExecutionInfo { get; private set; }

    public EgMRuntimeDiagnostics GetRuntimeDiagnostics() => _runtime.GetDiagnostics();

    public Task StopAsync(CancellationToken cancellationToken = default) =>
        _runtime.StopAsync(cancellationToken);

    public void TerminateImmediately() => _runtime.TerminateImmediately();

    public async Task<PromptCompletionResult> CompletePromptAsync(
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(systemPrompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(userMessage);

        EgMServerLease? lease = null;
        try
        {
            lease = await _runtime.BorrowAsync(cancellationToken).ConfigureAwait(false);
            CaptureDiagnostics();
            if (lease is null)
            {
                return new PromptCompletionResult(
                    PromptCompletionStatus.Unavailable,
                    Error: new AppError(
                        MapStartFailureCode(_runtime.LastStartFailure),
                        AppErrorStage.MeetingSummary,
                        CanRetry: true));
            }

            return await CompleteAgainstEndpointAsync(
                lease.Endpoint,
                stage: "prompt",
                [new("system", systemPrompt), new("user", userMessage)],
                _callTimeout,
                progress: null,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new PromptCompletionResult(
                PromptCompletionStatus.Cancelled,
                Error: new AppError(AppErrorCode.Cancelled, AppErrorStage.MeetingSummary, CanRetry: false));
        }
        finally
        {
            if (lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task<PromptCompletionResult> SummarizeAsync(
        EgMSummaryRequest request,
        IPromptCompletionProvider? callTransport,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);

        var generationRequest = new EgMSummaryGenerationRequest(
            Transcript: request.Transcript,
            Notes: request.Notes,
            Facts: request.CreatedAtUtc != default
                ? new EgMSummaryPromptFacts(
                    StartedAt: request.CreatedAtUtc,
                    UserName: request.UserName,
                    UserContext: request.UserContext)
                : null,
            CallWithLine: request.CallWithLine,
            SpeakerNames: request.SpeakerNames,
            UserName: request.UserName,
            UserContext: request.UserContext,
            CustomVocabularyHint: request.CustomVocabularyHint,
            LanguageCode: request.LanguageCode,
            HasUserTypedTitle: request.HasUserTypedTitle,
            ContextTokens: _options.ContextTokens);

        EgMSummaryGenerationResult result;
        try
        {
            result = await SummarizeAsync(generationRequest, callTransport, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new PromptCompletionResult(
                PromptCompletionStatus.Cancelled,
                Error: new AppError(AppErrorCode.Cancelled, AppErrorStage.MeetingSummary, CanRetry: false));
        }

        if (result.Succeeded && !string.IsNullOrWhiteSpace(result.SummaryText))
        {
            return new PromptCompletionResult(
                PromptCompletionStatus.Succeeded,
                FormatCompletionAnswer(result, request.HasUserTypedTitle));
        }

        var status = MapGenerationFailureStatus(result.FailureReason);
        var error = result.Error ?? new AppError(
            MapGenerationFailureCode(result.FailureReason),
            AppErrorStage.MeetingSummary,
            CanRetry: status is PromptCompletionStatus.TimedOut or PromptCompletionStatus.Unavailable or PromptCompletionStatus.OutputTruncated or PromptCompletionStatus.Empty or PromptCompletionStatus.Failed);
        return new PromptCompletionResult(status, Error: error);
    }

    public async Task<EgMSummaryGenerationResult> SummarizeAsync(
        EgMSummaryGenerationRequest request,
        IPromptCompletionProvider? callTransport = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);

        var timer = Stopwatch.StartNew();
        if (callTransport is not null)
        {
            var effectiveRequest = request with
            {
                CallTimeout = request.CallTimeout ?? _callTimeout,
            };
            return await EgMSummaryRecipe.ExecuteAsync(
                effectiveRequest,
                (call, ct) => callTransport.CompletePromptAsync(call.SystemPrompt, call.UserMessage, ct),
                cancellationToken).ConfigureAwait(false);
        }

        EgMServerLease? lease = null;
        try
        {
            request.Progress?.Report(new EgMSummaryProgress(EgMSummaryProgressStage.StartingEngine, 0.08));
            lease = await _runtime.BorrowAsync(cancellationToken).ConfigureAwait(false);
            CaptureDiagnostics();

            if (lease is null)
            {
                var startFailure = _runtime.LastStartFailure;
                var errorCode = MapStartFailureCode(startFailure);
                return EgMSummaryGenerationResult.Failed(
                    EgMSummaryFailureReason.ProviderUnavailable,
                    new AppError(errorCode, AppErrorStage.MeetingSummary, CanRetry: true),
                    runtimeMode: LastExecutionInfo?.RuntimeMode,
                    startFailure: startFailure,
                    verifiedLoraAdapters: LastExecutionInfo?.VerifiedLoraAdapters,
                    elapsedMilliseconds: timer.ElapsedMilliseconds);
            }

            request.Progress?.Report(new EgMSummaryProgress(EgMSummaryProgressStage.ReadingTranscript, 0.18));
            var endpoint = lease.Endpoint;
            var effectiveRequest = request with
            {
                ContextTokens = endpoint.ContextTokens,
                CallTimeout = request.CallTimeout ?? _callTimeout,
            };

            var recipeResult = await EgMSummaryRecipe.ExecuteAsync(
                effectiveRequest,
                (call, ct) => CompleteAgainstEndpointAsync(
                    endpoint,
                    call.Stage,
                    call.Messages,
                    effectiveRequest.EffectiveCallTimeout,
                    request.Progress,
                    ct),
                cancellationToken).ConfigureAwait(false);

            return recipeResult with
            {
                RuntimeMode = endpoint.RuntimeMode,
                StartFailure = EgMStartFailure.None,
                VerifiedLoraAdapters = endpoint.LoraAdapters,
                ElapsedMilliseconds = timer.ElapsedMilliseconds,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return EgMSummaryGenerationResult.Failed(
                EgMSummaryFailureReason.Cancelled,
                new AppError(AppErrorCode.Cancelled, AppErrorStage.MeetingSummary, CanRetry: false),
                runtimeMode: LastExecutionInfo?.RuntimeMode,
                startFailure: LastExecutionInfo?.StartFailure ?? EgMStartFailure.None,
                verifiedLoraAdapters: LastExecutionInfo?.VerifiedLoraAdapters,
                elapsedMilliseconds: timer.ElapsedMilliseconds);
        }
        finally
        {
            if (lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<PromptCompletionResult> CompleteAgainstEndpointAsync(
        EgMServerEndpoint endpoint,
        string stage,
        IReadOnlyList<EgMSummaryMessage> messages,
        TimeSpan timeout,
        IProgress<EgMSummaryProgress>? progress,
        CancellationToken cancellationToken)
    {
        var band = ProgressBand.For(stage);
        var isAudit = string.Equals(stage, "pass2_audit", StringComparison.Ordinal);
        var initialStage = isAudit
            ? EgMSummaryProgressStage.CheckingDetails
            : string.Equals(stage, "pass1_reduce", StringComparison.Ordinal)
                ? EgMSummaryProgressStage.WritingSummary
                : EgMSummaryProgressStage.ReadingTranscript;
        progress?.Report(new EgMSummaryProgress(initialStage, band.Start, band.Part, band.TotalParts));

        bool[] thinkingAttempts = _options.EnableReasoning ? [true, false] : [false];
        var isMap = stage.StartsWith("map", StringComparison.Ordinal);

        for (var i = 0; i < thinkingAttempts.Length; i++)
        {
            var attemptThink = thinkingAttempts[i];
            var hasFallbackAttempt = i + 1 < thinkingAttempts.Length;
            cancellationToken.ThrowIfCancellationRequested();

            var maxTokens = isMap ? 1_792 : (attemptThink ? 3_072 : 2_304);
            var payload = new
            {
                messages = messages.Select(m => new { role = m.Role, content = m.Content }).ToArray(),
                max_tokens = maxTokens,
                temperature = 0,
                stream = false,
                chat_template_kwargs = new { enable_thinking = attemptThink },
            };

            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestCts.CancelAfter(timeout);

            using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(requestCts.Token);
            var pollTask = progress is not null
                ? PollSlotsAsync(endpoint, band, isAudit, progress, pollCts.Token)
                : Task.CompletedTask;

            HttpResponseMessage response;
            try
            {
                using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint.ChatCompletionsUri);
                httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.AuthToken);
                httpRequest.Content = JsonContent.Create(payload);
                response = await _httpClient.SendAsync(
                    httpRequest,
                    HttpCompletionOption.ResponseContentRead,
                    requestCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await StopPollAsync(pollCts, pollTask).ConfigureAwait(false);
                return new PromptCompletionResult(
                    PromptCompletionStatus.Cancelled,
                    Error: new AppError(AppErrorCode.Cancelled, AppErrorStage.MeetingSummary, CanRetry: false));
            }
            catch (OperationCanceledException)
            {
                await StopPollAsync(pollCts, pollTask).ConfigureAwait(false);
                return new PromptCompletionResult(
                    PromptCompletionStatus.TimedOut,
                    Error: new AppError(AppErrorCode.PolishTimedOut, AppErrorStage.MeetingSummary, CanRetry: true));
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException)
            {
                await StopPollAsync(pollCts, pollTask).ConfigureAwait(false);
                return new PromptCompletionResult(
                    PromptCompletionStatus.Unavailable,
                    Error: new AppError(AppErrorCode.PolishProviderUnavailable, AppErrorStage.MeetingSummary, CanRetry: true));
            }

            await StopPollAsync(pollCts, pollTask).ConfigureAwait(false);

            using (response)
            {
                var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    if (response.StatusCode == HttpStatusCode.BadRequest && IsContextOverflow(responseBody))
                    {
                        return new PromptCompletionResult(
                            PromptCompletionStatus.InputTooLarge,
                            Error: new AppError(AppErrorCode.PolishInputTooLarge, AppErrorStage.MeetingSummary, CanRetry: false));
                    }

                    var errorCode = (int)response.StatusCode switch
                    {
                        >= 400 and <= 499 => AppErrorCode.PolishBadRequest,
                        _ => AppErrorCode.PolishProviderServerError,
                    };
                    var status = (int)response.StatusCode is >= 400 and <= 499
                        ? PromptCompletionStatus.Rejected
                        : PromptCompletionStatus.Failed;
                    return new PromptCompletionResult(
                        status,
                        Error: new AppError(errorCode, AppErrorStage.MeetingSummary, CanRetry: status != PromptCompletionStatus.Rejected));
                }

                var parsed = ParseCompletionResponse(responseBody);
                if (parsed.FinishReasonLength)
                {
                    if (hasFallbackAttempt)
                    {
                        continue;
                    }

                    return new PromptCompletionResult(
                        PromptCompletionStatus.OutputTruncated,
                        Error: new AppError(AppErrorCode.PolishOutputTruncated, AppErrorStage.MeetingSummary, CanRetry: true));
                }

                var cleaned = parsed.Content is null ? string.Empty : EgMSummaryRecipe.StripInlineThink(parsed.Content);
                if (string.IsNullOrWhiteSpace(cleaned))
                {
                    return new PromptCompletionResult(
                        PromptCompletionStatus.Empty,
                        Error: new AppError(AppErrorCode.PolishEmptyResponse, AppErrorStage.MeetingSummary, CanRetry: true));
                }

                return new PromptCompletionResult(PromptCompletionStatus.Succeeded, cleaned);
            }
        }

        return new PromptCompletionResult(
            PromptCompletionStatus.OutputTruncated,
            Error: new AppError(AppErrorCode.PolishOutputTruncated, AppErrorStage.MeetingSummary, CanRetry: true));
    }

    private async Task PollSlotsAsync(
        EgMServerEndpoint endpoint,
        ProgressBand band,
        bool isAudit,
        IProgress<EgMSummaryProgress> progress,
        CancellationToken cancellationToken)
    {
        var pollTicks = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_slotPollInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                using var slotReq = new HttpRequestMessage(HttpMethod.Get, endpoint.SlotsUri);
                slotReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.AuthToken);
                using var slotResp = await EgMServerManager.SendWithinAsync(
                    _httpClient,
                    slotReq,
                    TimeSpan.FromSeconds(2),
                    cancellationToken).ConfigureAwait(false);
                if (slotResp.StatusCode != HttpStatusCode.OK)
                {
                    continue;
                }

                await using var stream = await slotResp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                {
                    continue;
                }

                var first = doc.RootElement[0];
                var processing = first.TryGetProperty("is_processing", out var procProp) &&
                    procProp.ValueKind == JsonValueKind.True;
                var nDecoded = 0;
                if (first.TryGetProperty("next_token", out var nextProp) &&
                    nextProp.ValueKind == JsonValueKind.Array &&
                    nextProp.GetArrayLength() > 0 &&
                    nextProp[0].TryGetProperty("n_decoded", out var decProp) &&
                    decProp.ValueKind == JsonValueKind.Number)
                {
                    nDecoded = decProp.GetInt32();
                }

                pollTicks++;
                var span = band.End - band.Start;
                if (nDecoded > 0)
                {
                    var genCurve = 1.0 - Math.Exp(-nDecoded / 360.0);
                    var frac = band.Start + span * (0.22 + 0.78 * genCurve);
                    var activeStage = isAudit
                        ? EgMSummaryProgressStage.CheckingDetails
                        : EgMSummaryProgressStage.WritingSummary;
                    progress.Report(new EgMSummaryProgress(activeStage, frac, band.Part, band.TotalParts));
                }
                else if (processing)
                {
                    var prefillCurve = 1.0 - Math.Exp(-pollTicks / 8.0);
                    var frac = band.Start + span * (0.20 * prefillCurve);
                    var prefillStage = isAudit
                        ? EgMSummaryProgressStage.CheckingDetails
                        : band.IsReduce
                            ? EgMSummaryProgressStage.WritingSummary
                            : EgMSummaryProgressStage.ReadingTranscript;
                    progress.Report(new EgMSummaryProgress(prefillStage, frac, band.Part, band.TotalParts));
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                // /slots polling is purely advisory progress telemetry.
            }
        }
    }

    private static async Task StopPollAsync(CancellationTokenSource pollCts, Task pollTask)
    {
        try
        {
            await pollCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            await pollTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static (bool FinishReasonLength, string? Content) ParseCompletionResponse(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return (false, null);
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                return (false, null);
            }

            var choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out var finishProp) &&
                finishProp.ValueKind == JsonValueKind.String &&
                string.Equals(finishProp.GetString(), "length", StringComparison.OrdinalIgnoreCase))
            {
                return (true, null);
            }

            if (choice.TryGetProperty("message", out var messageProp) &&
                messageProp.ValueKind == JsonValueKind.Object &&
                messageProp.TryGetProperty("content", out var contentProp) &&
                contentProp.ValueKind == JsonValueKind.String)
            {
                return (false, contentProp.GetString());
            }

            return (false, null);
        }
        catch (JsonException)
        {
            return (false, null);
        }
    }

    private static bool IsContextOverflow(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.TryGetProperty("error", out var errProp) &&
                errProp.ValueKind == JsonValueKind.Object &&
                errProp.TryGetProperty("type", out var typeProp) &&
                string.Equals(typeProp.GetString(), "exceed_context_size_error", StringComparison.Ordinal))
            {
                return true;
            }
        }
        catch (JsonException)
        {
        }

        return responseBody.Contains("exceed_context_size_error", StringComparison.OrdinalIgnoreCase) ||
               responseBody.Contains("exceeds the available context", StringComparison.OrdinalIgnoreCase) ||
               responseBody.Contains("context size", StringComparison.OrdinalIgnoreCase) &&
               responseBody.Contains("exceed", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatCompletionAnswer(EgMSummaryGenerationResult result, bool hasUserTypedTitle)
    {
        var sb = new StringBuilder();
        var title = hasUserTypedTitle ? null : SanitizeSingleHeaderLine(result.SuggestedTitle);
        var subtitle = SanitizeSingleHeaderLine(result.Subtitle);

        if (title is not null)
        {
            sb.Append("Title: ").AppendLine(title);
        }

        if (subtitle is not null)
        {
            sb.Append("Subtitle: ").AppendLine(subtitle);
        }

        if (sb.Length > 0)
        {
            sb.AppendLine();
        }

        sb.Append(result.SummaryText!.Trim());
        return sb.ToString();
    }

    private static string? SanitizeSingleHeaderLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var singleLine = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length == 0 ? null : singleLine;
    }

    private static PromptCompletionStatus MapGenerationFailureStatus(EgMSummaryFailureReason reason) => reason switch
    {
        EgMSummaryFailureReason.EmptyTranscript or EgMSummaryFailureReason.Empty => PromptCompletionStatus.Empty,
        EgMSummaryFailureReason.InputTooLarge or EgMSummaryFailureReason.TooLong => PromptCompletionStatus.InputTooLarge,
        EgMSummaryFailureReason.OutputTruncated => PromptCompletionStatus.OutputTruncated,
        EgMSummaryFailureReason.TimedOut => PromptCompletionStatus.TimedOut,
        EgMSummaryFailureReason.ProviderUnavailable => PromptCompletionStatus.Unavailable,
        EgMSummaryFailureReason.WindowTooSmall or EgMSummaryFailureReason.Rejected => PromptCompletionStatus.Rejected,
        EgMSummaryFailureReason.Cancelled => PromptCompletionStatus.Cancelled,
        _ => PromptCompletionStatus.Failed,
    };

    private static AppErrorCode MapGenerationFailureCode(EgMSummaryFailureReason reason) => reason switch
    {
        EgMSummaryFailureReason.EmptyTranscript or EgMSummaryFailureReason.WindowTooSmall => AppErrorCode.InvalidData,
        EgMSummaryFailureReason.InputTooLarge or EgMSummaryFailureReason.TooLong => AppErrorCode.PolishInputTooLarge,
        EgMSummaryFailureReason.OutputTruncated => AppErrorCode.PolishOutputTruncated,
        EgMSummaryFailureReason.Empty => AppErrorCode.PolishEmptyResponse,
        EgMSummaryFailureReason.TimedOut => AppErrorCode.PolishTimedOut,
        EgMSummaryFailureReason.ProviderUnavailable => AppErrorCode.PolishProviderUnavailable,
        EgMSummaryFailureReason.Rejected => AppErrorCode.PolishBadRequest,
        EgMSummaryFailureReason.Cancelled => AppErrorCode.Cancelled,
        _ => AppErrorCode.PolishFailed,
    };

    private static AppErrorCode MapStartFailureCode(EgMStartFailure failure) => failure switch
    {
        EgMStartFailure.ServerMissing => AppErrorCode.PolishServerMissing,
        EgMStartFailure.ModelMissing or EgMStartFailure.LoraMissing => AppErrorCode.ModelPackUnavailable,
        EgMStartFailure.NotReady => AppErrorCode.PolishServerNotReady,
        EgMStartFailure.Exited or EgMStartFailure.ProcessStartFailed => AppErrorCode.PolishServerExited,
        _ => AppErrorCode.PolishProviderUnavailable,
    };

    private void CaptureDiagnostics()
    {
        var diagnostics = _runtime.GetDiagnostics();
        LastExecutionInfo = new EgMSummaryProviderExecutionInfo(
            diagnostics.ActiveMode,
            diagnostics.LastStartFailure,
            diagnostics.LoraAdapters,
            diagnostics.UsedCpuFallback,
            diagnostics.AttemptCount);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _httpClient.Dispose();
        if (_ownsRuntime)
        {
            await _runtime.DisposeAsync().ConfigureAwait(false);
        }

        GC.SuppressFinalize(this);
    }

    private readonly record struct ProgressBand(double Start, double End, int? Part, int? TotalParts, bool IsReduce)
    {
        public static ProgressBand For(string stage)
        {
            if (stage.StartsWith("map:", StringComparison.Ordinal))
            {
                var parts = stage[4..].Split('/');
                if (parts.Length == 2 &&
                    int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) &&
                    int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var total) &&
                    total > 0)
                {
                    var clamped = Math.Min(total, Math.Max(1, idx));
                    var lo = 0.18 + 0.50 * (clamped - 1) / total;
                    var hi = 0.18 + 0.50 * clamped / total;
                    return new(lo, hi, clamped, total, IsReduce: false);
                }

                return new(0.20, 0.68, null, null, IsReduce: false);
            }

            if (stage.StartsWith("reduce_merge:", StringComparison.Ordinal))
            {
                return new(0.66, 0.72, null, null, IsReduce: true);
            }

            if (string.Equals(stage, "pass1_reduce", StringComparison.Ordinal))
            {
                return new(0.70, 0.90, null, null, IsReduce: true);
            }

            if (string.Equals(stage, "pass2_audit", StringComparison.Ordinal))
            {
                return new(0.90, 0.97, null, null, IsReduce: false);
            }

            return new(0.20, 0.90, null, null, IsReduce: false);
        }
    }
}
