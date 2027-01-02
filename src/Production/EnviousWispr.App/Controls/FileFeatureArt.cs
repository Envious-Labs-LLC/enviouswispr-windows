using System.Diagnostics;
using EnviousWispr.Core.Localization;
using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace EnviousWispr.App.Controls;

// The pictures of Transcribe a File (#924). Shapes are built once and only moved, faded or recoloured per frame.
// The maths is FileFeatureMotion's.

/// <summary>
/// The one timer of a view with moving pictures: about 30 frames a second, and only while the view is loaded,
/// shown, its window not minimised and motion is on. With motion off the pictures get a null time: the still.
/// </summary>
internal sealed class FileMotionClock
{
    private readonly FrameworkElement _view;
    private readonly Action<double?> _draw;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Stopwatch _time = new();
    private XamlRoot? _root;
    private bool _motion;
    private bool _loaded;

    public FileMotionClock(FrameworkElement view, Action<double?> draw)
    {
        _view = view;
        _draw = draw;
        _timer.Tick += (_, _) => _draw(_time.Elapsed.TotalSeconds);
        view.Loaded += OnLoaded;
        view.Unloaded += OnUnloaded;
    }

    /// <summary>The time of the frame on screen now, or null for the still.</summary>
    public double? Now => _motion ? _time.Elapsed.TotalSeconds : null;

    public void SetMotion(bool motion)
    {
        _motion = motion;
        Sync();
        if (!motion)
        {
            _draw(null);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_loaded)
        {
            _loaded = true;
            _view.LayoutUpdated += OnLayoutUpdated;
            _root = _view.XamlRoot;
            if (_root is not null)
            {
                _root.Changed += OnRootChanged;
            }
        }

        Sync();
        _draw(Now);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        _view.LayoutUpdated -= OnLayoutUpdated;
        if (_root is not null)
        {
            _root.Changed -= OnRootChanged;
            _root = null;
        }

        _timer.Stop();
        _time.Stop();
    }

    private void OnLayoutUpdated(object? sender, object e) => Sync();

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Sync();

    private void Sync()
    {
        var run = _motion && _loaded && _root?.IsHostVisible != false && IsShown(_view);
        if (run == _timer.IsEnabled)
        {
            return;
        }

        if (run)
        {
            _time.Start();
            _timer.Start();
        }
        else
        {
            _timer.Stop();
            _time.Stop();
        }
    }

    private static bool IsShown(DependencyObject view)
    {
        for (DependencyObject? current = view; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is UIElement { Visibility: Visibility.Collapsed })
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>A decorative picture: silent to a screen reader, rebuilt when the theme changes.</summary>
internal abstract partial class FileArt : Grid
{
    private bool _built;
    private double? _time;

    protected FileArt()
    {
        IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Loaded += (_, _) =>
        {
            ThemeResourceLookup.HighContrastChanged += OnHighContrastChanged;
            Rebuild();
        };
        Unloaded += (_, _) => ThemeResourceLookup.HighContrastChanged -= OnHighContrastChanged;
        ActualThemeChanged += (_, _) => Rebuild();
    }

    /// <summary>Draws the picture at a time, or its still picture for null.</summary>
    public void Draw(double? time)
    {
        _time = time;
        if (_built)
        {
            Apply(time);
        }
    }

    protected abstract void Build();

    protected abstract void Apply(double? time);

    protected Brush Brush(string key) =>
        ThemeResourceLookup.Resolve<Brush>(this, key) ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    /// <summary>A brush of the token's colour that a picture may fade on its own.</summary>
    protected SolidColorBrush Copy(string key) =>
        new((Brush(key) as SolidColorBrush)?.Color ?? Microsoft.UI.Colors.Transparent);

    private void OnHighContrastChanged() => DispatcherQueue.TryEnqueue(Rebuild);

    private void Rebuild()
    {
        Children.Clear();
        _built = false;
        Build();
        _built = true;
        Apply(_time);
    }

    protected static T At<T>(Canvas canvas, T element, double x, double y)
        where T : UIElement
    {
        Canvas.SetLeft(element, x);
        Canvas.SetTop(element, y);
        canvas.Children.Add(element);
        return element;
    }

    protected static Rectangle Box(double width, double height, double radius, Brush fill) => new()
    {
        Width = width,
        Height = height,
        RadiusX = radius,
        RadiusY = radius,
        Fill = fill,
    };

    protected static Ellipse Dot(double size, Brush fill) => new() { Width = size, Height = size, Fill = fill };

    protected static TextBlock Words(string text, double size, Brush ink)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = size,
            Foreground = ink,
            TextWrapping = TextWrapping.NoWrap,
        };
        AutomationProperties.SetAccessibilityView(block, AccessibilityView.Raw);
        return block;
    }

    protected static Point P(double x, double y) => new(x, y);

    protected static PathGeometry Figure(Point start, bool closed, params PathSegment[] segments)
    {
        var figure = new PathFigure { StartPoint = start, IsClosed = closed };
        foreach (var segment in segments)
        {
            figure.Segments.Add(segment);
        }

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    protected static LineSegment Line(double x, double y) => new() { Point = P(x, y) };

    protected static QuadraticBezierSegment Quad(double cx, double cy, double x, double y) =>
        new() { Point1 = P(cx, cy), Point2 = P(x, y) };

    protected static BezierSegment Curve(Point one, Point two, Point end) => new() { Point1 = one, Point2 = two, Point3 = end };

    protected static Path Stroked(Geometry geometry, Brush stroke, double thickness) => new()
    {
        Data = geometry,
        Stroke = stroke,
        StrokeThickness = thickness,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        StrokeLineJoin = PenLineJoin.Round,
    };

    protected static Viewbox Fit(UIElement drawing) => new() { Child = drawing, Stretch = Stretch.Uniform };
}

/// <summary>Card 1: filler words crossed out, a wand, and the clean words.</summary>
internal sealed partial class FilePolishPicture : FileArt
{
    private static readonly (double Font, double Width, double Height)[] Sizes = [(20, 82, 92), (18, 60, 68), (14, 44, 50)];

    private StackPanel _filler = null!;
    private StackPanel _clean = null!;
    private TranslateTransform _fillerDrop = null!;
    private readonly ScaleTransform[] _strikes = new ScaleTransform[2];
    private readonly TextBlock[] _words = new TextBlock[4];
    private readonly TextBlock[] _cleanLines = new TextBlock[2];
    private Viewbox _wandBox = null!;
    private Ellipse _halo = null!;
    private Ellipse _glow = null!;
    private RotateTransform _tip = null!;
    private readonly Path[] _stars = new Path[3];
    private readonly ScaleTransform[] _starScales = new ScaleTransform[3];
    private Path _arrow = null!;
    private Path _head = null!;
    private Path _light = null!;
    private TranslateTransform _headShift = null!;
    private RectangleGeometry _arrowClip = new();
    private RectangleGeometry _lightClip = new();

    public FilePolishPicture()
    {
        SizeChanged += (_, _) => Arrange();
    }

    protected override void Build()
    {
        RowDefinitions.Clear();
        ColumnDefinitions.Clear();
        var ink = Brush("BrandTextPrimaryBrush");
        _fillerDrop = new TranslateTransform();
        _filler = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, RenderTransform = _fillerDrop };
        _filler.Children.Add(Struck(0, Loc.T("um... like,"), ink));
        _filler.Children.Add(Struck(1, Loc.T("you know..."), ink));

        _clean = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _cleanLines[0] = Clean(Loc.T("Clean,"), ink);
        _cleanLines[1] = Clean(Loc.T("ready text."), ink);
        _words[2] = _cleanLines[0];
        _words[3] = _cleanLines[1];
        _glow = new Ellipse { Fill = Fade("BrandAccentBrush", 0.24) };
        var cleanCell = new Grid();
        cleanCell.Children.Add(_glow);
        cleanCell.Children.Add(_clean);

        _wandBox = Fit(Wand());
        Children.Add(_filler);
        Children.Add(_wandBox);
        Children.Add(cleanCell);
        Arrange();
    }

    private Grid Struck(int index, string text, Brush ink)
    {
        var words = Words(text, 20, ink);
        _words[index] = words;
        var scale = new ScaleTransform();
        var line = new Rectangle { Height = 1.5, Fill = ink, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch, RenderTransform = scale };
        _strikes[index] = scale;
        var cell = new Grid { HorizontalAlignment = HorizontalAlignment.Center };
        cell.Children.Add(words);
        cell.Children.Add(line);
        return cell;
    }

    private static TextBlock Clean(string text, Brush ink)
    {
        var words = Words(text, 20, ink);
        words.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        words.HorizontalAlignment = HorizontalAlignment.Center;
        return words;
    }

    private RadialGradientBrush Fade(string key, double alpha)
    {
        var colour = Copy(key).Color;
        var brush = new RadialGradientBrush();
        brush.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb((byte)(alpha * 255), colour.R, colour.G, colour.B), Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0, colour.R, colour.G, colour.B), Offset = 1 });
        return brush;
    }

    // Drawn on the approved picture's own coordinates: x 135 to 213, y 36 to 120.
    private Canvas Wand()
    {
        var frame = new Canvas { Width = 78, Height = 84 };
        var art = new Canvas { RenderTransform = new TranslateTransform { X = -135, Y = -36 } };
        frame.Children.Add(art);
        var accent = Brush("BrandAccentBrush");

        _halo = At(art, Dot(60, Fade("BrandAccentBrush", 0.36)), 144, 44);

        _tip = new RotateTransform();
        var transform = new TransformGroup();
        transform.Children.Add(new RotateTransform { Angle = 45 });
        transform.Children.Add(new TranslateTransform { X = 11, Y = -11 });
        transform.Children.Add(_tip);
        // It tips about its lower end, where a hand would hold it.
        transform.Children.Add(new TranslateTransform { X = 164, Y = 79 });
        var wand = new Canvas { RenderTransform = transform };
        var rod = Box(6.8, 32, 2.2, Brush("BrandCardBgBrush"));
        rod.Stroke = accent;
        rod.StrokeThickness = 1.9;
        At(wand, rod, -3.4, -16);
        At(wand, Box(6.8, 1.9, 0, accent), -3.4, -9.45);
        art.Children.Add(wand);

        (double X, double Y, double Reach)[] stars = [(159, 58, 5), (169, 49.5, 3.6), (191, 79, 5.6)];
        for (var i = 0; i < stars.Length; i++)
        {
            var (x, y, s) = stars[i];
            var inner = s * 0.16;
            var shape = Figure(
                P(0, -s),
                true,
                Quad(inner, -inner, s, 0),
                Quad(inner, inner, 0, s),
                Quad(-inner, inner, -s, 0),
                Quad(-inner, -inner, 0, -s));
            _starScales[i] = new ScaleTransform();
            var place = new TransformGroup();
            place.Children.Add(_starScales[i]);
            place.Children.Add(new TranslateTransform { X = x, Y = y });
            _stars[i] = new Path { Data = shape, Fill = accent, RenderTransform = place };
            art.Children.Add(_stars[i]);
        }

        var colour = Copy("BrandAccentBrush").Color;
        var sweep = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = P(141, 0), EndPoint = P(195, 0) };
        sweep.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0, colour.R, colour.G, colour.B), Offset = 0 });
        sweep.GradientStops.Add(new GradientStop { Color = colour, Offset = 1 });
        _arrow = Stroked(Arc(), sweep, 3);
        // New ones for each drawing: Windows refuses a clip that another shape has had, and closes the app.
        _arrow.Clip = _arrowClip = new RectangleGeometry();
        art.Children.Add(_arrow);
        _headShift = new TranslateTransform();
        _head = Stroked(Figure(P(196.5, 94.5), false, Line(205.5, 108), Line(189.5, 111.5)), accent, 3);
        _head.RenderTransform = _headShift;
        art.Children.Add(_head);
        _light = Stroked(Arc(), Brush(ActualTheme == ElementTheme.Dark ? "BrandTextPrimaryBrush" : "BrandCardBgBrush"), 3);
        _light.Clip = _lightClip = new RectangleGeometry();
        art.Children.Add(_light);
        return frame;
    }

    private static PathGeometry Arc() => Figure(P(143, 111), false, Curve(P(157, 95), P(183, 93), P(204, 107)));

    // One row while it fits, in a smaller size if need be; then one part under the other.
    private void Arrange()
    {
        if (_filler is null || ActualWidth <= 0)
        {
            return;
        }

        var unbounded = new Size(double.PositiveInfinity, double.PositiveInfinity);
        var row = false;
        var chosen = Sizes[^1];
        foreach (var size in Sizes)
        {
            var widest = 0.0;
            foreach (var words in _words)
            {
                words.FontSize = size.Font;
                words.Measure(unbounded);
                widest = Math.Max(widest, words.DesiredSize.Width);
            }

            if ((widest * 2) + size.Width + 8 <= ActualWidth)
            {
                row = true;
                chosen = size;
                break;
            }
        }

        var font = row ? chosen.Font : 18;
        foreach (var words in _words)
        {
            words.FontSize = font;
        }

        _wandBox.Width = chosen.Width;
        _wandBox.Height = chosen.Height;
        if ((row && ColumnDefinitions.Count == 3) || (!row && RowDefinitions.Count == 3))
        {
            return;
        }

        ColumnDefinitions.Clear();
        RowDefinitions.Clear();
        for (var i = 0; i < 3; i++)
        {
            if (row)
            {
                ColumnDefinitions.Add(new ColumnDefinition { Width = i == 1 ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
            }
            else
            {
                RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }

            var child = (FrameworkElement)Children[i];
            SetColumn(child, row ? i : 0);
            SetRow(child, row ? 0 : i);
            child.VerticalAlignment = VerticalAlignment.Center;
        }

        ColumnSpacing = 4;
        RowSpacing = 4;
    }

    protected override void Apply(double? time)
    {
        var moment = FilePolishMoment.At(time);
        _filler.Opacity = moment.FillerOpacity;
        _fillerDrop.Y = moment.FillerDrop;
        _strikes[0].ScaleX = moment.FirstStrike;
        _strikes[1].ScaleX = moment.SecondStrike;
        _cleanLines[0].Opacity = moment.FirstCleanOpacity;
        _cleanLines[1].Opacity = moment.SecondCleanOpacity;
        _glow.Opacity = moment.Glow;
        _halo.Opacity = moment.Halo;
        _tip.Angle = moment.WandDegrees;
        for (var i = 0; i < _stars.Length; i++)
        {
            var pulse = time is { } t ? FileKeyframes.Swing(t + (i * 1.3), 1.95) : 0.5;
            _starScales[i].ScaleX = _starScales[i].ScaleY = 0.72 + (0.36 * pulse);
            _stars[i].Opacity = 0.55 + (0.45 * pulse);
        }

        _arrow.Opacity = moment.Arrow > 0 ? moment.ArrowOpacity : 0;
        _arrowClip.Rect = new Rect(138, 85, 5 + (63 * moment.Arrow), 32);
        _head.Opacity = moment.ArrowHead;
        _headShift.X = -4 * moment.ArrowHeadShift;
        _headShift.Y = -2 * moment.ArrowHeadShift;
        var from = Math.Max(0, (moment.LightPosition * 1.16) - 0.16);
        var to = Math.Min(1, moment.LightPosition * 1.16);
        _light.Opacity = to > from ? moment.LightOpacity : 0;
        _lightClip.Rect = new Rect(143 + (61 * from), 85, Math.Max(0, 61 * (to - from)), 32);
    }
}

/// <summary>Card 2: two waves, their names, and three turn labels.</summary>
internal sealed partial class FileSpeakersPicture : FileArt
{
    private const double WaveHeight = 40;

    private readonly Canvas[] _waves = new Canvas[2];
    private readonly Rectangle?[] _bars = new Rectangle?[FileSpeakersMotion.BarsPerWave];
    private readonly ScaleTransform?[] _barScales = new ScaleTransform?[FileSpeakersMotion.BarsPerWave];
    private readonly Rectangle[] _heads = new Rectangle[2];
    private readonly TranslateTransform[] _headShifts = new TranslateTransform[2];
    private readonly Border[] _names = new Border[2];
    private readonly Grid[] _labels = new Grid[FileSpeakersMotion.TurnCount];
    private readonly UIElement[] _labelLit = new UIElement[FileSpeakersMotion.TurnCount];
    private StackPanel _turns = null!;

    protected override void Build()
    {
        var dark = ActualTheme == ElementTheme.Dark;
        var onFill = Brush(dark ? "BrandTextPrimaryBrush" : "BrandCardBgBrush");
        var stack = new StackPanel { Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        for (var speaker = 0; speaker < 2; speaker++)
        {
            var line = Brush(speaker == 0 ? "BrandAccentBrush" : "BrandSpeaker1Brush");
            var fill = Brush(speaker == 0 ? "BrandAccentSolidBrush" : "BrandSpeaker1Brush");
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 82 });
            row.ColumnDefinitions.Add(new ColumnDefinition());

            var pill = new Grid { VerticalAlignment = VerticalAlignment.Center };
            pill.Children.Add(new Border { Background = fill, CornerRadius = new CornerRadius(14), Opacity = dark ? 0.28 : 0.86 });
            _names[speaker] = new Border { Background = fill, CornerRadius = new CornerRadius(14) };
            pill.Children.Add(_names[speaker]);
            pill.Children.Add(new Border { BorderBrush = line, BorderThickness = new Thickness(1.2), CornerRadius = new CornerRadius(14) });
            var name = Words(Loc.Format("Speaker {0}", speaker + 1), 14, onFill);
            name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            name.Margin = new Thickness(8, 4, 8, 4);
            name.HorizontalAlignment = HorizontalAlignment.Center;
            pill.Children.Add(name);
            row.Children.Add(pill);

            var wave = new Canvas { Height = WaveHeight };
            wave.SizeChanged += (_, _) => Place();
            _waves[speaker] = wave;
            SetColumn(wave, 1);
            row.Children.Add(wave);
            stack.Children.Add(row);
        }

        _turns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };
        for (var turn = 0; turn < FileSpeakersMotion.TurnCount; turn++)
        {
            var speaker = FileSpeakersMotion.TurnSpeaker(turn);
            var line = Brush(speaker == 0 ? "BrandAccentBrush" : "BrandSpeaker1Brush");
            var fill = Brush(speaker == 0 ? "BrandAccentSolidBrush" : "BrandSpeaker1Brush");
            var text = Loc.Format("Speaker {0}", speaker + 1);
            var cell = new Grid();
            cell.Children.Add(Label(text, Brush("BrandTextSecondaryBrush"), null, line, 0.5));
            var lit = Label(text, onFill, fill, line, 1);
            cell.Children.Add(lit);
            _labels[turn] = cell;
            _labelLit[turn] = lit;
            _turns.Children.Add(cell);
        }

        stack.Children.Add(_turns);
        Children.Add(stack);
        // Side by side while every label fits, else one under the other.
        stack.SizeChanged += (_, e) =>
        {
            var width = 0.0;
            foreach (var label in _labels)
            {
                label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                width += label.DesiredSize.Width;
            }

            var orientation = width + 12 > e.NewSize.Width ? Orientation.Vertical : Orientation.Horizontal;
            if (_turns.Orientation != orientation)
            {
                _turns.Orientation = orientation;
            }
        };

        for (var place = 0; place < FileSpeakersMotion.BarsPerWave; place++)
        {
            _bars[place] = null;
            _barScales[place] = null;
        }
    }

    private Grid Label(string text, Brush ink, Brush? fill, Brush line, double lineOpacity)
    {
        var grid = new Grid();
        if (fill is not null)
        {
            grid.Children.Add(new Border { Background = fill, CornerRadius = new CornerRadius(4), Opacity = ActualTheme == ElementTheme.Dark ? 0.4 : 1 });
        }

        grid.Children.Add(new Border { BorderBrush = line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Opacity = lineOpacity });
        var words = Words(text, 14, ink);
        words.Margin = new Thickness(6, 4, 6, 4);
        words.HorizontalAlignment = HorizontalAlignment.Center;
        grid.Children.Add(words);
        return grid;
    }

    private void Place()
    {
        for (var speaker = 0; speaker < 2; speaker++)
        {
            var wave = _waves[speaker];
            var span = wave.ActualWidth - 4;
            if (span <= 0)
            {
                continue;
            }

            var ink = Brush(speaker == 0 ? "BrandAccentBrush" : "BrandSpeaker1Brush");
            wave.Children.Clear();
            var shift = new TranslateTransform();
            _headShifts[speaker] = shift;
            var head = Box(1.5, WaveHeight, 0, Brush("BrandTextSecondaryBrush"));
            head.RenderTransform = shift;
            _heads[speaker] = At(wave, head, 2, 0);
            for (var place = 0; place < FileSpeakersMotion.BarsPerWave; place++)
            {
                var x = 2 + (span * place / (FileSpeakersMotion.BarsPerWave - 1));
                var turn = FileSpeakersMotion.TurnAt(place);
                if (turn < 0 || FileSpeakersMotion.TurnSpeaker(turn) != speaker)
                {
                    var dot = At(wave, Dot(2.2, ink), x - 1.1, (WaveHeight / 2) - 1.1);
                    dot.Opacity = 0.55;
                    continue;
                }

                var height = FileSpeakersMotion.FullHeight(place);
                var bar = Box(2.3, height, 1.15, ink);
                var scale = new ScaleTransform { CenterY = height / 2 };
                bar.RenderTransform = scale;
                _bars[place] = At(wave, bar, x - 1.15, (WaveHeight - height) / 2);
                _barScales[place] = scale;
            }
        }

        Draw(_last);
    }

    private double? _last;

    protected override void Apply(double? time)
    {
        _last = time;
        for (var place = 0; place < FileSpeakersMotion.BarsPerWave; place++)
        {
            if (_bars[place] is { } bar && _barScales[place] is { } scale)
            {
                var state = FileSpeakersMotion.Bar(place, time);
                bar.Opacity = state.Opacity;
                scale.ScaleY = state.Scale;
            }
        }

        var position = FileSpeakersMotion.Playhead(time);
        var opacity = FileSpeakersMotion.PlayheadOpacity(time) * 0.35;
        for (var speaker = 0; speaker < 2; speaker++)
        {
            _names[speaker].Opacity = FileSpeakersMotion.NameLit(speaker, time) * (ActualTheme == ElementTheme.Dark ? 0.55 : 1);
            if (_heads[speaker] is { } head)
            {
                head.Opacity = opacity;
                _headShifts[speaker].X = (_waves[speaker].ActualWidth - 4) * position;
            }
        }

        for (var turn = 0; turn < FileSpeakersMotion.TurnCount; turn++)
        {
            _labelLit[turn].Opacity = FileSpeakersMotion.TurnLit(turn, time);
        }
    }
}

/// <summary>Card 3: a video with its subtitles, and the file they go into. Dark in either appearance, as a video is.</summary>
internal sealed partial class FileSubtitlePicture : FileArt
{
    // The part of the approved drawing shown: x 45 to 300, y 22 to 172.
    private const double DrawingWidth = 255;
    private const double DrawingHeight = 150;

    private Ellipse _glow = null!;
    private CompositeTransform _room = null!;
    private CompositeTransform _person = null!;
    private ScaleTransform _played = null!;
    private Rectangle _playedLine = null!;
    private readonly Rectangle[] _flights = new Rectangle[2];
    private readonly CompositeTransform[] _flightPlaces = new CompositeTransform[2];
    private TranslateTransform _bob = null!;
    private Path _flash = null!;
    private TranslateTransform _lift = null!;
    private Border _captions = null!;
    private readonly TextBlock[] _captionLines = new TextBlock[2];
    private readonly SolidColorBrush[] _badges = new SolidColorBrush[2];
    private readonly SolidColorBrush[] _wordInks = new SolidColorBrush[4];

    public FileSubtitlePicture()
    {
        RequestedTheme = ElementTheme.Dark;
        SizeChanged += (_, _) => PlaceCaptions();
    }

    protected override void Build()
    {
        var ink = Brush("BrandTextPrimaryBrush");
        var accent = Brush("BrandAccentBrush");
        var root = new Canvas { Width = DrawingWidth, Height = DrawingHeight };
        var art = new Canvas { RenderTransform = new TranslateTransform { X = -45, Y = -22 } };
        root.Children.Add(art);

        _glow = At(art, new Ellipse { Width = 144, Height = 116, Fill = Glow() }, 184, 74);
        _glow.Opacity = 0.45;

        // The video: 192 by 120 at (54, 31). The room and the person are simple shapes.
        var video = new Canvas { Width = 192, Height = 120, Clip = new RectangleGeometry { Rect = new Rect(0, 0, 192, 120) } };
        At(video, Box(192, 120, 8, Brush("BrandWindowBgBrush")), 0, 0);
        _room = new CompositeTransform { CenterX = 96, CenterY = 60 };
        var room = new Canvas { RenderTransform = _room };
        At(room, Box(46, 58, 4, Brush("BrandInputBgBrush")), 128, 12);
        At(room, Box(2, 58, 0, Brush("BrandDividerBrush")), 150, 12);
        At(room, Box(60, 4, 2, Brush("BrandCardBorderBrush")), 118, 80);
        At(room, Box(10, 26, 5, Brush("BrandCardBgBrush")), 20, 54);
        At(room, Dot(20, Brush("BrandSidebarBgBrush")), 15, 40);
        video.Children.Add(room);
        _person = new CompositeTransform { CenterX = 100, CenterY = 120 };
        var person = new Canvas { RenderTransform = _person };
        At(person, Box(70, 66, 30, Brush("BrandAccentSolidBrush")), 40, 74);
        At(person, Box(14, 16, 5, Brush("BrandTextSecondaryBrush")), 68, 62);
        At(person, Dot(34, Brush("BrandTextSecondaryBrush")), 58, 34);
        video.Children.Add(person);
        At(video, Box(176, 2.5, 1.25, Faded(ink, 0.22)), 8, 115);
        _played = new ScaleTransform();
        _playedLine = Box(176, 2.5, 1.25, accent);
        _playedLine.RenderTransform = _played;
        At(video, _playedLine, 8, 115);
        var edge = Box(192, 120, 8, new SolidColorBrush(Microsoft.UI.Colors.Transparent));
        edge.Stroke = Faded(ink, 0.2);
        edge.StrokeThickness = 1;
        At(video, edge, 0, 0);
        At(art, video, 54, 31);

        for (var i = 0; i < 2; i++)
        {
            _flightPlaces[i] = new CompositeTransform { CenterX = 58, CenterY = 8 };
            _flights[i] = Box(116, 16, 5, accent);
            _flights[i].RenderTransform = _flightPlaces[i];
            At(art, _flights[i], 88, 125);
        }

        art.Children.Add(FileShape(ink, accent));
        Children.Add(Fit(root));
        Children.Add(Captions(ink));
        PlaceCaptions();
    }

    private static SolidColorBrush Faded(Brush brush, double opacity) =>
        new SolidColorBrush((brush as SolidColorBrush)?.Color ?? Microsoft.UI.Colors.Transparent) { Opacity = opacity };

    private RadialGradientBrush Glow()
    {
        var colour = Copy("BrandAccentBrush").Color;
        var brush = new RadialGradientBrush();
        brush.GradientStops.Add(new GradientStop { Color = colour, Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(90, colour.R, colour.G, colour.B), Offset = 0.5 });
        brush.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0, colour.R, colour.G, colour.B), Offset = 1 });
        return brush;
    }

    private Canvas FileShape(Brush ink, Brush accent)
    {
        _bob = new TranslateTransform();
        var file = new Canvas { RenderTransform = _bob };
        PathGeometry Page() => Figure(
            P(228, 72.5), true,
            Line(265, 72.5), Line(290.5, 98), Line(290.5, 156.5), Quad(290.5, 164.5, 282.5, 164.5),
            Line(228.5, 164.5), Quad(220.5, 164.5, 220.5, 156.5), Line(220.5, 80), Quad(220.5, 72.5, 228, 72.5));
        var fill = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = P(255, 72), EndPoint = P(255, 164) };
        var solid = Copy("BrandAccentSolidBrush").Color;
        fill.GradientStops.Add(new GradientStop { Color = solid, Offset = 0 });
        fill.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(200, solid.R, solid.G, solid.B), Offset = 1 });
        var page = Stroked(Page(), accent, 2);
        page.Fill = fill;
        file.Children.Add(page);
        _flash = new Path { Data = Page(), Fill = ink, Opacity = 0 };
        file.Children.Add(_flash);
        var fold = Stroked(
            Figure(P(265, 72.5), true, Line(265, 91), Quad(265, 98, 272, 98), Line(290.5, 98)), accent, 1.6);
        fold.Fill = Brush("BrandAccentSolidBrush");
        file.Children.Add(fold);
        var name = Words(".SRT", 17, ink);
        name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        name.Width = 60;
        name.TextAlignment = TextAlignment.Center;
        At(file, name, 225.5, 106);
        file.Children.Add(Stroked(Figure(P(246.5, 146), false, Line(246.5, 152.5), Line(264.5, 152.5), Line(264.5, 146)), ink, 1.9));
        _lift = new TranslateTransform();
        var arrow = new Canvas { RenderTransform = _lift };
        arrow.Children.Add(Stroked(Figure(P(255.5, 133), false, Line(255.5, 146.5)), ink, 1.9));
        arrow.Children.Add(Stroked(Figure(P(250.5, 141.8), false, Line(255.5, 146.8), Line(260.5, 141.8)), ink, 1.9));
        file.Children.Add(arrow);
        return file;
    }

    // Outside the scaled drawing, so the words keep their size.
    private Border Captions(Brush ink)
    {
        var stack = new Grid();
        string[] first = [Loc.T("Timestamped"), Loc.T("Matched")];
        string[] second = [Loc.T("subtitles"), Loc.T("to your video")];
        for (var i = 0; i < 2; i++)
        {
            _badges[i] = Copy(i == 0 ? "BrandAccentBrush" : "BrandTextPrimaryBrush");
            _wordInks[i * 2] = Copy("BrandTextPrimaryBrush");
            _wordInks[(i * 2) + 1] = Copy("BrandTextPrimaryBrush");
            var text = Words("", 14, ink);
            text.TextWrapping = TextWrapping.Wrap;
            text.Inlines.Add(new Run { Text = "[CC] ", Foreground = _badges[i] });
            text.Inlines.Add(new Run { Text = first[i], Foreground = _wordInks[i * 2] });
            text.Inlines.Add(new Run { Text = " " + second[i], Foreground = _wordInks[(i * 2) + 1] });
            _captionLines[i] = text;
            stack.Children.Add(text);
        }

        var ground = Copy("BrandWindowBgBrush");
        ground.Opacity = 0.74;
        _captions = new Border
        {
            Background = ground,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = stack,
        };
        return _captions;
    }

    private void PlaceCaptions()
    {
        if (_captions is null || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var scale = Math.Min(ActualWidth / DrawingWidth, ActualHeight / DrawingHeight);
        var left = (ActualWidth - (DrawingWidth * scale)) / 2;
        var top = (ActualHeight - (DrawingHeight * scale)) / 2;
        _captions.Margin = new Thickness(left + (15 * scale), 0, 0, Math.Max(0, ActualHeight - top - (129 * scale) + (8 * scale)));
        _captions.MaxWidth = 192 * scale * 0.8;
    }

    protected override void Apply(double? time)
    {
        var moment = FileSubtitleMoment.At(time);
        var drift = time is { } t ? FileKeyframes.Swing(t, 12) : 0.5;
        _glow.Opacity = 0.45 * moment.Glow;
        _room.ScaleX = _room.ScaleY = 1.03 + (0.04 * drift);
        _room.TranslateX = -2 + (4.5 * drift);
        _person.ScaleX = _person.ScaleY = 1.02 + (0.025 * drift);
        _person.TranslateX = 2.5 - (5.5 * drift);
        _played.ScaleX = moment.Played;
        _playedLine.Opacity = moment.PlayedOpacity;
        Fly(0, moment.FirstFlight);
        Fly(1, moment.SecondFlight);
        _bob.Y = time is { } b ? -1.8 + (3.8 * FileKeyframes.Swing(b, 3.4)) : 0;
        _flash.Opacity = moment.FileFlash;
        _lift.Y = moment.ArrowLift;

        // The first line and the box stay up: its "[CC]" serves both subtitles, and only the words fade.
        _captionLines[1].Opacity = moment.SecondCaption > 0 ? 1 : 0;
        _badges[0].Opacity = 1;
        _badges[1].Opacity = 0;
        _wordInks[0].Opacity = moment.FirstCaption * moment.FirstCaptionStart;
        _wordInks[1].Opacity = moment.FirstCaption * moment.FirstCaptionEnd;
        _wordInks[2].Opacity = moment.SecondCaption * moment.SecondCaptionStart;
        _wordInks[3].Opacity = moment.SecondCaption * moment.SecondCaptionEnd;
    }

    private void Fly(int index, FileSubtitleFlight flight)
    {
        _flights[index].Opacity = flight.Opacity;
        var place = _flightPlaces[index];
        place.TranslateX = flight.X;
        place.TranslateY = flight.Y;
        place.ScaleX = flight.ScaleX;
        place.ScaleY = flight.ScaleY;
    }
}

/// <summary>The three file sheets of the drop panel: a voice, sound and film.</summary>
internal sealed partial class FileSheetsPicture : FileArt
{
    private readonly RotateTransform[] _tips = new RotateTransform[3];
    private readonly TranslateTransform[] _lifts = new TranslateTransform[3];
    private readonly ScaleTransform[] _beats = new ScaleTransform[FileSheetsMotion.SoundBars];

    public FileSheetsPicture()
    {
        Width = 196;
        Height = 92;
    }

    protected override void Build()
    {
        var dark = ActualTheme == ElementTheme.Dark;
        var accent = Brush("BrandAccentBrush");
        var art = new Canvas { Width = 196, Height = 92 };

        var voice = Sheet(art, 0, 48, 50, -13, 50, 62, false, dark);
        var capsule = Box(9, 15, 4.5, new SolidColorBrush(Microsoft.UI.Colors.Transparent));
        capsule.Stroke = accent;
        capsule.StrokeThickness = 2;
        At(voice, capsule, -4.5, -9);
        voice.Children.Add(Stroked(
            Figure(P(9, 2), false, new ArcSegment { Point = P(-9, 2), Size = new Size(9, 9), SweepDirection = SweepDirection.Clockwise }),
            accent, 2));
        voice.Children.Add(Stroked(Figure(P(0, 11), false, Line(0, 16)), accent, 2));

        var film = Sheet(art, 1, 148, 50, 13, 50, 62, false, dark);
        var frame = Box(28, 20, 4, new SolidColorBrush(Microsoft.UI.Colors.Transparent));
        frame.Stroke = accent;
        frame.StrokeThickness = 2;
        At(film, frame, -14, -6);
        film.Children.Add(new Path { Data = Figure(P(-3.5, -0.5), true, Line(-3.5, 8.5), Line(4.5, 4)), Fill = accent });

        var sound = Sheet(art, 2, 98, 46, 0, 62, 78, true, dark);
        double[] heights = [10, 22, 30, 18, 26, 12];
        var bar = Brush(dark ? "BrandTextPrimaryBrush" : "BrandAccentBrush");
        for (var i = 0; i < heights.Length; i++)
        {
            var shape = Box(3.6, heights[i], 1.8, bar);
            _beats[i] = new ScaleTransform { CenterY = heights[i] / 2 };
            shape.RenderTransform = _beats[i];
            At(sound, shape, -17 + (i * 6.4), 4 - (heights[i] / 2));
        }

        Children.Add(art);
    }

    private Canvas Sheet(Canvas art, int index, double x, double y, double turned, double width, double height, bool front, bool dark)
    {
        var (w, h) = (width / 2, height / 2);
        _tips[index] = new RotateTransform();
        _lifts[index] = new TranslateTransform();
        var place = new TransformGroup();
        place.Children.Add(_tips[index]);
        place.Children.Add(_lifts[index]);
        place.Children.Add(new RotateTransform { Angle = turned });
        place.Children.Add(new TranslateTransform { X = x, Y = y });
        var sheet = new Canvas { RenderTransform = place };
        PathGeometry Outline() => Figure(
            P(-w, -h + 8), true,
            Quad(-w, -h, -w + 8, -h), Line(w - 15, -h), Line(w, -h + 15), Line(w, h - 8), Quad(w, h, w - 8, h),
            Line(-w + 8, h), Quad(-w, h, -w, h - 8));
        var edge = Copy("BrandAccentBrush");
        edge.Opacity = front ? 0.9 : 0.45;
        sheet.Children.Add(new Path { Data = Outline(), Fill = Brush(front && dark ? "BrandInputBgBrush" : "BrandCardBgBrush") });
        if (!front || dark)
        {
            sheet.Children.Add(new Path { Data = Outline(), Fill = Brush("BrandAccentLightBrush") });
        }

        sheet.Children.Add(Stroked(Outline(), edge, 1.5));
        sheet.Children.Add(Stroked(
            Figure(P(w - 15, -h), false, Line(w - 15, -h + 11), Quad(w - 15, -h + 15, w - 11, -h + 15), Line(w, -h + 15)),
            edge, 1.5));
        art.Children.Add(sheet);
        return sheet;
    }

    protected override void Apply(double? time)
    {
        // The two back sheets drift half a loop apart.
        var voice = FileSheetsMotion.BackDrift(time, film: false);
        var film = FileSheetsMotion.BackDrift(time, film: true);
        _lifts[0].Y = FileSheetsMotion.Lift(voice);
        _tips[0].Angle = FileSheetsMotion.Tip(voice);
        _lifts[1].Y = FileSheetsMotion.Lift(film);
        _tips[1].Angle = FileSheetsMotion.Tip(film);
        _lifts[2].Y = FileSheetsMotion.FrontLift(time);
        for (var i = 0; i < _beats.Length; i++)
        {
            _beats[i].ScaleY = FileSheetsMotion.Beat(i, time);
        }
    }
}

/// <summary>The small still picture of a slim row, on a 40 by 28 drawing.</summary>
internal sealed partial class FileSmallPicture : FileArt
{
    private readonly int _card;

    /// <param name="card">0 the clean words, 1 who speaks, 2 the subtitle file.</param>
    public FileSmallPicture(int card)
    {
        _card = card;
    }

    protected override void Build()
    {
        var accent = Brush("BrandAccentBrush");
        var art = new Canvas { Width = 40, Height = 28 };
        if (_card == 0)
        {
            At(art, Box(14, 3, 1.5, Brush("BrandTextTertiaryBrush")), 1, 8);
            At(art, Box(10, 3, 1.5, Brush("BrandTextTertiaryBrush")), 1, 17);
            At(art, Box(14, 1.5, 0, accent), 1, 8.75);
            At(art, Box(16, 3, 1.5, accent), 23, 8);
            At(art, Box(12, 3, 1.5, accent), 23, 17);
            art.Children.Add(Stroked(Figure(P(15, 24), false, Curve(P(18, 18), P(23, 18), P(27, 23))), accent, 2));
        }
        else if (_card == 1)
        {
            var other = Brush("BrandSpeaker1Brush");
            double[] heights = [8, 16, 22, 12, 18, 24, 14, 8];
            for (var i = 0; i < heights.Length; i++)
            {
                At(art, Box(3, heights[i], 1.5, i is >= 3 and <= 5 ? other : accent), 2 + (i * 4.7), 14 - (heights[i] / 2));
            }
        }
        else
        {
            var page = Box(22, 27, 4, Brush("BrandAccentSolidBrush"));
            At(art, page, 9, 0.5);
            var ink = Brush("BrandOnAccentBrush");
            art.Children.Add(Stroked(Figure(P(20, 7), false, Line(20, 18)), ink, 2));
            art.Children.Add(Stroked(Figure(P(16, 14), false, Line(20, 18), Line(24, 14)), ink, 2));
            art.Children.Add(Stroked(Figure(P(14, 20), false, Line(14, 23), Line(26, 23), Line(26, 20)), ink, 2));
        }

        Children.Add(Fit(art));
    }

    protected override void Apply(double? time)
    {
    }
}

/// <summary>
/// The height of the page a step is shown in: the scroller around it, or the window when there is none. A step
/// is as tall as its content inside a scroller, so its own height cannot say whether the page is short.
/// </summary>
internal sealed class FilePageViewport
{
    private readonly FrameworkElement _view;
    private readonly Action _changed;
    private ScrollViewer? _scroller;

    public FilePageViewport(FrameworkElement view, Action changed)
    {
        _view = view;
        _changed = changed;
        view.Loaded += OnLoaded;
        view.Unloaded += (_, _) => Leave();
        view.SizeChanged += (_, _) => _changed();
    }

    /// <summary>0 until the view is on screen.</summary>
    public double Height => _scroller?.ActualHeight ?? _view.XamlRoot?.Size.Height ?? 0;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Leave();
        for (var current = VisualTreeHelper.GetParent(_view); current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is ScrollViewer scroller)
            {
                _scroller = scroller;
                scroller.SizeChanged += OnScrollerSizeChanged;
                break;
            }
        }

        _changed();
    }

    private void Leave()
    {
        if (_scroller is not null)
        {
            _scroller.SizeChanged -= OnScrollerSizeChanged;
            _scroller = null;
        }
    }

    private void OnScrollerSizeChanged(object sender, SizeChangedEventArgs e) => _changed();
}
