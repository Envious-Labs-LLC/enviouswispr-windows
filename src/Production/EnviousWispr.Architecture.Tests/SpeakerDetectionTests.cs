using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Speakers;
using EnviousWispr.Services.Runtime;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The speaker worker, run for real with a stand-in for the model. Ref: #836.</summary>
public sealed class SpeakerDetectionTests
{
    private const int Second = SpeakerDetection.SampleRate;

    [Fact]
    public async Task TheWholeRecordingReachesTheWorkerInOrder()
    {
        // 30 s of one sign, then 40 s of the other: two full stretches and a last short one.
        var samples = new float[70 * Second];
        Array.Fill(samples, 0.5f, 0, 30 * Second);
        Array.Fill(samples, -0.5f, 30 * Second, 40 * Second);
        var heard = new List<TimeSpan>();

        var result = await RunAsync(new ArraySource(samples), heard: new Listener(heard.Add));

        Assert.Equal(SpeakerDetectionOutcome.Completed, result.Outcome);
        Assert.Equal(
            [new SpeakerSegment(1, 0, 30_000), new SpeakerSegment(2, 30_000, 60_000), new SpeakerSegment(2, 60_000, 70_000)],
            result.Segments);
        Assert.Equal([TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(70)], heard);
    }

    [Fact]
    public async Task AWorkerThatStopsAnsweringEndsAsStalled()
    {
        var result = await RunAsync(
            new ArraySource(new float[Second]),
            ["--test-speakers-delay-ms", "60000"],
            limit: TimeSpan.FromSeconds(3));

        Assert.Equal(SpeakerDetectionOutcome.Stalled, result.Outcome);
        Assert.Empty(result.Segments);
    }

    [Fact]
    public async Task AModelThatCannotBeLoadedEndsAsFailed()
    {
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".gguf");

        var result = await SpeakerDetection.RunAsync(
            WorkerPath(),
            ["--speaker-model", missing, "--asr-transcribe-library-directory", Path.GetTempPath()],
            new ArraySource(new float[Second]),
            heard: null,
            CancellationToken.None);

        Assert.Equal(SpeakerDetectionOutcome.Failed, result.Outcome);
    }

    [Fact]
    public async Task ARecordingThatStopsBeingReadableEndsAsFailed()
    {
        var result = await RunAsync(new BrokenSource());

        Assert.Equal(SpeakerDetectionOutcome.Failed, result.Outcome);
    }

    [Fact]
    public async Task StopEndsTheStepAtOnce()
    {
        using var stop = new CancellationTokenSource();
        var samples = new float[90 * Second];

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SpeakerDetection.RunAsync(
            WorkerPath(),
            ["--test-speakers-stub"],
            new ArraySource(samples),
            heard: new Listener(_ => stop.Cancel()),
            stop.Token));
    }

    private static Task<SpeakerDetectionResult> RunAsync(
        IAudioSampleSource audio,
        string[]? more = null,
        IProgress<TimeSpan>? heard = null,
        TimeSpan? limit = null) => SpeakerDetection.RunAsync(
            WorkerPath(),
            ["--test-speakers-stub", .. more ?? []],
            audio,
            heard,
            CancellationToken.None,
            limit);

    private static string WorkerPath()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "EnviousWispr.RuntimeWorker.exe");
        Assert.True(File.Exists(path), $"Runtime worker missing: {path}");
        return path;
    }

    /// <summary>Told on the caller's own thread, so what a test sees is what had happened.</summary>
    private sealed class Listener(Action<TimeSpan> heard) : IProgress<TimeSpan>
    {
        public void Report(TimeSpan value) => heard(value);
    }

    private sealed class ArraySource(float[] samples) : IAudioSampleSource
    {
        private int _position;

        public TimeSpan? Duration => TimeSpan.FromSeconds(samples.Length / (double)Second);

        public int Read(Span<float> buffer)
        {
            // Less than was asked, as a real decoder gives.
            var count = Math.Min(Math.Min(buffer.Length, Second / 3), samples.Length - _position);
            samples.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
    }

    private sealed class BrokenSource : IAudioSampleSource
    {
        public TimeSpan? Duration => null;

        public int Read(Span<float> buffer) => throw new IOException("test");
    }
}
