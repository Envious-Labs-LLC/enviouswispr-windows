using EnviousWispr.Audio;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Meetings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The meeting page's boxes as they pass from meeting to meeting (#644).</summary>
public sealed class MeetingPageEditsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"ew-644-{Guid.NewGuid():N}");
    private readonly List<(Guid Id, string Text)> _written = [];
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public async Task TypingIsSavedOnlyToTheMeetingThatWasDrawn()
    {
        var edits = Recording();
        edits.Show(_a, "A", "alpha");
        edits.Clear(); // the next meeting is loading

        Assert.Equal(MeetingPageSave.Nothing, await edits.SaveNotesAsync("alpha and more"));
        Assert.Equal(MeetingPageSave.Nothing, await edits.SaveTitleAsync("A"));

        edits.Show(_b, "B", "bravo");
        await edits.SaveNotesAsync("bravo and more");
        Assert.Equal((_b, "bravo and more"), Assert.Single(_written));
    }

    [Fact]
    public void ARedrawTakesSavedTextOnlyWhereNothingWasTyped()
    {
        var edits = Recording();
        edits.Show(_a, "A", "one\ntwo");

        Assert.False(edits.NotesTyped("one\rtwo")); // the box's own line ends are not typing
        Assert.Equal("saved since", edits.TakeSavedNotes("one\rtwo", "saved since"));
        Assert.Null(edits.TakeSavedTitle("half typed", "A"));
        Assert.Null(edits.TakeSavedNotes("saved since and typed", "saved since"));
    }

    [Fact]
    public async Task ARenameTakenBackWhileItIsStillBeingWrittenIsWrittenBack()
    {
        TaskCompletionSource<bool>[] disk = [new(), new(), new()];
        var edits = new MeetingPageEdits(
            (id, title) =>
            {
                _written.Add((id, title));
                return disk[_written.Count - 1].Task;
            },
            (_, _) => Task.FromResult(true));
        edits.Show(_a, "A", "alpha");

        var first = edits.SaveTitleAsync("B");
        Assert.Null(edits.TakeSavedTitle("A", "A")); // taken back in the box
        var second = edits.SaveTitleAsync("A");
        disk[0].SetResult(true);
        disk[1].SetResult(false);
        disk[2].SetResult(true);
        Assert.Equal([MeetingPageSave.Saved, MeetingPageSave.Refused], await Task.WhenAll(first, second));

        await edits.SaveTitleAsync("A"); // the disk has B, so this is written again
        Assert.Equal(["B", "A", "A"], _written.Select(write => write.Text));
    }

    [Fact]
    public async Task AWriteTheDiskRefusesIsKeptAndWrittenLater()
    {
        using var store = new MeetingStore(_directory);
        var record = await SavedMeetingAsync(store, _a, "old");
        var recordFile = Path.Combine(store.GetMeetingDirectory(_a), MeetingStore.RecordFileName);
        var edits = new MeetingPageEdits(
            async (_, title) =>
            {
                await store.SaveRecordAsync(record with { Title = title });
                return true;
            },
            async (id, notes) => await store.SaveNotesAsync(id, notes) > 0);
        edits.Show(_a, string.Empty, "old");

        File.SetAttributes(recordFile, FileAttributes.ReadOnly);
        using (HoldNotes(store, _a))
        {
            Assert.Equal(MeetingPageSave.Refused, await edits.SaveNotesAsync("typed"));
            Assert.Equal(MeetingPageSave.Refused, await edits.SaveTitleAsync("Named"));
        }

        File.SetAttributes(recordFile, FileAttributes.Normal);
        edits.Show(_b, "B", "bravo");
        edits.Show(_a, string.Empty, notes: null); // still unreadable
        Assert.Equal(MeetingPageSave.Refused, await edits.SaveNotesAsync(string.Empty)); // no summary or export yet
        Assert.Equal("typed", edits.TakeSavedNotes(string.Empty, "old"));
        edits.Show(_b, "B", "bravo");
        Assert.Equal(("Named", "typed"), edits.Show(_a, string.Empty, "old"));
        edits.Show(_b, "B", "bravo");
        await edits.SaveEverythingAsync("B", "bravo"); // the app is leaving

        Assert.Equal("typed", await store.LoadNotesAsync(_a));
        Assert.Equal("Named", (await store.TryGetAsync(_a))!.Title);
    }

    [Fact]
    public async Task NotesThatCannotBeReadAreNotShownAsEmpty()
    {
        using var store = new MeetingStore(_directory);
        await SavedMeetingAsync(store, _a, "kept");
        var summaries = new MeetingSummaryService(store, () => new MeetingPreferences(PolishProvider.OpenAI), _ => null,
            (_, _, _, _, _) => Task.CompletedTask);
        using (HoldNotes(store, _a))
        {
            await Assert.ThrowsAnyAsync<Exception>(() => store.LoadNotesAsync(_a));
            var outcome = await summaries.GenerateSummaryAsync(_a);
            Assert.Equal(MeetingSummaryFailureReason.NotesUnreadable, outcome.FailureReason);

            var exporter = new MeetingExportService(store, new WasapiMeetingRecorder());
            var export = await exporter.ExportAsync(_a, MeetingExportFormat.Markdown, Path.Combine(_directory, "out.md"));
            Assert.Equal("Your notes could not be read, so nothing was exported.", export.ErrorMessage);
        }

        Assert.Equal(string.Empty, await store.LoadNotesAsync(Guid.NewGuid()));
        var edits = Recording();
        Assert.Equal(("A", string.Empty), edits.Show(_a, "A", notes: null));
        Assert.Equal(MeetingPageSave.Nothing, await edits.SaveNotesAsync("one letter"));
    }

    private static async Task<MeetingRecord> SavedMeetingAsync(MeetingStore store, Guid id, string notes)
    {
        var record = MeetingRecord.CreateNew(id, Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet);
        await store.SaveRecordAsync(record);
        await store.SaveNotesAsync(id, notes);
        return (await store.TryGetAsync(id))!;
    }

    private static FileStream HoldNotes(MeetingStore store, Guid id) => File.Open(
        Path.Combine(store.GetMeetingDirectory(id), MeetingStore.NotesFileName), FileMode.Open, FileAccess.Read, FileShare.None);

    private MeetingPageEdits Recording()
    {
        Task<bool> Write(Guid id, string text)
        {
            _written.Add((id, text));
            return Task.FromResult(true);
        }

        return new MeetingPageEdits(Write, Write);
    }
}
