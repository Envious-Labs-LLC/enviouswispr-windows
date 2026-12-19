namespace EnviousWispr.Core.Dictation;

/// <summary>Why a fallback engine was invoked to decode retained session audio.</summary>
public enum TranscriptionFallbackReason
{
    PrimaryWorkerRestartFailed,
    PrimaryWorkerRepeatedFailure,
    PrimaryEngineUnavailable,
}

/// <summary>
/// Deterministic fallback transcription contract (for example CPU worker fallback when GPU recovery fails
/// or repeats). Implementations must preserve caller cancellation and input-too-short semantics rather
/// than masking cancellations or empty captures as fallback passes.
/// </summary>
public interface ITranscriptionFallback
{
    string FallbackEngineId { get; }

    bool CanFallback(Exception failure, CancellationToken cancellationToken);

    Task<Transcript> TranscribeFallbackAsync(
        CapturedAudio audio,
        TranscriptionFallbackReason reason,
        CancellationToken cancellationToken = default);
}
