using EnviousWispr.Core.Runtime;

namespace EnviousWispr.ASR;

/// <param name="LibraryDirectory">Where transcribe.dll and its ggml files are.</param>
public sealed record CohereEngineOptions(
    string ModelPath,
    string ModelId,
    RuntimeProviderKind Provider,
    int ThreadCount,
    string LibraryDirectory,
    Action<string>? OnInitStage = null);
