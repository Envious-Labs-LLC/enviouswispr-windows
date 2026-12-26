using EnviousWispr.Core.History;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.History;

namespace EnviousWispr.Architecture.Tests;

public sealed class HistoryDeleteCopyTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(3, 0, "Delete 3 selected dictations?", "from local history", "Delete 3 dictations", "3 dictations deleted.")]
    [InlineData(1, 0, "Delete 1 selected dictation?", "from local history", "Delete dictation", "1 dictation deleted.")]
    [InlineData(3, 3, "Delete 3 meetings?", "notes, and summaries of these meetings", "Delete 3 meetings", "3 meetings deleted.")]
    [InlineData(1, 1, "Delete this meeting?", "meeting audio, transcript, notes, and summary", "Delete meeting", "1 meeting deleted.")]
    [InlineData(5, 2, "Delete 5 selected items?", "including 2 meetings with their audio, notes, and summaries", "Delete 5 items", "5 items deleted.")]
    [InlineData(2, 1, "Delete 2 selected items?", "including 1 meeting with its audio, notes, and summary", "Delete 2 items", "2 items deleted.")]
    public void DeletingASelectionSaysWhenMeetingsGoWithIt(
        int entries,
        int meetings,
        string title,
        string body,
        string confirm,
        string deleted)
    {
        var question = HistoryDeleteCopy.Selected(entries, meetings);

        Assert.Equal(title, question.Title);
        Assert.Contains(body, question.Body, StringComparison.Ordinal);
        Assert.Equal(confirm, question.Confirm);
        Assert.Equal(deleted, HistoryDeleteCopy.Deleted(entries, meetings));
    }

    [Theory]
    [InlineData(0, "This permanently removes every locally saved transcript. Settings, dictionary entries, and snippets are not affected.")]
    [InlineData(1, "This permanently removes every saved transcript, including 1 meeting with its audio, notes, and summary. Settings, dictionary entries, and snippets are not affected.")]
    [InlineData(3, "This permanently removes every saved transcript, including 3 meetings with their audio, notes, and summaries. Settings, dictionary entries, and snippets are not affected.")]
    public void DeletingAllHistoryNamesTheMeetings(int meetings, string body)
    {
        var question = HistoryDeleteCopy.All(meetings);

        Assert.Equal("Delete all history?", question.Title);
        Assert.Equal(body, question.Body);
        Assert.Equal("Delete all", question.Confirm);
    }

    [Fact]
    public async Task TheMeetingCountCoversAllOfHistoryOrJustTheSelection()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new SqliteHistoryStore(Path.Combine(directory, "history.db"));
            var dictation = DictationHistoryEntry.Create(Now, "dictation", "parakeet", false, true);
            var recent = DictationHistoryEntry.Create(Now, "recent meeting", "parakeet", false, false, meetingId: Guid.NewGuid());
            // Older than the keep time: it is still there, so it still counts.
            var old = DictationHistoryEntry.Create(Now.AddDays(-45), "old meeting", "parakeet", false, false, meetingId: Guid.NewGuid());
            foreach (var entry in new[] { dictation, recent, old })
            {
                Assert.True((await store.AddAsync(entry, 30, Now)).Succeeded);
            }

            var presenter = new HistoryPresenter(
                store,
                new FakeRecoveryStore(),
                () => new HistoryPreferences(IsEnabled: true, RetentionDays: 30),
                new FrozenClock(Now));

            Assert.Equal(2, await presenter.CountMeetingsAsync());
            Assert.Equal(1, await presenter.CountMeetingsAsync([dictation.Id, old.Id]));
            Assert.Equal(0, await presenter.CountMeetingsAsync([dictation.Id]));
        });
    }

    private sealed class FrozenClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
