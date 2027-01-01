namespace EnviousWispr.Core.Polish;

/// <summary>Canonical identifiers and normalization helpers for the polish models the app runs itself.</summary>
/// <remarks>
/// EG-1's three sizes, and S1-mini beside them (#841). S1-mini is its own choice and never an EG-1 size: everything
/// about sizes (the size cards, setup, the remembered EG-1 size) reads <see cref="AllIds"/>.
/// </remarks>
public static class EgOneModelCatalog
{
    public const string FullId = "eg-1";
    public const string MiniId = "eg-1-mini";
    public const string MicroId = "eg-1-micro";

    /// <summary>S1-mini by Superwhisper. The id is ours; what a person reads is always "S1-mini".</summary>
    public const string S1MiniId = "s1-mini";

    /// <summary>The EG-1 sizes.</summary>
    public static IReadOnlyList<string> AllIds { get; } = [FullId, MiniId, MicroId];

    /// <summary>Every model the app downloads and runs itself.</summary>
    public static IReadOnlyList<string> LocalIds { get; } = [FullId, MiniId, MicroId, S1MiniId];

    public static bool IsSize(string? modelId) =>
        TryNormalize(modelId, out var normalized) && normalized != S1MiniId;

    public static bool TryNormalize(string? modelId, out string normalized)
    {
        var trimmed = modelId?.Trim();
        if (string.Equals(trimmed, FullId, StringComparison.OrdinalIgnoreCase))
        {
            normalized = FullId;
            return true;
        }

        if (string.Equals(trimmed, MiniId, StringComparison.OrdinalIgnoreCase))
        {
            normalized = MiniId;
            return true;
        }

        if (string.Equals(trimmed, MicroId, StringComparison.OrdinalIgnoreCase))
        {
            normalized = MicroId;
            return true;
        }

        if (string.Equals(trimmed, S1MiniId, StringComparison.OrdinalIgnoreCase))
        {
            normalized = S1MiniId;
            return true;
        }

        normalized = string.Empty;
        return false;
    }

    public static bool IsKnown(string? modelId) => TryNormalize(modelId, out _);

    public static string NormalizeOrDefault(string? modelId) =>
        TryNormalize(modelId, out var normalized) ? normalized : FullId;

    public static int DefaultContextTokens(string? modelId) =>
        NormalizeOrDefault(modelId) switch
        {
            MiniId or MicroId => 4_096,
            _ => 8_192,
        };
}
