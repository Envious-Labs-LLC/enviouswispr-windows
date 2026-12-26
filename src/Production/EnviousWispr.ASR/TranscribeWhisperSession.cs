using System.Runtime.InteropServices;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.ASR;

/// <summary>One segment of a Whisper run, in the library's order.</summary>
internal readonly record struct WhisperSegmentRow(string Text, TimeSpan Start, TimeSpan End);

/// <summary>One word with its measured times, and the segment it belongs to.</summary>
internal readonly record struct WhisperWordRow(string Text, TimeSpan Start, TimeSpan End, int Segment);

/// <summary>One 30 second window: its "no speech" score and how many segments it added, in order.</summary>
internal readonly record struct WhisperWindow(float NoSpeechProbability, int Segments);

/// <param name="DetectedLanguage">The language the library picked; null when it was given one.</param>
/// <param name="LanguageLogProbability">How sure it was of that pick, as a log probability.</param>
internal sealed record WhisperRun(
    int Status,
    IReadOnlyList<WhisperSegmentRow> Segments,
    IReadOnlyList<WhisperWordRow> Words,
    IReadOnlyList<WhisperWindow> Windows,
    string? DetectedLanguage = null,
    float? LanguageLogProbability = null);

/// <summary>The working memory of one loaded model. It is kept between takes and allows one run at a time.</summary>
internal interface IWhisperSession : IDisposable
{
    /// <summary>One decode of 16 kHz mono audio. A null language lets the model pick it.</summary>
    WhisperRun Run(
        float[] samples,
        string? language,
        bool wordTimes,
        Action<double>? onProgress,
        CancellationToken cancellationToken);

    /// <summary>The same decode asked for no time marks. The model then reads some audio it passed by.</summary>
    WhisperRun RunWithoutTimeMarks(float[] samples, string? language, CancellationToken cancellationToken);
}

internal interface IWhisperModel : IDisposable
{
    /// <summary>The device the model was loaded on, as the library names it: "CPU" or "Vulkan0".</summary>
    string Backend { get; }

    IWhisperSession OpenSession();
}

/// <summary>A Whisper model loaded by transcribe.cpp. Ref: #547.</summary>
internal sealed class TranscribeWhisperModel : IWhisperModel
{
    private readonly int _threads;
    private nint _model;

    private TranscribeWhisperModel(nint model, int threads)
    {
        _model = model;
        _threads = threads;
        Backend = Marshal.PtrToStringUTF8(TranscribeNative.ModelBackend(model)) ?? string.Empty;
    }

    public string Backend { get; }

    public static IWhisperModel Load(WhisperEngineOptions options)
    {
        TranscribeNative.Initialize(options.LibraryDirectory ?? CohereWorkerEngine.DefaultLibraryDirectory);
        TranscribeNative.RequireWhisper();
        TranscribeNative.ModelLoadParamsInit(out var load);

        // Vulkan is required, never preferred: the library refuses the load when the card cannot do it,
        // so words made on the processor are never passed off as the card's.
        load.Backend = options.Provider == RuntimeProviderKind.Vulkan
            ? TranscribeNative.BackendVulkan
            : TranscribeNative.BackendCpu;
        var status = TranscribeNative.ModelLoadFile(TranscribeNative.Utf8(options.ModelPath), in load, out var model);
        if (status != TranscribeStatus.Ok)
        {
            throw new TranscribeLibraryException($"transcribe_model_load_file status {status}");
        }

        options.OnInitStage?.Invoke("WeightsMapped");
        return new TranscribeWhisperModel(model, options.ThreadCount);
    }

    public IWhisperSession OpenSession()
    {
        ObjectDisposedException.ThrowIf(_model == nint.Zero, this);
        return new TranscribeWhisperSession(_model, _threads);
    }

    public void Dispose()
    {
        if (_model != nint.Zero)
        {
            TranscribeNative.ModelFree(_model);
            _model = nint.Zero;
        }
    }
}

internal sealed class TranscribeWhisperSession : IWhisperSession
{
    private readonly TranscribeNative.AbortCallback _abort;
    private readonly TranscribeNative.ProgressCallback _progress;
    private nint _session;
    private volatile bool _abortRequested;
    private Action<double>? _onProgress;

    public TranscribeWhisperSession(nint model, int threads)
    {
        _abort = _ => _abortRequested;
        _progress = (done, total, _) =>
        {
            if (total > 0)
            {
                _onProgress?.Invoke(Math.Clamp(done / (double)total, 0.0, 1.0));
            }
        };

        TranscribeNative.SessionParamsInit(out var parameters);
        parameters.Threads = threads;
        var status = TranscribeNative.SessionInit(model, in parameters, out _session);
        if (status != TranscribeStatus.Ok)
        {
            throw new TranscribeLibraryException($"transcribe_session_init status {status}");
        }
    }

    public WhisperRun Run(
        float[] samples,
        string? language,
        bool wordTimes,
        Action<double>? onProgress,
        CancellationToken cancellationToken) =>
        Decode(
            samples,
            language,
            wordTimes ? TranscribeNative.TimestampsWord : TranscribeNative.TimestampsSegment,
            onProgress,
            cancellationToken);

    public WhisperRun RunWithoutTimeMarks(float[] samples, string? language, CancellationToken cancellationToken) =>
        Decode(samples, language, TranscribeNative.TimestampsNone, onProgress: null, cancellationToken);

    private WhisperRun Decode(
        float[] samples,
        string? language,
        int timestamps,
        Action<double>? onProgress,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_session == nint.Zero, this);
        _abortRequested = false;
        _onProgress = onProgress;
        var code = language is null ? nint.Zero : Marshal.StringToCoTaskMemUTF8(language);
        try
        {
            TranscribeNative.SetAbortCallback(_session, _abort, nint.Zero);
            _ = TranscribeNative.SetWhisperProgressCallback(_session, _progress, nint.Zero);
            using var registration = cancellationToken.Register(() => _abortRequested = true);
            TranscribeNative.RunParamsInit(out var parameters);
            parameters.Language = code;
            parameters.Timestamps = timestamps;
            var status = TranscribeNative.Run(_session, samples, samples.Length, in parameters);
            return status is TranscribeStatus.Ok or TranscribeStatus.OutputTruncated or TranscribeStatus.OutputRepetition
                ? Read(status, timestamps == TranscribeNative.TimestampsWord, pickedLanguage: language is null)
                : new WhisperRun(status, [], [], []);
        }
        finally
        {
            TranscribeNative.SetAbortCallback(_session, null, nint.Zero);
            _ = TranscribeNative.SetWhisperProgressCallback(_session, null, nint.Zero);
            _onProgress = null;
            Marshal.FreeCoTaskMem(code);
        }
    }

    public void Dispose()
    {
        if (_session != nint.Zero)
        {
            TranscribeNative.SessionFree(_session);
            _session = nint.Zero;
        }
    }

    // Every string is copied out here: the library owns its text only until the next run.
    private WhisperRun Read(int status, bool wordTimes, bool pickedLanguage)
    {
        var segments = new List<WhisperSegmentRow>();
        var segmentCount = TranscribeNative.SegmentCount(_session);
        for (var index = 0; index < segmentCount; index++)
        {
            var row = new TranscribeNative.SegmentRow { StructSize = (ulong)Marshal.SizeOf<TranscribeNative.SegmentRow>() };
            Check(TranscribeNative.GetSegment(_session, index, ref row), "transcribe_get_segment");
            segments.Add(new WhisperSegmentRow(
                Marshal.PtrToStringUTF8(row.Text) ?? string.Empty,
                TimeSpan.FromMilliseconds(row.StartMs),
                TimeSpan.FromMilliseconds(row.EndMs)));
        }

        var words = new List<WhisperWordRow>();
        var wordCount = wordTimes ? TranscribeNative.WordCount(_session) : 0;
        for (var index = 0; index < wordCount; index++)
        {
            var row = new TranscribeNative.WordRow { StructSize = (ulong)Marshal.SizeOf<TranscribeNative.WordRow>() };
            Check(TranscribeNative.GetWord(_session, index, ref row), "transcribe_get_word");
            words.Add(new WhisperWordRow(
                Marshal.PtrToStringUTF8(row.Text) ?? string.Empty,
                TimeSpan.FromMilliseconds(row.StartMs),
                TimeSpan.FromMilliseconds(row.EndMs),
                row.SegmentIndex));
        }

        var windows = new List<WhisperWindow>();
        var windowCount = TranscribeNative.WhisperWindowCount(_session);
        for (var index = 0; index < windowCount; index++)
        {
            var trace = new TranscribeNative.WhisperWindowTrace { StructSize = (ulong)Marshal.SizeOf<TranscribeNative.WhisperWindowTrace>() };
            Check(TranscribeNative.GetWhisperWindow(_session, index, ref trace), "transcribe_get_whisper_chunk_trace");
            windows.Add(new WhisperWindow(
                trace.NoSpeechProbability,
                TranscribeNative.WhisperWindowSegmentCount(_session, index)));
        }

        if (!pickedLanguage)
        {
            return new WhisperRun(status, segments, words, windows);
        }

        var detected = Marshal.PtrToStringUTF8(TranscribeNative.DetectedLanguage(_session));
        return new WhisperRun(
            status,
            segments,
            words,
            windows,
            string.IsNullOrWhiteSpace(detected) ? null : detected,
            TranscribeNative.GetDetectedLanguageLogProbability(_session, out var logProbability) == TranscribeStatus.Ok
                ? logProbability
                : null);
    }

    private static void Check(int status, string call)
    {
        if (status != TranscribeStatus.Ok)
        {
            throw new TranscribeLibraryException($"{call} status {status}");
        }
    }
}
