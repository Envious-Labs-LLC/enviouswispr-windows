using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.Presentation;
using EnviousWispr.Services.History;

namespace EnviousWispr.Architecture.Tests;

[Collection("AppLanguage")]
public sealed class HistoryLanguageSearchTests
{
    [Fact]
    public async Task HistoryFindsALanguageByTheNameItsCardShows()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new SqliteHistoryStore(Path.Combine(directory, "history.db"));
            var now = DateTimeOffset.UtcNow;
            var chinese = DictationHistoryEntry.Create(now, "ni hao", "parakeet", false, false, languageCode: "zh");
            var english = DictationHistoryEntry.Create(now, "hello", "parakeet", false, false, languageCode: "en");
            Assert.True((await store.AddAsync(chinese, 30, now)).Succeeded);
            Assert.True((await store.AddAsync(english, 30, now)).Succeeded);

            async Task<Guid[]> Found(string words) =>
                (await store.QueryPageAsync(new HistoryPageQuery(30, now, 30, words))).Entries.Select(entry => entry.Id).ToArray();

            Assert.Empty(await Found("Chinois"));
            Loc.Use("fr");
            try
            {
                // Long enough for the search index, which holds the English name only.
                Assert.Equal([chinese.Id], await Found("Chinois"));
                Assert.Equal([chinese.Id], await Found("Chinese"));
                Assert.Equal([chinese.Id], HistoryPresenter.Filter([chinese, english], "Chinois").Select(entry => entry.Id));
            }
            finally
            {
                Loc.Use("en");
            }
        });
    }
}
