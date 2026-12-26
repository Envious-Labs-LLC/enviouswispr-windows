using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.ASR;

/// <summary>Whisper through transcribe.cpp, the library Cohere already uses. Ref: #547.</summary>
/// <remarks>
/// One engine owns one loaded model and one session, and takes are serialized on them. The session
/// keeps its working memory between takes. After a cancel or a failure it is thrown away, so nothing
/// of that take reaches the next one; the model stays.
/// </remarks>
public sealed class WhisperTranscribeEngine : IProgressReportingTranscriptionEngine, IDisposable
{
    public const int RequiredSampleRate = 16_000;

    private const string AutomaticLanguage = "auto";

    private readonly IWhisperModel _model;
    private readonly TimeProvider _clock;
    // A take that names no language runs in the language this engine was built with.
    private readonly string _initialLanguage;
    // Never disposed: a caller still waiting on it must wake and learn the engine is gone.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _closing = new();
    private IWhisperSession? _session;
    private volatile bool _disposed;
    private int _closeStarted;

    public WhisperTranscribeEngine(WhisperEngineOptions options)
        : this(options, TranscribeWhisperModel.Load)
    {
    }

    internal WhisperTranscribeEngine(
        WhisperEngineOptions options,
        Func<WhisperEngineOptions, IWhisperModel> loadModel,
        TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ModelPath);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ThreadCount, 1);
        if (options.Provider is not (RuntimeProviderKind.Cpu or RuntimeProviderKind.Vulkan))
        {
            throw Failure(AppErrorCode.RuntimeProviderIncompatible);
        }

        if (!File.Exists(options.ModelPath) || new FileInfo(options.ModelPath).Length == 0)
        {
            throw Failure(AppErrorCode.ModelPackUnavailable);
        }

        Provider = options.Provider;
        ModelPack = options.ModelPack;
        EngineId = $"{WhisperModelIds.For(options.ModelPack)}:{Provider.ToString().ToLowerInvariant()}";
        _initialLanguage = NormalizeLanguage(options.Language);
        var loadFailure = Provider == RuntimeProviderKind.Cpu
            ? AppErrorCode.TranscriptionFailed
            : AppErrorCode.RuntimeProviderUnavailable;
        IWhisperModel? model = null;
        try
        {
            options.OnInitStage?.Invoke("ModelInitStarted");
            model = loadModel(options);
            if (Provider == RuntimeProviderKind.Vulkan &&
                !model.Backend.StartsWith("Vulkan", StringComparison.OrdinalIgnoreCase))
            {
                throw new TranscribeLibraryException($"The model loaded on {model.Backend}, not on the graphics card.");
            }

            // A session the library refuses fails the load here, not the first take.
            _session = model.OpenSession();
            _model = model;
            options.OnInitStage?.Invoke("ExecutionProviderReady");
        }
        catch (Exception exception) when (IsLibraryFailure(exception))
        {
            model?.Dispose();
            throw Failure(loadFailure, exception);
        }
    }

    public string EngineId { get; }

    public RuntimeProviderKind Provider { get; }

    public WhisperModelPack ModelPack { get; }

    public Task<Transcript> TranscribeAsync(
        CapturedAudio audio,
        CancellationToken cancellationToken = default) =>
        TranscribeCoreAsync(audio, _initialLanguage, onProgress: null, cancellationToken);

    /// <summary>Transcribes this take in the language given, without reloading the model.</summary>
    public Task<Transcript> TranscribeAsync(
        CapturedAudio audio,
        string? language,
        CancellationToken cancellationToken = default) =>
        TranscribeCoreAsync(audio, NormalizeLanguage(language), onProgress: null, cancellationToken);

    public Task<Transcript> TranscribeAsync(
        CapturedAudio audio,
        string? language,
        Action<string, double?>? onProgress,
        CancellationToken cancellationToken = default) =>
        TranscribeCoreAsync(
            audio,
            language is null ? _initialLanguage : NormalizeLanguage(language),
            onProgress,
            cancellationToken);

    private async Task<Transcript> TranscribeCoreAsync(
        CapturedAudio audio,
        string requestedLanguage,
        Action<string, double?>? onProgress,
        CancellationToken cancellationToken)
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

        if (audio.Samples.IsEmpty)
        {
            return new Transcript(audio.SessionId, string.Empty, EngineId, []);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
            var samples = audio.Samples.ToArray();
            var automatic = string.Equals(requestedLanguage, AutomaticLanguage, StringComparison.Ordinal);
            // The small model has no Cantonese of its own and the library refuses the code for it, so
            // Chinese, the nearest it has, is what it is asked for.
            var spoken = ModelPack == WhisperModelPack.PreviewSmall &&
                string.Equals(requestedLanguage, "yue", StringComparison.Ordinal)
                    ? "zh"
                    : requestedLanguage;
            // Only the large model can put a time on a word.
            var wordTimes = audio.WantsWordTimes && ModelPack != WhisperModelPack.PreviewSmall;
            var session = _session ??= _model.OpenSession();
            var kept = false;
            try
            {
                onProgress?.Invoke("EncoderStarted", null);
                var started = _clock.GetTimestamp();
                var run = await Task.Run(
                        () => session.Run(
                            samples,
                            automatic ? null : spoken,
                            wordTimes,
                            onProgress is null ? null : fraction => onProgress("DecodeProgress", fraction),
                            stop.Token),
                        CancellationToken.None)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (run.Status == TranscribeStatus.Aborted)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                if (run.Status is not (TranscribeStatus.Ok or TranscribeStatus.OutputTruncated or TranscribeStatus.OutputRepetition))
                {
                    throw Failure(
                        AppErrorCode.TranscriptionFailed,
                        new InvalidOperationException($"transcribe_run status {run.Status}"));
                }

                var transcript = Assemble(audio, requestedLanguage, wordTimes, run);

                // Never for word times, which the second read cannot give, and never for the live preview,
                // which is what the small model is for.
                if (audio.WantsWordTimes ||
                    ModelPack == WhisperModelPack.PreviewSmall ||
                    stop.IsCancellationRequested ||
                    _clock.GetElapsedTime(started) > WhisperSecondRead.Limit ||
                    !WhisperSecondRead.PassedSpeechBy(samples, run.Segments))
                {
                    kept = true;
                    return transcript;
                }

                var second = await ReadAgainAsync(session, samples, automatic ? run.DetectedLanguage : spoken, stop.Token)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                // A second read that did not finish leaves the session as unfit as a first one would.
                kept = second.Status is TranscribeStatus.Ok or TranscribeStatus.OutputTruncated or TranscribeStatus.OutputRepetition;
                if (second.Status != TranscribeStatus.Ok)
                {
                    return transcript;
                }

                // The language stays the first read's: the second one was told it.
                var again = Assemble(
                    audio,
                    requestedLanguage,
                    wordTimes,
                    second with
                    {
                        DetectedLanguage = run.DetectedLanguage,
                        LanguageLogProbability = run.LanguageLogProbability,
                    });
                return WhisperSecondRead.IsFuller(again.Text, transcript.Text) ? again : transcript;
            }
            finally
            {
                if (!kept)
                {
                    _session = null;
                    session.Dispose();
                }
            }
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

    // The same take with no time marks. However it ends, the first read's words are still there, so a
    // failure here is a status and never a lost take.
    private async Task<WhisperRun> ReadAgainAsync(
        IWhisperSession session,
        float[] samples,
        string? language,
        CancellationToken stop)
    {
        var started = _clock.GetTimestamp();
        using var tooLong = new CancellationTokenSource(WhisperSecondRead.Limit, _clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(stop, tooLong.Token);
        try
        {
            var run = await Task.Run(
                    () => session.RunWithoutTimeMarks(samples, language, either.Token),
                    CancellationToken.None)
                .ConfigureAwait(false);
            // The library looks for a stop between decode steps, and a busy PC can fire the limit late, so a
            // run past its limit can still report success. Its words are not taken.
            return either.IsCancellationRequested || _clock.GetElapsedTime(started) >= WhisperSecondRead.Limit
                ? run with { Status = TranscribeStatus.Aborted }
                : run;
        }
        catch (Exception exception) when (IsLibraryFailure(exception))
        {
            return new WhisperRun(TranscribeStatus.Aborted, [], [], []);
        }
    }

    /// <summary>The text, times and language of one finished run.</summary>
    private Transcript Assemble(CapturedAudio audio, string requestedLanguage, bool wordTimes, WhisperRun run)
    {
        var scores = NoSpeechPerSegment(run.Segments.Count, run.Windows);
        var kept = new bool[run.Segments.Count];
        var pieces = new WhisperSegmentCleanup.WhisperSegmentPiece[run.Segments.Count];
        for (var index = 0; index < pieces.Length; index++)
        {
            pieces[index] = new(run.Segments[index].Text, scores[index]);
            kept[index] = WhisperSegmentCleanup.CleanSegment(pieces[index].Text, scores[index]).Length > 0;
        }

        var text = WhisperSegmentCleanup.CleanAndJoinSegments(pieces);
        var timings = audio.WantsWordTimes ? Timings(run, kept, wordTimes, audio.Duration()) : [];

        var automatic = string.Equals(requestedLanguage, AutomaticLanguage, StringComparison.Ordinal);
        // A silent take still has to be decoded in some language; it is not one the app heard.
        var heard = automatic && !AudioQuietCut.IsBelowVoicedFloor(audio.Samples.Span)
            ? run.DetectedLanguage
            : null;
        var spoken = Array.IndexOf(kept, true) >= 0;
        var detected = (spoken ? automatic ? run.DetectedLanguage : requestedLanguage : null) ?? heard;
        double? confidence = heard is not null && run.LanguageLogProbability is { } logProbability &&
            float.IsFinite(logProbability)
            ? Math.Clamp(Math.Exp(logProbability), 0.0, 1.0)
            : null;

        return new Transcript(
            audio.SessionId,
            text,
            EngineId,
            timings,
            DetectedLanguage: detected,
            RecognitionLanguage: requestedLanguage,
            DetectedLanguageConfidence: confidence,
            CutShort: run.Status != TranscribeStatus.Ok);
    }

    /// <summary>Each segment's "no speech" score: the score of the window that added it.</summary>
    /// <remarks>
    /// BY COUNT, NOT BY TIME: two windows can overlap. If the counts do not add up to the number of
    /// segments, no segment gets a score, so none is dropped as "no speech" on another window's word.
    /// </remarks>
    internal static float[] NoSpeechPerSegment(int segmentCount, IReadOnlyList<WhisperWindow> windows)
    {
        var scores = new float[segmentCount];
        if (windows.Sum(window => window.Segments) != segmentCount)
        {
            return scores;
        }

        var next = 0;
        foreach (var window in windows)
        {
            scores.AsSpan(next, window.Segments).Fill(window.NoSpeechProbability);
            next += window.Segments;
        }

        return scores;
    }

    // One entry for each word with its measured times. A segment whose words the library could not
    // place keeps one entry for the whole segment, with the model's own estimate of its end.
    private static List<TranscriptTokenTiming> Timings(WhisperRun run, bool[] kept, bool wordTimes, TimeSpan duration)
    {
        var words = wordTimes ? run.Words.ToLookup(word => word.Segment) : null;
        var timings = new List<TranscriptTokenTiming>();
        for (var index = 0; index < run.Segments.Count; index++)
        {
            if (!kept[index])
            {
                continue;
            }

            var added = false;
            foreach (var word in words?[index] ?? [])
            {
                if (word.Text.Length == 0 || word.Start < TimeSpan.Zero || word.End < word.Start || word.Start > duration)
                {
                    continue;
                }

                timings.Add(new TranscriptTokenTiming(
                    word.Text,
                    word.Start,
                    word.End > duration ? duration : word.End,
                    EndMeasured: true));
                added = true;
            }

            var segment = run.Segments[index];
            if (!added && segment.Start >= TimeSpan.Zero && segment.End > segment.Start && segment.Start < duration)
            {
                timings.Add(new TranscriptTokenTiming(
                    WhisperSegmentCleanup.CleanSegment(segment.Text, noSpeechProbability: 0),
                    segment.Start,
                    segment.End > duration ? duration : segment.End));
            }
        }

        return timings;
    }

    private static string NormalizeLanguage(string? language) =>
        string.IsNullOrWhiteSpace(language) ||
        string.Equals(language.Trim(), AutomaticLanguage, StringComparison.OrdinalIgnoreCase)
            ? AutomaticLanguage
            : language.Trim().ToLowerInvariant();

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
            _session?.Dispose();
            _session = null;
            _model.Dispose();
        }
        finally
        {
            _gate.Release();
        }

        _closing.Dispose();
        GC.SuppressFinalize(this);
    }
}
