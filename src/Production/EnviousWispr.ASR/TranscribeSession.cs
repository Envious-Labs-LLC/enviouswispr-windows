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

/// <summary>One model and one session of the native library.</summary>
internal sealed class TranscribeSession : ITranscribeSession
{
    private readonly TranscribeNative.AbortCallback _abort;
    private readonly TranscribeNative.ProgressCallback _progress;
    private nint _model;
    private nint _session;
    private volatile bool _abortRequested;
    private Action<double>? _onProgress;

    private TranscribeSession()
    {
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
        var session = new TranscribeSession();
        try
        {
            TranscribeNative.ModelLoadParamsInit(out var load);
            load.Backend = options.Provider == Core.Runtime.RuntimeProviderKind.Vulkan
                ? TranscribeNative.BackendVulkan
                : TranscribeNative.BackendCpu;
            var status = TranscribeNative.ModelLoadFile(options.ModelPath, in load, out session._model);
            if (status != TranscribeStatus.Ok)
            {
                throw new TranscribeLibraryException($"transcribe_model_load_file status {status}");
            }

            options.OnInitStage?.Invoke("WeightsMapped");
            TranscribeNative.SessionParamsInit(out var parameters);
            parameters.Threads = options.ThreadCount;
            status = TranscribeNative.SessionInit(session._model, in parameters, out session._session);
            if (status != TranscribeStatus.Ok)
            {
                throw new TranscribeLibraryException($"transcribe_session_init status {status}");
            }

            TranscribeNative.SetAbortCallback(session._session, session._abort, nint.Zero);
            TranscribeNative.TrySetCohereProgress(session._session, session._progress);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public TranscribeRun Run(
        float[] samples,
        string? language,
        Action<double>? onProgress,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_session == nint.Zero, this);
        _abortRequested = false;
        _onProgress = onProgress;
        var code = language is null ? nint.Zero : Marshal.StringToCoTaskMemUTF8(language);
        try
        {
            using var registration = cancellationToken.Register(() => _abortRequested = true);
            TranscribeNative.RunParamsInit(out var parameters);
            parameters.Language = code;
            var status = TranscribeNative.Run(_session, samples, samples.Length, in parameters);
            var text = status is TranscribeStatus.Ok or TranscribeStatus.OutputTruncated or TranscribeStatus.OutputRepetition
                ? Marshal.PtrToStringUTF8(TranscribeNative.FullText(_session)) ?? string.Empty
                : string.Empty;
            return new TranscribeRun(status, text);
        }
        finally
        {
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

        if (_model != nint.Zero)
        {
            TranscribeNative.ModelFree(_model);
            _model = nint.Zero;
        }
    }
}
