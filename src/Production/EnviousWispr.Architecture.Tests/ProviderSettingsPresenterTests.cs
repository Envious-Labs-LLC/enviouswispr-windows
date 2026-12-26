using System.ComponentModel;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The Polish page's provider decisions without the page: which providers take a key, what a blank
/// key means, what a refusing credential store means, which model the field takes when the provider
/// changes, and that a discovery overtaken by a later one is thrown away.
/// </summary>
public sealed class ProviderSettingsPresenterTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(PolishProvider.None)]
    [InlineData(PolishProvider.EgOne)]
    [InlineData(PolishProvider.Ollama)]
    public void ALocalOrAbsentProviderHasNoKeyToStoreOrRemove(PolishProvider provider)
    {
        var (presenter, keys, _) = Build();

        Assert.Equal(ApiKeySaveOutcome.NotACloudProvider, presenter.SaveKey(provider, "sk-anything"));
        Assert.Equal(ApiKeyRemovalCheck.NotACloudProvider, presenter.CheckKeyRemoval(provider));
        Assert.Empty(keys.Stored);
    }

    [Fact]
    public void ABlankKeyIsRefusedBeforeTheStoreIsTouched()
    {
        var (presenter, keys, _) = Build();

        Assert.Equal(ApiKeySaveOutcome.EmptyKey, presenter.SaveKey(PolishProvider.OpenAI, "   "));
        Assert.Empty(keys.Stored);
        Assert.Equal(0, keys.StoreCalls);
    }

    [Fact]
    public void AKeyIsStoredTrimmedAndReportedAsPresentWithoutBeingRevealed()
    {
        var (presenter, keys, _) = Build();

        Assert.Equal(ApiKeySaveOutcome.Saved, presenter.SaveKey(PolishProvider.Anthropic, "  sk-ant-123  "));

        Assert.Equal("sk-ant-123", keys.Stored[PolishProvider.Anthropic]);
        Assert.Equal(ApiKeyReadStatus.Found, presenter.KeyStatus(PolishProvider.Anthropic));
        Assert.Equal(ApiKeyReadStatus.Missing, presenter.KeyStatus(PolishProvider.OpenAI));
    }

    [Theory]
    [InlineData(typeof(Win32Exception))]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(ArgumentException))]
    public void ACredentialStoreThatRefusesIsReportedAsUnavailableForSaveAndRemove(Type failure)
    {
        var (presenter, keys, _) = Build();
        keys.FailWith = (Exception)Activator.CreateInstance(failure)!;

        Assert.Equal(ApiKeySaveOutcome.StorageUnavailable, presenter.SaveKey(PolishProvider.Gemini, "key"));
        Assert.Equal(ApiKeyRemoveOutcome.StorageUnavailable, presenter.RemoveKey(PolishProvider.Gemini));
        Assert.Empty(keys.Stored);
    }

    [Fact]
    public void AnUnexpectedStoreFailureIsNotSwallowed()
    {
        var (presenter, keys, _) = Build();
        keys.FailWith = new InvalidOperationException("a bug");

        Assert.Throws<InvalidOperationException>(() => presenter.SaveKey(PolishProvider.Gemini, "key"));
    }

    [Fact]
    public void RemovalIsOfferedOnlyWhenAKeyIsStoredAndThenRemovesIt()
    {
        var (presenter, keys, _) = Build();
        Assert.Equal(ApiKeyRemovalCheck.NothingStored, presenter.CheckKeyRemoval(PolishProvider.OpenAI));

        presenter.SaveKey(PolishProvider.OpenAI, "sk-1");
        Assert.Equal(ApiKeyRemovalCheck.Confirm, presenter.CheckKeyRemoval(PolishProvider.OpenAI));

        Assert.Equal(ApiKeyRemoveOutcome.Removed, presenter.RemoveKey(PolishProvider.OpenAI));
        Assert.False(keys.Stored.ContainsKey(PolishProvider.OpenAI));
        Assert.Equal(ApiKeyReadStatus.Missing, presenter.KeyStatus(PolishProvider.OpenAI));
    }

    [Fact]
    public async Task AProviderWithNoModelsDiscoversNothingAndOffersNothing()
    {
        var (presenter, _, models) = Build();

        var none = await RefreshAsync(presenter, PolishProvider.None, null, "gpt-4o-mini", chooseDefault: true).WaitAsync(Patience);
        var egOne = await RefreshAsync(presenter, PolishProvider.EgOne, null, string.Empty, chooseDefault: true).WaitAsync(Patience);

        Assert.Empty(none!.Models);
        Assert.Null(none.Discovery);
        Assert.Equal(["eg-1"], egOne!.Models);
        Assert.Equal("eg-1", egOne.ModelToApply);
        Assert.Equal(0, egOne.SelectedIndex);
        Assert.Equal(0, models.Discoveries);
    }

    [Fact]
    public async Task AMissingCloudKeyHidesModelsAndSaysWhyWithoutDiscovering()
    {
        var (presenter, _, models) = Build();
        models.Answer = new PolishModelDiscovery(PolishModelDiscoveryStatus.Ready, ["gpt-should-not-load"]);

        var choices = await RefreshAsync(presenter, PolishProvider.OpenAI, null, string.Empty, chooseDefault: true).WaitAsync(Patience);

        Assert.Empty(choices!.Models);
        Assert.Null(choices.ModelToApply);
        Assert.Equal(-1, choices.SelectedIndex);
        Assert.Equal(PolishModelDiscoveryStatus.MissingCredential, choices.Discovery!.Status);
        Assert.Equal(0, models.Discoveries);
    }

    [Fact]
    public async Task ACloudListingWithSavedKeySelectsFromAvailableModels()
    {
        var (presenter, keys, models) = Build();
        keys.Stored[PolishProvider.OpenAI] = "sk-test";
        models.Answer = new PolishModelDiscovery(PolishModelDiscoveryStatus.Ready, ["gpt-a", "gpt-b"]);

        // An existing model belonging to this provider (for instance when rotating an API key) is kept
        // even when omitted from the catalog.
        var kept = await RefreshAsync(presenter, PolishProvider.OpenAI, null, "gpt-custom", chooseDefault: true).WaitAsync(Patience);
        Assert.Equal(["gpt-a", "gpt-b"], kept!.Models);
        Assert.Null(kept.ModelToApply);
        Assert.Equal(-1, kept.SelectedIndex);

        // A model from another provider is cleared when the list has no recommended model to put in its place.
        var replaced = await RefreshAsync(presenter, PolishProvider.OpenAI, null, "claude-haiku", chooseDefault: true).WaitAsync(Patience);
        Assert.Equal(string.Empty, replaced!.ModelToApply);
        Assert.Equal(-1, replaced.SelectedIndex);

        // A model in the listing is selected, whatever its case.
        var matched = await RefreshAsync(presenter, PolishProvider.OpenAI, null, " GPT-B ", chooseDefault: true).WaitAsync(Patience);
        Assert.Null(matched!.ModelToApply);
        Assert.Equal(1, matched.SelectedIndex);
    }

    [Fact]
    public async Task ACloudListingWithNothingCompatibleKeepsTheRecommendation()
    {
        var (presenter, keys, models) = Build();
        keys.Stored[PolishProvider.Gemini] = "sk-gemini";
        models.Answer = new PolishModelDiscovery(PolishModelDiscoveryStatus.Ready, []);

        var choices = await RefreshAsync(presenter, PolishProvider.Gemini, null, string.Empty, chooseDefault: false).WaitAsync(Patience);

        Assert.Equal(["gemini-recommended"], choices!.Models);
        Assert.Null(choices.ModelToApply);
        Assert.Equal(-1, choices.SelectedIndex);
    }

    [Fact]
    public async Task OllamaDiscoveryUsesTheEndpointAndChoosesALocalModelOnlyWhenTheFieldNamesNone()
    {
        var (presenter, _, models) = Build();
        models.Answer = new PolishModelDiscovery(PolishModelDiscoveryStatus.Ready, ["llama3", "phi4"]);

        var blank = await RefreshAsync(presenter, PolishProvider.Ollama, "http://127.0.0.1:11434", string.Empty, chooseDefault: true).WaitAsync(Patience);
        Assert.Equal("http://127.0.0.1:11434", models.LastEndpoint);
        Assert.Equal("llama3", blank!.ModelToApply);

        var typed = await RefreshAsync(presenter, PolishProvider.Ollama, null, "phi4", chooseDefault: true).WaitAsync(Patience);
        Assert.Null(typed!.ModelToApply);
        Assert.Equal(1, typed.SelectedIndex);

        var unknown = await RefreshAsync(presenter, PolishProvider.Ollama, null, "mistral", chooseDefault: true).WaitAsync(Patience);
        Assert.Equal("llama3", unknown!.ModelToApply);

        models.Answer = new PolishModelDiscovery(PolishModelDiscoveryStatus.OllamaNotReady, []);
        var down = await RefreshAsync(presenter, PolishProvider.Ollama, null, "phi4", chooseDefault: true).WaitAsync(Patience);
        Assert.Empty(down!.Models);
        Assert.Null(down.ModelToApply);
        Assert.Equal(PolishModelDiscoveryStatus.OllamaNotReady, down.Discovery!.Status);

        // Hosted models must never become the automatic default when the field is empty; only local models qualify.
        models.Answer = new PolishModelDiscovery(
            PolishModelDiscoveryStatus.Ready,
            ["gpt-oss:120b-cloud", "custom-remote:latest"],
            RemoteModelIds: ["gpt-oss:120b-cloud", "custom-remote:latest"]);
        var hostedOnly = await RefreshAsync(presenter, PolishProvider.Ollama, null, string.Empty, chooseDefault: true).WaitAsync(Patience);
        Assert.Null(hostedOnly!.ModelToApply);
        Assert.Equal(-1, hostedOnly.SelectedIndex);

        // When both hosted and local models are present, automatic defaulting skips the hosted model and selects the first local one.
        models.Answer = new PolishModelDiscovery(
            PolishModelDiscoveryStatus.Ready,
            ["gpt-oss:120b-cloud", "qwen2.5:3b"],
            RemoteModelIds: ["gpt-oss:120b-cloud"]);
        var mixed = await RefreshAsync(presenter, PolishProvider.Ollama, null, string.Empty, chooseDefault: true).WaitAsync(Patience);
        Assert.Equal("qwen2.5:3b", mixed!.ModelToApply);
        Assert.Equal(1, mixed.SelectedIndex);
    }

    /// <summary>Ollama treats foo and foo:latest as one model; so does the picker, or a valid choice is "repaired" away. Ref: #213.</summary>
    [Fact]
    public async Task AnOllamaFieldNamingTheModelUnderItsOtherSpellingIsLeftAlone()
    {
        var (presenter, _, models) = Build();
        models.Answer = new PolishModelDiscovery(PolishModelDiscoveryStatus.Ready, ["deepseek-r1:14b", "llama3.2:latest"]);

        var choices = await RefreshAsync(presenter, PolishProvider.Ollama, null, "Llama3.2", chooseDefault: true).WaitAsync(Patience);

        Assert.Null(choices!.ModelToApply);
        Assert.Equal(1, choices.SelectedIndex);
    }

    [Fact]
    public async Task AModelSelectedWhileTheListingWasOutIsHonoured()
    {
        // THE SELECTION IS READ WHEN THE LISTING IS APPLIED. The request left with the previous
        // provider's model; by the time the listing is applied a listed model is selected, and
        // that is what the decision is made against.
        var (presenter, keys, models) = Build();
        keys.Stored[PolishProvider.OpenAI] = "sk-test";
        models.Hold = true;
        var listing = presenter.ListModelsAsync(PolishProvider.OpenAI, null);
        await models.Entered.Task.WaitAsync(Patience);
        models.Answer = new PolishModelDiscovery(PolishModelDiscoveryStatus.Ready, ["gpt-a", "gpt-b"]);
        models.Release.SetResult();
        var listed = await listing.WaitAsync(Patience);

        var choices = presenter.Choose(listed!, "gpt-b", chooseDefault: true);

        Assert.Null(choices.ModelToApply);
        Assert.Equal(1, choices.SelectedIndex);
    }

    [Fact]
    public async Task AListingCurrentWhenItReturnedIsRefusedIfAnotherRefreshBeganBeforeItWasApplied()
    {
        // THE SECOND QUESTION. Listing A returns current; before the page applies it, the person
        // changes provider and listing B completes. Asked again on the page's thread, A is no longer
        // the latest and is not applied; B is.
        var (presenter, keys, _) = Build();
        keys.Stored[PolishProvider.OpenAI] = "sk-test";
        var a = await presenter.ListModelsAsync(PolishProvider.OpenAI, null).WaitAsync(Patience);
        Assert.NotNull(a);
        Assert.True(presenter.IsCurrent(a.Ticket));

        var b = await presenter.ListModelsAsync(PolishProvider.None, null).WaitAsync(Patience);

        Assert.False(presenter.IsCurrent(a.Ticket));
        Assert.True(presenter.IsCurrent(b!.Ticket));
    }

    [Fact]
    public async Task ADiscoveryOvertakenByALaterOneIsThrownAway()
    {
        // THE PROVIDER CHANGED WHILE THE FIRST LISTING WAS STILL OUT. The second answers first; when
        // the first finally comes back it is answered with nothing, so the page shows the provider
        // chosen last rather than whichever provider's listing happened to arrive last.
        var (presenter, keys, models) = Build();
        keys.Stored[PolishProvider.OpenAI] = "sk-openai";
        keys.Stored[PolishProvider.Anthropic] = "sk-anthropic";
        models.Hold = true;
        var first = RefreshAsync(presenter, PolishProvider.OpenAI, null, string.Empty, chooseDefault: true);
        await models.Entered.Task.WaitAsync(Patience);

        models.Hold = false;
        models.Answer = new PolishModelDiscovery(PolishModelDiscoveryStatus.Ready, ["claude-x"]);
        var second = await RefreshAsync(presenter, PolishProvider.Anthropic, null, string.Empty, chooseDefault: true).WaitAsync(Patience);
        Assert.Equal(["claude-x"], second!.Models);

        models.Release.SetResult();
        Assert.Null(await first.WaitAsync(Patience));
    }

    // ---- The words the page says -----------------------------------------------------------------------------------

    /// <summary>Every provider is named the way the key page names it, and none comes out blank.</summary>
    /// <remarks>
    /// THE FALLBACK IS THE ENUM'S OWN NAME, so a provider added later is named rather than shown
    /// blank. This spelling is pinned apart from the other two the app uses on purpose: the leave
    /// guard says "Claude" and "Off", the tray says "AI Polish Off", and this page says "Anthropic"
    /// and "None". A tidy-up that folds the three together fails here instead of quietly changing
    /// words a person already reads.
    /// </remarks>
    [Theory]
    [InlineData(PolishProvider.None, "None")]
    [InlineData(PolishProvider.EgOne, "EG-1")]
    [InlineData(PolishProvider.Ollama, "Ollama")]
    [InlineData(PolishProvider.OpenAI, "OpenAI")]
    [InlineData(PolishProvider.Anthropic, "Anthropic")]
    [InlineData(PolishProvider.Gemini, "Gemini")]
    public void EveryProviderIsNamedTheWayThisPageNamesIt(PolishProvider provider, string expected)
    {
        Assert.Equal(expected, PolishProviderCopy.DisplayName(provider));
    }

    /// <summary>Every discovery outcome says something different, and says what to do about it.</summary>
    /// <remarks>
    /// NINE ANSWERS THAT MUST STAY NINE ANSWERS. "No compatible models" after a good key means the
    /// provider has nothing to offer; a rejected key means replace the key; an unreachable provider
    /// means check the connection. Collapse any two and the person is sent to fix the wrong thing,
    /// and nothing inside a window could prove they stayed apart.
    /// </remarks>
    [Fact]
    public void EveryDiscoveryOutcomeSaysWhatItFoundAndWhatToDoNext()
    {
        Assert.Equal(
            $"{Count(2)} Ollama models available. Local models stay on this PC; hosted models run on Ollama's servers.",
            PolishProviderCopy.ModelDiscoveryNotice(PolishProvider.Ollama, Discovery(PolishModelDiscoveryStatus.Ready, 2)));

        Assert.Equal(
            "Ollama is not ready at this endpoint. Start Ollama or enter another loopback endpoint.",
            PolishProviderCopy.ModelDiscoveryNotice(PolishProvider.Ollama, Discovery(PolishModelDiscoveryStatus.OllamaNotReady, 0)));

        Assert.Equal(
            $"{Count(3)} compatible Anthropic models available to the stored key. No transcript or generation request was sent.",
            PolishProviderCopy.ModelDiscoveryNotice(PolishProvider.Anthropic, Discovery(PolishModelDiscoveryStatus.Ready, 3)));

        Assert.Equal(
            "Save your API key to load available models.",
            PolishProviderCopy.ModelDiscoveryNotice(PolishProvider.OpenAI, Discovery(PolishModelDiscoveryStatus.MissingCredential, 0)));

        Assert.Equal(
            "Windows Credential Manager could not provide the stored key. No provider request was sent.",
            PolishProviderCopy.ModelDiscoveryNotice(PolishProvider.OpenAI, Discovery(PolishModelDiscoveryStatus.CredentialUnavailable, 0)));
    }

    /// <summary>One model takes no plural "s", and the count is written the way this PC writes numbers.</summary>
    [Theory]
    [InlineData(1, "1 compatible Gemini model available to the stored key. No transcript or generation request was sent.")]
    [InlineData(4, "4 compatible Gemini models available to the stored key. No transcript or generation request was sent.")]
    public void ACloudCountIsPluralisedAndWrittenInThisPcSFormat(int count, string expected)
    {
        Assert.Equal(expected, PolishProviderCopy.ModelDiscoveryNotice(PolishProvider.Gemini, Discovery(PolishModelDiscoveryStatus.Ready, count)));
    }

    /// <summary>The four answers that name the provider, each pointing at a different thing to fix.</summary>
    [Fact]
    public void TheProviderNamedAnswersPointAtDifferentFixes()
    {
        const PolishProvider provider = PolishProvider.Gemini;

        Assert.Equal(
            "Gemini returned no compatible transcript-polish models.",
            PolishProviderCopy.ModelDiscoveryNotice(provider, Discovery(PolishModelDiscoveryStatus.Ready, 0)));
        Assert.Equal(
            "Gemini rejected the stored key while listing models. Replace the key and try again.",
            PolishProviderCopy.ModelDiscoveryNotice(provider, Discovery(PolishModelDiscoveryStatus.KeyRejected, 0)));
        Assert.Equal(
            "Gemini model discovery is temporarily unavailable. Check your connection and try again.",
            PolishProviderCopy.ModelDiscoveryNotice(provider, Discovery(PolishModelDiscoveryStatus.ProviderUnavailable, 0)));
        Assert.Equal(
            "Gemini returned an unrecognized model catalog. Try refreshing again.",
            PolishProviderCopy.ModelDiscoveryNotice(provider, Discovery(PolishModelDiscoveryStatus.InvalidResponse, 0)));
    }

    /// <summary>A discovery nobody wrote a sentence for is refused loudly rather than answered wrongly.</summary>
    /// <remarks>
    /// A new outcome reaching the page without a sentence here is a gap somebody needs to see. The
    /// alternative is a wrong sentence, which is worse than none because it sends the person somewhere.
    /// </remarks>
    [Fact]
    public void AnUnwrittenDiscoveryOutcomeThrowsRatherThanBorrowingASentence()
    {
        var unwritten = (PolishModelDiscoveryStatus)int.MaxValue;

        Assert.Throws<ArgumentOutOfRangeException>(
            () => PolishProviderCopy.ModelDiscoveryNotice(PolishProvider.OpenAI, Discovery(unwritten, 0)));
    }

    /// <summary>What the key box says for a provider that needs no key at all.</summary>
    /// <remarks>
    /// The two local providers are named as running on this PC rather than merely "not a cloud
    /// provider", because the question behind the sentence is whether their models leave the machine.
    /// Ollama keeps both halves of the honest answer: local models stay, hosted ones run on Ollama's
    /// servers.
    /// </remarks>
    [Theory]
    [InlineData(PolishProvider.Ollama, "Ollama runs on this PC and does not use a direct cloud API key here. Local models stay on this PC; hosted models run on Ollama's servers.")]
    [InlineData(PolishProvider.EgOne, "EG-1 runs on this PC and does not use a cloud API key.")]
    [InlineData(PolishProvider.None, "AI polish is off; no provider key is used.")]
    public void AProviderThatNeedsNoKeyIsSaidToRunOnThisPC(PolishProvider provider, string expected)
    {
        Assert.Equal(expected, PolishProviderCopy.DirectProviderKeyStatus(provider));
    }

    /// <summary>A stored key is named with the article the sentence is spoken with.</summary>
    [Theory]
    [InlineData(PolishProvider.OpenAI, "An OpenAI key is stored in Windows Credential Manager.")]
    [InlineData(PolishProvider.Anthropic, "An Anthropic key is stored in Windows Credential Manager.")]
    [InlineData(PolishProvider.Gemini, "A Gemini key is stored in Windows Credential Manager.")]
    public void AStoredKeyIsNamedWithTheArticleItIsSpokenWith(PolishProvider provider, string expected)
    {
        Assert.Equal(expected, PolishProviderCopy.CloudKeyStatus(provider, ApiKeyReadStatus.Found));
    }

    /// <summary>
    /// A missing key says what it means for dictation, not merely what is true of storage; an
    /// unreadable store reveals nothing.
    /// </summary>
    /// <remarks>
    /// "NO KEY IS STORED" IS A FACT ABOUT STORAGE. The thing a person needs to know is that every
    /// dictation comes out unpolished until they add one, and nothing tells them again at the moment
    /// it happens - so the sentence carries the consequence, and macOS carries the same warning for
    /// the same reason.
    /// </remarks>
    [Fact]
    public void AMissingKeySaysWhatItMeansForDictationAndAnUnreadableStoreRevealsNothing()
    {
        Assert.Equal(
            "No Gemini key is stored on this PC. Dictation still works, and cleanup falls back to your "
                + "raw, unedited text every time until you add one.",
            PolishProviderCopy.CloudKeyStatus(PolishProvider.Gemini, ApiKeyReadStatus.Missing));

        Assert.Equal(
            "Windows Credential Manager status is unavailable. No key value was revealed.",
            PolishProviderCopy.CloudKeyStatus(PolishProvider.OpenAI, ApiKeyReadStatus.Unavailable));
    }

    private static PolishModelDiscovery Discovery(PolishModelDiscoveryStatus status, int count) =>
        new(status, Enumerable.Range(0, count).Select(index => $"model-{index}").ToArray());

    private static string Count(int count) => count.ToString(System.Globalization.CultureInfo.CurrentCulture);



    /// <summary>The two steps the page takes, as one: list, then choose against the field as it stands.</summary>
    private static async Task<PolishModelChoices?> RefreshAsync(
        ProviderSettingsPresenter presenter,
        PolishProvider provider,
        string? ollamaEndpoint,
        string currentModelId,
        bool chooseDefault)
    {
        var listing = await presenter.ListModelsAsync(provider, ollamaEndpoint);
        return listing is null || !presenter.IsCurrent(listing.Ticket)
            ? null
            : presenter.Choose(listing, currentModelId, chooseDefault);
    }

    private static (ProviderSettingsPresenter Presenter, FakeKeys Keys, FakeModels Models) Build()
    {
        var keys = new FakeKeys();
        var models = new FakeModels();
        return (new ProviderSettingsPresenter(keys, models), keys, models);
    }

    private sealed class FakeKeys : IApiKeyStore
    {
        public Dictionary<PolishProvider, string> Stored { get; } = [];

        public Exception? FailWith { get; set; }

        public int StoreCalls { get; private set; }

        public ApiKeyReadResult Read(PolishProvider provider) =>
            Stored.TryGetValue(provider, out var value) ? ApiKeyReadResult.Found(value) : ApiKeyReadResult.Missing;

        public void Store(PolishProvider provider, string value)
        {
            StoreCalls++;
            if (FailWith is { } failure)
            {
                throw failure;
            }

            Stored[provider] = value;
        }

        public void Delete(PolishProvider provider)
        {
            if (FailWith is { } failure)
            {
                throw failure;
            }

            Stored.Remove(provider);
        }
    }

    private sealed class FakeModels : IPolishModelSource
    {
        public PolishModelDiscovery Answer { get; set; } = new(PolishModelDiscoveryStatus.Ready, []);

        public bool Hold { get; set; }

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Discoveries { get; private set; }

        public string? LastEndpoint { get; private set; }

        public string? RecommendedModel(PolishProvider provider) => provider switch
        {
            PolishProvider.OpenAI => "gpt-recommended",
            PolishProvider.Anthropic => "claude-recommended",
            PolishProvider.Gemini => "gemini-recommended",
            _ => null,
        };

        public bool ModelIdBelongsTo(string? modelId, PolishProvider provider) => provider switch
        {
            PolishProvider.OpenAI => modelId?.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase) == true,
            PolishProvider.Anthropic => modelId?.StartsWith("claude-", StringComparison.OrdinalIgnoreCase) == true,
            PolishProvider.Gemini => modelId?.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase) == true,
            _ => false,
        };

        public async Task<PolishModelDiscovery> DiscoverAsync(PolishProvider provider, string? ollamaEndpoint, CancellationToken cancellationToken)
        {
            Discoveries++;
            LastEndpoint = ollamaEndpoint;
            Entered.TrySetResult();
            if (Hold)
            {
                await Release.Task;
            }

            return Answer;
        }
    }
}
