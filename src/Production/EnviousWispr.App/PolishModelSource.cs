using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Presentation;

namespace EnviousWispr.App;

/// <summary>The app's answer to the Polish page's model questions: the cloud catalog and the local Ollama client behind one port.</summary>
/// <remarks>
/// THE WIRING IS THE APP'S, THE DECISIONS ARE THE PRESENTER'S. The catalog sends the stored credential
/// to a provider's model listing and nothing else; the Ollama client is built per call against
/// whatever endpoint the page holds, under the same loopback policy the polish provider uses, and
/// let go of when the listing is done.
/// </remarks>
internal sealed class PolishModelSource : IPolishModelSource, IDisposable
{
    private readonly CloudPolishModelCatalog _catalog;

    public PolishModelSource(
        IApiKeyStore apiKeyStore,
        IChatGptSessionTokenSource? chatGptSessionSource = null)
    {
        _catalog = new CloudPolishModelCatalog(apiKeyStore, chatGptSessionSource);
    }

    public string? RecommendedModel(PolishProvider provider) =>
        RecommendedModel(provider, OpenAiAuthMode.ApiKey);

    public string? RecommendedModel(PolishProvider provider, OpenAiAuthMode openAiAuthMode) =>
        ProviderSettingsPresenter.IsCloudProvider(provider)
            ? CloudPolishOptions.DefaultModel(provider, openAiAuthMode)
            : null;

    public bool ModelIdBelongsTo(string? modelId, PolishProvider provider) =>
        ProviderSettingsPresenter.IsCloudProvider(provider) && CloudPolishOptions.ModelIdLooksLikeProvider(modelId, provider);

    public Task<PolishModelDiscovery> DiscoverAsync(
        PolishProvider provider,
        string? ollamaEndpoint,
        CancellationToken cancellationToken) =>
        DiscoverAsync(provider, ollamaEndpoint, OpenAiAuthMode.ApiKey, cancellationToken);

    public async Task<PolishModelDiscovery> DiscoverAsync(
        PolishProvider provider,
        string? ollamaEndpoint,
        OpenAiAuthMode openAiAuthMode,
        CancellationToken cancellationToken)
    {
        if (provider == PolishProvider.Ollama)
        {
            await using var client = new OllamaApiClient(ollamaEndpoint);
            var discovery = await client.DiscoverAsync(cancellationToken).ConfigureAwait(false);
            return new PolishModelDiscovery(
                // NO MODELS IS A LISTING THAT SUCCEEDED, with nothing in it: the picker may clear a model just
                // removed. Only an Ollama that did not answer is not ready. Ref: #213 review.
                discovery.Health is OllamaHealth.Ready or OllamaHealth.NoLocalModels
                    ? PolishModelDiscoveryStatus.Ready
                    : PolishModelDiscoveryStatus.OllamaNotReady,
                discovery.LocalModels.Concat(discovery.HostedModels).Select(model => model.Id).ToArray(),
                discovery.RemoteModelIds);
        }

        return Describe(await _catalog.DiscoverAsync(provider, openAiAuthMode, cancellationToken).ConfigureAwait(false));
    }

    public async Task<PolishModelDiscovery> DiscoverWithKeyAsync(
        PolishProvider provider,
        string candidateKey,
        CancellationToken cancellationToken)
    {
        using var catalog = new CloudPolishModelCatalog(new CandidateKey(candidateKey));
        var cloud = await catalog.DiscoverAsync(provider, cancellationToken).ConfigureAwait(false);
        // Only a key the service calls wrong counts as refused.
        return cloud.ListingDenied
            ? new PolishModelDiscovery(PolishModelDiscoveryStatus.ProviderUnavailable, [])
            : Describe(cloud);
    }

    private static PolishModelDiscovery Describe(CloudModelCatalogResult cloud) =>
        new(
            cloud.Status switch
            {
                CloudModelCatalogStatus.Ready => PolishModelDiscoveryStatus.Ready,
                CloudModelCatalogStatus.MissingCredential => PolishModelDiscoveryStatus.MissingCredential,
                CloudModelCatalogStatus.CredentialUnavailable => PolishModelDiscoveryStatus.CredentialUnavailable,
                CloudModelCatalogStatus.KeyRejected => PolishModelDiscoveryStatus.KeyRejected,
                CloudModelCatalogStatus.ProviderUnavailable => PolishModelDiscoveryStatus.ProviderUnavailable,
                CloudModelCatalogStatus.InvalidResponse => PolishModelDiscoveryStatus.InvalidResponse,
                _ => throw new ArgumentOutOfRangeException(nameof(cloud), cloud.Status, null),
            },
            cloud.ModelIds);

    public void Dispose() => _catalog.Dispose();

    /// <summary>Hands the catalog a pasted key for one listing; it is never written down.</summary>
    private sealed class CandidateKey(string key) : IApiKeyStore
    {
        public ApiKeyReadResult Read(PolishProvider provider) => ApiKeyReadResult.Found(key);

        public void Store(PolishProvider provider, string value) => throw new NotSupportedException();

        public void Delete(PolishProvider provider) => throw new NotSupportedException();
    }
}
