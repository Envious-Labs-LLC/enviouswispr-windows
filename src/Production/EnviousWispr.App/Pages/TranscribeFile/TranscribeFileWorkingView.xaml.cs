using EnviousWispr.App.Controls;
using EnviousWispr.Core.Localization;
using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace EnviousWispr.App.Pages;

/// <summary>
/// Step 3 of Transcribe a File (#924): what the run has done so far. Every progress report is another
/// <see cref="Show"/>; the footer belongs to the page.
/// </summary>
public sealed partial class TranscribeFileWorkingView : UserControl
{
    private const double SideBySideWidth = 720;
    private const double NotCleanedOpacity = 0.45;

    private readonly FileMotionClock _clock;
    private readonly FilePageViewport _page;
    private readonly FileWorkingScene _scene = new();
    private readonly List<StageRow> _rows = [];
    private readonly Border[] _parts = new Border[FileTimeline.Parts];
    private TranscribeFileWorkingModel? _model;
    private double? _time;

    public TranscribeFileWorkingView()
    {
        InitializeComponent();
        SceneHost.Children.Add(_scene);
        for (var i = 0; i < _parts.Length; i++)
        {
            Timeline.ColumnDefinitions.Add(new ColumnDefinition());
            _parts[i] = new Border
            {
                CornerRadius = i == 0 ? new CornerRadius(5, 0, 0, 5) : i == _parts.Length - 1 ? new CornerRadius(0, 5, 5, 0) : new CornerRadius(0),
            };
            Grid.SetColumn(_parts[i], i);
            Timeline.Children.Add(_parts[i]);
        }

        _clock = new FileMotionClock(this, Draw);
        _page = new FilePageViewport(this, Fit);
        // The colours set in code are read again whenever the appearance may have changed.
        ActualThemeChanged += (_, _) => Rebuild();
        Loaded += (_, _) =>
        {
            ThemeResourceLookup.HighContrastChanged += OnHighContrastChanged;
            Rebuild();
        };
        Unloaded += (_, _) => ThemeResourceLookup.HighContrastChanged -= OnHighContrastChanged;
        Fit();
    }

    public event EventHandler? StopRequested;

    public void Show(TranscribeFileWorkingModel model)
    {
        _model = model;
        TitleText.Text = model.Title;
        SubtitleText.Text = model.Subtitle;
        // Not switched off: the keyboard would leave the page, and a second press does nothing anyway.
        StopButton.IsHitTestVisible = !model.IsStopping;
        StopText.Text = model.IsStopping ? Loc.T("Stopping...") : Loc.T("Stop");
        AutomationProperties.SetName(StopButton, StopText.Text);
        LengthText.Text = model.Length ?? "";
        _scene.SetState(model.Speakers, model.IsCleaning, model.SpeakerColours ?? []);
        ShowTimeline(model);
        ShowStages(model.Stages);
        ShowNumber(TranscribedValue, TranscribedLabel, model.Numbers.Transcribed);
        ShowNumber(WordsValue, WordsLabel, model.Numbers.Words);
        ShowNumber(SpeakersValue, SpeakersLabel, model.Numbers.Speakers);
        ShowNumber(SectionsValue, SectionsLabel, model.Numbers.Sections);
    }

    public void SetMotion(bool motion) => _clock.SetMotion(motion);

    private Brush Brush(string key) =>
        ThemeResourceLookup.Resolve<Brush>(this, key) ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    private void Draw(double? time)
    {
        _time = time;
        _scene.Draw(time);
        foreach (var row in _rows)
        {
            row.Sweep(time);
        }
    }

    private void OnHighContrastChanged() => DispatcherQueue.TryEnqueue(Rebuild);

    private void Rebuild()
    {
        _rows.Clear();
        Stages.Children.Clear();
        if (_model is { } model)
        {
            Show(model);
        }
    }

    private void Fit()
    {
        var height = _page.Height;
        var isShort = height is > 0 and < 520;
        var width = ActualWidth;
        _scene.SetSmall(isShort || (width > 0 && width < 640));
        TitleText.Style = (Style)Application.Current.Resources[isShort ? "BrandDayTitleStyle" : "BrandPageTitleStyle"];

        var size = isShort ? 20 : 26;
        TranscribedValue.FontSize = WordsValue.FontSize = SpeakersValue.FontSize = SectionsValue.FontSize = size;

        var column = Math.Min(width - 48, (double)Application.Current.Resources["BrandPageContentMaxWidth"]);
        var side = column >= SideBySideWidth;
        Lower.ColumnDefinitions.Clear();
        Lower.RowDefinitions.Clear();
        if (side)
        {
            Lower.ColumnDefinitions.Add(new ColumnDefinition());
            Lower.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength((column - 16) / 2.45) });
        }
        else
        {
            Lower.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Lower.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        Grid.SetColumn(NumbersCard, side ? 1 : 0);
        Grid.SetRow(NumbersCard, side ? 0 : 1);
    }

    // A part is transcribed, then it is the speaker's, then it is cleaned.
    private void ShowTimeline(TranscribeFileWorkingModel model)
    {
        var heard = FileTimeline.WholeParts(model.HeardFraction);
        var cleaned = FileTimeline.WholeParts(model.CleanedFraction);
        var speakers = model.SpeakerColours ?? [];
        var plain = Brush("BrandAccentBrush");
        var quiet = Brush("BrandDividerBrush");
        var voices = speakers.Distinct().ToDictionary(colour => colour, colour => Brush($"BrandSpeaker{colour + 1}Brush"));
        for (var i = 0; i < _parts.Length; i++)
        {
            var spoken = i < speakers.Count;
            _parts[i].Background = spoken ? voices[speakers[i]] : i < heard ? plain : quiet;
            _parts[i].Opacity = spoken && i >= cleaned ? NotCleanedOpacity : 1;
        }
    }

    // Rows are kept between reports, so a screen reader and the sweep are not interrupted.
    private void ShowStages(IReadOnlyList<TranscribeFileStage> stages)
    {
        if (_rows.Count != stages.Count)
        {
            _rows.Clear();
            Stages.Children.Clear();
            for (var i = 0; i < stages.Count; i++)
            {
                var row = new StageRow(this, i > 0);
                _rows.Add(row);
                Stages.Children.Add(row.Root);
            }
        }

        for (var i = 0; i < stages.Count; i++)
        {
            _rows[i].Show(stages[i]);
            _rows[i].Sweep(_time);
        }
    }

    // A number the run does not know yet is a dash, never zero.
    private void ShowNumber(TextBlock value, TextBlock label, string? number)
    {
        value.Text = number ?? "-";
        value.Foreground = Brush(number is null ? "BrandTextTertiaryBrush" : "BrandTextPrimaryBrush");
        AutomationProperties.SetName(
            value,
            number is null ? Loc.Format("{0}, not yet known", label.Text) : label.Text + ", " + number);
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => StopRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>One stage: its mark, name and number, its bar and a line of detail.</summary>
    private sealed class StageRow
    {
        private const double BarHeight = 6;

        private readonly TranscribeFileWorkingView _view;
        private readonly Grid _mark = new() { Width = 26, Height = 26, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _name = new() { TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock _value = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _detail = new() { TextWrapping = TextWrapping.Wrap };
        private readonly Grid _track = new() { Height = BarHeight };
        private readonly Border _fill = new() { HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(3) };
        private readonly TranslateTransform _shift = new();
        private double? _fraction;
        private bool _sweeping;
        private TranscribeFileStageMark? _shownMark;

        public StageRow(TranscribeFileWorkingView view, bool divided)
        {
            _view = view;
            _name.Style = (Style)Application.Current.Resources["BrandRowLabelStyle"];
            _value.Style = (Style)Application.Current.Resources["BrandHelperStyle"];
            _detail.Style = (Style)Application.Current.Resources["BrandHelperStyle"];
            AutomationProperties.SetAccessibilityView(_value, AccessibilityView.Raw);
            AutomationProperties.SetAccessibilityView(_detail, AccessibilityView.Raw);

            var head = new Grid { ColumnSpacing = 12 };
            head.ColumnDefinitions.Add(new ColumnDefinition());
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.Children.Add(_name);
            Grid.SetColumn(_value, 1);
            head.Children.Add(_value);

            _track.Children.Add(new Border { Background = view.Brush("BrandAccentLightBrush"), CornerRadius = new CornerRadius(3) });
            _fill.Background = view.Brush("BrandAccentBrush");
            _fill.RenderTransform = _shift;
            _track.Children.Add(_fill);
            _track.SizeChanged += (_, _) => Size();

            var words = new StackPanel { Spacing = 8 };
            words.Children.Add(head);
            words.Children.Add(_track);
            words.Children.Add(_detail);

            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.Children.Add(_mark);
            Grid.SetColumn(words, 1);
            grid.Children.Add(words);

            Root = new Border
            {
                Padding = new Thickness(16, 12, 16, 12),
                BorderThickness = new Thickness(0, divided ? 1 : 0, 0, 0),
                BorderBrush = view.Brush("BrandDividerBrush"),
                Child = grid,
            };
        }

        public Border Root { get; }

        public void Show(TranscribeFileStage stage)
        {
            var active = stage.Mark == TranscribeFileStageMark.Active;
            _fraction = stage.Mark == TranscribeFileStageMark.Done ? 1 : active ? stage.Fraction : 0;
            _sweeping = active && stage.Fraction is null;
            _name.Text = stage.Name;
            _name.Foreground = _view.Brush(stage.Mark == TranscribeFileStageMark.Pending ? "BrandTextSecondaryBrush" : "BrandTextPrimaryBrush");
            _value.Text = stage.Value ?? "";
            _detail.Text = stage.Detail ?? "";
            _detail.Visibility = stage.Detail is null ? Visibility.Collapsed : Visibility.Visible;
            if (_shownMark != stage.Mark)
            {
                _shownMark = stage.Mark;
                ShowMark(stage.Mark);
            }

            var state = stage.Mark switch
            {
                TranscribeFileStageMark.Done => Loc.T("Done"),
                TranscribeFileStageMark.Active => stage.Fraction is { } part
                    ? Loc.Format("{0} percent", (int)(part * 100))
                    : Loc.T("in progress"),
                _ => Loc.T("not started"),
            };
            AutomationProperties.SetName(
                _name,
                string.Join(", ", new[] { stage.Name, stage.Value, state, stage.Detail }.Where(text => !string.IsNullOrEmpty(text))));
            Size();
        }

        /// <summary>The moving third of a bar whose length is not known; a still picture has none.</summary>
        public void Sweep(double? time)
        {
            if (!_sweeping)
            {
                return;
            }

            _fill.Opacity = time is null ? 0 : 1;
            _shift.X = time is { } t ? FileWorkingMotion.Sweep(t) * _track.ActualWidth : 0;
        }

        private void Size()
        {
            var width = _track.ActualWidth;
            if (width <= 0)
            {
                return;
            }

            _track.Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, BarHeight) };
            if (_sweeping)
            {
                _fill.Width = width / 3;
                Sweep(_view._time);
                return;
            }

            _shift.X = 0;
            var fraction = Math.Clamp(_fraction ?? 0, 0, 1);
            _fill.Opacity = fraction > 0 ? 1 : 0;
            _fill.Width = Math.Max(6, width * fraction);
        }

        private void ShowMark(TranscribeFileStageMark mark)
        {
            _mark.Children.Clear();
            if (mark == TranscribeFileStageMark.Done)
            {
                _mark.Children.Add(new Ellipse { Width = 22, Height = 22, Fill = _view.Brush("BrandSuccessBrush") });
                var check = new FontIcon { Glyph = "\uE73E", FontSize = 12, Foreground = _view.Brush("BrandCardBgBrush") };
                AutomationProperties.SetAccessibilityView(check, AccessibilityView.Raw);
                _mark.Children.Add(check);
                return;
            }

            var active = mark == TranscribeFileStageMark.Active;
            _mark.Children.Add(new Ellipse
            {
                Width = 22,
                Height = 22,
                StrokeThickness = 2,
                Stroke = _view.Brush(active ? "BrandAccentBrush" : "BrandTextTertiaryBrush"),
                Opacity = active ? 1 : 0.5,
            });
            if (active)
            {
                _mark.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = _view.Brush("BrandAccentBrush") });
            }
        }
    }
}
