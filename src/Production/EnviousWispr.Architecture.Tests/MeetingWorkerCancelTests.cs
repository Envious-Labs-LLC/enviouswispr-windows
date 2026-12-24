using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Runtime;
using Xunit;

namespace EnviousWispr.Architecture.Tests;

public sealed class MeetingWorkerCancelTests
{
    /// <summary>Stop while "Loading Whisper..." is shown says nothing about the card. Ref: #521.</summary>
    [Fact]
    public async Task ACancelledStartOnTheCardRecordsNoCardFailure()
    {
        using var arbiter = new RuntimeResourceArbiter();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var cardFailures = 0;
        var startFailures = 0;
        var directory = Path.GetTempPath();
        var spec = new MeetingDedicatedWorkerSpec(
            Path.Combine(directory, "MissingWorker.exe"),
            directory,
            FinalAsrEngine.Whisper,
            RuntimeProviderKind.Vulkan,
            ParakeetModelPack.Quantized,
            WhisperModelPack.Quantized,
            PrimaryIntraOpThreads: 2,
            PrimaryInterOpThreads: 1,
            HasCpuFallback: true,
            CpuParakeetPack: ParakeetModelPack.Quantized,
            CpuWhisperPack: WhisperModelPack.Quantized,
            CpuIntraOpThreads: 2,
            CpuInterOpThreads: 1,
            CudaRuntimeDirectory: null,
            EffectiveLanguageCode: "en",
            ResourceAdmission: arbiter,
            ResourceProbe: new WindowsSystemResourceProbe(),
            IsSessionActive: () => false,
            Logger: new SilentLog(),
            OnCardFailed: () => cardFailures++,
            StartFailed: _ => startFailures++);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MeetingTranscriptionWorkerFactory.TryStartDedicatedAsync(spec, cancelled.Token));

        Assert.Equal(0, cardFailures);
        Assert.Equal(0, startFailures);
    }

    private sealed class SilentLog : IAppLogger
    {
        public void Write(AppLogEntry entry)
        {
        }
    }
}
