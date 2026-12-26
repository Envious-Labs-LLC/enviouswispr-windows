using System.Diagnostics;
using EnviousWispr.ModelDelivery;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The one-time deletion of the NVIDIA add-on an earlier release left in the data folder (#547). The names
/// are written out here: an expectation built from the cleanup's own list could not catch a wrong one.
/// </summary>
public sealed class RetiredCudaRuntimeCleanupTests : IDisposable
{
    private const string Digest = "1f7c92b03c81cc9d44a0f2627a4ae8f4bba9d57f0aded3e634ed554277fcd8f5";

    private static readonly string[] Libraries =
    [
        "cublasLt64_13.dll", "cublas64_13.dll", "cufft64_12.dll", "cudart64_13.dll", "cudnn64_9.dll",
        "cudnn_adv64_9.dll", "cudnn_engines_precompiled64_9.dll", "cudnn_engines_runtime_compiled64_9.dll",
        "cudnn_engines_tensor_ir64_9.dll", "cudnn_graph64_9.dll", "cudnn_heuristic64_9.dll", "cudnn_ops64_9.dll",
    ];

    private readonly string _data = Directory.CreateTempSubdirectory("EnviousWispr.RetiredRuntime.").FullName;

    private string Copied => Path.Combine(_data, "runtime", "cuda");

    private string Pack => Path.Combine(_data, "models", "cuda-runtime");

    private string Installed => Path.Combine(Pack, "versions", "1.0.0", Digest);

    private string Staging => Path.Combine(Pack, ".staging", "1.0.0-" + Digest);

    public void Dispose()
    {
        // A junction is removed as a link; a recursive delete through it would take its target with it.
        foreach (var folder in Directory.EnumerateDirectories(_data, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
            .Where(folder => new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint))
            .ToArray())
        {
            Directory.Delete(folder);
        }

        Directory.Delete(_data, recursive: true);
    }

    [Fact]
    public void AnInstalledPackAHalfDownloadedOneAndCopiedFilesAllGo()
    {
        InstallPack();
        Put(Staging, [Libraries[0] + ".partial", Libraries[0] + ".resume.json", Libraries[1]]);
        Put(Copied, Libraries);
        Put(Path.Combine(_data, "runtime", "llama.cpp"), "ggml-cuda.dll");
        Put(Path.Combine(_data, "models", "some-model"), "weights.bin");

        var removal = RetiredCudaRuntimeCleanup.Run(_data, overrideDirectory: null);

        Assert.Equal(new RetiredRuntimeRemoval(Removed: 12 + 2 + 3 + 12 + 3, LeftBehind: 0, StoreBusy: false), removal);
        Assert.False(Directory.Exists(Pack));
        Assert.False(Directory.Exists(Copied));
        // The cleanup server's own NVIDIA file and every model stay.
        Assert.True(File.Exists(Path.Combine(_data, "runtime", "llama.cpp", "ggml-cuda.dll")));
        Assert.True(File.Exists(Path.Combine(_data, "models", "some-model", "weights.bin")));
        Assert.Equal(new RetiredRuntimeRemoval(0, 0, false), RetiredCudaRuntimeCleanup.Run(_data, null));
    }

    [Fact]
    public void AFileItCannotNameStaysWithTheFolderThatHoldsIt()
    {
        InstallPack();
        Put(Installed, "notes.txt");
        Put(Copied, "cudnn64_9.dll", "cudnn64_8.dll");
        Put(Path.Combine(Pack, "checked"), "backup.json", $"{Digest}.json");

        RetiredCudaRuntimeCleanup.Run(_data, null);

        Assert.Equal(["notes.txt"], Names(Installed));
        Assert.Equal(["cudnn64_8.dll"], Names(Copied));
        Assert.Equal([$"{Digest}.json", "backup.json"], Names(Path.Combine(Pack, "checked")).Order(StringComparer.Ordinal));
        // No library is left, so the pointer and the lock go; the folder holding the stranger stays.
        Assert.False(File.Exists(Path.Combine(Pack, "active.json")));
        Assert.False(File.Exists(Path.Combine(Pack, ".delivery.lock")));
    }

    [Fact]
    public void ALibraryInUseStaysWithThePointerAndGoesAtTheNextStart()
    {
        InstallPack();
        using (new FileStream(Path.Combine(Installed, "cudnn64_9.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var removal = RetiredCudaRuntimeCleanup.Run(_data, null);

            Assert.Equal(1, removal.LeftBehind);
            Assert.Equal(["cudnn64_9.dll"], Names(Installed));
            Assert.True(File.Exists(Path.Combine(Pack, "active.json")));
        }

        var next = RetiredCudaRuntimeCleanup.Run(_data, null);

        Assert.Equal(0, next.LeftBehind);
        Assert.False(Directory.Exists(Pack));
    }

    [Fact]
    public void NothingInThePackIsTouchedWhileTheStoreHoldsIt()
    {
        InstallPack();
        Put(Copied, "cudnn64_9.dll");
        using var held = new FileStream(Path.Combine(Pack, ".delivery.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var removal = RetiredCudaRuntimeCleanup.Run(_data, null);

        Assert.True(removal.StoreBusy);
        Assert.Equal(1, removal.Removed);
        Assert.Equal(Libraries.Length + 2, Directory.GetFiles(Installed).Length);
    }

    [Theory]
    [InlineData("runtime\\cuda")]
    [InlineData("models\\cuda-runtime")]
    [InlineData("models\\cuda-runtime\\versions\\1.0.0")]
    public void TheFolderSomebodyPointedTheAppAtIsNeverTouched(string theirs)
    {
        InstallPack();
        Put(Copied, Libraries);
        var own = Path.Combine(_data, theirs);
        var before = Directory.GetFiles(own, "*", SearchOption.AllDirectories);

        RetiredCudaRuntimeCleanup.Run(_data, "\"" + own.ToUpperInvariant() + "\\\"");

        Assert.Equal(before, Directory.GetFiles(own, "*", SearchOption.AllDirectories).Where(before.Contains).ToArray());
    }

    [Theory]
    [InlineData("runtime\\cuda")]
    [InlineData("models\\cuda-runtime")]
    [InlineData("models\\cuda-runtime\\versions")]
    [InlineData("models\\cuda-runtime\\versions\\1.0.0")]
    [InlineData("models\\cuda-runtime\\.staging")]
    public void ALinkIsSkippedAndWhatItPointsAtStays(string linked)
    {
        var elsewhere = Path.Combine(_data, "elsewhere");
        var link = Path.Combine(_data, linked);
        var holder = linked switch
        {
            "runtime\\cuda" => elsewhere,
            "models\\cuda-runtime" => Path.Combine(elsewhere, "versions", "1.0.0", Digest),
            "models\\cuda-runtime\\versions" => Path.Combine(elsewhere, "1.0.0", Digest),
            _ => Path.Combine(elsewhere, Digest),
        };
        Put(holder, Libraries);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Junction(link, elsewhere);

        var removal = RetiredCudaRuntimeCleanup.Run(_data, null);

        Assert.Equal(0, removal.Removed);
        Assert.Equal(Libraries.Length, Directory.GetFiles(holder).Length);
        Assert.True(Directory.Exists(link));
    }

    [Fact]
    public void ADataFolderSomebodyMovedAndLinkedIsCleanedLikeAnyOther()
    {
        var moved = Path.Combine(_data, "moved");
        Put(Path.Combine(moved, "runtime", "cuda"), Libraries);
        var link = Path.Combine(_data, "data-link");
        Junction(link, moved);

        var removal = RetiredCudaRuntimeCleanup.Run(link, null);

        Assert.Equal(Libraries.Length, removal.Removed);
    }

    [Fact]
    public void TheirOwnFolderNamedByItsRealPathInAMovedDataFolderStays()
    {
        var moved = Path.Combine(_data, "moved");
        var theirs = Path.Combine(moved, "runtime", "cuda");
        Put(theirs, Libraries);
        var link = Path.Combine(_data, "data-link");
        Junction(link, moved);

        var removal = RetiredCudaRuntimeCleanup.Run(link, theirs);

        Assert.Equal(0, removal.Removed);
        Assert.Equal(Libraries.Length, Directory.GetFiles(theirs).Length);
    }

    private void InstallPack()
    {
        Put(Installed, [.. Libraries, ".model-manifest.json", ".license-notice.txt"]);
        Put(Path.Combine(Pack, "checked"), $"1.0.0-{Digest}.json");
        Put(Pack, "active.json", ".delivery.lock");
    }

    private static void Put(string folder, params string[] names)
    {
        Directory.CreateDirectory(folder);
        foreach (var name in names)
        {
            File.WriteAllText(Path.Combine(folder, name), name);
        }
    }

    private static string[] Names(string folder) => Directory.GetFiles(folder).Select(path => Path.GetFileName(path)!).ToArray();

    private static void Junction(string link, string target)
    {
        using var made = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        })!;
        made.WaitForExit();
        Assert.True(new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint), "mklink /J did not create a junction");
    }
}
