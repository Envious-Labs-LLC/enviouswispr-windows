using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.LLM;

public sealed class OpenAiPolishProvider : CloudPolishProviderBase
{
    internal static readonly Uri Endpoint = new("https://api.openai.com/v1/chat/completions");
    internal static readonly Uri ResponsesEndpoint = new("https://api.openai.com/v1/responses");
    private const string FastServiceTier = "fast";
    private const string StandardServiceTier = "default";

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
            messageHandler,
            delay: null)
    {
    }

    public OpenAiPolishProvider(
        IApiKeyStore apiKeyStore,
        CloudPolishOptions options,
        HttpMessageHandler? messageHandler = null)
        : this(apiKeyStore, options, messageHandler, delay: null)
    {
    }

    internal OpenAiPolishProvider(
        IApiKeyStore apiKeyStore,
        CloudPolishOptions options,
        HttpMessageHandler? messageHandler,
        Func<TimeSpan, CancellationToken, Task>? delay)
        : base(apiKeyStore, options, messageHandler, delay)
    {
        if (options.Provider != PolishProvider.OpenAI)
        {
            throw new ArgumentException("OpenAI options are required.", nameof(options));
        }
    }

    public override string ProviderId => "openai";

    protected override bool SupportsFastPolish => true;

    protected override Task<string?> SendOnceAsync(
        string apiKey,
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken) =>
        SendChatCompletionsAsync(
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
