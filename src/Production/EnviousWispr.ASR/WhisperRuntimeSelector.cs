using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.ASR;

public static class WhisperRuntimeSelector
{
    public static WhisperRuntimeSelection Select(
        HardwareSnapshot hardware,
        WhisperModelInventory models,
        RuntimeProviderPreference preference = RuntimeProviderPreference.Automatic)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        ArgumentNullException.ThrowIfNull(models);
        if (hardware.Architecture != ProcessorArchitectureKind.X64)
        {
            return Failure(WhisperRuntimeSelectionReason.UnsupportedProcessorArchitecture);
        }

        var threads = Math.Clamp(hardware.PhysicalCoreCount > 0
            ? hardware.PhysicalCoreCount
            : Math.Max(1, hardware.LogicalProcessorCount / 2), 2, 8);
        // THE CARD IS REACHED THROUGH VULKAN, WHATEVER ITS MAKER. CUDA and DirectML are not Whisper's.
        if (preference is RuntimeProviderPreference.Cuda or RuntimeProviderPreference.DirectMl)
        {
            return Failure(WhisperRuntimeSelectionReason.RequestedProviderUnavailable);
        }

        // A CANDIDATE, NOT AN ANSWER: the app runs Vulkan only once this PC's card has passed its check
        // and beaten the processor, and keeps the processor until then. Ref: #521.
        if (preference == RuntimeProviderPreference.Automatic && hardware.HasVulkanCandidate &&
            (models.QuantizedComplete || models.FullPrecisionComplete))
        {
            return new WhisperRuntimeSelection(
                true,
                RuntimeProviderKind.Vulkan,
                models.QuantizedComplete ? WhisperModelPack.Quantized : WhisperModelPack.FullPrecision,
                threads,
                models.QuantizedComplete
                    ? WhisperRuntimeSelectionReason.VulkanWithQuantizedModel
                    : WhisperRuntimeSelectionReason.VulkanWithFullPrecisionModel);
        }

        if (models.QuantizedComplete)
        {
            return new WhisperRuntimeSelection(
                true,
                RuntimeProviderKind.Cpu,
                WhisperModelPack.Quantized,
                threads,
                preference == RuntimeProviderPreference.Cpu
                    ? WhisperRuntimeSelectionReason.ManualProviderAccepted
                    : WhisperRuntimeSelectionReason.TunedCpuWithQuantizedModel);
        }

        if (models.FullPrecisionComplete)
        {
            return new WhisperRuntimeSelection(
                true,
                RuntimeProviderKind.Cpu,
                WhisperModelPack.FullPrecision,
                threads,
                preference == RuntimeProviderPreference.Cpu
                    ? WhisperRuntimeSelectionReason.ManualProviderAccepted
                    : WhisperRuntimeSelectionReason.TunedCpuWithFullPrecisionModel);
        }

        return Failure(WhisperRuntimeSelectionReason.RequiredModelPackMissing);
    }

    private static WhisperRuntimeSelection Failure(WhisperRuntimeSelectionReason reason) => new(
        false,
        Provider: null,
        ModelPack: null,
        ThreadCount: 0,
        reason,
        new AppError(
            reason == WhisperRuntimeSelectionReason.RequiredModelPackMissing
                ? AppErrorCode.ModelPackUnavailable
                : AppErrorCode.RuntimeProviderUnavailable,
            AppErrorStage.FinalAsr,
            CanRetry: true));
}
