using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Windows.Forms;

namespace EnviousWispr.Services.Input;

internal static partial class WindowsClipboardPaste
{
    private const int ClipboardReadAttempts = 8;

    private static readonly TimeSpan ClipboardReadRetryDelay = TimeSpan.FromMilliseconds(25);

    private static readonly HashSet<string> OleWrapperFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "DataObject",
        "DataObjectAttributes",
        "DataObjectAttributesRequiringElevation",
        "Ole Private Data",
        "OleClipboardPersistOnFlush",
    };

    internal const int DefaultMaximumSnapshotBytes = 256 * 1024 * 1024;

    /// <summary>
    /// Captures all user clipboard formats via native Win32 clipboard APIs with bounded STA pumping
    /// retries on transient clipboard lock contention. Preserves custom binary Electron/Chromium
    /// HGLOBAL blobs byte-for-byte, omits only explicit OLE wrapper artifacts, OS-synthesized
    /// companions and display-only formats, and fails closed (returns null) if any other user format
    /// cannot be captured intact or exceeds the snapshot memory budget.
    /// </summary>
    internal static ClipboardSnapshot? TrySnapshotClipboard() =>
        TrySnapshotClipboard(CancellationToken.None);

    internal static ClipboardSnapshot? TrySnapshotClipboard(CancellationToken cancellationToken) =>
        TrySnapshotClipboard(DefaultMaximumSnapshotBytes, cancellationToken);

    internal static ClipboardSnapshot? TrySnapshotClipboard(
        int maximumBytes,
        CancellationToken cancellationToken = default) =>
        TrySnapshotClipboardWithRetry(
            () => TrySnapshotClipboardWin32Once(maximumBytes),
            PumpingWait,
            cancellationToken);

    /// <summary>
    /// The same reading, also saying why nothing came back: <paramref name="unreadable"/> is true when
    /// the clipboard was read and something on it cannot be copied, false when it stayed busy or the
    /// program that owns it is not answering. A paste may go over the first, never the second. Ref: #646.
    /// </summary>
    private static ClipboardSnapshot? TrySnapshotClipboard(out bool unreadable, CancellationToken cancellationToken)
    {
        var read = false;
        var snapshot = TrySnapshotClipboardWithRetry(
            () =>
            {
                var once = TrySnapshotClipboardWin32Once();
                read = true;
                return once;
            },
            PumpingWait,
            cancellationToken);
        unreadable = read && snapshot is null &&
            !Meetings.WindowsVisibleWindowSource.IsHungAppWindow(GetClipboardOwner());
        return snapshot;
    }

    /// <summary>
    /// A format that only says how another one is drawn on screen (owner display and the DSP formats).
    /// What it describes is copied under its own format, so it is left out instead of failing the whole
    /// copy; copied spreadsheet cells carry one. Ref: #646.
    /// </summary>
    private static bool IsDisplayOnlyFormat(uint formatId) =>
        formatId is CfOwnerDisplay or CfDspText or CfDspBitmap or CfDspMetaFilePict or CfDspEnhMetaFile;

    /// <summary><see cref="IsDisplayOnlyFormat(uint)"/> by the name the managed reading gives it ("Format129").</summary>
    private static bool IsDisplayOnlyFormat(string format) =>
        format.StartsWith("Format", StringComparison.Ordinal) &&
        uint.TryParse(format.AsSpan("Format".Length), out var formatId) &&
        IsDisplayOnlyFormat(formatId);

    internal static string[]? TryGetClipboardFormatNames() =>
        TryClipboardReadWithRetry(
            TryGetClipboardFormatNamesWin32Once,
            PumpingWait,
            CancellationToken.None);

    internal static ClipboardSnapshot? TrySnapshotClipboardWithRetry(
        Func<ClipboardSnapshot?> readOnce,
        Action<TimeSpan> wait,
        CancellationToken cancellationToken = default) =>
        TryClipboardReadWithRetry(readOnce, wait, cancellationToken);

    private static T? TryClipboardReadWithRetry<T>(
        Func<T?> readOnce,
        Action<TimeSpan> wait,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(readOnce);
        ArgumentNullException.ThrowIfNull(wait);

        for (var remaining = ClipboardReadAttempts; ; remaining--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return readOnce();
            }
            catch (ExternalException) when (remaining > 1)
            {
                wait(ClipboardReadRetryDelay);
            }
            catch (Exception exception) when (
                exception is ExternalException or ThreadStateException or
                    InvalidOperationException or ArgumentException)
            {
                return default;
            }
        }
    }

    internal static bool IsOleWrapperFormat(string? formatName) =>
        !string.IsNullOrWhiteSpace(formatName) && OleWrapperFormats.Contains(formatName.Trim());

    private static ClipboardSnapshot? TrySnapshotClipboardWin32Once(int maximumBytes = DefaultMaximumSnapshotBytes)
    {
        var capture = TryCaptureNativeSnapshotInOpenClipboard(maximumBytes);
        if (!capture.RequiresManagedFallback)
        {
            return capture.Snapshot;
        }

        // OpenClipboard has been closed: registered OLE IStream-backed formats (such as FileContents)
        // return NULL from GetClipboardData and must be read through OleGetClipboard / IDataObject.
        lock (ProcessClipboardGate)
        {
            return TrySnapshotRegisteredFallback(static () => Clipboard.GetDataObject(), maximumBytes);
        }
    }

    internal static ClipboardSnapshot? TrySnapshotRegisteredFallback(Func<System.Windows.Forms.IDataObject?> getDataObject) =>
        TrySnapshotRegisteredFallback(getDataObject, DefaultMaximumSnapshotBytes);

    internal static ClipboardSnapshot? TrySnapshotRegisteredFallback(
        Func<System.Windows.Forms.IDataObject?> getDataObject,
        int maximumBytes)
    {
        ArgumentNullException.ThrowIfNull(getDataObject);
        return TrySnapshotDataObject(getDataObject(), maximumBytes);
    }

    private readonly record struct NativeCaptureAttempt(ClipboardSnapshot? Snapshot, bool RequiresManagedFallback);

    private static NativeCaptureAttempt TryCaptureNativeSnapshotInOpenClipboard(int maximumBytes = DefaultMaximumSnapshotBytes)
    {
        lock (ProcessClipboardGate)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                Marshal.ThrowExceptionForHR(ClipboardOpenErrorHr);
            }

            try
            {
                var formatIds = EnumerateClipboardFormatIds();
                if (formatIds is null)
                {
                    return new NativeCaptureAttempt(Snapshot: null, RequiresManagedFallback: false);
                }

                if (formatIds.Count == 0)
                {
                    return new NativeCaptureAttempt(
                        new ClipboardSnapshot(IsEmpty: true, Data: null),
                        RequiresManagedFallback: false);
                }

                var hasDib = formatIds.Contains(CfDib) || formatIds.Contains(CfDibV5);
                long remainingBudget = Math.Max(0, maximumBytes);

                var entries = new List<NativeClipboardEntry>(formatIds.Count);
                foreach (var formatId in formatIds)
                {
                    string? formatName = null;
                    if (formatId >= RegisteredFormatBase)
                    {
                        formatName = TryGetClipboardFormatName(formatId);
                        if (formatName is null)
                        {
                            return new NativeCaptureAttempt(Snapshot: null, RequiresManagedFallback: false);
                        }

                        if (IsOleWrapperFormat(formatName) || IsTransientMarkerFormat(formatName))
                        {
                            continue;
                        }
                    }
                    else if (ShouldOmitSynthesizedFormat(formatId, hasDib) || IsDisplayOnlyFormat(formatId))
                    {
                        continue;
                    }

                    var result = TryCaptureNativeEntryCore(formatId, formatName, out var entry, remainingBudget);
                    if (result == NativeEntryCaptureStatus.RequiresManagedFallback)
                    {
                        return new NativeCaptureAttempt(Snapshot: null, RequiresManagedFallback: true);
                    }

                    if (result != NativeEntryCaptureStatus.Captured)
                    {
                        return new NativeCaptureAttempt(Snapshot: null, RequiresManagedFallback: false);
                    }

                    remainingBudget -= entry!.Bytes.Length;
                    if (remainingBudget < 0)
                    {
                        return new NativeCaptureAttempt(Snapshot: null, RequiresManagedFallback: false);
                    }

                    entries.Add(entry);
                }

                // Nothing kept because all there was is a drawing hint is not an empty clipboard (#646).
                if (entries.Count == 0 && formatIds.Exists(IsDisplayOnlyFormat))
                {
                    return new NativeCaptureAttempt(Snapshot: null, RequiresManagedFallback: false);
                }

                return new NativeCaptureAttempt(
                    entries.Count == 0
                        ? new ClipboardSnapshot(IsEmpty: true, Data: null)
                        : new ClipboardSnapshot(IsEmpty: false, Data: null, NativeEntries: entries),
                    RequiresManagedFallback: false);
            }
            finally
            {
                _ = CloseClipboard();
            }
        }
    }

    private static string[]? TryGetClipboardFormatNamesWin32Once()
    {
        lock (ProcessClipboardGate)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                Marshal.ThrowExceptionForHR(ClipboardOpenErrorHr);
            }

            try
            {
                var formatIds = EnumerateClipboardFormatIds();
                if (formatIds is null)
                {
                    return null;
                }

                var names = new List<string>(formatIds.Count);
                foreach (var formatId in formatIds)
                {
                    var name = TryDescribeClipboardFormat(formatId);
                    if (!string.IsNullOrEmpty(name))
                    {
                        names.Add(name);
                    }
                }

                return [.. names];
            }
            finally
            {
                _ = CloseClipboard();
            }
        }
    }

    private static string? TryDescribeClipboardFormat(uint formatId) =>
        formatId >= RegisteredFormatBase
            ? TryGetClipboardFormatName(formatId)
            : formatId switch
            {
                CfText => DataFormats.Text,
                CfBitmap => DataFormats.Bitmap,
                CfMetaFilePict => DataFormats.MetafilePict,
                CfOemText => DataFormats.OemText,
                CfDib => DataFormats.Dib,
                CfPalette => DataFormats.Palette,
                CfUnicodeText => DataFormats.UnicodeText,
                CfEnhMetaFile => DataFormats.EnhancedMetafile,
                CfLocale => "Locale",
                _ => null,
            };

    private static List<uint>? EnumerateClipboardFormatIds()
    {
        var formatIds = new List<uint>();
        uint current = 0;
        while (true)
        {
            Marshal.SetLastPInvokeError(0);
            current = EnumClipboardFormats(current);
            if (current == 0)
            {
                return Marshal.GetLastPInvokeError() == 0
                    ? formatIds
                    : null;
            }

            formatIds.Add(current);
        }
    }

    private static string? TryGetClipboardFormatName(uint formatId)
    {
        var buffer = new char[256];
        var length = GetClipboardFormatName(formatId, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, length) : null;
    }

    internal static bool ShouldOmitSynthesizedFormat(
        uint formatId,
        bool hasDib) =>
        formatId is CfBitmap or CfPalette && hasDib;

    internal enum NativeEntryCaptureStatus
    {
        Captured,
        Failed,
        RequiresManagedFallback,
    }

    internal static bool TryCaptureNativeEntry(
        uint formatId,
        string? formatName,
        out NativeClipboardEntry? entry) =>
        TryCaptureNativeEntryCore(formatId, formatName, out entry) == NativeEntryCaptureStatus.Captured;

    internal static NativeEntryCaptureStatus TryCaptureNativeEntryCore(
        uint formatId,
        string? formatName,
        out NativeClipboardEntry? entry,
        long maxBytes = DefaultMaximumSnapshotBytes)
    {
        entry = null;
        if (maxBytes <= 0)
        {
            return NativeEntryCaptureStatus.Failed;
        }

        if (IsDisplayOnlyFormat(formatId) || (formatId >= CfGdiObjFirst && formatId <= CfGdiObjLast))
        {
            return NativeEntryCaptureStatus.Failed;
        }

        var handle = GetClipboardData(formatId);
        if (handle == IntPtr.Zero)
        {
            return formatId >= RegisteredFormatBase
                ? NativeEntryCaptureStatus.RequiresManagedFallback
                : NativeEntryCaptureStatus.Failed;
        }

        if (formatId == CfEnhMetaFile)
        {
            var size = GetEnhMetaFileBits(handle, 0, null);
            if (size == 0 || size > maxBytes)
            {
                return NativeEntryCaptureStatus.Failed;
            }

            var bytes = new byte[size];
            if (GetEnhMetaFileBits(handle, size, bytes) != size)
            {
                return NativeEntryCaptureStatus.Failed;
            }

            entry = new NativeClipboardEntry(formatId, formatName, NativeClipboardEntryKind.EnhMetaFile, bytes);
            return NativeEntryCaptureStatus.Captured;
        }

        if (formatId == CfBitmap)
        {
            try
            {
                using var bitmap = Image.FromHbitmap(handle);
                if (unchecked((long)bitmap.Width * bitmap.Height * 4L) > maxBytes * 4L && maxBytes < DefaultMaximumSnapshotBytes)
                {
                    return NativeEntryCaptureStatus.Failed;
                }

                using var ms = new MemoryStream();
                bitmap.Save(ms, ImageFormat.Png);
                if (ms.Length == 0 || ms.Length > maxBytes)
                {
                    return NativeEntryCaptureStatus.Failed;
                }

                var bytes = ms.ToArray();
                entry = new NativeClipboardEntry(formatId, formatName, NativeClipboardEntryKind.BitmapPng, bytes);
                return NativeEntryCaptureStatus.Captured;
            }
            catch (Exception exception) when (exception is ArgumentException or ExternalException or InvalidOperationException)
            {
                return NativeEntryCaptureStatus.Failed;
            }
        }

        if (formatId == CfPalette)
        {
            return NativeEntryCaptureStatus.Failed;
        }

        if (formatId == CfMetaFilePict)
        {
            var pictSize = GlobalSize(handle);
            if (pictSize < (UIntPtr)Marshal.SizeOf<NativeMetaFilePict>())
            {
                return NativeEntryCaptureStatus.Failed;
            }

            var lockedPict = GlobalLock(handle);
            if (lockedPict == IntPtr.Zero)
            {
                return NativeEntryCaptureStatus.Failed;
            }

            try
            {
                var pict = Marshal.PtrToStructure<NativeMetaFilePict>(lockedPict);
                if (pict.MetaFile == IntPtr.Zero)
                {
                    return NativeEntryCaptureStatus.Failed;
                }

                var wmfSize = GetMetaFileBitsEx(pict.MetaFile, 0, null);
                if (wmfSize == 0 || 12L + wmfSize > maxBytes)
                {
                    return NativeEntryCaptureStatus.Failed;
                }

                var wmfBits = new byte[wmfSize];
                if (GetMetaFileBitsEx(pict.MetaFile, wmfSize, wmfBits) != wmfSize)
                {
                    return NativeEntryCaptureStatus.Failed;
                }

                var packed = new byte[checked(12 + wmfBits.Length)];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(packed.AsSpan(0, 4), pict.Mm);
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(packed.AsSpan(4, 4), pict.XExt);
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(packed.AsSpan(8, 4), pict.YExt);
                Buffer.BlockCopy(wmfBits, 0, packed, 12, wmfBits.Length);

                entry = new NativeClipboardEntry(formatId, formatName, NativeClipboardEntryKind.MetaFilePict, packed);
                return NativeEntryCaptureStatus.Captured;
            }
            finally
            {
                _ = GlobalUnlock(handle);
            }
        }

        var hGlobalSize = GlobalSize(handle);
        if (hGlobalSize == UIntPtr.Zero || (ulong)hGlobalSize > (ulong)maxBytes || (ulong)hGlobalSize > int.MaxValue)
        {
            return NativeEntryCaptureStatus.Failed;
        }

        var rawSize = checked((int)hGlobalSize);
        var locked = GlobalLock(handle);
        if (locked == IntPtr.Zero)
        {
            return NativeEntryCaptureStatus.Failed;
        }

        try
        {
            var bytes = new byte[rawSize];
            Marshal.Copy(locked, bytes, 0, rawSize);
            entry = new NativeClipboardEntry(formatId, formatName, NativeClipboardEntryKind.HGlobal, bytes);
            return NativeEntryCaptureStatus.Captured;
        }
        finally
        {
            _ = GlobalUnlock(handle);
        }
    }

    /// <summary>Puts the snapshot back while the clipboard is still at <paramref name="expected"/> (0: no condition); false when somebody wrote past it.</summary>
    private static bool RestoreSnapshotOnce(ClipboardSnapshot snapshot, IntPtr ownerWindow, ref uint expected)
    {
        if (snapshot.IsEmpty)
        {
            return ReplaceNativeEntriesOnce([], ownerWindow, [], ref expected);
        }

        if (snapshot.NativeEntries is { Count: > 0 } nativeEntries)
        {
            return ReplaceNativeEntriesOnce(nativeEntries, ownerWindow, TransientMarkerFormats, ref expected);
        }

        lock (ProcessClipboardGate)
        {
            var data = BuildMarkedRestoreDataObject(snapshot.Data!);

            // AN OBJECT-INTERFACE SNAPSHOT is put back by Windows' own object write, which cannot run inside our
            // open clipboard: asked immediately before it, which leaves the inside of that one call (#555).
            if (expected != 0 && GetClipboardSequenceNumber() != expected)
            {
                return false;
            }

            Clipboard.SetDataObject(data, copy: true, retryTimes: 0, retryDelay: 0);
            return true;
        }
    }

    private static DataObject BuildMarkedRestoreDataObject(DataObject source)
    {
        var copy = new DataObject();
        foreach (var format in source.GetFormats(autoConvert: false) ?? [])
        {
            if (string.IsNullOrWhiteSpace(format) || IsTransientMarkerFormat(format))
            {
                continue;
            }

            var value = ((System.Windows.Forms.IDataObject)source).GetData(format, autoConvert: false);
            if (value is not null)
            {
                copy.SetData(format, autoConvert: false, CloneClipboardValue(value) ?? value);
            }
        }

        AttachTransientMarkers(copy, excludeFromClipboardHistory: true);
        return copy;
    }

    private static void AttachTransientMarkers(DataObject data, bool excludeFromClipboardHistory = true)
    {
        // Always prevent Cloud Clipboard sync of temporary paste payloads even when local Win+V history
        // recording is explicitly allowed by the user.
        data.SetData(CanUploadToCloudClipboardFormatName, autoConvert: false, new MemoryStream([0, 0, 0, 0]));
        if (!excludeFromClipboardHistory)
        {
            return;
        }

        // Zero DWORDs signal to Windows Clipboard History (Win+V) and clipboard monitors to exclude
        // temporary paste transfers and restored snapshots from recording duplicate history entries.
        data.SetData(ExcludeMonitorFormatName, autoConvert: false, new MemoryStream([0, 0, 0, 0]));
        data.SetData(CanIncludeInClipboardHistoryFormatName, autoConvert: false, new MemoryStream([0, 0, 0, 0]));
    }

    /// <summary>Empties the clipboard and puts these entries and markers on it, inside one open clipboard; false, and nothing touched, when it moved past <paramref name="expected"/> (0: no condition).</summary>
    /// <remarks>
    /// ASKED WITH THE CLIPBOARD OPEN (#555): nobody can write between the answer and the empty. A try that fails
    /// after emptying leaves <paramref name="expected"/> at what it left, so the next try is still conditional.
    /// </remarks>
    private static bool ReplaceNativeEntriesOnce(
        IReadOnlyList<NativeClipboardEntry> entries,
        IntPtr ownerWindow,
        IReadOnlyCollection<string> markers,
        ref uint expected)
    {
        var prepared = PrepareNativeHandles(entries, markers);
        var emptied = false;
        try
        {
            lock (ProcessClipboardGate)
            {
                if (!OpenClipboard(ownerWindow))
                {
                    Marshal.ThrowExceptionForHR(ClipboardOpenErrorHr);
                }

                try
                {
                    if (expected != 0 && GetClipboardSequenceNumber() != expected)
                    {
                        return false;
                    }

                    if (!EmptyClipboard())
                    {
                        Marshal.ThrowExceptionForHR(ClipboardEmptyErrorHr);
                    }

                    emptied = true;
                    for (var i = 0; i < prepared.Length; i++)
                    {
                        var item = prepared[i];
                        if (SetClipboardData(item.FormatId, item.Handle) == IntPtr.Zero)
                        {
                            Marshal.ThrowExceptionForHR(ClipboardSetErrorHr);
                        }

                        // SetClipboardData succeeded: Windows now owns the handle.
                        prepared[i] = item with { Handle = IntPtr.Zero };
                    }
                }
                finally
                {
                    _ = CloseClipboard();
                }
            }

            return true;
        }
        catch (ExternalException) when (emptied && expected != 0 && GetClipboardOwner() == ownerWindow)
        {
            expected = GetClipboardSequenceNumber();
            throw;
        }
        finally
        {
            FreePreparedHandles(prepared);
        }
    }

    private static PreparedNativeHandle[] PrepareNativeHandles(
        IReadOnlyList<NativeClipboardEntry> entries,
        IReadOnlyCollection<string> markers)
    {
        var prepared = new List<PreparedNativeHandle>(entries.Count + markers.Count);
        var presentNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var formatId = entry.FormatId;
                if (entry.FormatName is not null)
                {
                    presentNames.Add(entry.FormatName);
                    formatId = RegisterClipboardFormat(entry.FormatName);
                    if (formatId == 0)
                    {
                        throw new InvalidOperationException("Failed to register clipboard format during restore.");
                    }
                }

                var handle = AllocateNativeHandle(entry);
                prepared.Add(new PreparedNativeHandle(formatId, entry.Kind, handle));
            }

            foreach (var markerName in markers)
            {
                if (presentNames.Contains(markerName))
                {
                    continue;
                }

                var markerFormatId = RegisterClipboardFormat(markerName);
                if (markerFormatId == 0)
                {
                    continue;
                }

                var markerHandle = AllocateNativeHandle(new NativeClipboardEntry(
                    markerFormatId,
                    markerName,
                    NativeClipboardEntryKind.HGlobal,
                    [0, 0, 0, 0]));
                prepared.Add(new PreparedNativeHandle(markerFormatId, NativeClipboardEntryKind.HGlobal, markerHandle));
            }

            return prepared.ToArray();
        }
        catch
        {
            FreePreparedHandles(prepared.ToArray());
            throw;
        }
    }

    private static IntPtr AllocateNativeHandle(NativeClipboardEntry entry)
    {
        switch (entry.Kind)
        {
            case NativeClipboardEntryKind.EnhMetaFile:
            {
                var emf = SetEnhMetaFileBits((uint)entry.Bytes.Length, entry.Bytes);
                if (emf == IntPtr.Zero)
                {
                    throw new InvalidOperationException("Failed to reconstruct clipboard enhanced metafile.");
                }

                return emf;
            }
            case NativeClipboardEntryKind.BitmapPng:
            {
                using var ms = new MemoryStream(entry.Bytes, writable: false);
                using var bitmap = new Bitmap(ms);
                var hBmp = bitmap.GetHbitmap();
                if (hBmp == IntPtr.Zero)
                {
                    throw new InvalidOperationException("Failed to reconstruct clipboard bitmap.");
                }

                return hBmp;
            }
            case NativeClipboardEntryKind.MetaFilePict:
            {
                if (entry.Bytes.Length < 13)
                {
                    throw new InvalidOperationException("Invalid clipboard metafile picture payload.");
                }

                var wmfBytes = entry.Bytes.AsSpan(12).ToArray();
                var hMetaFile = SetMetaFileBitsEx((uint)wmfBytes.Length, wmfBytes);
                if (hMetaFile == IntPtr.Zero)
                {
                    throw new InvalidOperationException("Failed to reconstruct clipboard metafile.");
                }

                var hGlobal = GlobalAlloc(GmemMoveable, (UIntPtr)Marshal.SizeOf<NativeMetaFilePict>());
                if (hGlobal == IntPtr.Zero)
                {
                    _ = DeleteMetaFile(hMetaFile);
                    throw new InvalidOperationException("Failed to allocate clipboard metafile picture handle.");
                }

                var locked = GlobalLock(hGlobal);
                if (locked == IntPtr.Zero)
                {
                    _ = GlobalFree(hGlobal);
                    _ = DeleteMetaFile(hMetaFile);
                    throw new InvalidOperationException("Failed to lock clipboard metafile picture handle.");
                }

                try
                {
                    var pict = new NativeMetaFilePict
                    {
                        Mm = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(entry.Bytes.AsSpan(0, 4)),
                        XExt = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(entry.Bytes.AsSpan(4, 4)),
                        YExt = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(entry.Bytes.AsSpan(8, 4)),
                        MetaFile = hMetaFile,
                    };
                    Marshal.StructureToPtr(pict, locked, fDeleteOld: false);
                }
                finally
                {
                    _ = GlobalUnlock(hGlobal);
                }

                return hGlobal;
            }
            default:
            {
                var size = Math.Max(1, entry.Bytes.Length);
                var hMem = GlobalAlloc(GmemMoveable, (UIntPtr)size);
                if (hMem == IntPtr.Zero)
                {
                    throw new InvalidOperationException("Failed to allocate global clipboard memory.");
                }

                var locked = GlobalLock(hMem);
                if (locked == IntPtr.Zero)
                {
                    _ = GlobalFree(hMem);
                    throw new InvalidOperationException("Failed to lock allocated clipboard memory.");
                }

                try
                {
                    if (entry.Bytes.Length > 0)
                    {
                        Marshal.Copy(entry.Bytes, 0, locked, entry.Bytes.Length);
                    }
                    else
                    {
                        Marshal.WriteByte(locked, 0);
                    }
                }
                finally
                {
                    _ = GlobalUnlock(hMem);
                }

                return hMem;
            }
        }
    }

    private static void FreePreparedHandles(PreparedNativeHandle[] prepared)
    {
        foreach (var item in prepared)
        {
            if (item.Handle == IntPtr.Zero)
            {
                continue;
            }

            switch (item.Kind)
            {
                case NativeClipboardEntryKind.EnhMetaFile:
                    _ = DeleteEnhMetaFile(item.Handle);
                    break;
                case NativeClipboardEntryKind.BitmapPng:
                    _ = DeleteObject(item.Handle);
                    break;
                case NativeClipboardEntryKind.MetaFilePict:
                {
                    var locked = GlobalLock(item.Handle);
                    if (locked != IntPtr.Zero)
                    {
                        try
                        {
                            var pict = Marshal.PtrToStructure<NativeMetaFilePict>(locked);
                            if (pict.MetaFile != IntPtr.Zero)
                            {
                                _ = DeleteMetaFile(pict.MetaFile);
                            }
                        }
                        finally
                        {
                            _ = GlobalUnlock(item.Handle);
                        }
                    }

                    _ = GlobalFree(item.Handle);
                    break;
                }
                default:
                    _ = GlobalFree(item.Handle);
                    break;
            }
        }
    }

    /// <summary>
    /// Fail-closed IDataObject snapshot helper (omits only explicit OLE wrapper bookkeeping formats).
    /// Fails with null or rethrows ExternalException whenever any user format cannot be captured whole.
    /// </summary>
    internal static ClipboardSnapshot? TrySnapshotDataObject(
        System.Windows.Forms.IDataObject? source,
        int maximumBytes = DefaultMaximumSnapshotBytes)
    {
        if (source is null)
        {
            return new ClipboardSnapshot(IsEmpty: true, Data: null);
        }

        var formats = source.GetFormats(autoConvert: false);
        if (formats is null || formats.Length == 0)
        {
            return new ClipboardSnapshot(IsEmpty: true, Data: null);
        }

        var copy = new DataObject();
        var copiedFormats = 0;
        long remainingBudget = Math.Max(0, maximumBytes);

        foreach (var format in formats)
        {
            if (string.IsNullOrWhiteSpace(format) || IsOleWrapperFormat(format) || IsTransientMarkerFormat(format) ||
                IsDisplayOnlyFormat(format))
            {
                continue;
            }

            try
            {
                var value = source.GetData(format, autoConvert: false);
                long usedBytes = 0;
                var cloned = value is null
                    ? null
                    : CloneClipboardValue(value, remainingBudget, out usedBytes);
                if (cloned is null)
                {
                    return null;
                }

                remainingBudget -= usedBytes;
                if (remainingBudget < 0)
                {
                    return null;
                }

                copy.SetData(format, autoConvert: false, cloned);
                copiedFormats++;
            }
            catch (ExternalException)
            {
                throw;
            }
            catch (Exception exception) when (IsClipboardFormatReadFailure(exception))
            {
                return null;
            }
        }

        if (copiedFormats > 0)
        {
            return new ClipboardSnapshot(IsEmpty: false, Data: copy);
        }

        // As in the native reading: only drawing hints is not an empty clipboard (#646).
        return Array.Exists(formats, IsDisplayOnlyFormat) ? null : new ClipboardSnapshot(IsEmpty: true, Data: null);
    }

    private static bool IsClipboardFormatReadFailure(Exception exception) =>
        exception is ExternalException or ThreadStateException or InvalidOperationException or
            ArgumentException or NotSupportedException or InvalidCastException or
            SerializationException or IOException;

    /// <summary>The whole of a seekable stream, from its start, with its position put back; null for a stream whose whole contents cannot be read without consuming it, exceeds <paramref name="maxBytes"/>, or that fails to read.</summary>
    /// <remarks>
    /// A SNAPSHOT IS THE WHOLE VALUE OR NOTHING. A stream copied from where it happened to stand
    /// lost its prefix, and a stream that cannot seek is consumed by the copy - the clipboard would
    /// then hold less than it did. Both answer null, and a null refuses the snapshot, so nothing that
    /// borrows the clipboard proceeds against a clipboard it could not put back whole.
    /// </remarks>
    internal static MemoryStream? CloneStream(Stream stream, long maxBytes = DefaultMaximumSnapshotBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanSeek || maxBytes < 0)
        {
            return null;
        }

        var originalPosition = stream.Position;
        MemoryStream? copy = null;
        try
        {
            if (stream.Length > maxBytes)
            {
                return null;
            }

            stream.Position = 0;
            copy = new MemoryStream((int)Math.Min(stream.Length, 81920));
            var buffer = new byte[16384];
            long total = 0;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    copy = null;
                    break;
                }

                copy.Write(buffer, 0, read);
            }

            if (copy is not null)
            {
                copy.Position = 0;
            }
        }
        catch (Exception exception) when (exception is IOException or NotSupportedException or ObjectDisposedException or UnauthorizedAccessException)
        {
            copy = null;
        }

        // THE COPY COUNTS ONLY WITH THE SOURCE PUT BACK. A copy that read everything and then could
        // not return the stream to where it stood has changed the clipboard's value; that is a
        // refusal too, not a success with a note.
        try
        {
            stream.Position = originalPosition;
        }
        catch (Exception exception) when (exception is IOException or NotSupportedException or ObjectDisposedException)
        {
            copy = null;
        }

        return copy;
    }

    internal static object? CloneClipboardValue(object value) =>
        CloneClipboardValue(value, DefaultMaximumSnapshotBytes, out _);

    internal static object? CloneClipboardValue(object value, long maxBytes, out long byteCount)
    {
        byteCount = 0;
        if (maxBytes < 0)
        {
            return null;
        }

        switch (value)
        {
            case byte[] bytes:
                if (bytes.LongLength > maxBytes)
                {
                    return null;
                }

                byteCount = bytes.LongLength;
                return bytes.ToArray();
            case MemoryStream memory:
                if (memory.Length > maxBytes)
                {
                    return null;
                }

                byteCount = memory.Length;
                return new MemoryStream(memory.ToArray(), writable: false);
            case Stream stream:
            {
                var clonedStream = CloneStream(stream, maxBytes);
                if (clonedStream is null)
                {
                    return null;
                }

                byteCount = clonedStream.Length;
                return clonedStream;
            }
            case Bitmap bitmap:
            {
                var estimated = unchecked((long)bitmap.Width * bitmap.Height * 4L);
                if (estimated > maxBytes)
                {
                    return null;
                }

                byteCount = Math.Max(0L, estimated);
                return bitmap.Clone();
            }
            case StringCollection strings:
            {
                long size = 0;
                var clone = new StringCollection();
                foreach (var entry in strings)
                {
                    size += (long)(entry?.Length ?? 0) * sizeof(char);
                    if (size > maxBytes)
                    {
                        return null;
                    }

                    clone.Add(entry);
                }

                byteCount = size;
                return clone;
            }
            case string[] stringArray:
            {
                long size = 0;
                foreach (var entry in stringArray)
                {
                    size += (long)(entry?.Length ?? 0) * sizeof(char);
                    if (size > maxBytes)
                    {
                        return null;
                    }
                }

                byteCount = size;
                return (string[])stringArray.Clone();
            }
            case string text:
            {
                var size = (long)text.Length * sizeof(char);
                if (size > maxBytes)
                {
                    return null;
                }

                byteCount = size;
                return text;
            }
            case ICloneable cloneable:
                return cloneable.Clone();
            case char or bool or byte or sbyte or short or ushort or int or uint or
                long or ulong or float or double or decimal or DateTime or DateTimeOffset or
                TimeSpan or Guid:
                byteCount = 16;
                return byteCount <= maxBytes ? value : null;
            default:
                return null;
        }
    }

    /// <summary>Puts a snapshot back with no guard at all: for the tests' own desk-clipboard guard, which restores what it took whatever happened since. Every restore the app makes goes through the guarded give-back instead.</summary>
    internal static bool TryRestoreClipboard(ClipboardSnapshot snapshot)
    {
        try
        {
            using var owner = snapshot.IsEmpty || snapshot.NativeEntries is { Count: > 0 }
                ? new ClipboardMessageWindow()
                : null;
            WithPumpingRetry(() =>
            {
                var unconditional = 0u;
                _ = RestoreSnapshotOnce(snapshot, owner?.Handle ?? IntPtr.Zero, ref unconditional);
            });

            return true;
        }
        catch (Exception exception) when (
            exception is ExternalException or ThreadStateException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    internal enum NativeClipboardEntryKind
    {
        HGlobal,
        EnhMetaFile,
        BitmapPng,
        MetaFilePict,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMetaFilePict
    {
        public int Mm;
        public int XExt;
        public int YExt;
        public IntPtr MetaFile;
    }

    internal sealed record NativeClipboardEntry(
        uint FormatId,
        string? FormatName,
        NativeClipboardEntryKind Kind,
        byte[] Bytes);

    private struct PreparedNativeHandle(uint formatId, NativeClipboardEntryKind kind, IntPtr handle)
    {
        public uint FormatId { get; } = formatId;
        public NativeClipboardEntryKind Kind { get; } = kind;
        public IntPtr Handle { get; set; } = handle;
    }

    internal sealed record ClipboardSnapshot(
        bool IsEmpty,
        DataObject? Data,
        IReadOnlyList<NativeClipboardEntry>? NativeEntries = null);
}
