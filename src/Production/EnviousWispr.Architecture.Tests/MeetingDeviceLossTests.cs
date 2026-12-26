using System.Collections.Concurrent;
using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Meetings;
using EnviousWispr.Services.Runtime;
using EnviousWispr.Core.History;
using EnviousWispr.Services.History;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// A meeting that loses its microphone or its call sound part way: it takes another, keeps the times, says
/// what it cannot record and saves which part is missing (#620). No real device is opened.
/// </summary>
public sealed class MeetingDeviceLossTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"ew-device-loss-{Guid.NewGuid():N}");

    public MeetingDeviceLossTests() => Directory.CreateDirectory(_directory);

    private readonly List<Side> _sides = [];

    public void Dispose()
    {
        foreach (var side in _sides)
        {
            side.Writer.Dispose();
        }

        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task ALostMicrophoneIsReplacedAndTheGapKeepsItsLength()
    {
        var side = NewSide(MeetingTrackKind.Microphone);
        var first = side.Start();
        first.Emit(3_200);
        side.Now = 200;
        first.Fail();
        Assert.False(side.Track.IsDown);
        await side.Track.Busy;
        await side.TickAt(1_200);
        side.Play(1_500, 7_000);

        Assert.False(side.Track.IsDown);
        Assert.Equal([new MeetingMissingPart(MeetingTrackKind.Microphone, 200, 1_500)], side.Track.Missing);
        Assert.Equal([0L, 1_500L], side.Writer.FinalizeAll().Select(piece => piece.StartMs));
    }

    [Fact]
    public async Task AMicrophoneThatCannotBeOpenedIsSaidOnceAndCountsAsBackAfterFiveSteadySeconds()
    {
        var side = NewSide(MeetingTrackKind.Microphone);
        var first = side.Start();
        var works = side.Open;
        side.Open = () => throw new InvalidOperationException("No microphone.");
        side.Now = 100;
        first.Fail();
        await side.Track.Busy;
        var afterLoss = side.Changes;

        await side.TickAt(1_100);
        Assert.True(side.Track.IsDown);
        await side.TickAt(3_100);
        Assert.Equal(afterLoss + 1, side.Changes);

        side.Open = works;
        await side.TickAt(5_100);
        side.Play(5_200, 10_000);
        Assert.True(side.Track.IsDown);
        side.Play(10_200, 10_700);

        Assert.False(side.Track.IsDown);

        // It never delivered a sound, so the whole stretch from the start is missing.
        Assert.Equal([new MeetingMissingPart(MeetingTrackKind.Microphone, 0, 5_200)], side.Track.Missing);
    }

    [Theory]
    [InlineData(Quiet.DeliversNothing, true)]
    [InlineData(Quiet.DeliversZeros, false)]
    [InlineData(Quiet.ComputerStoodStill, false)]
    public void OnlyAMicrophoneThatDeliversNothingIsTakenForLost(Quiet quiet, bool lost)
    {
        var side = NewSide(MeetingTrackKind.Microphone);
        var first = side.Start();
        if (quiet == Quiet.ComputerStoodStill)
        {
            side.Now = 30_000;
            side.Track.Tick();
        }
        else
        {
            for (side.Now = 500; side.Now <= 6_000; side.Now += 500)
            {
                if (quiet == Quiet.DeliversZeros)
                {
                    first.Emit(8_000, level: 0f);
                }

                side.Track.Tick();
            }
        }

        Assert.Equal(lost, side.Track.Missing.Count > 0);
    }

    [Fact]
    public async Task IdleCallSoundIsLeftAloneAndOneThatStopsIsReopened()
    {
        var side = NewSide(MeetingTrackKind.System);
        var first = side.Start();
        for (side.Now = 500; side.Now <= 60_000; side.Now += 500)
        {
            side.Track.Tick();
        }

        Assert.Empty(side.Track.Missing);
        side.Now = 60_000;
        first.Fail();
        await side.Track.Busy;
        await side.TickAt(61_000);

        Assert.False(side.Track.IsDown);
        Assert.Equal(1, side.Opens);
        Assert.Equal([new MeetingMissingPart(MeetingTrackKind.System, 60_000, 61_000)], side.Track.Missing);
    }

    [Fact]
    public async Task ASideThatCannotBeWrittenIsMarkedToTheEndAndNoOtherDeviceIsOpened()
    {
        var side = NewSide(MeetingTrackKind.Microphone, full: true);
        var first = side.Start();
        side.Now = 700;
        first.Emit(160);
        await side.TickAt(9_000);

        Assert.True(side.Track.WriteFailed);
        Assert.False(side.Track.IsDown);
        Assert.Equal(0, side.Opens);
        Assert.Equal([new MeetingMissingPart(MeetingTrackKind.Microphone, 700, null)], side.Track.Missing);
    }

    [Fact]
    public async Task AStopDuringAReopenThatHangsReturnsAndClosesTheCaptureThatArrivesLate()
    {
        var side = NewSide(MeetingTrackKind.Microphone, closeWait: TimeSpan.FromMilliseconds(50));
        var opening = new TaskCompletionSource<IMeetingTrackCapture>();
        var first = side.Start();
        side.Open = () => opening.Task;
        side.Now = 100;
        first.Fail();
        await side.Track.Busy;
        side.Now = 1_100;
        side.Track.Tick();

        // Stop returns while the open still hangs; what it gives afterwards is closed without being started.
        await side.Track.StopAsync().WaitAsync(Patience);
        var late = new FakeCapture();
        opening.SetResult(late);
        await late.Gone.Task.WaitAsync(Patience);

        Assert.False(late.Started);
    }

    [Fact]
    public async Task AMicrophoneThatDropsAgainAtOnceGivesWayToAnother()
    {
        var clock = new Deterministic.ManualClock();
        var factory = new Factory();
        var devices = new Devices(
            new AudioDeviceInfo(new("headset"), "Headset", IsDefault: false, IsActive: true),
            new AudioDeviceInfo(new("webcam"), "Webcam", IsDefault: true, IsActive: true));
        var recorder = new WasapiMeetingRecorder(factory, clock, () => devices);
        await using var session = (WasapiMeetingRecorder.MeetingRecordingSession)await recorder.StartAsync(
            new MeetingStartOptions(Guid.NewGuid(), _directory, new("headset"), CaptureSystemAudio: false));
        factory.Captures[0].Emit(1_600);
        factory.Captures[0].Fail();
        await session.Busy;
        clock.Advance(TimeSpan.FromSeconds(1));
        await session.Busy;

        // The headset opens again, says one thing and is gone.
        factory.Captures[1].Emit(1_600);
        factory.Captures[1].Fail();
        await session.Busy;
        clock.Advance(TimeSpan.FromSeconds(1));
        await session.Busy;

        Assert.Equal(["headset", "headset", "webcam"], factory.Asked);
    }

    [Fact]
    public async Task ARecordingTakesTheMicrophoneWindowsNowDefaultsToAndSavesWhatWasMissed()
    {
        var clock = new Deterministic.ManualClock();
        var factory = new Factory();
        var devices = new Devices(
            new AudioDeviceInfo(new("webcam"), "Webcam", IsDefault: true, IsActive: true));
        var recorder = new WasapiMeetingRecorder(factory, clock, () => devices);
        await using var session = (WasapiMeetingRecorder.MeetingRecordingSession)await recorder.StartAsync(
            new MeetingStartOptions(Guid.NewGuid(), _directory, PreferredMicrophoneId: null, CaptureSystemAudio: false));
        factory.Captures[0].Emit(1_600);
        factory.Captures[0].Fail();
        await session.Busy;
        clock.Advance(TimeSpan.FromSeconds(1));
        await session.Busy;
        factory.Captures[1].Emit(1_600);

        var stop = await session.StopAsync();

        Assert.Equal([null, "webcam"], factory.Asked);
        Assert.Equal([new MeetingMissingPart(MeetingTrackKind.Microphone, 100, 1_000)], stop.MissingParts);
        Assert.Equal(AppErrorCode.AudioDeviceLost, stop.CaptureWarning?.Code);
        Assert.Equal([0L, 1_000L], stop.MicSegments.Select(piece => piece.StartMs));
    }

    [Fact]
    public async Task CallSoundThatCannotBeSavedLeavesYourOwnRecordingAndIsReported()
    {
        var factory = new Factory();
        var recorder = new WasapiMeetingRecorder(factory, new Deterministic.ManualClock());
        await using var session = await recorder.StartAsync(
            new MeetingStartOptions(Guid.NewGuid(), _directory, PreferredMicrophoneId: null, CaptureSystemAudio: true));

        // A folder where the call sound's first piece goes: the write fails, as on a full disk.
        Directory.CreateDirectory(Path.Combine(
            _directory,
            MeetingAudioFormat.FormatSegmentFileName(MeetingTrackKind.System, 1, 0, partial: true)));
        factory.Captures[1].Emit(1_600);
        factory.Captures[0].Emit(1_600);
        Assert.True(session.Health.NotSaving);
        var stop = await session.StopAsync();

        Assert.Single(stop.MicSegments);
        Assert.Empty(stop.SystemSegments);
        Assert.Equal([new MeetingMissingPart(MeetingTrackKind.System, 0, null)], stop.MissingParts);
    }

    [Fact]
    public async Task TheMeetingKeepsItsMissingPartsAsItGoesAndSaysWhenHistoryRefusesIt()
    {
        using var store = new MeetingStore(Path.Combine(_directory, "Meetings"));
        using var arbiter = new RuntimeResourceArbiter();
        var history = new FakeHistoryStore { Answers = true };
        var factory = new Factory();
        await using var coordinator = new MeetingCoordinator(new MeetingCoordinatorEnvironment(
            new WasapiMeetingRecorder(factory, new Deterministic.ManualClock()),
            store,
            history,
            arbiter,
            () => new FakeEngine("Hello."),
            () => FinalAsrEngine.Parakeet,
            _ => Task.FromResult<AudioDeviceId?>(null),
            () => [],
            MeetingWaveMixer.ReadMono16KhzWav,
            () => false,
            () => arbiter.CurrentBackgroundToken,
            () => 30));
        var stillListed = new ConcurrentQueue<bool>();
        coordinator.HistorySaveRefused += (_, listed) => stillListed.Enqueue(listed);
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.MeetingUpdated += _ => saved.TrySetResult();

        var start = await coordinator.StartMeetingAsync("Call");
        factory.Captures[0].Emit(1_600);
        factory.Captures[0].Fail();
        await saved.Task.WaitAsync(Patience);
        var during = await store.TryGetAsync(start.Record!.Id);
        Assert.Single(during!.MissingParts!);
        await coordinator.StopMeetingAsync();
        await coordinator.WaitForIdleAsync().WaitAsync(Patience);
        Assert.Empty(stillListed);

        // A change to a meeting History lists is refused.
        history.Reject = true;
        await coordinator.RenameMeetingAsync(start.Record.Id, "Renamed");
        await coordinator.RenameMeetingAsync(start.Record.Id, "Renamed again");
        Assert.Equal([true], stillListed);

        // A whole meeting is refused: History has no row of it.
        stillListed.Clear();
        await coordinator.StartMeetingAsync("Next call");
        factory.Captures[^1].Emit(1_600);
        await coordinator.StopMeetingAsync();
        await coordinator.WaitForIdleAsync().WaitAsync(Patience);
        // Written at the stop and again after the final pass, and said once.
        Assert.Equal([false], stillListed);
    }

    [Fact]
    public async Task AMeetingHistoryRefusedIsAddedOnceByALaterStart()
    {
        using var store = new MeetingStore(Path.Combine(_directory, "Meetings"));
        using var arbiter = new RuntimeResourceArbiter();
        var history = new FakeHistoryStore { Answers = true, Reject = true };
        var factory = new Factory();
        var historyOn = true;
        Guid id;
        await using (var first = Coordinator(store, history, arbiter, factory, () => historyOn))
        {
            id = await RecordAsync(first, factory);
        }

        // A meeting saved before this change carries no mark, and is left as it is.
        await store.SaveRecordAsync(Meeting(Guid.NewGuid()) with { State = MeetingLifecycleState.Ready });
        history.Reject = false;
        await using var next = Coordinator(store, history, arbiter, factory, () => historyOn);
        historyOn = false;
        await next.WriteOwedHistoryAsync();
        historyOn = true;
        await next.StartMeetingAsync("Now");
        await next.WriteOwedHistoryAsync();
        Assert.Empty(history.Added);
        await next.StopMeetingAsync();
        await next.WaitForIdleAsync().WaitAsync(Patience);
        history.Added.Clear();

        await next.WriteOwedHistoryAsync();
        var record = (await store.TryGetAsync(id))!;
        var entry = Assert.Single(history.Added);
        Assert.Equal(
            (record.HistoryEntryId, "Call", record.CreatedAtUtc, "[00:00] Call audio: Hello."),
            (entry.Id, entry.TargetAppName, entry.CreatedAt, entry.Text));
        await next.WriteOwedHistoryAsync();
        Assert.Single(history.Added);

        // Removed from History with its folder left behind, as a delete cut short leaves it: stays away.
        history.Added.Clear();
        await next.WriteOwedHistoryAsync();
        Assert.Empty(history.Added);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AChangeHistoryRefusedReachesItLaterUnlessThePersonRemovedTheMeeting(bool removed, bool unmarked)
    {
        using var store = new MeetingStore(Path.Combine(_directory, "Meetings"));
        using var arbiter = new RuntimeResourceArbiter();
        var history = new FakeHistoryStore { Answers = true };
        var factory = new Factory();
        await using var coordinator = Coordinator(store, history, arbiter, factory);
        var id = await RecordAsync(coordinator, factory);
        if (unmarked)
        {
            // As a meeting saved before there were marks.
            File.Delete(Assert.Single(Directory.GetFiles(_directory, "history.*", SearchOption.AllDirectories)));
        }

        history.Reject = true;
        await coordinator.RenameMeetingAsync(id, "Renamed");
        history.Reject = false;
        if (removed)
        {
            history.Added.Clear();
        }

        await coordinator.WriteOwedHistoryAsync();

        Assert.Equal(removed ? null : "Renamed", history.Added.LastOrDefault()?.TargetAppName);
    }

    [Fact]
    public async Task AfterDeleteAllAMeetingHistoryNeverListedStaysAway()
    {
        using var store = new MeetingStore(Path.Combine(_directory, "Meetings"));
        using var arbiter = new RuntimeResourceArbiter();
        var history = new FakeHistoryStore { Reject = true };
        var factory = new Factory();
        await using var coordinator = Coordinator(store, history, arbiter, factory);
        await RecordAsync(coordinator, factory);
        history.Reject = false;
        using var real = new SqliteHistoryStore(Path.Combine(_directory, "history.db"));
        var cleared = 0;
        real.Cleared += () => cleared++;
        Assert.True((await real.ClearAsync()).Succeeded);
        Assert.Equal(1, cleared);

        await coordinator.ForgetOwedHistoryAsync();
        await coordinator.WriteOwedHistoryAsync();

        Assert.Empty(history.Added);
    }

    [Fact]
    public async Task DeleteAllWhileALaterStartIsStillWritingLeavesTheMeetingOut()
    {
        using var store = new MeetingStore(Path.Combine(_directory, "Meetings"));
        using var arbiter = new RuntimeResourceArbiter();
        var history = new FakeHistoryStore { Reject = true };
        var factory = new Factory();
        await using var coordinator = Coordinator(store, history, arbiter, factory);
        await RecordAsync(coordinator, factory);
        history.Reject = false;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        history.BeforeAdd = token =>
        {
            waiting.TrySetResult();
            return Task.Delay(Timeout.Infinite, token);
        };

        var writing = coordinator.WriteOwedHistoryAsync();
        await waiting.Task.WaitAsync(Patience);
        await coordinator.ForgetOwedHistoryAsync();
        await writing.WaitAsync(Patience);
        history.BeforeAdd = null;
        await coordinator.WriteOwedHistoryAsync();

        Assert.Empty(history.Added);
    }

    [Fact]
    public async Task AMeetingStoppedOnAFullDiskIsInHistoryAfterTheNextStart()
    {
        using var store = new MeetingStore(Path.Combine(_directory, "Meetings"));
        using var arbiter = new RuntimeResourceArbiter();
        var history = new FakeHistoryStore { Answers = true };
        var factory = new Factory();
        var full = false;
        Guid id;
        await using (var first = Coordinator(
            new Wave5BEnviousMeetPhase1Tests.InterceptingSaveMeetingStore(store, _ => full), history, arbiter, factory))
        {
            id = (await first.StartMeetingAsync("Call")).Record!.Id;
            factory.Captures[^1].Emit(1_600);
            full = history.Reject = true;
            Assert.False((await first.StopMeetingAsync()).Succeeded);
        }

        history.Reject = false;
        await using var next = Coordinator(store, history, arbiter, factory);
        await next.RecoverInterruptedMeetingsAsync();
        await next.WriteOwedHistoryAsync();
        await next.WaitForIdleAsync().WaitAsync(Patience);

        Assert.Equal(
            ((await store.TryGetAsync(id))!.HistoryEntryId, "Call", "[00:00] Call audio: Hello."),
            (history.Added[^1].Id, history.Added[^1].TargetAppName, history.Added[^1].Text));
    }

    private static MeetingCoordinator Coordinator(
        IMeetingStore store,
        IHistoryStore history,
        RuntimeResourceArbiter arbiter,
        Factory factory,
        Func<bool>? historyOn = null) =>
        new(new MeetingCoordinatorEnvironment(
            new WasapiMeetingRecorder(factory, new Deterministic.ManualClock()),
            store,
            history,
            arbiter,
            () => new FakeEngine("Hello."),
            () => FinalAsrEngine.Parakeet,
            _ => Task.FromResult<AudioDeviceId?>(null),
            () => [],
            MeetingWaveMixer.ReadMono16KhzWav,
            () => false,
            () => arbiter.CurrentBackgroundToken,
            () => 30,
            IsHistoryEnabled: historyOn));

    private static async Task<Guid> RecordAsync(MeetingCoordinator coordinator, Factory factory)
    {
        var start = await coordinator.StartMeetingAsync("Call");
        factory.Captures[^1].Emit(1_600);
        await coordinator.StopMeetingAsync();
        await coordinator.WaitForIdleAsync().WaitAsync(Patience);
        return start.Record!.Id;
    }

    [Fact]
    public async Task AfterACrashAMissingPartEndsWhereThatSidesSoundStartsAgain()
    {
        using var store = new MeetingStore(_directory);
        var id = Guid.NewGuid();
        await store.SaveRecordAsync(Meeting(id) with
        {
            State = MeetingLifecycleState.Recording,
            MissingParts =
            [
                new(MeetingTrackKind.Microphone, 5_000, null),
                new(MeetingTrackKind.System, 7_000, null),
            ],
        });
        using (var writer = new MeetingTrackSegmentWriter(store.GetMeetingDirectory(id), MeetingTrackKind.Microphone))
        {
            writer.WriteSamples(new float[1_600], 9_000);
        }

        await store.RecoverInterruptedOnLaunchAsync(DateTimeOffset.UtcNow);

        var recovered = await store.TryGetAsync(id);
        Assert.Equal(
            [
                new MeetingMissingPart(MeetingTrackKind.Microphone, 5_000, 9_000),
                new MeetingMissingPart(MeetingTrackKind.System, 7_000, null),
            ],
            recovered!.MissingParts);
    }

    [Fact]
    public void ASavedMeetingSaysWhichStretchesAreMissing()
    {
        var shortSwitch = new MeetingMissingPart(MeetingTrackKind.Microphone, 60_000, 62_000);
        var record = Meeting(Guid.NewGuid()) with
        {
            State = MeetingLifecycleState.Ready,
            TotalDurationMs = 2_000_000,
            MissingParts =
            [
                shortSwitch,
                new(MeetingTrackKind.Microphone, 724_000, 730_000),
                new(MeetingTrackKind.Microphone, 735_000, 772_000),
                new(MeetingTrackKind.System, 1_111_000, null),
            ],
        };

        Assert.Equal(
            [
                "Part of what you said is missing: 12:04 to 12:52.",
                "Part of the call sound is missing: from 18:31 to the end.",
            ],
            MeetingMissingParts.Lines(record));
        Assert.Equal("Ready, part missing", MeetingFormatters.FormatStatusLabel(record));

        // Still missing at the stop is said however short it was.
        Assert.Single(MeetingMissingParts.Lines(record with
        {
            TotalDurationMs = 11_000,
            MissingParts = [new(MeetingTrackKind.Microphone, 10_000, null)],
        }));
        Assert.Equal("Ready", MeetingFormatters.FormatStatusLabel(record with { MissingParts = [shortSwitch] }));
    }

    [Fact]
    public void ALossIsSaidOnceAndTheReturnOnlyInThePill()
    {
        var fine = MeetingCaptureHealth.Fine;
        var noMicrophone = fine with { MicrophoneDown = true };
        var notSaving = fine with { NotSaving = true };

        var lost = MeetingCaptureCopy.Notice(fine, noMicrophone, callSoundWanted: true);
        Assert.Equal("Microphone disconnected", lost!.Title);
        Assert.Contains("The call sound still is.", lost.Body!, StringComparison.Ordinal);
        Assert.Null(MeetingCaptureCopy.Notice(noMicrophone, noMicrophone, callSoundWanted: true));
        Assert.Null(MeetingCaptureCopy.Notice(noMicrophone, fine, callSoundWanted: true)!.Title);
        Assert.NotNull(MeetingCaptureCopy.Notice(fine, notSaving, callSoundWanted: true));
        Assert.Null(MeetingCaptureCopy.Notice(notSaving, notSaving, callSoundWanted: true));
        // The amber sign for as long as an advisory: a warning's own time is too short to read this.
        var pill = DictationStatus.LastingWarning(lost.Pill);
        Assert.Equal(DictationOverlayState.Warning, pill.State);
        Assert.Equal(DictationStatus.Advisory(lost.Pill).DwellSeconds, pill.DwellSeconds);
    }

    [Fact]
    public void ASoftwareMicrophoneIsTakenOnlyWhenTheMeetingStartedOnIt()
    {
        AudioDeviceInfo[] devices =
        [
            new(new("cable"), "Cable", IsDefault: true, IsActive: true, AudioDeviceTransport.Virtual),
            new(new("webcam"), "Webcam", IsDefault: false, IsActive: true),
        ];
        var withoutWebcam = new HashSet<string> { "webcam" };

        Assert.Null(InputDeviceResolver.ResolveReplacement(devices, null, new("headset"), withoutWebcam));
        Assert.Equal(
            new AudioDeviceId("cable"),
            InputDeviceResolver.ResolveReplacement(devices, null, new("cable"), withoutWebcam));
        Assert.Equal(
            new AudioDeviceId("webcam"),
            InputDeviceResolver.ResolveReplacement(devices, null, new("headset"), new HashSet<string>()));
    }

    public enum Quiet
    {
        DeliversNothing,
        DeliversZeros,
        ComputerStoodStill,
    }

    private Side NewSide(MeetingTrackKind kind, bool full = false, TimeSpan? closeWait = null)
    {
        var side = new Side(_directory, kind, closeWait) { Full = full };
        _sides.Add(side);
        return side;
    }

    private static MeetingRecord Meeting(Guid id) =>
        MeetingRecord.CreateNew(id, Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet);

    /// <summary>One side of a meeting under a clock the test moves.</summary>
    private sealed class Side
    {
        public Side(string directory, MeetingTrackKind kind, TimeSpan? closeWait)
        {
            Open = () => Task.FromResult<IMeetingTrackCapture>(Latest = new FakeCapture());
            Writer = new MeetingTrackSegmentWriter(
                directory, kind, heldSilenceMs: kind == MeetingTrackKind.System ? 10_000 : 0);
            Track = new MeetingCaptureTrack(
                kind,
                Writer,
                _ =>
                {
                    Opens++;
                    return Open();
                },
                kind == MeetingTrackKind.System ? null : TimeSpan.FromSeconds(5),
                () => Now,
                (samples, at) =>
                {
                    if (Full)
                    {
                        throw new IOException("Disk full.");
                    }

                    Writer.WriteSamples(samples.Span, at);
                    return true;
                },
                (_, _) => { },
                () => Changes++,
                CancellationToken.None,
                closeWait);
        }

        public long Now { get; set; }

        public bool Full { get; init; }

        public int Changes { get; private set; }

        public int Opens { get; private set; }

        public MeetingTrackSegmentWriter Writer { get; }

        public MeetingCaptureTrack Track { get; }

        public Func<Task<IMeetingTrackCapture>> Open { get; set; }

        public FakeCapture Latest { get; private set; } = new();

        public FakeCapture Start()
        {
            var first = Latest;
            Track.Start(first);
            return first;
        }

        public async Task TickAt(long at)
        {
            Now = at;
            Track.Tick();
            await Track.Busy.WaitAsync(Patience);
        }

        /// <summary>Half a second of sound and one look, again and again.</summary>
        public void Play(long from, long to)
        {
            for (Now = from; Now < to; Now += 500)
            {
                Latest.Emit(8_000);
                Track.Tick();
            }
        }
    }

    private sealed class Factory : IMeetingTrackCaptureFactory
    {
        public List<FakeCapture> Captures { get; } = [];

        public List<string?> Asked { get; } = [];

        public Task<IMeetingTrackCapture> CreateMicrophoneAsync(
            AudioDeviceId? preferredDeviceId,
            CancellationToken cancellationToken)
        {
            Asked.Add(preferredDeviceId?.Value);
            return Task.FromResult<IMeetingTrackCapture>(Made(preferredDeviceId ?? new AudioDeviceId("headset")));
        }

        public Task<IMeetingTrackCapture> CreateLoopbackAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IMeetingTrackCapture>(Made(null));

        private FakeCapture Made(AudioDeviceId? id)
        {
            var capture = new FakeCapture { DeviceId = id };
            Captures.Add(capture);
            return capture;
        }
    }

    private sealed class FakeCapture : IMeetingTrackCapture
    {
        public AudioDeviceId? DeviceId { get; init; }

        public bool Started { get; private set; }

        public TaskCompletionSource Gone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event EventHandler<ReadOnlyMemory<float>>? SamplesAvailable;

        public event EventHandler<Exception?>? Stopped;

        public void Start() => Started = true;

        public void Stop() => Stopped?.Invoke(this, null);

        public void Fail() => Stopped?.Invoke(this, new InvalidOperationException("Lost."));

        public void Emit(int samples, float level = 0.25f)
        {
            var sound = new float[samples];
            Array.Fill(sound, level);
            SamplesAvailable?.Invoke(this, sound);
        }

        public ValueTask DisposeAsync()
        {
            Gone.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Devices(params AudioDeviceInfo[] devices) : IAudioDeviceCatalog
    {
        public event EventHandler<AudioDeviceChange>? DevicesChanged
        {
            add { }
            remove { }
        }

        public Task<IReadOnlyList<AudioDeviceInfo>> GetCaptureDevicesAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AudioDeviceInfo>>(devices);

        public void Dispose()
        {
        }
    }
}
