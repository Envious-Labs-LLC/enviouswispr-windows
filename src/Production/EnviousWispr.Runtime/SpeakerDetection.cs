using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Speakers;

namespace EnviousWispr.Services.Runtime;

public enum SpeakerDetectionOutcome
{
    /// <summary>The whole recording was heard; the segments say who spoke when.</summary>
    Completed,

    /// <summary>The worker, the model or the recording could not be used.</summary>
    Failed,

    /// <summary>The worker stopped answering.</summary>
    Stalled,
}

public sealed record SpeakerDetectionResult(SpeakerDetectionOutcome Outcome, IReadOnlyList<SpeakerSegment> Segments);

/// <summary>Who speaks when in one recording, worked out in a worker of its own that is gone afterwards. Ref: #836.</summary>
/// <remarks>
/// A SEPARATE PROCESS, like every model here: native code that dies takes a worker, not the app, and its memory is given
/// back the moment the file is done. THE LIMIT IS ON SILENCE, NOT ON LENGTH: the recording is sent in half-minute
/// stretches and each must be answered in time, so a long file on a slow PC is never cut off while it is moving.
/// </remarks>
public static class SpeakerDetection
{
    public static readonly TimeSpan NoProgressTimeout = TimeSpan.FromSeconds(60);

    internal const int SampleRate = 16_000;
    internal const int PieceSamples = SampleRate * 30;

    private static readonly SpeakerDetectionResult Failed = new(SpeakerDetectionOutcome.Failed, []);
    private static readonly SpeakerDetectionResult Stalled = new(SpeakerDetectionOutcome.Stalled, []);

    /// <param name="heard">Told how much of the recording has been worked through.</param>
    public static async Task<SpeakerDetectionResult> RunAsync(
        string workerExecutable,
        IEnumerable<string> workerArguments,
        IAudioSampleSource audio,
        IProgress<TimeSpan>? heard,
        CancellationToken cancellationToken,
        TimeSpan? noProgressTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(audio);
        var limit = noProgressTimeout ?? NoProgressTimeout;
        await using var supervisor = new RuntimeWorkerSupervisor(
            workerExecutable,
            workerArguments,
            maximumRestarts: 0,
            stageStallTimeout: limit,
            maxProgressStartupTimeout: limit);
        if (!(await supervisor.StartAsync(limit, cancellationToken).ConfigureAwait(false)).Succeeded)
        {
            return Failed;
        }

        var samples = new float[PieceSamples];
        var mapName = $"EnviousWispr.Speakers.{Guid.NewGuid():N}";
        using var map = MemoryMappedFile.CreateNew(mapName, (long)PieceSamples * sizeof(float));
        var total = 0L;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var filled = 0;
            try
            {
                int read;
                while (filled < samples.Length && (read = audio.Read(samples.AsSpan(filled))) > 0)
                {
                    filled += read;
                }
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
                return Failed;
            }

            if (filled == 0)
            {
                break;
            }

            // The reply has come back before the next stretch is written, so one block of memory serves every stretch.
            using (var view = map.CreateViewStream(0, (long)filled * sizeof(float), MemoryMappedFileAccess.Write))
            {
                view.Write(MemoryMarshal.AsBytes(samples.AsSpan(0, filled)));
            }

            var (fed, stalled) = await SendAsync(supervisor, "speakers-feed", new(mapName, filled), limit, cancellationToken)
                .ConfigureAwait(false);
            if (fed is not { Status: "complete" })
            {
                return stalled ? Stalled : Failed;
            }

            total += filled;
            heard?.Report(TimeSpan.FromSeconds(total / (double)SampleRate));
        }

        var (finished, late) = await SendAsync(supervisor, "speakers-finish", audio: null, limit, cancellationToken)
            .ConfigureAwait(false);
        if (finished is not { Status: "complete", SpeakerSegments: { } segments })
        {
            return late ? Stalled : Failed;
        }

        return new SpeakerDetectionResult(SpeakerDetectionOutcome.Completed, segments);
    }

    private static async Task<(RuntimeWorkerResponse? Response, bool Stalled)> SendAsync(
        RuntimeWorkerSupervisor supervisor,
        string command,
        RuntimeWorkerSpeakerAudio? audio,
        TimeSpan limit,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var response = await supervisor.SendSpeakersAsync(command, audio, limit, cancellationToken).ConfigureAwait(false);
        return (response, response is null && Stopwatch.GetElapsedTime(started) >= limit);
    }
}
