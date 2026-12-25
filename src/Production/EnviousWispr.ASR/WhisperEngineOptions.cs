using EnviousWispr.Core.Runtime;

namespace EnviousWispr.ASR;

/// <param name="LibraryDirectory">Where transcribe.dll and its ggml files are; the app's own folder when not given.</param>
public sealed record WhisperEngineOptions(
    string ModelPath,
    RuntimeProviderKind Provider,
    WhisperModelPack ModelPack,
    int ThreadCount,
    string? Language = null,
    Action<string>? OnInitStage = null,
    string? LibraryDirectory = null);
