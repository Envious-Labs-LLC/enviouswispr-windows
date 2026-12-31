using EnviousWispr.Core.History;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.History;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A start on which a saved file cannot be read removes nothing the person had (#647).</summary>
public sealed class SettingsFailedReadTests
{
    private static readonly byte[] Damaged = "{broken"u8.ToArray();

    // What a run starts on when the settings were not read: History kept until deleted, nothing sent, no setup.
    internal static AppSettings UnreadDefaults { get; } = AppSettings.Default with
    {
        HasCompletedOnboarding = true,
        Preferences = UserPreferences.Default with { History = new HistoryPreferences(true, 0) },
        Observability = new ObservabilityPreferences(true, 90, false, false),
    };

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
            // The app writes a replacement at once, and the next upgrade writes again.
            await store.SaveAsync(loaded.Settings);
            await store.ResetAsync(loaded.Settings);

            Assert.Equal("Wispr", Assert.Single(loaded.Settings.UserData.CustomWords).Replacement);
            Assert.Equal(Damaged, await File.ReadAllBytesAsync(loaded.DamagedSettingsCopy!));
            var notice = SavedFilesCopy.AtStart(loaded)!.Value.Message;
            Assert.Contains("Your words were kept. History is on", notice, StringComparison.Ordinal);
            Assert.Contains(Path.GetFileName(loaded.DamagedSettingsCopy!), notice, StringComparison.Ordinal);
        });

    [Fact]
    public async Task ADamagedSettingsFileIsNotCopiedWhileTheWordsCannotBeRead() =>
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var store = await SaveProfileAsync(directory);
            await File.WriteAllBytesAsync(Path.Combine(directory, "settings.json"), Damaged);
            using var held = new FileStream(Path.Combine(directory, "user-data.json"), FileMode.Open, FileAccess.Read, FileShare.None);

            Assert.Equal(SettingsLoadStatus.Unavailable, (await store.LoadAsync()).Status);
            Assert.Empty(Directory.GetFiles(directory, "*.damaged-*"));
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
            Assert.Equal(Damaged, await File.ReadAllBytesAsync(loaded.DamagedWordsCopy!));
            Assert.StartsWith("Your saved words file was damaged", SavedFilesCopy.AtStart(loaded)!.Value.Message, StringComparison.Ordinal);
        });

    [Theory]
    [InlineData(SettingsLoadStatus.Loaded)]
    [InlineData(SettingsLoadStatus.Migrated)]
    [InlineData(SettingsLoadStatus.Missing)]
    public void AStartThatRecoveredNothingSaysNothing(SettingsLoadStatus status) =>
        Assert.Null(SavedFilesCopy.AtStart(new SettingsLoadResult(AppSettings.Default, status)));

    [Fact]
    public async Task AFileHeldForAMomentIsReadOnTheNextTry() =>
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            await SaveProfileAsync(directory);
            var path = Path.Combine(directory, "settings.json");
            var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            var store = new JsonSettingsStore(path, Path.Combine(directory, "user-data.json"), (_, _) =>
            {
                held.Dispose();
                return Task.CompletedTask;
            });

            Assert.Equal(SettingsLoadStatus.Loaded, (await store.LoadAsync()).Status);
        });

    [Theory]
    [InlineData("settings.json")]
    [InlineData("user-data.json")]
    public async Task AFileHeldForAMomentIsSavedOnTheNextTry(string heldFile) =>
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            await SaveProfileAsync(directory);
            var path = Path.Combine(directory, "settings.json");
            FileStream? held = null;
            var store = new JsonSettingsStore(path, Path.Combine(directory, "user-data.json"), (_, _) =>
            {
                held?.Dispose();
                return Task.CompletedTask;
            });
            var loaded = (await store.LoadAsync()).Settings;
            var changed = loaded with
            {
                Preferences = loaded.Preferences with
                {
                    History = loaded.Preferences.History with { IsEnabled = !loaded.Preferences.History.IsEnabled },
                },
                UserData = loaded.UserData.WithCustomWords([new CustomWordEntry("envious", "Envious")]),
            };
            held = new FileStream(Path.Combine(directory, heldFile), FileMode.Open, FileAccess.Read, FileShare.Read);

            await store.SaveAsync(changed);

            var saved = (await store.LoadAsync()).Settings;
            Assert.Equal(changed.Preferences.History.IsEnabled, saved.Preferences.History.IsEnabled);
            Assert.Equal(changed.UserData, saved.UserData);
        });

    [Fact]
    public async Task OnlyAFewDamagedCopiesAreKept() =>
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var store = await SaveProfileAsync(directory);
            await File.WriteAllBytesAsync(Path.Combine(directory, "settings.json"), Damaged);
            foreach (var day in Enumerable.Range(1, 5))
            {
                await File.WriteAllTextAsync(Path.Combine(directory, $"settings.damaged-2020010{day}-000000-000.json"), "old");
            }

            var copy = (await store.LoadAsync()).DamagedSettingsCopy!;

            var kept = Directory.GetFiles(directory, "settings.damaged-*");
            Assert.Equal(3, kept.Length);
            Assert.Contains(copy, kept);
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
        // The waits between reads are skipped, so a held file is given up on at once.
        return new JsonSettingsStore(path, userDataPath, (_, _) => Task.CompletedTask);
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
