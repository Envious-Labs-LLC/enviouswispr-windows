using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.ASR;

/// <summary>Cohere Transcribe 2, Large or Small, through transcribe.cpp. Ref: #519.</summary>
/// <remarks>
/// One engine owns one loaded model. The library allows one run at a time on it, so takes are
/// serialized here. It reports no detected language and, as used here, no word times.
/// </remarks>
public sealed class CohereTranscriptionEngine : IProgressReportingTranscriptionEngine, IDisposable
{
    public const int RequiredSampleRate = 16_000;

    // The macOS app pads a shorter take to one second before decoding.
    internal const int MinimumSamples = RequiredSampleRate;

    private readonly ITranscribeSession _session;
    private readonly string _modelId;
    // Never disposed: a caller still waiting on it must wake and learn the engine is gone.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _closing = new();
    private volatile bool _disposed;
    private int _closeStarted;

    public CohereTranscriptionEngine(CohereEngineOptions options)
        : this(options, TranscribeSession.Open)
    {
    }

    internal CohereTranscriptionEngine(
        CohereEngineOptions options,
        Func<CohereEngineOptions, ITranscribeSession> openSession)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ThreadCount, 1);
        if (options.Provider is not (RuntimeProviderKind.Cpu or RuntimeProviderKind.Vulkan))
        {
            throw Failure(AppErrorCode.RuntimeProviderIncompatible);
        }

        if (!File.Exists(options.ModelPath) || new FileInfo(options.ModelPath).Length == 0)
        {
            throw Failure(AppErrorCode.ModelPackUnavailable);
        }

        _modelId = options.ModelId;
        EngineId = $"{options.ModelId}:{options.Provider.ToString().ToLowerInvariant()}";
        try
        {
            options.OnInitStage?.Invoke("ModelInitStarted");
            _session = openSession(options);
            options.OnInitStage?.Invoke("ExecutionProviderReady");
        }
        catch (Exception exception) when (IsLibraryFailure(exception))
        {
            throw Failure(
                options.Provider == RuntimeProviderKind.Cpu
                    ? AppErrorCode.TranscriptionFailed
                    : AppErrorCode.RuntimeProviderUnavailable,
                exception);
        }
    }

    public string EngineId { get; }

    public Task<Transcript> TranscribeAsync(
        CapturedAudio audio,
        CancellationToken cancellationToken = default) =>
        TranscribeAsync(audio, language: null, onProgress: null, cancellationToken);

    public Task<Transcript> TranscribeAsync(
        CapturedAudio audio,
        string? language,
        CancellationToken cancellationToken = default) =>
        TranscribeAsync(audio, language, onProgress: null, cancellationToken);

    public async Task<Transcript> TranscribeAsync(
        CapturedAudio audio,
        string? language,
        Action<string, double?>? onProgress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (audio.Outcome == AudioCaptureOutcome.Cancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (audio.SampleRate != RequiredSampleRate || audio.Channels != 1)
        {
            throw Failure(AppErrorCode.AudioFormatUnsupported);
        }

        var hint = CohereLanguages.HintFor(language);
        var samples = PrepareSamples(audio.Samples.Span, _modelId);
        if (samples.Length == 0)
        {
            return new Transcript(audio.SessionId, string.Empty, EngineId, [], RecognitionLanguage: hint);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
            var run = await Task.Run(
                    () => _session.Run(
                        samples,
                        hint,
                        onProgress is null ? null : fraction => onProgress("DecodeProgress", fraction),
                        stop.Token),
                    CancellationToken.None)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return run.Status switch
            {
                // A stuck repeat and a full output both leave readable text: it is delivered as the
                // result, without an alarm, as on macOS.
                TranscribeStatus.Ok or TranscribeStatus.OutputTruncated or TranscribeStatus.OutputRepetition =>
                    new Transcript(
                        audio.SessionId,
                        run.Text.Trim(),
                        EngineId,
                        [],
                        RecognitionLanguage: hint,
                        CutShort: run.Status != TranscribeStatus.Ok),
                TranscribeStatus.Aborted => throw new OperationCanceledException(cancellationToken),
                _ => throw Failure(
                    AppErrorCode.TranscriptionFailed,
                    new InvalidOperationException($"transcribe_run status {run.Status}")),
            };
        }
        catch (Exception exception) when (IsLibraryFailure(exception))
        {
            throw Failure(AppErrorCode.TranscriptionFailed, exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The samples one decode receives. Exact digital silence returns nothing, because the model
    /// writes words over it. Small also loses the exact zeros at either end, which cost it mistakes
    /// on macOS; Large takes the capture as it is. A short take is padded to one second.
    /// </summary>
    internal static float[] PrepareSamples(ReadOnlySpan<float> samples, string modelId)
    {
        var first = samples.IndexOfAnyExcept(0f);
        if (first < 0)
        {
            return [];
        }

        if (modelId == CohereModelIds.Small)
        {
            var last = samples.LastIndexOfAnyExcept(0f);
            samples = samples[first..(last + 1)];
        }

        var prepared = new float[Math.Max(samples.Length, MinimumSamples)];
        samples.CopyTo(prepared);
        return prepared;
    }

    private static bool IsLibraryFailure(Exception exception) =>
        exception is TranscribeLibraryException or DllNotFoundException or BadImageFormatException or
            EntryPointNotFoundException or IOException or UnauthorizedAccessException;

    private static TranscriptionEngineException Failure(
        AppErrorCode code,
        Exception? innerException = null) => new(
        new AppError(code, AppErrorStage.FinalAsr, CanRetry: true),
        innerException);

    /// <summary>Stops a running decode and waits for it to return before the model is freed.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closeStarted, 1) != 0)
        {
            return;
        }

        _disposed = true;
        _closing.Cancel();
        _gate.Wait();
        try
        {
            _session.Dispose();
        }
        finally
        {
            _gate.Release();
        }

        _closing.Dispose();
        GC.SuppressFinalize(this);
    }
}
