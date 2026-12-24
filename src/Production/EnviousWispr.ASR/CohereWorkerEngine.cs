using EnviousWispr.Core.Runtime;

namespace EnviousWispr.ASR;

/// <summary>How the runtime worker is asked for a Cohere engine.</summary>
public static class CohereWorkerEngine
{
    /// <summary>The model for a worker's engine name, or null when the name is not a Cohere one.</summary>
    public static string? ModelIdFor(string engineName) =>
        string.Equals(engineName, "CohereLarge", StringComparison.OrdinalIgnoreCase) ? CohereModelIds.Large
        : string.Equals(engineName, "CohereSmall", StringComparison.OrdinalIgnoreCase) ? CohereModelIds.Small
        : null;

    public static string DefaultLibraryDirectory =>
        Path.Combine(AppContext.BaseDirectory, "runtimes", "transcribe");

    public static CohereEngineOptions Options(
        string modelDirectory,
        string modelId,
        RuntimeProviderKind provider,
        int threadCount,
        string? libraryDirectory,
        Action<string>? onInitStage = null) => new(
        Path.Combine(modelDirectory, CohereModelIds.FileName(modelId)),
        modelId,
        provider,
        threadCount,
        libraryDirectory ?? DefaultLibraryDirectory,
        onInitStage);
}
