using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.LLM;

public sealed class AnthropicPolishProvider : CloudPolishProviderBase
{
    internal static readonly Uri Endpoint = new("https://api.anthropic.com/v1/messages");
    internal const string ApiVersion = "2023-06-01";
    internal const int MaximumOutputTokens = 8_192;
    private const string FastSpeed = "fast";

    public AnthropicPolishProvider(
        IApiKeyStore apiKeyStore,
        string? modelId = null,
        TimeSpan? requestTimeout = null,
        HttpMessageHandler? messageHandler = null)
        : this(
            apiKeyStore,
            new CloudPolishOptions(
                PolishProvider.Anthropic,
                modelId ?? CloudPolishOptions.DefaultModel(PolishProvider.Anthropic),
                requestTimeout),
            messageHandler,
            delay: null)
    {
    }

    public AnthropicPolishProvider(
        IApiKeyStore apiKeyStore,
        CloudPolishOptions options,
        HttpMessageHandler? messageHandler = null)
        : this(apiKeyStore, options, messageHandler, delay: null)
    {
    }

    internal AnthropicPolishProvider(
        IApiKeyStore apiKeyStore,
        CloudPolishOptions options,
        HttpMessageHandler? messageHandler,
        Func<TimeSpan, CancellationToken, Task>? delay)
        : base(apiKeyStore, options, messageHandler, delay)
    {
        if (options.Provider != PolishProvider.Anthropic)
        {
            throw new ArgumentException("Anthropic options are required.", nameof(options));
        }
    }

    public override string ProviderId => "anthropic";

    protected override bool SupportsFastPolish => true;

    protected override Task<string?> SendOnceAsync(
        string apiKey,
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken) =>
        SendMessagesAsync(apiKey, systemPrompt, userMessage, cancellationToken);

    protected override async Task<FastSendResult> SendFastOnceAsync(
        string apiKey,
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(apiKey, systemPrompt, userMessage, includeFastSpeed: true);
        using var response = await HttpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            var body = await ReadErrorBodyAsync(response.Content, cancellationToken)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.BadRequest && IsFastLaneRefusal(body))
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
        if (TryClassifyStopReason(root) is not null)
        {
            return new FastSendResult(FastSendStatus.Missed, Reason: "stopped");
        }

        var output = ExtractContentText(root);
        if (string.IsNullOrWhiteSpace(output))
        {
            return new FastSendResult(FastSendStatus.Missed, Reason: "empty");
        }

        var served = root.TryGetProperty("usage", out var usage) &&
            usage.ValueKind == JsonValueKind.Object &&
            usage.TryGetProperty("speed", out var speedElement) &&
            string.Equals(speedElement.GetString(), FastSpeed, StringComparison.Ordinal);
        return new FastSendResult(
            served ? FastSendStatus.ServedFast : FastSendStatus.AnsweredStandard,
            output.Trim());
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
                error.TryGetProperty("type", out var typeElement) &&
                string.Equals(typeElement.GetString(), "invalid_request_error", StringComparison.Ordinal) &&
                error.TryGetProperty("message", out var messageElement) &&
                messageElement.GetString() is { } message)
            {
                return message.Contains("`speed`", StringComparison.Ordinal);
            }
        }
        catch (JsonException)
        {
        }

        return false;
    }

    private async Task<string?> SendMessagesAsync(
        string apiKey,
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(apiKey, systemPrompt, userMessage, includeFastSpeed: false);
        using var response = await HttpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            var body = await ReadErrorBodyAsync(response.Content, cancellationToken)
                .ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status == 400 && body.Contains("prompt is too long", StringComparison.OrdinalIgnoreCase) ||
                status == 413)
            {
                throw new CloudPolishException(AppErrorCode.PolishInputTooLarge, canRetry: false);
            }

            if (status == 400 && body.Contains("credit balance", StringComparison.OrdinalIgnoreCase) ||
                status == 402)
            {
                throw new CloudPolishException(AppErrorCode.PolishQuotaExceeded, canRetry: false);
            }

            throw ClassifyCommonStatus(response.StatusCode, body);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(
            stream,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        if (TryClassifyStopReason(root) is { } stopError)
        {
            throw new CloudPolishException(stopError, canRetry: false);
        }

        var output = ExtractContentText(root);
        return output ?? throw new CloudPolishException(AppErrorCode.PolishEmptyResponse, canRetry: false);
    }

    private HttpRequestMessage CreateRequest(
        string apiKey,
        string systemPrompt,
        string userMessage,
        bool includeFastSpeed)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        request.Headers.Add("x-api-key", apiKey);
        request.Headers.Add("anthropic-version", ApiVersion);
        var body = new Dictionary<string, object>
        {
            ["model"] = Options.ModelId,
            ["max_tokens"] = MaximumOutputTokens,
            ["system"] = systemPrompt,
            ["messages"] = new object[]
            {
                new { role = "user", content = userMessage },
            },
        };
        ApplyThinkingShape(Options.ModelId, body);
        if (includeFastSpeed)
        {
            body["speed"] = FastSpeed;
        }

        request.Content = JsonContent.Create(body);
        return request;
    }

    private static void ApplyThinkingShape(string modelId, Dictionary<string, object> body)
    {
        var trimmed = modelId.Trim();
        var canonical = (CloudModelDisplayNames.StripDateSnapshot(trimmed) ?? trimmed).ToLowerInvariant();
        if (canonical is "claude-opus-5-5" or "claude-fable-5" or "claude-fable-5-1" or "claude-fable-5-2")
        {
            body["output_config"] = new { effort = "low" };
            return;
        }

        if (canonical == "claude-sonnet-5-5")
        {
            body["thinking"] = new { type = "between_tools" };
            return;
        }

        body["thinking"] = new { type = "disabled" };
    }

    private static AppErrorCode? TryClassifyStopReason(JsonElement root)
    {
        if (!root.TryGetProperty("stop_reason", out var stopReason))
        {
            return null;
        }

        return stopReason.GetString() switch
        {
            "max_tokens" => AppErrorCode.PolishOutputTruncated,
            "refusal" => AppErrorCode.PolishContentBlocked,
            _ => null,
        };
    }

    private static string? ExtractContentText(JsonElement root)
    {
        if (!root.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return string.Concat(content.EnumerateArray()
            .Where(part =>
                part.TryGetProperty("type", out var type) &&
                string.Equals(type.GetString(), "text", StringComparison.Ordinal))
            .Select(part =>
                part.TryGetProperty("text", out var text) ? text.GetString() : null));
    }
}
