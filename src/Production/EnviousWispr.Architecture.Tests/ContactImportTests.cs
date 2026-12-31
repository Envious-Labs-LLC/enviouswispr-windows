using System.Text;
using EnviousWispr.Core.Settings;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Names from a contacts file: what is read, what is offered, and how an imported name corrects (#843).</summary>
public sealed class ContactImportTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    static ContactImportTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    [Fact]
    public void ACardGivesItsTwoNamePartsAndNothingElse()
    {
        const string cards =
            "BEGIN:VCARD\r\nVERSION:3.0\r\nN:Ramachandran;Priya;;;\r\nFN:Priya Ramachandran\r\nTEL:5550100\r\nEND:VCARD\r\n" +
            "BEGIN:VCARD\r\nVERSION:4.0\r\nFN:Jürgen\r\n  Großmann\r\nEND:VCARD\r\n" +
            "BEGIN:VCARD\r\nVERSION:3.0\r\nFN:Contoso Supplies\r\nORG:Contoso Supplies;\r\nEND:VCARD\r\n" +
            "BEGIN:VCARD\r\nVERSION:3.0\r\nKIND:group\r\nN:;Everyone;;;\r\nEND:VCARD\r\n" +
            "BEGIN:VCARD\r\nVERSION:3.0\r\nitem1.N:王;小明;;;\r\nEND:VCARD\r\n" +
            "BEGIN:VCARD\r\nVERSION:3.0\r\nN:الحسن;ليلى;;;\r\nEND:VCARD\r\n";

        var names = ContactFileReader.Read(Encoding.UTF8.GetBytes(cards));

        Assert.Equal(
            [
                new ContactName("Priya", "Ramachandran"),
                new ContactName("Jürgen", "Großmann"),
                new ContactName("小明", "王"),
                new ContactName("ليلى", "الحسن"),
            ],
            names);
    }

    /// <summary>Classic Outlook and old phones write vCard 2.1 in a code page, escaped byte by byte.</summary>
    [Fact]
    public void AnOldCardIsReadInItsOwnCharacterSet()
    {
        const string cards =
            "BEGIN:VCARD\r\nVERSION:2.1\r\nN;CHARSET=windows-1252;ENCODING=QUOTED-PRINTABLE:M=FCller;J=FCrgen\r\nEND:VCARD\r\n" +
            "BEGIN:VCARD\r\nVERSION:2.1\r\nN;CHARSET=windows-1250;ENCODING=QUOTED-PRINTABLE:Wojty=B3a;Ren=\r\n=E9e\r\nEND:VCARD\r\n";

        var names = ContactFileReader.Read(Encoding.ASCII.GetBytes(cards), Encoding.GetEncoding(1252));

        Assert.Equal([new ContactName("Jürgen", "Müller"), new ContactName("Renée", "Wojtyła")], names);
    }

    [Theory]
    [InlineData("First Name,Middle Name,Last Name,E-mail 1 - Value\r\nJürgen,,Müller,a@example.com\r\n", "utf-8")]
    [InlineData("\"First Name\";\"Last Name\"\r\n\"Jürgen\";\"Müller\"\r\n", "windows-1252")]
    [InlineData("Given Name,Family Name\nJürgen,Müller\n", "utf-16")]
    public void ASpreadsheetExportIsReadByItsNameHeadings(string text, string encoding)
    {
        var chosen = Encoding.GetEncoding(encoding);
        byte[] bytes = [.. chosen.GetPreamble(), .. chosen.GetBytes(text)];

        var names = ContactFileReader.Read(bytes, Encoding.GetEncoding(1252));

        Assert.Equal([new ContactName("Jürgen", "Müller")], names);
    }

    [Fact]
    public void AFileWithoutNamesGivesNoneAndAFileThatIsNotTextIsRefused()
    {
        Assert.Empty(ContactFileReader.Read("Title,Body\r\nHello,World\r\n"u8.ToArray()));
        var refused = Assert.Throws<ContactFileException>(() => ContactFileReader.Read([0x50, 0x4B, 0x03, 0x04, 0x00, 0x00]));
        Assert.Equal(ContactFileReader.UnreadableMessage, refused.Message);
    }

    [Fact]
    public void EverydayWordsAreSetAsideAndTheRestOfferedOnce()
    {
        ContactName[] contacts =
        [
            new("Priya", "Young"), new("Will", "Ramachandran (work)"), new("priya", "van der Berg"),
            new("J", "+1 555 0100"), new("Siobhan,", "Nguyen, Jr."), new("a.person@example.com", ""),
        ];

        var shaped = ContactNameFilter.Shape(contacts, "en");

        Assert.Equal(["Nguyen", "Priya", "Ramachandran", "Siobhan", "van der Berg"], shaped.Names);
        Assert.Equal(["Will", "Young"], shaped.Everyday);
    }

    /// <summary>A name the person typed may replace a listed name they said; an imported one never does.</summary>
    [Fact]
    public void AnImportedNameLeavesAKnownWordAsSaidAndATypedOneStillCorrectsIt()
    {
        var typed = new CustomWordEntry(["Stephan"], "Stephan", MatchStrictness.Default, WordCategory.Person);
        const string said = "I met Stephen yesterday.";

        Assert.Equal("I met Stephan yesterday.", Corrected(said, typed));
        Assert.Equal(said, Corrected(said, ContactWords.Entry("Stephan")));
    }

    [Fact]
    public void AnImportedNameIsNeverGluedFromTwoKnownWords()
    {
        const string said = "The town has an airport.";

        Assert.Equal("The town Hasan airport.", Corrected(said, new CustomWordEntry("Hasan", "Hasan")));
        Assert.Equal(said, Corrected(said, ContactWords.Entry("Hasan")));
        Assert.Equal("I saw Hasan there.", Corrected("I saw hasan there.", ContactWords.Entry("Hasan")));
    }

    /// <summary>Under seven letters an imported name corrects its own spelling only, as a vocabulary pack word does.</summary>
    [Theory]
    [InlineData("Priyan", "Priyam", false)]
    [InlineData("Ramachandran", "Ramachandram", true)]
    public void AShortImportedNameIsNotGuessedAt(string name, string heard, bool corrects)
    {
        var said = $"I spoke with {heard} today.";

        Assert.Equal(
            corrects ? $"I spoke with {name} today." : said,
            Corrected(said, ContactWords.Entry(name)));
    }

    /// <summary>Hundreds of names arrive at once; none may change what a word the person already had does.</summary>
    [Fact]
    public void ImportedNamesLeaveTheOtherWordsCorrectionsAsTheyWere()
    {
        CustomWordEntry[] typed =
        [
            new("Qorvix", "Qorvix"),
            new("Stephenn", "Stephenn"),
            new(["van  der Berg"], "Van Der Bergh", MatchStrictness.Default, WordCategory.Person),
            new("Ramachandram", "Ramachandram"),
        ];
        const string said = "Qorviy met Stephen and Ramachandram, then van der Berg left with oluwaseun.";
        var names = Enumerable.Range(0, 650).Select(i => $"Zimmerling{i}")
            .Concat(["Stephan", "Ramachandran", "Van der Berg", "Oluwaseun"])
            .Select(ContactWords.Entry);

        Assert.Equal(
            "Qorvix met Stephenn and Ramachandram, then Van Der Bergh left with oluwaseun.",
            CustomWordCorrector.Correct(said, typed, null, true, true, "en").Text);
        Assert.Equal(
            "Qorvix met Stephenn and Ramachandram, then Van Der Bergh left with Oluwaseun.",
            CustomWordCorrector.Correct(said, [.. typed, .. names], null, true, true, "en").Text);
        Assert.Empty(ContactWords.Unlisted(["van der Berg"], typed));
    }

    [Fact]
    public async Task ImportAddsWhatIsNewUpToTheLimitAndTheMarkSurvivesSaveAndProfileExport()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var store = new JsonSettingsStore(Path.Combine(directory, "settings.json"), Path.Combine(directory, "user-data.json"));
            var loaded = await store.LoadAsync().WaitAsync(Patience);
            var settings = new SettingsPresenter(store, loaded.Settings);
            var vocabulary = new VocabularyPresenter(settings);
            await vocabulary.AddWordAsync("cube control", "kubectl").WaitAsync(Patience);
            var names = "Kubectl GitHub".Split(' ')
                .Concat(Enumerable.Range(0, ContactWords.MaximumNamesPerImport + 1).Select(i => $"Name{i}x"))
                .ToArray();

            var added = await new VocabularyImportController(vocabulary).AddContactNamesAsync(names).WaitAsync(Patience);

            Assert.True(added.Saved);
            Assert.Equal(new ContactNamesAdded(ContactWords.MaximumNamesPerImport, WouldNotFit: false), added.Value);
            var reloaded = await new JsonSettingsStore(Path.Combine(directory, "settings.json"), Path.Combine(directory, "user-data.json"))
                .LoadAsync().WaitAsync(Patience);
            var imported = ContactWords.In(reloaded.Settings.UserData.CustomWords);
            Assert.Equal(ContactWords.MaximumNamesPerImport, imported.Count);
            Assert.All(imported, word => Assert.Equal(WordCategory.Person, word.Category));

            var profile = Path.Combine(directory, "profile.json");
            var service = new JsonPortableProfileService();
            Assert.True((await service.ExportAsync(reloaded.Settings.ToPortableProfile(), profile).WaitAsync(Patience)).Succeeded);
            var back = await service.ImportAsync(profile).WaitAsync(Patience);
            Assert.Equal(imported.Count, ContactWords.In(back.Profile!.UserData.CustomWords).Count);

            var removed = await vocabulary.RemoveWordsAndReportAsync(
                ContactWords.In(settings.Current.UserData.EffectiveCustomWords())).WaitAsync(Patience);
            Assert.Equal(ContactWords.MaximumNamesPerImport, removed.Value.Count);
            Assert.Equal("kubectl", Assert.Single(settings.Current.UserData.CustomWords).Replacement);
        });
    }

    /// <summary>Editing an imported name makes it the person's own word; saving it untouched does not.</summary>
    [Fact]
    public async Task AnEditedImportedNameBecomesThePersonsOwnWord()
    {
        var settings = new SettingsPresenter(new MemoryStore(), AppSettings.FreshInstall);
        var vocabulary = new VocabularyPresenter(settings);
        var importer = new VocabularyImportController(vocabulary);
        await importer.AddContactNamesAsync(["Siobhan", "Nguyen", "Priyanka", "Oluwaseun"]).WaitAsync(Patience);
        CustomWordEntry Word(string name) => Assert.Single(settings.Current.UserData.CustomWords, w => w.Replacement == name);

        var untouched = Word("Siobhan");
        await vocabulary.UpdateMultiAliasWordAsync(
            untouched, untouched.Aliases, untouched.Replacement, untouched.Strictness, untouched.Category).WaitAsync(Patience);
        Assert.True(ContactWords.IsContactEntryId(Word("Siobhan").Id));

        await vocabulary.UpdateMultiAliasWordAsync(
            Word("Siobhan"), ["shivawn"], "Siobhan", MatchStrictness.Default, WordCategory.Person).WaitAsync(Patience);
        await vocabulary.AddMultiAliasWordAsync(
            ["new yen"], "Nguyen", MatchStrictness.Default, WordCategory.Person, mergeDuplicateCanonical: true).WaitAsync(Patience);
        await importer.ReplaceConflictsAsync([new CustomWordEntry("Priyanka", "Priyankaa")]).WaitAsync(Patience);

        Assert.False(ContactWords.IsContactEntryId(Word("Siobhan").Id));
        Assert.False(ContactWords.IsContactEntryId(Word("Nguyen").Id));
        Assert.False(ContactWords.IsContactEntryId(Word("Priyankaa").Id));
        Assert.Equal("Oluwaseun", Assert.Single(ContactWords.In(settings.Current.UserData.CustomWords)).Replacement);
    }

    private static string Corrected(string said, CustomWordEntry word) =>
        CustomWordCorrector.Correct(said, [word], null, true, true, "en").Text;

    private sealed class MemoryStore : Core.Settings.ISettingsStore
    {
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<SettingsLoadResult> LoadAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<SettingsResetResult> ResetAsync(AppSettings replacement, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
