using System.Runtime.InteropServices;

namespace EnviousWispr.ASR;

/// <summary>The status codes of transcribe.h that this app tells apart.</summary>
internal static class TranscribeStatus
{
    public const int Ok = 0;
    public const int Aborted = 13;
    public const int OutputTruncated = 18;
    public const int OutputRepetition = 19;
}

internal readonly record struct TranscribeRun(int Status, string Text);

internal interface ITranscribeSession : IDisposable
{
    /// <summary>One decode of 16 kHz mono audio. A null language leaves the choice to the model.</summary>
    TranscribeRun Run(float[] samples, string? language, Action<double>? onProgress, CancellationToken cancellationToken);
}

/// <summary>The library is missing, is another build than the one this app was written for, or refused a load.</summary>
public sealed class TranscribeLibraryException : Exception
{
    public TranscribeLibraryException(string message)
        : base(message)
    {
    }

    public TranscribeLibraryException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public TranscribeLibraryException()
    {
    }
}

/// <summary>One loaded model of the native library, with one session for each decode.</summary>
internal sealed class TranscribeSession : ITranscribeSession
{
    // A model that loops writes until its cap, so the cap follows the take's length. A cap that is
    // too low cuts words a person said, so it errs high; the library lowers a larger value to the
    // model's own maximum, and applies it to each piece of a long take.
    // Measured at this cap with both sizes: fast synthetic Greek (10 s, 284 characters), Arabic
    // (14 s, 217) and Vietnamese (10 s, 232) were not cut off. This library build reports no token
    // count, so the rate itself is not a measured number.
    private const int CapFloor = 128;
    private const int CapTokensPerSecond = 24;

    private readonly TranscribeNative.AbortCallback _abort;
    private readonly TranscribeNative.ProgressCallback _progress;
    private readonly int _threads;
    private nint _model;
    private volatile bool _abortRequested;
    private Action<double>? _onProgress;

    private TranscribeSession(int threads)
    {
        _threads = threads;
        _abort = _ => _abortRequested;
        _progress = (done, total, _) =>
        {
            if (total > 0)
            {
                _onProgress?.Invoke(Math.Clamp(done / (double)total, 0.0, 1.0));
            }
        };
    }

    public static ITranscribeSession Open(CohereEngineOptions options)
    {
        TranscribeNative.Initialize(options.LibraryDirectory);
        var session = new TranscribeSession(options.ThreadCount);
        try
        {
            TranscribeNative.ModelLoadParamsInit(out var load);
            load.Backend = options.Provider == Core.Runtime.RuntimeProviderKind.Vulkan
                ? TranscribeNative.BackendVulkan
                : TranscribeNative.BackendCpu;
            var status = TranscribeNative.ModelLoadFile(TranscribeNative.Utf8(options.ModelPath), in load, out session._model);
            if (status != TranscribeStatus.Ok)
            {
                throw new TranscribeLibraryException($"transcribe_model_load_file status {status}");
            }

            options.OnInitStage?.Invoke("WeightsMapped");

            // A session the library refuses fails the load here, not the first take.
            TranscribeNative.SessionFree(session.NewSession(CapFloor));
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    internal static int OutputCap(int sampleCount) =>
        CapFloor + (int)Math.Ceiling(sampleCount * (double)CapTokensPerSecond / CohereTranscriptionEngine.RequiredSampleRate);

    private nint NewSession(int outputCap)
    {
        TranscribeNative.SessionParamsInit(out var parameters);
        parameters.Threads = _threads;
        parameters.ContextLength = outputCap;
        var status = TranscribeNative.SessionInit(_model, in parameters, out var session);
        if (status != TranscribeStatus.Ok)
        {
            throw new TranscribeLibraryException($"transcribe_session_init status {status}");
        }

        TranscribeNative.SetAbortCallback(session, _abort, nint.Zero);
        TranscribeNative.TrySetCohereProgress(session, _progress);
        return session;
    }

    public TranscribeRun Run(
        float[] samples,
        string? language,
        Action<double>? onProgress,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_model == nint.Zero, this);
        _abortRequested = false;
        _onProgress = onProgress;
        var session = NewSession(OutputCap(samples.Length));
        var code = language is null ? nint.Zero : Marshal.StringToCoTaskMemUTF8(language);
        try
        {
            using var registration = cancellationToken.Register(() => _abortRequested = true);
            TranscribeNative.RunParamsInit(out var parameters);
            parameters.Language = code;

            // Only the text is read; the library's default also aligns a time to every word.
            parameters.Timestamps = 0;
            var status = TranscribeNative.Run(session, samples, samples.Length, in parameters);
            var text = status is TranscribeStatus.Ok or TranscribeStatus.OutputTruncated or TranscribeStatus.OutputRepetition
                ? Marshal.PtrToStringUTF8(TranscribeNative.FullText(session)) ?? string.Empty
                : string.Empty;
            return new TranscribeRun(status, text);
        }
        finally
        {
            _onProgress = null;
            Marshal.FreeCoTaskMem(code);
            TranscribeNative.SessionFree(session);
        }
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
