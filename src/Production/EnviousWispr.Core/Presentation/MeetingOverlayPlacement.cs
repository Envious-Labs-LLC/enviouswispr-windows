namespace EnviousWispr.Core.Presentation;

/// <summary>
/// The one remembered place of the recording overlay, in screen pixels: its top right corner, which the pill and the
/// notes card share, so either opens where the other was.
/// </summary>
public readonly record struct MeetingOverlayPlace(int Right, int Top);

/// <param name="Scale">1 at 100 percent, 1.5 at 150 percent.</param>
public readonly record struct MeetingOverlayDisplay(DisplayWorkArea WorkArea, double Scale, bool IsPrimary);

/// <summary>Where the overlay goes, in screen pixels, and the scale of the display it is on.</summary>
public readonly record struct MeetingOverlayBounds(int Left, int Top, int Width, int Height, double Scale)
{
    public MeetingOverlayPlace Place => new(Left + Width, Top);
}

public static class MeetingOverlayPlacement
{
    /// <summary>Distance from the top right corner of the main display until the overlay is moved.</summary>
    public const int DefaultMargin = 20;

    /// <summary>Logical size of a shape.</summary>
    public static (int Width, int Height) SizeOf(MeetingOverlayShape shape) => shape switch
    {
        MeetingOverlayShape.Pill => (280, 48),
        MeetingOverlayShape.Notes => (380, 340),
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "Only a shape on the screen has a size."),
    };

    /// <summary>
    /// Fits the shape fully into the work area of the display the pill's middle is on at this place, or of the nearest
    /// one when that display is gone. The pill decides for both shapes, so opening and closing the notes never moves
    /// the overlay to another display. Null when Windows reports no display.
    /// </summary>
    public static MeetingOverlayBounds? Fit(
        MeetingOverlayPlace? remembered,
        MeetingOverlayShape shape,
        IReadOnlyList<MeetingOverlayDisplay> displays) =>
        Fit(remembered, shape, MeetingOverlayShape.Pill, displays);

    /// <summary>The place after a drag: the display that the middle of the dropped shape itself is on.</summary>
    public static MeetingOverlayBounds? Drop(
        MeetingOverlayPlace dropped,
        MeetingOverlayShape shape,
        IReadOnlyList<MeetingOverlayDisplay> displays) =>
        Fit(dropped, shape, shape, displays);

    private static MeetingOverlayBounds? Fit(
        MeetingOverlayPlace? remembered,
        MeetingOverlayShape shape,
        MeetingOverlayShape deciding,
        IReadOnlyList<MeetingOverlayDisplay> displays)
    {
        ArgumentNullException.ThrowIfNull(displays);
        if (displays.Count == 0)
        {
            return null;
        }

        if (remembered is { } place)
        {
            // Displays with different scales can both hold the middle. The shared corner then decides, for every shape.
            var display = displays.MinBy(candidate => (
                DistanceFromMiddle(At(place, deciding, candidate), candidate.WorkArea),
                Distance(place.Right - 1, place.Top, candidate.WorkArea)));
            return Clamp(At(place, shape, display), display.WorkArea);
        }

        var main = displays.FirstOrDefault(display => display.IsPrimary, displays[0]);
        var margin = (int)Math.Ceiling(DefaultMargin * main.Scale);
        var corner = new MeetingOverlayPlace(main.WorkArea.Right - margin, main.WorkArea.Top + margin);
        return Clamp(At(corner, shape, main), main.WorkArea);
    }

    private static MeetingOverlayBounds At(MeetingOverlayPlace place, MeetingOverlayShape shape, MeetingOverlayDisplay display)
    {
        var size = SizeOf(shape);
        var width = (int)Math.Ceiling(size.Width * display.Scale);
        var height = (int)Math.Ceiling(size.Height * display.Scale);
        return new MeetingOverlayBounds(place.Right - width, place.Top, width, height, display.Scale);
    }

    // On a display smaller than the shape the top right corner stays visible, because the buttons are there.
    private static MeetingOverlayBounds Clamp(MeetingOverlayBounds bounds, DisplayWorkArea area) => bounds with
    {
        Left = Math.Min(Math.Max(bounds.Left, area.Left), area.Right - bounds.Width),
        Top = Math.Max(Math.Min(bounds.Top, area.Bottom - bounds.Height), area.Top),
    };

    private static long DistanceFromMiddle(MeetingOverlayBounds bounds, DisplayWorkArea area) =>
        Distance(bounds.Left + (bounds.Width / 2), bounds.Top + (bounds.Height / 2), area);

    private static long Distance(int x, int y, DisplayWorkArea area)
    {
        long acrossBy = x < area.Left ? area.Left - x : Math.Max(0, x - (area.Right - 1));
        long downBy = y < area.Top ? area.Top - y : Math.Max(0, y - (area.Bottom - 1));
        return (acrossBy * acrossBy) + (downBy * downBy);
    }
}
