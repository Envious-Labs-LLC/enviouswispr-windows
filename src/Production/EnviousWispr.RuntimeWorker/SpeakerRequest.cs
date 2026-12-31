using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using EnviousWispr.ASR;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Speakers;

namespace EnviousWispr.RuntimeWorker;

/// <summary>The speaker worker's two requests: hear one stretch of a recording, then say who spoke when. Ref: #836.</summary>
internal static class SpeakerRequest
{
    public static RuntimeWorkerResponse Feed(int protocolVersion, RuntimeWorkerRequest request, ISpeakerDetector? detector)
    {
        if (detector is null || request.SpeakerAudio is not { SampleCount: > 0 } audio)
        {
            return Failure(protocolVersion, request.RequestId);
        }

        try
        {
            var samples = new float[audio.SampleCount];
            using var map = MemoryMappedFile.OpenExisting(audio.MemoryMapName, MemoryMappedFileRights.Read);
            using var view = map.CreateViewStream(
                0,
                checked((long)audio.SampleCount * sizeof(float)),
                MemoryMappedFileAccess.Read);
            view.ReadExactly(MemoryMarshal.AsBytes(samples.AsSpan()));
            detector.Feed(samples);
            return new RuntimeWorkerResponse(protocolVersion, request.RequestId, Status: "complete");
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return Failure(protocolVersion, request.RequestId);
        }
    }

    public static RuntimeWorkerResponse Finish(int protocolVersion, RuntimeWorkerRequest request, ISpeakerDetector? detector)
    {
        if (detector is null)
        {
            return Failure(protocolVersion, request.RequestId);
        }

        try
        {
            return new RuntimeWorkerResponse(
                protocolVersion,
                request.RequestId,
                Status: "complete",
                SpeakerSegments: detector.Finish());
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return Failure(protocolVersion, request.RequestId);
        }
    }

    public static RuntimeWorkerResponse Failure(int protocolVersion, Guid requestId) => new(
        protocolVersion,
        requestId,
        Status: "failed",
        Error: new AppError(AppErrorCode.TranscriptionFailed, AppErrorStage.FinalAsr, CanRetry: false));
}

/// <summary>
/// Test-only: no model. Each stretch comes back as one segment at its place in the recording, voice 2 when its first
/// sample is negative and 1 otherwise, so a test sees that the audio arrived whole and in order.
/// </summary>
internal sealed class StubSpeakerDetector(int delayMilliseconds) : ISpeakerDetector
{
    private const int SamplesPerMillisecond = 16;
    private readonly List<SpeakerSegment> _segments = [];
    private long _samples;

    public void Feed(float[] samples)
    {
        Thread.Sleep(delayMilliseconds);
        var start = _samples / SamplesPerMillisecond;
        _samples += samples.Length;
        _segments.Add(new SpeakerSegment(samples[0] < 0 ? 2 : 1, start, _samples / SamplesPerMillisecond));
    }

    public IReadOnlyList<SpeakerSegment> Finish() => _segments;

    public void Dispose()
    {
    }
}
