using System.Runtime.InteropServices;

namespace EnviousWispr.Services.Shell;

/// <summary>Keeps a copy of a file in the Recycle Bin before the app writes over it. Ref: #842.</summary>
public static class RecycleBin
{
    // No window of any kind (silent, no questions, no error boxes), and into the bin rather than gone.
    private const uint RecycleFlags = 0x0040 | 0x0004 | 0x0010 | 0x0400 | 0x00080000;

    private static readonly Guid FileOperationClass = new("3ad05575-8857-4850-9277-11b85bdb8e09");

    /// <summary>True only when a copy of the file is in the Recycle Bin. The file itself is left as it was.</summary>
    public static bool TryRecycleCopy(string filePath) => TryRecycleCopy(filePath, DeletedToBin);

    internal static bool TryRecycleCopy(string filePath, Func<string, bool> deletedToBin)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string? copy = null;
        try
        {
            var original = Path.GetFullPath(filePath);
            var free = FreeCopyName(original);
            File.Copy(original, free, overwrite: false);
            copy = free;
            // With its bin turned off, on a drive without one, or with no desktop, Windows deletes for good and
            // still reports success. Only a delete that names a new item in the bin counts.
            if (deletedToBin(copy) && !File.Exists(copy))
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

    // The shell's file operation wants a single-threaded apartment, so it gets a thread of its own.
    private static bool DeletedToBin(string fullPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var kept = false;
        var thread = new Thread(() =>
        {
            try
            {
                kept = DeleteOnShellThread(fullPath);
            }
            catch (Exception)
            {
                // Whatever the shell threw, there is no safe copy; unhandled here it would end the app.
            }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return kept;
    }

    // Asks the delete itself where the file went. Counting what the bin holds takes seconds on a full one, and
    // counts the wrong drive's bin for a folder that is a link to another drive.
    private static bool DeleteOnShellThread(string fullPath)
    {
        var operation = (IFileOperation)Activator.CreateInstance(
            Type.GetTypeFromCLSID(FileOperationClass, throwOnError: true)!)!;
        var itemInterface = typeof(IShellItem).GUID;
        SHCreateItemFromParsingName(fullPath, IntPtr.Zero, ref itemInterface, out var item);
        var sink = new DeleteSink();
        try
        {
            operation.SetOperationFlags(RecycleFlags);
            operation.DeleteItem(item, sink);
            operation.PerformOperations();
            return sink.IsInBin;
        }
        finally
        {
            _ = Marshal.FinalReleaseComObject(item);
            _ = Marshal.FinalReleaseComObject(operation);
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(
        string path, IntPtr context, ref Guid interfaceId, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
    }

    // IFileOperation in the order Windows declares it (ShObjIdl_core.h), up to the last method used here.
    [ComImport]
    [Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise();
        void Unadvise();
        void SetOperationFlags(uint flags);
        void SetProgressMessage();
        void SetProgressDialog();
        void SetProperties();
        void SetOwnerWindow();
        void ApplyPropertiesToItem();
        void ApplyPropertiesToItems();
        void RenameItem();
        void RenameItems();
        void MoveItem();
        void MoveItems();
        void CopyItem();
        void CopyItems();
        void DeleteItem(IShellItem item, IFileOperationProgressSink sink);
        void DeleteItems();
        void NewItem();
        void PerformOperations();
    }

    // IFileOperationProgressSink, every method in its declared order. Items arrive as bare pointers.
    [ComImport]
    [Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int result);
        [PreserveSig] int PreRenameItem(uint flags, IntPtr item, IntPtr name);
        [PreserveSig] int PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr created);
        [PreserveSig] int PreMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name);
        [PreserveSig] int PostMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr created);
        [PreserveSig] int PreCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name);
        [PreserveSig] int PostCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr created);
        [PreserveSig] int PreDeleteItem(uint flags, IntPtr item);
        [PreserveSig] int PostDeleteItem(uint flags, IntPtr item, int result, IntPtr created);
        [PreserveSig] int PreNewItem(uint flags, IntPtr folder, IntPtr name);
        [PreserveSig] int PostNewItem(
            uint flags, IntPtr folder, IntPtr name, IntPtr template, uint attributes, int result, IntPtr item);
        [PreserveSig] int UpdateProgress(uint total, uint done);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    private sealed class DeleteSink : IFileOperationProgressSink
    {
        public bool IsInBin { get; private set; }

        public int PostDeleteItem(uint flags, IntPtr item, int result, IntPtr created)
        {
            // No new item means Windows deleted it for good.
            IsInBin = result >= 0 && created != IntPtr.Zero;
            return 0;
        }

        public int StartOperations() => 0;
        public int FinishOperations(int result) => 0;
        public int PreRenameItem(uint flags, IntPtr item, IntPtr name) => 0;
        public int PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr created) => 0;
        public int PreMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name) => 0;
        public int PostMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr created) => 0;
        public int PreCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name) => 0;
        public int PostCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr created) => 0;
        public int PreDeleteItem(uint flags, IntPtr item) => 0;
        public int PreNewItem(uint flags, IntPtr folder, IntPtr name) => 0;
        public int PostNewItem(
            uint flags, IntPtr folder, IntPtr name, IntPtr template, uint attributes, int result, IntPtr item) => 0;
        public int UpdateProgress(uint total, uint done) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }
}
