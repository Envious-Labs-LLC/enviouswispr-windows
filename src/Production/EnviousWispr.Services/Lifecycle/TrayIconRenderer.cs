using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using EnviousWispr.Core.Presentation;

namespace EnviousWispr.Services.Lifecycle;

/// <summary>Draws the tray icon for one state, at one size.</summary>
/// <remarks>
/// DRAWN VIA 4X SUPERSAMPLING RATHER THAN SHIPPED AS STATIC .ICO FILES, because Windows asks for
/// different tray icon sizes (16, 20, 24, 32, 48) depending on display DPI and taskbar density.
/// Rendering at 4x onto an antialiased high-resolution surface and downsampling with HighQualityBicubic
/// preserves the rounded bar caps and crisp horizontal mouth gap of the EnviousWispr waveform lips
/// at every scale.
///
/// EVERY STATE HAS ITS OWN SHAPE, NOT JUST ITS OWN COLOUR. Under High Contrast every colour collapses
/// to <see cref="SystemColors.WindowText"/>, so Idle (compact lips), Recording (full-scale lips),
/// Processing (rotating spectrum ring), and Error (faulted lips with collapsed centre) remain distinct
/// even without colour.
/// </remarks>
public static class TrayIconRenderer
{
    private const int SupersampleFactor = 4;

    // Bounds of the thick mark in EnviousWisprMark.svg: 210 wide, 142.07 high, bars 18 wide with a 6 gap.
    private const float MarkWidth = 210f;
    private const float MarkHeight = 142.07f;
    private const float BarToGapRatio = 18f / 6f;

    // At 16 and 20 px a 3:1 ratio leaves less than half a pixel between bars, so they melt together.
    private const float CompactBarToGapRatio = 2.2f;

    private readonly record struct LipBar(float Top, float Height);

    // 9-column two-row waveform lips silhouette modeled directly from EnviousWisprMark.svg
    // (normalized to mark bounds, origin at top-left of mark).
    // Upper lip has symmetrical twin peaks (cols 2 & 6) with a Cupid's-bow centre dip (col 4).
    private static readonly LipBar[] UpperLipNormalized =
    [
        new(40.84f / MarkHeight, 20f / MarkHeight),
        new(22.39f / MarkHeight, 32f / MarkHeight),
        new(0.00f / MarkHeight, 48f / MarkHeight),
        new(19.68f / MarkHeight, 36f / MarkHeight),
        new(38.07f / MarkHeight, 24f / MarkHeight),
        new(19.68f / MarkHeight, 36f / MarkHeight),
        new(0.00f / MarkHeight, 48f / MarkHeight),
        new(22.39f / MarkHeight, 32f / MarkHeight),
        new(40.84f / MarkHeight, 20f / MarkHeight),
    ];

    // Fuller lower lip curving to a central downward peak (col 4), separated by a crisp mouth gap.
    private static readonly LipBar[] LowerLipNormalized =
    [
        new(72.84f / MarkHeight, 20f / MarkHeight),
        new(66.39f / MarkHeight, 36f / MarkHeight),
        new(60.00f / MarkHeight, 48f / MarkHeight),
        new(67.68f / MarkHeight, 60f / MarkHeight),
        new(74.07f / MarkHeight, 68f / MarkHeight),
        new(67.68f / MarkHeight, 60f / MarkHeight),
        new(60.00f / MarkHeight, 48f / MarkHeight),
        new(66.39f / MarkHeight, 36f / MarkHeight),
        new(72.84f / MarkHeight, 20f / MarkHeight),
    ];

    // 7-column compact silhouette for 16px/20px taskbars so every bar stays >= 1px wide,
    // with a slightly wider mouth gap than the full mark so the lips stay apart.
    private static readonly LipBar[] CompactUpperLipNormalized =
    [
        new(33.20f / MarkHeight, 23f / MarkHeight),
        new(0.00f / MarkHeight, 48f / MarkHeight),
        new(19.68f / MarkHeight, 36f / MarkHeight),
        new(37.07f / MarkHeight, 25f / MarkHeight),
        new(19.68f / MarkHeight, 36f / MarkHeight),
        new(0.00f / MarkHeight, 48f / MarkHeight),
        new(33.20f / MarkHeight, 23f / MarkHeight),
    ];

    private static readonly LipBar[] CompactLowerLipNormalized =
    [
        new(74.50f / MarkHeight, 18f / MarkHeight),
        new(64.00f / MarkHeight, 42f / MarkHeight),
        new(71.00f / MarkHeight, 54f / MarkHeight),
        new(78.07f / MarkHeight, 64f / MarkHeight),
        new(71.00f / MarkHeight, 54f / MarkHeight),
        new(64.00f / MarkHeight, 42f / MarkHeight),
        new(74.50f / MarkHeight, 18f / MarkHeight),
    ];

    // Error silhouette: outer lip corners remain while the middle waveform breaks/flattens,
    // staying visually distinct from both Idle and Recording even in monochrome High Contrast.
    private static readonly LipBar[] ErrorUpperLipNormalized =
    [
        new(30.00f / MarkHeight, 30f / MarkHeight),
        new(12.00f / MarkHeight, 42f / MarkHeight),
        new(36.00f / MarkHeight, 20f / MarkHeight),
        new(42.00f / MarkHeight, 18f / MarkHeight),
        new(42.00f / MarkHeight, 18f / MarkHeight),
        new(42.00f / MarkHeight, 18f / MarkHeight),
        new(36.00f / MarkHeight, 20f / MarkHeight),
        new(12.00f / MarkHeight, 42f / MarkHeight),
        new(30.00f / MarkHeight, 30f / MarkHeight),
    ];

    private static readonly LipBar[] ErrorLowerLipNormalized =
    [
        new(86.00f / MarkHeight, 30f / MarkHeight),
        new(80.00f / MarkHeight, 46f / MarkHeight),
        new(86.00f / MarkHeight, 20f / MarkHeight),
        new(90.00f / MarkHeight, 18f / MarkHeight),
        new(90.00f / MarkHeight, 18f / MarkHeight),
        new(90.00f / MarkHeight, 18f / MarkHeight),
        new(86.00f / MarkHeight, 20f / MarkHeight),
        new(80.00f / MarkHeight, 46f / MarkHeight),
        new(86.00f / MarkHeight, 30f / MarkHeight),
    ];

    private static readonly LipBar[] CompactErrorUpperLipNormalized =
    [
        new(26.00f / MarkHeight, 34f / MarkHeight),
        new(10.00f / MarkHeight, 46f / MarkHeight),
        new(40.00f / MarkHeight, 18f / MarkHeight),
        new(40.00f / MarkHeight, 18f / MarkHeight),
        new(40.00f / MarkHeight, 18f / MarkHeight),
        new(10.00f / MarkHeight, 46f / MarkHeight),
        new(26.00f / MarkHeight, 34f / MarkHeight),
    ];

    private static readonly LipBar[] CompactErrorLowerLipNormalized =
    [
        new(86.00f / MarkHeight, 34f / MarkHeight),
        new(80.00f / MarkHeight, 48f / MarkHeight),
        new(90.00f / MarkHeight, 18f / MarkHeight),
        new(90.00f / MarkHeight, 18f / MarkHeight),
        new(90.00f / MarkHeight, 18f / MarkHeight),
        new(80.00f / MarkHeight, 48f / MarkHeight),
        new(86.00f / MarkHeight, 34f / MarkHeight),
    ];

    // Matches EnviousWisprMark.svg's cross-mirrored lower-lip rainbow order over the 9-colour spectrum.
    private static readonly int[] LowerSpectrumOrder = [7, 6, 5, 4, 3, 2, 1, 0, 8];
    private static readonly int[] CompactUpperSpectrumOrder = [0, 2, 3, 4, 5, 6, 8];
    private static readonly int[] CompactLowerSpectrumOrder = [7, 5, 4, 3, 2, 1, 8];

    /// <summary>Draws one frame. The caller owns the bitmap.</summary>
    /// <param name="state">What the icon is saying.</param>
    /// <param name="size">The square edge in pixels, which the tray decides.</param>
    /// <param name="palette">The colours available, which High Contrast may collapse to one.</param>
    /// <param name="rotationDegrees">Where the processing sweep has got to. Ignored otherwise.</param>
    public static Bitmap Render(
        TrayIconState state,
        int size,
        TrayIconPalette? palette = null,
        double rotationDegrees = 0,
        bool showUpdateBadge = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);

        var colours = palette ?? TrayIconPalette.Brand;
        var monochromeTint = ResolveMonochromeTint(state, colours);
        var supersampledSize = size * SupersampleFactor;

        using var highRes = new Bitmap(supersampledSize, supersampledSize, PixelFormat.Format32bppPArgb);
        using (var canvas = Graphics.FromImage(highRes))
        {
            canvas.SmoothingMode = SmoothingMode.AntiAlias;
            canvas.PixelOffsetMode = PixelOffsetMode.HighQuality;
            canvas.CompositingQuality = CompositingQuality.HighQuality;
            canvas.Clear(Color.Transparent);

            // Render monochrome states in pure white before bicubic downsampling, then apply the
            // exact target RGB while keeping the bicubic-filtered alpha. This prevents bicubic
            // ringing from pushing RGB channels past their intended monochrome hue (notably under
            // High Contrast).
            var renderPalette = monochromeTint.HasValue
                ? TrayIconPalette.ForSystem(Color.White)
                : colours;

            if (state == TrayIconState.Processing)
            {
                DrawSweep(canvas, supersampledSize, renderPalette, rotationDegrees);
            }
            else
            {
                DrawWaveformLips(canvas, supersampledSize, size, state, renderPalette);
            }
        }

        var output = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var outputCanvas = Graphics.FromImage(output))
        {
            outputCanvas.InterpolationMode = InterpolationMode.HighQualityBicubic;
            outputCanvas.SmoothingMode = SmoothingMode.AntiAlias;
            outputCanvas.PixelOffsetMode = PixelOffsetMode.HighQuality;
            outputCanvas.CompositingQuality = CompositingQuality.HighQuality;
            outputCanvas.Clear(Color.Transparent);
            outputCanvas.DrawImage(
                highRes,
                new Rectangle(0, 0, size, size),
                new Rectangle(0, 0, supersampledSize, supersampledSize),
                GraphicsUnit.Pixel);
        }

        if (monochromeTint is { } tint)
        {
            ApplyMonochromeTint(output, tint);
        }

        if (showUpdateBadge)
        {
            DrawUpdateBadgeDot(output, size, colours.ResolveUpdateBadgeColor());
        }

        return output;
    }

    private static void DrawUpdateBadgeDot(Bitmap output, int targetSize, Color badgeColor)
    {
        var supersampledSize = targetSize * SupersampleFactor;
        var diameter = Math.Max(16f, supersampledSize * 0.28f);
        var margin = Math.Max(2f, supersampledSize * 0.04f);
        var dotX = supersampledSize - diameter - margin;
        var dotY = margin;
        var haloExpand = Math.Max(2f, SupersampleFactor * 1.1f);

        using (var cutout = Graphics.FromImage(output))
        {
            cutout.SmoothingMode = SmoothingMode.AntiAlias;
            cutout.CompositingMode = CompositingMode.SourceCopy;
            using var transparentBrush = new SolidBrush(Color.Transparent);
            cutout.FillEllipse(
                transparentBrush,
                (dotX - haloExpand) / SupersampleFactor,
                (dotY - haloExpand) / SupersampleFactor,
                (diameter + (haloExpand * 2f)) / SupersampleFactor,
                (diameter + (haloExpand * 2f)) / SupersampleFactor);
        }

        using var badgeLayer = new Bitmap(supersampledSize, supersampledSize, PixelFormat.Format32bppPArgb);
        using (var badgeCanvas = Graphics.FromImage(badgeLayer))
        {
            badgeCanvas.SmoothingMode = SmoothingMode.AntiAlias;
            badgeCanvas.PixelOffsetMode = PixelOffsetMode.HighQuality;
            badgeCanvas.CompositingQuality = CompositingQuality.HighQuality;
            badgeCanvas.Clear(Color.Transparent);
            // Render in pure white before bicubic downsampling and ApplyMonochromeTint so both
            // Brand amber (#FFB830) and High Contrast system colours keep exact RGB on anti-aliased edges.
            using var dotBrush = new SolidBrush(Color.White);
            badgeCanvas.FillEllipse(dotBrush, dotX, dotY, diameter, diameter);
        }

        using var badgeDownsampled = new Bitmap(targetSize, targetSize, PixelFormat.Format32bppArgb);
        using (var badgeDownsampleCanvas = Graphics.FromImage(badgeDownsampled))
        {
            badgeDownsampleCanvas.InterpolationMode = InterpolationMode.HighQualityBicubic;
            badgeDownsampleCanvas.SmoothingMode = SmoothingMode.AntiAlias;
            badgeDownsampleCanvas.PixelOffsetMode = PixelOffsetMode.HighQuality;
            badgeDownsampleCanvas.CompositingQuality = CompositingQuality.HighQuality;
            badgeDownsampleCanvas.Clear(Color.Transparent);
            badgeDownsampleCanvas.DrawImage(
                badgeLayer,
                new Rectangle(0, 0, targetSize, targetSize),
                new Rectangle(0, 0, supersampledSize, supersampledSize),
                GraphicsUnit.Pixel);
        }

        ApplyMonochromeTint(badgeDownsampled, badgeColor);

        using var outputCanvas = Graphics.FromImage(output);
        outputCanvas.CompositingMode = CompositingMode.SourceOver;
        outputCanvas.DrawImage(
            badgeDownsampled,
            new Rectangle(0, 0, targetSize, targetSize),
            new Rectangle(0, 0, targetSize, targetSize),
            GraphicsUnit.Pixel);
    }

    private static Color? ResolveMonochromeTint(TrayIconState state, TrayIconPalette colours)
    {
        switch (state)
        {
            case TrayIconState.Idle:
                return colours.Idle;
            case TrayIconState.Error:
                return colours.Fault;
            default:
                if (colours.Spectrum.Length == 0)
                {
                    return colours.Idle;
                }

                var first = colours.Spectrum[0];
                return colours.Spectrum.All(c => c.ToArgb() == first.ToArgb()) ? first : null;
        }
    }

    private static void ApplyMonochromeTint(Bitmap bitmap, Color tint)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            var byteCount = Math.Abs(data.Stride) * data.Height;
            var pixels = new byte[byteCount];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, pixels, 0, byteCount);

            for (var y = 0; y < data.Height; y++)
            {
                var rowOffset = y * data.Stride;
                for (var x = 0; x < data.Width; x++)
                {
                    var idx = rowOffset + (x * 4);
                    var alpha = pixels[idx + 3];
                    if (alpha == 0)
                    {
                        continue;
                    }

                    // Preserve the bicubic-filtered alpha (scaled by tint.A if translucent).
                    pixels[idx] = tint.B;
                    pixels[idx + 1] = tint.G;
                    pixels[idx + 2] = tint.R;
                    pixels[idx + 3] = (byte)((alpha * tint.A) / 255);
                }
            }

            System.Runtime.InteropServices.Marshal.Copy(pixels, 0, data.Scan0, byteCount);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    private static void DrawWaveformLips(
        Graphics canvas, int canvasSize, int targetSize, TrayIconState state, TrayIconPalette colours)
    {
        var compact = targetSize <= 20;
        var upper = (state == TrayIconState.Error, compact) switch
        {
            (true, true) => CompactErrorUpperLipNormalized,
            (true, false) => ErrorUpperLipNormalized,
            (false, true) => CompactUpperLipNormalized,
            (false, false) => UpperLipNormalized,
        };
        var lower = (state == TrayIconState.Error, compact) switch
        {
            (true, true) => CompactErrorLowerLipNormalized,
            (true, false) => ErrorLowerLipNormalized,
            (false, true) => CompactLowerLipNormalized,
            (false, false) => LowerLipNormalized,
        };

        // Idle is slightly more compact than Recording so the two remain shape-distinct under High Contrast
        // while keeping the exact Cupid's-bow two-row lips silhouette and crisp mouth gap.
        var markScale = state is TrayIconState.Idle or TrayIconState.Meeting ? 0.80f : 0.92f;
        var markWidth = canvasSize * markScale;
        var markHeight = markWidth * (MarkHeight / MarkWidth);
        var markLeft = (canvasSize - markWidth) / 2f;
        var markTop = (canvasSize - markHeight) / 2f;

        var columns = upper.Length;
        var barToGapRatio = compact ? CompactBarToGapRatio : BarToGapRatio;
        var totalGapUnits = (columns * barToGapRatio) + (columns - 1);
        var gap = markWidth / totalGapUnits;
        var barWidth = gap * barToGapRatio;
        var columnPitch = barWidth + gap;
        var cornerRadius = Math.Max(1f, barWidth / 3f);

        for (var col = 0; col < columns; col++)
        {
            var x = markLeft + (col * columnPitch);

            var upperColor = ResolveLipColor(state, colours, col, isLower: false, compact);
            var lowerColor = ResolveLipColor(state, colours, col, isLower: true, compact);

            FillLipBar(canvas, x, markTop + (upper[col].Top * markHeight), barWidth, upper[col].Height * markHeight, cornerRadius, upperColor);
            FillLipBar(canvas, x, markTop + (lower[col].Top * markHeight), barWidth, lower[col].Height * markHeight, cornerRadius, lowerColor);
        }

        if (state == TrayIconState.Meeting)
        {
            DrawMeetingDot(canvas, canvasSize, colours.Spectrum.Length == 0 ? colours.Idle : colours.Spectrum[0]);
        }
    }

    // The dot keeps a recording meeting apart from an idle icon where High Contrast leaves one colour.
    private static void DrawMeetingDot(Graphics canvas, int canvasSize, Color colour)
    {
        var diameter = canvasSize * 0.34f;
        var halo = canvasSize * 0.05f;
        var corner = canvasSize - diameter;
        var mode = canvas.CompositingMode;
        canvas.CompositingMode = CompositingMode.SourceCopy;
        using (var clear = new SolidBrush(Color.Transparent))
        {
            canvas.FillEllipse(clear, corner - halo, corner - halo, diameter + (halo * 2f), diameter + (halo * 2f));
        }

        canvas.CompositingMode = mode;
        using var brush = new SolidBrush(colour);
        canvas.FillEllipse(brush, corner, corner, diameter, diameter);
    }

    private static Color ResolveLipColor(
        TrayIconState state, TrayIconPalette colours, int column, bool isLower, bool compact)
    {
        if (state == TrayIconState.Error)
        {
            return colours.Fault;
        }

        // A recording meeting is half coloured: the upper lip in the spectrum, the lower one at rest.
        var coloured = state == TrayIconState.Recording || (state == TrayIconState.Meeting && !isLower);
        if (!coloured || colours.Spectrum.Length == 0)
        {
            return colours.Idle;
        }

        var index = (compact, isLower) switch
        {
            (true, true) => CompactLowerSpectrumOrder[column % CompactLowerSpectrumOrder.Length],
            (true, false) => CompactUpperSpectrumOrder[column % CompactUpperSpectrumOrder.Length],
            (false, true) => LowerSpectrumOrder[column % LowerSpectrumOrder.Length],
            (false, false) => column,
        };
        return colours.Spectrum[index % colours.Spectrum.Length];
    }

    private static void FillLipBar(
        Graphics canvas, float x, float y, float width, float height, float radius, Color colour)
    {
        using var brush = new SolidBrush(colour);
        using var path = RoundedBar(x, y, width, height, radius);
        canvas.FillPath(brush, path);
    }

    /// <summary>The rotating spectrum sweep that says work is under way.</summary>
    private static void DrawSweep(
        Graphics canvas, int size, TrayIconPalette colours, double rotationDegrees)
    {
        var thickness = Math.Max(1.5f * SupersampleFactor, size / 7f);
        var inset = thickness / 2f;
        var box = new RectangleF(inset, inset, size - thickness, size - thickness);
        const float sweep = 360f / 9f;
        for (var index = 0; index < 9; index++)
        {
            var colour = colours.Spectrum[index % colours.Spectrum.Length];
            var alpha = (int)(255 * (0.25 + (0.75 * index / 8.0)));
            using var pen = new Pen(Color.FromArgb(alpha, colour), thickness)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
            };
            canvas.DrawArc(pen, box, (float)rotationDegrees + (index * sweep), sweep);
        }
    }

    private static GraphicsPath RoundedBar(float x, float y, float width, float height, float radius)
    {
        var path = new GraphicsPath();
        var cap = Math.Min(radius, Math.Min(width, height) / 2f);
        if (cap <= 0.5f)
        {
            path.AddRectangle(new RectangleF(x, y, width, height));
            return path;
        }

        var diameter = cap * 2f;
        path.AddArc(x, y, diameter, diameter, 180, 90);
        path.AddArc(x + width - diameter, y, diameter, diameter, 270, 90);
        path.AddArc(x + width - diameter, y + height - diameter, diameter, diameter, 0, 90);
        path.AddArc(x, y + height - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}
