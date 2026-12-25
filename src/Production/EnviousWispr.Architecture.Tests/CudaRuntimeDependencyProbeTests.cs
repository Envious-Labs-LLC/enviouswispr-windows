using EnviousWispr.Services.Runtime;

namespace EnviousWispr.Architecture.Tests;

public sealed class CudaRuntimeDependencyProbeTests : IDisposable
{
    private readonly string _scratch = Path.Combine(
        Path.GetTempPath(),
        $"EnviousWisprCudaProbeTests-{Guid.NewGuid():N}");

    [Fact]
    public void CompleteDependencySetMaySpanPinnedRuntimeDirectories()
    {
        var cuda = Path.Combine(_scratch, "cuda");
        var cudnn = Path.Combine(_scratch, "cudnn");
        Directory.CreateDirectory(cuda);
        Directory.CreateDirectory(cudnn);
        foreach (var library in CudaRuntimeDependencyProbe.RequiredLibraryNames)
        {
            File.WriteAllBytes(
                Path.Combine(library.StartsWith("cudnn", StringComparison.Ordinal) ? cudnn : cuda, library),
                [0]);
        }

        Assert.True(CudaRuntimeDependencyProbe.IsCompleteInDirectories([cuda, cudnn]));
    }

    [Fact]
    public void MissingSingleDependencyFailsClosed()
    {
        Directory.CreateDirectory(_scratch);
        foreach (var library in CudaRuntimeDependencyProbe.RequiredLibraryNames.Skip(1))
        {
            File.WriteAllBytes(Path.Combine(_scratch, library), [0]);
        }

        Assert.False(CudaRuntimeDependencyProbe.IsCompleteInDirectories([_scratch]));
    }

    [Fact]
    public void FilesReachableOnlyThroughPathDoNotCount()
    {
        // THE WORKER NO LONGER SEARCHES PATH (a packaged process never does), so a probe that counted it
        // would put the card on files the worker cannot load. Restored whatever happens.
        Directory.CreateDirectory(_scratch);
        foreach (var library in CudaRuntimeDependencyProbe.RequiredLibraryNames)
        {
            File.WriteAllBytes(Path.Combine(_scratch, library), [0]);
        }

        Assert.True(CudaRuntimeDependencyProbe.IsComplete(_scratch));
        var original = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", _scratch + Path.PathSeparator + original);
            Assert.False(CudaRuntimeDependencyProbe.IsComplete(null));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", original);
        }

        Assert.Equal(original, Environment.GetEnvironmentVariable("PATH"));
    }

    [Fact]
    public void MalformedSearchDirectoryFailsClosed()
    {
        Assert.False(CudaRuntimeDependencyProbe.IsCompleteInDirectories(["\0invalid"]));
    }

    public void Dispose()
    {
        if (!Directory.Exists(_scratch))
        {
            return;
        }

        var resolved = Path.GetFullPath(_scratch);
        var expectedRoot = Path.GetFullPath(Path.GetTempPath()) + Path.DirectorySeparatorChar;
        if (resolved.StartsWith(expectedRoot, StringComparison.OrdinalIgnoreCase))
        {
            Directory.Delete(resolved, recursive: true);
        }
    }
}
