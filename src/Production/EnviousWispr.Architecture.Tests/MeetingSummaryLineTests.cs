using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Services.Meetings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The name and the one line a summary answer starts with, and where the line is kept. Ref: #907.</summary>
public sealed class MeetingSummaryLineTests
{
    [Theory]
    [InlineData("Title: Therapy with Edward\nSubtitle: We planned the week.\n\n## Overview\nPlan.",
        "Therapy with Edward", "We planned the week.", "## Overview\nPlan.")]
    [InlineData("# Title: \"Launch review.\"\r\n\r\n**Subtitle:** «The launch moves to Tuesday.»\r\n## Overview\r\nMoved.",
        "Launch review", "The launch moves to Tuesday.", "## Overview\nMoved.")]
    [InlineData("- **Meeting Title: Budget**\nSubheader - Costs: held:\nBody", "Budget", "Costs: held", "Body")]
    [InlineData("Subtitle: Only a line.\nBody", null, "Only a line.", "Body")]
    // Neither label: nothing is taken off, even where the first sentence has a colon.
    [InlineData("We agreed on one thing: ship Tuesday.\n\n## Overview\nTitle: of the book.",
        null, null, "We agreed on one thing: ship Tuesday.\n\n## Overview\nTitle: of the book.")]
    [InlineData("## Overview\nSubtitle: later lines stay.", null, null, "## Overview\nSubtitle: later lines stay.")]
    // A second line of the same kind is the summary's own.
    [InlineData("Title: One\nTitle: Two\nBody", "One", null, "Title: Two\nBody")]
    // Bold marks around a label or its words are the model's, not the meeting's.
    [InlineData("**Title:** **Launch**\nSubtitle: **The launch moves.**\nBody", "Launch", "The launch moves.", "Body")]
    [InlineData("Subtitle: **Friday** is **out**\nBody", null, "**Friday** is **out**", "Body")]
    // Seen from a real model: the name it made out of the transcript's label for the other side.
    [InlineData("Title: Call with Call audio\nSubtitle: Budget goes out today.\nBody", null, "Budget goes out today.", "Body")]
    [InlineData("**Subtitle: The **launch** moves.**\nBody", null, "The **launch** moves.", "Body")]
    public void AnAnswersNameAndLineAreTakenOffTheSummary(string answer, string? title, string? line, string summary) =>
        Assert.Equal(new MeetingSummaryAnswer(title, line, summary), MeetingSummaryAnswer.Parse(answer));

    [Fact]
    public void AnAnswersNameOrLineThatIsTooLongIsDroppedWithItsLabel()
    {
        var atTheLimit = new string('a', MeetingSummaryAnswer.MaxSubtitleLength);

        Assert.Equal(atTheLimit, MeetingSummaryAnswer.Parse($"Subtitle: {atTheLimit}\nBody").Subtitle);
        Assert.Equal(
            new MeetingSummaryAnswer(null, null, "Body"),
            MeetingSummaryAnswer.Parse(
                $"Title: {new string('t', MeetingSummaryAnswer.MaxTitleLength + 1)}\nSubtitle: {atTheLimit}a\nBody"));
    }

    [Fact]
    public async Task ALineIsShownOnlyWithTheSummaryItWasWrittenWith()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new MeetingStore(directory);
            var record = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet);
            await store.SaveRecordAsync(record);
            Assert.Null(await store.LoadSummaryLineAsync(record.Id));

            await store.SaveSummaryAsync(record.Id, "## Overview\r\nPlan.\r\n");
            Assert.True(await store.SaveSummaryLineAsync(record.Id, "We planned.", "## Overview\nPlan."));
            Assert.Equal("We planned.", await store.LoadSummaryLineAsync(record.Id));

            // The summary changed afterwards: the line no longer says what it says.
            await store.SaveSummaryAsync(record.Id, "## Overview\nAnother plan.");
            Assert.Null(await store.LoadSummaryLineAsync(record.Id));

            // A summary that is not the saved one, as after a write that failed, gets no line.
            await store.SaveSummaryLineAsync(record.Id, "Never written.", "## Overview\nNot on the disk.");
            await store.SaveSummaryAsync(record.Id, "## Overview\nNot on the disk.");
            Assert.Null(await store.LoadSummaryLineAsync(record.Id));

            // Its file held by something else costs the line, never the summary or the app.
            Assert.True(await store.SaveSummaryLineAsync(record.Id, "First.", "## Overview\nNot on the disk."));
            var file = Path.Combine(store.GetMeetingDirectory(record.Id), MeetingStore.SummaryLineFileName);
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.True(await store.SaveSummaryLineAsync(record.Id, "Second.", "## Overview\nNot on the disk."));
            }
        });
    }
}
