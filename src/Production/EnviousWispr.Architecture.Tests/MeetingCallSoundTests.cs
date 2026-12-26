using System.Buffers.Binary;
using EnviousWispr.Audio;
using EnviousWispr.Core.Meetings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The call sound of a meeting: how its pauses are stored now that the capture sends zeros while nothing
/// plays (#624), and what happens where Windows refuses that capture.
/// </summary>
public sealed class MeetingCallSoundTests : IDisposable
{
    private const int Rate = MeetingAudioFormat.SampleRate;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"ew-call-sound-{Guid.NewGuid():N}");

    public MeetingCallSoundTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void AShortPauseStaysInThePieceAndALongOneIsLeftOut()
    {
        using var writer = CallWriter();
        var clockMs = 0L;
        Feed(writer, ref clockMs, seconds: 5, level: 0f);
        Feed(writer, ref clockMs, seconds: 1, level: 0.5f);
        Feed(writer, ref clockMs, seconds: 3, level: 0f);
        Feed(writer, ref clockMs, seconds: 1, level: 0.5f);
        Feed(writer, ref clockMs, seconds: 12, level: 0f);
        Feed(writer, ref clockMs, seconds: 1, level: 0.5f);

        var pieces = writer.FinalizeAll();

        Assert.Equal([(5_000L, 5L * Rate), (22_000L, 1L * Rate)], pieces.Select(p => (p.StartMs, p.FrameCount)));
        Assert.Equal(0, SampleAt(pieces[0], 2 * Rate));
        Assert.NotEqual(0, SampleAt(pieces[0], (4 * Rate) + 1));
    }

    [Fact]
    public void APauseBrokenByATimeWithNoSoundAtAllIsNotJoinedOn()
    {
        using var writer = CallWriter();
        var clockMs = 0L;
        Feed(writer, ref clockMs, seconds: 1, level: 0.5f);
        Feed(writer, ref clockMs, seconds: 2, level: 0f);
        clockMs += 5_000;
        Feed(writer, ref clockMs, seconds: 1, level: 0.5f);

        var pieces = writer.FinalizeAll();

        Assert.Equal([(0L, 1L * Rate), (8_000L, 1L * Rate)], pieces.Select(p => (p.StartMs, p.FrameCount)));
    }

    [Theory]
    [InlineData(55, 8)]
    [InlineData(60, 3)] // the pause starts just as a file fills up
    public void APausePutBackNeverMakesAPieceLongerThanAMinute(int sound, int pause)
    {
        using var writer = CallWriter();
        var clockMs = 0L;
        Feed(writer, ref clockMs, seconds: sound, level: 0.5f);
        Feed(writer, ref clockMs, seconds: pause, level: 0f);
        Feed(writer, ref clockMs, seconds: 1, level: 0.5f);

        var pieces = writer.FinalizeAll();

        Assert.Equal([(0L, 60L * Rate), (60_000L, 4L * Rate)], pieces.Select(p => (p.StartMs, p.FrameCount)));
    }

    [Theory]
    [InlineData(Refusal.WhenBuilt)]
    [InlineData(Refusal.WhenStarted)]
    [InlineData(Refusal.JustAfterStart)]
    public async Task ARefusedCaptureRecordsTheDefaultOutputInstead(Refusal refusal)
    {
        var refused = new FakeCapture { RefusesToStart = refusal == Refusal.WhenStarted };
        var fallback = new FakeCapture();
        var factory = new DefaultMeetingTrackCaptureFactory(
            () => refusal == Refusal.WhenBuilt
                ? throw new InvalidOperationException("Refused.")
                : Task.FromResult<IMeetingTrackCapture>(refused),
            () => fallback);
        var heard = 0;
        var lost = 0;

        await using var capture = await factory.CreateLoopbackAsync(CancellationToken.None);
        capture.SamplesAvailable += (_, samples) => heard += samples.Length;
        capture.Stopped += (_, _) => lost++;
        capture.Start();
        if (refusal == Refusal.JustAfterStart)
        {
            refused.Fail();
        }

        fallback.Emit(160);
        refused.Emit(160);

        Assert.True(fallback.Started);
        Assert.Equal(160, heard);
        Assert.Equal(0, lost);
        Assert.Equal(refusal != Refusal.WhenBuilt, refused.Disposed);
    }

    [Fact]
    public async Task ACaptureLostAfterItsFirstSoundIsReportedNotReplaced()
    {
        var first = new FakeCapture();
        var fallback = new FakeCapture();
        var factory = new DefaultMeetingTrackCaptureFactory(
            () => Task.FromResult<IMeetingTrackCapture>(first),
            () => fallback);
        var lost = 0;

        await using var capture = await factory.CreateLoopbackAsync(CancellationToken.None);
        capture.Stopped += (_, _) => lost++;
        capture.Start();
        first.Emit(160);
        first.Fail();

        Assert.Equal(1, lost);
        Assert.False(fallback.Started);
    }

    [Fact]
    public async Task ACaptureThatNeverOpensIsGivenUpOnAndClosedIfItOpensLate()
    {
        var opening = new TaskCompletionSource<IMeetingTrackCapture>();
        var late = new FakeCapture();
        var fallback = new FakeCapture();
        var factory = new DefaultMeetingTrackCaptureFactory(() => opening.Task, () => fallback, TimeSpan.Zero);

        await using var capture = await factory.CreateLoopbackAsync(CancellationToken.None);
        capture.Start();
        opening.SetResult(late);
        await late.WhenDisposed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(fallback.Started);
        Assert.False(late.Started);
    }

    [Fact]
    public async Task AStopThatWaitsForTheCapturesLastWordReturns()
    {
        var first = new FakeCapture { StopWaitsForItsThread = true };
        var factory = new DefaultMeetingTrackCaptureFactory(
            () => Task.FromResult<IMeetingTrackCapture>(first),
            () => new FakeCapture());
        var ended = 0;

        await using var capture = await factory.CreateLoopbackAsync(CancellationToken.None);
        capture.Stopped += (_, _) => ended++;
        capture.Start();
        capture.Stop();

        Assert.True(first.ItsThreadReturned);
        Assert.Equal(1, ended);
    }

    public enum Refusal
    {
        WhenBuilt,
        WhenStarted,
        JustAfterStart,
    }

    private MeetingTrackSegmentWriter CallWriter() =>
        new(_directory, MeetingTrackKind.System, heldSilenceMs: 10_000);

    /// <summary>Buffers of 100 ms, each stamped with the time it covers from, as the session stamps them.</summary>
    private static void Feed(MeetingTrackSegmentWriter writer, ref long clockMs, int seconds, float level)
    {
        var buffer = new float[Rate / 10];
        Array.Fill(buffer, level);
        for (var i = 0; i < seconds * 10; i++)
        {
            writer.WriteSamples(buffer, clockMs);
            clockMs += 100;
        }
    }

    private short SampleAt(MeetingSegmentInfo piece, int frame)
    {
        var bytes = File.ReadAllBytes(Path.Combine(_directory, piece.FileName));
        return BinaryPrimitives.ReadInt16LittleEndian(
            bytes.AsSpan(MeetingAudioFormat.WavHeaderBytes + (frame * MeetingAudioFormat.BytesPerSample)));
    }

    private sealed class FakeCapture : IMeetingTrackCapture
    {
        public bool RefusesToStart { get; init; }

        public bool Started { get; private set; }

        public bool StopWaitsForItsThread { get; init; }

        public bool ItsThreadReturned { get; private set; }

        public bool Disposed => WhenDisposed.Task.IsCompleted;

        public TaskCompletionSource WhenDisposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event EventHandler<ReadOnlyMemory<float>>? SamplesAvailable;

        public event EventHandler<Exception?>? Stopped;

        public void Start()
        {
            if (RefusesToStart)
            {
                throw new InvalidOperationException("Refused.");
            }

            Started = true;
        }

        public void Stop()
        {
            if (!StopWaitsForItsThread)
            {
                Stopped?.Invoke(this, null);
                return;
            }

            // A stop that has its last word said on the capture's own thread and waits for that thread.
            var itsThread = new Thread(() => Stopped?.Invoke(this, null)) { IsBackground = true };
            itsThread.Start();
            ItsThreadReturned = itsThread.Join(TimeSpan.FromSeconds(10));
        }

        public void Fail() => Stopped?.Invoke(this, new InvalidOperationException("Lost."));

        public void Emit(int samples) => SamplesAvailable?.Invoke(this, new float[samples]);

        public ValueTask DisposeAsync()
        {
            WhenDisposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
