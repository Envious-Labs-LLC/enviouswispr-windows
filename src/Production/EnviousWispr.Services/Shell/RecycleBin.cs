using System.Runtime.InteropServices;

namespace EnviousWispr.Services.Shell;

/// <summary>Keeps a copy of a file in the Recycle Bin before the app writes over it. Ref: #842.</summary>
public static class RecycleBin
{
    private const uint DeleteOperation = 3;

    // Allow undo, and no window of any kind: silent, no questions, no error boxes.
    private const ushort RecycleFlags = 0x0040 | 0x0004 | 0x0010 | 0x0400;

    /// <summary>True only when a copy of the file is in the Recycle Bin. The file itself is left as it was.</summary>
    public static bool TryRecycleCopy(string filePath) =>
        TryRecycleCopy(filePath, HasRecycleBin, ShellDelete, ItemsInBin);

    internal static bool TryRecycleCopy(
        string filePath,
        Func<string, bool> hasRecycleBin,
        Func<string, bool> shellDelete,
        Func<string, long?> itemsInBin)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string? copy = null;
        try
        {
            var original = Path.GetFullPath(filePath);
            if (!hasRecycleBin(original))
            {
                return false;
            }

            var free = FreeCopyName(original);
            File.Copy(original, free, overwrite: false);
            copy = free;
            // With its bin turned off, or with no desktop, Windows deletes for good and still reports success.
            // Only a bin that holds one item more counts.
            var root = Path.GetPathRoot(original)!;
            if (itemsInBin(root) is { } before && shellDelete(copy) && !File.Exists(copy) && itemsInBin(root) > before)
            {
                return true;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException or ExternalException)
        {
        }

        RemoveLeftCopy(copy);
        return false;
    }

    private static string FreeCopyName(string original)
    {
        var folder = Path.GetDirectoryName(original) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(original);
        var extension = Path.GetExtension(original);
        var candidate = Path.Combine(folder, $"{name} (old copy){extension}");
        for (var number = 2; number <= 100 && Path.Exists(candidate); number++)
        {
            candidate = Path.Combine(folder, $"{name} (old copy {number}){extension}");
        }

        return candidate;
    }

    private static void RemoveLeftCopy(string? copy)
    {
        try
        {
            if (copy is not null)
            {
                // A copy of a read-only file is read-only too, and would stay in the folder.
                File.SetAttributes(copy, FileAttributes.Normal);
                File.Delete(copy);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    // Network and removable drives have no Recycle Bin: a delete there is for good.
    private static bool HasRecycleBin(string fullPath) =>
        OperatingSystem.IsWindows() &&
        Path.GetPathRoot(fullPath) is { Length: > 0 } root &&
        !root.StartsWith(@"\\", StringComparison.Ordinal) &&
        new DriveInfo(root).DriveType == DriveType.Fixed;

    private static bool ShellDelete(string fullPath)
    {
        // The list of names ends in two nulls; the marshaller adds the second.
        var from = Marshal.StringToHGlobalUni(fullPath + '\0');
        try
        {
            var operation = new FileOperation { Function = DeleteOperation, From = from, Flags = RecycleFlags };
            return SHFileOperationW(ref operation) == 0 && operation.AnyOperationsAborted == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(from);
        }
    }

    private static long? ItemsInBin(string root)
    {
        var info = new BinInfo { Size = (uint)Marshal.SizeOf<BinInfo>() };
        return SHQueryRecycleBinW(root, ref info) == 0 ? info.ItemCount : null;
    }

    // SHFILEOPSTRUCTW as a 64-bit process lays it out.
    [StructLayout(LayoutKind.Sequential)]
    private struct FileOperation
    {
        public IntPtr Window;
        public uint Function;
        public IntPtr From;
        public IntPtr To;
        public ushort Flags;
        public int AnyOperationsAborted;
        public IntPtr NameMappings;
        public IntPtr ProgressTitle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BinInfo
    {
        public uint Size;
        public long Bytes;
        public long ItemCount;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHFileOperationW(ref FileOperation operation);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHQueryRecycleBinW(string rootPath, ref BinInfo info);
}
