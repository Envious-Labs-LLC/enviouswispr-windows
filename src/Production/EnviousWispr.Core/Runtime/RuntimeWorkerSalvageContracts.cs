using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Runtime;

/// <summary>Notification raised when an owned ASR worker process exits or breaks its IPC channel.</summary>
public sealed record WorkerExitedEvent(
    long WorkerGeneration,
    int? ExitCode,
    bool Unexpected,
    string Reason);

/// <summary>Outcome of a bounded active-worker salvage restart attempt.</summary>
public enum WorkerRecoveryOutcome
{
    Recovered,
    Failed,
    Cancelled,
    NotSupported,
}

/// <summary>Result of attempting a bounded worker restart for in-session salvage.</summary>
public sealed record WorkerRecoveryResult(
    WorkerRecoveryOutcome Outcome,
    long WorkerGeneration,
    AppError? Error = null);

/// <summary>Exposes worker generation tracking, asynchronous death notification, and bounded salvage recovery.</summary>
public interface IRuntimeWorkerLifecycle
{
    long CurrentWorkerGeneration { get; }

    event EventHandler<WorkerExitedEvent>? WorkerExited;

    Task<WorkerRecoveryResult> TryRecoverWorkerAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    Task AbortRecoveryAsync(CancellationToken cancellationToken = default);
}

/// <summary>Transcription engine supporting mid-take worker death observation and bounded recovery.</summary>
public interface ISalvageableWorkerEngine : ITranscriptionEngine, IRuntimeWorkerLifecycle
{
    bool IsRetryableWorkerDeath(Exception exception);

    Task<Transcript> TranscribeSingleAttemptAsync(
        CapturedAudio audio,
        CancellationToken cancellationToken = default) =>
        TranscribeAsync(audio, cancellationToken);
}

/// <summary>An engine that can load ahead of the take that needs it (#512). Never throws.</summary>
public interface IPreloadableTranscriptionEngine
{
    Task PreloadAsync();

    /// <summary>
    /// Null when the model is loaded; otherwise done when it next is, whoever loads it. Reading it starts
    /// nothing. Ref: #755.
    /// </summary>
    Task? Loading => null;

    /// <summary>The model this engine runs, which is not the chosen one while another stands in for it.</summary>
    FinalAsrEngine? Model => null;
}
