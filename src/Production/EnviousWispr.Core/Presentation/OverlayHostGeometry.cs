namespace EnviousWispr.Core.Presentation;

/// <summary>A rectangle in physical pixels, relative to the overlay window's client area.</summary>
public readonly record struct OverlayRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;

    public int Height => Bottom - Top;

    public OverlayRect Union(OverlayRect other) => new(
        Math.Min(Left, other.Left),
        Math.Min(Top, other.Top),
        Math.Max(Right, other.Right),
        Math.Max(Bottom, other.Bottom));
}

/// <summary>
/// The overlay is one window that stays the same size while the pill inside it changes. These are the
/// only places that say how big that window is and where the pill sits in it.
/// </summary>
public static class OverlayHostGeometry
{
    public const int MinimumWidth = 560;
    public const int MinimumHeight = 640;

    /// <summary>
    /// Transparent ring around the pill that belongs to the window: room for the soft shadow. Windows
    /// decides clicks by window shape, so a click in this ring does not reach the app underneath.
    /// </summary>
    public const int ShadowMargin = 8;

    /// <summary>Logical window size. It only exceeds the minimum when a pill would otherwise be cut.</summary>
    public static (int Width, int Height) HostSize(int pillWidth, int pillHeight) => (
        Math.Max(MinimumWidth, pillWidth + (ShadowMargin * 2)),
        Math.Max(MinimumHeight, pillHeight + (ShadowMargin * 2)));

    /// <summary>
    /// The pill inside the window: centred, against the top edge, or against the bottom edge when the
    /// pill is placed at the bottom of the screen, so it grows away from the screen edge it hugs.
    /// </summary>
    public static OverlayRect PillRect(
        int clientWidth,
        int clientHeight,
        int pillWidth,
        int pillHeight,
        double scale,
        bool bottom)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(scale);
        var width = (int)Math.Ceiling(pillWidth * scale);
        var height = (int)Math.Ceiling(pillHeight * scale);
        var margin = (int)Math.Round(ShadowMargin * scale);
        var left = (clientWidth - width) / 2;
        var top = bottom ? clientHeight - margin - height : margin;
        return new OverlayRect(left, top, left + width, top + height);
    }

    /// <summary>The pill's rectangle grown by the shadow ring: the shape of the window.</summary>
    public static OverlayRect WindowShape(OverlayRect pill, double scale)
    {
        var margin = (int)Math.Ceiling(ShadowMargin * scale);
        return new OverlayRect(pill.Left - margin, pill.Top - margin, pill.Right + margin, pill.Bottom + margin);
    }
}
