using System.Diagnostics;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.History;

namespace EnviousWispr.Architecture.Tests;

public sealed class SqliteHistoryStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly System.Text.Json.JsonSerializerOptions CamelCaseJson = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
    };

    [Fact]
    public async Task AddLoadKeepRepolishDeleteAndClearRoundTripAndPreserveOrder()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var dbPath = Path.Combine(directory, "history.db");
            var recordingsDir = Path.Combine(directory, "recordings", "dictations");
            using var store = new SqliteHistoryStore(dbPath, Path.Combine(directory, "history.json"), recordingsDir);

            var first = DictationHistoryEntry.Create(Now, "first take", "parakeet-tdt-v3:cpu", false, true);
            var second = DictationHistoryEntry.Create(Now, "second take", "parakeet-tdt-v3:cpu", false, true) with
            {
                ExpiresAt = Now.AddHours(12),
            };
            var third = DictationHistoryEntry.Create(Now.AddMinutes(1), "third take", "whisper-small:file", false, true);

            Assert.True((await store.AddAsync(first, 30, Now)).Succeeded);
            Assert.True((await store.AddAsync(second, 30, Now)).Succeeded);
            Assert.True((await store.AddAsync(third, 30, Now)).Succeeded);

            var loaded = await store.LoadAsync(30, Now);
            Assert.Equal(HistoryLoadStatus.Loaded, loaded.Status);
            // Same-timestamp second beats first; newer third leads.
            Assert.Equal([third.Id, second.Id, first.Id], loaded.Entries.Select(e => e.Id));

            Assert.True((await store.KeepAsync(second.Id)).Succeeded);
            var kept = await store.GetAsync(second.Id);
            Assert.NotNull(kept);
            Assert.Null(kept.ExpiresAt);

            var stale = await store.UpdateRepolishedAsync(first.Id, "wrong current", "updated", true, "ollama", "llama3");
            Assert.Equal(HistoryRepolishUpdateStatus.Stale, stale.Status);

            var repolished = await store.UpdateRepolishedAsync(first.Id, "first take", "First take, polished.", true, "ollama", "llama3.2:latest");
            Assert.Equal(HistoryRepolishUpdateStatus.Updated, repolished.Status);
            Assert.Equal("first take", repolished.UpdatedEntry!.OriginalText);
            Assert.Equal("First take, polished.", repolished.UpdatedEntry.Text);

            Assert.True((await store.DeleteAsync(second.Id)).Succeeded);
            Assert.Equal([third.Id, first.Id], (await store.LoadAsync(30, Now)).Entries.Select(e => e.Id));

            Assert.True((await store.ClearAsync()).Succeeded);
            Assert.Empty((await store.LoadAsync(30, Now)).Entries);
        });
    }

    [Fact]
    public async Task AVersion4FileIsUpgradedWithItsRowsAndKeepsTheSnippetMaskOfNewOnes()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var dbPath = Path.Combine(directory, "history.db");
            var older = DictationHistoryEntry.Create(Now, "older take", "parakeet-tdt-v3:cpu", false, true);
            using (var current = new SqliteHistoryStore(dbPath))
            {
                Assert.True((await current.AddAsync(older, 30, Now)).Succeeded);
            }

            Execute(dbPath, "ALTER TABLE history_entries DROP COLUMN snippet_mask; PRAGMA user_version = 4;");

            using var store = new SqliteHistoryStore(dbPath);
            var mask = new HistorySnippetMask("to EWSNIPAAAA", [new SnippetExpansionRecord("EWSNIPAAAA", "42 Lantern Road", true)]);
            var newer = DictationHistoryEntry.Create(Now.AddMinutes(1), "to 42 Lantern Road", "parakeet-tdt-v3:cpu", false, true) with
            {
                SnippetMask = mask,
            };
            Assert.True((await store.AddAsync(newer, 30, Now)).Succeeded);

            Assert.Null((await store.GetAsync(older.Id))!.SnippetMask);
            var read = (await store.GetAsync(newer.Id))!;
            Assert.Equal(mask, read.SnippetMask);
            Assert.Equal([mask, null], (await store.LoadAsync(30, Now)).Entries.Select(e => e.SnippetMask));

            // Replacing compares the whole entry with a fresh read, mask included.
            var replaced = await store.ReplaceAsync(read, read with { Text = "again", SnippetMask = HistorySnippetMask.None });
            Assert.Equal(HistoryRepolishUpdateStatus.Updated, replaced.Status);
            Assert.Equal(HistorySnippetMask.None, (await store.GetAsync(newer.Id))!.SnippetMask);

            // A column nobody can read sends nothing; it is not the same as no column.
            Execute(dbPath, "UPDATE history_entries SET snippet_mask = '{broken'");
            Assert.Equal(HistorySnippetMask.Unreadable, (await store.GetAsync(newer.Id))!.SnippetMask);
        });
    }

    [Fact]
    public async Task AVersion5FileKeepsEveryRowAndOpeningItAgainChangesNothing()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var dbPath = Path.Combine(directory, "history.db");
            var words = DictationHistoryEntry.Create(
                Now, "words said", "parakeet", true, true, originalText: "words sad", languageCode: "en");
            var meeting = Meeting(Now.AddMinutes(-1), "the meeting");
            var kept = DictationHistoryEntry.Create(
                Now.AddMinutes(-2), "cancelled then kept", "parakeet", false, false, expiresAt: DateTimeOffset.UtcNow.AddHours(24));
            using (var current = new SqliteHistoryStore(dbPath))
            {
                foreach (var entry in new[] { words, meeting, kept })
                {
                    Assert.True((await current.AddAsync(entry, 30, Now)).Succeeded);
                }

                Assert.True((await current.KeepAsync(kept.Id)).Succeeded);
            }

            Execute(dbPath, "ALTER TABLE history_entries DROP COLUMN microphone_removed; PRAGMA user_version = 5;");

            IReadOnlyList<DictationHistoryEntry> upgraded;
            using (var first = new SqliteHistoryStore(dbPath))
            {
                upgraded = (await first.LoadAsync(30, Now)).Entries;
            }

            Assert.Equal([words, meeting, kept with { ExpiresAt = null }], upgraded);
            var written = Dump(dbPath);
            Assert.StartsWith("6|", written);

            using (var second = new SqliteHistoryStore(dbPath))
            {
                Assert.Equal(upgraded, (await second.LoadAsync(30, Now)).Entries);
            }

            Assert.Equal(written, Dump(dbPath));

            // The new column takes a mark and hands it back.
            using var store = new SqliteHistoryStore(dbPath);
            var cut = DictationHistoryEntry.Create(Now.AddMinutes(1), "cut off", "parakeet", false, true) with
            {
                MicrophoneRemoved = true,
            };
            Assert.True((await store.AddAsync(cut, 30, Now)).Succeeded);
            Assert.Equal(cut, await store.GetAsync(cut.Id));
            var page = await store.QueryPageAsync(new HistoryPageQuery(30, Now, 30));
            Assert.Equal([true, false, false, false], page.Entries.Select(e => e.MicrophoneRemoved));
        });
    }

    /// <summary>The schema version, the schema and every entry row, as written.</summary>
    private static string Dump(string dbPath)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Pooling=False");
        connection.Open();
        var text = new System.Text.StringBuilder();
        foreach (var sql in new[]
        {
            "PRAGMA user_version",
            "SELECT sql FROM sqlite_master ORDER BY name",
            "SELECT * FROM history_entries ORDER BY id",
        })
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    text.Append(reader.GetValue(i)).Append('|');
                }
            }
        }

        return text.ToString();
    }

    [Theory]
    [InlineData(30, 45)] // older than the keep time
    [InlineData(1, 10)] // the person shortened the keep time
    public async Task AMeetingStaysWhenTheCleanUpRemovesDictationsByAge(int keepDays, int ageDays)
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new SqliteHistoryStore(Path.Combine(directory, "history.db"));
            var removedMeetings = new List<Guid>();
            store.MeetingIdsRemoved += removedMeetings.AddRange;

            var written = Now.AddDays(-ageDays);
            var dictation = DictationHistoryEntry.Create(written, "Budget dictation", "parakeet", false, true);
            var meeting = Meeting(written, "Budget meeting");
            Assert.True((await store.AddAsync(dictation, 60, Now)).Succeeded);
            Assert.True((await store.AddAsync(meeting, 60, Now)).Succeeded);

            Assert.Equal([meeting.Id], (await store.LoadAsync(keepDays, Now)).Entries.Select(e => e.Id));
            var search = await store.QueryPageAsync(new HistoryPageQuery(keepDays, Now, 30, "Budget"));
            Assert.Equal([meeting.Id], search.Entries.Select(e => e.Id));
            Assert.Equal([meeting.Id], await store.QueryMatchingIdsAsync(new HistoryPageQuery(keepDays, Now, 0)));

            // The History page opens on dictations: its "anything stored at all" count still includes the meeting.
            var passes = store.PrunePassCountForTesting;
            var dictations = await store.QueryPageAsync(
                new HistoryPageQuery(keepDays, Now, 30, "", HistoryEntryKindFilter.Dictation));
            Assert.Empty(dictations.Entries);
            Assert.Equal(1, dictations.TotalStoredCount);

            // An old meeting that stays must not make every later read clean up again.
            Assert.Equal(passes, store.PrunePassCountForTesting);
            Assert.Empty(removedMeetings);
        });
    }

    [Fact]
    public async Task AnOldMeetingSavedAgainIsNotSweptAway()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new SqliteHistoryStore(Path.Combine(directory, "history.db"));
            var meeting = Meeting(Now.AddDays(-45), "Old meeting");

            // Renaming a meeting or transcribing it again saves its entry a second time.
            Assert.True((await store.AddAsync(meeting, 30, Now)).Succeeded);
            Assert.True((await store.AddAsync(meeting with { Text = "Old meeting, renamed" }, 30, Now)).Succeeded);

            Assert.Equal("Old meeting, renamed", (await store.GetAsync(meeting.Id))?.Text);
        });
    }

    // Writes the real 50,000 rows: the limit is a constant of the store and has no test knob.
    [Fact]
    public async Task MeetingsNeitherCountTowardsTheEntryLimitNorFallToIt()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var dbPath = Path.Combine(directory, "history.db");
            var meeting = Meeting(Now.AddDays(-10), "Oldest meeting");
            var oldest = DictationHistoryEntry.Create(Now.AddDays(-9), "Oldest dictation", "parakeet", false, true);
            using (var first = new SqliteHistoryStore(dbPath))
            {
                Assert.True((await first.AddAsync(meeting, 0, Now)).Succeeded);
                Assert.True((await first.AddAsync(oldest, 0, Now)).Succeeded);
            }

            // Newer dictations up to exactly the limit of dictations; the meeting is one row more.
            var startSeconds = Now.AddDays(-8).ToUnixTimeSeconds();
            Execute(
                dbPath,
                $"""
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {SqliteHistoryStore.MaximumEntries - 1})
                INSERT INTO history_entries (id, created_at_utc_ticks, created_at_iso, text, engine_id,
                    was_polished, was_delivered, is_file_transcription, search_labels)
                SELECT printf('%08x-0000-4000-8000-%012x', i, i),
                       {DateTimeOffset.UnixEpoch.UtcTicks} + (({startSeconds} + i) * {TimeSpan.TicksPerSecond}),
                       strftime('%Y-%m-%dT%H:%M:%S.0000000+00:00', {startSeconds} + i, 'unixepoch'),
                       'Filler ' || i, 'parakeet', 0, 1, 0, ''
                FROM n;
                """);

            using var store = new SqliteHistoryStore(dbPath);
            var removedMeetings = new List<Guid>();
            store.MeetingIdsRemoved += removedMeetings.AddRange;

            var full = await store.QueryPageAsync(new HistoryPageQuery(0, Now, 1));
            Assert.Equal(SqliteHistoryStore.MaximumEntries + 1, full.TotalStoredCount);
            Assert.NotNull(await store.GetAsync(oldest.Id));

            var newest = DictationHistoryEntry.Create(Now, "One dictation too many", "parakeet", false, true);
            Assert.True((await store.AddAsync(newest, 0, Now)).Succeeded);

            Assert.Null(await store.GetAsync(oldest.Id));
            Assert.NotNull(await store.GetAsync(meeting.Id));
            Assert.NotNull(await store.GetAsync(newest.Id));
            var after = await store.QueryPageAsync(new HistoryPageQuery(0, Now, 1));
            Assert.Equal(SqliteHistoryStore.MaximumEntries + 1, after.TotalStoredCount);
            Assert.Empty(removedMeetings);
        });
    }

    private static DictationHistoryEntry Meeting(DateTimeOffset at, string text) =>
        DictationHistoryEntry.Create(at, text, "parakeet", false, false, meetingId: Guid.NewGuid());

    private static void Execute(string dbPath, string sql)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task UnicodeAndSubstringAndFriendlyLabelSearchWorkAcrossFtsAndLikePaths()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var dbPath = Path.Combine(directory, "history.db");
            using var store = new SqliteHistoryStore(dbPath);

            var unicode = DictationHistoryEntry.Create(
                Now,
                "مرحبا ١٢٣ | שלום | unpolished token | 👨‍👩‍👧‍👦 | 東京",
                "parakeet-tdt-v3:directml",
                wasPolished: true,
                wasDelivered: true,
                originalText: "Cafe\u0301 meetup notes",
                languageCode: "es",
                polishProviderId: "ollama",
                polishModelId: "eg-1-mini");
            var fileEntry = DictationHistoryEntry.Create(
                Now.AddDays(-2),
                "Quarterly board slides summary",
                "whisper-small:transcribe",
                wasPolished: false,
                wasDelivered: true) with { SourceFilePath = @"C:\clips\slides.wav" };

            Assert.True((await store.AddAsync(unicode, 30, Now)).Succeeded);
            Assert.True((await store.AddAsync(fileEntry, 30, Now)).Succeeded);

            // Mid-word substring via FTS5 trigram + LIKE
            var polishPage = await store.QueryPageAsync(new HistoryPageQuery(30, Now, 30, "polish"));
            Assert.Equal(unicode.Id, Assert.Single(polishPage.Entries).Id);

            // Friendly engine, polish, and language labels
            Assert.Single((await store.QueryPageAsync(new HistoryPageQuery(30, Now, 30, "Parakeet"))).Entries);
            Assert.Single((await store.QueryPageAsync(new HistoryPageQuery(30, Now, 30, "EG-1 Mini"))).Entries);
            Assert.Single((await store.QueryPageAsync(new HistoryPageQuery(30, Now, 30, "Spanish"))).Entries);
            Assert.Single((await store.QueryPageAsync(new HistoryPageQuery(30, Now, 30, "Ollama"))).Entries);

            // Short (<3 chars) and Unicode combining search via custom culture-aware function
            Assert.Single((await store.QueryPageAsync(new HistoryPageQuery(30, Now, 30, "東京"))).Entries);
            Assert.Single((await store.QueryPageAsync(new HistoryPageQuery(30, Now, 30, "CAFÉ"))).Entries);

            // Kind filter + matching IDs
            var fileIds = await store.QueryMatchingIdsAsync(new HistoryPageQuery(30, Now, 0, "", HistoryEntryKindFilter.TranscribeFile));
            Assert.Equal([fileEntry.Id], fileIds);

            var dictationPage = await store.QueryPageAsync(new HistoryPageQuery(30, Now, 30, "", HistoryEntryKindFilter.Dictation));
            Assert.Equal([unicode.Id], dictationPage.Entries.Select(e => e.Id));
            Assert.Equal(2, dictationPage.TotalStoredCount);
            Assert.Equal(1, dictationPage.TotalMatchingCount);
        });
    }

    [Fact]
    public async Task LegacyJsonMigrationMigratesValidEntriesAndPreservesCorruptSource()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var jsonPath = Path.Combine(directory, "history.json");
            var dbPath = Path.Combine(directory, "history.db");

            var newer = DictationHistoryEntry.Create(Now, "migrated newer", "parakeet", false, true);
            var older = DictationHistoryEntry.Create(Now.AddHours(-2), "migrated older", "parakeet", false, true);
            using (var legacy = new JsonHistoryStore(jsonPath))
            {
                Assert.True((await legacy.AddAsync(older, 30, Now)).Succeeded);
                Assert.True((await legacy.AddAsync(newer, 30, Now)).Succeeded);
            }

            using (var sqlite = new SqliteHistoryStore(dbPath, jsonPath))
            {
                var loaded = await sqlite.LoadAsync(30, Now);
                Assert.Equal(HistoryLoadStatus.Loaded, loaded.Status);
                Assert.Equal([newer.Id, older.Id], loaded.Entries.Select(e => e.Id));
            }

            Assert.True(File.Exists(dbPath));
            Assert.False(File.Exists(jsonPath));
            Assert.False(File.Exists($"{jsonPath}.migrated"));

            // Interrupted migration (empty DB already created before commit) must still migrate legacy JSON on retry.
            var interruptedDir = Path.Combine(directory, "interrupted");
            Directory.CreateDirectory(interruptedDir);
            var interruptedJson = Path.Combine(interruptedDir, "history.json");
            var interruptedDb = Path.Combine(interruptedDir, "history.db");
            using (var emptyInit = new SqliteHistoryStore(interruptedDb))
            {
                Assert.True((await emptyInit.AddAsync(older, 30, Now)).Succeeded);
                Assert.True((await emptyInit.ClearAsync()).Succeeded);
            }
            Assert.True(File.Exists(interruptedDb));
            using (var preJson = new JsonHistoryStore(interruptedJson))
            {
                Assert.True((await preJson.AddAsync(newer, 30, Now)).Succeeded);
            }
            using (var retryStore = new SqliteHistoryStore(interruptedDb, interruptedJson))
            {
                var retried = await retryStore.LoadAsync(30, Now);
                Assert.Equal(HistoryLoadStatus.Loaded, retried.Status);
                Assert.Equal(newer.Id, Assert.Single(retried.Entries).Id);
            }
            Assert.False(File.Exists(interruptedJson));

            // Corrupt legacy JSON must fail closed and avoid creating history.db
            var corruptDir = Path.Combine(directory, "corrupt");
            Directory.CreateDirectory(corruptDir);
            var corruptJson = Path.Combine(corruptDir, "history.json");
            var corruptDb = Path.Combine(corruptDir, "history.db");
            await File.WriteAllTextAsync(corruptJson, "{ not valid json");

            using var closedSqlite = new SqliteHistoryStore(corruptDb, corruptJson);
            var corruptLoad = await closedSqlite.LoadAsync(30, Now);
            Assert.Equal(HistoryLoadStatus.Invalid, corruptLoad.Status);
            Assert.Equal(AppErrorCode.InvalidData, corruptLoad.Error?.Code);
            Assert.False(File.Exists(corruptDb));
        });
    }

    [Fact]
    public async Task LockedAudioRefusalAndStagedDeleteRecoveryMatchArchiveSafetyGuarantees()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var dbPath = Path.Combine(directory, "history.db");
            var recordingsDir = Path.Combine(directory, "recordings", "dictations");
            Directory.CreateDirectory(recordingsDir);

            using var store = new SqliteHistoryStore(dbPath, recordingsDirectory: recordingsDir);
            var archive = new LocalDictationAudioArchive(recordingsDir);
            var audio = new CapturedAudio(DictationSessionId.Create(), new float[1600], 16_000, 1);

            var entry1 = DictationHistoryEntry.Create(Now, "Take one", "parakeet", false, true);
            var saved1 = archive.SaveForEntry(entry1.Id, audio)!;
            Assert.True((await store.AddAsync(entry1 with { AudioFileName = saved1.FileName, AudioDurationMs = saved1.DurationMs }, 30, Now)).Succeeded);

            var wav1 = Path.Combine(recordingsDir, saved1.FileName);
            using (new FileStream(wav1, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var del = await store.DeleteAsync(entry1.Id);
                Assert.False(del.Succeeded);
                Assert.Equal(AppErrorCode.StorageUnavailable, del.Error?.Code);
                Assert.NotNull(await store.GetAsync(entry1.Id));
                Assert.True(File.Exists(wav1));
            }

            Assert.True((await store.ClearAsync()).Succeeded);
            Assert.Empty(Directory.GetFiles(recordingsDir));

            // Passive pruning retries deletion once lock releases and recovers .deltmp files for live rows
            var live = DictationHistoryEntry.Create(Now, "Live row", "parakeet", false, true);
            var savedLive = archive.SaveForEntry(live.Id, audio)!;
            Assert.True((await store.AddAsync(live with { AudioFileName = savedLive.FileName, AudioDurationMs = savedLive.DurationMs }, 30, Now)).Succeeded);
            var liveWav = Path.Combine(recordingsDir, savedLive.FileName);
            var stagedLive = $"{liveWav}.{Guid.NewGuid():N}.deltmp";
            File.Move(liveWav, stagedLive);

            var afterLoad = await store.LoadAsync(30, Now.AddMinutes(1));
            Assert.Equal(HistoryLoadStatus.Loaded, afterLoad.Status);
            Assert.True(File.Exists(liveWav));
            Assert.False(File.Exists(stagedLive));
        });
    }

    [Fact]
    public async Task DisposeReleasesDatabaseHandlesAndLargeCatalogRemainsFast()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ew-sqlite-bench-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var dbPath = Path.Combine(tempRoot, "history.db");
            var legacyPath = Path.Combine(tempRoot, "history.json");

            // Seed 3,000 entries via JsonHistoryStore once to test real migration + query performance.
            var seedList = new List<DictationHistoryEntry>(3_000);
            for (var i = 0; i < 3_000; i++)
            {
                seedList.Add(DictationHistoryEntry.Create(
                    Now.AddSeconds(-i),
                    i == 2_468 ? "Needle milestone-2468 dictation transcript" : $"Routine dictation number {i} testing scroll and memory performance.",
                    "parakeet-tdt-v3:cpu",
                    wasPolished: false,
                    wasDelivered: true));
            }

            using (var jsonStore = new JsonHistoryStore(legacyPath))
            {
                // Write directly via JSON doc shape through AddAsync on small count? Writing the valid v3 JSON is instant.
                var entriesJson = System.Text.Json.JsonSerializer.Serialize(
                    new { schemaVersion = 3, entries = seedList },
                    CamelCaseJson);
                await File.WriteAllTextAsync(legacyPath, entriesJson);
            }

            using (var store = new SqliteHistoryStore(dbPath, legacyPath))
            {
                var swPage = Stopwatch.StartNew();
                var page = await store.QueryPageAsync(new HistoryPageQuery(30, Now.AddMinutes(1), Limit: 30, LocalTimeZone: TimeZoneInfo.Utc));
                swPage.Stop();

                Assert.Equal(HistoryLoadStatus.Loaded, page.Status);
                Assert.Equal(30, page.Entries.Count);
                Assert.Equal(3_000, page.TotalStoredCount);
                Assert.Equal(3_000, page.TotalMatchingCount);
                Assert.Single(page.DayCounts);

                var swSearch = Stopwatch.StartNew();
                var hits = await store.QueryPageAsync(new HistoryPageQuery(30, Now.AddMinutes(1), Limit: 30, SearchQuery: "milestone-2468"));
                swSearch.Stop();

                Assert.Single(hits.Entries);
                Assert.Equal("Needle milestone-2468 dictation transcript", hits.Entries[0].Text);
                Assert.True(swSearch.Elapsed < TimeSpan.FromSeconds(1), $"Search took {swSearch.Elapsed.TotalMilliseconds}ms");
            }

            // Dispose must release every file handle immediately so directory deletion succeeds cleanly.
            Directory.Delete(tempRoot, recursive: true);
            Assert.False(Directory.Exists(tempRoot));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
