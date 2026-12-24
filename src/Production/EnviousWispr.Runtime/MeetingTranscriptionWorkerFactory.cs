using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Services.Runtime;

/// <summary>Parameters for starting an isolated dedicated EnviousMeet transcription worker outside the dictation singleton.</summary>
public sealed record MeetingDedicatedWorkerSpec(
    string WorkerExecutable,
    string ModelDirectory,
    FinalAsrEngine Engine,
    RuntimeProviderKind PrimaryProvider,
    ParakeetModelPack PrimaryParakeetPack,
    WhisperModelPack PrimaryWhisperPack,
    int PrimaryIntraOpThreads,
    int PrimaryInterOpThreads,
    bool HasCpuFallback,
    ParakeetModelPack CpuParakeetPack,
    WhisperModelPack CpuWhisperPack,
    int CpuIntraOpThreads,
    int CpuInterOpThreads,
    string? CudaRuntimeDirectory,
    string EffectiveLanguageCode,
    IRuntimeResourceAdmission ResourceAdmission,
    ISystemResourceProbe ResourceProbe,
    Func<bool> IsSessionActive,
    IAppLogger Logger,
    Action? OnCardFailed = null,
    Action<AppError?>? StartFailed = null);

/// <summary>Starts and leak-safely cleans up dedicated meeting transcription workers with GPU-to-CPU fallback.</summary>
public static class MeetingTranscriptionWorkerFactory
{
    public static async Task<RuntimeWorkerTranscriptionEngine?> TryStartDedicatedAsync(
        MeetingDedicatedWorkerSpec spec,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var normalizedLanguage = LanguageCatalog.EffectiveRecognitionCode(spec.Engine, spec.EffectiveLanguageCode);
        Func<string?> currentLanguage = () => normalizedLanguage;

        var primaryOptions = CreateOptions(
            spec,
            spec.PrimaryProvider,
            spec.PrimaryParakeetPack,
            spec.PrimaryWhisperPack,
            spec.PrimaryIntraOpThreads,
            spec.PrimaryInterOpThreads,
            spec.CpuIntraOpThreads,
            spec.CudaRuntimeDirectory,
            normalizedLanguage,
            currentLanguage);
        var primary = await TryStartCandidateAsync(primaryOptions, spec.StartFailed, cancellationToken).ConfigureAwait(false);
        var onCard = spec.PrimaryProvider == RuntimeProviderKind.Vulkan;
        if (primary is null && onCard)
        {
            spec.OnCardFailed?.Invoke();
        }

        if (primary is not null && !(onCard && spec.HasCpuFallback))
        {
            return primary;
        }

        if (!spec.HasCpuFallback || spec.PrimaryProvider == RuntimeProviderKind.Cpu)
        {
            return null;
        }

        var cpuOptions = CreateOptions(
            spec,
            RuntimeProviderKind.Cpu,
            spec.CpuParakeetPack,
            spec.CpuWhisperPack,
            spec.CpuIntraOpThreads,
            spec.CpuInterOpThreads,
            spec.CpuIntraOpThreads,
            cudaRuntimeDirectory: null,
            normalizedLanguage,
            currentLanguage);

        // A meeting outlives a card that stops part way through it. Ref: #521.
        return primary is not null
            ? primary.WithCpuFallbackFactory(() =>
            {
                spec.OnCardFailed?.Invoke();
                return new RuntimeWorkerTranscriptionEngine(cpuOptions);
            })
            : await TryStartCandidateAsync(cpuOptions, spec.StartFailed, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Starts a candidate worker inside a try/finally guard so cancellation or throws never leak the child process.</summary>
    internal static async Task<RuntimeWorkerTranscriptionEngine?> TryStartCandidateForTestAsync(
        RuntimeWorkerTranscriptionOptions options,
        CancellationToken cancellationToken) =>
        await TryStartCandidateAsync(options, startFailed: null, cancellationToken).ConfigureAwait(false);

    private static RuntimeWorkerTranscriptionOptions CreateOptions(
        MeetingDedicatedWorkerSpec spec,
        RuntimeProviderKind provider,
        ParakeetModelPack parakeetPack,
        WhisperModelPack whisperPack,
        int intraOpThreads,
        int interOpThreads,
        int cpuFallbackThreads,
        string? cudaRuntimeDirectory,
        string language,
        Func<string?> currentLanguage) =>
        new(
            spec.WorkerExecutable,
            spec.ModelDirectory,
            provider,
            parakeetPack,
            intraOpThreads,
            interOpThreads,
            CpuFallbackThreads: cpuFallbackThreads,
            CudaRuntimeDirectory: cudaRuntimeDirectory,
            Engine: spec.Engine,
            WhisperPack: whisperPack,
            Language: language,
            CurrentLanguage: currentLanguage,
            ResourceAdmission: spec.ResourceAdmission,
            ResourceProbe: spec.ResourceProbe,
            IsSessionActive: spec.IsSessionActive,
            Logger: spec.Logger);

    private static async Task<RuntimeWorkerTranscriptionEngine?> TryStartCandidateAsync(
        RuntimeWorkerTranscriptionOptions options,
        Action<AppError?>? startFailed,
        CancellationToken cancellationToken)
    {
        var candidate = new RuntimeWorkerTranscriptionEngine(options);
        var transferredOwnership = false;
        try
        {
            var started = await candidate.StartAsync(cancellationToken).ConfigureAwait(false);
            if (started.Succeeded)
            {
                transferredOwnership = true;
                return candidate;
            }

            startFailed?.Invoke(started.Error);
            return null;
        }
        finally
        {
            if (!transferredOwnership)
            {
                await candidate.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
