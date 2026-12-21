using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace EnviousWispr.App.Overlay;

/// <summary>
/// Manages hot-path recording visuals (Rainbow Lips, Level Rail, Reading Well meter and viewport)
/// with pre-allocated brushes, cached geometry, and delta-gated per-frame property writes.
/// </summary>
internal sealed class OverlayRecordingSurface
{
    public const int CapsuleHorizontalPadding = 14;
    public const double LevelRailBarsWidth = 118;
    public const int ReadingWellWidth = 400;
    public const int ReadingWellHeaderHeight = 36;
    private const double FrameBorderThickness = 1;
    private const double PreviewLineHeight = 21;
    private const int PreviewMaxLines = 5;
    private const double PreviewFadeFraction = 0.22;
    private const double ScaleDeltaEpsilon = 0.002;
    private const double TransformDeltaEpsilon = 0.05;
    private const float LevelDeltaEpsilon = 0.002f;
    private const double SmoothingResponsePerSecond = 24.0;

    private static readonly Thickness ReadingWellInsets = new(16, 12, 16, 15);
    private static readonly int[] LipsSpectrumColorIndices =
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 7, 6, 5, 4, 3, 2, 1, 0, 8];

    private readonly Canvas _lipsMark;
    private readonly StackPanel _levelBars;
    private readonly StackPanel _wellMeter;
    private readonly Border _previewWell;
    private readonly Canvas _previewViewport;
    private readonly TextBlock _previewText;
    private readonly Border _previewFade;
    private readonly Border _distressRedProbe;
    private readonly Border _mutedIconProbe;
    private readonly StackPanel _lipsSpectrumPalette;

    private readonly Border?[] _lipsBars;
    private readonly ScaleTransform?[] _lipsScaleTransforms;
    private readonly TranslateTransform?[] _lipsTranslateTransforms;
    private readonly Border?[] _levelBarElements;
    private readonly Border?[] _wellMeterElements;
    private readonly ScaleTransform?[] _levelBarScales;
    private readonly ScaleTransform?[] _wellMeterScales;
    private readonly SolidColorBrush?[] _levelBarBrushes;
    private readonly SolidColorBrush?[] _wellMeterBrushes;
    private readonly double[] _displayedLevelBarScales;
    private readonly double[] _displayedWellMeterScales;
    private readonly double[] _lastLevelBarScales;
    private readonly double[] _lastWellMeterScales;
    private readonly double[] _lipsLastTop;
    private readonly double[] _lipsLastScale;
    private readonly RectangleGeometry _previewClipGeometry = new();
    private readonly Windows.UI.Color[] _sweepStops = new Windows.UI.Color[RecordingPillGeometry.SpectrumStops];

    private double _lipsLastSize = -1;
    private double _lastClipWidth = -1;
    private double _lastClipHeight = -1;
    private float _lastDrawnLevel = -1f;
    private float _displayedLipsLevel;
    private TimeSpan? _lastSmoothingTimestamp;

    public OverlayRecordingSurface(
        Canvas lipsMark,
        StackPanel levelBars,
        StackPanel wellMeter,
        Border previewWell,
        Canvas previewViewport,
        TextBlock previewText,
        Border previewFade,
        Border distressRedProbe,
        Border mutedIconProbe,
        StackPanel lipsSpectrumPalette)
    {
        _lipsMark = lipsMark;
        _levelBars = levelBars;
        _wellMeter = wellMeter;
        _previewWell = previewWell;
        _previewViewport = previewViewport;
        _previewText = previewText;
        _previewFade = previewFade;
        _distressRedProbe = distressRedProbe;
        _mutedIconProbe = mutedIconProbe;
        _lipsSpectrumPalette = lipsSpectrumPalette;

        var lipsCount = Math.Min(_lipsMark.Children.Count, RecordingPillGeometry.LipsBarCount);
        _lipsBars = new Border?[lipsCount];
        _lipsScaleTransforms = new ScaleTransform?[lipsCount];
        _lipsTranslateTransforms = new TranslateTransform?[lipsCount];
        _lipsLastTop = new double[lipsCount];
        _lipsLastScale = new double[lipsCount];
        for (var i = 0; i < lipsCount; i++)
        {
            _lipsLastTop[i] = double.NaN;
            _lipsLastScale[i] = double.NaN;
            if (_lipsMark.Children[i] is Border lipsBar)
            {
                _lipsBars[i] = lipsBar;
                var scale = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
                var translate = new TranslateTransform { X = 0, Y = 0 };
                var group = new TransformGroup();
                group.Children.Add(scale);
                group.Children.Add(translate);
                lipsBar.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.0);
                lipsBar.RenderTransform = group;
                _lipsScaleTransforms[i] = scale;
                _lipsTranslateTransforms[i] = translate;
            }
        }

        (_levelBarElements, _levelBarScales, _levelBarBrushes, _lastLevelBarScales, _displayedLevelBarScales) =
            InitializeMeter(_levelBars);
        (_wellMeterElements, _wellMeterScales, _wellMeterBrushes, _lastWellMeterScales, _displayedWellMeterScales) =
            InitializeMeter(_wellMeter);

        _previewViewport.Clip = _previewClipGeometry;
        ApplySpectrumSweep();
    }

    public float LastDrawnLevel => Math.Max(0f, _lastDrawnLevel);

    public void DrawLips(float level, bool force = false)
    {
        var size = _lipsMark.Width;
        if (!force
            && Math.Abs(size - _lipsLastSize) < 0.01
            && _lastDrawnLevel >= 0f
            && Math.Abs(level - _lastDrawnLevel) < LevelDeltaEpsilon)
        {
            return;
        }

        var sizeChanged = Math.Abs(size - _lipsLastSize) >= 0.01;
        var corner = sizeChanged ? new CornerRadius(RecordingPillGeometry.LipsCornerRadius(size)) : default;
        var baseHeight = Math.Max(1.0, size);
        _lipsLastSize = size;
        _lastDrawnLevel = level;
        if (force)
        {
            _displayedLipsLevel = level;
        }

        for (var index = 0; index < _lipsBars.Length; index++)
        {
            if (_lipsBars[index] is not { } bar
                || _lipsScaleTransforms[index] is not { } scale
                || _lipsTranslateTransforms[index] is not { } translate)
            {
                continue;
            }

            var rect = RecordingPillGeometry.LipsBar(index, level, size);
            if (sizeChanged)
            {
                Canvas.SetLeft(bar, rect.X);
                Canvas.SetTop(bar, 0);
                bar.Width = rect.Width;
                bar.Height = baseHeight;
                bar.CornerRadius = corner;
            }

            if (sizeChanged || double.IsNaN(_lipsLastTop[index]) || Math.Abs(rect.Y - _lipsLastTop[index]) >= TransformDeltaEpsilon)
            {
                translate.Y = rect.Y;
                _lipsLastTop[index] = rect.Y;
            }

            var targetScaleY = rect.Height / baseHeight;
            if (sizeChanged || double.IsNaN(_lipsLastScale[index]) || Math.Abs(targetScaleY - _lipsLastScale[index]) >= ScaleDeltaEpsilon)
            {
                scale.ScaleY = targetScaleY;
                _lipsLastScale[index] = targetScaleY;
            }
        }
    }

    public void ApplyLipsColoring(bool distress, bool silentMic = false)
    {
        var redBrush = _distressRedProbe.Background;
        var mutedBrush = _mutedIconProbe.Background;
        for (var index = 0; index < _lipsBars.Length; index++)
        {
            if (_lipsBars[index] is not { } bar)
            {
                continue;
            }

            if (distress && redBrush is not null)
            {
                bar.Background = redBrush;
            }
            else if (silentMic && mutedBrush is not null)
            {
                bar.Background = mutedBrush;
            }
            else
            {
                var paletteIndex = LipsSpectrumColorIndices[index];
                if (paletteIndex >= 0
                    && paletteIndex < _lipsSpectrumPalette.Children.Count
                    && _lipsSpectrumPalette.Children[paletteIndex] is Border swatch)
                {
                    bar.Background = swatch.Background;
                }
            }
        }
    }

    public void ApplySpectrumSweep(bool silentMic = false)
    {
        if (silentMic)
        {
            var mutedColor = (_mutedIconProbe.Background as SolidColorBrush)?.Color
                ?? Windows.UI.Color.FromArgb(255, 158, 155, 168);
            SetMeterMutedColors(_levelBarBrushes, mutedColor);
            SetMeterMutedColors(_wellMeterBrushes, mutedColor);
            return;
        }

        for (var index = 0; index < _sweepStops.Length; index++)
        {
            if (index >= _lipsSpectrumPalette.Children.Count
                || _lipsSpectrumPalette.Children[index] is not Border { Background: SolidColorBrush brush })
            {
                return;
            }

            _sweepStops[index] = brush.Color;
        }

        UpdateSweepColors(_levelBarBrushes, _sweepStops);
        UpdateSweepColors(_wellMeterBrushes, _sweepStops);
    }

    public void FlattenMetersForSilence()
    {
        _lastSmoothingTimestamp = null;
        DrawFlatMeter(_levelBarScales, _lastLevelBarScales, _displayedLevelBarScales);
        DrawFlatMeter(_wellMeterScales, _lastWellMeterScales, _displayedWellMeterScales);
    }

    public void DrawSampleLevelRailForPreview()
    {
        for (var index = 0; index < _levelBarScales.Length; index++)
        {
            if (_levelBarScales[index] is not { } scale)
            {
                continue;
            }

            var wave = (float)(0.25 + 0.55 * Math.Abs(Math.Sin(index * 0.45)));
            var nextScale = MeterBarScale(wave);
            if (double.IsNaN(_lastLevelBarScales[index]) || Math.Abs(nextScale - _lastLevelBarScales[index]) >= ScaleDeltaEpsilon)
            {
                scale.ScaleY = nextScale;
                _lastLevelBarScales[index] = nextScale;
                _displayedLevelBarScales[index] = nextScale;
            }
        }
    }

    public void DrawLevelHistory(RecordingPillDesign activeDesign, RecordingLevelHistory history)
    {
        switch (activeDesign)
        {
            case RecordingPillDesign.LevelRail:
                DrawMeter(_levelBarScales, _lastLevelBarScales, _displayedLevelBarScales, history.Levels);
                break;
            case RecordingPillDesign.ReadingWell:
                DrawMeter(_wellMeterScales, _lastWellMeterScales, _displayedWellMeterScales, history.Levels);
                break;
        }
    }

    public void DrawLevelHistory(
        RecordingPillDesign activeDesign,
        RecordingLevelHistory history,
        TimeSpan monotonicTimestamp)
    {
        history.AdvanceDrainIfStalled(monotonicTimestamp);
        DrawLevelHistory(activeDesign, history);
    }

    public void AdvanceMeterDrainIfStalled(
        RecordingPillDesign activeDesign,
        RecordingLevelHistory history,
        TimeSpan monotonicTimestamp)
    {
        if (history.AdvanceDrainIfStalled(monotonicTimestamp))
        {
            DrawLevelHistory(activeDesign, history);
        }
    }

    public void AdvanceFrame60Fps(
        RecordingPillDesign activeDesign,
        RecordingLevelHistory history,
        TimeSpan monotonicTimestamp,
        float currentLevel,
        bool silentMic,
        bool drawLips)
    {
        var dtSeconds = _lastSmoothingTimestamp is { } prev
            ? Math.Clamp((monotonicTimestamp - prev).TotalSeconds, 0.0, 0.1)
            : 1.0 / 60.0;
        _lastSmoothingTimestamp = monotonicTimestamp;
        var alpha = 1.0 - Math.Exp(-SmoothingResponsePerSecond * dtSeconds);

        if (drawLips)
        {
            var targetLips = silentMic ? 0f : currentLevel;
            _displayedLipsLevel = (float)SmoothStep(_displayedLipsLevel, targetLips, alpha);
            DrawLips(_displayedLipsLevel);
        }

        if (silentMic)
        {
            FlattenMetersForSilence();
            return;
        }

        switch (activeDesign)
        {
            case RecordingPillDesign.LevelRail:
                DrawSmoothedMeter(_levelBarScales, _lastLevelBarScales, _displayedLevelBarScales, history.Levels, alpha);
                break;
            case RecordingPillDesign.ReadingWell:
                DrawSmoothedMeter(_wellMeterScales, _lastWellMeterScales, _displayedWellMeterScales, history.Levels, alpha);
                break;
        }
    }

    public void ResetLevelVisuals(RecordingLevelHistory history)
    {
        _lastSmoothingTimestamp = null;
        _displayedLipsLevel = 0f;
        ApplyLipsColoring(distress: false, silentMic: false);
        ApplySpectrumSweep(silentMic: false);
        DrawLips(0f, force: true);
        DrawMeter(_levelBarScales, _lastLevelBarScales, _displayedLevelBarScales, history.Levels);
        DrawMeter(_wellMeterScales, _lastWellMeterScales, _displayedWellMeterScales, history.Levels);
    }

    public (int Width, int Height) ComputeReadingWellSize(string? previewText, int noticeExtraHeight)
    {
        if (previewText is null)
        {
            _previewWell.Visibility = Visibility.Collapsed;
            _previewFade.Visibility = Visibility.Collapsed;
            return (ReadingWellWidth, ReadingWellHeaderHeight + noticeExtraHeight);
        }

        _previewWell.Visibility = Visibility.Visible;
        var textWidth = ReadingWellWidth - FrameBorderThickness * 2 - ReadingWellInsets.Left - ReadingWellInsets.Right;
        _previewText.Width = textWidth;
        _previewText.Measure(new Windows.Foundation.Size(textWidth, double.PositiveInfinity));
        var natural = _previewText.DesiredSize.Height;
        if (natural <= 0)
        {
            var estimatedLines = Math.Max(1, (previewText.Length + 43) / 44);
            natural = estimatedLines * PreviewLineHeight;
        }

        var cap = PreviewLineHeight * PreviewMaxLines;
        var viewport = Math.Min(natural, cap);
        _previewViewport.Width = textWidth;
        _previewViewport.Height = viewport;

        if (Math.Abs(textWidth - _lastClipWidth) >= 0.05 || Math.Abs(viewport - _lastClipHeight) >= 0.05)
        {
            _previewClipGeometry.Rect = new Windows.Foundation.Rect(0, 0, textWidth, viewport);
            _lastClipWidth = textWidth;
            _lastClipHeight = viewport;
        }

        Canvas.SetTop(_previewText, viewport - natural);
        _previewFade.Width = textWidth;
        _previewFade.Height = viewport * PreviewFadeFraction;
        _previewFade.Visibility = natural > cap + 0.5 ? Visibility.Visible : Visibility.Collapsed;

        var totalHeight = (int)Math.Ceiling(
            ReadingWellHeaderHeight + 1 + ReadingWellInsets.Top + viewport + ReadingWellInsets.Bottom + noticeExtraHeight);
        return (ReadingWellWidth, totalHeight);
    }

    private static (Border?[] Elements, ScaleTransform?[] Scales, SolidColorBrush?[] Brushes, double[] LastScales, double[] DisplayedScales)
        InitializeMeter(StackPanel strip)
    {
        var count = strip.Children.Count;
        var stripHeight = Math.Max(1.0, strip.Height);
        var flatScale = MeterBarScale(0f);
        var elements = new Border?[count];
        var scales = new ScaleTransform?[count];
        var brushes = new SolidColorBrush?[count];
        var lastScales = new double[count];
        var displayedScales = new double[count];
        for (var index = 0; index < count; index++)
        {
            lastScales[index] = double.NaN;
            displayedScales[index] = flatScale;
            if (strip.Children[index] is Border bar)
            {
                elements[index] = bar;
                bar.Height = stripHeight;
                bar.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
                var scale = new ScaleTransform { ScaleX = 1.0, ScaleY = flatScale };
                bar.RenderTransform = scale;
                scales[index] = scale;

                var initialColor = (bar.Background as SolidColorBrush)?.Color
                    ?? Windows.UI.Color.FromArgb(255, 255, 255, 255);
                var persistentBrush = new SolidColorBrush(initialColor);
                brushes[index] = persistentBrush;
                bar.Background = persistentBrush;
            }
        }

        return (elements, scales, brushes, lastScales, displayedScales);
    }

    internal static double MeterBarScale(float level)
    {
        var clamped = float.IsNaN(level) ? 0d : Math.Clamp(level, 0f, 1f);
        return RecordingPillGeometry.MeterSilenceFraction + RecordingPillGeometry.MeterPeakFraction * clamped;
    }

    internal static double SmoothStep(double current, double target, double alpha) =>
        Math.Abs(target - current) < 0.0005 ? target : current + (target - current) * Math.Clamp(alpha, 0.0, 1.0);

    private static void UpdateSweepColors(SolidColorBrush?[] brushes, Windows.UI.Color[] stops)
    {
        var count = brushes.Length;
        for (var index = 0; index < count; index++)
        {
            if (brushes[index] is not { } brush)
            {
                continue;
            }

            var (lower, upper, fraction) = RecordingPillGeometry.SpectrumPosition(index, count);
            brush.Color = Blend(stops[lower], stops[upper], fraction);
        }
    }

    private static void SetMeterMutedColors(SolidColorBrush?[] brushes, Windows.UI.Color mutedColor)
    {
        for (var index = 0; index < brushes.Length; index++)
        {
            if (brushes[index] is { } brush && brush.Color != mutedColor)
            {
                brush.Color = mutedColor;
            }
        }
    }

    private static void DrawFlatMeter(
        ScaleTransform?[] scales,
        double[] lastScales,
        double[] displayedScales)
    {
        var flatScale = MeterBarScale(0f);
        for (var index = 0; index < scales.Length; index++)
        {
            displayedScales[index] = flatScale;
            if (scales[index] is not { } scale)
            {
                continue;
            }

            if (double.IsNaN(lastScales[index]) || Math.Abs(flatScale - lastScales[index]) >= ScaleDeltaEpsilon)
            {
                scale.ScaleY = flatScale;
                lastScales[index] = flatScale;
            }
        }
    }

    private static void DrawMeter(
        ScaleTransform?[] scales,
        double[] lastScales,
        double[] displayedScales,
        IReadOnlyList<float> levels)
    {
        for (var index = 0; index < scales.Length; index++)
        {
            var sample = index < levels.Count ? levels[index] : 0f;
            var nextScale = MeterBarScale(sample);
            displayedScales[index] = nextScale;
            if (scales[index] is not { } scale)
            {
                continue;
            }

            if (double.IsNaN(lastScales[index]) || Math.Abs(nextScale - lastScales[index]) >= ScaleDeltaEpsilon)
            {
                scale.ScaleY = nextScale;
                lastScales[index] = nextScale;
            }
        }
    }

    private static void DrawSmoothedMeter(
        ScaleTransform?[] scales,
        double[] lastScales,
        double[] displayedScales,
        IReadOnlyList<float> levels,
        double alpha)
    {
        for (var index = 0; index < scales.Length; index++)
        {
            var sample = index < levels.Count ? levels[index] : 0f;
            var targetScale = MeterBarScale(sample);
            var smoothed = SmoothStep(displayedScales[index], targetScale, alpha);
            displayedScales[index] = smoothed;
            if (scales[index] is not { } scale)
            {
                continue;
            }

            if (double.IsNaN(lastScales[index]) || Math.Abs(smoothed - lastScales[index]) >= ScaleDeltaEpsilon)
            {
                scale.ScaleY = smoothed;
                lastScales[index] = smoothed;
            }
        }
    }

    private static Windows.UI.Color Blend(Windows.UI.Color from, Windows.UI.Color to, double amount)
    {
        static byte Mix(byte a, byte b, double t) => (byte)Math.Round(a + (b - a) * t);
        return Microsoft.UI.ColorHelper.FromArgb(
            Mix(from.A, to.A, amount),
            Mix(from.R, to.R, amount),
            Mix(from.G, to.G, amount),
            Mix(from.B, to.B, amount));
    }
}
