using EnviousWispr.ASR;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.Architecture.Tests;

public sealed class WhisperRuntimeSelectorTests
{
    [Fact]
    public void AutomaticNvidiaIsTriedThroughVulkanLikeAnyOtherCard()
    {
        var result = WhisperRuntimeSelector.Select(
            Hardware(cuda: true) with
            {
                GraphicsAdapters = [new GraphicsAdapterCapability(GraphicsVendor.Nvidia, IsActive: true, IsDirectMlCandidate: true)],
            },
            new WhisperModelInventory(QuantizedComplete: true, FullPrecisionComplete: true));

        Assert.True(result.Succeeded);
        Assert.Equal(RuntimeProviderKind.Vulkan, result.Provider);
        Assert.Equal(WhisperModelPack.Quantized, result.ModelPack);
        Assert.Equal(WhisperRuntimeSelectionReason.VulkanWithQuantizedModel, result.Reason);
    }

    [Fact]
    public void AutomaticCpuPrefersQuantizedModel()
    {
        var result = WhisperRuntimeSelector.Select(
            Hardware(cuda: false),
            new WhisperModelInventory(QuantizedComplete: true, FullPrecisionComplete: true));

        Assert.True(result.Succeeded);
        Assert.Equal(RuntimeProviderKind.Cpu, result.Provider);
        Assert.Equal(WhisperModelPack.Quantized, result.ModelPack);
        Assert.Equal(8, result.ThreadCount);
    }

    [Theory]
    [InlineData(RuntimeProviderPreference.Cuda)]
    [InlineData(RuntimeProviderPreference.DirectMl)]
    public void ProvidersWhisperDoesNotRunOnAreRefusedWithATypedFailure(RuntimeProviderPreference preference)
    {
        var result = WhisperRuntimeSelector.Select(
            Hardware(cuda: true),
            new WhisperModelInventory(QuantizedComplete: true, FullPrecisionComplete: false),
            preference);

        Assert.False(result.Succeeded);
        Assert.Equal(WhisperRuntimeSelectionReason.RequestedProviderUnavailable, result.Reason);
        Assert.NotNull(result.Error);
    }

    [Theory]
    [InlineData(GraphicsVendor.Amd)]
    [InlineData(GraphicsVendor.Intel)]
    [InlineData(GraphicsVendor.Nvidia)]
    public void ACardIsTriedThroughVulkanUnlessTheProcessorWasAsked(GraphicsVendor vendor)
    {
        var hardware = Hardware(cuda: false) with
        {
            GraphicsAdapters = [new GraphicsAdapterCapability(vendor, IsActive: true, IsDirectMlCandidate: true)],
        };
        var models = new WhisperModelInventory(QuantizedComplete: true, FullPrecisionComplete: true);

        var automatic = WhisperRuntimeSelector.Select(hardware, models);
        var processor = WhisperRuntimeSelector.Select(hardware, models, RuntimeProviderPreference.Cpu);

        Assert.Equal(RuntimeProviderKind.Vulkan, automatic.Provider);
        Assert.Equal(WhisperRuntimeSelectionReason.VulkanWithQuantizedModel, automatic.Reason);
        Assert.Equal(RuntimeProviderKind.Cpu, processor.Provider);
    }

    private static HardwareSnapshot Hardware(bool cuda) => new(
        HardwareProbeStatus.Complete,
        ProcessorArchitectureKind.X64,
        ProcessorVendor.Intel,
        PhysicalCoreCount: 24,
        LogicalProcessorCount: 32,
        TotalPhysicalMemoryBytes: 64UL * 1024 * 1024 * 1024,
        GraphicsAdapters: [],
        IsDirectMlRuntimeAvailable: true,
        new CudaDriverCapability(cuda, cuda ? 1 : 0, cuda ? 13_000 : null),
        IsOnnxRuntimeCudaDependencySetAvailable: false);
}
