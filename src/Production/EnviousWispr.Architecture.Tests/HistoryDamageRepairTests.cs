using System.Globalization;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Services.History;
using Microsoft.Data.Sqlite;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// A damaged history file is rebuilt from what still reads, and set aside, not deleted. The damage is
/// done to real files the app's own store wrote.
/// </summary>
public sealed class HistoryDamageRepairTests : IDisposable
{
    private const int Entries = 300;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ew-history-damage-" + Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    public HistoryDamageRepairTests() => Directory.CreateDirectory(_folder);

    private string Database => Path.Combine(_folder, "history.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in Directory.EnumerateFiles(_folder))
        {
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
        }

        Directory.Delete(_folder);
    }

    [Theory]
    [InlineData("entry page", Entries, HistoryRepairNotice.Repaired)]
    [InlineData("entry table root", Entries, HistoryRepairNotice.Repaired)]
    [InlineData("date index page", Entries, HistoryRepairNotice.Repaired)]
    [InlineData("id index", Entries, HistoryRepairNotice.Repaired)]
    [InlineData("search page", Entries, HistoryRepairNotice.Repaired)]
    [InlineData("cut in half", 50, HistoryRepairNotice.Repaired)]
    [InlineData("not a database", 0, HistoryRepairNotice.StartedAgain)]
    public async Task DamagedHistoryIsRebuiltAndTheDamagedFileKept(string damage, int atLeastBack, HistoryRepairNotice notice)
    {
        await SeedAsync();
        Damage(damage);
        var damaged = File.ReadAllBytes(Database);

        using (var store = new SqliteHistoryStore(Database))
        {
            // Most damage shows on the first look. The id index and the search page wait for a save.
            await PageAsync(store);
            var added = await store.AddAsync(Entry("dictated after the damage"), 0, _now);
            Assert.True(added.Succeeded, added.Error?.Code.ToString());

            var page = await PageAsync(store);
            Assert.Equal(HistoryLoadStatus.Loaded, page.Status);
            Assert.InRange(page.TotalStoredCount, atLeastBack + 1, Entries + 1);
            Assert.Contains(page.Entries, entry => entry.Text == "dictated after the damage");
            Assert.Equal(notice, page.RepairNotice);
            Assert.True(page.HasKeptDamagedFile);
        }

        Assert.Equal(damaged, File.ReadAllBytes(Assert.Single(KeptFiles())));

        // The next start finds a healthy file, still with the notice, until the person closes it.
        using (var next = new SqliteHistoryStore(Database))
        {
            Assert.Equal(notice, (await PageAsync(next)).RepairNotice);
            await next.DismissRepairNoticeAsync();
        }

        using var last = new SqliteHistoryStore(Database);
        Assert.Equal(HistoryRepairNotice.None, (await PageAsync(last)).RepairNotice);
        Assert.Single(KeptFiles());
    }

    [Fact]
    public async Task AHealthyFileIsLeftAloneAndTwoSavesAtOnceBothSurviveARepair()
    {
        await SeedAsync();
        using (var healthy = new SqliteHistoryStore(Database))
        {
            var page = await PageAsync(healthy);
            Assert.Equal((Entries, HistoryRepairNotice.None, false), (page.TotalStoredCount, page.RepairNotice, page.HasKeptDamagedFile));
        }

        Damage("date index page");
        using var store = new SqliteHistoryStore(Database);
        var results = await Task.WhenAll(
            store.AddAsync(Entry("first at once"), 0, _now),
            store.AddAsync(Entry("second at once"), 0, _now));

        Assert.All(results, result => Assert.True(result.Succeeded));
        Assert.Equal(Entries + 2, (await PageAsync(store)).TotalStoredCount);
        Assert.Single(KeptFiles());
    }

    // With the table itself gone, every entry comes back from the search copy.
    [Fact]
    public async Task EntriesFromTheSearchCopyKeepTheirExpiryAndSendNothingWhenPolishedAgain()
    {
        var ids = await SeedAsync();
        Execute($"UPDATE history_entries SET expires_at_utc_ticks = {_now.AddHours(-1).UtcTicks} WHERE id = '{ids[10]:D}';");
        Execute($"UPDATE history_entries SET expires_at_utc_ticks = {_now.AddHours(20).UtcTicks} WHERE id = '{ids[11]:D}';");
        Execute($"UPDATE history_entries SET created_at_utc_ticks = {long.MaxValue} WHERE id = '{ids[12]:D}';");
        Damage("entry table root");

        using var store = new SqliteHistoryStore(Database);
        var load = await store.LoadAsync(0, _now);

        Assert.DoesNotContain(load.Entries, entry => entry.Id == ids[10]);
        Assert.Equal(_now.AddHours(20), Assert.Single(load.Entries, entry => entry.Id == ids[11]).ExpiresAt);
        // The expired one and the one whose date number is damaged stay out; the rest all come back.
        Assert.Equal(Entries - 2, load.Entries.Count);
        Assert.All(load.Entries, entry => Assert.Equal(HistorySnippetMask.Unreadable, entry.SnippetMask));
    }

    [Fact]
    public async Task SavedMeetingsComeBackFromTheirFoldersEachOnce()
    {
        var recovered = Meeting("kept its row", MeetingLifecycleState.Ready);
        var lost = Meeting("lost its row", MeetingLifecycleState.Ready);
        var recording = Meeting("still recording", MeetingLifecycleState.Recording);
        await SeedAsync(MeetingCoordinator.BuildHistoryEntry(recovered));
        Damage("entry table root");

        using var store = new SqliteHistoryStore(
            Database,
            meetingEntries: () => MeetingCoordinator.BuildSavedHistoryEntries([recovered, lost, recording]));
        var load = await store.LoadAsync(0, _now);

        Assert.Equal(
            [lost.Id, recovered.Id],
            load.Entries.Where(entry => entry.MeetingId is not null).Select(entry => entry.MeetingId!.Value)
                .OrderBy(id => id == recovered.Id));
        Assert.Equal(Entries + 1, load.Entries.Count);
    }

    [Theory]
    [InlineData("nothing moved yet")]
    [InlineData("old file moved")]
    public async Task AStoppedSwapIsFinishedBeforeAnythingElse(string stoppedAfter)
    {
        var finished = Database + ".rebuilt-" + Stamp(_now);
        using (var next = new SqliteHistoryStore(finished))
        {
            await next.AddAsync(Entry("in the rebuilt file"), 0, _now);
        }

        SqliteConnection.ClearAllPools();
        var old = stoppedAfter == "old file moved" ? KeptPath(_now) : Database;
        File.WriteAllText(old, "what is left of the damaged file");

        using var store = new SqliteHistoryStore(Database);
        var load = await store.LoadAsync(0, _now);

        Assert.Equal("in the rebuilt file", Assert.Single(load.Entries).Text);
        Assert.Equal("what is left of the damaged file", File.ReadAllText(Assert.Single(KeptFiles())));
        Assert.False(File.Exists(finished));
    }

    [Fact]
    public async Task NothingIsEverMovedOverAnExistingFile()
    {
        string[] files =
        [
            Database,
            Database + ".rebuilt-" + Stamp(_now),
            KeptPath(_now),
        ];
        foreach (var file in files)
        {
            File.WriteAllText(file, Path.GetFileName(file));
        }

        using var store = new SqliteHistoryStore(Database);

        Assert.Equal(HistoryLoadStatus.Unavailable, (await store.LoadAsync(0, _now)).Status);
        Assert.All(files, file => Assert.Equal(Path.GetFileName(file), File.ReadAllText(file)));
    }

    [Theory]
    [InlineData("held by another program")]
    [InlineData("read-only and damaged")]
    public async Task ABusyOrReadOnlyFileIsNotSetAside(string state)
    {
        await SeedAsync();
        FileStream? holder = null;
        if (state == "read-only and damaged")
        {
            Damage("not a database");
            File.SetAttributes(Database, FileAttributes.ReadOnly);
        }
        else
        {
            holder = new FileStream(Database, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }

        using (holder)
        using (var store = new SqliteHistoryStore(Database))
        {
            Assert.NotEqual(HistoryLoadStatus.Loaded, (await store.LoadAsync(0, _now)).Status);
            Assert.False((await store.AddAsync(Entry("not saved"), 0, _now)).Succeeded);
        }

        Assert.Empty(KeptFiles());
        Assert.True(File.Exists(Database));
    }

    [Fact]
    public async Task DeletingAnEntryFromBeforeTheRepairRemovesTheKeptFileAndALaterOneLeavesIt()
    {
        var ids = await SeedAsync();
        Damage("date index page");
        using var store = new SqliteHistoryStore(Database);
        var after = Entry("dictated after the repair") with { CreatedAt = _now.AddMinutes(5) };
        await store.AddAsync(Entry("the save that finds the damage"), 0, _now);
        await PageAsync(store);
        await store.AddAsync(after, 0, _now);

        Assert.True((await store.DeleteAsync(after.Id)).Succeeded);
        Assert.Single(KeptFiles());

        Assert.True((await store.DeleteAsync(ids[5])).Succeeded);
        Assert.Empty(KeptFiles());
    }

    [Fact]
    public async Task DeleteAllHistoryRemovesTheKeptFiles()
    {
        await SeedAsync();
        Damage("date index page");
        using var store = new SqliteHistoryStore(Database);
        await PageAsync(store);
        Assert.Single(KeptFiles());

        Assert.True((await store.ClearAsync()).Succeeded);

        Assert.Empty(KeptFiles());
        Assert.False((await PageAsync(store)).HasKeptDamagedFile);
    }

    [Theory]
    [InlineData(0, 29, true)]
    [InlineData(0, 31, false)]
    [InlineData(90, 31, false)]
    [InlineData(7, 6, true)]
    [InlineData(7, 8, false)]
    public async Task AKeptFileLeavesAfterThirtyDaysOrAShorterKeepTime(int keepDays, int ageDays, bool stays)
    {
        var kept = WriteKeptFile(_now.AddDays(-ageDays));
        using var store = new SqliteHistoryStore(Database);

        var page = await store.QueryPageAsync(new HistoryPageQuery(keepDays, _now, 30));

        Assert.Equal(stays, File.Exists(kept));
        Assert.Equal(stays, page.HasKeptDamagedFile);
    }

    [Fact]
    public async Task AFourthRepairRemovesTheOldestKeptFile()
    {
        var oldest = WriteKeptFile(_now.AddDays(-3));
        WriteKeptFile(_now.AddDays(-2));
        WriteKeptFile(_now.AddDays(-1));
        await SeedAsync();
        Damage("date index page");

        using var store = new SqliteHistoryStore(Database);
        await PageAsync(store);

        Assert.Equal(3, KeptFiles().Count);
        Assert.False(File.Exists(oldest));
    }

    private string WriteKeptFile(DateTimeOffset setAside)
    {
        var path = KeptPath(setAside);
        File.WriteAllText(path, "set aside");
        return path;
    }

    // The names the store gives: a set-aside file says when it was set aside.
    private static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);

    private string KeptPath(DateTimeOffset setAside) => Path.Combine(_folder, $"history-damaged-{Stamp(setAside)}.db");

    [Fact]
    public async Task ARebuiltHistoryKeepsTheMarkOfACutTake()
    {
        var cut = Entry("cut off take") with { MicrophoneRemoved = true, LanguageCode = "en", SpokenLanguageCode = "de" };
        await SeedAsync(cut);
        Damage("id index");

        using var store = new SqliteHistoryStore(Database);
        Assert.True((await store.AddAsync(Entry("dictated after the damage"), 0, _now)).Succeeded);

        Assert.Equal(HistoryRepairNotice.Repaired, (await PageAsync(store)).RepairNotice);
        var kept = (await store.GetAsync(cut.Id))!;
        Assert.True(kept.MicrophoneRemoved);
        Assert.Equal("de", kept.SpokenLanguageCode);
    }

    private List<string> KeptFiles() => [.. Directory.EnumerateFiles(_folder, "history-damaged-*.db")];

    private DictationHistoryEntry Entry(string text) =>
        DictationHistoryEntry.Create(_now, text, "parakeet", wasPolished: false, wasDelivered: true);

    private Task<HistoryPageResult> PageAsync(SqliteHistoryStore store) =>
        store.QueryPageAsync(new HistoryPageQuery(0, _now, Entries + 10));

    private MeetingRecord Meeting(string title, MeetingLifecycleState state) =>
        MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), _now, FinalAsrEngine.Parakeet, title) with
        {
            State = state,
            TranscriptText = $"Transcript of the meeting that {title}.",
        };

    // Long enough texts that the table, its indexes and the search copy each spread over several pages.
    private async Task<List<Guid>> SeedAsync(params DictationHistoryEntry[] alsoSave)
    {
        var ids = new List<Guid>();
        using (var store = new SqliteHistoryStore(Database))
        {
            foreach (var entry in alsoSave)
            {
                Assert.True((await store.AddAsync(entry, 0, _now)).Succeeded);
            }

            var filler = string.Join(' ', Enumerable.Repeat("plans for the week ahead", 14));
            for (var i = 0; i < Entries - alsoSave.Length; i++)
            {
                var entry = Entry($"Entry {i:000} {filler}") with { CreatedAt = _now.AddMinutes(i - Entries) };
                Assert.True((await store.AddAsync(entry, 0, _now)).Succeeded);
                ids.Add(entry.Id);
            }
        }

        SqliteConnection.ClearAllPools();
        return ids;
    }

    private void Damage(string kind)
    {
        var bytes = File.ReadAllBytes(Database);
        var pageSize = (bytes[16] << 8) | bytes[17];
        void Zero(int page) => Array.Clear(bytes, (page - 1) * pageSize, pageSize);
        switch (kind)
        {
            case "entry page":
                Zero(Middle(Leaves(bytes, pageSize, RootPage("history_entries"))));
                break;
            case "entry table root":
                Zero(RootPage("history_entries"));
                break;
            case "date index page":
                Zero(Middle(Leaves(bytes, pageSize, RootPage("ix_history_created"))));
                break;
            case "id index":
                Zero(RootPage("sqlite_autoindex_history_entries_1"));
                break;
            case "search page":
                Zero(RootPage("history_fts_data"));
                break;
            case "cut in half":
                bytes = bytes[..(bytes.Length / 2)];
                break;
            default:
                bytes = "This is a text file, not a database. "u8.ToArray();
                break;
        }

        SqliteConnection.ClearAllPools();
        File.WriteAllBytes(Database, bytes);

        static int Middle(List<int> pages) => pages[pages.Count / 2];
    }

    private void Execute(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={Database};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private int RootPage(string name)
    {
        using var connection = new SqliteConnection($"Data Source={Database};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT rootpage FROM sqlite_master WHERE name = $name;";
        command.Parameters.AddWithValue("$name", name);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // The leaf pages of one b-tree, left to right. An interior page names a child in the first four bytes of each cell.
    private static List<int> Leaves(byte[] bytes, int pageSize, int root)
    {
        int Number(int at) => (bytes[at] << 24) | (bytes[at + 1] << 16) | (bytes[at + 2] << 8) | bytes[at + 3];
        var leaves = new List<int>();
        var header = (root - 1) * pageSize;
        if (bytes[header] is 0x0D or 0x0A)
        {
            leaves.Add(root);
            return leaves;
        }

        var cells = (bytes[header + 3] << 8) | bytes[header + 4];
        for (var i = 0; i < cells; i++)
        {
            var cell = header + ((bytes[header + 12 + (i * 2)] << 8) | bytes[header + 13 + (i * 2)]);
            leaves.AddRange(Leaves(bytes, pageSize, Number(cell)));
        }

        leaves.AddRange(Leaves(bytes, pageSize, Number(header + 8)));
        return leaves;
    }
}
