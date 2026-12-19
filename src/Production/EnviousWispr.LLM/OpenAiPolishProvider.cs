using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.LLM;

public sealed class OpenAiPolishProvider : CloudPolishProviderBase
{
    internal static readonly Uri Endpoint = new("https://api.openai.com/v1/chat/completions");
    internal static readonly Uri ResponsesEndpoint = new("https://api.openai.com/v1/responses");
    private const string FastServiceTier = "fast";
    private const string StandardServiceTier = "default";

    private readonly IChatGptSessionTokenSource? _chatGptSessionSource;

    public OpenAiPolishProvider(
        IApiKeyStore apiKeyStore,
        string? modelId = null,
        TimeSpan? requestTimeout = null,
        HttpMessageHandler? messageHandler = null)
        : this(
            apiKeyStore,
            new CloudPolishOptions(
                PolishProvider.OpenAI,
                modelId ?? CloudPolishOptions.DefaultModel(PolishProvider.OpenAI),
                requestTimeout),
            chatGptSessionSource: null,
            messageHandler,
            delay: null)
    {
    }

    public OpenAiPolishProvider(
        IApiKeyStore apiKeyStore,
        CloudPolishOptions options,
        HttpMessageHandler? messageHandler = null)
        : this(apiKeyStore, options, chatGptSessionSource: null, messageHandler, delay: null)
    {
    }

    public OpenAiPolishProvider(
        IApiKeyStore apiKeyStore,
        CloudPolishOptions options,
        IChatGptSessionTokenSource? chatGptSessionSource,
        HttpMessageHandler? messageHandler = null)
        : this(apiKeyStore, options, chatGptSessionSource, messageHandler, delay: null)
    {
    }

    internal OpenAiPolishProvider(
        IApiKeyStore apiKeyStore,
        CloudPolishOptions options,
        HttpMessageHandler? messageHandler,
        Func<TimeSpan, CancellationToken, Task>? delay)
        : this(apiKeyStore, options, chatGptSessionSource: null, messageHandler, delay)
    {
    }

    internal OpenAiPolishProvider(
        IApiKeyStore apiKeyStore,
        CloudPolishOptions options,
        IChatGptSessionTokenSource? chatGptSessionSource,
        HttpMessageHandler? messageHandler,
        Func<TimeSpan, CancellationToken, Task>? delay)
        : base(apiKeyStore, options, messageHandler, delay)
    {
        if (options.Provider != PolishProvider.OpenAI)
        {
            throw new ArgumentException("OpenAI options are required.", nameof(options));
        }

        _chatGptSessionSource = chatGptSessionSource;
    }

    public override string ProviderId => "openai";

    protected override bool SupportsFastPolish => Options.OpenAiAuthMode != OpenAiAuthMode.ChatGptPlan;

    private protected override async Task<PolishAuthorization> AcquireAuthorizationAsync(
        CancellationToken cancellationToken)
    {
        if (Options.OpenAiAuthMode != OpenAiAuthMode.ChatGptPlan)
        {
            return await base.AcquireAuthorizationAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_chatGptSessionSource is null)
        {
            return PolishAuthorization.Fail(
                PolishAttemptStatus.Unavailable,
                AppErrorCode.PolishChatGptPlanSessionExpired,
                canRetry: false);
        }

        var tokenResult = await _chatGptSessionSource.AcquireAccessTokenAsync(cancellationToken)
            .ConfigureAwait(false);
        return ToAuthorization(tokenResult);
    }

    protected override Task<string?> SendOnceAsync(
        string apiKey,
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken) =>
        Options.OpenAiAuthMode == OpenAiAuthMode.ChatGptPlan
            ? SendChatGptPlanAsync(apiKey, systemPrompt, userMessage, cancellationToken)
            : SendChatCompletionsAsync(
                apiKey,
                systemPrompt,
                userMessage,
                serviceTier: null,
                cancellationToken);

    protected override Task<string?> SendStandardFallbackOnceAsync(
        string apiKey,
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken) =>
        SendChatCompletionsAsync(
            apiKey,
            systemPrompt,
            userMessage,
            serviceTier: StandardServiceTier,
            cancellationToken);

    protected override async Task<FastSendResult> SendFastOnceAsync(
        string apiKey,
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken)
    {
        var modelId = Options.ModelId.ToLowerInvariant();
        if (IsDisallowedModel(modelId))
        {
            throw new CloudPolishException(AppErrorCode.PolishModelUnavailable, canRetry: false);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, ResponsesEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        var body = new Dictionary<string, object>
        {
            ["model"] = Options.ModelId,
            ["input"] = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userMessage },
            },
            ["store"] = false,
            ["service_tier"] = FastServiceTier,
        };
        if (IsReasoningModel(modelId))
        {
            body["reasoning"] = new { effort = "low" };
        }
        else
        {
            body["temperature"] = 0;
        }

        request.Content = JsonContent.Create(body);
        using var response = await HttpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            var errorBody = await ReadErrorBodyAsync(response.Content, cancellationToken)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.BadRequest && IsFastLaneRefusal(errorBody))
            {
                return new FastSendResult(FastSendStatus.Refused);
            }

            return new FastSendResult(FastSendStatus.Missed, Reason: $"http_{(int)response.StatusCode}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(
            stream,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        if (root.TryGetProperty("status", out var statusElement) &&
            string.Equals(statusElement.GetString(), "incomplete", StringComparison.Ordinal))
        {
            return new FastSendResult(FastSendStatus.Missed, Reason: "incomplete");
        }

        var text = ExtractResponsesText(root);
        if (string.IsNullOrWhiteSpace(text))
        {
            return new FastSendResult(FastSendStatus.Missed, Reason: "empty");
        }

        var tier = root.TryGetProperty("service_tier", out var tierElement)
            ? tierElement.GetString()
            : null;
        var served = string.Equals(tier, "fast", StringComparison.Ordinal) ||
            string.Equals(tier, "priority", StringComparison.Ordinal);
        return new FastSendResult(
            served ? FastSendStatus.ServedFast : FastSendStatus.AnsweredStandard,
            text.Trim());
    }

    internal static bool IsFastLaneRefusal(string? errorBody)
    {
        if (string.IsNullOrWhiteSpace(errorBody))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(errorBody);
            if (document.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.Object &&
                error.TryGetProperty("param", out var param))
            {
                return string.Equals(param.GetString(), "service_tier", StringComparison.Ordinal);
            }
        }
        catch (JsonException)
        {
        }

        return false;
    }

    private async Task<string?> SendChatCompletionsAsync(
        string apiKey,
        string systemPrompt,
        string userMessage,
        string? serviceTier,
        CancellationToken cancellationToken)
    {
        var modelId = Options.ModelId.ToLowerInvariant();
        if (IsDisallowedModel(modelId))
        {
            throw new CloudPolishException(AppErrorCode.PolishModelUnavailable, canRetry: false);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        var body = new Dictionary<string, object>
        {
            ["model"] = Options.ModelId,
            ["messages"] = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userMessage },
            },
            ["store"] = false,
        };
        if (!string.IsNullOrEmpty(serviceTier))
        {
            body["service_tier"] = serviceTier;
        }

        if (IsReasoningModel(modelId))
        {
            body["reasoning_effort"] = "low";
        }
        else
        {
            body["temperature"] = 0;
        }

        request.Content = JsonContent.Create(body);
        using var response = await HttpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            var errorBody = await ReadErrorBodyAsync(response.Content, cancellationToken)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.BadRequest)
            {
                if (errorBody.Contains("context_length_exceeded", StringComparison.OrdinalIgnoreCase))
                {
                    throw new CloudPolishException(AppErrorCode.PolishInputTooLarge, canRetry: false);
                }

                if (errorBody.Contains("content_filter", StringComparison.OrdinalIgnoreCase) ||
                    errorBody.Contains("content_policy", StringComparison.OrdinalIgnoreCase))
                {
                    throw new CloudPolishException(AppErrorCode.PolishContentBlocked, canRetry: false);
                }
            }

            throw ClassifyCommonStatus(response.StatusCode, errorBody);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(
            stream,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
        {
            throw new CloudPolishException(AppErrorCode.PolishEmptyResponse, canRetry: false);
        }

        var choice = choices[0];
        if (choice.TryGetProperty("finish_reason", out var finishReason) &&
            string.Equals(finishReason.GetString(), "length", StringComparison.Ordinal))
        {
            throw new CloudPolishException(AppErrorCode.PolishOutputTruncated, canRetry: false);
        }

        if (!choice.TryGetProperty("message", out var message) ||
            !message.TryGetProperty("content", out var content))
        {
            throw new CloudPolishException(AppErrorCode.PolishEmptyResponse, canRetry: false);
        }

        return content.GetString();
    }

    private async Task<string?> SendChatGptPlanAsync(
        string initialAccessToken,
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken)
    {
        var modelId = Options.ModelId.ToLowerInvariant();
        if (IsDisallowedModel(modelId))
        {
            throw new CloudPolishException(AppErrorCode.PolishModelUnavailable, canRetry: false);
        }

        var accessToken = initialAccessToken;
        if (_chatGptSessionSource is not null)
        {
            var latest = await _chatGptSessionSource.AcquireAccessTokenAsync(cancellationToken)
                .ConfigureAwait(false);
            if (latest.Status != ChatGptTokenAcquireStatus.Ready || string.IsNullOrWhiteSpace(latest.Token?.AccessToken))
            {
                throw ToPolishException(latest);
            }

            accessToken = latest.Token.AccessToken;
        }

        for (var authAttempt = 0; authAttempt < 2; authAttempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, ResponsesEndpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            var body = new Dictionary<string, object>
            {
                ["model"] = Options.ModelId,
                ["instructions"] = systemPrompt,
                ["input"] = new object[]
                {
                    new
                    {
                        type = "message",
                        role = "user",
                        content = new object[]
                        {
                            new { type = "input_text", text = userMessage },
                        },
                    },
                },
                ["store"] = false,
                ["stream"] = true,
            };
            if (IsReasoningModel(modelId))
            {
                body["reasoning"] = new { effort = "low" };
            }

            request.Content = JsonContent.Create(body);
            using var response = await HttpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                if (authAttempt == 0 && _chatGptSessionSource is not null)
                {
                    var refreshed = await _chatGptSessionSource.RefreshAccessTokenAsync(accessToken, cancellationToken)
                        .ConfigureAwait(false);
                    if (refreshed.Status == ChatGptTokenAcquireStatus.Ready &&
                        !string.IsNullOrWhiteSpace(refreshed.Token?.AccessToken))
                    {
                        accessToken = refreshed.Token.AccessToken;
                        continue;
                    }

                    throw ToPolishException(refreshed);
                }

                throw new CloudPolishException(AppErrorCode.PolishChatGptPlanSessionExpired, canRetry: false);
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                var errorBody = await ReadErrorBodyAsync(response.Content, cancellationToken)
                    .ConfigureAwait(false);
                throw await ClassifyPlanErrorAsync(response.StatusCode, errorBody, cancellationToken)
                    .ConfigureAwait(false);
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            if (string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                var jsonText = ExtractResponsesText(document.RootElement);
                if (string.IsNullOrWhiteSpace(jsonText))
                {
                    throw new CloudPolishException(AppErrorCode.PolishEmptyResponse, canRetry: false);
                }

                return jsonText;
            }

            return await ReadPlanSseResponseAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        throw new CloudPolishException(AppErrorCode.PolishChatGptPlanSessionExpired, canRetry: false);
    }

    private async Task<string?> ReadPlanSseResponseAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var deltas = new StringBuilder();
        var dataLines = new List<string>();
        string? completedText = null;
        var sawCompleted = false;

        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (line.Length == 0)
            {
                if (dataLines.Count > 0)
                {
                    var payload = string.Join('\n', dataLines);
                    dataLines.Clear();
                    var eventResult = await ProcessPlanSsePayloadAsync(payload, deltas, cancellationToken)
                        .ConfigureAwait(false);
                    if (eventResult.Completed)
                    {
                        sawCompleted = true;
                    }

                    if (eventResult.Text is { } doneText)
                    {
                        completedText ??= doneText;
                    }
                }

                continue;
            }

            if (line.StartsWith(':'))
            {
                continue;
            }

            if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var value = line["data:".Length..].TrimStart();
                if (!string.Equals(value, "[DONE]", StringComparison.Ordinal))
                {
                    dataLines.Add(value);
                }
            }
        }

        if (dataLines.Count > 0)
        {
            var trailingPayload = string.Join('\n', dataLines);
            var trailingResult = await ProcessPlanSsePayloadAsync(trailingPayload, deltas, cancellationToken)
                .ConfigureAwait(false);
            if (trailingResult.Completed)
            {
                sawCompleted = true;
            }

            if (trailingResult.Text is { } trailingText)
            {
                completedText ??= trailingText;
            }
        }

        if (!sawCompleted)
        {
            throw new CloudPolishException(AppErrorCode.PolishFailed, canRetry: true);
        }

        var output = deltas.Length > 0 ? deltas.ToString() : completedText;
        if (string.IsNullOrWhiteSpace(output))
        {
            throw new CloudPolishException(AppErrorCode.PolishEmptyResponse, canRetry: false);
        }

        return output;
    }

    private async Task<(string? Text, bool Completed)> ProcessPlanSsePayloadAsync(
        string payloadJson,
        StringBuilder deltas,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payloadJson) ||
            string.Equals(payloadJson, "[DONE]", StringComparison.Ordinal))
        {
            return (null, false);
        }

        using var document = JsonDocument.Parse(payloadJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return (null, false);
        }

        var eventType = root.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
            ? typeElement.GetString()
            : null;

        switch (eventType)
        {
            case "response.output_text.delta":
                if (root.TryGetProperty("delta", out var deltaElement) && deltaElement.ValueKind == JsonValueKind.String)
                {
                    deltas.Append(deltaElement.GetString());
                }

                return (null, false);

            case "response.output_text.done":
                if (deltas.Length == 0 &&
                    root.TryGetProperty("text", out var doneTextElement) &&
                    doneTextElement.ValueKind == JsonValueKind.String)
                {
                    return (doneTextElement.GetString(), false);
                }

                return (null, false);

            case "response.completed":
                if (root.TryGetProperty("response", out var completedResponse) &&
                    completedResponse.ValueKind == JsonValueKind.Object)
                {
                    if (completedResponse.TryGetProperty("status", out var statusElement))
                    {
                        var status = statusElement.GetString();
                        if (string.Equals(status, "incomplete", StringComparison.Ordinal))
                        {
                            throw new CloudPolishException(AppErrorCode.PolishOutputTruncated, canRetry: false);
                        }

                        if (string.Equals(status, "failed", StringComparison.Ordinal))
                        {
                            throw await ClassifyPlanErrorAsync(
                                HttpStatusCode.BadRequest,
                                completedResponse.GetRawText(),
                                cancellationToken).ConfigureAwait(false);
                        }
                    }

                    var text = ExtractResponsesText(completedResponse);
                    return (string.IsNullOrWhiteSpace(text) ? null : text, true);
                }

                return (null, true);

            case "response.incomplete":
                throw new CloudPolishException(AppErrorCode.PolishOutputTruncated, canRetry: false);

            case "response.failed":
                var failedJson = root.TryGetProperty("response", out var failedResponse)
                    ? failedResponse.GetRawText()
                    : payloadJson;
                throw await ClassifyPlanErrorAsync(HttpStatusCode.BadRequest, failedJson, cancellationToken)
                    .ConfigureAwait(false);

            case "error":
                throw await ClassifyPlanErrorAsync(HttpStatusCode.BadRequest, payloadJson, cancellationToken)
                    .ConfigureAwait(false);

            default:
                return (null, false);
        }
    }

    private async Task<CloudPolishException> ClassifyPlanErrorAsync(
        HttpStatusCode statusCode,
        string errorBody,
        CancellationToken cancellationToken)
    {
        var errorCode = ChatGptOAuthClient.ExtractErrorCode(errorBody) ?? string.Empty;
        if (errorCode.Equals("subscription_sharing_usage_limit_exceeded", StringComparison.OrdinalIgnoreCase) ||
            errorCode.Equals("usage_limit_reached", StringComparison.OrdinalIgnoreCase) ||
            errorBody.Contains("subscription_sharing_usage_limit_exceeded", StringComparison.OrdinalIgnoreCase))
        {
            await RecordPlanBlockSafeAsync(ChatGptPlanBlock.LimitReached, cancellationToken).ConfigureAwait(false);
            return new CloudPolishException(AppErrorCode.PolishChatGptPlanLimitReached, canRetry: false);
        }

        if (errorCode.Equals("subscription_sharing_user_not_eligible", StringComparison.OrdinalIgnoreCase) ||
            errorCode.Equals("chatpass_v2_unsupported_plan", StringComparison.OrdinalIgnoreCase) ||
            errorCode.Equals("chatpass_v2_account_ineligible", StringComparison.OrdinalIgnoreCase) ||
            errorBody.Contains("subscription_sharing_user_not_eligible", StringComparison.OrdinalIgnoreCase) ||
            errorBody.Contains("chatpass_v2_unsupported_plan", StringComparison.OrdinalIgnoreCase) ||
            errorBody.Contains("chatpass_v2_account_ineligible", StringComparison.OrdinalIgnoreCase))
        {
            await RecordPlanBlockSafeAsync(ChatGptPlanBlock.NotEligible, cancellationToken).ConfigureAwait(false);
            return new CloudPolishException(AppErrorCode.PolishChatGptPlanNotEligible, canRetry: false);
        }

        if (errorCode.Equals("chatpass_v2_invalid_setting", StringComparison.OrdinalIgnoreCase) ||
            errorBody.Contains("chatpass_v2_invalid_setting", StringComparison.OrdinalIgnoreCase))
        {
            await RecordPlanBlockSafeAsync(ChatGptPlanBlock.PlanUseDisabled, cancellationToken).ConfigureAwait(false);
            return new CloudPolishException(AppErrorCode.PolishChatGptPlanUseDisabled, canRetry: false);
        }

        if (errorBody.Contains("context_length_exceeded", StringComparison.OrdinalIgnoreCase))
        {
            return new CloudPolishException(AppErrorCode.PolishInputTooLarge, canRetry: false);
        }

        if (errorBody.Contains("content_filter", StringComparison.OrdinalIgnoreCase) ||
            errorBody.Contains("content_policy", StringComparison.OrdinalIgnoreCase))
        {
            return new CloudPolishException(AppErrorCode.PolishContentBlocked, canRetry: false);
        }

        return ClassifyCommonStatus(statusCode, errorBody, ambiguousRateOrQuota: true);
    }

    private async Task RecordPlanBlockSafeAsync(ChatGptPlanBlock block, CancellationToken cancellationToken)
    {
        if (_chatGptSessionSource is null)
        {
            return;
        }

        try
        {
            await _chatGptSessionSource.RecordPlanBlockAsync(block, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
        }
    }

    private static PolishAuthorization ToAuthorization(ChatGptTokenAcquireResult result) => result.Status switch
    {
        ChatGptTokenAcquireStatus.Ready when !string.IsNullOrWhiteSpace(result.Token?.AccessToken) =>
            PolishAuthorization.Ready(result.Token.AccessToken),
        ChatGptTokenAcquireStatus.PlanBlocked => PolishAuthorization.Fail(
            PolishAttemptStatus.Unavailable,
            MapPlanBlockError(result.Block),
            canRetry: false),
        ChatGptTokenAcquireStatus.StorageUnreadable => PolishAuthorization.Fail(
            PolishAttemptStatus.Unavailable,
            AppErrorCode.PolishCredentialUnreadable,
            canRetry: false),
        ChatGptTokenAcquireStatus.RateLimited => PolishAuthorization.Fail(
            PolishAttemptStatus.Failed,
            AppErrorCode.PolishRateLimited,
            canRetry: true),
        ChatGptTokenAcquireStatus.TransientFailure => PolishAuthorization.Fail(
            PolishAttemptStatus.Unavailable,
            AppErrorCode.PolishProviderUnavailable,
            canRetry: true),
        _ => PolishAuthorization.Fail(
            PolishAttemptStatus.Unavailable,
            AppErrorCode.PolishChatGptPlanSessionExpired,
            canRetry: false),
    };

    private static CloudPolishException ToPolishException(ChatGptTokenAcquireResult result)
    {
        var auth = ToAuthorization(result);
        return new CloudPolishException(auth.FallbackError, auth.CanRetry);
    }

    private static AppErrorCode MapPlanBlockError(ChatGptPlanBlock? block) => block switch
    {
        ChatGptPlanBlock.LimitReached => AppErrorCode.PolishChatGptPlanLimitReached,
        ChatGptPlanBlock.NotEligible => AppErrorCode.PolishChatGptPlanNotEligible,
        ChatGptPlanBlock.PlanUseDisabled => AppErrorCode.PolishChatGptPlanUseDisabled,
        _ => AppErrorCode.PolishChatGptPlanSessionExpired,
    };

    private static bool IsDisallowedModel(string loweredModelId) =>
        loweredModelId.Contains("codex", StringComparison.Ordinal) ||
        loweredModelId.Contains("-pro", StringComparison.Ordinal);

    private static bool IsReasoningModel(string loweredModelId)
    {
        var chatVariant = loweredModelId.Contains("-chat", StringComparison.Ordinal);
        var isGpt6Family =
            string.Equals(loweredModelId, "gpt-6", StringComparison.Ordinal) ||
            loweredModelId.StartsWith("gpt-6-", StringComparison.Ordinal) ||
            loweredModelId.StartsWith("gpt-6.", StringComparison.Ordinal);
        return (loweredModelId.StartsWith("o1", StringComparison.Ordinal) ||
            loweredModelId.StartsWith("o3", StringComparison.Ordinal) ||
            loweredModelId.StartsWith("o4", StringComparison.Ordinal) ||
            loweredModelId.StartsWith("gpt-5", StringComparison.Ordinal) ||
            isGpt6Family) && !chatVariant;
    }

    private static string ExtractResponsesText(JsonElement root)
    {
        if (!root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var builder = new System.Text.StringBuilder();
        foreach (var item in output.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("type", out var itemType) ||
                !string.Equals(itemType.GetString(), "message", StringComparison.Ordinal) ||
                !item.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object &&
                    part.TryGetProperty("type", out var partType) &&
                    string.Equals(partType.GetString(), "output_text", StringComparison.Ordinal) &&
                    part.TryGetProperty("text", out var text))
                {
                    builder.Append(text.GetString());
                }
            }
        }

        return builder.ToString();
    }
}
