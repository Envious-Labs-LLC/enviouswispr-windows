using System.Drawing;
using System.Drawing.Drawing2D;

namespace EnviousWispr.Services.Lifecycle;

internal enum TrayMenuGlyphKind
{
    OpenWindow,
    Microphone,
    StopRecording,
    TranscribeFile,
    Meeting,
    AddToDictionary,
    PasteLast,
    Appearance,
    Updates,
    UpdateAvailable,
    Help,
    Quit,
}

/// <summary>Draws 16x16 theme-tinted vector menu icons cleanly at any system DPI without font fallback glitches.</summary>
internal static class FluentTrayMenuIcons
{
    public static Bitmap CreateIcon(TrayMenuGlyphKind kind, Color strokeColor)
    {
        var bmp = new Bitmap(16, 16);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        using var pen = new Pen(strokeColor, 1.35f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round,
        };
        using var fill = new SolidBrush(strokeColor);

        switch (kind)
        {
            case TrayMenuGlyphKind.OpenWindow:
                DrawRoundedRect(g, pen, 2.2f, 2.8f, 11.6f, 10.4f, 2.0f);
                g.DrawLine(pen, 2.4f, 5.6f, 13.6f, 5.6f);
                break;

            case TrayMenuGlyphKind.Microphone:
                DrawRoundedRect(g, pen, 6.0f, 2.0f, 4.0f, 6.6f, 2.0f);
                g.DrawArc(pen, 4.2f, 4.8f, 7.6f, 5.6f, 0f, 180f);
                g.DrawLine(pen, 8.0f, 10.4f, 8.0f, 13.2f);
                g.DrawLine(pen, 5.8f, 13.2f, 10.2f, 13.2f);
                break;

            case TrayMenuGlyphKind.StopRecording:
                g.FillRectangle(fill, 4.2f, 4.2f, 7.6f, 7.6f);
                break;

            case TrayMenuGlyphKind.TranscribeFile:
                g.DrawLines(pen,
                [
                    new PointF(3.6f, 2.2f),
                    new PointF(9.6f, 2.2f),
                    new PointF(12.4f, 5.0f),
                    new PointF(12.4f, 13.6f),
                    new PointF(3.6f, 13.6f),
                    new PointF(3.6f, 2.2f),
                ]);
                g.DrawLine(pen, 5.5f, 8.0f, 10.5f, 8.0f);
                g.DrawLine(pen, 5.5f, 10.8f, 9.2f, 10.8f);
                break;

            case TrayMenuGlyphKind.Meeting:
                g.DrawEllipse(pen, 4.2f, 3.0f, 4.2f, 4.2f);
                g.DrawArc(pen, 2.4f, 8.4f, 7.8f, 5.0f, 185f, 170f);
                g.DrawEllipse(pen, 9.2f, 4.0f, 3.4f, 3.4f);
                g.DrawArc(pen, 8.6f, 8.8f, 5.2f, 4.4f, 230f, 120f);
                break;

            case TrayMenuGlyphKind.AddToDictionary:
                g.DrawLine(pen, 3.0f, 4.2f, 9.2f, 4.2f);
                g.DrawLine(pen, 3.0f, 8.0f, 7.6f, 8.0f);
                g.DrawLine(pen, 3.0f, 11.8f, 7.6f, 11.8f);
                g.DrawLine(pen, 11.2f, 8.2f, 11.2f, 13.4f);
                g.DrawLine(pen, 8.6f, 10.8f, 13.8f, 10.8f);
                break;

            case TrayMenuGlyphKind.PasteLast:
                DrawRoundedRect(g, pen, 3.8f, 3.6f, 8.4f, 10.2f, 1.5f);
                DrawRoundedRect(g, pen, 5.8f, 2.0f, 4.4f, 2.4f, 1.0f);
                g.DrawLine(pen, 5.8f, 7.6f, 10.2f, 7.6f);
                g.DrawLine(pen, 5.8f, 10.4f, 9.0f, 10.4f);
                break;

            case TrayMenuGlyphKind.Appearance:
                g.DrawEllipse(pen, 2.5f, 2.5f, 11.0f, 11.0f);
                g.FillPie(fill, 4.0f, 4.0f, 8.0f, 8.0f, 90f, 180f);
                break;

            case TrayMenuGlyphKind.Updates:
            case TrayMenuGlyphKind.UpdateAvailable:
                g.DrawArc(pen, 2.8f, 2.8f, 10.4f, 10.4f, 35f, 290f);
                g.DrawLine(pen, 8.0f, 5.2f, 8.0f, 10.8f);
                g.DrawLines(pen,
                [
                    new PointF(5.8f, 8.6f),
                    new PointF(8.0f, 10.8f),
                    new PointF(10.2f, 8.6f),
                ]);
                break;

            case TrayMenuGlyphKind.Help:
                g.DrawEllipse(pen, 2.4f, 2.4f, 11.2f, 11.2f);
                g.DrawArc(pen, 5.8f, 4.4f, 4.4f, 3.8f, 185f, 215f);
                g.DrawLine(pen, 8.0f, 8.2f, 8.0f, 9.6f);
                g.FillEllipse(fill, 7.1f, 11.1f, 1.8f, 1.8f);
                break;

            case TrayMenuGlyphKind.Quit:
                g.DrawArc(pen, 3.0f, 3.2f, 10.0f, 10.0f, -55f, 290f);
                g.DrawLine(pen, 8.0f, 2.2f, 8.0f, 7.4f);
                break;
        }

        return bmp;
    }

    private static void DrawRoundedRect(Graphics g, Pen pen, float x, float y, float w, float h, float r)
    {
        var d = r * 2f;
        using var path = new GraphicsPath();
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        g.DrawPath(pen, path);
    }
}
