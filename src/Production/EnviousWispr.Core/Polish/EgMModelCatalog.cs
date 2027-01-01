using System.Globalization;

namespace EnviousWispr.Core.Polish;

/// <summary>Canonical metadata and resource requirements for the EG-M local meeting summary model.</summary>
public static class EgMModelCatalog
{
    public const string ModelId = "eg-m";
    public const string DisplayName = "EG-M";
    public const string Version = "1.0.0";
    public const double MinimumMemoryGb = 16d;
    public const int BaseShardCount = 24;
    public const string BaseEntryFileName = "egm-base-00001-of-00024.gguf";
    public const string LoraAdapterFileName = "egm-12b-biz-dpo-v2-lora.gguf";
    public const float LoraScale = 0.45f;
    public const string LicenseFileName = "LICENSE.txt";

    /// <summary>Exact total byte count across all 26 files in <c>models/manifests/eg-m.json</c>.</summary>
    public const long DownloadSizeBytes = 6_506_932_110L;

    private static readonly IReadOnlyList<string> ExpectedRelativePaths = BuildExpectedRelativePaths();

    public static bool IsModelId(string? modelId) =>
        string.Equals(modelId?.Trim(), ModelId, StringComparison.OrdinalIgnoreCase);

    /// <summary>Callers must pass <c>HardwareProfile.InstalledRamGb</c>, never usable <c>TotalRamGb</c>.</summary>
    public static bool IsRamSupported(double installedRamGb) =>
        installedRamGb >= MinimumMemoryGb;

    public static string GetBaseShardFileName(int shardIndex)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(shardIndex, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(shardIndex, BaseShardCount);
        return string.Format(
            CultureInfo.InvariantCulture,
            "egm-base-{0:D5}-of-{1:D5}.gguf",
            shardIndex,
            BaseShardCount);
    }

    public static IReadOnlyList<string> AllExpectedRelativePaths() => ExpectedRelativePaths;

    private static string[] BuildExpectedRelativePaths()
    {
        var paths = new string[BaseShardCount + 2];
        for (var shard = 1; shard <= BaseShardCount; shard++)
        {
            paths[shard - 1] = GetBaseShardFileName(shard);
        }

        paths[BaseShardCount] = LoraAdapterFileName;
        paths[BaseShardCount + 1] = LicenseFileName;
        return paths;
    }
}
