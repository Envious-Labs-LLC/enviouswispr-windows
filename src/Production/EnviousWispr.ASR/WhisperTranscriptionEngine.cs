using System.Text;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Runtime;
using Whisper.net;
using Whisper.net.LibraryLoader;
using Whisper.net.Logger;

namespace EnviousWispr.ASR;

public sealed class WhisperTranscriptionEngine : IProgressReportingTranscriptionEngine, IAsyncDisposable, IDisposable
{
    public const string ModelId = WhisperModelIds.Final;
    public const string PreviewModelId = WhisperModelIds.Preview;
    public const string NativeRuntimeVersion = "whisper.net-1.9.1-whisper.cpp-23ee035";
    public const int RequiredSampleRate = 16_000;
    private readonly WhisperFactory _factory;

    // ONE PROCESSOR PER LANGUAGE, NEVER CHANGED AFTER IT IS BUILT. A cancelled take can leave
    // whisper.cpp still reading its processor's language, so switching one processor between takes
    // could free that text underneath it, or leave the next take in the last one's language.
    private readonly Dictionary<string, WhisperProcessor> _processors = new(StringComparer.Ordinal);
    private readonly int _threadCount;
    private readonly SemaphoreSlim _transcriptionGate = new(1, 1);
    private const string AutomaticLanguage = "auto";

    // A take that names no language runs in the language this engine was built with.
    private readonly string _initialLanguage;
    private Action<string, double?>? _activeProgressCallback;

    // Set for a Vulkan engine only.
    private readonly VulkanBackendProof? _cardProof;
    private readonly IDisposable? _cardLog;
    private bool _disposed;

    public WhisperTranscriptionEngine(WhisperEngineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Validate(options);
        Provider = options.Provider;
        ModelPack = options.ModelPack;
        EngineId = $"{WhisperModelIds.For(options.ModelPack)}:{Provider.ToString().ToLowerInvariant()}";

        WhisperFactory? factory = null;
        try
        {
            options.OnInitStage?.Invoke("ModelInitStarted");
            RuntimeOptions.LoadedLibrary = null;
            RuntimeOptions.RuntimeLibraryOrder = options.Provider switch
            {
                RuntimeProviderKind.Cuda => [RuntimeLibrary.Cuda],
                RuntimeProviderKind.Vulkan => [RuntimeLibrary.Vulkan],
                _ => [RuntimeLibrary.Cpu],
            };
            // LISTENING BEFORE THE MODEL LOADS: the proof that the card ran is in what whisper.cpp logs.
            if (options.Provider == RuntimeProviderKind.Vulkan)
            {
                _cardProof = new VulkanBackendProof();
                _cardLog = LogProvider.AddLogger((_, message) => _cardProof.Observe(message));
            }
            factory = WhisperFactory.FromPath(
                Path.GetFullPath(options.ModelPath),
                new WhisperFactoryOptions
                {
                    UseGpu = options.Provider != RuntimeProviderKind.Cpu,
                    // Off on Vulkan: flash attention is behind reported device-lost crashes on some cards
                    // (whisper.cpp #3537).
                    UseFlashAttention = options.UseFlashAttention && options.Provider != RuntimeProviderKind.Vulkan,
                    GpuDevice = options.CudaDeviceId,
                });
            options.OnInitStage?.Invoke("WeightsMapped");
            _factory = factory;
            _threadCount = options.ThreadCount;
            _initialLanguage = NormalizeLanguage(options.Language);
            ProcessorFor(_initialLanguage);
            options.OnInitStage?.Invoke("ExecutionProviderReady");
        }
        catch (Exception exception) when (IsRuntimeFailure(exception))
        {
            factory?.Dispose();
            _cardLog?.Dispose();
            throw Failure(
                options.Provider == RuntimeProviderKind.Cpu
                    ? AppErrorCode.TranscriptionFailed
                    : AppErrorCode.RuntimeProviderUnavailable,
                exception);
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

    private static string NormalizeLanguage(string? language) =>
        string.IsNullOrWhiteSpace(language) ||
        string.Equals(language.Trim(), AutomaticLanguage, StringComparison.OrdinalIgnoreCase)
            ? AutomaticLanguage
            : language.Trim().ToLowerInvariant();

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

        await _transcriptionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _activeProgressCallback = onProgress;
            _cardProof?.BeginTake();

            // THE LANGUAGE IS CHECKED ONCE, THEN THE TAKE IS DECODED IN IT (#521). Each check is a full
            // encoder run, about 5 seconds on a processor. Left on automatic, whisper.cpp checks the
            // start of the whole take; this asks it the same question of the same audio first and hands
            // it the answer, so the words are the same and the check is not repeated.
            var automatic = string.Equals(requestedLanguage, AutomaticLanguage, StringComparison.Ordinal);
            var check = automatic
                ? CheckLanguage(audio.Samples.Span, cancellationToken)
                : default;
            var processor = ProcessorFor(check.Language ?? requestedLanguage);

            var text = new StringBuilder();
            var timings = new List<TranscriptTokenTiming>();
            var pendingTrailingWhitespace = false;
            string? detectedLanguage = null;
            using var processorPhase = UatRuntimePhaseJournal.BeginNativeCall(UatNativeOperation.WhisperProcessor);
            await foreach (var segment in processor.ProcessAsync(audio.Samples, cancellationToken)
                .ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rawSegment = segment.Text ?? string.Empty;
                var hadLeadingWhitespace = rawSegment.Length > 0 && char.IsWhiteSpace(rawSegment[0]);
                var cleaned = CleanSegment(rawSegment, segment.NoSpeechProbability);
                if (cleaned.Length == 0)
                {
                    if (rawSegment.Length > 0 && char.IsWhiteSpace(rawSegment[^1]))
                    {
                        pendingTrailingWhitespace = true;
                    }

                    continue;
                }

                AppendCleanedSegment(text, cleaned, hadLeadingWhitespace || pendingTrailingWhitespace);
                pendingTrailingWhitespace = rawSegment.Length > 0 && char.IsWhiteSpace(rawSegment[^1]);
                detectedLanguage ??= string.IsNullOrWhiteSpace(segment.Language)
                    ? null
                    : segment.Language;
                AddTimings(timings, segment, cleaned, audio.Duration());
            }

            processorPhase.Returned();

            // whisper.cpp carries on with the processor when the card does not start, and says so only in
            // its log. Words made that way are not a card's words: fail, and let a processor worker take over.
            if (_cardProof is { Ran: false })
            {
                throw Failure(AppErrorCode.RuntimeProviderUnavailable);
            }

            // A silent take still has to be decoded in some language; it is not one the app heard.
            var heard = check.Language is not null && !AudioQuietCut.IsBelowVoicedFloor(audio.Samples.Span)
                ? check.Language
                : null;
            var finalDetectedLanguage = detectedLanguage ?? heard;
            double? finalConfidence = heard is not null &&
                string.Equals(
                    NormalizeBaseLanguage(finalDetectedLanguage),
                    NormalizeBaseLanguage(heard),
                    StringComparison.Ordinal)
                ? check.Confidence
                : null;

            return new Transcript(
                audio.SessionId,
                WhisperNonSpeechFilter.Clean(text.ToString()),
                EngineId,
                timings,
                DetectedLanguage: finalDetectedLanguage,
                RecognitionLanguage: requestedLanguage,
                DetectedLanguageConfidence: finalConfidence);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (IsRuntimeFailure(exception))
        {
            throw Failure(AppErrorCode.TranscriptionFailed, exception);
        }
        finally
        {
            _activeProgressCallback = null;
            _transcriptionGate.Release();
        }
    }

    private WhisperProcessor ProcessorFor(string language)
    {
        if (_processors.TryGetValue(language, out var processor))
        {
            return processor;
        }

        var builder = _factory.CreateBuilder()
            .WithThreads(_threadCount)
            .WithNoContext()
            .WithTokenTimestamps()
            .WithoutStringPool()
            .WithProbabilities()
            .WithEncoderBeginHandler(_ =>
            {
                _activeProgressCallback?.Invoke("EncoderStarted", null);
                return true;
            })
            .WithProgressHandler(progress =>
                _activeProgressCallback?.Invoke("DecodeProgress", Math.Clamp(progress / 100.0, 0.0, 1.0)));
        processor = (language == AutomaticLanguage
            ? builder.WithLanguageDetection()
            : builder.WithLanguage(language)).Build();
        _processors.Add(language, processor);
        return processor;
    }

    /// <summary>The language of this take and how sure whisper.cpp is, or nothing when it cannot say.</summary>
    private (string? Language, double? Confidence) CheckLanguage(
        ReadOnlySpan<float> samples,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _activeProgressCallback?.Invoke("LidWindow", null);
        (string? Language, float Probability) result;
        try
        {
            result = ProcessorFor(AutomaticLanguage).DetectLanguageWithProbability(samples);
        }
        catch (Exception exception) when (IsRuntimeFailure(exception))
        {
            // The decode then detects the language itself.
            return default;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return string.IsNullOrWhiteSpace(result.Language) || !float.IsFinite(result.Probability)
            ? default
            : (result.Language, Math.Clamp((double)result.Probability, 0.0, 1.0));
    }

    private static string NormalizeBaseLanguage(string? language)
    {
        var trimmed = language?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return string.Empty;
        }

        var separator = trimmed.AsSpan().IndexOfAny('-', '_');
        var head = separator < 0 ? trimmed : trimmed[..separator];
        return head.ToLowerInvariant();
    }

    internal const float HighNoSpeechProbabilityThreshold = 0.85f;

    internal readonly record struct WhisperSegmentPiece(string Text, float NoSpeechProbability);

    internal static string CleanAndJoinSegments(IEnumerable<WhisperSegmentPiece> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var text = new StringBuilder();
        var pendingTrailingWhitespace = false;
        foreach (var segment in segments)
        {
            var rawSegment = segment.Text ?? string.Empty;
            var hadLeadingWhitespace = rawSegment.Length > 0 && char.IsWhiteSpace(rawSegment[0]);
            var cleaned = CleanSegment(rawSegment, segment.NoSpeechProbability);
            if (cleaned.Length == 0)
            {
                if (rawSegment.Length > 0 && char.IsWhiteSpace(rawSegment[^1]))
                {
                    pendingTrailingWhitespace = true;
                }

                continue;
            }

            AppendCleanedSegment(text, cleaned, hadLeadingWhitespace || pendingTrailingWhitespace);
            pendingTrailingWhitespace = rawSegment.Length > 0 && char.IsWhiteSpace(rawSegment[^1]);
        }

        return WhisperNonSpeechFilter.Clean(text.ToString());
    }

    internal static string CleanSegment(string? segmentText, float noSpeechProbability)
    {
        var cleaned = WhisperNonSpeechFilter.Clean(segmentText);
        if (cleaned.Length == 0)
        {
            return string.Empty;
        }

        if (noSpeechProbability >= HighNoSpeechProbabilityThreshold &&
            !WhisperNonSpeechFilter.ContainsLetterOrDigit(cleaned))
        {
            return string.Empty;
        }

        return cleaned;
    }

    internal static void AppendCleanedSegment(
        StringBuilder text,
        string cleanedSegment,
        bool preserveRawBoundarySpace = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrEmpty(cleanedSegment))
        {
            return;
        }

        if (text.Length > 0 &&
            !char.IsWhiteSpace(text[^1]) &&
            !char.IsWhiteSpace(cleanedSegment[0]) &&
            !IsAttachedTrailingPunctuation(cleanedSegment[0]))
        {
            var previousUsesUnsegmented = IsUnsegmentedOrCjkCharacter(text[^1]);
            var nextUsesUnsegmented = IsUnsegmentedOrCjkCharacter(cleanedSegment[0]);
            if (preserveRawBoundarySpace || (!previousUsesUnsegmented && !nextUsesUnsegmented))
            {
                text.Append(' ');
            }
        }

        text.Append(cleanedSegment);
    }

    private static bool IsAttachedTrailingPunctuation(char ch) =>
        ch is '.' or ',' or '!' or '?' or ';' or ':' or ')' or ']' or '}' or '\u2019' or '\u201D' or
            '\u3001' or '\u3002' or '\uFF01' or '\uFF1F' or '\uFF0C' or '\uFF1B' or '\uFF1A' or
            '\uFF09' or '\u300D' or '\u300F' or '\u3011' or '\u300B';

    private static bool IsUnsegmentedOrCjkCharacter(char ch) =>
        ch is (>= '\u3000' and <= '\u30FF') or
            (>= '\u3400' and <= '\u9FFF') or
            (>= '\uAC00' and <= '\uD7AF') or
            (>= '\u0E00' and <= '\u0E7F') or
            (>= '\u0E80' and <= '\u0EFF') or
            (>= '\u1000' and <= '\u109F') or
            (>= '\u1780' and <= '\u17FF') or
            (>= '\uFF00' and <= '\uFFEF');

    private static void AddTimings(
        List<TranscriptTokenTiming> timings,
        SegmentData segment,
        string cleanedSegmentText,
        TimeSpan audioDuration)
    {
        var added = 0;
        foreach (var token in segment.Tokens)
        {
            if (string.IsNullOrEmpty(token.Text) || token.Start < 0 || token.End < token.Start)
            {
                continue;
            }

            var start = TimeSpan.FromMilliseconds(token.Start * 10);
            var end = TimeSpan.FromMilliseconds(token.End * 10);
            if (start > audioDuration)
            {
                continue;
            }

            timings.Add(new TranscriptTokenTiming(
                token.Text,
                start,
                end > audioDuration ? audioDuration : end));
            added++;
        }

        if (added == 0 &&
            !string.IsNullOrEmpty(cleanedSegmentText) &&
            segment.Start >= TimeSpan.Zero &&
            segment.End > segment.Start &&
            segment.Start < audioDuration)
        {
            var clampedEnd = segment.End > audioDuration ? audioDuration : segment.End;
            if (clampedEnd > segment.Start)
            {
                timings.Add(new TranscriptTokenTiming(cleanedSegmentText, segment.Start, clampedEnd));
            }
        }
    }

    private static void Validate(WhisperEngineOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ModelPath);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ThreadCount, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(options.CudaDeviceId);
        if (options.Provider is not
            (RuntimeProviderKind.Cpu or RuntimeProviderKind.Cuda or RuntimeProviderKind.Vulkan))
        {
            throw Failure(AppErrorCode.RuntimeProviderIncompatible);
        }

        if (!File.Exists(options.ModelPath) || new FileInfo(options.ModelPath).Length == 0)
        {
            throw Failure(AppErrorCode.ModelPackUnavailable);
        }
    }

    private static bool IsRuntimeFailure(Exception exception) =>
        exception is WhisperModelLoadException or WhisperProcessingException or
            DllNotFoundException or BadImageFormatException or TypeInitializationException or
            IOException or UnauthorizedAccessException;

    private static TranscriptionEngineException Failure(
        AppErrorCode code,
        Exception? innerException = null) => new(
        new AppError(code, AppErrorStage.FinalAsr, CanRetry: true),
        innerException);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var processor in _processors.Values)
        {
            processor.Dispose();
        }

        _factory.Dispose();
        _cardLog?.Dispose();
        _transcriptionGate.Dispose();
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var processor in _processors.Values)
        {
            await processor.DisposeAsync().ConfigureAwait(false);
        }

        _factory.Dispose();
        _cardLog?.Dispose();
        _transcriptionGate.Dispose();
        GC.SuppressFinalize(this);
    }
}

internal static class CapturedAudioDurationExtensions
{
    public static TimeSpan Duration(this CapturedAudio audio) =>
        TimeSpan.FromSeconds(audio.Samples.Length / (double)audio.SampleRate);
}
