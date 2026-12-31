using EnviousWispr.Core.NoteApps;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.Shell;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The screens of sending a meeting note to a notes app: the menu, the line, the link and the copy. Ref: #842.</summary>
public sealed class MeetingNoteScreenTests
{
    private const string Unconfirmed =
        "We could not confirm that this note was saved. Look in Obsidian before you send it again. Sending again may make a second copy.";

    [Theory]
    [InlineData(NotePageStatus.NotSent, false, false, false, NoteMenu.SetUp)]
    [InlineData(NotePageStatus.NotSent, true, false, false, NoteMenu.Send)]
    [InlineData(NotePageStatus.Sent, true, true, false, NoteMenu.InObsidian)]
    [InlineData(NotePageStatus.Sent, false, true, false, NoteMenu.InObsidian)]
    [InlineData(NotePageStatus.NotSent, true, false, true, NoteMenu.Sending)]
    [InlineData(NotePageStatus.Sending, true, false, false, NoteMenu.Sending)]
    [InlineData(NotePageStatus.NewerVersion, true, true, false, NoteMenu.NewerVersion)]
    public void TheMenuFollowsTheMeetingsState(NotePageStatus status, bool isOn, bool hasNote, bool sending, NoteMenu expected) =>
        Assert.Equal(expected, MeetingNoteAppsText.Menu(new NotePageState(status, isOn, CanSend: true, hasNote), sending));

    [Theory]
    [InlineData(NotePageStatus.Sent, "Meetings", "Saved to Meetings in Obsidian", "Open")]
    [InlineData(NotePageStatus.Sent, "", "Saved to Obsidian", "Open")]
    [InlineData(NotePageStatus.ChangedSinceSent, "Meetings", "You changed this meeting after it was sent.", "Update in Obsidian")]
    [InlineData(NotePageStatus.NewerVersion, null, "Update EnviousWispr to send to Obsidian.", "")]
    [InlineData(NotePageStatus.Sending, null, "Sending to Obsidian…", "")]
    public void TheLineSaysWhereTheNoteStands(NotePageStatus status, string? folder, string words, string buttons)
    {
        var state = new NotePageState(status, IsOn: true, CanSend: true, HasNote: true, folder, @"C:\v\a.md");

        var line = MeetingNoteAppsText.Line(state, last: null, lastWasUpdate: false, sending: false, "Notes")!;

        Assert.Equal(words, line.Text);
        Assert.Equal(buttons, Labels(line));
    }

    [Theory]
    [InlineData(NoteSendReason.VaultMissing, false, "Not sent to Obsidian. We cannot find your Notes vault.", "Choose vault…|Try again")]
    [InlineData(NoteSendReason.FolderMissing, false, "Not sent to Obsidian. The folder Calls is gone.", "Create it|Choose folder…")]
    [InlineData(NoteSendReason.PlaceReadOnly, false, "Not sent to Obsidian. You cannot add notes to this folder.", "Choose folder…|Try again")]
    [InlineData(NoteSendReason.NoteLocked, true, "Not updated in Obsidian. This note is locked.", "Try again")]
    [InlineData(NoteSendReason.WriteFailed, true, "Not updated in Obsidian. We could not write the note.", "Try again")]
    [InlineData(NoteSendReason.NoteMissing, true, "Not updated in Obsidian. We cannot find this note in Obsidian.", "Send again")]
    [InlineData(NoteSendReason.TimedOut, false, "Not sent to Obsidian. Obsidian could not be reached.", "Try again")]
    [InlineData(NoteSendReason.RecordNotSaved, false, Unconfirmed, "Send again")]
    [InlineData(NoteSendReason.NothingToSend, false, "Not sent to Obsidian.", "")]
    public void AFailedSendSaysWhyAndWhatCanBeDone(NoteSendReason reason, bool wasUpdate, string words, string buttons)
    {
        var state = new NotePageState(NotePageStatus.NotSent, IsOn: true, CanSend: true, HasNote: false);
        var failed = new NoteSendResult(NoteSendOutcome.Failed, reason, Folder: "Calls");

        var line = MeetingNoteAppsText.Line(state, failed, wasUpdate, sending: false, "Notes")!;

        Assert.Equal(words, line.Text);
        Assert.Equal(buttons, Labels(line));
    }

    [Fact]
    public void AConflictAsksWhichNoteToKeepAndAnUnsureWriteNeverSaysItWasNotSent()
    {
        var state = new NotePageState(NotePageStatus.ChangedSinceSent, IsOn: true, CanSend: true, HasNote: true);

        var conflict = MeetingNoteAppsText.Line(state, new(NoteSendOutcome.Conflict), true, false, null)!;
        var unsure = MeetingNoteAppsText.Line(state, new(NoteSendOutcome.Unsure), true, false, null)!;

        Assert.Equal("The note in Obsidian has changes too. Replacing it removes those changes.", conflict.Text);
        Assert.Equal("Keep it|Replace it", Labels(conflict));
        Assert.Equal(Unconfirmed, unsure.Text);
    }

    [Fact]
    public void AFailureKeptInTheRecordIsShownAgainAndAMeetingNeverSentHasNoLine()
    {
        var kept = new NotePageState(NotePageStatus.Failed, IsOn: true, CanSend: true, HasNote: false, Reason: NoteSendReason.VaultMissing);
        var never = new NotePageState(NotePageStatus.NotSent, IsOn: true, CanSend: true, HasNote: false);

        Assert.Equal(
            "Not sent to Obsidian. We cannot find your vault.",
            MeetingNoteAppsText.Line(kept, null, false, false, null)!.Text);
        Assert.Null(MeetingNoteAppsText.Line(never, null, false, false, null));
        Assert.Null(MeetingNoteAppsText.Line(never, new(NoteSendOutcome.Failed, NoteSendReason.NotSetUp), false, false, null));
    }

    [Theory]
    [InlineData(true, true, true, "Sends the summary, your notes and the full transcript.")]
    [InlineData(true, true, false, "Sends the summary and your notes.")]
    [InlineData(true, false, true, "Sends the summary and the full transcript.")]
    [InlineData(false, true, true, "Sends your notes and the full transcript.")]
    [InlineData(true, false, false, "Sends the summary.")]
    [InlineData(false, true, false, "Sends your notes.")]
    [InlineData(false, false, true, "Sends the full transcript.")]
    public void TheTabSaysWhichPartsAreSent(bool summary, bool ownNotes, bool transcript, string sends)
    {
        var setup = new ObsidianSetup(true, new NoteParts(summary, ownNotes, transcript), @"C:\Vaults\Work", "Meetings");

        Assert.Equal("Work vault. Meetings folder. " + sends, MeetingNoteAppsText.SetupDescription(setup));
    }

    [Fact]
    public void TheSavedFolderIsOfferedFirstAndOnce()
    {
        Assert.Equal(["Meetings", "", "Calls"], MeetingNoteAppsText.FolderChoices("Meetings", ["", "Calls", "meetings"]));
        Assert.Equal(["Meetings"], MeetingNoteAppsText.FolderChoices("Meetings", null));
    }

    [Fact]
    public async Task ANoteIsOpenedByObsidiansOwnLinkAndOnlyWhenAProgramTakesIt()
    {
        var link = new Uri(MeetingNoteAppsText.ObsidianOpenAddress(@"C:\My Vault\a & b.md"));
        var asked = new List<string>();
        bool Shell(string url)
        {
            asked.Add(url);
            return true;
        }

        var none = await DesktopWebLink.OpenObsidianAsync(link, () => false, Shell, Shell, TimeSpan.FromSeconds(5));
        var web = await DesktopWebLink.OpenObsidianAsync(new Uri("https://example.com/"), () => true, Shell, Shell, TimeSpan.FromSeconds(5));
        var asWeb = await DesktopWebLink.OpenAsync(link, Shell, Shell, TimeSpan.FromSeconds(5));
        Assert.Empty(asked);
        var opened = await DesktopWebLink.OpenObsidianAsync(link, () => true, Shell, Shell, TimeSpan.FromSeconds(5));

        Assert.Equal((WebLinkResult.NotOpened, WebLinkResult.NotOpened, WebLinkResult.NotOpened), (none, web, asWeb));
        Assert.Equal(WebLinkResult.Opened, opened);
        Assert.Equal(["obsidian://open?path=C%3A%5CMy%20Vault%5Ca%20%26%20b.md"], asked);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void ACopyOfTheNoteGoesToTheBinOrNothingIsLeftBehind(bool hasBin, bool moved, bool expected)
    {
        var folder = Directory.CreateTempSubdirectory("ew-note-copy-").FullName;
        try
        {
            var note = Path.Combine(folder, "Call.md");
            File.WriteAllText(note, "mine");
            var taken = Path.Combine(folder, "Call (old copy).md");
            File.WriteAllText(taken, "an earlier one");
            string? binned = null;
            long inBin = 3;

            var recycled = RecycleBin.TryRecycleCopy(note, _ => hasBin, path =>
            {
                binned = Path.GetFileName(path) + ": " + File.ReadAllText(path);
                if (moved)
                {
                    File.Delete(path);
                    inBin++;
                }

                return moved;
            }, _ => inBin);

            Assert.Equal(expected, recycled);
            Assert.Equal(hasBin ? "Call (old copy 2).md: mine" : null, binned);
            Assert.Equal("mine", File.ReadAllText(note));
            Assert.Equal([taken, note], Directory.GetFiles(folder).Order(StringComparer.Ordinal));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void ABinThatSaysItTookTheCopyButLeftItDoesNotCount()
    {
        var folder = Directory.CreateTempSubdirectory("ew-note-copy-").FullName;
        try
        {
            var note = Path.Combine(folder, "Call.md");
            File.WriteAllText(note, "mine");

            Assert.False(RecycleBin.TryRecycleCopy(note, _ => true, _ => true, _ => 3));
            Assert.Equal([note], Directory.GetFiles(folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // The user keeps the old note when Windows would have deleted the copy for good and called it done.
    [Theory]
    [InlineData(3L)]
    [InlineData(null)]
    public void ADeleteTheBinNeverShowsIsNotACopyKept(long? inBin)
    {
        var folder = Directory.CreateTempSubdirectory("ew-note-copy-").FullName;
        try
        {
            var note = Path.Combine(folder, "Call.md");
            File.WriteAllText(note, "mine");

            var recycled = RecycleBin.TryRecycleCopy(note, _ => true, path =>
            {
                File.Delete(path);
                return true;
            }, _ => inBin);

            Assert.False(recycled);
            Assert.Equal("mine", File.ReadAllText(note));
            Assert.Equal([note], Directory.GetFiles(folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // The user's press on "Create it" or "Try again" does what the failed one set out to do.
    [Fact]
    public void AButtonAsksForWhatFailedAlsoAfterTheWindowForgot()
    {
        var id = Guid.NewGuid();
        var sentBefore = new NotePageState(
            NotePageStatus.Failed, IsOn: true, CanSend: true, HasNote: true, Folder: "Calls", FailedSecondCopy: true);
        var neverSent = sentBefore with { HasNote = false, FailedSecondCopy = false };
        var failedUpdate = sentBefore with { FailedSecondCopy = false };
        var last = new NoteAsk(new NoteSendRequest(id, "Work", Again: true));

        Assert.Equal(
            new NoteSendRequest(id, "Calls", CreateFolder: true, Again: true),
            NoteAsk.For(NoteLineAction.CreateFolder, id, null, sentBefore, null)!.Send);
        Assert.Equal(
            new NoteSendRequest(id, "Calls", CreateFolder: true),
            NoteAsk.For(NoteLineAction.CreateFolder, id, null, neverSent, null)!.Send);
        Assert.Same(last, NoteAsk.For(NoteLineAction.TryAgain, id, last, sentBefore, null));
        Assert.Null(NoteAsk.For(NoteLineAction.TryAgain, id, null, failedUpdate, null)!.Send);
        Assert.Equal(
            new NoteSendRequest(id, "Calls", Again: true),
            NoteAsk.For(NoteLineAction.TryAgain, id, null, sentBefore, null)!.Send);
        Assert.Equal(new NoteSendRequest(id), NoteAsk.For(NoteLineAction.TryAgain, id, null, neverSent, null)!.Send);
        Assert.Equal(new NoteSendRequest(id, "Work", Again: true), NoteAsk.For(NoteLineAction.SendAgain, id, last, sentBefore, null)!.Send);
        Assert.True(NoteAsk.For(NoteLineAction.Replace, id, null, sentBefore, null)!.ReplaceEdits);
        Assert.Null(NoteAsk.For(NoteLineAction.Open, id, null, sentBefore, null));
    }

    // The user is not offered "Send again" for a note that turned out to have arrived.
    [Fact]
    public void ACouldNotConfirmIsDroppedOnceTheNoteIsKnownToBeThere()
    {
        var unsure = new NoteSendResult(NoteSendOutcome.Unsure, NoteSendReason.Unsure);
        var sent = new NotePageState(NotePageStatus.Sent, IsOn: true, CanSend: true, HasNote: true, FilePath: "new.md");
        var first = new NoteAsk(new NoteSendRequest(Guid.NewGuid()));

        Assert.True(first.IsAnswered(unsure, null, sent));
        Assert.True(new NoteAsk((NoteSendRequest?)null).IsAnswered(unsure, "new.md", sent));
        Assert.False(first.IsAnswered(unsure, "new.md", sent));
        Assert.False(first.IsAnswered(unsure, null, sent with { Status = NotePageStatus.Failed }));
        Assert.False(first.IsAnswered(new NoteSendResult(NoteSendOutcome.Failed, NoteSendReason.WriteFailed), null, sent));
    }

    [Theory]
    [InlineData(false, NoteSendOutcome.Done, null, "sent", "done")]
    [InlineData(true, NoteSendOutcome.Failed, NoteSendReason.PlaceReadOnly, "updated", "place_read_only")]
    [InlineData(true, NoteSendOutcome.Conflict, null, "updated", "conflict")]
    public void TheCountSaysOnlyTheAppTheActionAndAFixedResult(
        bool isUpdate, NoteSendOutcome outcome, NoteSendReason? reason, string action, string result)
    {
        var properties = WindowsObservabilityService.BuildMeetingNoteSentProperties(
            new NoteSendEvent(isUpdate, outcome, reason));

        Assert.Equal(
            [("action", action), ("note_app", "obsidian"), ("result", result)],
            properties.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => (pair.Key, (string)pair.Value!)));
    }

    private static string Labels(NoteLine line) => string.Join('|', line.Buttons.Select(button => button.Label));
}
