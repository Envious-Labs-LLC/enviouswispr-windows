namespace EnviousWispr.Core.Runtime;

/// <summary>The CUDA runtime files Parakeet loads, named once for the app, the probe and the resolver.</summary>
/// <remarks>
/// Parakeet runs on onnxruntime, whose CUDA provider needs cuBLAS, cuFFT, the CUDA runtime and all of cuDNN.
/// </remarks>
public static class CudaRuntimeLibraries
{
    /// <summary>Every file the set needs, which is also what the graphics runtime pack of earlier releases holds.</summary>
    public static IReadOnlyList<string> Required { get; } =
    [
        "cublasLt64_13.dll",
        "cublas64_13.dll",
        "cufft64_12.dll",
        "cudart64_13.dll",
        "cudnn64_9.dll",
        "cudnn_adv64_9.dll",
        "cudnn_engines_precompiled64_9.dll",
        "cudnn_engines_runtime_compiled64_9.dll",
        "cudnn_engines_tensor_ir64_9.dll",
        "cudnn_graph64_9.dll",
        "cudnn_heuristic64_9.dll",
        "cudnn_ops64_9.dll",
    ];

    /// <summary>Whether one folder holds every file of the full set.</summary>
    public static bool AllPresentIn(string directory, Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(fileExists);
        return !string.IsNullOrWhiteSpace(directory) &&
            Required.All(library => fileExists(Path.Combine(directory, library)));
    }
}
