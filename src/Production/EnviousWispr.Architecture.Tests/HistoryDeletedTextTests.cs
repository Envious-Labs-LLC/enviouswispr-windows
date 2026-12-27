using EnviousWispr.Core.History;
using EnviousWispr.Services.History;
using Microsoft.Data.Sqlite;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Deleted means gone from the file, and a long or translated take is kept as it was. Ref: #653.</summary>
public sealed class HistoryDeletedTextTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);

    // Letters no other word, id or column here uses, so three of them in the file are this word's.
    private const string Secret = "qzxqzxqzx";
    private const string SecretTrigram = "qzx";
    private const string OtherSecret = "jqvjqvjqv";
    private const string OtherSecretTrigram = "jqv";
    private static readonly string[] Queries =
        [ "plain words", "za\u017c\u00f3\u0142\u0107", "stra\u00dfe", "CAF\u00c9", "caf", "stanbul", "budget meeting", "number 7", "st" ];

    [Theory]
    [InlineData("one")]
    [InlineData("all")]
    [InlineData("by age")]
    public async Task AWordThatIsDeletedIsGoneFromTheFile(string how)
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "history.db");
            using var store = new SqliteHistoryStore(path);
            var secret = Entry($"the {Secret} word", Now.AddDays(-20));
            var keeper = Entry("an ordinary take", Now);
            Assert.True((await store.AddAsync(keeper, 30, Now)).Succeeded);
            Assert.True((await store.AddAsync(secret, 30, Now)).Succeeded);
            Assert.True(FileHolds(path, SecretTrigram));

            if (how == "one")
            {
                Assert.True((await store.DeleteAsync(secret.Id)).Succeeded);
            }
            else if (how == "all")
            {
                Assert.True((await store.ClearAsync()).Succeeded);
            }
            else
            {
                Assert.True((await store.AddAsync(Entry("a later take", Now), 10, Now)).Succeeded);
                Assert.Null(await store.GetAsync(secret.Id));
            }

            Assert.False(FileHolds(path, SecretTrigram));
        });
    }

    [Fact]
    public async Task AFileFromBeforeKeepsNoDeletedWordOnceItIsCleaned()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "history.db");
            var keeper = await WriteAFileThatStillHoldsADeletedWordAsync(path);
            using var store = new SqliteHistoryStore(path);

            // Opening and reading it does not clean it: that is for when the app is idle.
            Assert.Equal([keeper], (await store.LoadAsync(30, Now)).Entries);
            Assert.True(FileHolds(path, SecretTrigram));

            Assert.True(await store.RemoveDeletedTextAsync());

            Assert.False(FileHolds(path, SecretTrigram));
            Assert.Equal([keeper], (await store.LoadAsync(30, Now)).Entries);
            var found = await store.QueryPageAsync(new HistoryPageQuery(30, Now, 30, SearchQuery: "ordinary"));
            Assert.Equal([keeper], found.Entries);
            Assert.True(await store.RemoveDeletedTextAsync());
        });
    }

    // Takes the second the cleaning allows a locked file before it gives up.
    [Fact]
    public async Task ALockedFileIsLeftAsItWasAndCleanedAnotherTime()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "history.db");
            var keeper = await WriteAFileThatStillHoldsADeletedWordAsync(path);
            using var store = new SqliteHistoryStore(path);
            Assert.Equal([keeper], (await store.LoadAsync(30, Now)).Entries);

            using (var other = Open(path))
            {
                Execute(other, "BEGIN IMMEDIATE;");
                Assert.False(await store.RemoveDeletedTextAsync());
                Execute(other, "ROLLBACK;");
            }

            Assert.Equal([keeper], (await store.LoadAsync(30, Now)).Entries);
            Assert.True(await store.RemoveDeletedTextAsync());
            Assert.False(FileHolds(path, SecretTrigram));
        });
    }

    [Fact]
    public async Task AFileAnotherProgramIsReadingIsNotTakenForClean()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "history.db");
            var keeper = await WriteAFileThatStillHoldsADeletedWordAsync(path);
            using var store = new SqliteHistoryStore(path);
            Assert.Equal([keeper], (await store.LoadAsync(30, Now)).Entries);

            using (var reader = Open(path))
            {
                Execute(reader, "BEGIN; SELECT COUNT(*) FROM history_entries;");
                Assert.False(await store.RemoveDeletedTextAsync());
                Execute(reader, "ROLLBACK;");
            }

            Assert.True(await store.RemoveDeletedTextAsync());
            Assert.False(FileHolds(path, SecretTrigram));
        });
    }

    // Takes the five seconds the delete waits for the reader before it goes on.
    [Fact]
    public async Task AWordDeletedWhileAnotherProgramReadsIsErasedOnceItStops()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "history.db");
            using var store = new SqliteHistoryStore(path);
            var secret = Entry($"the {Secret} word", Now);
            Assert.True((await store.AddAsync(secret, 30, Now)).Succeeded);
            Assert.True(await store.RemoveDeletedTextAsync());

            using (var reader = Open(path))
            {
                Execute(reader, "BEGIN; SELECT COUNT(*) FROM history_entries;");
                Assert.True((await store.DeleteAsync(secret.Id)).Succeeded);
                Assert.False(await store.RemoveDeletedTextAsync());
                Execute(reader, "ROLLBACK;");
            }

            Assert.True(await store.RemoveDeletedTextAsync());
            Assert.False(FileHolds(path, SecretTrigram));
        });
    }

    [Fact]
    public async Task ASaveWhileTheFileIsCleanedIsKept()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "history.db");
            await WriteAFileThatStillHoldsADeletedWordAsync(path);
            using var store = new SqliteHistoryStore(path);
            var long_ = string.Concat(Enumerable.Repeat("plain words here ", 6_000));
            for (var i = 0; i < 40; i++)
            {
                Assert.True((await store.AddAsync(Entry(long_, Now), 30, Now)).Succeeded);
            }

            var cleaning = store.RemoveDeletedTextAsync();
            var dictation = Entry("said while it cleaned", Now.AddMinutes(1));
            Assert.True((await store.AddAsync(dictation, 30, Now)).Succeeded);
            await cleaning;

            Assert.Equal(dictation, await store.GetAsync(dictation.Id));
            Assert.True(await store.RemoveDeletedTextAsync());
            Assert.False(FileHolds(path, SecretTrigram));
        });
    }

    [Fact]
    public async Task AStoppedCleaningChangesNothing()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "history.db");
            var keeper = await WriteAFileThatStillHoldsADeletedWordAsync(path);
            using var store = new SqliteHistoryStore(path);
            Assert.Equal([keeper], (await store.LoadAsync(30, Now)).Entries);
            using var stopped = new CancellationTokenSource();
            stopped.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.RemoveDeletedTextAsync(stopped.Token));

            Assert.Equal([keeper], (await store.LoadAsync(30, Now)).Entries);
            Assert.True(FileHolds(path, SecretTrigram));
        });
    }

    [Fact]
    public async Task ATextFarPastTheOldLimitIsSavedWholeAndFoundByItsLastWords()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new SqliteHistoryStore(Path.Combine(directory, "history.db"));
            var text = string.Concat(Enumerable.Repeat("a long recording ", 10_000)) + "and the closing remark";
            var file = Entry(text, Now) with { SourceFilePath = @"C:\talks\long.wav" };

            Assert.True((await store.AddAsync(file, 30, Now)).Succeeded);

            var found = await store.QueryPageAsync(new HistoryPageQuery(30, Now, 30, SearchQuery: "closing remark"));
            Assert.Equal(text, Assert.Single(found.Entries).Text);
            Assert.False(
                (await store.AddAsync(Entry(new string('a', DictationHistoryEntry.MaximumTextLength + 1), Now), 30, Now))
                .Succeeded);
        });
    }

    [Theory]
    [InlineData("de", "de")]
    [InlineData("auto", null)]
    public async Task PolishingATranslatedTakeLeavesItInTheSpokenLanguage(string spoken, string? after)
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new SqliteHistoryStore(Path.Combine(directory, "history.db"));
            var translated = Entry("good morning", Now) with
            {
                OriginalText = "guten morgen",
                LanguageCode = "en",
                SpokenLanguageCode = spoken,
                WasPolished = true,
            };
            Assert.True((await store.AddAsync(translated, 30, Now)).Succeeded);
            Assert.Equal(translated, await store.GetAsync(translated.Id));
            Assert.Equal([translated], (await store.QueryPageAsync(new HistoryPageQuery(30, Now, 30))).Entries);

            var polished = await store.UpdateRepolishedAsync(
                translated.Id, "good morning", "Guten Morgen.", true, "ollama", "llama3");

            var read = await store.GetAsync(translated.Id);
            Assert.Equal(polished.UpdatedEntry, read);
            Assert.Equal(after, read!.LanguageCode);
            Assert.Null(read.SpokenLanguageCode);
        });
    }

    // A large selection builds the search index again instead of taking each entry out of it (#807).
    [Fact]
    public async Task ALargeSelectionLeavesNoDeletedWordAndTheNextDeleteStillErases()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "history.db");
            using var store = new SqliteHistoryStore(path);
            var (kept, doomed) = await AddManyAsync(store);
            var later = Entry($"the {OtherSecret} word", Now);
            Assert.True((await store.AddAsync(later, 0, Now)).Succeeded);
            var before = await MatchesAsync(store, Queries);
            Assert.True(FileHolds(path, SecretTrigram));

            Assert.True((await store.DeleteManyAsync(doomed)).Succeeded);

            Assert.Equal("1", SecureDelete(path));
            // What the app does when it is next idle: older copies of a row can sit in unused parts of a page.
            Assert.True(await store.RemoveDeletedTextAsync());
            Assert.False(FileHolds(path, SecretTrigram));
            var after = await MatchesAsync(store, Queries);
            for (var i = 0; i < Queries.Length; i++)
            {
                Assert.Equal(before[i].Except(doomed), after[i]);
            }

            Assert.Equal(kept.Count + 1, (await store.LoadAsync(0, Now)).Entries.Count);
            Assert.True(FileHolds(path, OtherSecretTrigram));
            Assert.True((await store.DeleteAsync(later.Id)).Succeeded);
            Assert.False(FileHolds(path, OtherSecretTrigram));
        });
    }

    // The setting that makes the index erase is kept in the file, so a delete that fails must not leave it off.
    [Fact]
    public async Task ALargeSelectionThatFailsPartwayDeletesNothingAndKeepsErasing()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "history.db");
            using var store = new SqliteHistoryStore(path);
            var (kept, doomed) = await AddManyAsync(store);
            var later = Entry($"the {OtherSecret} word", Now);
            Assert.True((await store.AddAsync(later, 0, Now)).Succeeded);
            using (var other = Open(path))
            {
                // Fails after the index has lost the entries and before the entries themselves go.
                Execute(other, "CREATE TRIGGER stop BEFORE DELETE ON history_entries BEGIN SELECT RAISE(ABORT, 'stop'); END;");
            }

            Assert.False((await store.DeleteManyAsync(doomed)).Succeeded);

            Assert.Equal("1", SecureDelete(path));
            Assert.Equal(kept.Count + doomed.Count + 1, (await store.LoadAsync(0, Now)).Entries.Count);
            Assert.Equal(doomed.Count, (await MatchesAsync(store, [Secret]))[0].Count);
            using (var other = Open(path))
            {
                Execute(other, "DROP TRIGGER stop;");
            }

            // A single delete on the same connection erases from the index itself: the setting is back there too.
            Assert.True(FileHolds(path, OtherSecretTrigram));
            Assert.True((await store.DeleteAsync(later.Id)).Succeeded);
            Assert.False(FileHolds(path, OtherSecretTrigram));
            Assert.True((await store.DeleteManyAsync(doomed)).Succeeded);
            Assert.True(await store.RemoveDeletedTextAsync());
            Assert.False(FileHolds(path, SecretTrigram));
        });
    }

    // Building the index again costs by the text that stays: two long transcripts left behind cost more than
    // erasing twenty short takes, so the index is not built again and the cleaning is not asked for.
    [Theory]
    [InlineData(10, false)]
    [InlineData(900_000, true)]
    public async Task LongTextsThatStayKeepASelectionOnTheErasingPath(int keptLength, bool erases)
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "history.db");
            using var store = new SqliteHistoryStore(path);
            var kept = string.Concat(Enumerable.Repeat("word ", keptLength / 5));
            Assert.True((await store.AddAsync(Entry(kept, Now), 0, Now)).Succeeded);
            Assert.True((await store.AddAsync(Entry(kept, Now), 0, Now)).Succeeded);
            var doomed = new List<Guid>();
            for (var i = 0; i < 20; i++)
            {
                var entry = Entry($"the {Secret} word {i}", Now.AddMinutes(-i));
                Assert.True((await store.AddAsync(entry, 0, Now)).Succeeded);
                doomed.Add(entry.Id);
            }

            Assert.True((await store.DeleteManyAsync(doomed)).Succeeded);

            // A rebuild takes the "file is clean" mark away, to ask for the cleaning.
            Assert.Equal(erases ? 1 : 0, CleanedMarks(path));
            Assert.Equal(2, (await store.LoadAsync(0, Now)).Entries.Count);
        });
    }

    private static long CleanedMarks(string path)
    {
        using var connection = Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM history_meta WHERE key = 'deleted_text_removed';";
        return (long)command.ExecuteScalar()!;
    }

    private static async Task<(List<Guid> Kept, List<Guid> Doomed)> AddManyAsync(SqliteHistoryStore store)
    {
        var kept = new List<Guid>();
        var doomed = new List<Guid>();
        var special = new[] { "Za\u017c\u00f3\u0142\u0107 g\u0119\u015bl\u0105", "die Stra\u00dfe", "un caf\u00e9", "\u0130stanbul", "plain words" };
        for (var i = 0; i < 300; i++)
        {
            var doom = i % 3 != 0;
            var entry = Entry(
                    $"plain words {special[i % special.Length]} number {i} {(doom ? Secret : "stays")}",
                    Now.AddMinutes(-i)) with { SearchKeywords = i % 7 == 0 ? "budget meeting" : null };
            Assert.True((await store.AddAsync(entry, 0, Now)).Succeeded);
            (doom ? doomed : kept).Add(entry.Id);
        }

        return (kept, doomed);
    }

    private static async Task<List<List<Guid>>> MatchesAsync(SqliteHistoryStore store, IReadOnlyList<string> queries)
    {
        var all = new List<List<Guid>>();
        foreach (var query in queries)
        {
            var ids = await store.QueryMatchingIdsAsync(new HistoryPageQuery(0, Now, 0, SearchQuery: query));
            Assert.NotEmpty(ids);
            all.Add([.. ids]);
        }

        return all;
    }

    private static string SecureDelete(string path)
    {
        using var connection = Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT v FROM history_fts_config WHERE k = 'secure-delete';";
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    private static DictationHistoryEntry Entry(string text, DateTimeOffset at) =>
        DictationHistoryEntry.Create(at, text, "parakeet", false, true);

    /// <summary>A file as the app left it before this change: the word is deleted and its letters are still there.</summary>
    private static async Task<DictationHistoryEntry> WriteAFileThatStillHoldsADeletedWordAsync(string path)
    {
        var keeper = Entry("an ordinary take", Now);
        var secret = Entry($"the {Secret} word", Now);
        using (var store = new SqliteHistoryStore(path))
        {
            Assert.True((await store.AddAsync(keeper, 30, Now)).Succeeded);
            Assert.True((await store.AddAsync(secret, 30, Now)).Succeeded);
        }

        using (var older = Open(path))
        {
            Execute(older, "PRAGMA secure_delete=OFF;");
            Execute(older, "INSERT INTO history_fts (history_fts, rank) VALUES ('secure-delete', 0);");
            Execute(older, $"DELETE FROM history_fts WHERE entry_id = '{secret.Id:D}';");
            Execute(older, $"DELETE FROM history_entries WHERE id = '{secret.Id:D}';");
            Execute(older, "DELETE FROM history_meta WHERE key = 'deleted_text_removed';");
            Execute(older, "ALTER TABLE history_entries DROP COLUMN spoken_language; PRAGMA user_version = 6;");
            Execute(older, "PRAGMA wal_checkpoint(TRUNCATE);");
        }

        Assert.True(FileHolds(path, SecretTrigram));
        return keeper;
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Whether the database or its write-ahead file holds these letters anywhere, live or freed.</summary>
    private static bool FileHolds(string path, string letters)
    {
        var sought = System.Text.Encoding.UTF8.GetBytes(letters);
        foreach (var file in new[] { path, path + "-wal" })
        {
            if (!File.Exists(file))
            {
                continue;
            }

            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            if (bytes.AsSpan().IndexOf(sought) >= 0)
            {
                return true;
            }
        }

        return false;
    }
}
