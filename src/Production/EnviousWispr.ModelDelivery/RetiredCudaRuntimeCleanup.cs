namespace EnviousWispr.ModelDelivery;

/// <summary>What one pass over the retired NVIDIA add-on did.</summary>
/// <param name="Removed">Files deleted.</param>
/// <param name="LeftBehind">Files that would not be deleted; the next start tries them again.</param>
/// <param name="StoreBusy">The model store held the pack, so nothing in it was touched this time.</param>
public sealed record RetiredRuntimeRemoval(int Removed, int LeftBehind, bool StoreBusy);

/// <summary>
/// Deletes the NVIDIA libraries an earlier release downloaded, or somebody copied into the data folder.
/// Nothing reads them: Whisper uses the graphics card without them and Parakeet runs on the processor. Ref: #547.
/// </summary>
/// <remarks>
/// ONLY FILES IT CAN NAME, AND ONLY UNDER THE APP'S DATA FOLDER. Not the model cleanup, which deletes whole
/// folders. A link inside the data folder is skipped at every level and never followed; the data folder itself
/// may be one, when somebody moved it. The folder named by
/// <c>ENVIOUSWISPR_CUDA_RUNTIME_DIR</c> is somebody's own and is never touched. A folder is removed only once
/// it is empty.
/// </remarks>
public static class RetiredCudaRuntimeCleanup
{
    public const string OverrideVariable = "ENVIOUSWISPR_CUDA_RUNTIME_DIR";

    private static readonly string[] Libraries =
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

    // What the model store itself puts in a pack folder, whole or half downloaded.
    private static readonly string[] PackFiles =
    [
        .. Libraries,
        .. Libraries.Select(name => name + ".partial"),
        .. Libraries.Select(name => name + ".resume.json"),
        ModelStore.ManifestFileName,
        ModelStore.LicenseFileName,
    ];

    /// <summary>One pass. It costs two folder checks on a PC that has none of this.</summary>
    /// <param name="dataDirectory">The app's data folder.</param>
    /// <param name="overrideDirectory">The value of <see cref="OverrideVariable"/>, or null.</param>
    public static RetiredRuntimeRemoval Run(string dataDirectory, string? overrideDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        var data = Path.GetFullPath(dataDirectory);

        // Somebody's own folder is theirs under either spelling of a moved, linked data folder.
        var dataRoots = OwnFolders(data);
        var overrideFolders = OwnFolders(overrideDirectory);
        var overrideAliases =
            from folder in overrideFolders
            from root in dataRoots
            where folder.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            from alias in dataRoots
            select alias + folder[root.Length..];
        var pass = new Pass([.. overrideFolders, .. overrideAliases]);

        // The folder earlier releases read when the libraries were copied in by hand.
        var runtime = Path.Combine(data, "runtime");
        var copied = Path.Combine(runtime, "cuda");
        if (pass.CanEnter(runtime) && pass.CanEnter(copied))
        {
            pass.Delete(copied, Libraries);
            Pass.RemoveIfEmpty(copied);
        }

        var models = Path.Combine(data, "models");
        var pack = Path.Combine(models, "cuda-runtime");
        if (pass.CanEnter(models) && pass.CanEnter(pack))
        {
            CleanPack(pack, pass);
        }

        return new(pass.Removed, pass.LeftBehind, pass.StoreBusy);
    }

    private static void CleanPack(string pack, Pass pass)
    {
        var lockPath = Path.Combine(pack, ModelStore.LockFileName);
        var stayed = pass.LeftBehind + pass.Skipped;
        using (var held = TryHold(lockPath))
        {
            if (held is null)
            {
                pass.StoreBusy = true;
                return;
            }

            var versions = Path.Combine(pack, "versions");
            var versionFolders = pass.Folders(versions);
            var staging = Path.Combine(pack, ".staging");
            foreach (var folder in versionFolders.SelectMany(pass.Folders).Concat(pass.Folders(staging)).ToArray())
            {
                pass.Delete(folder, PackFiles);
                Pass.RemoveIfEmpty(folder);
            }

            foreach (var folder in versionFolders.Append(versions).Append(staging))
            {
                if (pass.CanEnter(folder))
                {
                    Pass.RemoveIfEmpty(folder);
                }
            }

            var checkedMarkers = Path.Combine(pack, CheckedMarker.DirectoryName);
            if (pass.CanEnter(checkedMarkers))
            {
                pass.Delete(checkedMarkers, Directory.GetFiles(checkedMarkers).Select(Path.GetFileName).Where(IsMarkerName).ToArray()!);
                Pass.RemoveIfEmpty(checkedMarkers);
            }

            // THE POINTER GOES LAST, and only when nothing it could name is left.
            if (pass.LeftBehind + pass.Skipped != stayed)
            {
                return;
            }

            pass.Delete(pack, [ModelStore.ActiveFileName]);
        }

        pass.Delete(pack, [ModelStore.LockFileName]);
        Pass.RemoveIfEmpty(pack);
    }

    // The store names a marker "<version>-<manifest digest>.json"; anything else there is not its file.
    private static bool IsMarkerName(string? name) =>
        name is not null &&
        name.EndsWith(".json", StringComparison.Ordinal) &&
        name[..^5] is { Length: > 65 } stem &&
        stem[^65] == '-' &&
        stem[^64..].All(char.IsAsciiHexDigitLower);

    private static FileStream? TryHold(string lockPath)
    {
        try
        {
            return Pass.IsLink(lockPath)
                ? null
                : new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // A folder under both its names when it is itself a link.
    private static string[] OwnFolders(string? overrideDirectory)
    {
        if (string.IsNullOrWhiteSpace(overrideDirectory))
        {
            return [];
        }

        try
        {
            var named = new DirectoryInfo(Path.GetFullPath(overrideDirectory.Trim().Trim('"')));
            var target = named.Exists ? named.ResolveLinkTarget(returnFinalTarget: true)?.FullName : null;
            return target is null ? [Folder(named.FullName)] : [Folder(named.FullName), Folder(target)];
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string Folder(string path) => Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar;

    private sealed class Pass(string[] ownFolders)
    {
        public int Removed { get; private set; }

        public int LeftBehind { get; private set; }

        public int Skipped { get; private set; }

        public bool StoreBusy { get; set; }

        public static bool IsLink(string path) =>
            new FileInfo(path) is { Exists: true } file && file.Attributes.HasFlag(FileAttributes.ReparsePoint);

        /// <summary>A real folder that is the app's to clean. One that is there and is not counts as skipped.</summary>
        public bool CanEnter(string folder)
        {
            var info = new DirectoryInfo(folder);
            if (!info.Exists)
            {
                return false;
            }

            if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                !ownFolders.Any(own => Folder(info.FullName).StartsWith(own, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            Skipped++;
            return false;
        }

        public string[] Folders(string parent) =>
            CanEnter(parent) ? Directory.GetDirectories(parent).Where(CanEnter).ToArray() : [];

        public void Delete(string folder, IReadOnlyList<string> names)
        {
            foreach (var name in names)
            {
                var path = Path.Combine(folder, name);
                if (!File.Exists(path))
                {
                    continue;
                }

                if (IsLink(path))
                {
                    Skipped++;
                    continue;
                }

                try
                {
                    File.Delete(path);
                    Removed++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    LeftBehind++;
                }
            }
        }

        public static void RemoveIfEmpty(string folder)
        {
            try
            {
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                {
                    Directory.Delete(folder);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Still there at the next start, empty.
            }
        }
    }
}
