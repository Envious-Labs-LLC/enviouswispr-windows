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
        // A card without the files whisper.cpp loads (cuBLAS and cuBLASLt; see the probe) cannot run its
        // CUDA build: the worker would start and fail to load its runtime (#163). Only THOSE files: asking
        // for onnxruntime's set as well puts a working card on the processor for want of cuDNN (#99).
        var cudaAvailable = hardware.Cuda.IsDriverAvailable && hardware.Cuda.DeviceCount > 0 &&
            hardware.IsWhisperCudaDependencySetAvailable;

        if (preference == RuntimeProviderPreference.Cuda)
        {
            if (!cudaAvailable)
            {
                return Failure(WhisperRuntimeSelectionReason.RequestedProviderUnavailable);
            }

            return SelectCuda(models, threads, manual: true);
        }

        if (preference == RuntimeProviderPreference.DirectMl)
        {
            return Failure(WhisperRuntimeSelectionReason.RequestedProviderUnavailable);
        }

        if (preference == RuntimeProviderPreference.Automatic && cudaAvailable)
        {
            var cuda = SelectCuda(models, threads, manual: false);
            if (cuda.Succeeded)
            {
                return cuda;
            }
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

    private static WhisperRuntimeSelection SelectCuda(
        WhisperModelInventory models,
        int threads,
        bool manual)
    {
        if (models.QuantizedComplete)
        {
            return new WhisperRuntimeSelection(
                true,
                RuntimeProviderKind.Cuda,
                WhisperModelPack.Quantized,
                threads,
                manual
                    ? WhisperRuntimeSelectionReason.ManualProviderAccepted
                    : WhisperRuntimeSelectionReason.NvidiaCudaWithQuantizedModel);
        }

        if (models.FullPrecisionComplete)
        {
            return new WhisperRuntimeSelection(
                true,
                RuntimeProviderKind.Cuda,
                WhisperModelPack.FullPrecision,
                threads,
                manual
                    ? WhisperRuntimeSelectionReason.ManualProviderAccepted
                    : WhisperRuntimeSelectionReason.NvidiaCudaWithFullPrecisionModel);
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
