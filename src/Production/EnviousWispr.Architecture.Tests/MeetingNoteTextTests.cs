using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.NoteApps;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Pipeline.NoteApps;

namespace EnviousWispr.Architecture.Tests;

public sealed class MeetingNoteTextTests
{
    private static readonly Guid Id = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly NoteParts Everything = new(Summary: true, OwnNotes: true, Transcript: true);

    [Fact]
    public void ANotePutsDecisionsAndActionsFirstAndLeavesTheWordsAsWritten()
    {
        var record = Record("Pricing review") with
        {
            Turns = [Turn(MeetingTrackKind.Microphone, 5_000, "Hello *there*"), Turn(MeetingTrackKind.System, 8_000, "# Hi")],
            CallParties = [new("Dana Lee", null), new(" ", "123"), new("Sam Ortiz", null)],
        };
        const string summary = "Intro line.\r\n\r\n## Key points\r\n- price is **fine**\r\n    - nested point\r\n1) first\r\n"
            + "## Action Items\r\n- send quote\r\n- [x] book room\r\n## Decisions\r\n- ship in May";

        var text = Text(record, "ask Sam\n\n```\n  - not a list\n\n# not a heading\n```", summary, Everything);

        Assert.Equal(
            "---\ndate: 2026-12-23\npeople:\n  - \"[[Dana Lee]]\"\n  - \"[[Sam Ortiz]]\"\n"
            + "enviousmeet-id: 11111111-2222-3333-4444-555555555555\n---\n\n# Pricing review\n\n"
            + "People: [[Dana Lee]], [[Sam Ortiz]]\n\nIntro line.\n\n## Decisions\n\n- ship in May\n\n"
            + "## Action Items\n\n- [ ] send quote\n- [x] book room\n\n## Key points\n\n- price is **fine**\n\t- nested point\n"
            + "1) first\n\n## My notes\n\nask Sam\n\n```\n  - not a list\n\n# not a heading\n```\n\n"
            + "## Transcript\n\n00:05 You: Hello \\*there\\*\n\n00:08 Call audio: # Hi\n",
            text);
    }

    [Fact]
    public void ATitleOrNameCannotAddAPropertyOrBreakTheFrontMatter()
    {
        var record = Record("#1: \"plan\"\n---\npeople: x 100%% [a]") with
        {
            CallParties = [new("O'Neil: \"Bo\"\n[x]#", null), new("A\\B\u0007", null)],
        };

        var text = Text(record, "n", string.Empty, NoteParts.Default);

        Assert.StartsWith(
            "---\ndate: 2026-12-23\npeople:\n  - \"[[O'Neil: \\\"Bo\\\" x]]\"\n  - \"[[A\\\\B\\u0007]]\"\n"
            + "enviousmeet-id: 11111111-2222-3333-4444-555555555555\n---\n\n"
            + "# \\#1: \"plan\" --- people: x 100\\%\\% \\[a\\]\n\n",
            text,
            StringComparison.Ordinal);
        Assert.Equal(Id, ObsidianNoteText.Id(text));
    }

    [Theory]
    [InlineData("## Decisions\n- a\n## Other\nb")]
    [InlineData("## Other\nb\n## Decisions\n- a\n## Action items\nc\n## decisions\n- d")]
    public void ASummaryWithoutExactlyOneOfEachHeadingKeepsItsOrder(string summary)
    {
        var note = MeetingNoteSource.From(Record("t"), null, summary, NoteParts.Default).Note()!;

        Assert.Equal(
            summary.Split('\n').Where(line => line.StartsWith('#')).Select(line => line[3..]),
            note.Blocks.Where(block => block.Kind == NoteBlockKind.Heading).Select(block => block.Text));
    }

    // The user's indented lines stay under the list item they belong to.
    [Fact]
    public void AnIndentedLineKeepsItsIndent() =>
        Assert.Contains(
            "- a\n\n  still under a\n\n    code",
            Text(Record("t"), "- a\n  still under a\n\n    code", string.Empty, NoteParts.Default),
            StringComparison.Ordinal);

    [Fact]
    public void ATranscriptWithoutTurnsIsOneLineAndAFailedMeetingHasNone()
    {
        var record = Record("t") with { TranscriptText = "all of\nit" };
        var parts = new NoteParts(Summary: false, OwnNotes: false, Transcript: true);

        Assert.EndsWith("\n\n## Transcript\n\nall of it\n", Text(record, string.Empty, string.Empty, parts), StringComparison.Ordinal);
        var failed = record with { State = MeetingLifecycleState.Failed };
        Assert.Null(MeetingNoteSource.From(failed, " ", " ", parts).Note());
        Assert.Null(MeetingNoteSource.From(record, "notes", "summary", new(false, false, false)).Note());
    }

    [Fact]
    public void TheExportPrintsTheSameBlocksAsBefore()
    {
        MeetingTranscriptTurn[] turns =
        [
            Turn(MeetingTrackKind.Microphone, 1_000, "one") with { TextTimings = [] },
            Turn(MeetingTrackKind.Microphone, 2_000, "two") with { TextTimings = [] },
            Turn(MeetingTrackKind.System, 3_600_000, "three"),
        ];

        Assert.Equal(
            $"[00:01] You: one two{Environment.NewLine}[1:00:00] Call audio: three",
            MeetingTextUtilities.ComposePlainTranscript(turns));
    }

    [Theory]
    [InlineData("..a/b:c?*\"<>|#^[]\\  d\te.", "2026-12-23 abc d e")]
    [InlineData("...", "2026-12-23")]
    public void AFileNameDropsWhatAFileOrALinkCannotHold(string title, string expected) =>
        Assert.Equal(expected, ObsidianNoteText.FileName(Note(title)));

    [Theory]
    [InlineData("é", 54)]
    [InlineData("\U0001F1FA\U0001F1F8", 13)]
    public void ALongFileNameIsCutBetweenWholeCharacters(string character, int kept) =>
        Assert.Equal(
            "2026-12-23 " + string.Concat(Enumerable.Repeat(character, kept)),
            ObsidianNoteText.FileName(Note(string.Concat(Enumerable.Repeat(character, 100)))));

    private static MeetingNote Note(string title) =>
        MeetingNoteSource.From(Record(title), "n", string.Empty, NoteParts.Default).Note()!;

    private static string Text(MeetingRecord record, string notes, string summary, NoteParts parts) =>
        ObsidianNoteText.Text(MeetingNoteSource.From(record, notes, summary, parts).Note()!, Id);

    private static MeetingRecord Record(string title) =>
        MeetingRecord.CreateNew(
            Guid.NewGuid(), Guid.NewGuid(), new(new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Local)),
            FinalAsrEngine.Parakeet, title) with
        { State = MeetingLifecycleState.Ready };

    private static MeetingTranscriptTurn Turn(MeetingTrackKind track, long startMs, string text) =>
        new(Guid.NewGuid(), track, startMs, startMs + 500, text);
}
