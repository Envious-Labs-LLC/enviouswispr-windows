using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Errors;

namespace EnviousWispr.Core.Dictation;

public readonly record struct DictationSessionId(Guid Value)
{
    public static DictationSessionId Create() => new(Guid.NewGuid());
}

public enum AudioCaptureOutcome
{
    Completed,
    Interrupted,
    Cancelled,
}

/// <param name="WantsWordTimes">A time for every word is wanted, not only the text. Only file transcription asks: it costs the engine an extra pass. Ref: #547.</param>
/// <param name="Language">The language to read this audio in, in place of the setting. Only a second reading of a piece sets it (<see cref="DictationLanguage"/>). Ref: #598.</param>
/// <param name="ClearVoiceOnly">This audio is quiet against the dictation it ends: an engine with a speech check reads it only when a clear voice is in it. Only the last piece of a dictation that already has words sets it. Ref: #609.</param>
public sealed record CapturedAudio(
    DictationSessionId SessionId,
    ReadOnlyMemory<float> Samples,
    int SampleRate,
    int Channels,
    AudioCaptureOutcome Outcome = AudioCaptureOutcome.Completed,
    AppError? Error = null,
    int DrainedPreRollSampleCount = 0,
    bool WantsWordTimes = false,
    string? Language = null,
    bool ClearVoiceOnly = false);

/// <param name="EndMeasured">The end was measured in the audio. False where an engine takes it from the next word's start, so subtitle export may shorten it. Ref: #547.</param>
public sealed record TranscriptTokenTiming(
    string Text,
    TimeSpan Start,
    TimeSpan End,
    bool EndMeasured = false);

/// <param name="CutShort">The engine stopped early (a stuck repeat or a full output) and the text is what it had.</param>
/// <param name="RecognitionLanguage">The language the engine was told to recognise this take in: a Whisper code, "auto" for detection, or null for an engine that takes no language (Parakeet). Not what it heard: that is <paramref name="DetectedLanguage"/>.</param>
public sealed record Transcript(
    DictationSessionId SessionId,
    string Text,
    string EngineId,
    IReadOnlyList<TranscriptTokenTiming>? TokenTimings = null,
    bool UsedFallback = false,
    AppError? DegradedError = null,
    string? DetectedLanguage = null,
    string? RecognitionLanguage = null,
    double? DetectedLanguageConfidence = null,
    bool CutShort = false,
    // The speech check heard nobody, so no engine ran: empty because nobody spoke, not missed words (#552).
    bool NobodySpoke = false);

public sealed record ProcessedText(DictationSessionId SessionId, string Text);

public interface ITranscriptionEngine
{
    string EngineId { get; }

    Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional capability for transcription engines whose callers manage background-priority runtime
/// resource admission externally so background passes never self-preempt via <c>FinalAsr</c>.
/// </summary>
public interface IBackgroundTranscriptionEngine : ITranscriptionEngine
{
    Task<Transcript> TranscribePreAdmittedBackgroundAsync(
        CapturedAudio audio,
        CancellationToken cancellationToken = default);
}

public enum PolishAttemptStatus
{
    Polished,
    Unchanged,
    Unavailable,
    InputTooLarge,
    TimedOut,
    Failed,
}

public sealed record PolishRequest(
    ProcessedText Input,
    string? DetectedLanguage = null,

    /// <summary>The person's own spellings that appear in this transcript, or nothing.</summary>
    /// <remarks>
    /// SENT SO THE MODEL DOES NOT "CORRECT" THEM. An unfamiliar product name looks like a typo to a
    /// cleanup step, so somebody who has taught this app how they spell something gets it right in
    /// the transcript and wrong in the polish. Only words already in the text are carried - a word
    /// that is not there cannot be miscorrected there, so sending it buys nothing and costs privacy.
    /// </remarks>
    IReadOnlyList<string>? Vocabulary = null,
    string? TargetAppName = null,
    string? RecognitionLanguage = null,
    bool AllowFastPolish = true,
    DictationTranslationTarget? TranslationTarget = null,

    /// <summary>False when the words are not known to be in that language: a local model is then not told one.</summary>
    /// <remarks>
    /// A LOCKED LANGUAGE IS NOT THE LANGUAGE THAT WAS SPOKEN (#723). "The transcript is in German" over English words
    /// asks the model to translate. Ref: macOS EGOneLanguageNaming.
    /// </remarks>
    bool NameLanguage = true,

    /// <summary>Above 1 when the text holds that many tagged sections, to be returned tagged the same way.</summary>
    int SectionCount = 0,

    /// <summary>S1-mini's tone, structure and context; null is its default set. Other models ignore it.</summary>
    S1ControlSettings? S1Control = null);

public sealed record PolishResult(
    ProcessedText Output,
    PolishAttemptStatus Status,
    AppError? Error = null,
    long ElapsedMilliseconds = 0,
    bool? WasTranslated = null)
{
    public bool UsedFallback => Status is not (PolishAttemptStatus.Polished or PolishAttemptStatus.Unchanged);
}

public interface IPolishProvider : IAsyncDisposable
{
    string ProviderId { get; }

    bool SupportsTranslation => true;

    Task<PolishResult> TryPolishAsync(
        PolishRequest request,
        CancellationToken cancellationToken = default);
}

public interface IModelCatalog
{
    Task<IReadOnlyList<string>> GetAvailableModelIdsAsync(CancellationToken cancellationToken = default);
}

public enum PromptCompletionStatus
{
    Succeeded,
    Empty,
    InputTooLarge,
    OutputTruncated,
    TimedOut,
    Unavailable,
    CredentialMissing,
    Rejected,
    Cancelled,
    Failed,
}

public sealed record PromptCompletionResult(
    PromptCompletionStatus Status,
    string? Content = null,
    AppError? Error = null)
{
    public bool Succeeded => Status == PromptCompletionStatus.Succeeded && !string.IsNullOrWhiteSpace(Content);
}

public interface IPromptCompletionProvider : IAsyncDisposable
{
    string ProviderId { get; }

    Task<PromptCompletionResult> CompletePromptAsync(
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken = default);
}
