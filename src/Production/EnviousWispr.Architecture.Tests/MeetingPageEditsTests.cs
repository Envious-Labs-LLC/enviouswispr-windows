using EnviousWispr.Audio;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Meetings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The meeting page's title and notes boxes as they pass from meeting to meeting (#644).</summary>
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
        edits.Show(_a, "A");
        edits.Clear(); // the next meeting is loading
        Assert.Equal(MeetingPageSave.Nothing, await edits.SaveTitleAsync("A and more"));

        edits.Show(_b, "B");
        await edits.SaveTitleAsync("B and more");
        Assert.Equal((_b, "B and more"), Assert.Single(_written));

        _written.Clear();
        var notes = NotesOn(new() { [_a] = "alpha", [_b] = "bravo" });
        var box = "alpha";
        var first = await notes.OpenAsync(_a);
        first.Take(null);
        first.BoxText = () => box;
        first.Dispose(); // the next meeting is loading
        using var second = await notes.OpenAsync(_b);
        box = second.Take(null);
        second.BoxText = () => box;
        box = "bravo and more";
        first.Type(box); // the old editor hears the box once more
        Assert.Equal(MeetingPageSave.Nothing, await notes.FlushAsync(_a));
        Assert.Equal(MeetingPageSave.Saved, await notes.FlushAsync(_b));
        Assert.Equal((_b, "bravo and more"), Assert.Single(_written));
    }

    [Fact]
    public async Task ARedrawTakesSavedTextOnlyWhereNothingWasTyped()
    {
        var edits = Recording();
        edits.Show(_a, "A");
        Assert.Null(edits.TakeSavedTitle("half typed", "A"));
        Assert.Equal("saved since", edits.TakeSavedTitle("A", "saved since"));

        // Notes that are only opened and closed are not written, whatever line ends the box or the disk has.
        var notes = NotesOn(new() { [_a] = "one\r\ntwo" });
        var page = await notes.OpenAsync(_a);
        Assert.Equal("one\ntwo", page.Take(null));
        page.BoxText = () => "one\rtwo";
        page.Type("one\rtwo");
        Assert.Equal(MeetingNotesStatus.Ready, page.Status);
        Assert.Equal(MeetingPageSave.Nothing, await notes.FlushAsync(_a));
        page.Dispose();
        Assert.True(await notes.FlushAllAsync());
        Assert.Empty(_written);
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
            });
        edits.Show(_a, "A");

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
            });
        var notes = Notes(store);
        edits.Show(_a, string.Empty);
        var page = await notes.OpenAsync(_a);
        Assert.Equal("old", page.Take(null));

        File.SetAttributes(recordFile, FileAttributes.ReadOnly);
        using (HoldNotes(store, _a))
        {
            page.Type("typed");
            Assert.Equal(MeetingPageSave.Refused, await notes.FlushAsync(_a));
            Assert.Equal(MeetingPageSave.Refused, await edits.SaveTitleAsync("Named"));

            // Another meeting and back, with the file still held: the words are kept, and no summary or export yet.
            page.Dispose();
            page = await notes.OpenAsync(_a);
            Assert.Equal("typed", page.Take(null));
            Assert.Equal(MeetingPageSave.Refused, await notes.FlushAsync(_a));
            page.Dispose();
            Assert.False(await notes.FlushAllAsync());
        }

        File.SetAttributes(recordFile, FileAttributes.Normal);
        edits.Show(_b, "B");
        Assert.Equal("Named", edits.Show(_a, string.Empty));
        edits.Show(_b, "B");
        await edits.SaveEverythingAsync("B"); // the app is leaving
        Assert.True(await notes.FlushAllAsync());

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

            var notes = Notes(store);
            using var page = await notes.OpenAsync(_a);
            Assert.Equal((string.Empty, MeetingNotesStatus.Unreadable), (page.Take(null), page.Status));
            page.Type("one letter");
            Assert.Equal(MeetingPageSave.Nothing, await notes.FlushAsync(_a));
        }

        Assert.Equal(string.Empty, await store.LoadNotesAsync(Guid.NewGuid()));
        Assert.Equal("kept", await store.LoadNotesAsync(_a));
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

    private static MeetingNotesDraft Notes(MeetingStore store) =>
        new(async id => await store.LoadNotesAsync(id), async (id, text) => await store.SaveNotesAsync(id, text) > 0);

    private MeetingNotesDraft NotesOn(Dictionary<Guid, string> disk) =>
        new(id => Task.FromResult<string?>(disk[id]), WriteAsync);

    private MeetingPageEdits Recording() => new(WriteAsync);

    private Task<bool> WriteAsync(Guid id, string text)
    {
        _written.Add((id, text));
        return Task.FromResult(true);
    }
}
