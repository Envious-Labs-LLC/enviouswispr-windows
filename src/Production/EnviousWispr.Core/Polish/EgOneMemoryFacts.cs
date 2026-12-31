namespace EnviousWispr.Core.Polish;

/// <summary>Grounded Windows working-set peak memory estimates per EG-1 size tier.</summary>
public static class EgOneMemoryFacts
{
    public const ulong BytesPerGiB = 1UL << 30;
    public const long FullPeakMemoryBytes = 3_650_722_202L;
    public const long MiniPeakMemoryBytes = 1_717_986_918L;
    public const long MicroPeakMemoryBytes = 1_073_741_824L;
    // #841, measured 2026-12-31: 843 MiB taken on an NVIDIA card after the first text.
    public const long S1MiniPeakMemoryBytes = 900L << 20;

    /// <summary>Returns the peak working-set estimate in bytes for the normalized model: an EG-1 size or S1-mini.</summary>
    public static long PeakMemoryBytes(string? modelId) =>
        EgOneModelCatalog.NormalizeOrDefault(modelId) switch
        {
            EgOneModelCatalog.MiniId => MiniPeakMemoryBytes,
            EgOneModelCatalog.MicroId => MicroPeakMemoryBytes,
            EgOneModelCatalog.S1MiniId => S1MiniPeakMemoryBytes,
            _ => FullPeakMemoryBytes,
        };
}
