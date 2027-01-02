using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.NoteApps;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.NoteApps;
using EnviousWispr.Services.Meetings;

namespace EnviousWispr.Architecture.Tests;

public sealed class MeetingNoteSendTests : IAsyncLifetime, IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ew-842-").FullName;
    private readonly List<NoteSendEvent> _events = [];
    private readonly HandClock _clock = new();
    private readonly Guid _id = Guid.NewGuid();
    private readonly MeetingStore _store;
    private readonly ObsidianDestination _obsidian;
    private readonly NoteSendService _service;
    private readonly string _vault;
    private Func<string, bool> _recycle = _ => true;

    public MeetingNoteSendTests()
    {
        _store = new(Path.Combine(_root, "Meetings"));
        _vault = Vault("Vault");
        _obsidian = Obsidian(_clock);
        _service = new(Options(), _obsidian, _clock);
    }

    private string FirstNote => Path.Combine(_vault, "Meetings", "2026-12-23 Pricing review.md");

    private string RecordPath => Path.Combine(_store.GetMeetingDirectory(_id), "sent-notes.json");

    public async Task InitializeAsync()
    {
        var made = new DateTimeOffset(new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Local));
        await _store.SaveRecordAsync(
            MeetingRecord.CreateNew(_id, Guid.NewGuid(), made, FinalAsrEngine.Parakeet, "Pricing review") with
            {
                State = MeetingLifecycleState.Ready,
            });
        await _store.SaveSummaryAsync(_id, "## Decisions\n- go");
        await _store.SaveNotesAsync(_id, "my note");
        Assert.True(_obsidian.SaveSetup(new(new ObsidianSetup(true, NoteParts.Default, _vault, "Meetings"))));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        _store.Dispose();
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_root, recursive: true);
    }

    // The user's summary does not vanish from the note because something held its file for a moment.
    [Fact]
    public async Task ASummaryThatCannotBeOpenedStopsTheUpdate()
    {
        await Send();
        var before = await File.ReadAllTextAsync(FirstNote);
        await _store.SaveNotesAsync(_id, "newer");

        using (new FileStream(Path.Combine(_store.GetMeetingDirectory(_id), "summary.md"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(NoteSendReason.WriteFailed, (await _service.UpdateAsync(_id, replaceEdits: false)).Reason);
        }

        Assert.Equal(before, await File.ReadAllTextAsync(FirstNote));
    }

    // The user keeps what they saved in Obsidian while the update was being written.
    [Fact]
    public void AnEditSavedDuringTheSwapIsPutBack()
    {
        var note = Path.Combine(_vault, "note.md");
        var replacement = Path.Combine(_vault, ".new.tmp");
        File.WriteAllText(note, "what we read");
        var read = ObsidianNoteFiles.Hash(File.ReadAllBytes(note));

        File.WriteAllText(note, "their newer words");
        File.WriteAllText(replacement, "ours");
        Assert.False(ObsidianNoteFiles.Swap(replacement, note, read));
        Assert.Equal("their newer words", File.ReadAllText(note));

        File.WriteAllText(replacement, "ours");
        Assert.True(ObsidianNoteFiles.Swap(replacement, note, ObsidianNoteFiles.Hash(File.ReadAllBytes(note))));
        Assert.Equal("ours", File.ReadAllText(note));
        Assert.Equal([note], Directory.GetFiles(_vault));
    }

    // The user's "Open" never lands on somebody else's file that took the note's old name.
    [Fact]
    public async Task AnotherFileUnderTheOldNameIsNotTakenForTheNote()
    {
        await Send();
        var moved = Path.Combine(_vault, "moved.md");
        File.Move(FirstNote, moved);
        await File.WriteAllTextAsync(FirstNote, "something else");

        Assert.Equal(moved, (await _service.GetStateAsync(_id)).FilePath);
    }

    // The user's "Try again" after a restart still makes the second copy that failed.
    [Fact]
    public async Task AFailedSecondCopyIsRememberedAsOne()
    {
        await Send();
        Assert.Equal(NoteSendReason.FolderMissing, (await _service.SendAsync(new(_id, "Gone", Again: true))).Reason);

        var state = await new NoteSendService(Options(), _obsidian, _clock).GetStateAsync(_id);

        Assert.Equal((NotePageStatus.Failed, true), (state.Status, state.FailedSecondCopy));
    }

    // The user sees the folder they chose before in the same vault, and the default in another one.
    [Fact]
    public async Task ASetupKeepsItsFolderOnlyInTheSameVaultAndOffersOnlyAVaultThatIsThere()
    {
        Assert.True(_obsidian.SaveSetup(new(new ObsidianSetup(true, NoteParts.Default, _vault, "Calls"))));
        Assert.True(_obsidian.TurnOffObsidian());
        Assert.False(_obsidian.ReadSetup().Setup.Obsidian!.IsOn);
        Assert.True(_obsidian.SaveObsidian(_vault, NoteParts.Default));
        var since = _obsidian.ReadSetup().Setup.Obsidian!.OnSince;
        Assert.NotNull(since);
        Assert.Equal((true, "Calls"), (_obsidian.ReadSetup().Setup.Obsidian!.IsOn, _obsidian.ReadSetup().Setup.Obsidian!.Folder));
        Assert.Equal(_vault, (await _obsidian.FindVaultsAsync(_vault)).Offer);

        Assert.True(_obsidian.SaveObsidian(Vault("Other"), NoteParts.Default));
        Assert.Equal(("Meetings", since), (_obsidian.ReadSetup().Setup.Obsidian!.Folder, _obsidian.ReadSetup().Setup.Obsidian!.OnSince));
        Assert.Null((await _obsidian.FindVaultsAsync(Path.Combine(_root, "gone"))).Offer);
    }

    // The user sees "Open" go to the note where they put it, not to the place it was first saved.
    [Fact]
    public async Task ANoteMovedInTheVaultIsFoundAgain()
    {
        await Send();
        var moved = Path.Combine(_vault, "Archive", "renamed.md");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.Move(FirstNote, moved);

        var state = await _service.GetStateAsync(_id);

        Assert.Equal((NotePageStatus.Sent, moved, "Archive"), (state.Status, state.FilePath, state.Folder));
    }

    [Fact]
    public async Task AMeetingIsSentOnceAndUpdatedInTheSameFile()
    {
        var sent = await Send();

        Assert.Equal((NoteSendOutcome.Done, FirstNote, "Meetings"), (sent.Outcome, sent.FilePath, sent.Folder));
        Assert.Equal(
            $"---\ndate: 2026-12-23\nenviousmeet-id: {IdIn(FirstNote)}\n---\n\n# Pricing review\n\n## Decisions\n\n- go\n\n"
            + "## My notes\n\nmy note\n",
            await File.ReadAllTextAsync(FirstNote));
        Assert.Equal(sent, await Send());
        Assert.Single(Directory.GetFiles(Path.Combine(_vault, "Meetings")));
        var state = await _service.GetStateAsync(_id);
        Assert.Equal((NotePageStatus.Sent, true, true, "Meetings"), (state.Status, state.HasNote, state.CanSend, state.Folder));

        await _store.SaveNotesAsync(_id, "newer note");
        Assert.Equal(NotePageStatus.ChangedSinceSent, (await _service.GetStateAsync(_id)).Status);
        Assert.Equal(FirstNote, (await _service.UpdateAsync(_id, replaceEdits: false)).FilePath);
        Assert.Contains("newer note", await File.ReadAllTextAsync(FirstNote), StringComparison.Ordinal);
        Assert.Equal(NotePageStatus.Sent, (await _service.GetStateAsync(_id)).Status);
        NoteSendEvent[] counted =
        [
            new(false, NoteSendOutcome.Done, null),
            new(true, NoteSendOutcome.Done, null),
        ];
        Assert.Equal(counted, _events);
    }

    [Fact]
    public async Task AChangeIsOfferedOnlyWhileAnUpdateCouldMakeANote()
    {
        await Send();
        await _store.SaveNotesAsync(_id, "newer note");
        var setup = _obsidian.ReadSetup().Setup.Obsidian!;
        async Task<(NotePageStatus, bool)> StateWith(ObsidianSetup changed)
        {
            Assert.True(_obsidian.SaveSetup(new(changed)));
            var state = await _service.GetStateAsync(_id);
            return (state.Status, state.CanSend);
        }

        Assert.Equal((NotePageStatus.Sent, false), await StateWith(setup with { IsOn = false }));
        // This meeting has no transcript, so these parts make no note.
        var noText = new NoteParts(Summary: false, OwnNotes: false, Transcript: true);
        Assert.Equal((NotePageStatus.Sent, false), await StateWith(setup with { Parts = noText }));
        Assert.Equal((NotePageStatus.ChangedSinceSent, true), await StateWith(setup));
    }

    // The user sees the names they typed in the note, and a name typed after sending marks it as changed.
    [Fact]
    public async Task ATypedSpeakerNameIsSentAndARenameIsAChange()
    {
        var record = (await _store.TryGetAsync(_id))! with
        {
            Turns = [new(Guid.NewGuid(), MeetingTrackKind.System, 0, 1_000, "hello", Voice: 1)],
            SpeakerNames = new Dictionary<int, string> { [1] = "Alex" },
        };
        await _store.SaveRecordAsync(record);
        Assert.True(_obsidian.SaveObsidian(_vault, new NoteParts(Summary: true, OwnNotes: true, Transcript: true)));
        await Send();
        Assert.Contains("00:00 Alex: hello", await File.ReadAllTextAsync(FirstNote), StringComparison.Ordinal);

        await _store.SaveRecordAsync(record with { SpeakerNames = new Dictionary<int, string> { [1] = "Sam" } });

        Assert.Equal(NotePageStatus.ChangedSinceSent, (await _service.GetStateAsync(_id)).Status);
    }

    [Fact]
    public async Task ANoteThePersonEditedIsReplacedOnlyAfterASafeCopy()
    {
        await Send();
        await File.AppendAllTextAsync(FirstNote, "mine");
        var edited = await File.ReadAllTextAsync(FirstNote);

        Assert.Equal(NoteSendOutcome.Conflict, (await _service.UpdateAsync(_id, replaceEdits: false)).Outcome);
        _recycle = _ => false;
        Assert.Equal(NoteSendReason.WriteFailed, (await _service.UpdateAsync(_id, replaceEdits: true)).Reason);
        Assert.Equal(edited, await File.ReadAllTextAsync(FirstNote));

        string? copied = null;
        _recycle = path =>
        {
            copied = File.ReadAllText(path);
            return true;
        };
        Assert.True((await _service.UpdateAsync(_id, replaceEdits: true)).Succeeded);
        Assert.Equal(edited, copied);
        Assert.DoesNotContain("mine", await File.ReadAllTextAsync(FirstNote), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATakenNameIsNeverWrittenOver()
    {
        Directory.CreateDirectory(Path.Combine(_vault, "Meetings"));
        await File.WriteAllTextAsync(FirstNote, "somebody else's");

        var sent = await Send();

        Assert.Equal(Path.Combine(_vault, "Meetings", "2026-12-23 Pricing review 2.md"), sent.FilePath);
        Assert.Equal("somebody else's", await File.ReadAllTextAsync(FirstNote));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(_vault, "Meetings")).Length);
    }

    [Fact]
    public async Task ANoteIsFoundByItsIdAndTwoOrNoneAreNotGuessed()
    {
        await Send();
        var moved = Path.Combine(Directory.CreateDirectory(Path.Combine(_vault, "Archive")).FullName, "Renamed.md");
        File.Move(FirstNote, moved);
        await File.WriteAllTextAsync(FirstNote, "another file at the old path");
        Assert.Equal(moved, (await _service.UpdateAsync(_id, replaceEdits: false)).FilePath);
        Assert.Equal("another file at the old path", await File.ReadAllTextAsync(FirstNote));

        var copy = Path.Combine(_vault, "Copy.md");
        File.Copy(moved, copy);
        File.Move(moved, Path.Combine(_vault, "Other.md"));
        var two = await _service.UpdateAsync(_id, replaceEdits: false);
        Assert.Equal((NoteSendOutcome.Unsure, NoteSendReason.Unsure), (two.Outcome, two.Reason));

        File.Delete(copy);
        File.Delete(Path.Combine(_vault, "Other.md"));
        Assert.Equal(NoteSendReason.NoteMissing, (await _service.UpdateAsync(_id, replaceEdits: false)).Reason);
        var state = await _service.GetStateAsync(_id);
        Assert.Equal((NotePageStatus.Failed, NoteSendReason.NoteMissing, true), (state.Status, state.Reason, state.HasNote));
        Assert.True((await _service.SendAsync(new(_id, Again: true))).Succeeded);
        Assert.Equal(NotePageStatus.Sent, (await _service.GetStateAsync(_id)).Status);
    }

    [Fact]
    public async Task AChosenFolderIsSavedAndOnlyMadeWhenAsked()
    {
        var gone = await _service.SendAsync(new(_id, "Work/Notes"));
        Assert.Equal((NoteSendReason.FolderMissing, "Work/Notes"), (gone.Reason, gone.Folder));
        Assert.Equal("Work/Notes", _obsidian.ReadSetup().Setup.Obsidian!.Folder);
        Assert.False(Directory.Exists(Path.Combine(_vault, "Work")));
        var state = await _service.GetStateAsync(_id);
        Assert.Equal((NotePageStatus.Failed, "Work/Notes", false), (state.Status, state.Folder, state.HasNote));

        var made = await _service.SendAsync(new(_id, CreateFolder: true));
        Assert.Equal(Path.Combine(_vault, "Work", "Notes", "2026-12-23 Pricing review.md"), made.FilePath);
    }

    // The user's next note still goes to the folder they set up, after one went to a client's folder.
    [Fact]
    public async Task AFolderForOneNoteLeavesTheSavedOneAlone()
    {
        Directory.CreateDirectory(Path.Combine(_vault, "Clients", "Acme"));
        var place = _obsidian.PlaceOf("Clients/Acme")!;

        var sent = await _service.SendAsync(new(_id, KeepAsDefault: false, Place: place, Parts: new(true, false, false)));
        Assert.Equal(Path.Combine(_vault, "Clients", "Acme", "2026-12-23 Pricing review.md"), sent.FilePath);
        Assert.DoesNotContain("my note", await File.ReadAllTextAsync(sent.FilePath!), StringComparison.Ordinal);
        Assert.True((await _service.SendAsync(new(_id, "Clients/Acme", Again: true, KeepAsDefault: false))).Succeeded);

        Assert.Equal(new(true, NoteParts.Default, _vault, "Meetings"), _obsidian.ReadSetup().Setup.Obsidian);
        Assert.Equal(
            NoteSendReason.NotSetUp,
            (await _service.SendAsync(new(_id, Again: true, Place: place with { App = NoteApp.Notion }))).Reason);
    }

    // The user can take a note back: a copy is in the Recycle Bin, and words they added in Obsidian stay.
    [Fact]
    public async Task ANoteIsRemovedOnlyWhileItIsAsWeLeftIt()
    {
        await Send();
        var written = await File.ReadAllTextAsync(FirstNote);
        await File.AppendAllTextAsync(FirstNote, "mine");
        Assert.Equal(NoteSendOutcome.Conflict, (await _service.RemoveAsync(_id)).Outcome);
        Assert.EndsWith("mine", await File.ReadAllTextAsync(FirstNote), StringComparison.Ordinal);

        await File.WriteAllTextAsync(FirstNote, written);
        _recycle = _ => false;
        Assert.Equal(NoteSendReason.WriteFailed, (await _service.RemoveAsync(_id)).Reason);
        Assert.True(File.Exists(FirstNote));

        // Saved in Obsidian while the copy was being made.
        _recycle = path =>
        {
            File.AppendAllText(path, "late");
            return true;
        };
        Assert.Equal(NoteSendOutcome.Conflict, (await _service.RemoveAsync(_id)).Outcome);
        Assert.EndsWith("late", await File.ReadAllTextAsync(FirstNote), StringComparison.Ordinal);

        await File.WriteAllTextAsync(FirstNote, written);
        string? copied = null;
        _recycle = path =>
        {
            copied = File.ReadAllText(path);
            return true;
        };
        Assert.Equal((NoteSendOutcome.Done, "Meetings"), ((await _service.RemoveAsync(_id)) is var done ? (done.Outcome, done.Folder) : default));
        Assert.Equal(written, copied);
        Assert.Empty(Directory.GetFiles(Path.Combine(_vault, "Meetings")));
        Assert.Equal((NotePageStatus.NotSent, false), ((await _service.GetStateAsync(_id)) is var state ? (state.Status, state.HasNote) : default));
        Assert.True(Record().Removed);
        Assert.Single(_events);

        Assert.Equal(NoteSendReason.NoteMissing, (await _service.RemoveAsync(_id)).Reason);
        Assert.True((await Send()).Succeeded);
    }

    // The user deleted the note in Obsidian first: taking it back then works, and the meeting no longer shows as sent.
    [Fact]
    public async Task TakingBackANoteThatIsAlreadyGoneWorks()
    {
        await Send();
        File.Delete(FirstNote);

        var removed = await _service.RemoveAsync(_id);

        Assert.Equal((NoteSendOutcome.Done, null, "Meetings"), (removed.Outcome, removed.Reason, removed.Folder));
        Assert.Equal((NotePageStatus.NotSent, false), ((await _service.GetStateAsync(_id)) is var state ? (state.Status, state.HasNote) : default));
        Assert.True(Record().Removed);
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("a/../../outside")]
    [InlineData("\\rooted")]
    [InlineData(".obsidian")]
    public async Task AFolderThatCouldLeaveTheVaultIsRefused(string folder)
    {
        Assert.Equal(NoteSendReason.WriteFailed, (await _service.SendAsync(new(_id, folder, CreateFolder: true))).Reason);

        Assert.Equal("Meetings", _obsidian.ReadSetup().Setup.Obsidian!.Folder);
        Assert.Empty(Directory.GetFiles(_vault, "*.md", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(Path.Combine(_root, "outside")));
    }

    [Fact]
    public async Task AVaultThatIsGoneIsNeverMadeAndALockedNoteSaysSo()
    {
        await Send();
        File.SetAttributes(FirstNote, FileAttributes.ReadOnly);
        await _store.SaveNotesAsync(_id, "newer");
        Assert.Equal(NoteSendReason.NoteLocked, (await _service.UpdateAsync(_id, replaceEdits: false)).Reason);

        Directory.Delete(Path.Combine(_vault, ".obsidian"));
        var gone = await _service.SendAsync(new(_id, Again: true));
        Assert.Equal(NoteSendReason.VaultMissing, gone.Reason);
        Assert.False(Directory.Exists(Path.Combine(_vault, ".obsidian")));
        Assert.Single(Directory.GetFiles(Path.Combine(_vault, "Meetings")));
    }

    [Fact]
    public async Task ANoteWhoseRecordCouldNotBeSavedIsAdoptedLater()
    {
        await Send();
        await _store.SaveNotesAsync(_id, "newer");
        _recycle = _ =>
        {
            File.SetAttributes(RecordPath, FileAttributes.ReadOnly);
            return true;
        };

        var result = await _service.UpdateAsync(_id, replaceEdits: true);

        Assert.Equal((NoteSendOutcome.Unsure, NoteSendReason.RecordNotSaved), (result.Outcome, result.Reason));
        File.SetAttributes(RecordPath, FileAttributes.Normal);
        Assert.Equal(NotePageStatus.Sent, (await _service.GetStateAsync(_id)).Status);
        Assert.True((await _service.UpdateAsync(_id, replaceEdits: false)).Succeeded);
    }

    [Fact]
    public async Task APendingNoteThatArrivedIsAdoptedNotSentAgain()
    {
        var pending = Guid.NewGuid();
        await LeavePending(pending, _vault);
        var arrived = Path.Combine(_vault, "Arrived.md");
        await File.WriteAllTextAsync(arrived, $"---\nenviousmeet-id: {pending}\n---\n");

        Assert.Equal(arrived, (await Send()).FilePath);
        Assert.False(Directory.Exists(Path.Combine(_vault, "Meetings")));
        Assert.Single(_events);
    }

    [Fact]
    public async Task APendingNoteProvenAbsentIsMadeWithTheSameId()
    {
        var pending = Guid.NewGuid();
        await LeavePending(pending, _vault);
        Assert.Equal(NotePageStatus.NotSent, (await _service.GetStateAsync(_id)).Status);

        Assert.True((await Send()).Succeeded);
        Assert.Equal(pending.ToString(), IdIn(FirstNote));
    }

    [Fact]
    public async Task APendingNoteThatCannotBeLookedForWaitsForThePersonsWord()
    {
        var pending = Guid.NewGuid();
        await LeavePending(pending, Path.Combine(_root, "asleep"));

        var state = await _service.GetStateAsync(_id);
        Assert.Equal((NotePageStatus.Failed, NoteSendReason.Unsure), (state.Status, state.Reason));
        Assert.Equal(NoteSendReason.Unsure, (await Send()).Reason);
        Assert.False(Directory.Exists(Path.Combine(_vault, "Meetings")));
        Assert.True((await _service.SendAsync(new(_id, Again: true))).Succeeded);
        Assert.NotEqual(pending.ToString(), IdIn(FirstNote));
    }

    [Fact]
    public async Task AWritePastItsLimitIsUnsureAndNoSecondCopyIsMadeBesideIt()
    {
        using var write = await BlockedUpdate();
        Assert.Equal(NotePageStatus.Sending, (await _service.GetStateAsync(_id)).Status);

        _clock.Expire();
        Assert.Equal(NoteSendReason.Unsure, (await write.Result).Reason);
        _clock.Rewind();
        Assert.Equal(NotePageStatus.Failed, (await _service.GetStateAsync(_id)).Status);
        Assert.Equal(NoteSendReason.Unsure, (await _service.SendAsync(new(_id, Again: true))).Reason);

        write.Release();
        (await _service.HoldAsync(_id).WaitAsync(TimeSpan.FromSeconds(10))).Dispose();
        Assert.Equal(NotePageStatus.Sent, (await _service.GetStateAsync(_id)).Status);
        Assert.Single(Directory.GetFiles(Path.Combine(_vault, "Meetings")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHoldWaitsForTheRunningSendAndRefusesNewOnes(bool everyMeeting)
    {
        using var write = await BlockedUpdate();

        var holding = _service.HoldAsync(everyMeeting ? null : _id);
        Assert.False(holding.IsCompleted);
        var refused = await _service.SendAsync(new(_id, Again: true));
        Assert.Equal(NoteSendOutcome.Failed, refused.Outcome);
        write.Release();
        Assert.True((await write.Result).Succeeded);
        using (await holding.WaitAsync(TimeSpan.FromSeconds(10)))
        {
            await _store.DeleteMeetingAsync(_id);
        }

        Assert.Equal(2, _events.Count);
        Assert.Equal(NoteSendReason.NothingToSend, (await Send()).Reason);
        Assert.False(Directory.Exists(_store.GetMeetingDirectory(_id)));
    }

    [Theory]
    [InlineData("{\"formatVersion\":2,\"obsidian\":{\"shape\":1}}")]
    [InlineData("{damaged")]
    public async Task ARecordThisVersionCannotReadIsLeftAlone(string record)
    {
        await File.WriteAllTextAsync(RecordPath, record);

        Assert.Equal(NoteSendReason.NewerVersion, (await Send()).Reason);
        Assert.Equal(NotePageStatus.NewerVersion, (await _service.GetStateAsync(_id)).Status);
        Assert.Equal(record, await File.ReadAllTextAsync(RecordPath));
        Assert.False(Directory.Exists(Path.Combine(_vault, "Meetings")));
    }

    [Fact]
    public void ASetupFileThatIsDamagedIsKeptAsideAndANewerOneIsNeverWrittenOver()
    {
        var path = Path.Combine(_root, "note-apps.json");
        var saved = Obsidian(TimeProvider.System).ReadSetup();
        Assert.Equal((NoteAppsStoreState.Ready, _vault, "Meetings"), (saved.State, saved.Setup.Obsidian!.VaultPath, saved.Setup.Obsidian.Folder));

        File.WriteAllText(path, "{damaged");
        Assert.Equal(new(NoteAppsSetup.Empty, NoteAppsStoreState.Unreadable), _obsidian.ReadSetup());
        Assert.Equal(NoteAppsStoreState.Unreadable, _obsidian.ReadSetup().State);
        Assert.Equal("{damaged", File.ReadAllText(Assert.Single(Directory.GetFiles(_root, "note-apps.damaged-*.json"))));
        Assert.True(_obsidian.SaveSetup(saved.Setup));
        Assert.Equal(NoteAppsStoreState.Ready, _obsidian.ReadSetup().State);

        const string newer = "{\"formatVersion\":2,\"obsidian\":{\"isOn\":true}}";
        File.WriteAllText(path, newer);
        Assert.Equal(NoteAppsStoreState.NewerVersion, _obsidian.ReadSetup().State);
        Assert.False(_obsidian.SaveSetup(saved.Setup));
        Assert.Equal(newer, File.ReadAllText(path));
    }

    [Fact]
    public async Task TheListHasOnlyVaultsOpenThenNewestAndTheirFoldersToThreeLevels()
    {
        var (old, recent, open) = (Vault("old"), Vault("recent"), Vault("open"));
        var list = Path.Combine(_root, "roaming", "obsidian", "obsidian.json");
        Directory.CreateDirectory(Path.GetDirectoryName(list)!);
        static string Entry(string path, int ts, string open = "false") =>
            $"{{\"path\":\"{path.Replace("\\", "\\\\", StringComparison.Ordinal)}\",\"ts\":{ts},\"open\":{open}}}";
        await File.WriteAllTextAsync(
            list,
            $"{{\"vaults\":{{\"a\":{Entry(old, 1)},\"b\":{Entry(recent, 5)},\"c\":{Entry(open, 0, "true")},"
            + $"\"d\":{Entry(Path.Combine(_root, "not-a-vault"), 9)}}}}}");

        string[] vaults = [open, recent, old];
        Assert.Equal(vaults, (await _obsidian.FindVaultsAsync()).Vaults);
        Directory.CreateDirectory(Path.Combine(open, "B"));
        Directory.CreateDirectory(Path.Combine(open, "a", "inner", "deep", "deeper"));
        Directory.CreateDirectory(Path.Combine(open, ".trash"));
        string[] folders = ["", "a", "a/inner", "a/inner/deep", "B"];
        Assert.Equal(folders, (await _obsidian.ListFoldersAsync(open))!);
        Assert.Null(await _obsidian.ListFoldersAsync(_root));
        Assert.True(await _obsidian.IsVaultAsync(open));
        Assert.False(await _obsidian.IsVaultAsync(_root));
    }

    private NoteSendOptions Options() => new(_store, _events.Add);

    private ObsidianDestination Obsidian(TimeProvider time) =>
        new(_root, Path.Combine(_root, "roaming"), path => _recycle(path), time);

    private string Vault(string name)
    {
        var vault = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(vault, ".obsidian"));
        return vault;
    }

    private Task<NoteSendResult> Send() => _service.SendAsync(new(_id));

    private static string IdIn(string path) =>
        File.ReadLines(path).First(line => line.StartsWith("enviousmeet-id: ", StringComparison.Ordinal))[16..];

    // The record as a crash between the outside write and its answer leaves it.
    private Task LeavePending(Guid noteId, string vault) =>
        File.WriteAllTextAsync(
            RecordPath,
            $"{{\"formatVersion\":1,\"obsidian\":{{\"pending\":{{\"noteId\":\"{noteId}\",\"vaultPath\":\""
            + $"{vault.Replace("\\", "\\\\", StringComparison.Ordinal)}\",\"folder\":\"Meetings\",\"fileHash\":\"x\","
            + "\"sourceHash\":\"y\",\"parts\":{\"summary\":true,\"ownNotes\":true,\"transcript\":false}}}}");

    // An update held inside its write, at the Recycle Bin.
    private async Task<Blocked> BlockedUpdate()
    {
        await Send();
        var write = new Blocked();
        _recycle = _ => write.Wait();
        write.Result = _service.UpdateAsync(_id, replaceEdits: true);
        Assert.True(write.Entered.Wait(TimeSpan.FromSeconds(10)));
        return write;
    }

    private sealed class Blocked : IDisposable
    {
        private readonly ManualResetEventSlim _released = new();

        public ManualResetEventSlim Entered { get; } = new();

        public Task<NoteSendResult> Result { get; set; } = null!;

        public bool Wait()
        {
            Entered.Set();
            return _released.Wait(TimeSpan.FromSeconds(30));
        }

        public void Release() => _released.Set();

        // The events are left to the collector: a failed test may leave the write still waiting on them.
        public void Dispose() => Release();
    }

    /// <summary>A clock whose limits run out only when the test says so.</summary>
    [Theory]
    [InlineData(false, NoteSendReason.WriteFailed)]
    [InlineData(true, NoteSendReason.Unsure)]
    public async Task AWriteThatThrowsStaysPendingOnlyOnceItWasAllowed(bool allowed, NoteSendReason reason)
    {
        var service = Changed(draft => draft with
        {
            Write = mayWrite =>
            {
                Assert.True(!allowed || mayWrite());
                throw new InvalidOperationException();
            },
        });

        Assert.Equal(reason, (await service.SendAsync(new(_id))).Reason);

        Assert.Equal(allowed, Record().Pending is not null);
        Assert.Equal(reason, Assert.Single(_events).Reason);
    }

    [Fact]
    public async Task TheRecordKeepsTheTitleAndTheNamesToShow()
    {
        var fail = false;
        var service = Changed(draft => draft with
        {
            Title = "Pricing review",
            ShownFolder = "Team notes",
            ShownHome = "Acme",
            Write = fail
                ? _ => Task.FromResult(new NoteWritten(new(NoteSendOutcome.Failed, NoteSendReason.WriteFailed)))
                : draft.Write,
        });

        Assert.True((await service.SendAsync(new(_id))).Succeeded);
        var sent = Record();
        Assert.Equal(("Pricing review", "Team notes", "Acme"), (sent.Title, sent.ShownFolder, sent.ShownHome));
        fail = true;
        Assert.Equal("Team notes", (await service.SendAsync(new(_id, Again: true))).Folder);
        Assert.Equal("Meetings", (await _service.SendAsync(new(_id))).Folder);
    }

    [Fact]
    public async Task AFolderTheDestinationNamesIsKept()
    {
        var service = Changed(draft => draft with
        {
            Write = _ => Task.FromResult(new NoteWritten(
                new(NoteSendOutcome.Failed, NoteSendReason.WriteFailed, Folder: "Elsewhere"))),
        });

        Assert.Equal("Elsewhere", (await service.SendAsync(new(_id))).Folder);
    }

    [Fact]
    public async Task ASendWithoutTheTranscriptRecordsThePartsItSent()
    {
        var record = await _store.TryGetAsync(_id);
        await _store.SaveRecordAsync(record! with { TranscriptText = "spoken words" });
        Assert.True(_obsidian.SaveSetup(new(new ObsidianSetup(
            true, NoteParts.Default with { Transcript = true }, _vault, "Meetings"))));

        Assert.True((await _service.SendAsync(new(_id, WithoutTranscript: true))).Succeeded);

        Assert.DoesNotContain("spoken words", File.ReadAllText(FirstNote), StringComparison.Ordinal);
        Assert.Equal(NotePageStatus.Sent, (await _service.GetStateAsync(_id)).Status);
        Assert.DoesNotContain("\"title\"", File.ReadAllText(RecordPath), StringComparison.Ordinal);
        Assert.True((await _service.UpdateAsync(_id, replaceEdits: false, withoutTranscript: true)).Succeeded);
        Assert.DoesNotContain("spoken words", File.ReadAllText(FirstNote), StringComparison.Ordinal);
    }

    private SentNote Record()
    {
        var records = new SentNoteStore(((INoteDestination)_obsidian).RecordFile);
        Assert.True(records.TryRead(_store.GetMeetingDirectory(_id), out var sent));
        return sent;
    }

    private NoteSendService Changed(Func<NoteDraft, NoteDraft> change) =>
        new(Options(), new ChangedDrafts(_obsidian, change), _clock);

    // Obsidian, with each write made ready handed to the test first.
    private sealed class ChangedDrafts(INoteDestination inner, Func<NoteDraft, NoteDraft> change) : INoteDestination
    {
        public NoteApp App => inner.App;

        public NoteRecordFile RecordFile => inner.RecordFile;

        public bool LooksWhenShown => inner.LooksWhenShown;

        public NoteTarget? Target() => inner.Target();

        public string FolderName(SentNote sent) => sent.ShownFolder ?? inner.FolderName(sent);

        public (NotePlace? Place, NoteSendResult? Refused) PlaceNew(NoteSendRequest request)
        {
            var (place, refused) = inner.PlaceNew(request);
            return (place is null ? null : place with
            {
                DraftAsync = async (note, id) => change(await place.DraftAsync(note, id)),
            }, refused);
        }

        public (NotePlace? Place, NoteSendResult? Refused) PlaceUpdate(SentNote sent, bool replaceEdits) =>
            inner.PlaceUpdate(sent, replaceEdits);

        public Task<NoteLook?> LookForAsync(PendingNote pending, SentNote sent, bool updating) =>
            inner.LookForAsync(pending, sent, updating);

        public Task<string?> FollowAsync(SentNote sent) => inner.FollowAsync(sent);

        public NoteSendReason? Unavailable(NoteClientPlace place) => inner.Unavailable(place);

        public Task<NoteWritten> RemoveAsync(SentNote sent, Func<bool> mayWrite) => inner.RemoveAsync(sent, mayWrite);
    }

    internal sealed class HandClock : TimeProvider
    {
        private readonly List<Alarm> _alarms = [];
        private bool _expired;

        public void Expire()
        {
            lock (_alarms)
            {
                _expired = true;
                _alarms.ForEach(alarm => alarm.Ring());
            }
        }

        public void Rewind()
        {
            lock (_alarms)
            {
                _expired = false;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var alarm = new Alarm(this, () => callback(state));
            lock (_alarms)
            {
                _alarms.Add(alarm);
                if (_expired)
                {
                    alarm.Ring();
                }
            }

            return alarm;
        }

        private sealed class Alarm(HandClock clock, Action ring) : ITimer
        {
            public void Ring() => ThreadPool.QueueUserWorkItem(_ => ring());

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
                lock (clock._alarms)
                {
                    clock._alarms.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
