using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Speakers;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation;
using EnviousWispr.Services.History;
using EnviousWispr.Services.Reliability;
using EnviousWispr.Services.UserData;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Names a person gives the voices of a transcript. Every name here is made up. Ref: #836.</summary>
public sealed class SpeakerNameTests
{
    private const string Name = "Quillhaven";

    private static readonly SpeakerTurn[] Turns =
    [
        new(1, 0, 11, 0, 2_000, "Hello there."),
        new(2, 13, 24, 2_000, 4_000, "Hi to you."),
        new(1, 26, 37, 4_000, 6_000, "See you then."),
        new(SpeakerTurn.Both, 39, 43, 6_000, 7_000, "Bye."),
    ];

    private const string Heard = "hello there\n\nhi to you..\n\nsee you then\n\nbye.";

    private static SpeakerLabels Labels() =>
        new(TranscriptTimingSidecar.ComputeTextSha256(Heard), Turns, new Dictionary<int, string>());

    [Fact]
    public void ANewNameChangesEveryTurnOfThatVoiceAndWhatLeavesThePage()
    {
        var named = Labels().WithName(1, $"  {Name} ");

        Assert.Equal([Name, "Speaker 2", Name, "Both"], SpeakerTranscriptPresentation.Rows(named, Heard).Select(row => row.Name));
        Assert.Contains($"{Name} (0:04)\nSee you then.", SpeakerTranscriptPresentation.Document(named, Heard), StringComparison.Ordinal);
        Assert.Equal(
            [Name, "Speaker 2", Name, "Both"],
            SpeakerSubtitles.Segments(named, cleaned: true).Select(segment => segment.SpeakerName));
        Assert.Equal([Name, string.Empty], SpeakerTranscriptPresentation.People(named).Select(person => person.Typed));
        Assert.Equal("Speaker 1", named.WithName(1, "  ").NameOf(1));
    }

    [Fact]
    public void OnlyAHeardVoiceTakesANameAndItIsKeptAsOneShortLine()
    {
        var labels = Labels();

        Assert.Same(labels, labels.WithName(SpeakerTurn.Both, Name));
        Assert.Same(labels, labels.WithName(7, Name));
        Assert.Equal("a b", SpeakerLabels.CleanName("a\r\nb").Replace("  ", " ", StringComparison.Ordinal));
        Assert.Equal(SpeakerLabels.MaxNameLength, SpeakerLabels.CleanName(new string('n', 200)).Length);
        // A two-unit character that would be cut in half goes whole.
        var long59 = new string('n', SpeakerLabels.MaxNameLength - 1);
        Assert.Equal(long59, SpeakerLabels.CleanName(long59 + "\U0001F600"));
    }

    [Theory]
    [InlineData(Name)]
    [InlineData("Ōe")]
    public async Task ASavedNameIsReadBackFoundBySearchAndTakenAwayAgain(string name)
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "history.db");
            Guid id;
            using (var store = new SqliteHistoryStore(path))
            {
                var entry = await SaveAsync(store);
                id = entry.Id;
                using var recovery = new WindowsRecoveryTextStore(Path.Combine(directory, "recovery.dat"));
                var presenter = new HistoryPresenter(store, recovery, () => new(true, 30));

                Assert.Equal(HistoryMutationResult.Applied, await presenter.RenameSpeakerAsync(id, Labels(), 1, name));
            }

            using var reread = new SqliteHistoryStore(path);
            var saved = (await reread.GetAsync(id))!;
            Assert.Equal(name, saved.Speakers!.NameOf(1));
            // In the whole store and in the rows already on the page.
            Assert.Equal([id], await reread.QueryMatchingIdsAsync(new HistoryPageQuery(30, DateTimeOffset.UtcNow, 10, name)));
            Assert.Single(HistoryPresenter.Filter([saved], name));

            using var again = new WindowsRecoveryTextStore(Path.Combine(directory, "recovery.dat"));
            await new HistoryPresenter(reread, again, () => new(true, 30)).RenameSpeakerAsync(id, Labels(), 1, null);
            Assert.Empty(await reread.QueryMatchingIdsAsync(new HistoryPageQuery(30, DateTimeOffset.UtcNow, 10, name)));
        });
    }

    [Fact]
    public async Task ARemovedRecordingCannotBeNamed()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new SqliteHistoryStore(Path.Combine(directory, "history.db"));
            var entry = await SaveAsync(store);
            Assert.True((await store.DeleteAsync(entry.Id)).Succeeded);
            using var recovery = new WindowsRecoveryTextStore(Path.Combine(directory, "recovery.dat"));

            Assert.Equal(
                HistoryMutationResult.Failed,
                await new HistoryPresenter(store, recovery, () => new(true, 30)).RenameSpeakerAsync(entry.Id, Labels(), 1, Name));
        });
    }

    // TRANSCRIBED AGAIN, the entry keeps its id and may number the voices differently: the name on the old
    // page belongs to nobody there.
    [Fact]
    public async Task ARecordingCutIntoVoicesAnewTakesNoNameFromTheOldPage()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new SqliteHistoryStore(Path.Combine(directory, "history.db"));
            var entry = await SaveAsync(store);
            var anew = Labels() with { Turns = [.. Turns.Select(turn => turn with { Voice = turn.Voice == 1 ? 2 : 1 })] };
            Assert.True((await store.ReplaceAsync(entry, entry with { Speakers = anew })).Succeeded);
            using var recovery = new WindowsRecoveryTextStore(Path.Combine(directory, "recovery.dat"));

            Assert.Equal(
                HistoryMutationResult.Failed,
                await new HistoryPresenter(store, recovery, () => new(true, 30)).RenameSpeakerAsync(entry.Id, Labels(), 1, Name));
            Assert.Empty((await store.GetAsync(entry.Id))!.Speakers!.Names);
        });
    }

    [Fact]
    public async Task ADeletedTranscriptLeavesNoNameInTheFile()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "history.db");
            using var store = new SqliteHistoryStore(path);
            var entry = await SaveAsync(store);
            using var recovery = new WindowsRecoveryTextStore(Path.Combine(directory, "recovery.dat"));
            await new HistoryPresenter(store, recovery, () => new(true, 30)).RenameSpeakerAsync(entry.Id, Labels(), 1, Name);
            Assert.True(Holds(path, Name));

            Assert.True((await store.ClearAsync()).Succeeded);

            Assert.False(Holds(path, Name));
            Assert.False(Holds(path, "illhav"));
        });
    }

    [Fact]
    public async Task ExportAllDataListsWhoSaidWhatUnderTheNamesGivenAndNothingForOtherEntries()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new SqliteHistoryStore(Path.Combine(directory, "history.db"));
            var entry = await SaveAsync(store);
            var alone = DictationHistoryEntry.Create(DateTimeOffset.UtcNow.AddMinutes(-1), "One voice.", "parakeet", false, false);
            Assert.True((await store.AddAsync(alone, 30, DateTimeOffset.UtcNow)).Succeeded);
            using var recovery = new WindowsRecoveryTextStore(Path.Combine(directory, "recovery.dat"));
            await new HistoryPresenter(store, recovery, () => new(true, 30)).RenameSpeakerAsync(entry.Id, Labels(), 1, Name);
            var destination = Path.Combine(directory, "my-data.zip");

            var result = await UserDataExportService.ExportAsync(
                JsonSettingsStoreTests.CreatePopulatedSettings().ToPortableProfile(),
                store, 30, recovery, destination, DateTimeOffset.UtcNow);

            Assert.True(result.Succeeded);
            using var archive = ZipFile.OpenRead(destination);
            using var json = JsonDocument.Parse(archive.GetEntry(UserDataExportService.HistoryEntryName)!.Open());
            var entries = json.RootElement.GetProperty("entries").EnumerateArray()
                .ToDictionary(exported => exported.GetProperty("id").GetGuid());
            var turns = entries[entry.Id].GetProperty("turns").EnumerateArray().ToArray();
            Assert.Equal([Name, "Speaker 2", Name, "Both"], turns.Select(turn => turn.GetProperty("speaker").GetString()));
            Assert.Equal([0, 2_000, 4_000, 6_000], turns.Select(turn => turn.GetProperty("startMs").GetInt64()));
            Assert.Equal(Turns.Select(turn => turn.Text), turns.Select(turn => turn.GetProperty("text").GetString()));
            Assert.False(entries[alone.Id].TryGetProperty("turns", out _));
        });
    }

    // A LOG LINE, A DIAGNOSTICS FILE AND A USAGE COUNT are built from these records; a field that could hold
    // words is where a name could end up in one.
    [Theory]
    [InlineData(typeof(AppLogEntry))]
    [InlineData(typeof(PrivacySafeDiagnosticRecord))]
    public void NoLogOrDiagnosticsRecordHasAFieldForWords(Type record) =>
        Assert.DoesNotContain(
            record.GetProperties(BindingFlags.Public | BindingFlags.Instance),
            property => property.PropertyType == typeof(string));

    private static async Task<DictationHistoryEntry> SaveAsync(SqliteHistoryStore store)
    {
        var text = SpeakerLabels.Join(Turns);
        var entry = DictationHistoryEntry.Create(
            DateTimeOffset.UtcNow, text, "parakeet", false, false, originalText: Heard, languageCode: "en")
            with { Speakers = Labels(), SourceFilePath = @"C:\recordings\standup.wav" };
        Assert.True((await store.AddAsync(entry, 30, DateTimeOffset.UtcNow)).Succeeded);
        Assert.NotNull((await store.GetAsync(entry.Id))!.Speakers);
        return entry;
    }

    private static bool Holds(string path, string letters)
    {
        var sought = System.Text.Encoding.UTF8.GetBytes(letters);
        return new[] { path, path + "-wal" }.Where(File.Exists).Any(file =>
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            // The search index keeps its letters in lower case.
            return bytes.AsSpan().IndexOf(sought) >= 0 ||
                bytes.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(letters.ToLowerInvariant())) >= 0;
        });
    }
}
