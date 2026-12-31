using System.Diagnostics;
using EnviousWispr.Core.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace EnviousWispr.App.Overlay;

/// <summary>
/// The one-time GitHub star card: the lips cheer, the word count runs up, and one button asks for a star. Times
/// and sizes are the Mac card's. Loaded only when the card is shown. Ref: #845.
/// </summary>
public sealed partial class StarCardView : UserControl
{
    // The count and the lips start after the card has landed.
    private const double PopSeconds = 0.34;
    private const double CountSeconds = 0.95;
    private const double CheerSeconds = 1.45;
    private const double BurstSeconds = 0.85;
    private const int BurstStars = 10;

    private readonly Stopwatch _clock = new();
    private long _words;
    private long _take;
    private bool _animates;
    private bool _thanked;
    private bool _counting;
    private bool _twisted;
    private bool _rendering;
    private bool _detached;
    private Storyboard? _motion;

    public StarCardView()
    {
        InitializeComponent();
        Unloaded += OnUnloaded;
    }

    public event Action? StarClicked;

    public event Action? NoThanksClicked;

    public void Configure(long words, bool animates)
    {
        Stop();
        _words = words;
        _animates = animates;
        _thanked = false;
        _twisted = false;

        StarCardWords.Text = StarCardCopy.WordsLine;
        var pages = StarCardCopy.PagesLine(words);
        StarCardPages.Text = pages ?? string.Empty;
        StarCardPages.Visibility = pages is null ? Visibility.Collapsed : Visibility.Visible;
        StarCardAsk.Text = StarCardCopy.AskLine;
        StarCardStarText.Text = StarCardCopy.StarLabel;
        StarCardNoThanksButton.Content = StarCardCopy.NoThanksLabel;
        StarCardNoThanksButton.IsHitTestVisible = true;
        StarCardBurst.Children.Clear();
        AutomationProperties.SetName(StarCardNumber, StarCardCopy.Number(words));
        AutomationProperties.SetName(StarCardStarButton, StarCardCopy.StarLabel);
        AutomationProperties.SetName(StarCardNoThanksButton, StarCardCopy.NoThanksLabel);

        // The final number is what is measured, so the card does not change size while it counts.
        StarCardNumber.Text = StarCardCopy.Number(words);
        StarCardScale.ScaleX = StarCardScale.ScaleY = 1;
        StarCardPanel.Opacity = 1;
        StarCardStarTransform.Rotation = 0;
        StarCardStarTransform.ScaleX = StarCardStarTransform.ScaleY = 1;
        StarCardLips.ReduceMotion = !animates;
    }

    /// <summary>Starts the entrance, once the card is on screen. Nothing moves when Windows shows no animations.</summary>
    public void Play()
    {
        if (!_animates)
        {
            return;
        }

        StarCardNumber.Text = StarCardCopy.Number(0);
        StarCardLips.ApplyTake(++_take, RainbowLipsMood.Happy, CheerSeconds);
        _motion = Pop();
        _motion.Begin();
        _counting = true;
        _clock.Restart();
        CompositionTarget.Rendering += OnRendering;
        _rendering = true;
    }

    public double MeasureDesiredHeight(double cardWidth)
    {
        StarCardPanel.InvalidateMeasure();
        StarCardPanel.Measure(new Windows.Foundation.Size(cardWidth, double.PositiveInfinity));
        return StarCardPanel.DesiredSize.Height > 0 ? StarCardPanel.DesiredSize.Height : 330;
    }

    /// <summary>Ends every motion; the card shows finished.</summary>
    public void Stop()
    {
        if (_rendering)
        {
            CompositionTarget.Rendering -= OnRendering;
            _rendering = false;
        }

        _motion?.Stop();
        _motion = null;
        _counting = false;
    }

    public void Detach()
    {
        if (_detached)
        {
            return;
        }

        _detached = true;
        Stop();
        Unloaded -= OnUnloaded;
        StarCardStarButton.Click -= StarButton_Click;
        StarCardNoThanksButton.Click -= NoThanksButton_Click;
        StarClicked = null;
        NoThanksClicked = null;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => Stop();

    private void OnRendering(object? sender, object e)
    {
        var elapsed = _clock.Elapsed.TotalSeconds;
        if (_counting)
        {
            var share = Math.Clamp((elapsed - PopSeconds) / CountSeconds, 0, 1);
            var eased = 1 - Math.Pow(1 - share, 3);
            StarCardNumber.Text = StarCardCopy.Number((long)Math.Round(_words * eased));
            _counting = share < 1;
        }
        else if (!_twisted && !_thanked && elapsed >= PopSeconds + CountSeconds + 0.15)
        {
            _twisted = true;
            Twist(0.7).Begin();
        }

        // One cheer, then the still logo.
        if (elapsed >= CheerSeconds)
        {
            StarCardLips.ReduceMotion = true;
            if (!_counting && (_twisted || _thanked))
            {
                CompositionTarget.Rendering -= OnRendering;
                _rendering = false;
            }
        }
    }

    private Storyboard Pop()
    {
        var board = new Storyboard();
        var ease = new BackEase { Amplitude = 0.6, EasingMode = EasingMode.EaseOut };
        foreach (var property in new[] { "ScaleX", "ScaleY" })
        {
            board.Children.Add(Animate(StarCardScale, property, 0.84, 1, 0.41, ease));
        }

        board.Children.Add(Animate(StarCardPanel, "Opacity", 0, 1, 0.12, ease: null));
        return board;
    }

    // Once when the count lands, and once more, faster, when it is pressed.
    private Storyboard Twist(double seconds)
    {
        var board = new Storyboard();
        board.Children.Add(Animate(StarCardStarTransform, "Rotation", 0, 72, seconds, ease: null));
        foreach (var property in new[] { "ScaleX", "ScaleY" })
        {
            var grow = Animate(StarCardStarTransform, property, 1, 1.55, seconds / 2, ease: null);
            grow.AutoReverse = true;
            board.Children.Add(grow);
        }

        return board;
    }

    // Ten small gold stars jump out of the button, flat and wide, so the card's edge cuts few of them.
    private void Burst()
    {
        var board = new Storyboard();
        var ease = new ExponentialEase { Exponent = 4, EasingMode = EasingMode.EaseOut };
        for (var index = 0; index < BurstStars; index++)
        {
            var angle = ((double)index / BurstStars * 2 * Math.PI) + 0.3;
            var reach = 62 + (index * 37 % 46);
            var turn = new CompositeTransform { Rotation = index * 57 };
            var star = new FontIcon
            {
                Glyph = "\uE735",
                FontSize = 12,
                Foreground = StarCardStarIcon.Foreground,
                RenderTransform = turn,
                RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
            };
            Canvas.SetLeft(star, -6);
            Canvas.SetTop(star, -6);
            StarCardBurst.Children.Add(star);
            board.Children.Add(Animate(turn, "TranslateX", 0, Math.Cos(angle) * reach * 1.35, BurstSeconds, ease));
            board.Children.Add(Animate(turn, "TranslateY", 0, Math.Sin(angle) * reach * 0.5, BurstSeconds, ease));
            board.Children.Add(Animate(turn, "Rotation", index * 57, (index * 57) + 195, BurstSeconds, ease));
            board.Children.Add(Animate(star, "Opacity", 1, 0, BurstSeconds, ease: null));
        }

        board.Begin();
    }

    private static DoubleAnimation Animate(
        DependencyObject target,
        string property,
        double from,
        double to,
        double seconds,
        EasingFunctionBase? ease)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(TimeSpan.FromSeconds(seconds)),
            EasingFunction = ease,
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        return animation;
    }

    private void StarButton_Click(object sender, RoutedEventArgs e)
    {
        if (_thanked)
        {
            return;
        }

        _thanked = true;
        StarCardStarText.Text = StarCardCopy.ThanksLabel;
        AutomationProperties.SetName(StarCardStarButton, StarCardCopy.ThanksLabel);
        // Not disabled: a disabled link draws a grey box.
        StarCardNoThanksButton.IsHitTestVisible = false;
        if (_animates)
        {
            Twist(0.5).Begin();
            Burst();
        }

        StarClicked?.Invoke();
    }

    private void NoThanksButton_Click(object sender, RoutedEventArgs e) => NoThanksClicked?.Invoke();
}
