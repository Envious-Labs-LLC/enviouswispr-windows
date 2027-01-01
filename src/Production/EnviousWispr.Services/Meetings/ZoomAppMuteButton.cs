using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Accessibility;
using EnviousWispr.Core.Meetings;

namespace EnviousWispr.Services.Meetings;

/// <summary>One element of a window's tree in the older accessibility interface (MSAA).</summary>
internal interface IZoomElement
{
    string Name { get; }

    int Role { get; }

    int State { get; }

    /// <summary>Null when some child could not be read.</summary>
    IReadOnlyList<IZoomElement>? Children();
}

/// <summary>The windows of the Zoom app, as the mute reader needs them.</summary>
internal interface IZoomWindows
{
    /// <summary>
    /// The meeting toolbar and video tile windows that are shown, not minimized and answering. No other window of
    /// Zoom is ever walked: walking them all costs Zoom about half a second of processor time.
    /// </summary>
    IReadOnlyList<IntPtr> Shown();

    bool IsShown(IntPtr window);

    IZoomElement? Root(IntPtr window);
}

/// <summary>
/// Reads the user's own mute state in the Zoom desktop app. Zoom's meeting window gives UI Automation no
/// buttons (seen on Zoom Workplace 7.2.5), but answers the older interface with its toolbar button and the
/// user's own video tile. A wrong "muted" silences someone who is talking, so "muted" needs an element on
/// screen, read again on every call, from a search that saw the whole toolbar and tiles; anything unclear answers
/// <see cref="CallSelfMuteState.Unknown"/>. Anyone can put "(me)" in their own name, so a tile says "muted" only
/// after it has shown "unmuted" beside the visible "unmuted" button, which a muted participant's tile never does.
/// Nothing read from Zoom leaves this class but that state.
/// </summary>
internal sealed partial class ZoomAppMuteButton(IZoomWindows windows, TimeProvider? timeProvider = null)
{
    private const int PushButtonRole = 43;
    private const int InvisibleOrOffScreen = 0x8000 | 0x10000;
    // Only a guard against a tree with no end; the caller's time limit is what bounds a search.
    private const int MaxDepth = 12;
    private const int MaxElementsPerWindow = 2000;
    private const int MaxOwnLabels = 16;

    // A new toolbar or a second window is noticed within this long; a search that found nothing is repeated sooner.
    private static readonly TimeSpan SearchAgain = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SearchAgainWhenEmpty = TimeSpan.FromSeconds(1);

    // Zoom's own words, from the translation files of its Windows app (7.2.5). They are matched, never shown, so
    // the dash in the Swedish ones is written as an escape.
    private static readonly Words[] ZoomWords =
    [
        new("en", "Mute, currently unmuted", "Unmute, currently muted", "Computer audio muted", "Computer audio unmuted", "me"),
        new("de", "Ton aus, zurzeit Stummschaltung aufgehoben", "Ton ein, zurzeit stummgeschaltet", "Bei Computeraudio Stummschaltung aktiviert", "Bei Computeraudio Stummschaltung deaktiviert", "ich"),
        new("es", "Silenciar, actualmente se ha reactivado el audio", "Reactivar audio, actualmente silenciado", "Audio de la computadora silenciado", "Audio de la computadora no silenciado", "yo"),
        new("fr", "Couper le son, son actuellement rétabli", "Rétablir le son, son actuellement coupé", "Ordinateur mis en sourdine", "Son de l'ordinateur rétabli", "moi"),
        new("id", "Bisukan, sedang dibunyikan", "Bunyikan, sedang dibisukan", "Audio komputer dibisukan", "Audio komputer dibunyikan", "saya"),
        new("it", "Disattiva audio, attualmente attivato", "Attiva audio, attualmente disattivato", "Audio computer disattivato", "Audio computer attivato", "io"),
        new("ja", "ミュート、現在ミュート解除中", "ミュート解除、現在ミュート中", "ミュートされたコンピュータオーディオ", "ミュート解除されたコンピュータオーディオ", "自分"),
        new("ko", "음소거, 현재 음소거 해제됨", "음소거 해제, 현재 음소거됨", "컴퓨터 오디오 음소거됨", "컴퓨터 오디오 음소거 해제됨", "나"),
        new("nl", "Dempen, momenteel niet gedempt", "Dempen opheffen, momenteel gedempt", "Computeraudio gedempt", "Computeraudio ingeschakeld", "mezelf"),
        new("pl", "Wycisz, tymczasowo wyłączono wyciszenie", "Wyłącz wyciszenie, tymczasowo wyciszono", "Dźwięk z komputera wyciszony", "Wyciszenie dźwięku z komputera wyłączone", "ja"),
        new("pt", "Desativar som, som ativado no momento", "Ativar som, som desativado no momento", "Áudio do computador desativado", "Áudio do computador ativado", "eu"),
        new("ru", "Выключить звук, сейчас включен", "Включить звук, сейчас отключен", "Звук компьютера выключен", "Звук компьютера включен", "я"),
        new("sv", "Inaktivera mikrofonen \u2013 mikrofonen är för närvarande aktiverad", "Aktivera mikrofonen \u2013 mikrofonen är för närvarande inaktiverad", "Datorljudet inaktiverades", "Datorljudet aktiverades", "mig"),
        new("tr", "Sesi kapat, şu anda sesi açık", "Sesi aç, şu anda sesi kapalı", "Bilgisayar sesi kapatıldı", "Bilgisayar sesi açıldı", "ben"),
        new("vi", "Tắt tiếng, hiện đang bỏ tắt tiếng", "Bỏ tắt tiếng, hiện đang tắt tiếng", "Âm thanh máy tính bị tắt", "Âm thanh máy tính được hủy tắt tiếng", "tôi"),
        new("zh-CN", "静音，当前已解除静音", "解除静音，当前已静音", "电脑音频静音", "电脑音频开启", "我"),
        new("zh-TW", "靜音，目前已解除靜音", "解除靜音，目前已靜音", "電腦音訊靜音", "電腦音訊開啟", "我"),
    ];

    // The labels, up to the mute state, of the tiles proven to be the user's own.
    private readonly HashSet<string> _ownTiles = new(StringComparer.Ordinal);
    private List<Place> _kept = [];
    private long? _searchedAt;

    /// <summary>The words of one of Zoom's languages: the two button states, the two tile states and "me".</summary>
    internal sealed record Words(
        string Language,
        string ButtonUnmuted,
        string ButtonMuted,
        string TileMuted,
        string TileUnmuted,
        string Me);

    internal static IReadOnlyList<Words> Languages => ZoomWords;

    private enum Kind
    {
        Button,
        OwnTile,
    }

    private sealed record Place(IntPtr Window, int[] Path, Kind Kind);

    private sealed record Seen(Kind Kind, bool Muted, bool OnScreen, string Who);

    /// <summary>
    /// Called by one thread at a time. The places found before are read first and answer for themselves. A repeat
    /// search for new ones stops at <paramref name="repeatBy"/> and then changes nothing. With nothing to answer
    /// from, the search may run until <paramref name="searchBy"/>, for a meeting too large for one read.
    /// </summary>
    public CallSelfMuteState Read(CancellationToken repeatBy, CancellationToken searchBy = default)
    {
        var seen = new List<Seen>();
        foreach (var place in _kept)
        {
            if (!windows.IsShown(place.Window))
            {
                continue;
            }

            if (Follow(place) is not { } element ||
                Judge(element) is not { } judged ||
                judged.Kind != place.Kind)
            {
                // The place now holds something else: look again, and say nothing this time.
                _kept = [];
                _ = Search(searchBy);
                return CallSelfMuteState.Unknown;
            }

            seen.Add(judged);
        }

        var answer = Answer(seen, complete: true);
        var due = answer == CallSelfMuteState.Unknown ? SearchAgainWhenEmpty : SearchAgain;
        if (_searchedAt is { } searchedAt && Time.GetElapsedTime(searchedAt) < due)
        {
            return answer;
        }

        if (answer == CallSelfMuteState.Unknown)
        {
            return Search(searchBy).State;
        }

        var (state, complete, sawUnmuted) = Search(repeatBy);
        if (complete)
        {
            return state;
        }

        // Cut off: the places kept still stand, unless what it did see speaks against "muted". Then they are dropped,
        // so that only a search that sees everything may say "muted" again.
        if (answer == CallSelfMuteState.Muted && sawUnmuted)
        {
            _kept = [];
            return CallSelfMuteState.Unknown;
        }

        return answer;
    }

    private TimeProvider Time { get; } = timeProvider ?? TimeProvider.System;

    // Only a search that saw everything replaces the places kept.
    private (CallSelfMuteState State, bool Complete, bool SawUnmuted) Search(CancellationToken cancellationToken)
    {
        _searchedAt = Time.GetTimestamp();
        var found = new List<Place>();
        var seen = new List<Seen>();
        var complete = true;
        foreach (var window in windows.Shown())
        {
            if (windows.Root(window) is not { } root)
            {
                complete = false;
                continue;
            }

            var pending = new Stack<(IZoomElement Element, int[] Path)>();
            pending.Push((root, []));
            var visited = 0;
            while (pending.Count > 0 && visited < MaxElementsPerWindow)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    // Half a search could miss the element that disagrees.
                    return (CallSelfMuteState.Unknown, false, seen.Any(entry => !entry.Muted));
                }

                var (element, path) = pending.Pop();
                visited++;
                if (Judge(element) is { } judged)
                {
                    found.Add(new Place(window, path, judged.Kind));
                    seen.Add(judged);
                }

                var children = element.Children();
                if (children is null)
                {
                    complete = false;
                    continue;
                }

                if (path.Length >= MaxDepth)
                {
                    complete &= children.Count == 0;
                    continue;
                }

                for (var index = children.Count - 1; index >= 0; index--)
                {
                    pending.Push((children[index], [.. path, index]));
                }
            }

            complete &= pending.Count == 0;
        }

        // A search that was cut off may have missed the element that disagrees: it can only say "unmuted".
        if (!complete)
        {
            var partial = Answer(seen, complete: false);
            return (
                partial == CallSelfMuteState.Unmuted ? partial : CallSelfMuteState.Unknown,
                false,
                seen.Any(entry => !entry.Muted));
        }

        _kept = found;
        return (Answer(seen, complete: true), true, seen.Any(entry => !entry.Muted));
    }

    // Any element may say "unmuted"; only one on screen may say "muted", and a tile only when it is proven the
    // user's own; both at once is no answer.
    private CallSelfMuteState Answer(List<Seen> seen, bool complete)
    {
        var buttons = seen.Where(entry => entry.Kind == Kind.Button && entry.OnScreen)
            .Select(entry => entry.Muted)
            .Distinct()
            .ToList();
        if (buttons is [false])
        {
            foreach (var tile in seen.Where(entry => entry.Kind == Kind.OwnTile && entry.OnScreen))
            {
                if (tile.Muted)
                {
                    _ownTiles.Remove(tile.Who);
                }
                else if (complete && _ownTiles.Count < MaxOwnLabels)
                {
                    _ownTiles.Add(tile.Who);
                }
            }
        }

        var muted = seen.Any(entry => entry.Muted && entry.OnScreen);
        if (seen.Any(entry => !entry.Muted))
        {
            return muted ? CallSelfMuteState.Unknown : CallSelfMuteState.Unmuted;
        }

        var proven = seen.Any(entry => entry.Muted && entry.OnScreen &&
            (entry.Kind == Kind.Button || _ownTiles.Contains(entry.Who)));
        return proven ? CallSelfMuteState.Muted : CallSelfMuteState.Unknown;
    }

    private IZoomElement? Follow(Place place)
    {
        var element = windows.Root(place.Window);
        foreach (var index in place.Path)
        {
            var children = element?.Children();
            element = children is not null && index < children.Count ? children[index] : null;
        }

        return element;
    }

    // Every question to Zoom is a call into another program: the role and state are asked only of a name that matters.
    private static Seen? Judge(IZoomElement element)
    {
        var name = element.Name;
        if (name.Length == 0)
        {
            return null;
        }

        foreach (var words in ZoomWords)
        {
            var buttonMuted = name.StartsWith(words.ButtonMuted, StringComparison.OrdinalIgnoreCase);
            if (buttonMuted || name.StartsWith(words.ButtonUnmuted, StringComparison.OrdinalIgnoreCase))
            {
                return element.Role == PushButtonRole ? Of(Kind.Button, buttonMuted, string.Empty) : null;
            }

            var at = name.IndexOf(words.TileMuted, StringComparison.OrdinalIgnoreCase);
            var muted = at >= 0;
            if (!muted)
            {
                at = name.IndexOf(words.TileUnmuted, StringComparison.OrdinalIgnoreCase);
            }

            if (at > 0 && IsOwn(name[..at], words.Me))
            {
                return element.Role != PushButtonRole ? Of(Kind.OwnTile, muted, name[..at]) : null;
            }
        }

        return null;

        Seen Of(Kind kind, bool muted, string who) =>
            new(kind, muted, (element.State & InvisibleOrOffScreen) == 0, who);
    }

    // "(me)", "(Host, me)": the mark Zoom puts after the user's own name, right before the mute state.
    private static bool IsOwn(string label, string me)
    {
        var mark = OwnMark().Match(label.TrimEnd(' ', ',', '\uFF0C', '\u3001'));
        return mark.Success && string.Equals(mark.Groups[1].Value, me, StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"[(（,，、]\s*([^\s(（,，、)）]+)[)）]$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex OwnMark();
}

/// <summary>The real windows of the Zoom app, asked through <c>oleacc</c>.</summary>
internal sealed class NativeZoomWindows : IZoomWindows
{
    private const uint ClientObject = 0xFFFFFFFC;
    private const uint RootAncestor = 2;
    private const int MaxChildren = 500;

    // The toolbar and the tiles, in the meeting window and while a screen is shared (7.2.5).
    private static readonly string[] MeetingWindowClasses =
    [
        "ZPControlPanelClass", "ZPFloatToolbarClass", "VideoContainerWndClass", "VideoRenderWndClass",
        "ZPFloatVideoWndClass",
    ];

    public IReadOnlyList<IntPtr> Shown()
    {
        var found = new List<IntPtr>();
        var zoom = ZoomProcessIds();
        if (zoom.Count == 0)
        {
            return found;
        }

        _ = NativeMethods.EnumWindows((window, parameter) =>
        {
            if (IsShown(window) &&
                NativeMethods.GetWindowThreadProcessId(window, out var processId) != 0 &&
                zoom.Contains(processId))
            {
                Add(window);
                _ = NativeMethods.EnumChildWindows(window, (child, childParameter) =>
                {
                    Add(child);
                    return true;
                }, IntPtr.Zero);
            }

            return true;
        }, IntPtr.Zero);
        return found;

        void Add(IntPtr window)
        {
            var name = new char[64];
            var length = NativeMethods.GetClassNameW(window, name, name.Length);
            if (MeetingWindowClasses.Contains(new string(name, 0, length), StringComparer.Ordinal) &&
                NativeMethods.IsWindowVisible(window))
            {
                found.Add(window);
            }
        }
    }

    public bool IsShown(IntPtr window)
    {
        if (!NativeMethods.IsWindowVisible(window))
        {
            return false;
        }

        var top = NativeMethods.GetAncestor(window, RootAncestor);
        return !NativeMethods.IsIconic(top) && !NativeMethods.IsHungAppWindow(top);
    }

    public IZoomElement? Root(IntPtr window)
    {
        var accessibleId = typeof(IAccessible).GUID;
        return NativeMethods.AccessibleObjectFromWindow(window, ClientObject, ref accessibleId, out var found) == 0 &&
            found is IAccessible accessible
                ? new Element(accessible, 0)
                : null;
    }

    private static HashSet<uint> ZoomProcessIds()
    {
        var ids = new HashSet<uint>();
        try
        {
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    if (CallAppCatalog.ClassifyProcess(
                            CallAppCatalog.NormalizeProcessName(process.ProcessName),
                            out var app) == CallAppRole.CallApp && app == "Zoom")
                    {
                        ids.Add(unchecked((uint)process.Id));
                    }
                }
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
        {
        }

        return ids;
    }

    private sealed class Element(IAccessible accessible, int childId) : IZoomElement
    {
        public string Name => Ask(() => accessible.get_accName(childId)) ?? string.Empty;

        public int Role => Ask<object>(() => accessible.get_accRole(childId)) is int role ? role : 0;

        // A state that cannot be read counts as not on screen.
        public int State => Ask<object>(() => accessible.get_accState(childId)) is int state ? state : 0x8000;

        public IReadOnlyList<IZoomElement>? Children()
        {
            if (childId != 0)
            {
                return [];
            }

            try
            {
                var count = accessible.accChildCount;
                if (count <= 0)
                {
                    return [];
                }

                if (count > MaxChildren)
                {
                    return null;
                }

                var children = new object[count];
                _ = NativeMethods.AccessibleChildren(accessible, 0, count, children, out var got);
                var elements = new List<IZoomElement>(got);
                for (var index = 0; index < got; index++)
                {
                    if (children[index] is IAccessible child)
                    {
                        elements.Add(new Element(child, 0));
                    }
                    else if (children[index] is int id)
                    {
                        elements.Add(new Element(accessible, id));
                    }
                }

                return elements.Count == count ? elements : null;
            }
            catch (Exception exception) when (IsAccessibilityFailure(exception))
            {
                return null;
            }
        }

        private static T? Ask<T>(Func<T> read)
            where T : class
        {
            try
            {
                return read();
            }
            catch (Exception exception) when (IsAccessibilityFailure(exception))
            {
                return null;
            }
        }

        private static bool IsAccessibilityFailure(Exception exception) =>
            exception is COMException or InvalidCastException or NotImplementedException or ArgumentException
                or UnauthorizedAccessException;
    }

    private static class NativeMethods
    {
        public delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr parameter);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr window);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsIconic(IntPtr window);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsHungAppWindow(IntPtr window);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr window, uint flags);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassNameW(IntPtr window, [Out] char[] name, int length);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("oleacc.dll")]
        public static extern int AccessibleObjectFromWindow(
            IntPtr window,
            uint objectId,
            ref Guid interfaceId,
            [MarshalAs(UnmanagedType.Interface)] out object? found);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("oleacc.dll")]
        public static extern int AccessibleChildren(
            IAccessible container,
            int start,
            int count,
            [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.Struct, SizeParamIndex = 2)] object[] children,
            out int got);
    }
}
