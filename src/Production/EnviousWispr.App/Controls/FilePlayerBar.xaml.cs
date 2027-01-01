using EnviousWispr.App.Services;
using EnviousWispr.Core.Localization;
using EnviousWispr.Presentation;
using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Controls;

/// <summary>
/// The controls of an <see cref="IFilePlayer"/>: 15 seconds back and forward, play, the place on a line, and the speed.
/// Two rows where it is narrow. <see cref="IsSmall"/> is one low line without the skips and without a card. Ref: #924.
/// </summary>
public sealed partial class FilePlayerBar : UserControl
{
    // Narrower than this the line between the buttons would be too short to aim at.
    private const double OneRowWidth = 540;

    private readonly List<(double Speed, ToggleMenuFlyoutItem Item)> _speeds = [];
    private IFilePlayer? _player;
    private bool _following;
    private bool _showing;
    private bool _dragging;
    private double? _wanted;
    private string? _spokenPlay;
    private string? _spokenSpeed;
    private bool _isSmall;

    public FilePlayerBar()
    {
        InitializeComponent();
        foreach (var speed in FilePlayerRules.Speeds)
        {
            var item = new ToggleMenuFlyoutItem { Text = FilePlayerRules.SpeedText(speed, Loc.Language) };
            item.Click += (_, _) =>
            {
                _player?.SetSpeed(speed);
                // A press on the speed in use takes its check mark away.
                Show(_player?.Current ?? FilePlayerSnapshot.Closed);
            };
            SpeedMenu.Items.Add(item);
            _speeds.Add((speed, item));
        }

        // The slider marks its own pointer events as handled.
        PositionSlider.AddHandler(PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            // The slider follows only the left button; another one may never send it a release.
            _dragging |= e.GetCurrentPoint(PositionSlider).Properties.IsLeftButtonPressed;
        }), handledEventsToo: true);
        PositionSlider.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) => EndDrag()), handledEventsToo: true);
        PositionSlider.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, _) => EndDrag()), handledEventsToo: true);
        Loaded += (_, _) => Follow();
        Unloaded += (_, _) => StopFollowing();
        Show(FilePlayerSnapshot.Closed);
    }

    /// <summary>One low line: play, time, line, length and speed. For a window too short for the card.</summary>
    public bool IsSmall
    {
        get => _isSmall;
        set
        {
            _isSmall = value;
            BackButton.Visibility = ForwardButton.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            Card.Style = value ? null : (Style)Application.Current.Resources["BrandSettingsCardStyle"];
            Card.Padding = value ? new Thickness(0) : new Thickness(12, 8, 12, 8);
            PlayButton.Width = PlayButton.Height = value ? 32 : 48;
            PlayButton.CornerRadius = new CornerRadius(value ? 16 : 24);
            PlayGlyph.FontSize = value ? 14 : 18;
            SpeedButton.Height = value ? 32 : 44;
            Arrange();
        }
    }

    internal void Attach(IFilePlayer player)
    {
        StopFollowing();
        _player = player;
        Show(player.Current);
        if (IsLoaded)
        {
            Follow();
        }
    }

    // The player lives as long as the app, so a bar that left the page must not hang on it.
    private void Follow()
    {
        if (_player is { } player && !_following)
        {
            _following = true;
            player.StateChanged += Show;
            Show(player.Current);
        }
    }

    private void StopFollowing()
    {
        if (_player is { } player && _following)
        {
            _following = false;
            player.StateChanged -= Show;
        }

        _dragging = false;
        _wanted = null;
    }

    private void Show(FilePlayerSnapshot now)
    {
        var (glyph, play) = now switch
        {
            { IsPlaying: true } => ("\uE769", Loc.T("Pause")),
            { HasEnded: true } => ("\uE72C", Loc.T("Play again")),
            _ => ("\uE768", Loc.T("Play")),
        };
        if (_spokenPlay != play)
        {
            _spokenPlay = play;
            PlayGlyph.Glyph = glyph;
            AutomationProperties.SetName(PlayButton, play);
            ToolTipService.SetToolTip(PlayButton, play);
        }

        // A start that waits for the file to open can be taken back.
        PlayButton.IsEnabled = now.IsReady || now.IsPlaying;
        BackButton.IsEnabled = ForwardButton.IsEnabled = PositionSlider.IsEnabled = now.CanSeek;
        SpeedButton.IsEnabled = now.Problem is null;
        ShowSpeed(now.Speed);

        _showing = true;
        PositionSlider.Maximum = Math.Max(0.01, now.Duration.TotalSeconds);
        PositionSlider.SmallChange = FilePlayerRules.KeyStep(now.Duration).TotalSeconds;
        PositionSlider.LargeChange = FilePlayerRules.SkipStep.TotalSeconds;
        if (!_dragging && _wanted is null)
        {
            PositionSlider.Value = now.Position.TotalSeconds;
            ShowTime(now.Position);
        }

        _showing = false;
        LengthText.Text = Clock(now.Duration);
        MainWindow.SetLiveRegion(
            ProblemText,
            now.Problem ?? string.Empty,
            now.Problem is null ? Visibility.Collapsed : Visibility.Visible);
    }

    private void ShowSpeed(double speed)
    {
        foreach (var (offered, item) in _speeds)
        {
            item.IsChecked = offered == speed;
        }

        var text = FilePlayerRules.SpeedText(speed, Loc.Language);
        if (_spokenSpeed != text)
        {
            _spokenSpeed = text;
            SpeedText.Text = text;
            var spoken = Loc.Format("Playback speed {0}", text);
            AutomationProperties.SetName(SpeedButton, spoken);
            ToolTipService.SetToolTip(SpeedButton, spoken);
        }
    }

    private void ShowTime(TimeSpan position)
    {
        var clock = Clock(position);
        if (PositionText.Text != clock)
        {
            PositionText.Text = clock;
            // The slider itself can only say a number of seconds.
            AutomationProperties.SetHelpText(PositionSlider, clock);
        }
    }

    private static string Clock(TimeSpan time) => HistoryPlaybackPresentation.FormatClock((long)time.TotalMilliseconds);

    private void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_player?.Current.IsPlaying == true)
        {
            _player.Pause();
        }
        else
        {
            _player?.Play();
        }
    }

    private void BackButton_Click(object sender, RoutedEventArgs e) => _player?.Skip(-FilePlayerRules.SkipStep);

    private void ForwardButton_Click(object sender, RoutedEventArgs e) => _player?.Skip(FilePlayerRules.SkipStep);

    private void PositionSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_showing)
        {
            return;
        }

        _wanted = e.NewValue;
        ShowTime(TimeSpan.FromSeconds(e.NewValue));
        // A press changes the value before this control hears of the press. Waiting one turn tells it from a key or a
        // screen reader, which have no release to wait for.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_dragging)
            {
                GoToWanted();
            }
        });
    }

    private void EndDrag()
    {
        if (_dragging)
        {
            _dragging = false;
            GoToWanted();
        }
    }

    private void GoToWanted()
    {
        if (_wanted is not { } seconds)
        {
            return;
        }

        _wanted = null;
        _player?.Seek(TimeSpan.FromSeconds(seconds));
        Show(_player?.Current ?? FilePlayerSnapshot.Closed);
    }

    private void Controls_SizeChanged(object sender, SizeChangedEventArgs e) => Arrange();

    private void Arrange()
    {
        var twoRows = !_isSmall && Controls.ActualWidth is > 0 and < OneRowWidth;
        Grid.SetRow(Place, 0);
        Grid.SetColumn(Place, twoRows ? 0 : 1);
        Grid.SetColumnSpan(Place, twoRows ? 3 : 1);
        Grid.SetRow(Transport, twoRows ? 1 : 0);
        Grid.SetRow(SpeedButton, twoRows ? 1 : 0);
    }
}
