using System.Text;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Meetings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Ticking a meeting's action items changes that one mark and nothing else. Ref: #911.</summary>
public sealed class MeetingActionItemTests
{
    private const string Summary =
        "## Decisions\r\n- Ship.\r\n## Action items\r\n- Order seeds\r\n  - [X] Order seeds\r\n- [ ] **Anna:** book the shed\r\n## Later\r\n- Rest.";

    [Fact]
    public void TheItemsOnTheScreenAreTheOnesTheNotesAppsCallTasks()
    {
        var lines = MeetingSummaryMarkup.Read(Summary).Sections.SelectMany(section => section.Lines).ToArray();

        Assert.Equal(
            [null, new MeetingActionItem(3, false), new MeetingActionItem(4, true), new MeetingActionItem(5, false), null],
            lines.Select(line => line.Item));
        Assert.Equal([0, 0, 1, 0, 0], lines.Select(line => line.Depth));
        Assert.DoesNotContain(lines.SelectMany(line => line.Runs), run => run.Text.Contains('['));
    }

    [Theory]
    // A marked line: one character. Of two items with the same words, only the line asked for.
    [InlineData(5, true, "- [ ] **Anna:**", "- [x] **Anna:**")]
    [InlineData(4, false, "  - [X] Order", "  - [ ] Order")]
    // A plain one: the mark is put in, and nothing else moves.
    [InlineData(3, true, "\r\n- Order seeds", "\r\n- [x] Order seeds")]
    public void ATickChangesItsOwnMarkOnly(int line, bool done, string before, string after)
    {
        var ticked = MeetingActionItems.Set(Summary, line, done);

        Assert.Equal(Summary.Replace(before, after, StringComparison.Ordinal), ticked);
        Assert.Equal(MeetingActionItems.WithoutMarks(Summary), MeetingActionItems.WithoutMarks(ticked!));
    }

    [Fact]
    public Task ATickIsSavedOnlyOnTheSummaryThePersonSaw() => WithMeetingAsync(async (store, id, file) =>
    {
        // A line added above moved every item down: nothing is written on the line the screen named.
        var moved = "New first line.\r\n" + Summary;
        await store.SaveSummaryAsync(id, moved);
        Assert.Null(await store.SetActionItemAsync(id, Summary, 3, true));
        Assert.Equal(moved, await store.LoadSummaryAsync(id));

        // A mark somebody added in an editor stays in front of the text.
        File.WriteAllText(file, Summary, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var ticked = await store.SetActionItemAsync(id, await store.LoadSummaryAsync(id), 5, true);
        Assert.Equal([.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(ticked!)], File.ReadAllBytes(file));

        // Saved as UTF-16 by an editor: the page shows it, so it can be ticked, and stays UTF-16.
        File.WriteAllText(file, Summary, Encoding.Unicode);
        ticked = await store.SetActionItemAsync(id, await store.LoadSummaryAsync(id), 5, true);
        Assert.Equal([.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes(ticked!)], File.ReadAllBytes(file));
    });

    [Fact]
    public Task AWriteThatFailsChangesNothingAndSaysSo() => WithMeetingAsync(async (store, id, file) =>
    {
        File.SetAttributes(file, FileAttributes.ReadOnly);
        try
        {
            await Assert.ThrowsAnyAsync<UnauthorizedAccessException>(() => store.SetActionItemAsync(id, Summary, 3, true));
            Assert.Equal(Summary, File.ReadAllText(file));
        }
        finally
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
    });

    [Fact]
    public Task TheMeetingsOneLineStaysThroughTicks() => WithMeetingAsync(async (store, id, _) =>
    {
        await store.SaveSummaryLineAsync(id, "We planned.", Summary);
        var ticked = await store.SetActionItemAsync(id, Summary, 3, true);
        ticked = await store.SetActionItemAsync(id, ticked!, 4, false);
        Assert.Equal("We planned.", await store.LoadSummaryLineAsync(id));

        await store.SaveSummaryAsync(id, ticked!.Replace("seeds", "soil", StringComparison.Ordinal));
        Assert.Null(await store.LoadSummaryLineAsync(id));

        // A line kept before ticks existed was kept by the text as written, marks and all.
        await store.SaveSummaryAsync(id, Summary);
        var old = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(Summary.ReplaceLineEndings("\n"))));
        File.WriteAllText(
            Path.Combine(store.GetMeetingDirectory(id), MeetingStore.SummaryLineFileName),
            $$"""{"text":"Kept before.","summaryHash":"{{old}}"}""");
        Assert.Equal("Kept before.", await store.LoadSummaryLineAsync(id));

        // It is still there after the first tick, which changes a mark the old fingerprint counted.
        Assert.NotNull(await store.SetActionItemAsync(id, Summary, 3, true));
        Assert.Equal("Kept before.", await store.LoadSummaryLineAsync(id));
    });

    [Fact]
    public Task WritingAgainWhileTickingLosesNeitherTheTickNorTheNewWords() => WithMeetingAsync(async (store, id, _) =>
    {
        var answers = new TaskCompletionSource<PromptCompletionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new MeetingSummaryService(
            store, () => new MeetingPreferences(PolishProvider.Ollama, "qwen3:4b"),
            _ => new Held(answers.Task), (_, _, _, _, _) => Task.CompletedTask);
        await store.UpdateAsync(id, record => record with { TranscriptText = "We planned the garden." });

        // Ticked while the new one is written: the tick is kept, and the new words wait for a choice.
        var writing = service.GenerateSummaryAsync(id);
        var ticked = await store.SetActionItemAsync(id, Summary, 3, true);
        answers.SetResult(new PromptCompletionResult(PromptCompletionStatus.Succeeded, "## Overview\nNew words."));
        await writing;
        Assert.Equal(ticked, await store.LoadSummaryAsync(id));
        Assert.Equal("## Overview\nNew words.", (await store.LoadSummaryCandidateAsync(id))!.ProposedSummary);

        // Replaced before the tick lands: the tick is refused, which the page says, and the new words stay.
        Assert.True(await service.AcceptCandidateAsync(id));
        Assert.Null(await store.SetActionItemAsync(id, ticked!, 3, false));
        Assert.Equal("## Overview\nNew words.", await store.LoadSummaryAsync(id));
    });

    private static Task WithMeetingAsync(Func<MeetingStore, Guid, string, Task> test) =>
        JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new MeetingStore(directory);
            var record = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet);
            await store.SaveRecordAsync(record);
            await store.SaveSummaryAsync(record.Id, Summary);
            await test(store, record.Id, Path.Combine(store.GetMeetingDirectory(record.Id), MeetingStore.SummaryFileName));
        });

    private sealed class Held(Task<PromptCompletionResult> answer) : IPromptCompletionProvider
    {
        public string ProviderId => "held";

        public Task<PromptCompletionResult> CompletePromptAsync(
            string systemPrompt, string userMessage, CancellationToken cancellationToken = default) => answer;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
