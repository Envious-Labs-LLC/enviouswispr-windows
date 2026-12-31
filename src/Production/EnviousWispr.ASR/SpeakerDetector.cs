using System.Runtime.InteropServices;
using EnviousWispr.Core.Speakers;

namespace EnviousWispr.ASR;

/// <summary>One recording's speaker detection: fed in order, then asked who spoke when. Ref: #836.</summary>
public interface ISpeakerDetector : IDisposable
{
    /// <summary>The next stretch of the recording, 16 kHz mono.</summary>
    void Feed(float[] samples);

    /// <summary>Every stretch of every voice, once the whole recording has been fed.</summary>
    IReadOnlyList<SpeakerSegment> Finish();
}

/// <summary>Speaker detection by the speech library, on the processor. Ref: #836.</summary>
/// <remarks>
/// THE PROCESSOR, NOT THE CARD: an hour of audio takes well under two minutes on it, and it leaves the card's memory to
/// the speech and polish models. FED IN STRETCHES, the answer is the same as for the whole recording at once (measured on
/// an hour with seven voices), so the recording never sits in memory whole.
/// </remarks>
public sealed class SpeakerDetector : ISpeakerDetector
{
    /// <summary>Where the model ships, from the app's own folder.</summary>
    public const string RelativeModelPath = @"speaker-model\Nemotron-3-Diarization-Q8_0.gguf";

    private nint _model;
    private nint _session;

    private SpeakerDetector()
    {
    }

    public static SpeakerDetector Open(string modelPath, string libraryDirectory)
    {
        TranscribeNative.Initialize(libraryDirectory);
        TranscribeNative.RequireSpeakerDetection();
        var stream = new SpeakerDetector();
        try
        {
            TranscribeNative.ModelLoadParamsInit(out var load);
            load.Backend = TranscribeNative.BackendCpu;
            Require(TranscribeNative.ModelLoadFile(TranscribeNative.Utf8(modelPath), in load, out stream._model), "model load");
            Require(TranscribeNative.DiarizeSessionInit(stream._model, nint.Zero, out stream._session), "session");
            Require(TranscribeNative.DiarizeStreamBegin(stream._session, nint.Zero), "stream begin");
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public void Feed(float[] samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ObjectDisposedException.ThrowIf(_session == nint.Zero, this);
        Require(TranscribeNative.DiarizeStreamFeed(_session, samples, samples.Length), "feed");
    }

    public IReadOnlyList<SpeakerSegment> Finish()
    {
        ObjectDisposedException.ThrowIf(_session == nint.Zero, this);
        Require(TranscribeNative.DiarizeStreamFlush(_session), "flush");
        var count = TranscribeNative.DiarizeSegmentCount(_session);
        var segments = new List<SpeakerSegment>(count);
        for (var index = 0; index < count; index++)
        {
            var row = new TranscribeNative.SpeakerSegmentRow
            {
                StructSize = (ulong)Marshal.SizeOf<TranscribeNative.SpeakerSegmentRow>(),
            };
            Require(TranscribeNative.DiarizeGetSegment(_session, index, ref row), "segment");
            if (row.SpeakerId > 0 && row.EndMs > row.StartMs)
            {
                segments.Add(new SpeakerSegment(row.SpeakerId, row.StartMs, row.EndMs));
            }
        }

        return segments;
    }

    public void Dispose()
    {
        if (_session != nint.Zero)
        {
            TranscribeNative.DiarizeSessionFree(_session);
            _session = nint.Zero;
        }

        if (_model != nint.Zero)
        {
            TranscribeNative.ModelFree(_model);
            _model = nint.Zero;
        }
    }

    private static void Require(int status, string step)
    {
        if (status != TranscribeStatus.Ok)
        {
            throw new TranscribeLibraryException($"speaker detection {step} status {status}");
        }
    }
}
