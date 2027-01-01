using EnviousWispr.App.Services;
using EnviousWispr.Core.Localization;
using EnviousWispr.Presentation;
using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace EnviousWispr.App.Controls;

/// <summary>
/// The sound of the file an <see cref="IFilePlayer"/> plays, drawn as bars that are also the way to move in it: click,
/// drag or arrow keys. The played part is full and a thin line marks the place. Ref: #924.
/// </summary>
public sealed partial class FileWaveformView : Grid
{
    private const double Pitch = 5;
    private const double BarWidth = 3;
    private const double BarHeight = 34;
    private const double RestOpacity = 0.45;

    private readonly Path _rest = NewBars();
    private readonly Path _played = NewBars();
    private readonly Rectangle _line = new() { Width = 2, Height = BarHeight, Visibility = Visibility.Collapsed };
    private IFilePlayer? _player;
    private IReadOnlyList<float>? _levels;
    private FilePlayerSnapshot _now = FilePlayerSnapshot.Closed;
    private bool _following;
    private bool _heard;
    private uint? _pointer;
    private double _dragged;

    public FileWaveformView()
    {
        MinWidth = 80;
        Height = 40;
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
        _rest.Opacity = RestOpacity;
        var canvas = new Canvas { IsHitTestVisible = false };
        canvas.Children.Add(_rest);
        canvas.Children.Add(_played);
        canvas.Children.Add(_line);
        Children.Add(canvas);

        SizeChanged += (_, _) => DrawBars();
        ActualThemeChanged += (_, _) => TakeColours();
        PointerPressed += OnPressed;
        PointerMoved += OnMoved;
        PointerReleased += OnReleased;
        PointerCanceled += (_, _) => DropDrag();
        PointerCaptureLost += (_, _) => DropDrag();
        KeyDown += OnKeyDown;
        Loaded += (_, _) => Follow();
        Unloaded += (_, _) => StopFollowing();
    }

    /// <summary>Loudness from 0 to 1 in equal steps of time. Null draws a flat line, which still moves the player.</summary>
    internal void ShowPeaks(IReadOnlyList<float>? levels)
    {
        _levels = levels;
        DrawBars();
    }

    internal void Attach(IFilePlayer player)
    {
        StopFollowing();
        _player = player;
        _heard = false;
        if (IsLoaded)
        {
            Follow();
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private static Path NewBars() => new()
    {
        StrokeThickness = BarWidth,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
    };

    private void Follow()
    {
        if (_following)
        {
            return;
        }

        _following = true;
        ThemeResourceLookup.HighContrastChanged += OnHighContrastChanged;
        TakeColours();
        if (_player is { } player)
        {
            player.StateChanged += Show;
            // Another file may have been opened while this was off the page.
            _heard = player.Current.Position > TimeSpan.Zero;
            Show(player.Current);
        }
    }

    private void StopFollowing()
    {
        if (!_following)
        {
            return;
        }

        _following = false;
        ThemeResourceLookup.HighContrastChanged -= OnHighContrastChanged;
        if (_player is { } player)
        {
            player.StateChanged -= Show;
        }

        DropDrag();
    }

    private void OnHighContrastChanged() => DispatcherQueue.TryEnqueue(TakeColours);

    private void TakeColours()
    {
        var accent = ThemeResourceLookup.Resolve<Brush>(this, "BrandAccentBrush");
        _rest.Stroke = _played.Stroke = _line.Fill = accent;
        Background = ThemeResourceLookup.Resolve<Brush>(this, "BrandHitTestBrush");
    }

    private void Show(FilePlayerSnapshot now)
    {
        _now = now;
        _heard = now.IsReady && (_heard || now.IsPlaying);
        DrawPlace();
    }

    private void DrawBars()
    {
        if (ActualWidth <= 0)
        {
            return;
        }

        var bars = SoundShape.Fit(_levels, Math.Max(1, (int)(ActualWidth / Pitch)));
        _rest.Data = Shape(bars);
        _played.Data = Shape(bars);
        Canvas.SetTop(_line, (ActualHeight - BarHeight) / 2);
        DrawPlace();
    }

    // Each drawn shape needs its own geometry: WinUI does not let two share one.
    private PathGeometry Shape(float[] bars)
    {
        var shape = new PathGeometry();
        var pitch = ActualWidth / bars.Length;
        for (var bar = 0; bar < bars.Length; bar++)
        {
            var x = (bar + 0.5) * pitch;
            // The round ends add the width of the bar to its height. A line of no length would not be drawn.
            var half = Math.Max(0.1, bars[bar] * (BarHeight - BarWidth) / 2);
            var figure = new PathFigure { StartPoint = new Point(x, (ActualHeight / 2) - half) };
            figure.Segments.Add(new LineSegment { Point = new Point(x, (ActualHeight / 2) + half) });
            shape.Figures.Add(figure);
        }

        return shape;
    }

    private void DrawPlace()
    {
        var fraction = _pointer is not null
            ? _dragged
            : _now.Duration > TimeSpan.Zero ? Math.Clamp(_now.Position / _now.Duration, 0, 1) : 0;
        var x = fraction * ActualWidth;
        _played.Clip = new RectangleGeometry { Rect = new Rect(0, 0, x, Math.Max(0, ActualHeight)) };
        _line.Visibility = _heard || _pointer is not null || fraction > 0 ? Visibility.Visible : Visibility.Collapsed;
        Canvas.SetLeft(_line, Math.Clamp(x - 1, 0, Math.Max(0, ActualWidth - 2)));
    }

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (!_now.CanSeek || _pointer is not null || (point.PointerDeviceType == PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed))
        {
            return;
        }

        _pointer = e.Pointer.PointerId;
        CapturePointer(e.Pointer);
        Focus(FocusState.Pointer);
        Drag(point.Position.X);
        e.Handled = true;
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_pointer == e.Pointer.PointerId)
        {
            Drag(e.GetCurrentPoint(this).Position.X);
            e.Handled = true;
        }
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_pointer != e.Pointer.PointerId)
        {
            return;
        }

        Drag(e.GetCurrentPoint(this).Position.X);
        _pointer = null;
        ReleasePointerCapture(e.Pointer);
        GoTo(_now.Duration * _dragged);
        e.Handled = true;
    }

    private void Drag(double x)
    {
        _dragged = ActualWidth > 0 ? Math.Clamp(x / ActualWidth, 0, 1) : 0;
        DrawPlace();
    }

    private void DropDrag()
    {
        if (_pointer is not null)
        {
            _pointer = null;
            DrawPlace();
        }
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var step = FilePlayerRules.KeyStep(_now.Duration);
        TimeSpan? target = e.Key switch
        {
            VirtualKey.Left or VirtualKey.Down => _now.Position - step,
            VirtualKey.Right or VirtualKey.Up => _now.Position + step,
            VirtualKey.PageDown => _now.Position - FilePlayerRules.SkipStep,
            VirtualKey.PageUp => _now.Position + FilePlayerRules.SkipStep,
            VirtualKey.Home => TimeSpan.Zero,
            VirtualKey.End => _now.Duration,
            _ => null,
        };
        if (target is { } place)
        {
            GoTo(place);
            e.Handled = true;
        }
    }

    // A file never played, or played to its end, starts from the chosen place. At the very end nothing is left to hear.
    private void GoTo(TimeSpan place)
    {
        var before = _now;
        if (_player is not { } player || !before.CanSeek)
        {
            DrawPlace();
            return;
        }

        player.Seek(place);
        if ((before.HasEnded || !_heard) && !player.Current.HasEnded)
        {
            player.Play();
        }

        Show(player.Current);
        FrameworkElementAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(
            RangeValuePatternIdentifiers.ValueProperty, before.Position.TotalSeconds, _now.Position.TotalSeconds);
    }

    /// <summary>A screen reader reads and moves the bars as a slider.</summary>
    private sealed partial class Peer(FileWaveformView view) : FrameworkElementAutomationPeer(view), IRangeValueProvider
    {
        public bool IsReadOnly => !view._now.CanSeek;

        public double Minimum => 0;

        public double Maximum => view._now.Duration.TotalSeconds;

        public double SmallChange => FilePlayerRules.KeyStep(view._now.Duration).TotalSeconds;

        public double LargeChange => FilePlayerRules.SkipStep.TotalSeconds;

        public double Value => view._now.Position.TotalSeconds;

        public void SetValue(double value)
        {
            if (double.IsFinite(value))
            {
                view.GoTo(TimeSpan.FromSeconds(Math.Clamp(value, Minimum, Maximum)));
            }
        }

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;

        protected override string GetClassNameCore() => nameof(FileWaveformView);

        protected override string GetNameCore() => Loc.T("Position");

        protected override string GetHelpTextCore() =>
            HistoryPlaybackPresentation.FormatClock((long)view._now.Position.TotalMilliseconds);

        protected override object GetPatternCore(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.RangeValue ? this : base.GetPatternCore(patternInterface);
    }
}
