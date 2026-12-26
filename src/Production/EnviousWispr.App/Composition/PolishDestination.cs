using EnviousWispr.Core.Settings;

namespace EnviousWispr.App.Composition;

/// <summary>Where a polish choice would send the person's words.</summary>
/// <remarks>
/// A PROVIDER IS BUILT FOR ONE PLACE, AND THE CHOICE CAN MOVE UNDER IT: during a download, during a
/// recording, halfway through a long file or a meeting summary. It may send only while the saved choice
/// still names the place it was built for. Ref: #652.
/// </remarks>
public static class PolishDestination
{
    /// <summary>A name for the place the words can leave this PC for, or null when they stay here.</summary>
    /// <remarks>Every Ollama choice counts: it can forward a model to its own servers under any name.</remarks>
    public static string? Of(PolishProvider provider, string? modelId, OpenAiAuthMode openAiAuthMode, string? ollamaEndpoint) =>
        provider switch
        {
            PolishProvider.OpenAI => $"{provider}|{modelId}|{openAiAuthMode}",
            PolishProvider.Anthropic or PolishProvider.Gemini => $"{provider}|{modelId}",
            PolishProvider.Ollama => $"{provider}|{modelId}|{ollamaEndpoint}",
            _ => null,
        };
}
