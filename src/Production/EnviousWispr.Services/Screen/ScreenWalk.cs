namespace EnviousWispr.Services.Screen;

/// <summary>
/// Reads the visible text of a window from the box outwards, nearest first, within fixed limits. Port of the
/// macOS <c>ScreenWindow</c>.
/// </summary>
internal static class ScreenWalk
{
    internal const int MaxElements = 1_500;
    internal const int MaxCharacters = 20_000;
    internal const int MaxBoxCharacters = 4_000;
    private const int MaxDepth = 200;

    // A one line box is under this; a message box is well over it. At 100 percent scaling.
    private const double MessageBoxHeight = 56;

    /// <summary>A box of several lines that can be written in.</summary>
    public static bool IsMessageBox(IScreenElement box, double scale) =>
        (box.Kind == ScreenElementKind.Document ||
         (box.Kind == ScreenElementKind.Edit && box.Height / Math.Max(scale, 1) >= MessageBoxHeight)) &&
        !box.IsReadOnly();

    /// <summary>
    /// Whether the box is a part of this window. The focus can move to another window of the same program while the
    /// read starts, and a climb from a box over there would walk out onto the desktop and every program on it.
    /// </summary>
    public static bool IsInside(IScreenElement box, IScreenElement window)
    {
        var element = box;
        for (var depth = 0; element is not null && depth < MaxDepth; depth++, element = element.Parent())
        {
            if (element.RuntimeId.Length > 0 && element.RuntimeId == window.RuntimeId)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The address of the web page the box is on, or null.</summary>
    public static string? PageAddress(IScreenElement box)
    {
        var element = box;
        for (var depth = 0; element is not null && depth < MaxDepth; depth++, element = element.Parent())
        {
            if (element.Kind == ScreenElementKind.Document &&
                element.Value() is { } address &&
                address.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                return address;
            }
        }

        return null;
    }

    /// <summary>Hands each new piece of text to <paramref name="add"/> until the window, a limit or <paramref name="stop"/> ends it.</summary>
    public static void Read(IScreenElement box, IScreenElement window, Action<string> add, Func<bool> stop)
    {
        var reading = new Reading(add, stop);
        reading.Take(window.Name);
        reading.VisitBox(box);
        var current = box;
        for (var depth = 0; depth < MaxDepth && !reading.IsOver && current.RuntimeId != window.RuntimeId; depth++)
        {
            if (current.Parent() is not { } parent)
            {
                return;
            }

            foreach (var sibling in NearestFirst(parent.Children(), current.RuntimeId))
            {
                if (reading.IsOver)
                {
                    return;
                }

                reading.Visit(sibling);
                if (sibling.IsOffscreen)
                {
                    continue;
                }

                foreach (var below in sibling.Descendants())
                {
                    if (reading.IsOver)
                    {
                        return;
                    }

                    reading.Visit(below);
                }
            }

            current = parent;
        }
    }

    private static IEnumerable<IScreenElement> NearestFirst(IReadOnlyList<IScreenElement> siblings, string from)
    {
        var at = 0;
        for (var index = 0; index < siblings.Count; index++)
        {
            if (siblings[index].RuntimeId == from)
            {
                at = index;
                break;
            }
        }

        for (var distance = 1; distance < siblings.Count; distance++)
        {
            if (at - distance >= 0)
            {
                yield return siblings[at - distance];
            }

            if (at + distance < siblings.Count)
            {
                yield return siblings[at + distance];
            }
        }
    }

    private sealed class Reading(Action<string> add, Func<bool> stop)
    {
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private int _elements;
        private int _characters;

        public bool IsOver => _elements >= MaxElements || _characters >= MaxCharacters || stop();

        /// <summary>The box with the cursor is read whatever kind it is: a terminal is no edit box.</summary>
        public void VisitBox(IScreenElement box)
        {
            _elements++;
            if (!box.IsPassword)
            {
                TakeText(box);
            }
        }

        public void Visit(IScreenElement element)
        {
            _elements++;
            // A password box is never asked for its value or text.
            if (element.IsPassword || element.IsOffscreen || element.Kind == ScreenElementKind.Furniture)
            {
                return;
            }

            if (element.Kind is ScreenElementKind.Edit or ScreenElementKind.Document)
            {
                TakeText(element);
                return;
            }

            Take(element.Name);
        }

        private void TakeText(IScreenElement element) => Take(
            element.VisibleText(MaxBoxCharacters) ??
            (element.Value() is { Length: <= MaxBoxCharacters } value ? value : null));

        public void Take(string? text)
        {
            var trimmed = text?.Trim();
            if (string.IsNullOrEmpty(trimmed) || _characters >= MaxCharacters || !_seen.Add(trimmed))
            {
                return;
            }

            if (trimmed.Length > MaxCharacters - _characters)
            {
                trimmed = trimmed[..(MaxCharacters - _characters)];
            }

            _characters += trimmed.Length;
            add(trimmed);
        }
    }
}
