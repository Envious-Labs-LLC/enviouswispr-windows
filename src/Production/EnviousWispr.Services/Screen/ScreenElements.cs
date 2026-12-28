namespace EnviousWispr.Services.Screen;

internal enum ScreenElementKind
{
    Edit,
    Document,
    Text,

    /// <summary>Menus and scroll bars: never read.</summary>
    Furniture,
    Other,
}

/// <summary>One part of a window. A part that has gone answers with nothing.</summary>
internal interface IScreenElement
{
    ScreenElementKind Kind { get; }

    string RuntimeId { get; }

    string Name { get; }

    bool IsPassword { get; }

    bool IsOffscreen { get; }

    /// <summary>In physical pixels.</summary>
    double Height { get; }

    /// <summary>An edit or document box, or anything that holds readable text, such as a terminal.</summary>
    bool TakesText();

    /// <summary>True when the box says it cannot be written in.</summary>
    bool IsReadOnly();

    /// <summary>The value of the box; for a web page, its address.</summary>
    string? Value();

    /// <summary>The text that is on screen, at most <paramref name="limit"/> characters.</summary>
    string? VisibleText(int limit);

    /// <summary>The text before and after the cursor, at most <paramref name="limit"/> characters.</summary>
    string? TextAroundCursor(int limit);

    IScreenElement? Parent();

    IReadOnlyList<IScreenElement> Children();

    /// <summary>Everything below this part that is on screen.</summary>
    IReadOnlyList<IScreenElement> Descendants();
}

/// <summary>The window a take started in.</summary>
internal interface IScreenWindow
{
    /// <summary>The part that has the cursor, when it belongs to this window.</summary>
    IScreenElement? Focused();

    IScreenElement? Root();

    /// <summary>The screen's scaling for this window: 1 at 100 percent.</summary>
    double Scale { get; }
}
