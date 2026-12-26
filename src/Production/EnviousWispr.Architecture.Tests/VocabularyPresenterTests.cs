using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// What a word or a snippet does to the list, without the page: a twin is replaced rather than
/// duplicated, the strictness given is the strictness stored, a removal matches rows by identity
/// and says how many really went, two edits landing together both survive, and a refused save
/// leaves the list as it was.
/// </summary>
public sealed class VocabularyPresenterTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AWordIsAddedUnderItsStrictnessAndTheListStaysSorted()
    {
        var (presenter, store) = Build(words: [new CustomWordEntry("zed", "Z")]);

        var result = await presenter.AddWordAsync(new CustomWordEntry("alpha", "A", MatchStrictness.Strict)).WaitAsync(Patience);

        Assert.True(result.Saved);
        var words = store.Saved!.UserData.CustomWords;
        Assert.Equal(["alpha", "zed"], words.Select(word => word.SpokenForm));
        Assert.Equal(MatchStrictness.Strict, words[0].Strictness);
    }

    [Fact]
    public async Task AWordSpokenTheSameWayReplacesItsTwinWhateverTheCase()
    {
        var (presenter, store) = Build(words: [new CustomWordEntry("Envy", "Old"), new CustomWordEntry("other", "O")]);

        await presenter.AddWordAsync(new CustomWordEntry("envy", "EnviousWispr")).WaitAsync(Patience);

        var words = store.Saved!.UserData.CustomWords;
        Assert.Equal(2, words.Count);
        var envy = Assert.Single(words, word => string.Equals(word.SpokenForm, "envy", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("EnviousWispr", envy.Replacement);
    }

    [Fact]
    public async Task ARemovalMatchesRowsByIdentityAndSaysHowManyReallyWent()
    {
        // The selection carries the row objects the page showed. A value-equal twin that is a
        // different row stays, and a selected row that another change replaced meanwhile is left
        // alone - the count says what was really removed.
        var selected = new CustomWordEntry("one", "1");
        var twin = new CustomWordEntry("one", "1");
        var replaced = new CustomWordEntry("two", "2");
        var replacement = new CustomWordEntry("two", "2");
        var (presenter, store) = Build(words: [selected, twin, replacement]);

        var result = await presenter.RemoveWordsAsync([selected, replaced]).WaitAsync(Patience);

        Assert.True(result.Saved);
        Assert.Equal(1, result.Value);
        var survivors = store.Saved!.UserData.CustomWords;
        Assert.Equal(2, survivors.Count);
        // THE VERY ROWS, NOT VALUE-EQUAL ONES: the twin and the replacement survive as themselves.
        Assert.Same(twin, survivors[0]);
        Assert.Same(replacement, survivors[1]);
    }

    [Fact]
    public async Task ANewSnippetKeepsTheListSortedAndARemovalMatchesByValue()
    {
        var (presenter, store) = Build(snippets: [new SnippetEntry("Sig", "old"), new SnippetEntry("Address", "x")]);

        await presenter.AddSnippetAsync(new SnippetEntry("Name", "new")).WaitAsync(Patience);
        Assert.Equal(["Address", "Name", "Sig"], store.Saved!.UserData.Snippets.Select(snippet => snippet.Name));

        await presenter.RemoveSnippetAsync(new SnippetEntry("Address", "x")).WaitAsync(Patience);
        Assert.Equal(["Name", "Sig"], store.Saved!.UserData.Snippets.Select(snippet => snippet.Name));
    }

    /// <summary>
    /// A TRIGGER ANOTHER SNIPPET ALREADY ANSWERS TO IS REFUSED, named, and nothing is stored: "My Email."
    /// is the same spoken words as "my email", so saving both would make which one fires a tie nobody
    /// chose. A new snippet under the same name is refused too: it must not replace the old one unasked.
    /// </summary>
    [Fact]
    public async Task ADuplicateTriggerIsRefusedAndNamedEvenUnderTheSameName()
    {
        var existing = new SnippetEntry("my email", "sam@example.com");
        var (presenter, store) = Build(snippets: [existing]);

        var duplicate = await presenter.AddSnippetAsync(new SnippetEntry("My Email.", "other@example.com")).WaitAsync(Patience);

        Assert.True(duplicate.Saved);
        Assert.Equal(new SnippetSaveOutcome(SnippetRefusal.DuplicateTrigger, existing), duplicate.Value);
        Assert.True(store.Saved is null || store.Saved.UserData.Snippets.SequenceEqual([existing]), "a refused snippet changed the list");

        var sameName = await presenter.AddSnippetAsync(new SnippetEntry("MY EMAIL", "new@example.com")).WaitAsync(Patience);

        Assert.Equal(new SnippetSaveOutcome(SnippetRefusal.DuplicateTrigger, existing), sameName.Value);
        Assert.True(store.Saved is null || store.Saved.UserData.Snippets.SequenceEqual([existing]), "a refused snippet changed the list");
    }

    [Fact]
    public void FilterWordsWithAllCategoryReturnsAllWords()
    {
        var custom = new CustomWordEntry("my custom term", "MyCustomTerm");
        var pack = new CustomWordEntry("ekipt", "accept");
        var words = new[] { custom, pack };

        var result = VocabularyPresenter.FilterWords(words, "all");

        Assert.Equal(2, result.Count);
        Assert.Contains(custom, result);
        Assert.Contains(pack, result);
    }

    [Fact]
    public void FilterWordsWithCustomCategoryReturnsOnlyNonPackWords()
    {
        var custom = new CustomWordEntry("saurabh", "Saurabh");
        var pack = new CustomWordEntry("ekipt", "accept");
        var words = new[] { custom, pack };

        var result = VocabularyPresenter.FilterWords(words, "custom");

        var single = Assert.Single(result);
        Assert.Same(custom, single);
    }

    [Fact]
    public void FilterWordsWithPacksCategoryReturnsOnlyPackWords()
    {
        var custom = new CustomWordEntry("saurabh", "Saurabh");
        var pack1 = new CustomWordEntry("ekipt", "accept");
        var pack2 = new CustomWordEntry("esync", "async");
        var words = new[] { custom, pack1, pack2 };

        var result = VocabularyPresenter.FilterWords(words, "packs");

        Assert.Equal(2, result.Count);
        Assert.Contains(pack1, result);
        Assert.Contains(pack2, result);
        Assert.DoesNotContain(custom, result);
    }

    [Fact]
    public void FilterWordsWithQueryRefinesFilteredResults()
    {
        var custom1 = new CustomWordEntry("alpha key", "Alpha");
        var custom2 = new CustomWordEntry(["beta token", "second beta alias"], "Beta");
        var pack = new CustomWordEntry("ekipt", "accept");
        var words = new[] { custom1, custom2, pack };

        var result = VocabularyPresenter.FilterWords(words, "custom", query: "second beta");

        var single = Assert.Single(result);
        Assert.Same(custom2, single);
    }

    [Fact]
    public void FilterWordsByWordCategoryFiltersCleanlyAcrossAllFiveCategories()
    {
        var general = new CustomWordEntry(["foo"], "Foo", category: WordCategory.General);
        var person = new CustomWordEntry(["john doh"], "John Doe", category: WordCategory.Person);
        var brand = new CustomWordEntry(["anthro pick"], "Anthropic", category: WordCategory.Brand);
        var acronym = new CustomWordEntry(["fur pa"], "FERPA", category: WordCategory.Acronym);
        var domain = new CustomWordEntry(["cube"], "Kubernetes", category: WordCategory.Domain);
        var words = new[] { general, person, brand, acronym, domain };

        Assert.Equal([person], VocabularyPresenter.FilterWords(words, "person"));
        Assert.Equal([brand], VocabularyPresenter.FilterWords(words, WordCategory.Brand));
        Assert.Equal([acronym], VocabularyPresenter.FilterWords(words, "acronym"));
        Assert.Equal([domain], VocabularyPresenter.FilterWords(words, WordCategory.Domain));
        Assert.Equal(5, VocabularyPresenter.FilterWords(words, (WordCategory?)null).Count);
    }

    [Fact]
    public async Task AddAndUpdateMultiAliasWordPreservesIdAliasesAndCategoryAndDetectsClashes()
    {
        var (presenter, store) = Build();

        var add = await presenter.AddMultiAliasWordAsync(
            ["kube", "q burnett", "k8s"],
            "Kubernetes",
            MatchStrictness.Loose,
            WordCategory.Domain).WaitAsync(Patience);

        Assert.True(add.Saved);
        Assert.Null(add.Value.Refusal);
        var created = Assert.Single(store.Saved!.UserData.CustomWords);
        Assert.Equal(["kube", "q burnett", "k8s"], created.Aliases);
        Assert.Equal(WordCategory.Domain, created.Category);
        Assert.Equal(MatchStrictness.Loose, created.Strictness);
        Assert.False(string.IsNullOrWhiteSpace(created.Id));

        var duplicateAlias = await presenter.AddMultiAliasWordAsync(
            ["k8s"],
            "AnotherTarget",
            MatchStrictness.Default,
            WordCategory.General).WaitAsync(Patience);
        Assert.Equal(WordEditRefusal.DuplicateSpokenForm, duplicateAlias.Value.Refusal);

        var updated = await presenter.UpdateMultiAliasWordAsync(
            created,
            ["kube", "coobernetes"],
            "Kubernetes",
            MatchStrictness.Strict,
            WordCategory.Brand).WaitAsync(Patience);

        Assert.True(updated.Saved);
        Assert.Null(updated.Value.Refusal);
        var stored = Assert.Single(store.Saved!.UserData.CustomWords);
        Assert.Equal(created.Id, stored.Id);
        Assert.Equal(["kube", "coobernetes"], stored.Aliases);
        Assert.Equal(MatchStrictness.Strict, stored.Strictness);
        Assert.Equal(WordCategory.Brand, stored.Category);
    }

    [Fact]
    public async Task SetVocabularyPackEnabledTogglesLayerWithoutMutatingCustomWords()
    {
        var custom = new CustomWordEntry("saurabh", "Saurabh");
        var (presenter, store) = Build(words: [custom]);

        var enable = await presenter.SetVocabularyPackEnabledAsync("tech", true).WaitAsync(Patience);
        Assert.True(enable.Saved);
        Assert.Equal(["tech"], store.Saved!.UserData.EnabledVocabularyPackIds);
        Assert.Equal([custom], store.Saved.UserData.CustomWords);

        var enableMedical = await presenter.SetVocabularyPackEnabledAsync("medical", true).WaitAsync(Patience);
        Assert.True(enableMedical.Saved);
        Assert.Equal(["tech", "medical"], store.Saved!.UserData.EnabledVocabularyPackIds);
        Assert.Equal([custom], store.Saved.UserData.CustomWords);

        var disableTech = await presenter.SetVocabularyPackEnabledAsync("tech", false).WaitAsync(Patience);
        Assert.True(disableTech.Saved);
        Assert.Equal(["medical"], store.Saved!.UserData.EnabledVocabularyPackIds);
        Assert.Equal([custom], store.Saved.UserData.CustomWords);
    }

    [Fact]
    public void IsPackWordDistinguishesPackFromCustomEntries()
    {
        Assert.True(VocabularyPresenter.IsPackWord(new CustomWordEntry("ekipt", "accept")));
        Assert.True(VocabularyPresenter.IsPackWord(new CustomWordEntry("archord", "accord")));
        Assert.False(VocabularyPresenter.IsPackWord(new CustomWordEntry("random phrase", "RandomPhrase")));
    }

    [Theory]
    [InlineData("...", "some text", SnippetRefusal.TriggerEmpty)]
    [InlineData("   ", "some text", SnippetRefusal.TriggerEmpty)]
    [InlineData("my email", "   \n ", SnippetRefusal.ExpansionEmpty)]
    public async Task ASnippetNobodyCanSayOrThatPastesNothingIsRefused(string trigger, string body, SnippetRefusal expected)
    {
        var (presenter, store) = Build();

        var result = await presenter.AddSnippetAsync(new SnippetEntry(trigger, body)).WaitAsync(Patience);

        Assert.Equal(expected, result.Value.Refusal);
        Assert.Empty((store.Saved?.UserData ?? ReusableUserData.Empty).Snippets);
    }

    [Fact]
    public void FilterWordsSupportsAutoLearnedCategory()
    {
        var manual = new CustomWordEntry(["kuber netes"], "Kubernetes", category: WordCategory.Domain);
        var learned = new CustomWordEntry(
            ["anthropicc"],
            "Anthropic",
            category: WordCategory.Brand,
            learnedAliases: ["anthropicc"],
            learnedAt: DateTimeOffset.UtcNow);

        var filtered = VocabularyPresenter.FilterWords([manual, learned], "auto-learned");

        var only = Assert.Single(filtered);
        Assert.Equal("Anthropic", only.Replacement);
    }

    [Fact]
    public async Task RestoreStarterSnippetsAddsMissingExamplesWithoutClobberingCustomOnes()
    {
        var custom = new SnippetEntry("my custom", "Custom expansion");
        var (presenter, store) = Build(snippets: [custom]);

        var result = await presenter.RestoreStarterSnippetsAsync().WaitAsync(Patience);

        Assert.True(result.Saved);
        Assert.Equal(SnippetStarters.All.Count, result.Value);
        Assert.True(store.Saved!.UserData.HasSeededStarterSnippets);
        Assert.Contains(custom, store.Saved.UserData.Snippets);
        Assert.Equal(SnippetStarters.All.Count + 1, store.Saved.UserData.Snippets.Count);
    }

    /// <summary>
    /// The keyword is stored in its comparison form, a cleared box stores the default, two words are
    /// refused before anything is written, and a later word or snippet change keeps the keyword.
    /// </summary>
    [Fact]
    public async Task TheKeywordIsCleanedStoredAndKeptByEveryLaterChange()
    {
        var (presenter, store) = Build(snippets: [new SnippetEntry("my email", "sam@example.com")]);

        var set = await presenter.SetSnippetKeywordAsync("  Insert. ").WaitAsync(Patience);
        Assert.Equal(new SnippetKeywordOutcome(null, "insert"), set.Value);
        Assert.Equal("insert", store.Saved!.UserData.SnippetKeyword);

        await presenter.AddWordAsync(new CustomWordEntry("envy", "EnviousWispr")).WaitAsync(Patience);
        await presenter.AddSnippetAsync(new SnippetEntry("my cell", "555-0100")).WaitAsync(Patience);
        await presenter.RemoveSnippetAsync(new SnippetEntry("my cell", "555-0100")).WaitAsync(Patience);
        Assert.Equal("insert", store.Saved!.UserData.SnippetKeyword);

        var saves = store.Saves;
        var twoWords = await presenter.SetSnippetKeywordAsync("hey wispr").WaitAsync(Patience);
        Assert.Equal(new SnippetKeywordOutcome(SnippetRefusal.KeywordNotOneWord, null), twoWords.Value);
        Assert.Equal(saves, store.Saves);
        Assert.Equal("insert", store.Saved!.UserData.SnippetKeyword);

        var cleared = await presenter.SetSnippetKeywordAsync("   ").WaitAsync(Patience);
        Assert.Equal(new SnippetKeywordOutcome(null, "backslash"), cleared.Value);
        Assert.Equal("backslash", store.Saved!.UserData.SnippetKeyword);
    }

    [Fact]
    public async Task TwoEditsLandingTogetherBothSurvive()
    {
        var (presenter, store) = Build();
        store.Hold = true;
        var word = presenter.AddWordAsync(new CustomWordEntry("one", "1"));
        await store.SaveStarted.Task.WaitAsync(Patience);
        var snippet = presenter.AddSnippetAsync(new SnippetEntry("s", "body"));

        store.Release.SetResult();
        Assert.True((await word.WaitAsync(Patience)).Saved);
        Assert.True((await snippet.WaitAsync(Patience)).Saved);

        Assert.Single(store.Saved!.UserData.CustomWords);
        Assert.Single(store.Saved.UserData.Snippets);
    }

    [Fact]
    public async Task ARefusedSaveLeavesTheListAsItWasAndNamesTheCause()
    {
        var (presenter, store) = Build(words: [new CustomWordEntry("keep", "K")]);
        store.FailNext = new ArgumentException("too many words");

        var result = await presenter.AddWordAsync(new CustomWordEntry("more", "M")).WaitAsync(Patience);

        Assert.False(result.Saved);
        Assert.Equal(SettingsSaveRefusal.InvalidValues, result.Refusal);
        Assert.Null(store.Saved);

        // The next change still derives from the list that was really kept.
        await presenter.AddSnippetAsync(new SnippetEntry("s", "b")).WaitAsync(Patience);
        Assert.Equal(["keep"], store.Saved!.UserData.CustomWords.Select(word => word.SpokenForm));
    }

    private static (VocabularyPresenter Presenter, RecordingStore Store) Build(
        IReadOnlyList<CustomWordEntry>? words = null,
        IReadOnlyList<SnippetEntry>? snippets = null)
    {
        var store = new RecordingStore();
        var settings = AppSettings.Default with { UserData = new ReusableUserData(words ?? [], snippets ?? []) };
        return (new VocabularyPresenter(new SettingsPresenter(store, settings)), store);
    }

    private sealed class RecordingStore : ISettingsStore
    {
        public AppSettings? Saved { get; private set; }

        /// <summary>How many writes landed, so a refusal can be shown to have written nothing.</summary>
        public int Saves { get; private set; }

        public Exception? FailNext { get; set; }

        public bool Hold { get; set; }

        public TaskCompletionSource SaveStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            SaveStarted.TrySetResult();
            if (Hold)
            {
                await Release.Task;
            }

            if (FailNext is { } failure)
            {
                FailNext = null;
                throw failure;
            }

            Saved = settings;
            Saves++;
        }

        public Task<SettingsLoadResult> LoadAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<SettingsResetResult> ResetAsync(AppSettings replacement, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
