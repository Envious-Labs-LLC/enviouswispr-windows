using EnviousWispr.Core.NoteApps;
using EnviousWispr.Pipeline.NoteApps;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Sending by itself, as the app starts it and the meeting page shows it. Ref: #842.</summary>
public sealed class NoteAutoWireTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly NoteClientPlace Place = new(NoteApp.Obsidian, "vault", "Vault", "Clients/Alex", "Clients/Alex");
    private static readonly NoteClient Alex = new(Guid.NewGuid(), "Alex Rivera", ["Alex Rivera"], [], Place, Now);

    // When this fails, a meeting waits and its page says nothing, or offers something that does not help.
    [Fact]
    public void EveryReasonToWaitHasWordsAndADecidedButton()
    {
        var expected = new Dictionary<NoteAutoWait, NoteLineAction[]?>
        {
            [NoteAutoWait.NoRoute] = [NoteLineAction.SendNotes],
            [NoteAutoWait.SetupUnreadable] = [NoteLineAction.SendNotes],
            [NoteAutoWait.ClientSwitchedOff] = [NoteLineAction.SendNotes],
            [NoteAutoWait.SeveralClients] = [NoteLineAction.SendNotes],
            [NoteAutoWait.OthersPresent] = [NoteLineAction.SendNotes],
            [NoteAutoWait.PeopleNotKnown] = [NoteLineAction.SendNotes],
            [NoteAutoWait.InterviewTitle] = [NoteLineAction.SendNotes],
            [NoteAutoWait.BeforeSwitch] = [NoteLineAction.SendNotes],
            [NoteAutoWait.TooOld] = [NoteLineAction.SendNotes],
            [NoteAutoWait.AppOff] = [NoteLineAction.TurnOnApp],
            [NoteAutoWait.AppNotReady] = [NoteLineAction.TryAgainThere, NoteLineAction.DoNotSend],
            [NoteAutoWait.TranscriptNotFinal] = [NoteLineAction.DoNotSend],
            [NoteAutoWait.NotesNotSaved] = [NoteLineAction.DoNotSend],
            [NoteAutoWait.SummaryNotWritten] = [NoteLineAction.WriteSummary, NoteLineAction.DoNotSend],
            [NoteAutoWait.SummaryChoiceWaiting] = [NoteLineAction.DoNotSend],
            [NoteAutoWait.SummaryOutOfDate] = [NoteLineAction.WriteSummary, NoteLineAction.DoNotSend],
            [NoteAutoWait.NothingToSend] = [NoteLineAction.DoNotSend],
            [NoteAutoWait.AlreadySent] = null, // the app's own line says it
            [NoteAutoWait.Stopped] = [NoteLineAction.SendNotes],
            [NoteAutoWait.Unsure] = [NoteLineAction.SendAgainThere],
            [NoteAutoWait.Failed] = [NoteLineAction.TryAgainThere, NoteLineAction.DoNotSend],
            [NoteAutoWait.RouteChanged] = [NoteLineAction.SendNotes],
            [NoteAutoWait.RecordUnreadable] = [NoteLineAction.SendNotes],
        };

        Assert.Equal(Enum.GetValues<NoteAutoWait>().Order(), expected.Keys.Order());
        var texts = new List<string>();
        foreach (var (wait, buttons) in expected)
        {
            var line = NoteAutoText.Line(State(wait, NoteSendReason.WriteFailed), isAnythingAutomatic: true, Now);
            Assert.Equal(buttons, line?.Buttons.Select(button => button.Action).ToArray());
            if (line is not null && wait != NoteAutoWait.Failed) // reads as AppNotReady does
            {
                texts.Add(line.Text);
            }
        }

        Assert.DoesNotContain(string.Empty, texts);
        Assert.Equal(texts.Count, texts.Distinct().Count());
        Assert.Null(NoteAutoText.Line(new(NoteAutoWait.NoRoute), isAnythingAutomatic: false, Now));
    }

    // When this fails, the page says a note was not sent and not why, or its button cannot help.
    [Fact]
    public void AFailureSaysWhyAndWhenItIsTriedAgain()
    {
        foreach (var app in Enum.GetValues<NoteApp>())
        {
            foreach (var reason in Enum.GetValues<NoteSendReason>())
            {
                var state = State(NoteAutoWait.AppNotReady, reason) with { Place = Place with { App = app } };
                Assert.False(string.IsNullOrWhiteSpace(NoteAutoText.Line(state, true, Now)!.Text));
            }
        }

        NoteLineAction[] Of(NoteSendReason reason, NoteApp app, NoteClient? client = null) => NoteAutoText.Line(
            new(NoteAutoWait.Failed, reason, Place with { App = app }, client), true, Now)!
            .Buttons.Select(button => button.Action).ToArray();
        Assert.Equal([NoteLineAction.SignIn, NoteLineAction.DoNotSend], Of(NoteSendReason.SignedOut, NoteApp.Notion));
        Assert.Equal([NoteLineAction.CreateFolderThere, NoteLineAction.DoNotSend], Of(NoteSendReason.FolderMissing, NoteApp.Obsidian));
        Assert.Equal([NoteLineAction.ChoosePage, NoteLineAction.SendNotes, NoteLineAction.DoNotSend], Of(NoteSendReason.FolderMissing, NoteApp.Notion));
        Assert.Equal(
            [NoteLineAction.EditClients, NoteLineAction.SendNotes, NoteLineAction.DoNotSend],
            Of(NoteSendReason.FolderMissing, NoteApp.OneNote, Alex));
        Assert.Equal(
            [NoteLineAction.ChooseVault, NoteLineAction.SendNotes, NoteLineAction.DoNotSend],
            Of(NoteSendReason.VaultMissing, NoteApp.Obsidian));
        Assert.Equal([NoteLineAction.ChooseFolder, NoteLineAction.DoNotSend], Of(NoteSendReason.PlaceReadOnly, NoteApp.Obsidian));
        Assert.Equal([NoteLineAction.SendThereWithoutTranscript, NoteLineAction.DoNotSend], Of(NoteSendReason.TooLong, NoteApp.Notion));
        Assert.Equal([NoteLineAction.DoNotSend], Of(NoteSendReason.NotAllowed, NoteApp.Notion));

        var later = State(NoteAutoWait.Failed, NoteSendReason.TimedOut) with { NextTryAt = Now.AddMinutes(5) };
        Assert.Contains("We try again at", NoteAutoText.Line(later, true, Now)!.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("We try again at", NoteAutoText.Line(later, true, Now.AddHours(1))!.Text, StringComparison.Ordinal);
    }

    // When this fails, one failed note is shown as two, or a button sends to the wrong folder.
    [Fact]
    public void OneFailureIsOneLineAndIsTriedAgainWhereItWasMeantToGo()
    {
        var failed = State(NoteAutoWait.Failed, NoteSendReason.TimedOut);
        NotePageState App(NotePageStatus status) => new(status, IsOn: true, CanSend: true, HasNote: false, Folder: "Meetings");

        var auto = NoteAutoText.Shown(failed, true, Now, _ => App(NotePageStatus.Failed), _ => false);
        Assert.NotNull(auto.Line);
        Assert.Equal(NoteApp.Obsidian, auto.InPlaceOf);
        Assert.Equal((null, null), NoteAutoText.Shown(failed, true, Now, _ => App(NotePageStatus.Failed), _ => true));
        Assert.Equal((null, null), NoteAutoText.Shown(failed, true, Now, _ => App(NotePageStatus.Sending), _ => false));
        Assert.Null(NoteAutoText.Shown(
            State(NoteAutoWait.TooOld), true, Now, _ => App(NotePageStatus.Failed), _ => false).InPlaceOf);

        var id = Guid.NewGuid();
        var there = new NoteSendRequest(id, KeepAsDefault: false, Place: Place);
        Assert.Equal(there, NoteAsk.There(NoteLineAction.TryAgainThere, id, Place)!.Send);
        Assert.Equal(there with { CreateFolder = true }, NoteAsk.There(NoteLineAction.CreateFolderThere, id, Place)!.Send);
        Assert.Equal(there with { Again = true }, NoteAsk.There(NoteLineAction.SendAgainThere, id, Place)!.Send);
        Assert.Equal(
            there with { WithoutTranscript = true }, NoteAsk.There(NoteLineAction.SendThereWithoutTranscript, id, Place)!.Send);
        Assert.Null(NoteAsk.There(NoteLineAction.SendNotes, id, Place));
    }

    // When this fails, the page says that something is off which the person turned on again.
    [Theory]
    [InlineData(NoteAutoWait.AppOff)]
    [InlineData(NoteAutoWait.ClientSwitchedOff)]
    public void WhatWasTurnedOnAgainIsNotCalledOff(NoteAutoWait wait)
    {
        NoteLine Shown(bool isOn) => NoteAutoText.Shown(
            State(wait) with { Client = Alex with { AutomaticSince = isOn ? Now : null } },
            isAnythingAutomatic: true,
            Now,
            _ => new(NotePageStatus.NotSent, isOn, CanSend: true, HasNote: false),
            _ => false).Line!;

        Assert.Contains("off", Shown(isOn: false).Text, StringComparison.Ordinal);
        Assert.Equal("This meeting is no longer sent by itself.", Shown(isOn: true).Text);
        Assert.Equal(NoteLineAction.SendNotes, Assert.Single(Shown(isOn: true).Buttons).Action);
    }

    // When this fails, the page names a client that was removed as an empty word.
    [Fact]
    public void ARemovedClientIsNotNamed()
    {
        var line = NoteAutoText.Shown(
            State(NoteAutoWait.ClientSwitchedOff) with { Client = null }, true, Now, _ => null, _ => false).Line!;
        Assert.Equal("This meeting is no longer sent by itself.", line.Text);
    }

    // When this fails, a button pressed after a restart writes the note into a folder of the same name in another vault.
    [Fact]
    public void AfterARestartANoteGoesOnlyWhereItWasMeantToGo()
    {
        var id = Guid.NewGuid();
        var again = new NoteAsk(new NoteSendRequest(id, Place.Folder, KeepAsDefault: false));
        var create = new NoteAsk(again.Send! with { CreateFolder = true });
        Assert.Null(NoteAsk.At(again, NoteApp.Obsidian, Place));
        Assert.Null(NoteAsk.At(create, NoteApp.Obsidian, Place with { Folder = "Other" }));
        Assert.Equal(
            new NoteSendRequest(id, CreateFolder: true, KeepAsDefault: false, Place: Place),
            NoteAsk.At(create, NoteApp.Obsidian, Place)!.Send);
        Assert.Equal(Place, NoteAsk.At(again, NoteApp.Notion, Place)!.Send!.Place);
    }

    // When this fails, a meeting that is never sent shows nothing, or two lines speak of one note.
    [Fact]
    public void AnUnconfirmedNoteIsSaidOnce()
    {
        NoteLine? Line(NotePageStatus? status, NoteSendReason? reason = NoteSendReason.Unsure) => NoteAutoText.Shown(
            State(NoteAutoWait.Unsure, reason),
            isAnythingAutomatic: true,
            Now,
            _ => status is { } known ? new(known, IsOn: true, CanSend: true, HasNote: false) : null,
            _ => false).Line;

        Assert.Equal(NoteLineAction.SendAgainThere, Assert.Single(Line(NotePageStatus.NotSent)!.Buttons).Action);
        Assert.Null(Line(null));
        Assert.Null(Line(NotePageStatus.Sending));
        Assert.Null(Line(NotePageStatus.Sent));
        Assert.Null(Line(NotePageStatus.NotSent, reason: null)); // the write left open is in another app
    }

    // When this fails, the Send dialog hides a folder, or two vaults' folders look the same.
    [Fact]
    public void AClientsPlaceHidesNoFolderOfTheVaultInUse()
    {
        static NoteClientPlace In(string vault, string folder) => new(NoteApp.Obsidian, vault, vault, folder, folder);
        static string[] Labels(NoteClientPlace? start, params string[] folders) =>
            MeetingNoteAppsText.PlaceChoices(start, folders.Select(folder => In("Home", folder)).ToArray())
                .Select(choice => choice.Label).ToArray();

        Assert.Equal(["Meetings (Work)", "Meetings", "Calls"], Labels(In("Work", "Meetings"), "Meetings", "Calls"));
        Assert.Equal(["Clients/Alex", "Meetings", "Calls"], Labels(In("Home", "Clients/Alex"), "Meetings", "Calls", "clients/alex"));
        Assert.Equal(["Meetings", "Calls"], Labels(null, "Meetings", "Calls"));
    }

    // When this fails, a person's future notes go out though they never ticked it, or not though they did.
    [Fact]
    public void OnlyTheTickSavesTheClientWithTheChosenPlace()
    {
        var root = Directory.CreateTempSubdirectory("ew-auto-wire-").FullName;
        try
        {
            var id = Guid.NewGuid();
            var offer = new NoteClientMatch(NoteClientMatchKind.NoClient, OfferName: "Sam Stone", OfferNumber: "4915112345678");
            var plain = NoteAsk.To(id, Place, offer, remember: false);
            Assert.Null(plain.Client);
            Assert.Equal(new NoteSendRequest(id, KeepAsDefault: false, Place: Place), plain.Send);
            Assert.Null(NoteAsk.To(id, Place, new(NoteClientMatchKind.OneClient, Alex), remember: true).Client);

            var ticked = NoteAsk.To(id, Place, offer, remember: true);
            // A first try that failed keeps the tick and the place for the next one.
            var again = NoteAsk.For(NoteLineAction.CreateFolder, id, ticked, null, "Clients/Alex")!;
            Assert.Equal(ticked.Client, again.Client);
            Assert.Equal(Place, again.Send!.Place);

            var clients = new NoteClientStore(root);
            var client = again.Client!;
            Assert.NotNull(clients.Save(client.Name, client.Number, client.Place, automatic: true));
            var saved = Assert.Single(clients.Read().Setup.Clients);
            Assert.Equal(("Sam Stone", Place), (saved.Name, saved.Place));
            Assert.NotNull(saved.AutomaticSince);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // When this fails, a note goes out without the words the person is typing.
    [Fact]
    public async Task NotesCountAsSavedOnlyOnceTheyAreOnTheDisk()
    {
        var id = Guid.NewGuid();
        var write = new TaskCompletionSource<bool>();
        var notes = new MeetingNotesDraft(_ => Task.FromResult<string?>("old"), (_, _) => write.Task);
        var told = new List<Guid>();
        notes.BecameSaved += told.Add;
        Task<bool> IsSaved() => Task.Run(() => notes.IsSaved(id));
        using var editor = await notes.OpenAsync(id);
        Assert.True(await IsSaved());

        editor.Type("new");
        Assert.False(await IsSaved());

        var refused = notes.FlushAsync(id);
        editor.Type("old"); // typed back while the write is out
        Assert.False(await IsSaved());
        editor.Type("newer");
        write.SetResult(false);
        Assert.Equal(MeetingPageSave.Refused, await refused);
        Assert.False(await IsSaved());
        Assert.Empty(told);

        write = new();
        write.SetResult(true);
        Assert.Equal(MeetingPageSave.Saved, await notes.FlushAsync(id));
        Assert.True(await IsSaved());
        Assert.Equal([id], told);
    }

    // When this fails, notes that could go stay until the next start, or one leaves while the app closes.
    [Fact]
    public void TheAppWakesTheSenderForEachChangeAndStopsItOnExit()
    {
        var app = AppSource("App.Meetings.cs");
        InOrder(app, "new NoteAutoSender(", "IsSaved(id)", "SummaryUserName", "MeetingUpdated += updated => WakeNoteSends(updated)");
        InOrder(app, "void StartMeetingStartupInitialization()", "WakeNoteSends();");
        InOrder(app, "Task DisposeMeetingsAsync()", "_noteAuto?.Dispose();", "_meetingStore?.Dispose()");
        foreach (var change in new[] { "svc.GenerateSummaryAsync(", "store.SetActionItemAsync(", "svc.AcceptCandidateAsync(", "svc.KeepCurrentAsync(" })
        {
            var at = app.IndexOf(change, StringComparison.Ordinal);
            Assert.True(at > 0, change);
            Assert.Contains("ThenWakeNoteSendsAsync(", app[(at - 90)..at], StringComparison.Ordinal);
        }

        InOrder(AppSource("MainWindow.NoteApps.cs"), "Task NoteSetupChangedAsync(", "_noteAuto?.WakeAsync()");
        InOrder(AppSource("MainWindow.NoteAutoSend.cs"), "BecameSaved += WakeNoteAuto", "_noteAuto?.WakeAsync(meetingId)");
        InOrder(AppSource("MainWindow.Meetings.cs"), "HoldNoteSendsAsync(id)", "DeleteAudioAsync(id)", "void ShutdownMeetingsUi()", "WatchNoteAuto(null)");
    }

    private static NoteAutoState State(NoteAutoWait wait, NoteSendReason? reason = null) => new(wait, reason, Place, Alex);

    private static void InOrder(string source, params string[] parts)
    {
        var at = 0;
        foreach (var part in parts)
        {
            var next = source.IndexOf(part, at, StringComparison.Ordinal);
            Assert.True(next >= 0, $"'{part}' is missing or comes too early.");
            at = next + part.Length;
        }
    }

    private static string AppSource(string file)
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "EnviousWispr.Windows.slnx")))
        {
            folder = folder.Parent;
        }

        return File.ReadAllText(Path.Combine(folder!.FullName, "src", "Production", "EnviousWispr.App", file));
    }
}
