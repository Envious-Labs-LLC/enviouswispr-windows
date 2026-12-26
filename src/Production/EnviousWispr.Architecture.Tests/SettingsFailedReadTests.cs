using EnviousWispr.Core.History;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.History;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A start on which a saved file cannot be read removes nothing the person had (#647).</summary>
public sealed class SettingsFailedReadTests
{
    private static readonly byte[] Damaged = "{broken"u8.ToArray();

    [Theory]
    [InlineData("damaged")]
    [InlineData("newer")]
    [InlineData("locked")]
    public async Task AFailedReadKeepsOldHistoryAndReportsNothing(string failure) =>
        await WithFailedReadAsync(failure, async (directory, _, loaded) =>
        {
            // History is read with the loaded keep time, and a read deletes what is older than it.
            var now = DateTimeOffset.UtcNow;
            using var history = new SqliteHistoryStore(Path.Combine(directory, "history.db"));
            var old = DictationHistoryEntry.Create(now.AddDays(-40), "an old dictation", "parakeet", false, true);
            Assert.True((await history.AddAsync(old, 0, now)).Succeeded);

            Assert.Single((await history.LoadAsync(loaded.Settings.Preferences.History.RetentionDays, now)).Entries);
            Assert.False(loaded.Settings.Observability!.ShareAnonymousTelemetry);
            Assert.False(loaded.Settings.Observability.SendCrashReports);
        });

    [Fact]
    public async Task ADamagedSettingsFileKeepsTheWordsAndIsKeptAside() =>
        await WithFailedReadAsync("damaged", async (directory, store, loaded) =>
        {
            // The app writes a replacement at once, and the next update writes again.
            await store.ResetAsync(loaded.Settings);
            await store.ResetAsync(loaded.Settings);

            Assert.Equal("Wispr", Assert.Single(loaded.Settings.UserData.CustomWords).Replacement);
            Assert.Contains(
                Directory.GetFiles(directory, "settings.json*"),
                file => File.ReadAllBytes(file).SequenceEqual(Damaged));
        });

    [Theory]
    [InlineData("newer")]
    [InlineData("locked")]
    public async Task NothingIsWrittenOverFilesThatWereNotRead(string failure) =>
        await WithFailedReadAsync(failure, async (directory, store, loaded) =>
        {
            var before = ReadBoth(directory);

            await Assert.ThrowsAsync<IOException>(() => store.SaveAsync(loaded.Settings));
            await Assert.ThrowsAsync<IOException>(() => store.ResetAsync(loaded.Settings));

            Assert.Equal(before, ReadBoth(directory));
        });

    [Fact]
    public async Task ADamagedWordsFileKeepsTheSettings() =>
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var store = await SaveProfileAsync(directory);
            await File.WriteAllBytesAsync(Path.Combine(directory, "user-data.json"), Damaged);

            var loaded = await store.LoadAsync();

            Assert.Equal(SettingsLoadStatus.Invalid, loaded.Status);
            Assert.Equal(7, loaded.Settings.Preferences.History.RetentionDays);
        });

    private static (string Settings, string Words) ReadBoth(string directory) =>
        (File.ReadAllText(Path.Combine(directory, "settings.json")),
            File.ReadAllText(Path.Combine(directory, "user-data.json")));

    private static async Task<JsonSettingsStore> SaveProfileAsync(string directory)
    {
        var path = Path.Combine(directory, "settings.json");
        var userDataPath = Path.Combine(directory, "user-data.json");
        await new JsonSettingsStore(path, userDataPath).SaveAsync(AppSettings.Default with
        {
            HasCompletedOnboarding = true,
            Preferences = UserPreferences.Default with { History = new HistoryPreferences(true, 7) },
            UserData = new ReusableUserData(
                [new CustomWordEntry("whisper", "Wispr")], [], hasSeededStarterSnippets: true),
        });
        return new JsonSettingsStore(path, userDataPath);
    }

    private static Task WithFailedReadAsync(
        string failure,
        Func<string, JsonSettingsStore, SettingsLoadResult, Task> then) =>
        JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var store = await SaveProfileAsync(directory);
            var path = Path.Combine(directory, "settings.json");
            if (failure != "locked")
            {
                await File.WriteAllBytesAsync(path, failure == "newer" ? "{\"schemaVersion\":999}"u8.ToArray() : Damaged);
            }

            SettingsLoadResult loaded;
            using (failure == "locked" ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None) : null)
            {
                loaded = await store.LoadAsync();
            }

            await then(directory, store, loaded);
        });
}
