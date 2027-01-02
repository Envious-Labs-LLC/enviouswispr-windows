using EnviousWispr.Core.Presentation;
using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace EnviousWispr.App.Controls;

/// <summary>
/// The Working page's picture (#924): the sound of the file goes into the lips and cards of text lines come
/// out. Decoration only: no numbers and none of the person's words. The view's clock calls
/// <see cref="FileArt.Draw"/>.
/// </summary>
internal sealed partial class FileWorkingScene : FileArt
{
    // The lips' upper bars in order, and two soft steps between neighbours, so the sound reads as one rainbow.
    private static readonly string[] Spectrum =
    [
        "BrandSpectrumRedBrush", "BrandSpectrumOrangeBrush", "BrandSpectrumGoldBrush", "BrandSpectrumLimeBrush",
        "BrandSpectrumSpringBrush", "BrandSpectrumCyanBrush", "BrandSpectrumBlueBrush", "BrandSpectrumRoyalBrush",
        "BrandSpectrumVioletBrush",
    ];

    private const int SpectrumSteps = 3;

    private readonly List<(Rectangle Shape, ScaleTransform Scale, TranslateTransform Place)> _bars = [];
    private readonly List<Card> _cards = [];
    private Canvas _canvas = null!;
    private RainbowLipsControl _lips = null!;
    private Ellipse _glow = null!;
    private Brush _plain = null!;
    private Brush[] _logo = [];
    private Brush[] _voices = [];
    private int _speakers;
    private IReadOnlyList<int> _parts = [];
    private IReadOnlyList<int> _turns = [];
    private bool _cleaning;
    private bool _small;
    private double? _last;

    public FileWorkingScene()
    {
        SetSmall(false);
        SizeChanged += (_, _) => Layout();
    }

    /// <summary>The smaller scene of a short or compact page.</summary>
    public void SetSmall(bool small)
    {
        if (_small == small && !double.IsNaN(Height))
        {
            return;
        }

        _small = small;
        Height = small ? 112 : 158;
        Layout();
    }

    /// <param name="speakers">How many voices were found; 0 while not known.</param>
    /// <param name="colours">Who talks in each part of the file; empty until known.</param>
    public void SetState(int speakers, bool cleaning, IReadOnlyList<int> colours)
    {
        if (_speakers == speakers && _cleaning == cleaning && _parts.SequenceEqual(colours))
        {
            return;
        }

        _speakers = speakers;
        _cleaning = cleaning;
        _parts = colours;
        _turns = FileTimeline.TurnOrder(colours);
        foreach (var card in _cards)
        {
            card.Index = int.MinValue;
        }

        Draw(_last);
    }

    // One voice, or none could be told apart once cleaning has begun: the bars wear the logo's colours.
    private bool OneVoice => _speakers == 1 || (_speakers == 0 && _cleaning);

    private double LipsSize => _small ? 62 : 86;

    protected override void Build()
    {
        _plain = Brush("BrandAccentBrush");
        var spectrum = Spectrum.Select(key => Copy(key).Color).ToArray();
        _logo = Enumerable.Range(0, spectrum.Length * SpectrumSteps).Select(i =>
        {
            var from = spectrum[i / SpectrumSteps];
            var to = spectrum[((i / SpectrumSteps) + 1) % spectrum.Length];
            var part = (double)(i % SpectrumSteps) / SpectrumSteps;
            byte Mix(byte a, byte b) => (byte)(a + ((b - a) * part));
            return (Brush)new SolidColorBrush(Windows.UI.Color.FromArgb(255, Mix(from.R, to.R), Mix(from.G, to.G), Mix(from.B, to.B)));
        }).ToArray();
        _voices = Enumerable.Range(1, 6).Select(i => Brush($"BrandSpeaker{i}Brush")).ToArray();

        var colour = Copy("BrandAccentSolidBrush").Color;
        var light = new RadialGradientBrush();
        light.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(102, colour.R, colour.G, colour.B), Offset = 0 });
        light.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(31, colour.R, colour.G, colour.B), Offset = 0.62 });
        light.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0, colour.R, colour.G, colour.B), Offset = 1 });
        _glow = new Ellipse { Fill = light, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

        _canvas = new Canvas();
        _lips = new RainbowLipsControl
        {
            Mood = RainbowLipsMood.Shimmer,
            TapToBounceEnabled = false,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            // The view's clock moves the lips, so they run no loop of their own.
            ExternalClockSeconds = 0,
        };
        _bars.Clear();
        _cards.Clear();
        Children.Add(_glow);
        Children.Add(_canvas);
        Children.Add(_lips);
        Layout();
    }

    private void Layout()
    {
        if (_canvas is null || ActualWidth <= 0)
        {
            return;
        }

        var width = ActualWidth;
        var height = Height;
        Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, width, height) };
        _lips.Width = _lips.Height = LipsSize;
        _glow.Width = _glow.Height = LipsSize * 1.6;
        _canvas.Children.Clear();
        _bars.Clear();
        _cards.Clear();

        var end = (width / 2) - (height * 0.5);
        var bars = Math.Max(0, (int)Math.Ceiling(end / FileWorkingMotion.BarPitch) + 2);
        for (var i = 0; i < bars; i++)
        {
            var scale = new ScaleTransform();
            var place = new TranslateTransform();
            var transform = new TransformGroup();
            transform.Children.Add(scale);
            transform.Children.Add(place);
            // Full height, then scaled about the middle to the voice's level.
            var shape = Box(FileWorkingMotion.BarWidth, height, FileWorkingMotion.BarWidth / 2, _plain);
            scale.CenterY = height / 2;
            shape.RenderTransform = transform;
            shape.Opacity = 0;
            _canvas.Children.Add(shape);
            _bars.Add((shape, scale, place));
        }

        var cardWidth = Math.Min(120, width * 0.25);
        var cardHeight = Math.Min(100, height * 0.72);
        var cards = (int)Math.Ceiling((width / 2) / (cardWidth + 13)) + 2;
        for (var i = 0; i < cards; i++)
        {
            var card = new Card(this, cardWidth, cardHeight);
            _canvas.Children.Add(card.Root);
            _cards.Add(card);
        }

        Draw(_last);
    }

    protected override void Apply(double? time)
    {
        _last = time;
        _lips.ReduceMotion = time is null;
        _lips.ExternalClockSeconds = time ?? 0;
        if (ActualWidth <= 0)
        {
            return;
        }

        var width = ActualWidth;
        var height = Height;
        var flow = FileWorkingMotion.Flow(time);

        const double pitch = FileWorkingMotion.BarPitch;
        var end = (width / 2) - (height * 0.5);
        var x = -pitch + FileWorkingMotion.Wrap(flow, pitch);
        foreach (var (shape, scale, place) in _bars)
        {
            if (x >= end)
            {
                shape.Opacity = 0;
                continue;
            }

            var bar = (int)Math.Round((x - flow) / pitch);
            var state = FileWorkingMotion.SoundBar(x, bar, end, height);
            shape.Opacity = state.Opacity;
            scale.ScaleY = state.Height / height;
            place.X = x;
            var brush = OneVoice
                ? _logo[FileWorkingMotion.Wrap(bar, _logo.Length)]
                : _parts.Count > 0
                    ? _voices[_parts[FileWorkingMotion.Wrap(bar, _parts.Count)]]
                    : _plain;
            if (!ReferenceEquals(shape.Fill, brush))
            {
                shape.Fill = brush;
            }

            x += pitch;
        }

        var cardWidth = Math.Min(120, width * 0.25);
        var step = cardWidth + 13;
        var start = (width / 2) + (height * 0.46);
        var at = start - step + FileWorkingMotion.Wrap(flow, step);
        foreach (var card in _cards)
        {
            var index = (int)Math.Round((at - flow) / step);
            var state = FileWorkingMotion.TextCard(at, start, cardWidth, width);
            card.Root.Opacity = at < width && state.Opacity > 0.01 ? state.Opacity : 0;
            card.Show(index);
            card.Place.TranslateX = at;
            card.Place.TranslateY = (height / 2) - (card.Height * state.Scale / 2);
            card.Place.ScaleX = card.Place.ScaleY = state.Scale;
            at += step;
        }
    }

    /// <summary>A card of abstract text lines, reused as it leaves the scene.</summary>
    private sealed class Card
    {
        private static readonly double[] Lengths = [0.96, 0.8, 0.9, 0.52];

        private readonly FileWorkingScene _scene;
        private readonly double _width;
        private readonly Border _edge;
        private readonly Ellipse _dot;
        private readonly Rectangle _name;
        private readonly Rectangle[] _lines;

        public Card(FileWorkingScene scene, double width, double height)
        {
            _scene = scene;
            _width = width;
            Height = height;
            var canvas = new Canvas();
            _edge = new Border
            {
                Width = width,
                Height = height,
                Background = scene.Brush("BrandCardBgBrush"),
                BorderThickness = new Thickness(1.2),
                CornerRadius = new CornerRadius(10),
            };
            canvas.Children.Add(_edge);
            _dot = At(canvas, Dot(9, scene._plain), 12.5, 12.5);
            _name = At(canvas, Box(40, 5, 2.5, scene._plain), 27, 14.5);
            var ink = scene.Brush("BrandTextTertiaryBrush");
            _lines = new Rectangle[height > 80 ? 4 : 3];
            for (var i = 0; i < _lines.Length; i++)
            {
                _lines[i] = At(canvas, Box(0, 5, 2.5, ink), 13, 0);
            }

            canvas.RenderTransform = Place;
            canvas.Opacity = 0;
            Root = canvas;
        }

        public Canvas Root { get; }

        public CompositeTransform Place { get; } = new();

        public double Height { get; }

        public int Index { get; set; } = int.MinValue;

        public void Show(int index)
        {
            if (Index == index)
            {
                return;
            }

            Index = index;
            var turns = _scene._turns;
            var voice = turns.Count > 0 ? _scene._voices[turns[FileWorkingMotion.Wrap(-index, turns.Count)]] : null;
            _edge.BorderBrush = voice ?? _scene.Brush("BrandDividerBrush");
            _dot.Visibility = _name.Visibility = voice is null ? Visibility.Collapsed : Visibility.Visible;
            var top = 17.0;
            if (voice is not null)
            {
                _dot.Fill = voice;
                _name.Fill = voice;
                top += 15;
            }

            var spacing = Math.Min((Height - 15 - top) / (_lines.Length - 1), 16);
            var ink = _scene.Brush(_scene._cleaning ? "BrandTextBodyBrush" : "BrandTextTertiaryBrush");
            for (var i = 0; i < _lines.Length; i++)
            {
                var length = Lengths[FileWorkingMotion.Wrap(i + index, Lengths.Length)] * (i == _lines.Length - 1 ? 0.62 : 1);
                _lines[i].Width = (_width - 26) * length;
                _lines[i].Fill = ink;
                _lines[i].Opacity = _scene._cleaning ? 1 : 0.5;
                Canvas.SetTop(_lines[i], top - 2.5 + (i * spacing));
            }
        }
    }
}
