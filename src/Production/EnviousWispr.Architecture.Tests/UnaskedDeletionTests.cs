using EnviousWispr.Core.History;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Nothing a person wrote or said is deleted by one unasked step. Ref: #651.</summary>
public sealed class UnaskedDeletionTests
{
    [Theory]
    [InlineData(0, 30, false, 0)]
    [InlineData(90, 7, false, 90)]
    [InlineData(90, 7, true, 7)]
    [InlineData(7, 90, false, 90)]
    public void AnImportShortensTheKeepTimeOnlyWhenAccepted(int here, int inFile, bool accepted, int after)
    {
        var profile = Keeping(inFile).ToPortableProfile();

        Assert.Equal(after, Keeping(here).Apply(profile, accepted).Preferences.History.RetentionDays);

        static AppSettings Keeping(int days) => AppSettings.Default with
        {
            Preferences = UserPreferences.Default with { History = new HistoryPreferences(true, days) },
        };
    }

    [Fact]
    public void AProfileCarriesNoInputChannelAndAnImportKeepsThisPcs()
    {
        var here = OnChannelOf("mine");
        var elsewhere = OnChannelOf("theirs");

        Assert.Null(elsewhere.ToPortableProfile().Preferences.InputChannelByDeviceId);
        var older = elsewhere.ToPortableProfile() with { Preferences = elsewhere.Preferences };
        Assert.Equal(["mine"], here.Apply(older).Preferences.InputChannelByDeviceId!.Keys);

        static AppSettings OnChannelOf(string device) => AppSettings.Default with
        {
            Preferences = UserPreferences.Default with
            {
                InputChannelByDeviceId = new Dictionary<string, int> { [device] = 1 },
            },
        };
    }

    [Fact]
    public async Task TheCopyMadeBeforeAnImportBringsTheWordsBackAndOnlyTheNewestStay()
    {
        var directory = Directory.CreateTempSubdirectory("ew651-").FullName;
        try
        {
            var service = new JsonPortableProfileService();
            var mine = (AppSettings.Default with
            {
                UserData = new ReusableUserData([new CustomWordEntry("jose", "José")], []),
            }).ToPortableProfile();

            string? copy = null;
            for (var second = 0; second < ProfileImportBackups.Kept + 2; second++)
            {
                copy = await ProfileImportBackups.WriteAsync(service, mine, directory, DateTimeOffset.UnixEpoch.AddSeconds(second));
            }

            Assert.Equal(ProfileImportBackups.Kept, Directory.GetFiles(ProfileImportBackups.DirectoryIn(directory)).Length);
            var back = await service.ImportAsync(copy!);
            Assert.Equal("José", Assert.Single(back.Profile!.UserData.CustomWords).Replacement);

            // The import copies the very settings it is handed to replace, whatever the window last saw.
            var replaced = AppSettings.Default with { UserData = new ReusableUserData([new CustomWordEntry("late", "Late")], []) };
            var (next, kept) = await Task.Run(() => Import(directory)(replaced));
            Assert.Empty(next.UserData.CustomWords);
            var held = await service.ImportAsync(kept!);
            Assert.Equal("Late", Assert.Single(held.Profile!.UserData.CustomWords).Replacement);

            // A copy that cannot be written hands the same settings back, which the writer does not save.
            var blocked = Directory.CreateDirectory(Path.Combine(directory, "blocked")).FullName;
            await File.WriteAllTextAsync(ProfileImportBackups.DirectoryIn(blocked), string.Empty);
            var (same, none) = await Task.Run(() => Import(blocked)(replaced));
            Assert.Same(replaced, same);
            Assert.Null(none);

            Func<AppSettings, (AppSettings Settings, string? Value)> Import(string data) => ProfileImportBackups.ReplaceKeepingACopy(
                service, AppSettings.Default.ToPortableProfile(), false, null, data, DateTimeOffset.UnixEpoch.AddDays(1));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void TheKeepTimeQuestionSaysWhatGoesAndNeverSaysNoneWhenItCannotTell()
    {
        var (title, unknown) = HistoryRetentionChoices.ShorterKeepTimeQuestion(365, removal: null);

        Assert.Equal("Keep for 1 year?", title);
        Assert.Contains("can't be counted", unknown, StringComparison.Ordinal);
        Assert.Equal(
            "3 History entries are older and will be deleted, with 1 saved recording. This can't be undone.",
            HistoryRetentionChoices.ShorterKeepTimeQuestion(7, new HistoryRemoval(3, 1)).Body);
    }

    [Fact]
    public async Task ANewSnippetNeverReplacesTheOneWithTheSameWords()
    {
        var store = new MemoryStore();
        var settings = AppSettings.Default with
        {
            UserData = new ReusableUserData([], [new SnippetEntry("my email", "old@example.com")]),
        };
        var presenter = new VocabularyPresenter(new SettingsPresenter(store, settings));

        var result = await presenter.AddSnippetAsync(new SnippetEntry("MY EMAIL", "new@example.com"));

        Assert.Equal(SnippetRefusal.DuplicateTrigger, result.Value.Refusal);
    }

    [Fact]
    public async Task OurOwnSnippetExportIsAcceptedAgain()
    {
        var store = new MemoryStore();
        var presenter = new VocabularyPresenter(new SettingsPresenter(store, AppSettings.Default));
        await presenter.AddSnippetAsync(new SnippetEntry("my ad\u00ADdress", "12 High Street"));
        var saved = store.Saved!.UserData.Snippets;
        Assert.Equal("my address", Assert.Single(saved).Name);

        // One stored before saving removed such characters is cleaned on the way out.
        IReadOnlyList<SnippetEntry> older = [.. saved, new SnippetEntry("sign\u00ADoff", "Best\u200B regards")];
        var text = SnippetsTransferDocument.Write(older, "wispr", DateTimeOffset.UnixEpoch, Guid.NewGuid);
        var batch = new SnippetImportBatch("file_json", "file", SnippetsTransferDocument.Read(text).Snippets, []);

        Assert.Equal(2, batch.Validated().Candidates.Count);
    }

    [Fact]
    public void CleaningASnippetKeepsItsLinesAndItsFlag()
    {
        const string flag = "\U0001F3F4\U000E0067\U000E0062\U000E0065\U000E006E\U000E0067\U000E007F";

        Assert.Equal($"one\ntwo {flag}", SnippetImportTextPolicy.WithoutRefused($"one\u2028tw\u00ADo {flag}"));
    }

    [Theory]
    [InlineData("smith", "Smith, John")]
    [InlineData("sum", "a=b")]
    [InlineData("#tag", "Tag")]
    [InlineData("quote", "\"ok\", she said")]
    public void AWordThatIsExportedIsTakenBack(string spoken, string written)
    {
        var plan = CustomWordImport.Read(CustomWordImport.Write([new CustomWordEntry(spoken, written)]), []);

        var back = Assert.Single(plan.Additions);
        Assert.Equal((spoken, written), (back.SpokenForm, back.Replacement));
    }

    [Fact]
    public void AnExportedLongWordIsTakenBack() =>
        Assert.Single(CustomWordImport.Read(
            CustomWordImport.Write([new CustomWordEntry("long one", new string('x', 256))]), []).Additions);

    [Theory]
    [InlineData("jose;José\nsmith;Smith, John")]
    [InlineData("sep=;\njose;José\nsmith;Smith, John")]
    [InlineData("sep=,\njose,José\nsmith,\"Smith, John\"")]
    [InlineData("when I say;write;how closely\njose;José;default\nsmith;Smith, John;default")]
    public void AWordListSavedWithSemicolonsIsRead(string text) =>
        Assert.Equal(["José", "Smith, John"], CustomWordImport.Read(text, []).Additions.Select(word => word.Replacement));

    [Theory]
    [InlineData("trigger;expansion\naddr;1 High Street, London")]
    [InlineData("sep=;\naddr;1 High Street, London")]
    [InlineData("addr;1 High Street, London")]
    public void ASnippetFileSavedWithSemicolonsIsRead(string text) =>
        Assert.Equal(
            new SnippetImportCandidate("addr", "1 High Street, London"),
            Assert.Single(SnippetCsvParser.Parse(text, limit: 10).Candidates));

    [Fact]
    public void AnOlderWindowsWordFileIsRefusedRatherThanGuessed() =>
        // "jose,Jos" then e-acute as one byte, the way a spreadsheet writes its plain CSV.
        Assert.Null(SnippetFileImport.Decode([.. "jose,Jos"u8, 0xE9]));

    [Fact]
    public void TheWindowAsksAndKeepsACopyBeforeAnythingIsReplaced()
    {
        var import = Source("MainWindow.YourData.cs");
        var handler = import[import.IndexOf("private async Task ImportProfileAsync", StringComparison.Ordinal)..];
        var asked = handler.IndexOf("ConfirmAsync(", StringComparison.Ordinal);
        var askedAgain = handler.IndexOf("ConfirmShorterKeepTimeAsync(", StringComparison.Ordinal);
        var replaced = handler.IndexOf("ProfileImportBackups.ReplaceKeepingACopy(", StringComparison.Ordinal);

        Assert.True(asked >= 0 && asked < askedAgain && askedAgain < replaced, "an import must ask everything before the step that copies and replaces");
        Assert.Contains("RetentionDaysComboBox.SelectionChanged += (_, _) => _ = ChangeHistoryKeepTimeAsync();", Source("MainWindow.Settings.cs"), StringComparison.Ordinal);
        Assert.Contains("SnippetFileImport.Decode(bytes)", Source("MainWindow.Dictionary.cs"), StringComparison.Ordinal);
    }

    private static string Source(string file)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        return File.ReadAllText(Path.Combine(directory!.FullName, "src", "Production", "EnviousWispr.App", file));
    }

    private sealed class MemoryStore : ISettingsStore
    {
        public AppSettings? Saved { get; private set; }

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            Saved = settings;
            return Task.CompletedTask;
        }

        public Task<SettingsLoadResult> LoadAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<SettingsResetResult> ResetAsync(AppSettings replacement, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
