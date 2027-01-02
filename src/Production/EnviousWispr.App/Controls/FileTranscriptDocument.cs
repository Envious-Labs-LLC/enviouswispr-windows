using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Speakers;
using EnviousWispr.Presentation;
using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Text;
using Windows.UI.ViewManagement;

namespace EnviousWispr.App.Controls;

/// <summary>
/// The finished transcript, one row for each line that is near the screen. It marks and follows the line being
/// played, and a row's time, or the small play sign when times are off, plays from there. The view that shows it owns the player.
/// </summary>
/// <remarks>
/// A new model for the same transcript is written into the rows where they stand, so the scroll place, a selection and
/// an open name box survive. A tick of the player touches only the line that ended and the line that started.
/// </remarks>
public sealed partial class FileTranscriptDocument : Grid
{
    private const int WordsSize = 16;

    private readonly ScrollViewer _scroller;
    private readonly ItemsRepeater _list;
    private readonly Button _return;
    private readonly FileTranscriptFollow _follow = new();
    private readonly Dictionary<int, Row> _rows = [];
    private IReadOnlyList<FileTranscriptLine> _lines = [];
    private IReadOnlyList<SpeakerPersonRow> _people = [];
    private FilePlayerSnapshot _player = FilePlayerSnapshot.Closed;
    private string? _documentId;
    private bool _showTimes;
    private bool _naming;
    private int _look;
    private bool _moving;
    private ScrollBar? _bar;

    public FileTranscriptDocument()
    {
        _list = new ItemsRepeater
        {
            Layout = new StackLayout { Spacing = 8 },
            // One Tab stop for the whole transcript: an hour has a thousand names and times. The arrows move inside it.
            TabFocusNavigation = KeyboardNavigationMode.Once,
            Margin = new Thickness(0, 0, 12, 0),
        };
        _list.ElementPrepared += List_ElementPrepared;
        _list.ElementClearing += List_ElementClearing;
        _scroller = new ScrollViewer
        {
            Content = _list,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        AutomationProperties.SetName(_scroller, Loc.T("Transcript"));
        _return = new Button
        {
            Content = Loc.T("Return to playback"),
            Style = (Style)Application.Current.Resources["BrandPrimaryButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 12),
            Visibility = Visibility.Collapsed,
        };
        _return.Click += Return_Click;
        Children.Add(_scroller);
        Children.Add(_return);

        // What a person does, never ViewChanged: the transcript also moves by itself.
        _scroller.AddHandler(PointerWheelChangedEvent, new PointerEventHandler((_, _) => ScrolledByHand()), handledEventsToo: true);
        _scroller.AddHandler(KeyDownEvent, new KeyEventHandler(Scroller_KeyDown), handledEventsToo: true);
        _scroller.DirectManipulationStarted += (_, _) =>
        {
            if (!_moving)
            {
                ScrolledByHand();
            }
        };
        _scroller.ViewChanged += (_, e) => _moving &= e.IsIntermediate;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += (_, _) => Recolour();
    }

    /// <summary>What a row is drawn in. An empty grid: the rows fill themselves.</summary>
    public DataTemplate? RowTemplate
    {
        get => _list.ItemTemplate as DataTemplate;
        set => _list.ItemTemplate = value;
    }

    /// <summary>A name entered in the transcript, already cleaned: which transcript, which voice, what.</summary>
    internal event Action<string, int, string>? NameEntered;

    /// <summary>Somebody pressed a line's time, or its play sign.</summary>
    internal event Action<TimeSpan>? PlayFrom;

    internal void Show(
        string documentId,
        IReadOnlyList<FileTranscriptLine> lines,
        IReadOnlyList<SpeakerPersonRow> people,
        bool showTimes)
    {
        var another = _documentId != documentId;
        var place = _scroller.ScrollableHeight > 0 ? _scroller.VerticalOffset / _scroller.ScrollableHeight : 0;
        var recount = lines.Count != _lines.Count;
        (_documentId, _lines, _people, _showTimes) = (documentId, lines, people, showTimes);
        if (another)
        {
            _follow.Reset();
        }

        // Before the rows are drawn, so a row drawn new knows whether it is the one being played.
        var move = _follow.Update(_lines, _player);
        if (another || recount)
        {
            _rows.Clear();
            _list.ItemsSource = lines.Select(line => line.Text).ToArray();
            if (IsLoaded)
            {
                _scroller.UpdateLayout();
                _scroller.ChangeView(null, another ? 0 : place * _scroller.ScrollableHeight, null, disableAnimation: true);
            }
        }
        else
        {
            FillAll();
        }

        SetTabStop();
        if (move.Scroll)
        {
            GoTo(move.Entered);
        }

        ShowReturn();
    }

    internal void ShowPlayer(FilePlayerSnapshot now)
    {
        var couldSeek = CanSeek;
        _player = now;
        var move = _follow.Update(_lines, now);
        if (couldSeek != CanSeek)
        {
            FillAll();
            SetTabStop();
        }
        else if (move.Left != move.Entered)
        {
            Mark(move.Left);
            Mark(move.Entered);
        }

        if (move.Scroll)
        {
            GoTo(move.Entered);
        }

        ShowReturn();
    }

    /// <summary>Somebody asked to hear a certain place, so the transcript goes along again.</summary>
    internal void FollowAgain()
    {
        GoTo(_follow.Return());
        ShowReturn();
    }

    private bool CanSeek => _player is { IsReady: true, CanSeek: true };

    private bool CanPlayFrom(FileTranscriptLine line) => CanSeek && line.StartMs is not null;

    private static bool CanRename(FileTranscriptLine line) => line.Voice is int voice && voice != SpeakerTurn.Both && line.Speaker is not null;

    // With no name or time to stop at, the keyboard stops at the transcript itself to scroll it.
    private void SetTabStop() => _scroller.IsTabStop = !_lines.Any(line => CanRename(line) || CanPlayFrom(line));

    private void ScrolledByHand()
    {
        if (_scroller.ScrollableHeight > 0)
        {
            _follow.ScrolledByHand();
            ShowReturn();
        }
    }

    private void ShowReturn()
    {
        var shown = _follow.OffersReturn ? Visibility.Visible : Visibility.Collapsed;
        if (_return.Visibility != shown)
        {
            _return.Visibility = shown;
        }
    }

    private void Return_Click(object sender, RoutedEventArgs e)
    {
        var focus = _return.FocusState;
        FollowAgain();
        // The button is gone now. The line it went to takes the keyboard, or it would land somewhere else on the page.
        if (focus == FocusState.Keyboard && _rows.TryGetValue(_follow.Active, out var row))
        {
            _ = row.Stop()?.Focus(FocusState.Keyboard);
        }
    }

    // Moves only this transcript. Asking Windows to bring a row into view would also scroll the page around it.
    private void GoTo(int index)
    {
        if (index < 0 || index >= _lines.Count || _naming || !IsLoaded || _scroller.ViewportHeight <= 0)
        {
            return;
        }

        var row = _list.GetOrCreateElement(index);
        _scroller.UpdateLayout();
        if (row is not FrameworkElement element)
        {
            return;
        }

        var top = element.TransformToVisual(_list).TransformPoint(default).Y;
        // In the middle; a line taller than the window from its first word.
        var target = Math.Clamp(
            top - Math.Max(0, (_scroller.ViewportHeight - element.ActualHeight) / 2),
            0,
            _scroller.ScrollableHeight);
        var distance = Math.Abs(target - _scroller.VerticalOffset);
        if (distance < 1)
        {
            return;
        }

        var glide = distance < _scroller.ViewportHeight && new UISettings().AnimationsEnabled;
        _moving = _scroller.ChangeView(null, target, null, disableAnimation: !glide) && glide;
    }

    private void Scroller_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Up or VirtualKey.Down when FocusManager.GetFocusedElement(XamlRoot) is ButtonBase { Tag: Row row } from:
                e.Handled = true;
                StepTo(row, from, e.Key == VirtualKey.Down ? 1 : -1);
                break;
            case VirtualKey.Left or VirtualKey.Right when FocusManager.GetFocusedElement(XamlRoot) is ButtonBase { Tag: Row row }:
                e.Handled = true;
                _ = (e.Key == VirtualKey.Left ? row.Name : (Control)row.Time).Focus(FocusState.Keyboard);
                return;
            case VirtualKey.Up or VirtualKey.Down or VirtualKey.PageUp or VirtualKey.PageDown or VirtualKey.Home or VirtualKey.End:
                break;
            default:
                return;
        }

        ScrolledByHand();
    }

    // From a name to the next name, from a time to the next time; what a row has when it has only one of them.
    private void StepTo(Row from, ButtonBase focused, int step)
    {
        for (var index = from.Index + step; index >= 0 && index < _lines.Count; index += step)
        {
            if (!CanPlayFrom(_lines[index]) && !(CanRename(_lines[index]) && StartsSpeaker(index)))
            {
                continue;
            }

            _ = _list.GetOrCreateElement(index);
            _scroller.UpdateLayout();
            if (_rows.TryGetValue(index, out var row))
            {
                var same = ReferenceEquals(focused, from.Name) ? row.Name : (Control)row.Time;
                _ = (same.Visibility == Visibility.Visible ? same : row.Stop())?.Focus(FocusState.Keyboard);
            }

            return;
        }
    }

    private void List_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is not Grid host || args.Index >= _lines.Count)
        {
            return;
        }

        if (host.Tag is not Row row)
        {
            row = new Row(host);
            row.Name.Click += (_, _) => Rename(row);
            row.Time.Click += (_, _) =>
            {
                if (row.Line?.StartMs is long start)
                {
                    PlayFrom?.Invoke(TimeSpan.FromMilliseconds(start));
                }
            };
        }

        row.Index = args.Index;
        _rows[args.Index] = row;
        Fill(row);
    }

    private void List_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is Grid { Tag: Row row } && _rows.TryGetValue(row.Index, out var shown) && ReferenceEquals(shown, row))
        {
            _rows.Remove(row.Index);
        }
    }

    private void FillAll()
    {
        foreach (var row in _rows.Values)
        {
            Fill(row);
        }
    }

    // A speaker who goes on talking is not named again.
    private bool StartsSpeaker(int index) =>
        _lines[index].Speaker is not null && (index == 0 || _lines[index - 1].Voice != _lines[index].Voice);

    private void Fill(Row row)
    {
        var line = _lines[row.Index];
        var names = StartsSpeaker(row.Index);
        var renames = names && CanRename(line);
        var colour = line.Colour + 1 ?? 0;

        row.Bar.Visibility = line.Voice is null ? Visibility.Collapsed : Visibility.Visible;
        row.Bar.Style = (Style)Application.Current.Resources[$"BrandSpeakerBar{colour}Style"];
        row.Name.Visibility = renames ? Visibility.Visible : Visibility.Collapsed;
        row.PlainName.Visibility = names && !renames ? Visibility.Visible : Visibility.Collapsed;
        row.NameText.Text = row.PlainName.Text = line.Speaker ?? string.Empty;
        row.NameText.Foreground = row.PlainName.Foreground = ThemeResourceLookup.Resolve<Brush>(
            this, colour == 0 ? "BrandTextSecondaryBrush" : $"BrandSpeaker{colour}Brush");
        AutomationProperties.SetName(row.Name, $"{SpeakerTranscriptPresentation.RenameName}, {line.Speaker}");

        var clock = line.StartMs is long start ? SpeakerTranscriptPresentation.Clock(start) : null;
        var shownClock = _showTimes ? clock : null;
        var plays = CanPlayFrom(line);
        row.Time.Visibility = plays ? Visibility.Visible : Visibility.Collapsed;
        row.PlainTime.Visibility = shownClock is not null && !plays ? Visibility.Visible : Visibility.Collapsed;
        row.TimeText.Text = row.PlainTime.Text = shownClock ?? string.Empty;
        // With the times off a small play sign stands where the time was, so a line can still be played from.
        row.TimeText.Visibility = _showTimes ? Visibility.Visible : Visibility.Collapsed;
        row.PlaySign.Visibility = _showTimes ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(row.Time, clock is null ? string.Empty : Loc.Format("Play from {0}", clock));
        row.Head.Visibility = names || plays || shownClock is not null ? Visibility.Visible : Visibility.Collapsed;

        // The same words are left alone, so a selection in them stays.
        // Marked up words carry their own colours, so a new look writes them again.
        if (row.Line is not { } before || before.Text != line.Text || !SameEdits(before.Edits, line.Edits) ||
            (row.Look != _look && line.Edits is not null))
        {
            Write(row.Words, line);
        }

        row.Look = _look;

        row.Line = line;
        Mark(row.Index);
    }

    private static bool SameEdits(IReadOnlyList<MarkedUpRun>? one, IReadOnlyList<MarkedUpRun>? other) =>
        ReferenceEquals(one, other) || (one is not null && other is not null && one.SequenceEqual(other));

    private void Mark(int index)
    {
        if (_rows.TryGetValue(index, out var row))
        {
            var playing = index == _follow.Active;
            row.Wash.Background = playing ? ThemeResourceLookup.Resolve<Brush>(this, "BrandAccentLightBrush") : null;
            AutomationProperties.SetItemStatus(row.Time, playing ? Loc.T("Playing") : string.Empty);
        }
    }

    private void Write(TextBlock words, FileTranscriptLine line)
    {
        words.TextHighlighters.Clear();
        if (line.Edits is not { Count: > 0 } edits)
        {
            words.ClearValue(AutomationProperties.NameProperty);
            words.Text = line.Text;
            return;
        }

        words.Text = string.Empty;
        words.Inlines.Clear();
        var added = new TextHighlighter
        {
            Background = ThemeResourceLookup.Resolve<Brush>(this, "BrandSuccessSoftBrush"),
            Foreground = ThemeResourceLookup.Resolve<Brush>(this, "BrandTextPrimaryBrush"),
        };
        var spoken = new List<string>();
        var written = 0;
        for (var i = 0; i < edits.Count; i++)
        {
            var text = edits[i].Text;
            if (text.Length == 0)
            {
                continue;
            }

            var said = text.Trim();
            switch (edits[i].Kind)
            {
                case MarkedUpRunKind.Removed:
                    // The line goes through the words, not through the space after them.
                    var struck = text.TrimEnd();
                    Add(new Run
                    {
                        Text = struck,
                        Foreground = ThemeResourceLookup.Resolve<Brush>(this, "BrandErrorBrush"),
                        TextDecorations = TextDecorations.Strikethrough,
                    });
                    var space = text[struck.Length..];
                    if (space.Length == 0 && i + 1 < edits.Count && edits[i + 1].Kind == MarkedUpRunKind.Added)
                    {
                        space = " ";
                    }

                    Add(new Run { Text = space });
                    Say(said.Length == 0 ? said : Loc.Format("Removed: {0}.", said.TrimEnd('.')));
                    break;
                case MarkedUpRunKind.Added:
                    added.Ranges.Add(new TextRange { StartIndex = written, Length = text.TrimEnd().Length });
                    Add(new Run { Text = text, FontWeight = FontWeights.SemiBold });
                    Say(said.Length == 0 ? said : Loc.Format("Added: {0}.", said.TrimEnd('.')));
                    break;
                default:
                    Add(new Run { Text = text });
                    Say(said);
                    break;
            }
        }

        if (added.Ranges.Count > 0)
        {
            words.TextHighlighters.Add(added);
        }

        // Colour and a line through a word are not read out.
        AutomationProperties.SetName(words, string.Join(' ', spoken.Where(part => part.Length > 0)));

        void Say(string part) => spoken.Add(part);

        void Add(Run run)
        {
            if (run.Text.Length > 0)
            {
                words.Inlines.Add(run);
                written += run.Text.Length;
            }
        }
    }

    private void Recolour()
    {
        _look++;
        FillAll();
    }

    private void Rename(Row row)
    {
        if (row.Line is not { Voice: int voice } || _documentId is not { } document)
        {
            return;
        }

        var box = new TextBox
        {
            Text = _people.FirstOrDefault(person => person.Voice == voice)?.Typed ?? string.Empty,
            PlaceholderText = SpeakerTranscriptPresentation.NamePlaceholder,
            MaxLength = SpeakerLabels.MaxNameLength,
            MinWidth = 240,
        };
        AutomationProperties.SetName(box, SpeakerTranscriptPresentation.RenameName);
        var flyout = new Flyout
        {
            Content = box,
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            FlyoutPresenterStyle = (Style)Application.Current.Resources["BrandHelpFlyoutPresenterStyle"],
        };
        var keep = true;
        box.KeyDown += (_, args) =>
        {
            if (args.Key is VirtualKey.Enter or VirtualKey.Tab or VirtualKey.Escape)
            {
                keep = args.Key != VirtualKey.Escape;
                args.Handled = true;
                flyout.Hide();
            }
        };
        flyout.Opened += (_, _) =>
        {
            box.Focus(FocusState.Programmatic);
            box.SelectAll();
        };
        flyout.Closed += (_, _) =>
        {
            _naming = false;
            // A box left open while another transcript came renames nobody.
            if (keep && _documentId == document)
            {
                NameEntered?.Invoke(document, voice, SpeakerLabels.CleanName(box.Text));
            }
        };
        // The transcript holds still under the box.
        _naming = true;
        flyout.ShowAt(row.Name);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ThemeResourceLookup.HighContrastChanged -= OnHighContrastChanged;
        ThemeResourceLookup.HighContrastChanged += OnHighContrastChanged;
        if (_bar is null && FindBar(_scroller) is { } bar)
        {
            _bar = bar;
            bar.Scroll += (_, _) => ScrolledByHand();
        }

        Recolour();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) =>
        ThemeResourceLookup.HighContrastChanged -= OnHighContrastChanged;

    private void OnHighContrastChanged() => DispatcherQueue.TryEnqueue(Recolour);

    private ScrollBar? FindBar(DependencyObject node)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is ScrollBar { Orientation: Orientation.Vertical } bar)
            {
                return bar;
            }

            if (!ReferenceEquals(child, _list) && FindBar(child) is { } inside)
            {
                return inside;
            }
        }

        return null;
    }

    /// <summary>One line on the screen. Windows uses it again for other lines.</summary>
    private sealed class Row
    {
        public Row(Grid host)
        {
            NameText = Text("BrandRowLabelStyle", 1);
            PlainName = Text("BrandRowLabelStyle", 1);
            NameText.MaxWidth = PlainName.MaxWidth = (double)Application.Current.Resources["BrandSpeakerNameMaxWidth"];
            // No style of its own: it takes the colours of the link it is in.
            TimeText = new TextBlock { FontSize = 14 };
            PlaySign = new FontIcon { FontSize = 14, Glyph = "\uE768", Margin = new Thickness(4, 3, 4, 3) };
            AutomationProperties.SetAccessibilityView(PlaySign, AccessibilityView.Raw);
            PlainTime = Text("BrandHelperStyle", 1);
            PlainTime.VerticalAlignment = PlainName.VerticalAlignment = VerticalAlignment.Center;
            Name = new Button
            {
                Background = ThemeResourceLookup.Resolve<Brush>(host, "BrandHitTestBrush"),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(2, 0, 2, 0),
                Content = NameText,
                Tag = this,
            };
            ToolTipService.SetToolTip(Name, SpeakerTranscriptPresentation.RenameName);
            Time = new HyperlinkButton
            {
                Style = (Style)Application.Current.Resources["BrandHyperlinkButtonStyle"],
                Padding = new Thickness(4, 0, 4, 0),
                Content = new Grid { Children = { TimeText, PlaySign } },
                Tag = this,
            };
            ToolTipService.SetToolTip(Time, Loc.T("Play from here"));
            Head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { Name, PlainName, Time, PlainTime } };
            Words = Text("BrandBodyStyle", 0);
            Words.FontSize = WordsSize;
            Words.IsTextSelectionEnabled = true;
            Words.TextAlignment = TextAlignment.DetectFromContent;
            Bar = new Border { Width = 3, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(0, 0, 12, 0) };
            var body = new StackPanel { Spacing = 4, Children = { Head, Words } };
            SetColumn(body, 1);
            Wash = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 6, 8, 6),
                Child = new Grid
                {
                    ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition() },
                    Children = { Bar, body },
                },
            };
            host.Children.Add(Wash);
            host.Tag = this;
        }

        public int Index { get; set; } = -1;

        /// <summary>What the row says now.</summary>
        public FileTranscriptLine? Line { get; set; }

        /// <summary>The colours it was written in.</summary>
        public int Look { get; set; }

        public Border Wash { get; }

        public Border Bar { get; }

        public StackPanel Head { get; }

        public Button Name { get; }

        public TextBlock NameText { get; }

        public TextBlock PlainName { get; }

        public HyperlinkButton Time { get; }

        public TextBlock TimeText { get; }

        public FontIcon PlaySign { get; }

        public TextBlock PlainTime { get; }

        public TextBlock Words { get; }

        /// <summary>Where the keyboard stops in this row.</summary>
        public Control? Stop() =>
            Name.Visibility == Visibility.Visible ? Name : Time.Visibility == Visibility.Visible ? Time : null;

        private static TextBlock Text(string style, int lines) => new()
        {
            Style = (Style)Application.Current.Resources[style],
            TextWrapping = lines == 0 ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = lines == 0 ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            MaxLines = lines,
        };
    }
}
