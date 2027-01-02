using System.Collections;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Core.Speakers;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.History;
using EnviousWispr.Services.Meetings;
using EnviousWispr.Services.Runtime;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Who said what in a meeting, and the names typed for them. Ref: #837.</summary>
public sealed class MeetingSpeakerTests : IDisposable
{
    private const string CallWords = "Hello there everyone. Good morning to you.";

    private static readonly float[] SixSeconds =
        [.. Enumerable.Range(0, 96_000).Select(i => MathF.Sin(i * 0.08f) * 0.3f)];

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ew-meet-837-");
    private readonly MeetingStore _store;
    private readonly SqliteHistoryStore _history;
    private readonly RuntimeResourceArbiter _arbiter = new();

    public MeetingSpeakerTests()
    {
        _store = new MeetingStore(Path.Combine(_root.FullName, "Meetings"));
        _history = new SqliteHistoryStore(Path.Combine(_root.FullName, "history.db"));
    }

    public void Dispose()
    {
        _arbiter.Dispose();
        _history.Dispose();
        _store.Dispose();
        _root.Delete(recursive: true);
    }

    [Fact]
    public void ALineTwoVoicesShareIsCutWhereTheVoiceChanges()
    {
        var mine = new MeetingTranscriptTurn(Guid.NewGuid(), MeetingTrackKind.Microphone, 3_100, 3_200, "Hm.", "Hm.");

        var division = MeetingSpeakers.Divide([CallTurn(), mine], MeetingTrackKind.System, TwoVoices(), said => said);

        Assert.Null(division.Problem);
        Assert.Equal(
            [("Hello there everyone.", (int?)1), ("Hm.", null), ("Good morning to you.", 2)],
            division.Turns!.Select(turn => (turn.Text, turn.Voice)));
        Assert.Equal((3_200L, 5_500L), (division.Turns![2].StartMs, division.Turns[2].EndMs));
    }

    [Fact]
    public void OneVoiceOnTheCallNeedsNoWordTimesAndOneAtTheMicrophoneStaysTheUser()
    {
        var call = new MeetingTranscriptTurn(Guid.NewGuid(), MeetingTrackKind.System, 0, 5_000, "No word times.");
        var room = call with { Track = MeetingTrackKind.Microphone };
        SpeakerSegment[] one = [new(1, 0, 5_000)];

        var onCall = MeetingSpeakers.Divide([call], MeetingTrackKind.System, one, said => said);
        var atMic = MeetingSpeakers.Divide([room], MeetingTrackKind.Microphone, one, said => said);

        Assert.Equal(1, Assert.Single(onCall.Turns!).Voice);
        Assert.Equal((null, null), (atMic.Turns, atMic.Problem));
    }

    [Fact]
    public void WhereNothingCanBeLabelledItSaysWhy()
    {
        var untimed = new MeetingTranscriptTurn(Guid.NewGuid(), MeetingTrackKind.System, 0, 6_000, CallWords);

        Assert.Equal(
            MeetingSpeakerState.NoWordTimes,
            MeetingSpeakers.Divide([untimed], MeetingTrackKind.System, TwoVoices(), said => said).Problem);
        Assert.Equal(
            MeetingSpeakerState.Failed,
            MeetingSpeakers.Divide([untimed], MeetingTrackKind.System, [], said => said).Problem);
    }

    [Fact]
    public void OneSidesSoundKeepsMeetingTimeWhereSoundIsMissing()
    {
        MeetingSegmentInfo[] segments = [new(1, "a.wav", 1_000, 16_000), new(2, "gone.wav", 3_000, 16_000), new(3, "c.wav", 4_000, 16_000)];
        var audio = MeetingSpeakers.SideAudio(
            "meeting",
            segments,
            path => path.EndsWith("gone.wav", StringComparison.Ordinal) ? null : [.. Enumerable.Repeat(1f, 16_000)],
            () => { });
        var heard = new List<float>();
        var buffer = new float[7_000];

        int read;
        while ((read = audio.Read(buffer)) > 0)
        {
            heard.AddRange(buffer.AsSpan(0, read));
        }

        Assert.Equal(TimeSpan.FromSeconds(5), audio.Duration);
        Assert.Equal(80_000, heard.Count);
        Assert.Equal([0f, 1f, 0f, 0f, 1f], Enumerable.Range(0, 5).Select(second => heard[(second * 16_000) + 8_000]));
    }

    [Fact]
    public void TwoVoicesGivenOneNameStayTwoAndAnEmptyNamePutsTheNumberBack()
    {
        var record = Divided();

        var named = MeetingSpeakers.WithName(MeetingSpeakers.WithName(record, 1, "Alex")!, 2, "Alex")!;
        var renamedMe = MeetingSpeakers.WithName(named, MeetingSpeakerLabel.You, "Sam")!;
        var back = MeetingSpeakers.WithName(renamedMe, 1, string.Empty)!;

        Assert.Equal([MeetingSpeakerLabel.You, 1, 2], MeetingSpeakers.Nameable(named));
        Assert.Equal(2, named.SpeakerNames!.Count);
        Assert.Contains("Sam: Hm.", renamedMe.TranscriptText, StringComparison.Ordinal);
        Assert.Contains("Speaker 1: Hello there everyone.", back.TranscriptText, StringComparison.Ordinal);
        Assert.Contains("Alex: Good morning to you.", back.TranscriptText, StringComparison.Ordinal);
        Assert.Equal(4, back.SpeakerRevision);
        Assert.Null(MeetingSpeakers.WithName(record, 3, "Nobody"));
    }

    [Fact]
    public void NamesFollowTheVoiceThatSharesMostOfItsTimeAndTheRestAreKeptAside()
    {
        MeetingTranscriptTurn Heard(int voice, long from, long to) =>
            new(Guid.NewGuid(), MeetingTrackKind.System, from, to, "Words.", Voice: voice);
        var names = new Dictionary<int, string> { [1] = "Alex", [2] = "Priya", [3] = "Jo", [MeetingSpeakerLabel.You] = "Sam" };

        // The new pass numbers Priya first, keeps Alex, and hears Jo's stretch split evenly between the two.
        var (carried, unplaced) = MeetingSpeakers.CarryNames(
            [Heard(1, 0, 10_000), Heard(2, 10_000, 30_000), Heard(3, 30_000, 34_000)],
            names,
            null,
            [Heard(2, 0, 10_000), Heard(1, 10_000, 30_000), Heard(2, 30_000, 32_000), Heard(1, 32_000, 34_000)]);

        Assert.Equal(
            [(MeetingSpeakerLabel.You, "Sam"), (1, "Priya"), (2, "Alex")],
            carried!.OrderBy(pair => pair.Key).Select(pair => (pair.Key, pair.Value)));
        Assert.Equal(["Jo"], unplaced);
    }

    [Fact]
    public async Task AMeetingWhoseSpeakersWereNeverToldApartIsStoredAndToldToTheSummaryAsBefore()
    {
        var meeting = await SeedAsync(MeetingLifecycleState.Ready, [CallTurn()]);

        var json = await File.ReadAllTextAsync(
            Directory.GetFiles(_store.GetMeetingDirectory(meeting.Id), "*.json").Single(path => path.EndsWith("meeting.json", StringComparison.OrdinalIgnoreCase)));

        Assert.DoesNotContain("speaker", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("voice", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal($"[00:00] Call audio: {CallWords}", MeetingTextUtilities.ComposePlainTranscript(meeting.Turns));
        Assert.Equal(
            "Write a short, plain summary in the transcript's language. Use only what the transcript and " +
            "the notes say; never add facts, names, decisions or action items that are not there. An action " +
            "item belongs to the person who said they would do it; name an owner only when the transcript makes " +
            "clear who it is. Labels like \"You\" refer to the user when speaking and \"Call audio\" to remote " +
            "participants. Use any \"About you\" or \"Call with\" details only to spell names and roles correctly; " +
            "never report them as something that was said.",
            MeetingSummaryService.Instructions(meeting));
    }

    [Fact]
    public void TheSummaryIsToldWhichLabelIsTheUserWhateverItIsCalled()
    {
        var named = MeetingSpeakers.WithName(MeetingSpeakers.WithName(Divided(), MeetingSpeakerLabel.You, "Sam")!, 1, "Alex")!;

        var instructions = MeetingSummaryService.Instructions(named);

        Assert.Contains("\"Sam\" is the user.", instructions, StringComparison.Ordinal);
        Assert.Contains("\"Alex\" and \"Speaker 2\" are people on the call, not the user.", instructions, StringComparison.Ordinal);
        Assert.DoesNotContain("\"You\" is the user.", instructions, StringComparison.Ordinal);
    }

    [Fact]
    public void WithNoTypedNameTheSummaryInstructionsAreThoseEveryMeetingHas()
    {
        var untold = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet);

        Assert.Equal(MeetingSummaryService.Instructions(untold), MeetingSummaryService.Instructions(Divided()));
    }

    [Fact]
    public async Task ANameTypedForVoicesSinceDealtAgainIsNotSaved()
    {
        await using var coordinator = Coordinator(new Detector().RunAsync);
        var meeting = await SeedDividedAsync();
        var shown = MeetingSpeakers.Assignment(meeting);
        await _store.UpdateAsync(
            meeting.Id,
            latest => latest with { Turns = [.. latest.Turns.Select(turn => turn with { Id = Guid.NewGuid() })] });

        var saved = await coordinator.NameSpeakerAsync(meeting.Id, 1, "Alex", shown);

        Assert.False(saved);
        Assert.Null((await _store.TryGetAsync(meeting.Id))!.SpeakerNames);
    }

    [Fact]
    public void ANameTwoEarlierVoicesShareEquallyGoesToNobody()
    {
        MeetingTranscriptTurn Line(int voice, long from, long to) =>
            new(Guid.NewGuid(), MeetingTrackKind.System, from, to, "Yes.", "Yes.", Voice: voice);

        var (names, unplaced) = MeetingSpeakers.CarryNames(
            [Line(1, 0, 3_000), Line(2, 3_000, 6_000)],
            new Dictionary<int, string> { [1] = "Alex", [2] = "Priya" },
            null,
            [Line(1, 0, 6_000)]);

        Assert.Null(names);
        Assert.Equal(["Alex", "Priya"], unplaced!);
    }

    [Fact]
    public void InARoomALineWithNoWordTimesIsNotGivenToTheUser()
    {
        var timed = CallTurn() with { Track = MeetingTrackKind.Microphone };
        var untimed = new MeetingTranscriptTurn(Guid.NewGuid(), MeetingTrackKind.Microphone, 5_600, 5_900, "Hm.", "Hm.");

        var division = MeetingSpeakers.Divide([timed, untimed], MeetingTrackKind.Microphone, TwoVoices(), said => said);

        Assert.Equal([1, 2, 0], division.Turns!.Select(turn => turn.Voice!.Value));
    }

    [Fact]
    public async Task TheWordsCanBeReadWhileTheSpeakersAreStillBeingWorkedOut()
    {
        var voices = new Detector();
        await using var coordinator = Coordinator(voices.RunAsync);
        var meeting = await SeedAsync(MeetingLifecycleState.Failed, []);

        await coordinator.TranscribeAgainAsync(meeting.Id);
        await voices.Entered.Task;
        var before = (await _store.TryGetAsync(meeting.Id))!;
        var status = MeetingFormatters.FormatStatusLabel(before, coordinator.TranscriptionCountFor(meeting.Id));
        voices.Release.SetResult();
        await coordinator.WaitForIdleAsync();
        var after = (await _store.TryGetAsync(meeting.Id))!;

        Assert.Equal(MeetingLifecycleState.Ready, before.State);
        Assert.Equal($"[00:00] Call audio: {CallWords}", before.TranscriptText);
        Assert.StartsWith("Finding who said what", status, StringComparison.Ordinal);
        Assert.Null(after.SpeakerState);
        Assert.Equal([1, 2], after.Turns.Select(turn => turn.Voice!.Value));
        Assert.Contains("Speaker 2: Good morning to you.", after.TranscriptText, StringComparison.Ordinal);
        Assert.Contains("Speaker 2", (await _history.GetAsync(meeting.HistoryEntryId))!.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASpeakerStepThatStopsGettingAnywhereSaysSoAndKeepsTheWords()
    {
        var voices = new Detector(SpeakerDetectionOutcome.Stalled);
        voices.Release.SetResult();
        await using var coordinator = Coordinator(voices.RunAsync);
        var meeting = await SeedAsync(MeetingLifecycleState.Failed, []);

        await coordinator.TranscribeAgainAsync(meeting.Id);
        await coordinator.WaitForIdleAsync();
        var after = (await _store.TryGetAsync(meeting.Id))!;

        Assert.Equal((MeetingLifecycleState.Ready, MeetingSpeakerState.DidNotFinish), (after.State, after.SpeakerState!.Value));
        Assert.Equal($"[00:00] Call audio: {CallWords}", after.TranscriptText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhateverBreaksInTheSpeakerStepTheMeetingStaysWrittenOut(bool hadSpeakers)
    {
        var voices = new Detector();
        voices.Release.SetResult();
        await using var coordinator = Coordinator(
            voices.RunAsync,
            words: () => voices.Entered.Task.IsCompleted ? new BrokenWords() : Array.Empty<CustomWordEntry>());
        var meeting = hadSpeakers ? await SeedDividedAsync() : await SeedAsync(MeetingLifecycleState.Failed, []);
        if (hadSpeakers)
        {
            await coordinator.NameSpeakerAsync(meeting.Id, 1, "Alex", MeetingSpeakers.Assignment(meeting));
        }

        var before = (await _store.TryGetAsync(meeting.Id))!;
        await coordinator.TranscribeAgainAsync(meeting.Id);
        await coordinator.WaitForIdleAsync();
        var after = (await _store.TryGetAsync(meeting.Id))!;

        Assert.Equal((MeetingLifecycleState.Ready, MeetingSpeakerState.Failed), (after.State, after.SpeakerState!.Value));
        Assert.Equal($"[00:00] Call audio: {CallWords}", after.TranscriptText);
        // The name is set aside, so a summary written with it is now older than the meeting.
        Assert.Equal(hadSpeakers ? ["Alex"] : [], after.UnplacedSpeakerNames ?? []);
        Assert.Equal(before.SpeakerRevision + (hadSpeakers ? 1 : 0), after.SpeakerRevision);
    }

    [Fact]
    public async Task AMeetingStillOwedItsSpeakersGetsThemAtTheNextStartWithoutBeingHeardAgain()
    {
        var voices = new Detector();
        voices.Release.SetResult();
        var engine = new Engine();
        await using var coordinator = Coordinator(voices.RunAsync, engine: engine);
        var meeting = await SeedAsync(MeetingLifecycleState.Ready, [CallTurn()], MeetingSpeakerState.Pending);

        await coordinator.RecoverInterruptedMeetingsAsync();
        await coordinator.WaitForIdleAsync();
        var after = (await _store.TryGetAsync(meeting.Id))!;

        Assert.Equal(0, engine.Calls);
        Assert.Equal((MeetingLifecycleState.Ready, 2), (after.State, after.Turns.Count));
        Assert.Null(after.SpeakerState);
    }

    [Fact]
    public async Task TheSpeakerStepIsGivenNoSoundWhileADictationRuns()
    {
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dictating = false;
        var polls = 0;
        Task<int>? reading = null;
        var waiting = false;
        await using var coordinator = Coordinator(
            async (audio, _, token) =>
            {
                Volatile.Write(ref dictating, true);
                reading = Task.Run(() => audio.Read(new float[16]), token);
                await polled.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                waiting = !reading.IsCompleted;
                Volatile.Write(ref dictating, false);
                await reading.WaitAsync(TimeSpan.FromSeconds(10), token);
                return new(SpeakerDetectionOutcome.Completed, TwoVoices());
            },
            dictating: () =>
            {
                var now = Volatile.Read(ref dictating);
                if (now && Interlocked.Increment(ref polls) == 3)
                {
                    polled.SetResult();
                }

                return now;
            });
        var meeting = await SeedAsync(MeetingLifecycleState.Ready, [CallTurn()], MeetingSpeakerState.Pending);

        await coordinator.RecoverInterruptedMeetingsAsync();
        await coordinator.WaitForIdleAsync();

        Assert.True(waiting);
        Assert.Equal(16, await reading!);
    }

    [Fact]
    public async Task ANameSavedWhileTheMeetingIsBeingWrittenOutAgainIsKept()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var voices = new Detector();
        voices.Release.SetResult();
        var engine = new Engine(async token =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        });
        await using var coordinator = Coordinator(voices.RunAsync, engine: engine);
        var meeting = await SeedDividedAsync();

        await coordinator.TranscribeAgainAsync(meeting.Id);
        await entered.Task;
        var saved = await coordinator.NameSpeakerAsync(meeting.Id, 2, "Priya", MeetingSpeakers.Assignment(meeting));
        release.SetResult();
        await coordinator.WaitForIdleAsync();
        var after = (await _store.TryGetAsync(meeting.Id))!;

        Assert.True(saved);
        Assert.Equal("Priya", after.SpeakerNames![2]);
        Assert.Contains("Priya: Good morning to you.", after.TranscriptText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWriteThatArrivesWhileARecordIsBeingChangedLosesNeitherChange()
    {
        var meeting = await SeedDividedAsync();
        Task<int>? notes = null;

        await _store.UpdateAsync(meeting.Id, record =>
        {
            // Another writer asks in the middle of the change. It has to wait; the pause only gives it the
            // chance to get in where it should not.
            notes = Task.Run(() => _store.SaveNotesAsync(meeting.Id, "A note"));
            notes.Wait(TimeSpan.FromMilliseconds(200));
            return MeetingSpeakers.WithName(record, 1, "Alex");
        });
        await notes!;
        var after = (await _store.TryGetAsync(meeting.Id))!;

        Assert.Equal(("Alex", 1), (after.SpeakerNames![1], after.NotesRevision));
    }

    [Fact]
    public async Task TwoNamesAndATitleSavedAtOnceAreAllKept()
    {
        await using var coordinator = Coordinator(new Detector().RunAsync);
        var meeting = await SeedDividedAsync();

        await Task.WhenAll(
            Task.Run(() => coordinator.NameSpeakerAsync(meeting.Id, 1, "Alex", MeetingSpeakers.Assignment(meeting))),
            Task.Run(() => coordinator.NameSpeakerAsync(meeting.Id, 2, "Priya", MeetingSpeakers.Assignment(meeting))),
            Task.Run(() => coordinator.RenameMeetingAsync(meeting.Id, "Launch")));
        var after = (await _store.TryGetAsync(meeting.Id))!;

        Assert.Equal(("Alex", "Priya", "Launch"), (after.SpeakerNames![1], after.SpeakerNames[2], after.Title));
    }

    [Fact]
    public async Task ANameSavedWhileASummaryIsBeingWrittenIsKeptAndTheSummaryCountsAsOlderThanIt()
    {
        await using var coordinator = Coordinator(new Detector().RunAsync);
        var meeting = await SeedDividedAsync();
        var writer = new SummaryProvider();
        var summaries = new MeetingSummaryService(
            _store,
            () => new MeetingPreferences(PolishProvider.OpenAI, "gpt-4o"),
            _ => writer,
            coordinator.ApplySummaryHeaderAsync);

        var writing = summaries.GenerateSummaryAsync(meeting.Id);
        await writer.Entered.Task;
        await coordinator.NameSpeakerAsync(meeting.Id, 1, "Alex", MeetingSpeakers.Assignment(meeting));
        writer.Release.SetResult();
        Assert.True((await writing).Succeeded);
        var after = (await _store.TryGetAsync(meeting.Id))!;

        Assert.Equal("Alex", after.SpeakerNames![1]);
        Assert.True(after.SpeakerRevision > after.SummarySpeakerRevision);
    }

    // What the user types while a summary is being written is not in it, and the meeting knows that.
    [Fact]
    public async Task ASummaryKeepsWhichNotesItWasWrittenFrom()
    {
        await using var coordinator = Coordinator(new Detector().RunAsync);
        var meeting = await SeedDividedAsync();
        // As an earlier version wrote it.
        Assert.DoesNotContain(
            "SummaryNotesRevision",
            await File.ReadAllTextAsync(Path.Combine(_store.GetMeetingDirectory(meeting.Id), MeetingStore.RecordFileName)),
            StringComparison.OrdinalIgnoreCase);
        Assert.Null((await _store.TryGetAsync(meeting.Id))!.SummaryNotesRevision);
        var writer = new SummaryProvider();
        var summaries = new MeetingSummaryService(
            _store,
            () => new MeetingPreferences(PolishProvider.OpenAI, "gpt-4o"),
            _ => writer,
            coordinator.ApplySummaryHeaderAsync);

        var writing = summaries.GenerateSummaryAsync(meeting.Id);
        await writer.Entered.Task;
        var newer = await _store.SaveNotesAsync(meeting.Id, "typed meanwhile");
        writer.Release.SetResult();
        Assert.True((await writing).Succeeded);
        Assert.Equal((newer, newer - 1), await Revisions());

        // A second one knows the notes, and counts only once the person keeps it.
        Assert.True((await summaries.GenerateSummaryAsync(meeting.Id)).RequiresCompareConfirmation);
        Assert.Equal((newer, newer - 1), await Revisions());
        Assert.True(await summaries.AcceptCandidateAsync(meeting.Id));
        Assert.Equal((newer, newer), await Revisions());

        async Task<(int, int?)> Revisions() =>
            (await _store.TryGetAsync(meeting.Id))! is var now ? (now.NotesRevision, now.SummaryNotesRevision) : default;
    }

    private static SpeakerSegment[] TwoVoices() => [new(1, 0, 3_050), new(2, 3_150, 6_000)];

    [Fact]
    public async Task TheCallPagesNamesAreOnTheMeetingAndAnEmptiedOneStaysEmptyAfterTranscribeAgain()
    {
        var voices = new Detector();
        voices.Release.SetResult();
        await using var coordinator = Coordinator(voices.RunAsync);
        var meeting = await SeedAsync(MeetingLifecycleState.Ready, [CallTurn()], MeetingSpeakerState.Pending);
        await _store.SaveCallSpeakersAsync(meeting.Id, new(
            ["Priya Raman", "Sam Okafor"],
            [
                new(1_000, ["Priya Raman"]), new(1_500, ["Priya Raman"]), new(2_000, ["Priya Raman"]),
                new(4_000, ["Sam Okafor"]), new(4_500, ["Sam Okafor"]), new(5_000, ["Sam Okafor"]),
            ]));

        await coordinator.RecoverInterruptedMeetingsAsync();
        await coordinator.WaitForIdleAsync();
        var named = (await _store.TryGetAsync(meeting.Id))!;
        var emptied = await coordinator.NameSpeakerAsync(meeting.Id, 2, string.Empty, MeetingSpeakers.Assignment(named));
        await coordinator.TranscribeAgainAsync(meeting.Id);
        await coordinator.WaitForIdleAsync();
        var again = (await _store.TryGetAsync(meeting.Id))!;

        Assert.Contains("Priya Raman: Hello there everyone.", named.TranscriptText, StringComparison.Ordinal);
        Assert.Contains("Sam Okafor: Good morning to you.", named.TranscriptText, StringComparison.Ordinal);
        Assert.True(emptied);
        Assert.Contains("Priya Raman: Hello there everyone.", again.TranscriptText, StringComparison.Ordinal);
        Assert.Contains("Speaker 2: Good morning to you.", again.TranscriptText, StringComparison.Ordinal);
        Assert.Equal((1, "Priya Raman"), Assert.Single(again.SpeakerNames!.Select(pair => (pair.Key, pair.Value))));
    }

    // Seven words, the fourth after a short breath, as the engine below times them.
    private static TranscriptTokenTiming[] Words() =>
    [
        .. CallWords.Split(' ').Select((word, i) =>
        {
            var from = i < 3 ? 100 + (i * 900) : 3_200 + ((i - 3) * 600);
            return new TranscriptTokenTiming(" " + word, TimeSpan.FromMilliseconds(from), TimeSpan.FromMilliseconds(from + 500));
        }),
    ];

    private static MeetingTranscriptTurn CallTurn() =>
        Assert.Single(MeetingTextUtilities.SplitAtPauses(MeetingTrackKind.System, CallWords, Words(), 0, 6_000));

    private static IReadOnlyList<MeetingTranscriptTurn> DividedTurns() =>
    [
        .. MeetingSpeakers.Divide([CallTurn()], MeetingTrackKind.System, TwoVoices(), said => said).Turns!,
        new(Guid.NewGuid(), MeetingTrackKind.Microphone, 5_600, 5_900, "Hm.", "Hm."),
    ];

    private static MeetingRecord Divided() =>
        MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet) with
        {
            State = MeetingLifecycleState.Ready,
            Turns = DividedTurns(),
        };

    private Task<MeetingRecord> SeedDividedAsync() => SeedAsync(MeetingLifecycleState.Ready, DividedTurns());

    /// <summary>A meeting with six seconds of call audio, and its History row.</summary>
    private async Task<MeetingRecord> SeedAsync(
        MeetingLifecycleState state,
        IReadOnlyList<MeetingTranscriptTurn> turns,
        MeetingSpeakerState? speakers = null)
    {
        var meeting = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet) with
        {
            State = state,
            Turns = turns,
            TranscriptText = MeetingTextUtilities.ComposePlainTranscript(turns),
            SpeakerState = speakers,
            TotalDurationMs = 6_000,
            SystemSegments =
            [
                new(1, MeetingAudioFormat.FormatSegmentFileName(MeetingTrackKind.System, 1, 0), 0, SixSeconds.Length),
            ],
        };
        await _store.SaveRecordAsync(meeting);
        await File.WriteAllBytesAsync(
            Path.Combine(_store.GetMeetingDirectory(meeting.Id), meeting.SystemSegments[0].FileName),
            new byte[MeetingAudioFormat.WavHeaderBytes + 2]);
        await _history.AddAsync(
            MeetingCoordinator.BuildHistoryEntry(meeting with { State = MeetingLifecycleState.Queued }),
            30,
            DateTimeOffset.UtcNow);
        return meeting;
    }

    private MeetingCoordinator Coordinator(
        Func<IAudioSampleSource, IProgress<TimeSpan>, CancellationToken, Task<SpeakerDetectionResult>> detect,
        ITranscriptionEngine? engine = null,
        Func<bool>? dictating = null,
        Func<IReadOnlyList<CustomWordEntry>>? words = null)
    {
        var shared = engine ?? new Engine();
        return new(new MeetingCoordinatorEnvironment(
            new NoRecorder(),
            _store,
            _history,
            _arbiter,
            () => shared,
            () => FinalAsrEngine.Parakeet,
            _ => Task.FromResult<AudioDeviceId?>(null),
            words ?? (() => []),
            _ => SixSeconds,
            dictating ?? (() => false),
            () => _arbiter.CurrentBackgroundToken,
            () => 30,
            DetectSpeakers: detect))
        {
            DictationYieldPollDelayMs = 10,
        };
    }

    /// <summary>Custom words that throw the moment a line's words go through them.</summary>
    private sealed class BrokenWords : IReadOnlyList<CustomWordEntry>
    {
        public int Count => 1;

        public CustomWordEntry this[int index] => throw new InvalidOperationException("custom words");

        public IEnumerator<CustomWordEntry> GetEnumerator() => throw new InvalidOperationException("custom words");

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class Detector(SpeakerDetectionOutcome outcome = SpeakerDetectionOutcome.Completed)
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<SpeakerDetectionResult> RunAsync(IAudioSampleSource audio, IProgress<TimeSpan> heard, CancellationToken token)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(token);
            return new(outcome, outcome == SpeakerDetectionOutcome.Completed ? TwoVoices() : []);
        }
    }

    private sealed class Engine(Func<CancellationToken, Task>? during = null) : ITranscriptionEngine
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public string EngineId => $"{ParakeetModelIds.Final}:cpu";

        public async Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            if (during is not null)
            {
                await during(cancellationToken);
            }

            return new Transcript(audio.SessionId, CallWords, EngineId, audio.WantsWordTimes ? Words() : []);
        }
    }

    private sealed class SummaryProvider : IPromptCompletionProvider
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string ProviderId => "fake";

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public async Task<PromptCompletionResult> CompletePromptAsync(
            string systemPrompt,
            string userMessage,
            CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new(PromptCompletionStatus.Succeeded, "Title: Launch Sync\n\n## Overview\nLaunch Tuesday.");
        }
    }

    private sealed class NoRecorder : IMeetingRecorder
    {
        public Task<IMeetingRecordingSession> StartAsync(MeetingStartOptions options, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> TryMixAudioToWavAsync(
            string meetingDirectory,
            IReadOnlyList<MeetingSegmentInfo> micSegments,
            IReadOnlyList<MeetingSegmentInfo> systemSegments,
            string outputWavPath,
            CancellationToken cancellationToken = default) => Task.FromResult(false);
    }
}
