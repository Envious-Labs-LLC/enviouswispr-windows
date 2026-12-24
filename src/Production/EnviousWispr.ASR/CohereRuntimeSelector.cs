using EnviousWispr.Core.Runtime;

namespace EnviousWispr.ASR;

/// <summary>Where a Cohere model runs on this PC, and with how many processor threads.</summary>
public sealed record CohereRuntimeSelection(
    RuntimeProviderKind Provider,
    int ThreadCount,
    int ProcessorFallbackThreads);

public static class CohereRuntimeSelector
{
    // Measured on the processor: eight threads is best or close to it, four is about half as fast
    // again, and more than eight gains nothing. Ref: #519.
    private const int MinimumThreads = 4;
    private const int MaximumThreads = 8;

    // With the model on the graphics card the processor only feeds it.
    private const int GraphicsThreads = 4;

    public static CohereRuntimeSelection Select(HardwareSnapshot hardware)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        var processorThreads = Math.Clamp(hardware.PhysicalCoreCount, MinimumThreads, MaximumThreads);
        var hasGraphics = hardware.HasActiveAdapter(GraphicsVendor.Nvidia) ||
            hardware.HasActiveAdapter(GraphicsVendor.Amd) ||
            hardware.HasActiveAdapter(GraphicsVendor.Intel);

        // Vulkan runs on any of the three; a card that turns out unable to is caught when the
        // worker loads it, which then falls back to the processor.
        return hasGraphics
            ? new CohereRuntimeSelection(RuntimeProviderKind.Vulkan, GraphicsThreads, processorThreads)
            : new CohereRuntimeSelection(RuntimeProviderKind.Cpu, processorThreads, processorThreads);
    }
}
