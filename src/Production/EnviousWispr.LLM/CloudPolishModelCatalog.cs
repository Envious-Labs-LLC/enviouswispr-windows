using System.Net;
using System.Net.Http.Headers;
using System.Diagnostics;
using System.Text.Json;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Networking;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.LLM;

public enum CloudModelCatalogStatus
{
    Ready,
    MissingCredential,
    CredentialUnavailable,
    KeyRejected,
    ProviderUnavailable,
    InvalidResponse,
    /// <summary>The service knows the key and will not let it list models; polishing with it may still work.</summary>
    ListingDenied,
}

public sealed record CloudModelCatalogResult(
    CloudModelCatalogStatus Status,
    IReadOnlyList<string> ModelIds);

/// <summary>
/// Lists transcript-polish model IDs exposed to the founder's direct provider
/// account. Discovery sends only the stored API credential; it never sends a
/// transcript and never invokes a billable generation endpoint.
/// </summary>
public sealed class CloudPolishModelCatalog : IDisposable
{
    internal static readonly Uri OpenAiModelsEndpoint = new("https://api.openai.com/v1/models");
    internal static readonly Uri AnthropicModelsEndpoint = new(
        "https://api.anthropic.com/v1/models?limit=1000");
    internal static readonly Uri GeminiModelsEndpoint = new(
        "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000");
    private static readonly string[] ExcludedPatterns =
    [
        "tts", "image", "robotics", "computer-use", "deep-research",
        "gemma", "exp-", "embedding", "aqa", "vision", "nano-banana",
        "lyria", "omni", "antigravity", "gpt-live",
        // Speech models cannot polish text, at any provider (the Mac's shared list, #665).
        "audio", "transcribe",
    ];
    private static readonly string[] OpenAiNonChatPatterns =
    [
        "realtime", "search", "codex", "-pro",
    ];
    private static readonly string[] VersionedDuplicateSuffixes = ["-001", "-002", "-003"];

    private readonly IApiKeyStore _apiKeyStore;
    private readonly IChatGptSessionTokenSource? _chatGptSessionSource;
    private readonly HttpClient _httpClient;
    private readonly TimeSpan _requestTimeout;
    private bool _disposed;

    public CloudPolishModelCatalog(
        IApiKeyStore apiKeyStore,
        HttpMessageHandler? messageHandler = null,
        TimeSpan? requestTimeout = null)
        : this(apiKeyStore, chatGptSessionSource: null, messageHandler, requestTimeout)
    {
    }

    public CloudPolishModelCatalog(
        IApiKeyStore apiKeyStore,
        IChatGptSessionTokenSource? chatGptSessionSource,
        HttpMessageHandler? messageHandler = null,
        TimeSpan? requestTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(apiKeyStore);
        _apiKeyStore = apiKeyStore;
        _chatGptSessionSource = chatGptSessionSource;
        _httpClient = SharedHttpClients.CreateClient(
            messageHandler,
            HttpClientProfile.Default,
            Timeout.InfiniteTimeSpan);
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(15);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_requestTimeout, TimeSpan.Zero);
    }

    public Task<CloudModelCatalogResult> DiscoverAsync(
        PolishProvider provider,
        CancellationToken cancellationToken = default) =>
        DiscoverAsync(provider, OpenAiAuthMode.ApiKey, cancellationToken);

    public async Task<CloudModelCatalogResult> DiscoverAsync(
        PolishProvider provider,
        OpenAiAuthMode openAiAuthMode,
        CancellationToken cancellationToken = default)
    {
        if (provider == PolishProvider.OpenAI && openAiAuthMode == OpenAiAuthMode.ChatGptPlan)
        {
            return await DiscoverChatGptPlanAsync(cancellationToken).ConfigureAwait(false);
        }

        var (raw, _) = await DiscoverRawWithCredentialAsync(provider, cancellationToken).ConfigureAwait(false);
        return raw.Status == CloudModelCatalogStatus.Ready
            ? new CloudModelCatalogResult(CloudModelCatalogStatus.Ready, Filter(provider, raw.ModelIds))
            : raw;
    }

    /// <summary>
    /// Validates a saved cloud provider key and optionally confirms the configured model ID is still
    /// available without sending user transcripts or blocking the UI thread (#4721).
    /// </summary>
    public Task<CloudKeyHealthResult> CheckSavedKeyHealthAsync(
        PolishProvider provider,
        string? configuredModelId,
        CancellationToken cancellationToken = default) =>
        CheckSavedKeyHealthAsync(provider, configuredModelId, OpenAiAuthMode.ApiKey, cancellationToken);

    public async Task<CloudKeyHealthResult> CheckSavedKeyHealthAsync(
        PolishProvider provider,
        string? configuredModelId,
        OpenAiAuthMode openAiAuthMode,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (provider is not (PolishProvider.OpenAI or PolishProvider.Anthropic or PolishProvider.Gemini) ||
            (provider == PolishProvider.OpenAI && openAiAuthMode == OpenAiAuthMode.ChatGptPlan))
        {
            return new CloudKeyHealthResult(CloudKeyHealthStatus.NotApplicable, []);
        }

        var (raw, apiKey) = await DiscoverRawWithCredentialAsync(provider, cancellationToken).ConfigureAwait(false);
        switch (raw.Status)
        {
            case CloudModelCatalogStatus.MissingCredential:
                return new CloudKeyHealthResult(CloudKeyHealthStatus.NotApplicable, []);

            case CloudModelCatalogStatus.KeyRejected:
                return new CloudKeyHealthResult(CloudKeyHealthStatus.KeyRejected, []);

            case CloudModelCatalogStatus.CredentialUnavailable:
            case CloudModelCatalogStatus.ProviderUnavailable:
            case CloudModelCatalogStatus.InvalidResponse:
            case CloudModelCatalogStatus.ListingDenied:
                return new CloudKeyHealthResult(CloudKeyHealthStatus.Inconclusive, []);

            case CloudModelCatalogStatus.Ready:
            {
                var filtered = Filter(provider, raw.ModelIds);
                var checkedModel = string.IsNullOrWhiteSpace(configuredModelId)
                    ? null
                    : configuredModelId.Trim();
                if (checkedModel is null)
                {
                    return new CloudKeyHealthResult(CloudKeyHealthStatus.Accepted, filtered);
                }

                if (raw.ModelIds.Contains(checkedModel, StringComparer.OrdinalIgnoreCase) ||
                    filtered.Contains(checkedModel, StringComparer.OrdinalIgnoreCase))
                {
                    return new CloudKeyHealthResult(CloudKeyHealthStatus.Accepted, filtered, checkedModel);
                }

                if (string.IsNullOrWhiteSpace(apiKey))
                {
                    return new CloudKeyHealthResult(CloudKeyHealthStatus.Inconclusive, filtered, checkedModel);
                }

                var lookupStatus = await ProbeSingleModelAsync(
                    provider,
                    apiKey,
                    checkedModel,
                    cancellationToken).ConfigureAwait(false);
                return new CloudKeyHealthResult(lookupStatus, filtered, checkedModel);
            }

            default:
                return new CloudKeyHealthResult(CloudKeyHealthStatus.Inconclusive, []);
        }
    }

    private async Task<CloudKeyHealthStatus> ProbeSingleModelAsync(
        PolishProvider provider,
        string apiKey,
        string modelId,
        CancellationToken cancellationToken)
    {
        var escaped = Uri.EscapeDataString(modelId);
        var endpoint = provider switch
        {
            PolishProvider.OpenAI => new Uri($"https://api.openai.com/v1/models/{escaped}"),
            PolishProvider.Anthropic => new Uri($"https://api.anthropic.com/v1/models/{escaped}"),
            PolishProvider.Gemini => new Uri($"https://generativelanguage.googleapis.com/v1beta/models/{escaped}"),
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "Not a cloud provider."),
        };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_requestTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            ApplyAuthHeaders(request, provider, apiKey);
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                return CloudKeyHealthStatus.Accepted;
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return CloudKeyHealthStatus.ModelUnavailable;
            }

            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
                (response.StatusCode == HttpStatusCode.BadRequest &&
                 body.Contains("API_KEY_INVALID", StringComparison.OrdinalIgnoreCase)))
            {
                return CloudKeyHealthStatus.KeyRejected;
            }

            return CloudKeyHealthStatus.Inconclusive;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is OperationCanceledException or HttpRequestException or IOException or InvalidOperationException)
        {
            return CloudKeyHealthStatus.Inconclusive;
        }
    }

    private static void ApplyAuthHeaders(
        HttpRequestMessage request,
        PolishProvider provider,
        string apiKey)
    {
        switch (provider)
        {
            case PolishProvider.OpenAI:
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                break;
            case PolishProvider.Anthropic:
                request.Headers.Add("x-api-key", apiKey);
                request.Headers.Add("anthropic-version", AnthropicPolishProvider.ApiVersion);
                break;
            case PolishProvider.Gemini:
                request.Headers.Add("x-goog-api-key", apiKey);
                break;
        }
    }

    private async Task<CloudModelCatalogResult> DiscoverChatGptPlanAsync(
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_chatGptSessionSource is null)
        {
            return Empty(CloudModelCatalogStatus.MissingCredential);
        }

        var tokenResult = await _chatGptSessionSource.AcquireAccessTokenAsync(cancellationToken)
            .ConfigureAwait(false);
        if (tokenResult.Status != ChatGptTokenAcquireStatus.Ready ||
            string.IsNullOrWhiteSpace(tokenResult.Token?.AccessToken))
        {
            return Empty(tokenResult.Status switch
            {
                ChatGptTokenAcquireStatus.SignedOut => CloudModelCatalogStatus.MissingCredential,
                ChatGptTokenAcquireStatus.SignedOutByServer => CloudModelCatalogStatus.KeyRejected,
                ChatGptTokenAcquireStatus.StorageUnreadable or ChatGptTokenAcquireStatus.PlanBlocked =>
                    CloudModelCatalogStatus.CredentialUnavailable,
                _ => CloudModelCatalogStatus.ProviderUnavailable,
            });
        }

        var accessToken = tokenResult.Token.AccessToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_requestTimeout);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, OpenAiModelsEndpoint);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeout.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    var refreshed = await _chatGptSessionSource.RefreshAccessTokenAsync(accessToken, timeout.Token)
                        .ConfigureAwait(false);
                    if (refreshed.Status == ChatGptTokenAcquireStatus.Ready &&
                        !string.IsNullOrWhiteSpace(refreshed.Token?.AccessToken))
                    {
                        accessToken = refreshed.Token.AccessToken;
                        continue;
                    }

                    return Empty(refreshed.Status == ChatGptTokenAcquireStatus.SignedOutByServer
                        ? CloudModelCatalogStatus.KeyRejected
                        : CloudModelCatalogStatus.ProviderUnavailable);
                }

                await RequireSuccessAsync(response, providerRejectsForbidden: true, timeout.Token)
                    .ConfigureAwait(false);
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token)
                    .ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token)
                    .ConfigureAwait(false);
                var modelIds = document.RootElement.TryGetProperty("models", out _)
                    ? ChatGptPlanModels.Parse(document)
                    : ParseOpenAiDataModelIds(document);
                return new CloudModelCatalogResult(CloudModelCatalogStatus.Ready, modelIds);
            }

            return Empty(CloudModelCatalogStatus.KeyRejected);
        }
        catch (CatalogHttpException exception)
        {
            // Under a ChatGPT plan there is no key to limit: a refusal there ends the session, as before.
            return Empty(exception.Status == CloudModelCatalogStatus.ListingDenied
                ? CloudModelCatalogStatus.KeyRejected
                : exception.Status);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Empty(CloudModelCatalogStatus.ProviderUnavailable);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException)
        {
            return Empty(CloudModelCatalogStatus.ProviderUnavailable);
        }
        catch (Exception exception) when (exception is JsonException or IOException or InvalidOperationException)
        {
            return Empty(CloudModelCatalogStatus.InvalidResponse);
        }
    }

    private static IReadOnlyList<string> ParseOpenAiDataModelIds(JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array)
        {
            throw InvalidResponse();
        }

        return Filter(
            PolishProvider.OpenAI,
            data.EnumerateArray()
                .Select(model => model.TryGetProperty("id", out var id) ? id.GetString() : null)
                .Where(modelId => !string.IsNullOrWhiteSpace(modelId))
                .Cast<string>());
    }

    private async Task<(CloudModelCatalogResult Catalog, string? ApiKey)> DiscoverRawWithCredentialAsync(
        PolishProvider provider,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (provider is not (PolishProvider.OpenAI or PolishProvider.Anthropic or PolishProvider.Gemini))
        {
            throw new ArgumentOutOfRangeException(
                nameof(provider),
                provider,
                "Cloud model discovery supports OpenAI, Anthropic, and Gemini.");
        }

        ApiKeyReadResult credential;
        try
        {
            credential = _apiKeyStore.Read(provider);
        }
        catch (Exception exception) when (
            exception is not (OutOfMemoryException or StackOverflowException))
        {
            return (Empty(CloudModelCatalogStatus.CredentialUnavailable), null);
        }

        if (credential.Status == ApiKeyReadStatus.Missing)
        {
            return (Empty(CloudModelCatalogStatus.MissingCredential), null);
        }

        if (credential.Status != ApiKeyReadStatus.Found || string.IsNullOrWhiteSpace(credential.Value))
        {
            return (Empty(CloudModelCatalogStatus.CredentialUnavailable), null);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_requestTimeout);
        try
        {
            var modelIds = provider switch
            {
                PolishProvider.OpenAI => await DiscoverOpenAiAsync(
                    credential.Value,
                    timeout.Token).ConfigureAwait(false),
                PolishProvider.Anthropic => await DiscoverAnthropicAsync(
                    credential.Value,
                    timeout.Token).ConfigureAwait(false),
                PolishProvider.Gemini => await DiscoverGeminiAsync(
                    credential.Value,
                    timeout.Token).ConfigureAwait(false),
                _ => throw new UnreachableException(),
            };
            return (new CloudModelCatalogResult(CloudModelCatalogStatus.Ready, modelIds), credential.Value);
        }
        catch (CatalogHttpException exception)
        {
            return (Empty(exception.Status), credential.Value);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (Empty(CloudModelCatalogStatus.ProviderUnavailable), credential.Value);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException)
        {
            return (Empty(CloudModelCatalogStatus.ProviderUnavailable), credential.Value);
        }
        catch (Exception exception) when (exception is JsonException or IOException or InvalidOperationException)
        {
            return (Empty(CloudModelCatalogStatus.InvalidResponse), credential.Value);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _httpClient.Dispose();
    }

    internal static IReadOnlyList<string> Filter(
        PolishProvider provider,
        IEnumerable<string> modelIds) => modelIds
        .Where(modelId => IsCandidate(provider, modelId))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(modelId => modelId.StartsWith(CloudPolishOptions.FineTunePrefix, StringComparison.OrdinalIgnoreCase))
        .ThenBy(modelId => modelId, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    private async Task<IReadOnlyList<string>> DiscoverOpenAiAsync(
        string apiKey,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, OpenAiModelsEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        await RequireSuccessAsync(response, providerRejectsForbidden: true, cancellationToken)
            .ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(
            stream,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array)
        {
            throw InvalidResponse();
        }

        return data.EnumerateArray()
            .Select(model => model.TryGetProperty("id", out var id) ? id.GetString() : null)
            .Where(modelId => !string.IsNullOrWhiteSpace(modelId))
            .Cast<string>()
            .ToArray();
    }

    private async Task<IReadOnlyList<string>> DiscoverAnthropicAsync(
        string apiKey,
        CancellationToken cancellationToken)
    {
        var modelIds = new List<string>();
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        string? afterId = null;
        for (var page = 0; page < 20; page++)
        {
            var endpoint = afterId is null
                ? AnthropicModelsEndpoint
                : new Uri($"{AnthropicModelsEndpoint}&after_id={Uri.EscapeDataString(afterId)}");
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Add("x-api-key", apiKey);
            request.Headers.Add("anthropic-version", AnthropicPolishProvider.ApiVersion);
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            await RequireSuccessAsync(response, providerRejectsForbidden: true, cancellationToken)
                .ConfigureAwait(false);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(
                stream,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = document.RootElement;
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                throw InvalidResponse();
            }

            foreach (var model in data.EnumerateArray())
            {
                if (model.TryGetProperty("id", out var id) && !string.IsNullOrWhiteSpace(id.GetString()))
                {
                    modelIds.Add(id.GetString()!);
                }
            }

            var hasMore = root.TryGetProperty("has_more", out var hasMoreElement) &&
                hasMoreElement.ValueKind == JsonValueKind.True;
            if (!hasMore)
            {
                return modelIds;
            }

            afterId = root.TryGetProperty("last_id", out var lastIdElement)
                ? lastIdElement.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(afterId) || !seenCursors.Add(afterId))
            {
                throw InvalidResponse();
            }
        }

        throw InvalidResponse();
    }

    private async Task<IReadOnlyList<string>> DiscoverGeminiAsync(
        string apiKey,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, GeminiModelsEndpoint);
        request.Headers.Add("x-goog-api-key", apiKey);
        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        await RequireSuccessAsync(response, providerRejectsForbidden: true, cancellationToken)
            .ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(
            stream,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("models", out var models) ||
            models.ValueKind != JsonValueKind.Array)
        {
            throw InvalidResponse();
        }

        var modelIds = new List<string>();
        foreach (var model in models.EnumerateArray())
        {
            if (!model.TryGetProperty("supportedGenerationMethods", out var methods) ||
                methods.ValueKind != JsonValueKind.Array ||
                !methods.EnumerateArray().Any(method =>
                    string.Equals(method.GetString(), "generateContent", StringComparison.Ordinal)))
            {
                continue;
            }

            if (model.TryGetProperty("name", out var name) && !string.IsNullOrWhiteSpace(name.GetString()))
            {
                modelIds.Add(name.GetString()!.StartsWith("models/", StringComparison.Ordinal)
                    ? name.GetString()!["models/".Length..]
                    : name.GetString()!);
            }
        }

        return modelIds;
    }

    private static async Task RequireSuccessAsync(
        HttpResponseMessage response,
        bool providerRejectsForbidden,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var rejected = response.StatusCode == HttpStatusCode.Unauthorized ||
            response.StatusCode == HttpStatusCode.BadRequest &&
            body.Contains("API_KEY_INVALID", StringComparison.OrdinalIgnoreCase);
        throw new CatalogHttpException(
            rejected ? CloudModelCatalogStatus.KeyRejected
            : providerRejectsForbidden && response.StatusCode == HttpStatusCode.Forbidden
                ? CloudModelCatalogStatus.ListingDenied
            : CloudModelCatalogStatus.ProviderUnavailable);
    }

    internal static bool IsExcludedModelId(string? modelId) =>
        !string.IsNullOrWhiteSpace(modelId) &&
        ContainsSharedExclusion(modelId.ToLowerInvariant());

    internal static bool ContainsSharedExclusion(string loweredModelId) =>
        ExcludedPatterns.Any(pattern => loweredModelId.Contains(pattern, StringComparison.Ordinal));

    internal static bool IsNonPolishOpenAiModel(string loweredModelId) =>
        OpenAiNonChatPatterns.Any(pattern => loweredModelId.Contains(pattern, StringComparison.Ordinal));

    private static bool IsCandidate(PolishProvider provider, string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        var lowered = modelId.ToLowerInvariant();
        if (ContainsSharedExclusion(lowered) ||
            VersionedDuplicateSuffixes.Any(suffix => lowered.EndsWith(suffix, StringComparison.Ordinal)) ||
            lowered.Contains("latest", StringComparison.Ordinal))
        {
            return false;
        }

        return provider switch
        {
            PolishProvider.OpenAI => CloudPolishOptions.ModelIdLooksLikeProvider(modelId, provider) &&
                !IsNonPolishOpenAiModel(lowered),
            PolishProvider.Anthropic or PolishProvider.Gemini =>
                CloudPolishOptions.ModelIdLooksLikeProvider(modelId, provider),
            _ => false,
        };
    }

    private static CloudModelCatalogResult Empty(CloudModelCatalogStatus status) =>
        new(status, []);

    private static CatalogHttpException InvalidResponse() =>
        new(CloudModelCatalogStatus.InvalidResponse);

    private sealed class CatalogHttpException(CloudModelCatalogStatus status) : Exception
    {
        public CloudModelCatalogStatus Status { get; } = status;
    }
}
