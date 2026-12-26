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

    [Fact]
    public void APausePutBackNeverMakesAPieceLongerThanAMinute()
    {
        using var writer = CallWriter();
        var clockMs = 0L;
        Feed(writer, ref clockMs, seconds: 55, level: 0.5f);
        Feed(writer, ref clockMs, seconds: 8, level: 0f);
        Feed(writer, ref clockMs, seconds: 1, level: 0.5f);

        var pieces = writer.FinalizeAll();

        Assert.Equal([(0L, 60L * Rate), (60_000L, 4L * Rate)], pieces.Select(p => (p.StartMs, p.FrameCount)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusedCaptureRecordsTheDefaultOutputInstead(bool refusedWhenBuilt)
    {
        var refused = new FakeCapture { RefusesToStart = true };
        var fallback = new FakeCapture();
        var factory = new DefaultMeetingTrackCaptureFactory(
            () => refusedWhenBuilt
                ? throw new InvalidOperationException("Refused.")
                : Task.FromResult<IMeetingTrackCapture>(refused),
            () => fallback);
        var heard = 0;

        await using var capture = await factory.CreateLoopbackAsync(CancellationToken.None);
        capture.SamplesAvailable += (_, samples) => heard += samples.Length;
        capture.Start();
        fallback.Emit(160);
        refused.Emit(160);

        Assert.True(fallback.Started);
        Assert.Equal(160, heard);
        Assert.Equal(!refusedWhenBuilt, refused.Disposed);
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

        public bool Disposed { get; private set; }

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

        public void Stop() => Stopped?.Invoke(this, null);

        public void Emit(int samples) => SamplesAvailable?.Invoke(this, new float[samples]);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
