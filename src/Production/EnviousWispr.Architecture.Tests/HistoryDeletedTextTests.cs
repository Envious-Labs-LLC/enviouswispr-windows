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
