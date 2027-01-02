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
    [InlineData(NotePageStatus.Sent, true, true, false, NoteMenu.InApp)]
    [InlineData(NotePageStatus.Sent, false, true, false, NoteMenu.InApp)]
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
    [InlineData(NoteSendReason.PlaceReadOnly, true, "Not updated in Obsidian. You cannot add notes to this folder.", "Try again")]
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

        Assert.Equal("The note in Obsidian has changes too. If you replace it, the old note goes to the Recycle Bin.", conflict.Text);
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
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void ACopyOfTheNoteGoesToTheBinOrNothingIsLeftBehind(bool moved, bool expected)
    {
        var folder = Directory.CreateTempSubdirectory("ew-note-copy-").FullName;
        try
        {
            var note = Path.Combine(folder, "Call.md");
            File.WriteAllText(note, "mine");
            var taken = Path.Combine(folder, "Call (old copy).md");
            File.WriteAllText(taken, "an earlier one");
            string? binned = null;

            var recycled = RecycleBin.TryRecycleCopy(note, path =>
            {
                binned = Path.GetFileName(path) + ": " + File.ReadAllText(path);
                if (moved)
                {
                    File.Delete(path);
                }

                return moved;
            });

            Assert.Equal(expected, recycled);
            Assert.Equal("Call (old copy 2).md: mine", binned);
            Assert.Equal("mine", File.ReadAllText(note));
            Assert.Equal([taken, note], Directory.GetFiles(folder).Order(StringComparer.Ordinal));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // The user keeps the old note when the copy is still in the folder, or Windows deleted it for good.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyACopyThatLeftTheFolderForTheBinCounts(bool saidInBin)
    {
        var folder = Directory.CreateTempSubdirectory("ew-note-copy-").FullName;
        try
        {
            var note = Path.Combine(folder, "Call.md");
            File.WriteAllText(note, "mine");

            var recycled = RecycleBin.TryRecycleCopy(note, path =>
            {
                if (!saidInBin)
                {
                    File.Delete(path);
                }

                return saidInBin;
            });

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
            new NoteSendRequest(id, "Calls", CreateFolder: true, Again: true, KeepAsDefault: false),
            NoteAsk.For(NoteLineAction.CreateFolder, id, null, sentBefore, null)!.Send);
        Assert.Equal(
            new NoteSendRequest(id, "Calls", CreateFolder: true, KeepAsDefault: false),
            NoteAsk.For(NoteLineAction.CreateFolder, id, null, neverSent, null)!.Send);
        Assert.Same(last, NoteAsk.For(NoteLineAction.TryAgain, id, last, sentBefore, null));
        Assert.Null(NoteAsk.For(NoteLineAction.TryAgain, id, null, failedUpdate, null)!.Send);
        Assert.Equal(
            new NoteSendRequest(id, "Calls", Again: true, KeepAsDefault: false),
            NoteAsk.For(NoteLineAction.TryAgain, id, null, sentBefore, null)!.Send);
        Assert.Equal(
            new NoteSendRequest(id, "Calls", KeepAsDefault: false),
            NoteAsk.For(NoteLineAction.TryAgain, id, null, neverSent, null)!.Send);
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

        var changed = sent with { Status = NotePageStatus.ChangedSinceSent };
        var update = new NoteAsk((NoteSendRequest?)null);
        Assert.True(update.IsAnswered(unsure, "new.md", changed));
        var notRecorded = new NoteSendResult(NoteSendOutcome.Failed, NoteSendReason.RecordNotSaved);
        Assert.False(update.IsAnswered(notRecorded, "new.md", changed));
        Assert.True(update.IsAnswered(notRecorded, "new.md", sent));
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

    [Theory]
    [InlineData(NoteSendReason.TimedOut, "Not sent to Notion. Notion could not be reached.", "Try again")]
    [InlineData(NoteSendReason.SignedOut, "Not sent to Notion. Sign in to Notion again to send notes.", "Sign in")]
    [InlineData(NoteSendReason.SignInUnreadable, "Not sent to Notion. We cannot read your Notion sign-in right now.", "Try again")]
    [InlineData(NoteSendReason.NotAllowed, "Not sent to Notion. Your Notion admin must allow EnviousWispr.", "")]
    [InlineData(NoteSendReason.PlaceReadOnly, "Not sent to Notion. You cannot add notes to this Notion page.", "Choose page…|Try again")]
    [InlineData(NoteSendReason.PlaceReadOnly, "Not updated in Notion. You cannot add notes to this Notion page.", "Try again", true)]
    [InlineData(NoteSendReason.FolderMissing, "Not sent to Notion. The page Calls is gone.", "Choose page…")]
    [InlineData(NoteSendReason.OtherWorkspace, "Not sent to Notion. Your Notion page is in the Calls workspace. Choose a page in the one you are signed in to.", "Choose page…")]
    [InlineData(NoteSendReason.OtherWorkspace, "Not updated in Notion. This note is in the Calls workspace. Sign in there to update it.", "", true)]
    // Notion can leave a workspace's name out.
    [InlineData(NoteSendReason.OtherWorkspace, "Not updated in Notion. This note is in the Notion workspace. Sign in there to update it.", "", true, "")]
    [InlineData(NoteSendReason.HasOtherPages, "Not sent to Notion. This note holds other pages. Move them out of it, then try again.", "Try again")]
    [InlineData(NoteSendReason.TooLong, "Not sent to Notion. This note is too long for Notion with the transcript.", "Send without transcript")]
    [InlineData(NoteSendReason.WriteFailed, "Not sent to Notion. We could not write the note.", "Try again")]
    [InlineData(NoteSendReason.NoteMissing, "Not sent to Notion. We cannot find this note in Notion.", "Send again")]
    [InlineData(NoteSendReason.NewerVersion, "Not sent to Notion. Update EnviousWispr to send to Notion.", "")]
    [InlineData(NoteSendReason.Unsure, "We could not confirm that this note was saved. Look in Notion before you send it again. Sending again may make a second copy.", "Send again")]
    public void AFailedSendToNotionSaysWhyAndNamesNotion(
        NoteSendReason reason, string words, string buttons, bool isUpdate = false, string folder = "Calls")
    {
        var state = new NotePageState(NotePageStatus.NotSent, IsOn: true, CanSend: true, HasNote: false);
        var failed = new NoteSendResult(NoteSendOutcome.Failed, reason, Folder: folder);

        var line = MeetingNoteAppsText.Line(state, failed, isUpdate, sending: false, null, NoteApp.Notion)!;

        Assert.Equal(words, line.Text);
        Assert.Equal(buttons, Labels(line));
    }

    [Fact]
    public void ANotionNoteSaysItsPageAndAsksBeforeReplacingAnEdit()
    {
        var sent = new NotePageState(NotePageStatus.Sent, IsOn: true, CanSend: true, HasNote: true, "Meetings", "id");
        var changed = sent with { Status = NotePageStatus.ChangedSinceSent };

        var saved = MeetingNoteAppsText.Line(sent, null, false, false, null, NoteApp.Notion)!;
        var update = MeetingNoteAppsText.Line(changed, null, false, false, null, NoteApp.Notion)!;
        var conflict = MeetingNoteAppsText.Line(changed, new(NoteSendOutcome.Conflict), true, false, null, NoteApp.Notion)!;

        Assert.Equal(("Saved to Meetings in Notion", "Open"), (saved.Text, Labels(saved)));
        Assert.Equal("Update in Notion", Labels(update));
        Assert.Equal("The note in Notion has changes too. Replacing it removes those changes.", conflict.Text);
        Assert.Equal("Keep it|Replace it", Labels(conflict));
    }

    // The user's menu lists each app that is on or has the note, and offers a setup only when there is none.
    [Fact]
    public void TheMenuListsEveryAppThatHasSomethingToOffer()
    {
        var off = new NotePageState(NotePageStatus.NotSent, IsOn: false, CanSend: false, HasNote: false);
        var on = off with { IsOn = true, CanSend = true };
        var newer = off with { Status = NotePageStatus.NewerVersion };

        Assert.Equal(
            [(NoteApp.Obsidian, NoteMenu.Send), (NoteApp.Notion, NoteMenu.Sending)],
            MeetingNoteAppsText.MenuEntries((NoteApp.Obsidian, on, false), (NoteApp.Notion, on, true)));
        Assert.Equal(
            [(NoteApp.Notion, NoteMenu.Send)],
            MeetingNoteAppsText.MenuEntries((NoteApp.Obsidian, off, false), (NoteApp.Notion, on, false)));
        Assert.Equal(
            [(NoteApp.Obsidian, NoteMenu.SetUp)],
            MeetingNoteAppsText.MenuEntries((NoteApp.Obsidian, off, false), (NoteApp.Notion, off, false)));
        Assert.Single(MeetingNoteAppsText.MenuEntries((NoteApp.Obsidian, newer, false), (NoteApp.Notion, newer, false)));
        Assert.Empty(MeetingNoteAppsText.MenuEntries((NoteApp.Obsidian, null, false), (NoteApp.Notion, null, false)));
    }

    // The user who presses "Send again" after a lost Notion update does not get a second page.
    [Fact]
    public void SendAgainAfterAnUnconfirmedNotionUpdateWritesToTheSamePage()
    {
        var lost = new NotePageState(
            NotePageStatus.Failed, IsOn: true, CanSend: true, HasNote: true, Reason: NoteSendReason.Unsure);
        static NoteLineAction Action(NotePageState state, NoteApp app) =>
            MeetingNoteAppsText.Line(state, null, false, false, null, app)!.Buttons.Single().Action;

        Assert.Equal(NoteLineAction.UpdateNote, Action(lost, NoteApp.Notion));
        Assert.Equal(NoteLineAction.SendAgain, Action(lost with { HasNote = false }, NoteApp.Notion));
        Assert.Equal(NoteLineAction.SendAgain, Action(lost with { FailedSecondCopy = true }, NoteApp.Notion));
        Assert.Equal(NoteLineAction.SendAgain, Action(lost, NoteApp.Obsidian));
        Assert.Equal(
            "We could not confirm that this note was updated. Look in Notion before you send it again.",
            MeetingNoteAppsText.Line(lost, null, false, false, null, NoteApp.Notion)!.Text);
    }

    // The card does not call Notion "On" while the person is signed in to another workspace than their page's.
    [Fact]
    public void ANotionCardSignedInElsewhereAsksForAPageThere() =>
        Assert.Equal(
            ("You are signed in to Acme. Choose a page there to send notes.", false),
            MeetingNoteAppsText.Notion.CardProblem(new NotionAccount(true, "Acme", null, "y"), "x"));

    // "Send without transcript" repeats what failed, leaving the transcript out.
    [Fact]
    public void SendingWithoutTheTranscriptRepeatsWhatFailed()
    {
        var id = Guid.NewGuid();
        var update = new NoteAsk(null, ReplaceEdits: true);
        var send = new NoteAsk(new NoteSendRequest(id, Again: true));

        var updated = NoteAsk.For(NoteLineAction.SendWithoutTranscript, id, update, null, null)!;
        var sent = NoteAsk.For(NoteLineAction.SendWithoutTranscript, id, send, null, null)!;

        Assert.Equal(update with { WithoutTranscript = true }, updated);
        Assert.Equal(new NoteSendRequest(id, Again: true, WithoutTranscript: true), sent.Send);
    }

    // The user is told to sign in again only near the end of the sign-in.
    [Fact]
    public void TheNotionCardAsksForANewSignInFourteenDaysBeforeItEnds()
    {
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        Assert.Null(MeetingNoteAppsText.Notion.SignInAgain(now.AddDays(15), now));
        Assert.Null(MeetingNoteAppsText.Notion.SignInAgain(null, now));
        Assert.StartsWith("Sign in again by ", MeetingNoteAppsText.Notion.SignInAgain(now.AddDays(14), now), StringComparison.Ordinal);
    }

    // The user is told why the page they chose did not work.
    [Theory]
    [InlineData(NoteSendReason.PlaceReadOnly, "Choose a page you can add notes to.")]
    [InlineData(NoteSendReason.WriteFailed, "We could not make this page.")]
    [InlineData(NoteSendReason.FolderMissing, "The page Calls is gone.")]
    [InlineData(NoteSendReason.Unsure, "We could not confirm the new page. Try again.")]
    [InlineData(NoteSendReason.SignInUnreadable, "We cannot read your Notion sign-in right now.")]
    public void AChosenPageThatDidNotWorkSaysWhy(NoteSendReason reason, string words) =>
        Assert.Equal(words, MeetingNoteAppsText.Notion.PageProblem(reason, "Calls"));

    private static string Labels(NoteLine line) => string.Join('|', line.Buttons.Select(button => button.Label));

    [Theory]
    [InlineData(NotionAccountRow.SignedOut, NotionSetupStep.SignIn)]
    [InlineData(NotionAccountRow.Waiting, NotionSetupStep.OpenBrowserAgain)]
    [InlineData(NotionAccountRow.Finishing, NotionSetupStep.Close)]
    [InlineData(NotionAccountRow.Denied, NotionSetupStep.TryAgain)]
    [InlineData(NotionAccountRow.NotFinished, NotionSetupStep.TryAgain)]
    [InlineData(NotionAccountRow.NotAllowed, NotionSetupStep.TryAgain)]
    [InlineData(NotionAccountRow.Unreadable, NotionSetupStep.TryAgain)]
    [InlineData(NotionAccountRow.Ready, NotionSetupStep.ChoosePage)]
    public void WhenTheKeyboardsControlGoesItMovesToTheStatesNextStep(NotionAccountRow account, NotionSetupStep step) =>
        Assert.Equal(step, NotionSetupFocus.Next(account, picking: false, signingOut: false, making: false));

    [Theory]
    [InlineData(true, false, false, NotionSetupStep.SearchPages)]
    [InlineData(true, false, true, NotionSetupStep.Close)]
    [InlineData(false, true, false, NotionSetupStep.Close)]
    public void ThePageListAndABusyDialogHaveTheirOwnNextStep(bool picking, bool signingOut, bool making, NotionSetupStep step) =>
        Assert.Equal(step, NotionSetupFocus.Next(NotionAccountRow.Ready, picking, signingOut, making));
}
