using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using EnviousWispr.Core.NoteApps;

namespace EnviousWispr.Pipeline.NoteApps;

/// <summary>The few things we ask of OneNote's desktop program. Ref: #842.</summary>
internal interface IOneNoteApp : IDisposable
{
    /// <summary>The XML of what is under <paramref name="startId"/>; "" is every open notebook.</summary>
    string Hierarchy(string startId, int scope);

    string Page(string pageId);

    string NewPage(string sectionId);

    void UpdatePage(string xml);

    /// <summary>Puts a page in its notebook's recycle bin.</summary>
    void DeletePage(string pageId);

    /// <summary>OneNote's own link to a page.</summary>
    string Link(string pageId);

    void Show(string pageId);

    /// <summary>Opens a notebook's folder and gives its id. Only the test switch asks for this.</summary>
    string OpenNotebook(string folder);
}

internal static class OneNoteScope
{
    public const int Sections = 3;
    public const int Pages = 4;
}

/// <summary>
/// Every call to OneNote, one at a time on one thread of its own, never the screen's. The program's object is made for
/// each piece of work and released on the same thread afterwards, so a hidden OneNote does not stay behind.
/// </summary>
/// <remarks>
/// Nobody waits longer than <see cref="Limit"/>. Work still waiting by then is never started. A call that OneNote does
/// not come back from keeps this thread, which is a background thread: it never holds up closing the app.
/// </remarks>
internal sealed class OneNoteLane(Func<IOneNoteApp> create, TimeProvider time)
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly BlockingCollection<Action> _work = [];
    private readonly object _sync = new();
    private Thread? _thread;

    public Task<T> RunAsync<T>(Func<IOneNoteApp, T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = time.GetTimestamp();
        _work.Add(() =>
        {
            if (time.GetElapsedTime(asked) >= Limit)
            {
                done.SetException(new TimeoutException());
                return;
            }

            try
            {
                using var app = create();
                var value = work(app);
                done.SetResult(value);
            }
            catch (Exception exception)
            {
                done.TrySetException(exception);
            }
        });
        lock (_sync)
        {
            if (_thread is null)
            {
                _thread = new Thread(Serve) { IsBackground = true, Name = "OneNote" };
                _thread.SetApartmentState(ApartmentState.MTA);
                _thread.Start();
            }
        }

        return NoteResults.Observed(done.Task);
    }

    private void Serve()
    {
        foreach (var next in _work.GetConsumingEnumerable())
        {
            next();
        }
    }
}

/// <summary>What a failed call to OneNote means. Only the number is read: its message can carry a name or a path.</summary>
internal static class OneNoteErrors
{
    /// <param name="MayHaveHappened">The answer was lost, so a change may have been made all the same.</param>
    public static (NoteSendReason Reason, bool MayHaveHappened) Of(Exception exception) => (uint)exception.HResult switch
    {
        // Not installed, or an Office without this version of the interface.
        0x80040154 or 0x800401F3 or 0x80004002 or 0x8002801D => (NoteSendReason.AppMissing, false),
        // Would not start, or busy (it is showing a message).
        0x80080005 or 0x80010001 or 0x8001010A => (NoteSendReason.TimedOut, false),
        // The connection broke in the middle of a call.
        0x800706BA or 0x800706BE or 0x800706BF or 0x80010108 or 0x80010105 => (NoteSendReason.TimedOut, true),
        0x8004200B or 0x8004200C => (NoteSendReason.PlaceReadOnly, false),
        0x8004201B => (NoteSendReason.NoteLocked, false),
        _ => (exception is TimeoutException ? NoteSendReason.TimedOut : NoteSendReason.WriteFailed, false),
    };
}

/// <summary>OneNote itself, through its programming interface.</summary>
internal sealed class WindowsOneNoteApp : IOneNoteApp
{
    private const string ProgramId = "OneNote.Application";
    private const int Schema2013 = 2;
    private const int BlankPageWithTitle = 1;
    private const int CreateNothing = 0;

    private readonly IOneNoteCom _com;

    private WindowsOneNoteApp(IOneNoteCom com) => _com = com;

    /// <summary>Read from the registry: nothing is started.</summary>
    public static bool IsInstalled => Type.GetTypeFromProgID(ProgramId) is not null;

    public static IOneNoteApp Create()
    {
        var type = Type.GetTypeFromProgID(ProgramId, throwOnError: true)!;
        var instance = Activator.CreateInstance(type)!;
        try
        {
            return new WindowsOneNoteApp((IOneNoteCom)instance);
        }
        catch (InvalidCastException)
        {
            _ = Marshal.FinalReleaseComObject(instance);
            throw;
        }
    }

    public string Hierarchy(string startId, int scope)
    {
        _com.GetHierarchy(startId, scope, out var xml, Schema2013);
        return xml;
    }

    public string Page(string pageId)
    {
        _com.GetPageContent(pageId, out var xml, 0, Schema2013);
        return xml;
    }

    public string NewPage(string sectionId)
    {
        _com.CreateNewPage(sectionId, out var pageId, BlankPageWithTitle);
        return pageId;
    }

    // No expected time: OneNote's own check is not reliable, so the caller compares the text just before.
    public void UpdatePage(string xml) => _com.UpdatePageContent(xml, DateTime.MinValue, Schema2013, false);

    public void DeletePage(string pageId) => _com.DeleteHierarchy(pageId, DateTime.MinValue, false);

    public string Link(string pageId)
    {
        _com.GetHyperlinkToObject(pageId, string.Empty, out var link);
        return link;
    }

    public void Show(string pageId)
    {
        // Asked from the app the person just clicked in, so OneNote may come to the front.
        _ = AllowSetForegroundWindow(-1);
        _com.NavigateTo(pageId, string.Empty, false);
    }

    public string OpenNotebook(string folder)
    {
        _com.OpenHierarchy(folder, string.Empty, out var id, CreateNothing);
        return id;
    }

    public void Dispose() => _ = Marshal.FinalReleaseComObject(_com);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}

/// <summary>
/// OneNote's <c>IApplication</c>, declared by hand: the usual late-bound call fails from a 64-bit program, and no
/// Office library is shipped. The ORDER is the contract: a method in the wrong place calls a different one. Each
/// <c>_VtblGapN_M</c> stands for M methods we do not use. A test pins the order.
/// </summary>
[ComImport, Guid("452AC71A-B655-4967-A208-A4CC39DD7949"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IOneNoteCom
{
    void GetHierarchy(
        [MarshalAs(UnmanagedType.BStr)] string startId,
        int scope,
        [MarshalAs(UnmanagedType.BStr)] out string xml,
        int schema);

    void _VtblGap1_1();

    void OpenHierarchy(
        [MarshalAs(UnmanagedType.BStr)] string path,
        [MarshalAs(UnmanagedType.BStr)] string relativeTo,
        [MarshalAs(UnmanagedType.BStr)] out string id,
        int createIfMissing);

    void DeleteHierarchy(
        [MarshalAs(UnmanagedType.BStr)] string id,
        DateTime expectedLastModified,
        [MarshalAs(UnmanagedType.VariantBool)] bool deletePermanently);

    void CreateNewPage(
        [MarshalAs(UnmanagedType.BStr)] string sectionId,
        [MarshalAs(UnmanagedType.BStr)] out string pageId,
        int style);

    void _VtblGap2_2();

    void GetPageContent(
        [MarshalAs(UnmanagedType.BStr)] string pageId,
        [MarshalAs(UnmanagedType.BStr)] out string xml,
        int pageInfo,
        int schema);

    void UpdatePageContent(
        [MarshalAs(UnmanagedType.BStr)] string xml,
        DateTime expectedLastModified,
        int schema,
        [MarshalAs(UnmanagedType.VariantBool)] bool force);

    void _VtblGap3_2();

    void NavigateTo(
        [MarshalAs(UnmanagedType.BStr)] string pageId,
        [MarshalAs(UnmanagedType.BStr)] string objectId,
        [MarshalAs(UnmanagedType.VariantBool)] bool newWindow);

    void _VtblGap4_3();

    void GetHyperlinkToObject(
        [MarshalAs(UnmanagedType.BStr)] string id,
        [MarshalAs(UnmanagedType.BStr)] string objectId,
        [MarshalAs(UnmanagedType.BStr)] out string link);
}

#if DEBUG
/// <summary>
/// The test switch: every call stays inside one test notebook. When that notebook cannot be opened, every call is
/// refused, so a screen run can never reach a person's own notebooks.
/// </summary>
internal sealed class TestNotebookOneNoteApp(IOneNoteApp inner, string folder) : IOneNoteApp
{
    private string? _notebook;

    private string Notebook => _notebook ??=
        Directory.Exists(folder) && inner.OpenNotebook(folder) is { Length: > 0 } id
            ? id
            : throw new InvalidOperationException("The test notebook cannot be opened.");

    public string Hierarchy(string startId, int scope) =>
        inner.Hierarchy(startId.Length == 0 ? Notebook : Inside(startId), scope);

    public string Page(string pageId) => inner.Page(Inside(pageId));

    public string NewPage(string sectionId) => inner.NewPage(Inside(sectionId));

    public void UpdatePage(string xml)
    {
        _ = Notebook;
        inner.UpdatePage(xml);
    }

    public void DeletePage(string pageId) => inner.DeletePage(Inside(pageId));

    public string Link(string pageId) => inner.Link(Inside(pageId));

    public void Show(string pageId) => inner.Show(Inside(pageId));

    public string OpenNotebook(string path) => Notebook;

    public void Dispose() => inner.Dispose();

    // An id the caller has came from a listing rooted in the test notebook; nothing is asked before it is open.
    private string Inside(string id)
    {
        _ = Notebook;
        return id;
    }
}
#endif
