using EnviousWispr.Core.Errors;

namespace EnviousWispr.Core.Runtime;

public enum ProcessorArchitectureKind
{
    Unknown,
    X64,
    Arm64,
}

public enum ProcessorVendor
{
    Unknown,
    Intel,
    Amd,
    Qualcomm,
}

public enum GraphicsVendor
{
    Unknown,
    Nvidia,
    Amd,
    Intel,
}

public enum GpuAccelerationKind
{
    None,
    IntegratedVulkan,
    DiscreteVulkan,
    NvidiaCuda,
}

public enum HardwareProbeStatus
{
    Complete,
    Partial,
}

public sealed record GraphicsAdapterCapability(
    GraphicsVendor Vendor,
    bool IsActive,
    bool IsDirectMlCandidate);

public sealed record CudaDriverCapability(
    bool IsDriverAvailable,
    int DeviceCount,
    int? DriverVersion);

public sealed record HardwareSnapshot(
    HardwareProbeStatus Status,
    ProcessorArchitectureKind Architecture,
    ProcessorVendor ProcessorVendor,
    int PhysicalCoreCount,
    int LogicalProcessorCount,
    ulong TotalPhysicalMemoryBytes,
    IReadOnlyList<GraphicsAdapterCapability> GraphicsAdapters,
    bool IsDirectMlRuntimeAvailable,
    CudaDriverCapability Cuda,
    bool IsOnnxRuntimeCudaDependencySetAvailable,
    bool IsWhisperCudaDependencySetAvailable,
    AppError? Error = null)
{
    public bool HasActiveAdapter(GraphicsVendor vendor) =>
        GraphicsAdapters.Any(adapter => adapter.IsActive && adapter.Vendor == vendor);

    /// <summary>A card worth trying through Vulkan. Whether it can is what the check on this PC finds out.</summary>
    public bool HasVulkanCandidate =>
        HasActiveAdapter(GraphicsVendor.Nvidia) ||
        HasActiveAdapter(GraphicsVendor.Amd) ||
        HasActiveAdapter(GraphicsVendor.Intel);

    public bool HasDirectMlCandidate(GraphicsVendor vendor) =>
        IsDirectMlRuntimeAvailable &&
        GraphicsAdapters.Any(adapter =>
            adapter.IsActive && adapter.IsDirectMlCandidate && adapter.Vendor == vendor);
}

public interface IHardwareDiscovery
{
    Task<HardwareSnapshot> ProbeAsync(CancellationToken cancellationToken = default);
}

public sealed record ParakeetModelInventory(bool Int8Complete, bool Fp32Complete);

public interface IParakeetModelProbe
{
    ParakeetModelInventory Probe(string modelDirectory);
}

public sealed record WhisperModelInventory(
    bool QuantizedComplete,
    bool FullPrecisionComplete,
    bool PreviewSmallComplete = false);

public interface IWhisperModelProbe
{
    WhisperModelInventory Probe(string modelDirectory);
}

public enum RuntimeProviderPreference
{
    Automatic,
    Cpu,
    Cuda,
    DirectMl,
}

public enum RuntimeProviderKind
{
    Cpu,
    Cuda,
    DirectMl,

    /// <summary>
    /// A graphics card of any make, through Vulkan. Cohere (#519) and Whisper (#521) use it, and only
    /// once the card has been checked on this PC.
    /// </summary>
    Vulkan,
}

public enum ParakeetModelPack
{
    Quantized,
    FullPrecision,
}

public enum WhisperModelPack
{
    Quantized,
    FullPrecision,
    PreviewSmall,
}

public static class WhisperModelFileNames
{
    public const string Quantized = "ggml-large-v3-turbo-q5_0.bin";
    public const string FullPrecision = "ggml-large-v3-turbo.bin";
    public const string PreviewSmall = "ggml-small-q5_1.bin";

    public static string For(WhisperModelPack modelPack) => modelPack switch
    {
        WhisperModelPack.Quantized => Quantized,
        WhisperModelPack.FullPrecision => FullPrecision,
        WhisperModelPack.PreviewSmall => PreviewSmall,
        _ => throw new ArgumentOutOfRangeException(nameof(modelPack)),
    };
}

public static class ParakeetModelIds
{
    public const string Final = "parakeet-ultra";
    public const string LegacyV3 = "parakeet-tdt-0.6b-v3";
}

public static class CohereModelIds
{
    public const string Large = "cohere-transcribe-large";
    public const string Small = "cohere-transcribe-small";

    /// <summary>The one model file in that size's folder, as its download manifest names it.</summary>
    public static string FileName(string modelId) => modelId switch
    {
        Large => "cohere-transcribe-2.0-Q4_K_M.gguf",
        Small => "cohere-transcribe-2.0-nano-Q5_K_M.gguf",
        _ => throw new ArgumentOutOfRangeException(nameof(modelId)),
    };
}

public static class WhisperModelIds
{
    public const string Final = "whisper-large-v3-turbo";
    public const string Preview = "whisper-small";

    public static string For(WhisperModelPack modelPack) => modelPack switch
    {
        WhisperModelPack.PreviewSmall => Preview,
        WhisperModelPack.Quantized or WhisperModelPack.FullPrecision => Final,
        _ => throw new ArgumentOutOfRangeException(nameof(modelPack)),
    };
}

public enum RuntimeSelectionReason
{
    NvidiaCudaWithQdqFreeModel,
    TunedCpuUniversalFallback,
    ManualProviderAccepted,
    RequestedProviderUnavailable,
    RequiredModelPackMissing,
    DirectMlIncompatibleWithParakeetDecoder,
    UnsupportedProcessorArchitecture,
}

public sealed record RuntimeSelection(
    bool Succeeded,
    RuntimeProviderKind? Provider,
    ParakeetModelPack? ModelPack,
    int IntraOpThreads,
    int InterOpThreads,
    RuntimeSelectionReason Reason,
    AppError? Error = null);

public enum WhisperRuntimeSelectionReason
{
    NvidiaCudaWithFullPrecisionModel,
    NvidiaCudaWithQuantizedModel,
    VulkanWithFullPrecisionModel,
    VulkanWithQuantizedModel,
    TunedCpuWithQuantizedModel,
    TunedCpuWithFullPrecisionModel,
    ManualProviderAccepted,
    RequestedProviderUnavailable,
    RequiredModelPackMissing,
    UnsupportedProcessorArchitecture,
}

public sealed record WhisperRuntimeSelection(
    bool Succeeded,
    RuntimeProviderKind? Provider,
    WhisperModelPack? ModelPack,
    int ThreadCount,
    WhisperRuntimeSelectionReason Reason,
    AppError? Error = null);
