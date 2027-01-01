using System.Runtime.InteropServices;
using System.Windows.Automation;
using EnviousWispr.Core.Meetings;

namespace EnviousWispr.Services.Meetings;

/// <summary>
/// Reads the people's tiles on a Google Meet or Teams page that Chrome or Edge is showing. Reading a whole page costs far
/// more than reading one part of it, so the page is read once to find the box that holds the tiles and after that
/// only the box is read. It presses nothing and changes nothing on the page.
/// </summary>
public sealed class WindowsMeetCallReader : ICallPageReader
{
    // How long a found page is trusted before the windows are looked at again, how long the box is trusted before
    // the whole page is read again (a new person's tile can land outside it), and the wait between looks that
    // found nothing.
    // A browser asked for its pages for the first time may need a moment to have them all, so the first looks at
    // the windows of a recording come sooner.
    private static readonly TimeSpan FirstLook = TimeSpan.FromSeconds(2);
    private const int QuickLooks = 3;
    private static readonly TimeSpan PageCheck = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan BoxLife = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SlowSearch = TimeSpan.FromSeconds(60);
    private const int EmptySearchesBeforeSlowing = 6;
    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(2);

    private const string ReadingTheTiles = "read the tiles";

    private const int MaximumNodes = 6000;
    private const int MaximumDepth = 64;
    private const int MaximumFrameNodes = 400;
    private const int MaximumFrameDepth = 16;

    private readonly Func<IReadOnlyList<WindowsVisibleWindowSource.EnumeratedWindowInfo>> _windows;
    private readonly TimeProvider _timeProvider;
    private readonly IReadOnlyList<CallPageRule> _rules;
    private int _inFlight;
    private int _resetWanted;

    // Touched only by the one read in flight.
    private AutomationElement? _box;
    private AutomationElement? _clockBox;
    private CallPageRule _rule = CallPageRule.Meet;
    private string? _nameSuffix;
    private long _boxReadAt;
    private long _lookedAt;
    private int _looks;
    private int _emptySearches;
    private CallPageStatus _lastSearch = CallPageStatus.NoCallPage;

    public WindowsMeetCallReader()
        : this(windows: null, timeProvider: null)
    {
    }

    internal WindowsMeetCallReader(
        Func<IReadOnlyList<WindowsVisibleWindowSource.EnumeratedWindowInfo>>? windows,
        TimeProvider? timeProvider,
        IReadOnlyList<CallPageRule>? rules = null)
    {
        _rules = rules ?? CallPageRule.Released;
        _windows = windows ?? WindowsVisibleWindowSource.EnumerateNativeVisibleWindows;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public void Reset() => Interlocked.Exchange(ref _resetWanted, 1);

    public async Task<CallPageRead> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return CallPageRead.Without(CallPageStatus.NoCallPage);
        }

        if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0)
        {
            return CallPageRead.Without(CallPageStatus.Busy);
        }

        // A browser that has stopped answering holds this call, not the caller. The next look is refused until
        // it comes back.
        var read = Task.Run(
            () =>
            {
                try
                {
                    return Look();
                }
                finally
                {
                    Volatile.Write(ref _inFlight, 0);
                }
            },
            CancellationToken.None);
        try
        {
            return await read.WaitAsync(ReadLimit, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return CallPageRead.Without(CallPageStatus.Failed, "read took too long");
        }
    }

    private CallPageRead Look()
    {
        var step = "find the window";
        try
        {
            if (Interlocked.Exchange(ref _resetWanted, 0) == 1)
            {
                _box = null;
                _lookedAt = 0;
                _looks = 0;
                _emptySearches = 0;
                _lastSearch = CallPageStatus.NoCallPage;
            }

            var now = _timeProvider.GetTimestamp();
            var wait = _looks < QuickLooks ? FirstLook
                : _box is not null || _emptySearches < EmptySearchesBeforeSlowing ? PageCheck
                : SlowSearch;
            var lookDue = _lookedAt == 0 || _timeProvider.GetElapsedTime(_lookedAt, now) >= wait;
            if (_box is null && !lookDue)
            {
                return CallPageRead.Without(_lastSearch);
            }

            if (lookDue)
            {
                _lookedAt = now;
                _looks++;
                var pages = CallPages();
                if (pages.Count != 1)
                {
                    _box = null;
                    return Nothing(pages.Count == 0 ? CallPageStatus.NoCallPage : CallPageStatus.SeveralCallPages);
                }

                if (_box is null || pages[0].Rule != _rule || pages[0].NameSuffix != _nameSuffix ||
                    _timeProvider.GetElapsedTime(_boxReadAt, now) >= BoxLife)
                {
                    step = "read the page";
                    _boxReadAt = now;
                    _rule = pages[0].Rule;
                    _nameSuffix = pages[0].NameSuffix;
                    (_box, _clockBox) = BoxOfTiles(pages[0].Page, _rule);
                    if (_box is null)
                    {
                        return Nothing(CallPageStatus.NoTiles);
                    }

                    _emptySearches = 0;
                }
            }

            step = ReadingTheTiles;
            // The clock before the tiles: a page that starts moving between the two then shows new tiles with an old
            // time, which is never kept, and not old tiles with a new one.
            var clock = _clockBox is null ? null : CallPageRule.FirstClock(Snapshot(_clockBox).Node);
            var tiles = _rule.ReadTiles(Snapshot(_box!).Node, _nameSuffix);
            if (tiles.Count > 0)
            {
                return new CallPageRead(CallPageStatus.Read, tiles, NeedsClock: _rule.HasCallClock, Clock: clock);
            }

            _box = null;
            return Nothing(CallPageStatus.NoTiles);
        }
        catch (Exception exception) when (exception is ElementNotAvailableException ||
            (exception is COMException && step == ReadingTheTiles))
        {
            // The page or the box went away, as it does when a call ends, a page reloads or a layout changes.
            _box = null;
            _lastSearch = CallPageStatus.NoTiles;
            return CallPageRead.Without(CallPageStatus.NoTiles);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            _box = null;
            return CallPageRead.Without(CallPageStatus.Failed, $"{step}: {exception.GetType().Name}");
        }
    }

    private CallPageRead Nothing(CallPageStatus status)
    {
        _lastSearch = status;
        _emptySearches++;
        return CallPageRead.Without(status);
    }

    // The pages of calls that browser windows are showing now, of the first call app in the rules that has any.
    private List<(AutomationElement Page, CallPageRule Rule, string? NameSuffix)> CallPages()
    {
        var pages = new List<(AutomationElement Page, CallPageRule Rule, string? NameSuffix)>();
        foreach (var window in _windows())
        {
            var isBrowser = window.ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase) ||
                window.ProcessName.Equals("msedge", StringComparison.OrdinalIgnoreCase);
            if (!isBrowser ||
                !_rules.Any(rule => window.Title.Contains(rule.WindowTitle, StringComparison.Ordinal)) ||
                WindowsVisibleWindowSource.IsHungAppWindow(window.Hwnd))
            {
                continue;
            }

            try
            {
                pages.AddRange(CallPagesIn(AutomationElement.FromHandle(window.Hwnd)));
            }
            catch (Exception exception) when (exception is ElementNotAvailableException or COMException or InvalidOperationException)
            {
            }
        }

        var preferred = _rules.FirstOrDefault(rule => pages.Any(page => page.Rule == rule));
        return [.. pages.Where(page => page.Rule == preferred)];
    }

    // Only the browser's own frame is walked: a page is looked at by its address and not entered.
    private IEnumerable<(AutomationElement Page, CallPageRule Rule, string? NameSuffix)> CallPagesIn(AutomationElement window)
    {
        var walker = TreeWalker.ControlViewWalker;
        var queue = new Queue<(AutomationElement Element, int Depth)>();
        queue.Enqueue((window, 0));
        var visited = 0;
        while (queue.Count > 0 && visited++ < MaximumFrameNodes)
        {
            var (element, depth) = queue.Dequeue();
            if (element.Current.ControlType == ControlType.Document)
            {
                if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern) &&
                    pattern is ValuePattern value &&
                    _rules.FirstOrDefault(rule => rule.IsCallAddress(value.Current.Value)) is { } found)
                {
                    if (found.JoinedCallButtonId is not { } button)
                    {
                        yield return (element, found, null);
                    }
                    else if (JoinedCallSuffix(element, button) is { } suffix)
                    {
                        yield return (element, found, suffix);
                    }
                }

                continue;
            }

            if (depth >= MaximumFrameDepth)
            {
                continue;
            }

            for (var child = walker.GetFirstChild(element); child is not null; child = walker.GetNextSibling(child))
            {
                queue.Enqueue((child, depth + 1));
            }
        }
    }

    // Asked of the browser, which hands back that one element or nothing: of the page's text, only that button's
    // label comes with it. Null when the page is in no call, or is shown in a language not seen yet.
    private static string? JoinedCallSuffix(AutomationElement page, string id) =>
        page.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id)) is { } leave
            ? CallPageRule.TeamsNameSuffix(leave.Current.Name)
            : null;

    // The smallest part of the page that holds every tile; with one tile, the part that holds that tile, so the
    // next person to arrive is likely to land in it.
    private static (AutomationElement? Box, AutomationElement? ClockBox) BoxOfTiles(AutomationElement page, CallPageRule rule)
    {
        var tree = Snapshot(page);
        var tiles = new List<Part>();
        AutomationElement? clockBox = null;
        Collect(tree);
        if (tiles.Count == 0)
        {
            return (null, null);
        }

        var box = tiles[0].Parent ?? tiles[0];
        foreach (var tile in tiles.Skip(1))
        {
            while (!Holds(box, tile) && box.Parent is not null)
            {
                box = box.Parent;
            }
        }

        return (box.Element, clockBox);

        void Collect(Part part)
        {
            // The first time written on the page is the call's own clock, at its top; a time further down, as in a
            // chat, is never looked at. What holds it is kept and not the text, which a page may make anew each second.
            if (rule.HasCallClock && clockBox is null && part.Node.Role == CallPageRole.Text &&
                CallPageRule.ClockSeconds(part.Node.Text) is not null)
            {
                clockBox = (part.Parent ?? part).Element;
            }

            if (rule.IsTile(part.Node))
            {
                tiles.Add(part);
            }

            foreach (var child in part.Children)
            {
                Collect(child);
            }
        }

        static bool Holds(Part box, Part tile)
        {
            for (var up = tile.Parent; up is not null; up = up.Parent)
            {
                if (ReferenceEquals(up, box))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private sealed class Part(AutomationElement element, CallPageNode node, List<Part> children)
    {
        public AutomationElement Element { get; } = element;

        public CallPageNode Node { get; } = node;

        public List<Part> Children { get; } = children;

        public Part? Parent { get; set; }
    }

    // One request to the browser for everything under an element, the boxes that carry only a class included.
    private static Part Snapshot(AutomationElement element)
    {
        var request = new CacheRequest
        {
            TreeScope = TreeScope.Subtree,
            TreeFilter = Automation.RawViewCondition,
        };
        request.Add(AutomationElement.ClassNameProperty);
        request.Add(AutomationElement.NameProperty);
        request.Add(AutomationElement.ControlTypeProperty);
        var nodes = 0;
        return Copy(element.GetUpdatedCache(request), 0);

        Part Copy(AutomationElement source, int depth)
        {
            if (++nodes > MaximumNodes || depth > MaximumDepth)
            {
                // A part of the page left unread could hold the person talking, so none of it is used.
                throw new InvalidOperationException("The page is larger than the reader takes in.");
            }

            var children = new List<Part>();
            foreach (AutomationElement child in source.CachedChildren)
            {
                children.Add(Copy(child, depth + 1));
            }

            var properties = source.Cached;
            var part = new Part(
                source,
                new CallPageNode(
                    properties.ClassName ?? string.Empty,
                    properties.Name ?? string.Empty,
                    properties.ControlType == ControlType.Text ? CallPageRole.Text
                        : properties.ControlType == ControlType.MenuItem ? CallPageRole.MenuItem
                        : CallPageRole.Other,
                    [.. children.Select(child => child.Node)]),
                children);
            foreach (var child in children)
            {
                child.Parent = part;
            }

            return part;
        }
    }
}
