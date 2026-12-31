using System.ComponentModel;
using System.Globalization;
using System.Security;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>How a request to store a provider key went.</summary>
public enum ApiKeySaveOutcome
{
    /// <summary>The chosen provider runs on this PC or is off; it has no key to store.</summary>
    NotACloudProvider,

    /// <summary>Nothing was typed; nothing was stored.</summary>
    EmptyKey,

    /// <summary>Stored in Windows Credential Manager.</summary>
    Saved,

    /// <summary>Windows Credential Manager refused; nothing was written anywhere.</summary>
    StorageUnavailable,
}

/// <summary>Whether a key removal should be offered at all, before the window asks for confirmation.</summary>
public enum ApiKeyRemovalCheck
{
    NotACloudProvider,
    NothingStored,
    Confirm,
}

/// <summary>How a confirmed key removal went.</summary>
public enum ApiKeyRemoveOutcome
{
    Removed,
    StorageUnavailable,
}

/// <summary>What a model discovery came back with, in provider-neutral terms.</summary>
public enum PolishModelDiscoveryStatus
{
    Ready,
    OllamaNotReady,
    MissingCredential,
    CredentialUnavailable,
    KeyRejected,
    ProviderUnavailable,
    InvalidResponse,
    ListingDenied,
}

public sealed record PolishModelDiscovery(
    PolishModelDiscoveryStatus Status,
    IReadOnlyList<string> ModelIds,
    IReadOnlyList<string>? RemoteModelIds = null);

/// <summary>Where the presenter's model knowledge comes from; the app adapts the concrete clients behind it.</summary>
/// <remarks>
/// A PORT, SO THE DECISIONS CAN BE TESTED WITHOUT AN HTTP CLIENT. The recommended model per provider
/// and the "does this id look like this provider's" rule live beside the clients that know the
/// providers; the presenter asks rather than copies, so there is one answer.
/// </remarks>
public interface IPolishModelSource
{
    /// <summary>The recommended model for a provider that has one, or null.</summary>
    string? RecommendedModel(PolishProvider provider);

    /// <summary>The recommended model for a provider and OpenAI auth mode, or null.</summary>
    string? RecommendedModel(PolishProvider provider, OpenAiAuthMode openAiAuthMode) =>
        RecommendedModel(provider);

    /// <summary>Whether a typed model id is plausibly one of this provider's.</summary>
    bool ModelIdBelongsTo(string? modelId, PolishProvider provider);

    /// <summary>Lists what the provider offers. Sends the stored credential only, never a transcript.</summary>
    Task<PolishModelDiscovery> DiscoverAsync(PolishProvider provider, string? ollamaEndpoint, CancellationToken cancellationToken);

    /// <summary>Lists what the provider offers for the active OpenAI auth mode.</summary>
    Task<PolishModelDiscovery> DiscoverAsync(
        PolishProvider provider,
        string? ollamaEndpoint,
        OpenAiAuthMode openAiAuthMode,
        CancellationToken cancellationToken) =>
        DiscoverAsync(provider, ollamaEndpoint, cancellationToken);

    /// <summary>Lists a cloud provider's models with a key that is not stored anywhere, to try it before keeping it.</summary>
    Task<PolishModelDiscovery> DiscoverWithKeyAsync(PolishProvider provider, string candidateKey, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}

/// <summary>What the model controls should show after a refresh.</summary>
/// <param name="Models">The picker's choices.</param>
/// <param name="SelectedIndex">Which of them matches the selected model id, or -1.</param>
/// <param name="ModelToApply">A model id to apply to the selection, or null to keep the current selection.</param>
/// <param name="Discovery">What discovery reported, or null when the provider has nothing to discover.</param>
/// <param name="GoneModelId">The remembered model the service no longer lists, when there is one.</param>
public sealed record PolishModelChoices(
    PolishProvider Provider,
    IReadOnlyList<string> Models,
    int SelectedIndex,
    string? ModelToApply,
    PolishModelDiscovery? Discovery,
    string? GoneModelId = null);

/// <summary>What a provider offers, as listed for one refresh.</summary>
/// <param name="Ticket">Which refresh asked; the page checks it is still the latest right before applying.</param>
/// <param name="Discovery">What discovery reported, or null when the provider has nothing to discover.</param>
public sealed record PolishModelListing(
    int Ticket,
    PolishProvider Provider,
    IReadOnlyList<string> Models,
    PolishModelDiscovery? Discovery);

/// <summary>How a pasted key fared.</summary>
/// <param name="Refused">The provider refused the key, so it was not stored.</param>
/// <param name="Saved">What storing it did; meaningless when it was refused.</param>
public sealed record PolishKeyCheck(bool Refused, ApiKeySaveOutcome Saved);

/// <summary>The decisions the Polish page makes about providers, their keys and their models, without the page.</summary>
/// <remarks>
/// THE SECRET NEVER LEAVES THE STORE THROUGH HERE. The presenter stores and deletes; it reads only a
/// status. Discovery sends the stored credential to the provider's model listing and nothing else -
/// no transcript, no generation request - which is the consent line product invariant 4 draws.
///
/// A LATE ANSWER IS THROWN AWAY. Discovery takes as long as the provider takes, and a person can
/// change provider twice in that time; every refresh carries a ticket, a listing overtaken by the
/// time it returns is answered with null, and the page asks <see cref="IsCurrent"/> once more on its
/// own thread right before it applies one, so the page shows the provider chosen last.
///
/// THE SELECTION IS READ WHEN THE LISTING IS APPLIED, NOT WHEN IT WAS ASKED FOR. Listing and choosing are
/// two steps for that reason: a model chosen while the listing was out is honoured.
///
/// A DISCOVERY RUNS INSIDE THE PRESENTATION'S GATE. The exit disposes the model source once the
/// presentation has closed; a discovery still out at that moment would lose its client mid-call, so
/// each takes a lease and runs under the closing token, and one refused or stopped by the close
/// answers null, as an overtaken one does.
/// </remarks>
public sealed class ProviderSettingsPresenter
{
    private readonly IApiKeyStore _keys;
    private readonly IPolishModelSource _models;
    private readonly PresentationAdmission _admission;
    private int _discoveryVersion;

    /// <param name="admission">The presentation's gate; one of this presenter's own, never closed, when it stands alone.</param>
    public ProviderSettingsPresenter(IApiKeyStore keys, IPolishModelSource models, PresentationAdmission? admission = null)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(models);
        _keys = keys;
        _models = models;
        _admission = admission ?? new PresentationAdmission();
    }

    public static bool IsCloudProvider(PolishProvider provider) =>
        provider is PolishProvider.OpenAI or PolishProvider.Anthropic or PolishProvider.Gemini;

    /// <summary>Whether the provider takes a model id at all: local Ollama and the three cloud providers do.</summary>
    public static bool UsesAModel(PolishProvider provider) =>
        provider is PolishProvider.Ollama or PolishProvider.OpenAI or PolishProvider.Anthropic or PolishProvider.Gemini;

    /// <summary>Whether a key is stored for the provider, without revealing it.</summary>
    public ApiKeyReadStatus KeyStatus(PolishProvider provider) =>
        IsCloudProvider(provider) ? _keys.GetStatus(provider) : ApiKeyReadStatus.Missing;

    /// <summary>Returns the provider's curated default model identifier, when defined.</summary>
    public string? RecommendedModel(PolishProvider provider) => _models.RecommendedModel(provider);

    /// <summary>Returns the provider's curated default model identifier for the given OpenAI auth mode.</summary>
    public string? RecommendedModel(PolishProvider provider, OpenAiAuthMode openAiAuthMode) =>
        _models.RecommendedModel(provider, openAiAuthMode);

    /// <summary>Returns whether a saved model identifier plausibly belongs to the given provider.</summary>
    public bool ModelIdBelongsTo(string? modelId, PolishProvider provider) =>
        _models.ModelIdBelongsTo(modelId, provider);

    /// <summary>Stores a key for a cloud provider. The value is trimmed; blank is refused before the store is touched.</summary>
    public ApiKeySaveOutcome SaveKey(PolishProvider provider, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!IsCloudProvider(provider))
        {
            return ApiKeySaveOutcome.NotACloudProvider;
        }

        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return ApiKeySaveOutcome.EmptyKey;
        }

        try
        {
            _keys.Store(provider, trimmed);
            return ApiKeySaveOutcome.Saved;
        }
        catch (Exception exception) when (IsCredentialStorageFailure(exception))
        {
            return ApiKeySaveOutcome.StorageUnavailable;
        }
    }

    /// <summary>Tries a pasted key against its provider and stores it unless the provider refuses it.</summary>
    /// <remarks>A check that could not run (no network, provider down) says nothing against the key, so it is stored.</remarks>
    /// <param name="stillWanted">Asked on the caller's thread after the check; false stores nothing.</param>
    /// <returns>What happened, or null when the answer is no longer wanted or the presentation is closing.</returns>
    public async Task<PolishKeyCheck?> CheckThenSaveKeyAsync(
        PolishProvider provider,
        string value,
        Func<bool>? stillWanted = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        var trimmed = value.Trim();
        if (!IsCloudProvider(provider) || trimmed.Length == 0)
        {
            return new PolishKeyCheck(Refused: false, SaveKey(provider, value));
        }

        if (!_admission.TryEnter(out var lease))
        {
            return null;
        }

        using (lease)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Closing);
            try
            {
                var discovery = await _models.DiscoverWithKeyAsync(provider, trimmed, stop.Token).ConfigureAwait(true);
                if (stillWanted?.Invoke() == false)
                {
                    return null;
                }

                return discovery.Status == PolishModelDiscoveryStatus.KeyRejected
                    ? new PolishKeyCheck(Refused: true, default)
                    : new PolishKeyCheck(Refused: false, SaveKey(provider, trimmed));
            }
            catch (OperationCanceledException) when (lease.Closing.IsCancellationRequested)
            {
                return null;
            }
        }
    }

    /// <summary>Whether there is a key to remove; the window asks the person only when there is.</summary>
    public ApiKeyRemovalCheck CheckKeyRemoval(PolishProvider provider)
    {
        if (!IsCloudProvider(provider))
        {
            return ApiKeyRemovalCheck.NotACloudProvider;
        }

        return _keys.GetStatus(provider) == ApiKeyReadStatus.Missing
            ? ApiKeyRemovalCheck.NothingStored
            : ApiKeyRemovalCheck.Confirm;
    }

    /// <summary>Removes the stored key, after the window has confirmed.</summary>
    public ApiKeyRemoveOutcome RemoveKey(PolishProvider provider)
    {
        try
        {
            _keys.Delete(provider);
            return ApiKeyRemoveOutcome.Removed;
        }
        catch (Exception exception) when (IsCredentialStorageFailure(exception))
        {
            return ApiKeyRemoveOutcome.StorageUnavailable;
        }
    }

    /// <summary>Lists what the provider offers, discovering where the provider allows it.</summary>
    /// <returns>The listing, or null when a later refresh has overtaken this one by the time it returns, or the presentation is closing.</returns>
    public Task<PolishModelListing?> ListModelsAsync(
        PolishProvider provider,
        string? ollamaEndpoint,
        CancellationToken cancellationToken = default) =>
        ListModelsAsync(
            provider,
            ollamaEndpoint,
            OpenAiAuthMode.ApiKey,
            chatGptSession: null,
            chatGptStorageUnreadable: false,
            cancellationToken);

    public async Task<PolishModelListing?> ListModelsAsync(
        PolishProvider provider,
        string? ollamaEndpoint,
        OpenAiAuthMode openAiAuthMode,
        ChatGptSessionSnapshot? chatGptSession = null,
        bool chatGptStorageUnreadable = false,
        CancellationToken cancellationToken = default)
    {
        if (!_admission.TryEnter(out var lease))
        {
            return null;
        }

        using (lease)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Closing);
            try
            {
                return await ListInsideAsync(
                    provider,
                    ollamaEndpoint,
                    openAiAuthMode,
                    chatGptSession,
                    chatGptStorageUnreadable,
                    stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lease.Closing.IsCancellationRequested)
            {
                return null;
            }
        }
    }

    private async Task<PolishModelListing?> ListInsideAsync(
        PolishProvider provider,
        string? ollamaEndpoint,
        OpenAiAuthMode openAiAuthMode,
        ChatGptSessionSnapshot? chatGptSession,
        bool chatGptStorageUnreadable,
        CancellationToken cancellationToken)
    {
        var ticket = Interlocked.Increment(ref _discoveryVersion);

        IReadOnlyList<string> models = provider switch
        {
            PolishProvider.EgOne => ["eg-1"],
            PolishProvider.S1Mini => [EnviousWispr.Core.Polish.EgOneModelCatalog.S1MiniId],
            _ => [],
        };

        PolishModelDiscovery? discovery = null;
        if (provider == PolishProvider.Ollama)
        {
            discovery = await _models.DiscoverAsync(provider, ollamaEndpoint, cancellationToken).ConfigureAwait(false);
            models = discovery.ModelIds;
        }
        else if (provider == PolishProvider.OpenAI && openAiAuthMode == OpenAiAuthMode.ChatGptPlan)
        {
            if (chatGptStorageUnreadable)
            {
                discovery = new PolishModelDiscovery(PolishModelDiscoveryStatus.CredentialUnavailable, []);
            }
            else if (chatGptSession is not { Status: ChatGptSessionStatus.Ready } || chatGptSession.Block is not null)
            {
                discovery = new PolishModelDiscovery(PolishModelDiscoveryStatus.MissingCredential, []);
            }
            else
            {
                models = _models.RecommendedModel(provider, openAiAuthMode) is { } recommended ? [recommended] : [];
                discovery = await _models.DiscoverAsync(provider, null, openAiAuthMode, cancellationToken)
                    .ConfigureAwait(false);
                if (discovery.Status == PolishModelDiscoveryStatus.Ready && discovery.ModelIds.Count > 0)
                {
                    models = discovery.ModelIds;
                }
                else if (discovery.Status is PolishModelDiscoveryStatus.MissingCredential or PolishModelDiscoveryStatus.CredentialUnavailable)
                {
                    models = [];
                }
            }
        }
        else if (IsCloudProvider(provider))
        {
            var keyStatus = _keys.GetStatus(provider);
            if (keyStatus == ApiKeyReadStatus.Missing)
            {
                discovery = new PolishModelDiscovery(PolishModelDiscoveryStatus.MissingCredential, []);
            }
            else if (keyStatus == ApiKeyReadStatus.Unavailable)
            {
                discovery = new PolishModelDiscovery(PolishModelDiscoveryStatus.CredentialUnavailable, []);
            }
            else
            {
                models = _models.RecommendedModel(provider) is { } recommended ? [recommended] : [];
                discovery = await _models.DiscoverAsync(provider, null, cancellationToken).ConfigureAwait(false);
                if (discovery.Status == PolishModelDiscoveryStatus.Ready && discovery.ModelIds.Count > 0)
                {
                    models = discovery.ModelIds;
                }
                else if (discovery.Status is PolishModelDiscoveryStatus.MissingCredential or PolishModelDiscoveryStatus.CredentialUnavailable)
                {
                    models = [];
                }
            }
        }

        return IsCurrent(ticket) ? new PolishModelListing(ticket, provider, models, discovery) : null;
    }

    /// <summary>Whether a listing is still the latest asked for. The page asks again on its own thread, right before it applies one.</summary>
    /// <remarks>
    /// ASKED TWICE, ON PURPOSE. The listing answers its own question when it returns, but the page
    /// applies it on the UI thread some time later, and a person can change provider in between; the
    /// second question is asked there, with no wait between the answer and the controls.
    /// </remarks>
    public bool IsCurrent(int ticket) => ticket == Volatile.Read(ref _discoveryVersion);

    /// <summary>Whether a saved model name can be this provider's. Another provider's name is not (#665).</summary>
    public bool CanBeModelOf(PolishProvider provider, string? modelId)
    {
        var id = modelId?.Trim() ?? string.Empty;
        if (id.Length == 0 || provider != PolishProvider.Ollama)
        {
            return id.Length > 0 && _models.ModelIdBelongsTo(id, provider);
        }

        // An Ollama name with a tag may look like anything ("gpt-oss:20b"); a bare cloud or built-in name is not one.
        return id.Contains(':', StringComparison.Ordinal) ||
            (!EnginePolishPresentation.IsKnownEgOneModelId(id) &&
             !_models.ModelIdBelongsTo(id, PolishProvider.OpenAI) &&
             !_models.ModelIdBelongsTo(id, PolishProvider.Anthropic) &&
             !_models.ModelIdBelongsTo(id, PolishProvider.Gemini));
    }

    /// <summary>The model to show on switching to a provider: the one chosen for it before, else none.</summary>
    public string RememberedSelection(PolishProvider provider, PolishPreferences saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        var remembered = saved.Provider == provider ? saved.ModelId : saved.RememberedModel(provider);
        return CanBeModelOf(provider, remembered) ? remembered!.Trim() : string.Empty;
    }

    /// <summary>The model Setup suggests for a service: the one used with it before, else the recommended one (#665).</summary>
    /// <remarks>An OpenAI model is remembered for the sign-in it was chosen under; a plan's model may not work with a key.</remarks>
    public string? SuggestedModel(PolishProvider provider, OpenAiAuthMode openAiAuthMode, PolishPreferences saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        var remembered = provider != PolishProvider.OpenAI || openAiAuthMode == saved.OpenAiAuthMode
            ? RememberedSelection(provider, saved)
            : string.Empty;
        return remembered.Length > 0 ? remembered : _models.RecommendedModel(provider, openAiAuthMode);
    }

    /// <summary>Works out what the model picker should show, from a listing and the active selection.</summary>
    /// <param name="currentModelId">The selected model id at the moment of applying - not when the listing was asked for.</param>
    /// <param name="chooseDefault">Whether an unset or unlisted selection should fall back to an available choice.</param>
    /// <param name="restored">Whether the selection is a remembered model brought back by a change of provider.</param>
    /// <remarks>
    /// PURE, AND READ AT THE MOMENT OF APPLYING. A selection updated while the listing was out is the one
    /// the person wants; deciding against the value as it was when the request left would overwrite it.
    /// </remarks>
    public PolishModelChoices Choose(PolishModelListing listing, string currentModelId, bool chooseDefault, bool restored = false)
    {
        ArgumentNullException.ThrowIfNull(listing);
        ArgumentNullException.ThrowIfNull(currentModelId);
        var models = listing.Models;
        var current = currentModelId.Trim();
        var selectedIndex = IndexOf(models, current, listing.Provider);
        string? modelToApply = null;

        // A REMEMBERED MODEL THE SERVICE NO LONGER LISTS IS NOT BROUGHT BACK (#665): the person chooses again,
        // and until then a dictation uses the recommended one. Only a list the service sent can say so.
        if (restored && IsCloudProvider(listing.Provider) && current.Length > 0 && selectedIndex < 0 &&
            listing.Discovery is { Status: PolishModelDiscoveryStatus.Ready, ModelIds.Count: > 0 } &&
            IndexOfDated(models, current) < 0)
        {
            return new PolishModelChoices(listing.Provider, models, -1, string.Empty, listing.Discovery, current);
        }

        if (chooseDefault && selectedIndex < 0 && models.Count > 0)
        {
            // Keep an existing model that still belongs to the selected cloud provider (for example, when
            // rotating an API key while a custom or deprecated snapshot ID is configured); only pick a
            // default from the list when unset or from a different provider.
            if (!IsCloudProvider(listing.Provider) || !_models.ModelIdBelongsTo(current, listing.Provider))
            {
                if (listing.Provider == PolishProvider.Ollama)
                {
                    // HOSTED OLLAMA MODELS NEVER BECOME THE AUTOMATIC DEFAULT. Only a local model on this PC may be
                    // selected automatically when no selection is set; sending transcript text to Ollama's servers
                    // requires an explicit hosted model choice by the user.
                    var remoteIds = listing.Discovery?.RemoteModelIds;
                    var firstLocalIndex = -1;
                    for (var i = 0; i < models.Count; i++)
                    {
                        var candidate = models[i];
                        var isRemote = Core.Polish.OllamaModelCatalog.LooksLikeHostedCloudModel(candidate) ||
                            (remoteIds?.Any(remote => Core.Polish.OllamaModelCatalog.SameModel(remote, candidate)) == true);
                        if (!isRemote)
                        {
                            firstLocalIndex = i;
                            break;
                        }
                    }

                    if (firstLocalIndex >= 0)
                    {
                        modelToApply = models[firstLocalIndex];
                        selectedIndex = firstLocalIndex;
                    }
                }
                else if (!IsCloudProvider(listing.Provider))
                {
                    modelToApply = models[0];
                    selectedIndex = 0;
                }
                else
                {
                    // THE APP NEVER PICKS A MODEL THAT COSTS MORE THAN THE RECOMMENDED ONE (#665): that one or its
                    // dated name, else none and the person chooses. Another provider's name is cleared.
                    var recommended = _models.RecommendedModel(listing.Provider) ?? string.Empty;
                    selectedIndex = IndexOf(models, recommended, listing.Provider);
                    selectedIndex = selectedIndex >= 0 ? selectedIndex : IndexOfDated(models, recommended);
                    modelToApply = selectedIndex >= 0 ? models[selectedIndex] : current.Length > 0 ? string.Empty : null;
                }
            }
        }

        return new PolishModelChoices(listing.Provider, models, selectedIndex, modelToApply, listing.Discovery);
    }

    /// <summary>
    /// Ensures an active custom/offline model stays visible and selected in the picker when discovery
    /// omitted it and no fallback replacement was chosen.
    /// </summary>
    public static PolishModelChoices IncludeActiveSelectionIfMissing(
        PolishModelChoices choices,
        string? activeModelId)
    {
        ArgumentNullException.ThrowIfNull(choices);
        var trimmed = activeModelId?.Trim();
        if (choices.SelectedIndex >= 0 ||
            choices.ModelToApply is not null ||
            string.IsNullOrWhiteSpace(trimmed))
        {
            return choices;
        }

        var existingIndex = IndexOf(choices.Models, trimmed, choices.Provider);
        if (existingIndex >= 0)
        {
            return choices with { SelectedIndex = existingIndex };
        }

        var updated = new string[choices.Models.Count + 1];
        updated[0] = trimmed;
        for (var i = 0; i < choices.Models.Count; i++)
        {
            updated[i + 1] = choices.Models[i];
        }

        return choices with { Models = updated, SelectedIndex = 0 };
    }

    /// <summary>
    /// Where the field's model sits in the choices. For Ollama, <c>foo</c> and <c>foo:latest</c> are one model, as
    /// Ollama itself treats them: compared literally, a valid choice read as missing and was "repaired". Ref: #213.
    /// </summary>
    private static int IndexOf(IReadOnlyList<string> models, string current, PolishProvider provider)
    {
        for (var i = 0; i < models.Count; i++)
        {
            if (provider == PolishProvider.Ollama
                    ? Core.Polish.OllamaModelCatalog.SameModel(models[i], current)
                    : string.Equals(models[i], current, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Where this model's dated name sits (<c>name-20251001</c> or <c>name-2024-07-18</c>), or -1.</summary>
    /// <remarks>THE DATE AND NOTHING ELSE, so a sibling such as <c>name-pro</c> never stands in for <c>name</c>.</remarks>
    private static int IndexOfDated(IReadOnlyList<string> models, string name)
    {
        for (var i = 0; i < models.Count && name.Length > 0; i++)
        {
            if (models[i].StartsWith(name + "-", StringComparison.OrdinalIgnoreCase) &&
                models[i][(name.Length + 1)..] is var date &&
                (date.Length == 8 && date.All(char.IsAsciiDigit) ||
                 DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>The failures Windows Credential Manager reports when it cannot be used, as opposed to a bug.</summary>
    private static bool IsCredentialStorageFailure(Exception exception) => exception is
        Win32Exception or
        UnauthorizedAccessException or
        SecurityException or
        ArgumentException;
}
