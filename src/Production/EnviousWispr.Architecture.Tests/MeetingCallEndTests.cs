using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Meetings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>How a recording ends after its call, while another program makes sound.</summary>
public sealed class MeetingCallEndTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DetectedCallSignal Zoom = new("Zoom", "zoom", IsBrowser: false, 100, HasAudioSignal: true);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"ew-call-end-{Guid.NewGuid():N}");
    private readonly CallDetectionPolicy _policy = new();

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void SoundDuringTheCountdownPausesItAndItGoesOnWithTheTimeLeft()
    {
        ReleaseAt60AndCount();
        Assert.Equal(CallDetectionActionKind.UpdateEndCountdown, Poll(68).Action);

        // 7.5 s were counted when the other program made its sound, so 2.5 s are left.
        Assert.Equal(CallDetectionActionKind.DismissEndCountdown, Poll(69, soundAt: 69).Action);
        Assert.Equal(CallDetectionActionKind.None, Poll(73.5, soundAt: 69).Action);
        var back = Poll(74.5, soundAt: 69);
        Assert.Equal((CallDetectionActionKind.ShowEndCountdown, 3), (back.Action, back.RemainingSeconds));
        _policy.NotifyEndCountdownShown(T0.AddSeconds(74.5));

        Assert.NotEqual(CallDetectionActionKind.AutoStopRecording, Poll(76.5, soundAt: 69).Action);
        var stop = Poll(77, soundAt: 69);
        Assert.Equal(CallDetectionActionKind.AutoStopRecording, stop.Action);
        Assert.Equal(T0.AddSeconds(60), stop.MicReleasedAtUtc);
    }

    [Fact]
    public void SteadySoundHoldsItOnlyUntilTheCapFromTheRelease()
    {
        ReleaseAt60AndCount();
        Assert.Equal(CallDetectionActionKind.DismissEndCountdown, Poll(64, soundAt: 64).Action);

        var capAt = 60 + CallDetectionPolicy.CallSoundHoldCap.TotalSeconds;
        Assert.Equal(CallDetectionActionKind.None, Poll(capAt - 0.5, soundAt: capAt - 0.5).Action);
        Assert.Equal(CallDetectionActionKind.ShowEndCountdown, Poll(capAt, soundAt: capAt).Action);
        _policy.NotifyEndCountdownShown(T0.AddSeconds(capAt));
        Assert.Equal(CallDetectionActionKind.AutoStopRecording, Poll(capAt + 8, soundAt: capAt + 8).Action);
    }

    [Theory]
    [InlineData(2_000, 1)] // a blip goes
    [InlineData(2_001, 2)] // more than that may be people talking on
    public void OnlyABlipOnTheCallSideIsLeftOut(long lateMs, int turnsKept)
    {
        var turns = new List<MeetingTranscriptTurn>
        {
            Turn(MeetingTrackKind.System, 12_000, 13_000), // within 3 s of the release
            Turn(MeetingTrackKind.System, 13_001, 13_001 + lateMs),
        };
        LateCallSound.LeaveOut(turns, micReleasedMs: 10_000);
        Assert.Equal(turnsKept, turns.Count);

        var mine = new List<MeetingTranscriptTurn> { Turn(MeetingTrackKind.Microphone, 30_000, 31_000) };
        LateCallSound.LeaveOut(mine, micReleasedMs: 10_000);
        LateCallSound.LeaveOut(turns, micReleasedMs: null);
        Assert.Single(mine);
        Assert.Equal(turnsKept, turns.Count);
    }

    [Fact]
    public async Task AMeetingSavedBeforeTheReleaseTimeWasKeptStillLoads()
    {
        using var store = new MeetingStore(_directory);
        var record = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), T0, FinalAsrEngine.Parakeet);
        await store.SaveRecordAsync(record);

        var file = Path.Combine(store.GetMeetingDirectory(record.Id), "meeting.json");
        Assert.DoesNotContain("micReleasedMs", await File.ReadAllTextAsync(file), StringComparison.Ordinal);
        Assert.Null((await store.TryGetAsync(record.Id))!.MicReleasedMs);

        await store.SaveRecordAsync(record with { MicReleasedMs = 107_000 });
        Assert.Equal(107_000, (await store.TryGetAsync(record.Id))!.MicReleasedMs);
    }

    private static MeetingTranscriptTurn Turn(MeetingTrackKind track, long startMs, long endMs) =>
        new(Guid.NewGuid(), track, startMs, endMs, "Right.");

    private void ReleaseAt60AndCount()
    {
        _policy.Evaluate(T0, MeetingCallDetectionMode.AutoStart, Zoom, isMeetingRecording: false, isDictationActive: false);
        Poll(30, call: Zoom);
        Poll(60);
        Assert.Equal(CallDetectionActionKind.ShowEndCountdown, Poll(61.5).Action);
        _policy.NotifyEndCountdownShown(T0.AddSeconds(61.5));
    }

    private CallDetectionDecision Poll(double seconds, double? soundAt = null, DetectedCallSignal? call = null) =>
        _policy.Evaluate(
            T0.AddSeconds(seconds),
            MeetingCallDetectionMode.AutoStart,
            call,
            isMeetingRecording: true,
            isDictationActive: false,
            callSoundHeardAtUtc: soundAt is { } at ? T0.AddSeconds(at) : null);
}
