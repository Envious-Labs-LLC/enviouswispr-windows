using System.Text.Json;

namespace EnviousWispr.LLM;

public static class ChatGptPlanModels
{
    public const string PreferredModelId = "gpt-6-luna";

    private static readonly string[] DisallowedSubstrings =
    [
        "codex",
        "-pro",
        "realtime",
        "audio",
        "search",
        "transcribe",
        "image",
        "tts",
        "embedding",
    ];

    public static IReadOnlyList<string> Parse(Stream jsonStream)
    {
        ArgumentNullException.ThrowIfNull(jsonStream);
        using var document = JsonDocument.Parse(jsonStream);
        return Parse(document);
    }

    public static IReadOnlyList<string> Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var document = JsonDocument.Parse(json);
        return Parse(document);
    }

    internal static IReadOnlyList<string> Parse(JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty("models", out var models) ||
            models.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("ChatGPT plan models payload must contain a 'models' array.");
        }

        var discovered = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in models.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var visibility = item.TryGetProperty("visibility", out var visEl) &&
                visEl.ValueKind == JsonValueKind.String
                ? visEl.GetString()
                : null;
            if (!string.Equals(visibility, "list", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var slug = item.TryGetProperty("slug", out var slugEl) &&
                slugEl.ValueKind == JsonValueKind.String
                ? slugEl.GetString()?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(slug) || !IsAllowedPlanSlug(slug))
            {
                continue;
            }

            if (seen.Add(slug))
            {
                discovered.Add(slug);
            }
        }

        return discovered
            .OrderByDescending(id => string.Equals(id, PreferredModelId, StringComparison.OrdinalIgnoreCase))
            .ThenBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal static bool IsAllowedPlanSlug(string modelId)
    {
        var lowered = modelId.ToLowerInvariant();
        return !DisallowedSubstrings.Any(pattern => lowered.Contains(pattern, StringComparison.Ordinal));
    }
}
