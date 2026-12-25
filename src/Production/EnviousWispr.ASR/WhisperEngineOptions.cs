using EnviousWispr.Core.Runtime;

namespace EnviousWispr.ASR;

/// <param name="LibraryDirectory">Where transcribe.dll and its ggml files are; the app's own folder when not given.</param>
public sealed record WhisperEngineOptions(
    string ModelPath,
    RuntimeProviderKind Provider,
    WhisperModelPack ModelPack,
    int ThreadCount,
    string? Language = null,
    int CudaDeviceId = 0,
    bool UseFlashAttention = true,
    Action<string>? OnInitStage = null,
    string? LibraryDirectory = null);
