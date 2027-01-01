using EnviousWispr.App.Controls;
using EnviousWispr.Core.Localization;
using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace EnviousWispr.App.Pages;

/// <summary>
/// Step 1 of Transcribe a File (#924). It is told what to show and reports what was pressed. Files dragged onto
/// the page belong to the page, which says so with <see cref="SetDragOver"/>.
/// </summary>
public sealed partial class TranscribeFileStartView : UserControl
{
    // The file types the app reads, measured on Windows.
    private static readonly string[] Types = ["wav", "mp3", "m4a", "aac", "wma", "flac", "mp4", "mov", "mkv", "webm", "avi", "wmv"];

    private const double MinimumCardWidth = 240;
    private const double CardSpacing = 16;
    private const double TallHeight = 720;

    private readonly FileMotionClock _clock;
    private readonly FilePageViewport _page;
    private readonly FileSheetsPicture _dropSheets = new();
    private readonly FileSheetsPicture _readingSheets = new();
    private readonly List<FileArt> _cardPictures = [];
    private TranscribeFileFooter? _footer;
    private TranscribeFileFacts? _chosen;
    private (bool Big, bool Tall, bool Sentences)? _cardsShape;
    private bool _narrow;
    private bool _pointerOver;
    private bool _dragOver;

    public TranscribeFileStartView()
    {
        InitializeComponent();
        DropSheets.Children.Add(_dropSheets);
        ReadingSheets.Children.Add(_readingSheets);
        foreach (var type in Types)
        {
            var text = new TextBlock { Text = type, Style = (Style)Application.Current.Resources["BrandHelperStyle"] };
            AutomationProperties.SetAccessibilityView(text, AccessibilityView.Raw);
            Formats.Children.Add(text);
        }

        _clock = new FileMotionClock(this, Draw);
        _page = new FilePageViewport(this, Fit);
    }

    public event EventHandler? ChooseRequested;

    public event EventHandler? ContinueRequested;

    public event EventHandler? RemoveRequested;

    /// <summary>"Show help" on the problem line.</summary>
    public event EventHandler? HelpRequested;

    /// <summary>
    /// The drop panel holds the file being read when <paramref name="readingName"/> is set, else the file already
    /// chosen when <paramref name="chosen"/> is set, else the invitation to choose one.
    /// </summary>
    public void Show(
        TranscribeFileFooter footer,
        TranscribeFileFacts? chosen = null,
        string? readingName = null,
        TranscribeFileProblem? problem = null)
    {
        _footer = footer;
        _chosen = readingName is null ? chosen : null;
        DropPanel.Visibility = Shown(readingName is null && chosen is null);
        ReadingPanel.Visibility = Shown(readingName is not null);
        ReadingRing.IsActive = readingName is not null;
        ChosenPanel.Visibility = Shown(_chosen is not null);
        ReadingName.Text = readingName ?? "";
        ChosenName.Text = _chosen?.Name ?? "";
        ProblemLine.Visibility = Shown(problem is not null);
        ProblemText.Text = problem?.Title ?? "";
        PrivacyLead.Text = footer.Lead;
        Fit();
    }

    /// <summary>Lights the dashed edge while a file is held over the page.</summary>
    public void SetDragOver(bool over)
    {
        _dragOver = over;
        LightEdge();
    }

    public void SetMotion(bool motion) => _clock.SetMotion(motion);

    private static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

    private void Draw(double? time)
    {
        _dropSheets.Draw(time);
        _readingSheets.Draw(time);
        foreach (var picture in _cardPictures)
        {
            picture.Draw(time);
        }
    }

    // Lays the step out for the room there is. Safe to call at any time.
    private void Fit()
    {
        var width = ActualWidth;
        var height = _page.Height;
        if (width <= 0)
        {
            return;
        }

        _narrow = width < 900;
        var isShort = height is > 0 and < 520;
        _dropSheets.Visibility = _readingSheets.Visibility = Shown(!isShort);
        Fill.Spacing = isShort ? 12 : 18;
        ChosenDetail.Text = (_narrow ? _chosen?.ShortDetail : _chosen?.Detail) ?? "";
        var detail = _narrow ? _footer?.NarrowDetail : _footer?.Detail;
        PrivacyDetail.Text = detail is null ? "" : " " + detail;

        var cards = Math.Min(width - 48, (double)Application.Current.Resources["BrandPageContentMaxWidth"]);
        var big = cards >= (3 * MinimumCardWidth) + (2 * CardSpacing);
        var tall = height >= TallHeight;
        var shape = (big, tall, Sentences: !big && (tall || SentencesFit(cards)));
        if (_cardsShape != shape)
        {
            _cardsShape = shape;
            BuildCards(shape.big, shape.tall, shape.Sentences);
        }

        // Big cards take twice the panel's part of a tall window; slim rows keep their own height.
        Fill.Shares = new double[] { 1, 0, big ? 2 : 0 };
        Fill.FillHeight = height;
    }

    private static (string Title, string Sentence)[] Features() =>
    [
        (Loc.T("AI-Polished Text"), Loc.T("Filler words are removed, leaving clean, ready text.")),
        (Loc.T("Speaker Labels"), Loc.T("The text shows who is speaking at each moment.")),
        (Loc.T("Export SRT"), Loc.T("Save timed subtitles for your video as an SRT file.")),
    ];

    private static bool SentencesFit(double width)
    {
        var room = width - 24 - 40 - 12;
        return Features().All(feature =>
        {
            var text = Label(feature.Sentence, "BrandHelperStyle");
            text.TextWrapping = TextWrapping.NoWrap;
            text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return text.DesiredSize.Width <= room;
        });
    }

    private static TextBlock Label(string text, string style) =>
        new() { Text = text, Style = (Style)Application.Current.Resources[style] };

    private void BuildCards(bool big, bool tall, bool sentences)
    {
        CardsArea.Children.Clear();
        CardsArea.Spacing = 16;
        _cardPictures.Clear();
        var heading = Label(Loc.T("What you get back"), "BrandRowTitleStyle");
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        CardsArea.Children.Add(heading);

        var features = Features();
        if (big)
        {
            var row = new Grid { ColumnSpacing = CardSpacing, VerticalAlignment = VerticalAlignment.Stretch };
            for (var i = 0; i < features.Length; i++)
            {
                row.ColumnDefinitions.Add(new ColumnDefinition());
                var card = BigCard(i, features[i].Title, features[i].Sentence);
                Grid.SetColumn(card, i);
                row.Children.Add(card);
            }

            CardsArea.Children.Add(row);
        }
        else
        {
            var rows = new StackPanel { Spacing = tall ? 10 : 6 };
            for (var i = 0; i < features.Length; i++)
            {
                rows.Children.Add(SlimCard(i, features[i].Title, features[i].Sentence, tall, sentences));
            }

            CardsArea.Children.Add(rows);
        }

        Draw(_clock.Now);
    }

    private static Border Surface(UIElement child) => new()
    {
        Style = (Style)Application.Current.Resources["BrandSettingsCardStyle"],
        Padding = new Thickness(0),
        Child = child,
    };

    private Border BigCard(int index, string title, string sentence)
    {
        FileArt picture = index switch
        {
            0 => new FilePolishPicture(),
            1 => new FileSpeakersPicture(),
            _ => new FileSubtitlePicture(),
        };
        picture.MaxHeight = 220;
        _cardPictures.Add(picture);

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 184 });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var area = new Grid { Padding = new Thickness(12) };
        area.Children.Add(picture);
        grid.Children.Add(area);
        var name = Label(title, "BrandRowTitleStyle");
        name.Margin = new Thickness(16, 12, 16, 12);
        AutomationProperties.SetName(name, title + ". " + sentence);
        // The settings card's own border, drawn on the top edge only, is the divider and follows the theme.
        var foot = Surface(name);
        foot.Background = null;
        foot.CornerRadius = new CornerRadius(0);
        foot.BorderThickness = new Thickness(0, 1, 0, 0);
        Grid.SetRow(foot, 1);
        grid.Children.Add(foot);
        return Surface(grid);
    }

    private Border SlimCard(int index, string title, string sentence, bool tall, bool sentences)
    {
        var picture = new FileSmallPicture(index) { Width = tall ? 120 : 40, Height = tall ? 72 : 28 };
        _cardPictures.Add(picture);
        var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(12, tall ? 8 : 4, 12, tall ? 8 : 4), MinHeight = tall ? 84 : 0 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.Children.Add(picture);
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var name = Label(title, "BrandRowLabelStyle");
        AutomationProperties.SetName(name, title + ". " + sentence);
        words.Children.Add(name);
        if (sentences)
        {
            var text = Label(sentence, "BrandHelperStyle");
            text.TextWrapping = TextWrapping.Wrap;
            AutomationProperties.SetAccessibilityView(text, AccessibilityView.Raw);
            words.Children.Add(text);
        }

        Grid.SetColumn(words, 1);
        grid.Children.Add(words);
        return Surface(grid);
    }

    private void LightEdge() => DashedEdge.Opacity = _pointerOver || _dragOver ? 1 : 0.42;

    private void Drop_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _pointerOver = true;
        LightEdge();
    }

    private void Drop_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _pointerOver = false;
        LightEdge();
    }

    private void Choose_Click(object sender, RoutedEventArgs e) => ChooseRequested?.Invoke(this, EventArgs.Empty);

    private void Continue_Click(object sender, RoutedEventArgs e) => ContinueRequested?.Invoke(this, EventArgs.Empty);

    private void Remove_Click(object sender, RoutedEventArgs e) => RemoveRequested?.Invoke(this, EventArgs.Empty);

    private void Help_Click(object sender, RoutedEventArgs e) => HelpRequested?.Invoke(this, EventArgs.Empty);
}

/// <summary>
/// Stacks its parts at least <see cref="FillHeight"/> tall, handing the spare height to them by their shares, and
/// lets them be taller than that, so a small window scrolls instead of squeezing.
/// </summary>
public sealed partial class FileFillPanel : Panel
{
    private double _fill;
    private double _spacing;
    private double[] _shares = [];

    public double Spacing
    {
        get => _spacing;
        set
        {
            if (_spacing != value)
            {
                _spacing = value;
                InvalidateMeasure();
            }
        }
    }

    public double FillHeight
    {
        get => _fill;
        set
        {
            if (_fill != value)
            {
                _fill = value;
                InvalidateMeasure();
            }
        }
    }

    /// <summary>One per child, in order: its part of the spare height, 0 for a part that keeps its own.</summary>
    public IReadOnlyList<double> Shares
    {
        get => _shares;
        set
        {
            if (!_shares.SequenceEqual(value))
            {
                _shares = [.. value];
                InvalidateMeasure();
            }
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = 0.0;
        foreach (var child in Children)
        {
            child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
            width = Math.Max(width, child.DesiredSize.Width);
        }

        return new Size(
            double.IsInfinity(availableSize.Width) ? width : availableSize.Width,
            Math.Max(Natural(), _fill));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var shares = _shares.Take(Children.Count).Sum();
        var spare = shares > 0 ? Math.Max(0, _fill - Natural()) : 0;
        var y = 0.0;
        for (var i = 0; i < Children.Count; i++)
        {
            var share = i < _shares.Length ? _shares[i] : 0;
            var height = Children[i].DesiredSize.Height + (shares > 0 ? spare * share / shares : 0);
            Children[i].Arrange(new Rect(0, y, finalSize.Width, height));
            y += height + Spacing;
        }

        return finalSize;
    }

    private double Natural() =>
        Children.Sum(child => child.DesiredSize.Height) + (Spacing * Math.Max(0, Children.Count - 1));
}
