using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Speakers;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace EnviousWispr.App.Controls;

/// <summary>
/// Who is talking: one box for each voice's name, on the Transcribe a File page and a meeting's page. The page that
/// shows it saves the names and says which could not be saved. Ref: #836, #837.
/// </summary>
public sealed partial class SpeakerNameCard : UserControl
{
    private IReadOnlyList<SpeakerPersonRow> _people = [];
    private string? _of;
    private bool _showEveryPerson;
    private bool _isCompact;
    private HashSet<int> _hearable = [];
    private int? _heard;
    // Voices whose name was not taken: entering the same name again sends it again.
    private readonly HashSet<int> _unsavedVoices = [];
    private readonly PointerEventHandler _pressAway;
    private UIElement? _watched;

    public SpeakerNameCard()
    {
        InitializeComponent();
        PeopleList.ElementPrepared += PeopleList_ElementPrepared;
        _pressAway = KeepNameOnPressAway;
        Loaded += (_, _) => WatchPressesAwayFromANameBox();
        Unloaded += (_, _) => StopWatchingPresses();
    }

    /// <summary>A name entered in a box, already cleaned: which transcript, which voice, what.</summary>
    internal event Action<string, int, string>? NameEntered;

    /// <summary>Play only this voice, or stop doing so.</summary>
    internal event Action<int>? HearRequested;

    /// <summary>For a narrow column: no "Speaker 1" beside each box, since the box itself says it.</summary>
    internal bool IsCompact
    {
        get => _isCompact;
        set
        {
            _isCompact = value;
            if (!value)
            {
                return;
            }

            Card.ClearValue(Border.BackgroundProperty);
            Card.ClearValue(Border.BorderBrushProperty);
            Card.ClearValue(Border.BorderThicknessProperty);
            Card.ClearValue(Border.CornerRadiusProperty);
            Card.Style = (Style)Application.Current.Resources["BrandSettingsCardStyle"];
            HeadingText.Style = (Style)Application.Current.Resources["BrandSubsectionEyebrowStyle"];
            HeadingText.Text = Loc.T("WHO IS TALKING");
            AutomationProperties.SetName(HeadingText, Loc.T("Who is talking"));
            AutomationProperties.SetHeadingLevel(HeadingText, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        }
    }

    /// <summary>Which voices can be played alone, and which one is.</summary>
    internal void ShowHearing(HashSet<int> hearable, int? heard)
    {
        (_hearable, _heard) = (hearable, heard);
        for (var i = 0; i < (PeopleList.ItemsSourceView?.Count ?? 0); i++)
        {
            if (PeopleList.TryGetElement(i) is Grid { Children: [Button hear, ..] } &&
                PeopleList.ItemsSourceView!.GetAt(i) is SpeakerPersonRow person)
            {
                ShowHear(hear, person);
            }
        }
    }

    private void ShowHear(Button hear, SpeakerPersonRow person)
    {
        var (shown, heard) = (_hearable.Contains(person.Voice) ? Visibility.Visible : Visibility.Collapsed, _heard == person.Voice);
        var says = heard ? Loc.T("Pause") : Loc.Format("Play only {0}", person);
        hear.Tag = person;
        if (hear.Visibility != shown)
        {
            hear.Visibility = shown;
        }

        if (AutomationProperties.GetName(hear) != says)
        {
            ((FontIcon)hear.Content).Glyph = heard ? "\uE769" : "\uE768";
            AutomationProperties.SetName(hear, says);
            ToolTipService.SetToolTip(hear, says);
        }
    }

    private void Hear_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SpeakerPersonRow person })
        {
            HearRequested?.Invoke(person.Voice);
        }
    }

    /// <summary>
    /// One box for each of these people, or no card where <paramref name="of"/> is null. The boxes are replaced
    /// only when they would say something else, so one being typed in keeps the keyboard when the page redraws.
    /// </summary>
    /// <param name="of">Which transcript these people are of.</param>
    internal void Show(string? of, IReadOnlyList<SpeakerPersonRow> people)
    {
        Visibility = of is null ? Visibility.Collapsed : Visibility.Visible;
        if (_of != of)
        {
            _showEveryPerson = false;
            _unsavedVoices.Clear();
            ShowNotSaved();
        }
        else if (people.Select(Says).SequenceEqual(_people.Select(Says)))
        {
            return;
        }

        _of = of;
        _people = people;
        ListPeople();
    }

    private static (int, string, string, string) Says(SpeakerPersonRow person) =>
        (person.Voice, person.DefaultName, person.Typed, string.Join('\n', person.Offered));

    /// <summary>Whether this voice's last name was not saved; it stops counting as that.</summary>
    internal bool TakeUnsaved(int voice)
    {
        var unsaved = _unsavedVoices.Remove(voice);
        ShowNotSaved();
        return unsaved;
    }

    /// <summary>How the latest save of a voice's name went.</summary>
    internal void Saved(int voice, bool saved)
    {
        if (saved)
        {
            _unsavedVoices.Remove(voice);
        }
        else
        {
            _unsavedVoices.Add(voice);
        }

        ShowNotSaved();
    }

    private void ShowNotSaved()
    {
        var any = _unsavedVoices.Count > 0;
        MainWindow.SetLiveRegion(
            ErrorText,
            any ? SpeakerTranscriptPresentation.NameNotSavedSentence : string.Empty,
            any ? Visibility.Visible : Visibility.Collapsed);
    }

    private void ListPeople()
    {
        var hidden = _people.Count - SpeakerTranscriptPresentation.PeopleShownAtFirst;
        // A real array, whatever the caller built: Windows cannot be handed a list type the compiler made up.
        PeopleList.ItemsSource = hidden <= 0 || _showEveryPerson
            ? _people.ToArray()
            : _people.Take(SpeakerTranscriptPresentation.PeopleShownAtFirst).ToArray();
        MoreButton.Visibility = hidden > 0 ? Visibility.Visible : Visibility.Collapsed;
        MoreButton.Content = _showEveryPerson
            ? SpeakerTranscriptPresentation.ShowLess
            : SpeakerTranscriptPresentation.ShowMore(Math.Max(0, hidden));
    }

    private void MoreButton_Click(object sender, RoutedEventArgs e)
    {
        _showEveryPerson = !_showEveryPerson;
        ListPeople();
    }

    private void PeopleList_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is Grid { Children: [Button hear, Border dot, TextBlock number, TextBox box, Button pick] } &&
            sender.ItemsSourceView.GetAt(args.Index) is SpeakerPersonRow person)
        {
            dot.Style = (Style)Application.Current.Resources[person.Colour is int colour ? $"BrandSpeakerBar{colour + 1}Style" : "BrandSpeakerBarYouStyle"];
            number.Visibility = _isCompact ? Visibility.Collapsed : Visibility.Visible;
            box.PlaceholderText = _isCompact ? person.DefaultName : SpeakerTranscriptPresentation.NamePlaceholder;
            ShowHear(hear, person);
            box.Tag = person;
            box.Text = person.Typed;
            AutomationProperties.SetName(box, $"{SpeakerTranscriptPresentation.NamePlaceholder}, {person.DefaultName}");
            OfferNames(pick, box, person);
        }
    }

    // The names read from the call, to pick instead of typing. A row is reused, so everything is set each time.
    private void OfferNames(Button pick, TextBox box, SpeakerPersonRow person)
    {
        var menu = new MenuFlyout();
        foreach (var name in person.Offered)
        {
            var item = new MenuFlyoutItem { Text = name };
            item.Click += (_, _) =>
            {
                box.Text = name;
                Commit(box, person);
            };
            menu.Items.Add(item);
        }

        pick.Flyout = menu;
        pick.Visibility = menu.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(pick, $"{SpeakerTranscriptPresentation.CallNamesLabel}, {person.DefaultName}");
        ToolTipService.SetToolTip(pick, SpeakerTranscriptPresentation.CallNamesLabel);
    }

    // A PRESS ON BLANK SPACE MOVES NO FOCUS, so the box never hears that the person has left it. Every press in
    // the window is watched, and one outside a name box that has the focus keeps what is in it.
    private void WatchPressesAwayFromANameBox()
    {
        if (_watched is not null || XamlRoot?.Content is not { } window)
        {
            return;
        }

        _watched = window;
        window.AddHandler(PointerPressedEvent, _pressAway, handledEventsToo: true);
    }

    private void StopWatchingPresses()
    {
        _watched?.RemoveHandler(PointerPressedEvent, _pressAway);
        _watched = null;
    }

    private void KeepNameOnPressAway(object sender, PointerRoutedEventArgs e)
    {
        if (XamlRoot is null ||
            FocusManager.GetFocusedElement(XamlRoot) is not TextBox { Tag: SpeakerPersonRow person } box)
        {
            return;
        }

        for (var at = e.OriginalSource as DependencyObject; at is not null; at = VisualTreeHelper.GetParent(at))
        {
            if (ReferenceEquals(at, box))
            {
                return;
            }
        }

        Commit(box, person);
    }

    private void NameBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not TextBox { Tag: SpeakerPersonRow person } box || e.Key is not (VirtualKey.Enter or VirtualKey.Escape))
        {
            return;
        }

        e.Handled = true;
        if (e.Key == VirtualKey.Escape)
        {
            box.Text = person.Typed;
            return;
        }

        Commit(box, person);
    }

    private void NameBox_LostFocus(object sender, RoutedEventArgs e)
    {
        // Not for the box's own right-click menu.
        if (sender is TextBox { Tag: SpeakerPersonRow person } box &&
            box.ContextFlyout?.IsOpen != true &&
            box.SelectionFlyout?.IsOpen != true)
        {
            Commit(box, person);
        }
    }

    private void Commit(TextBox box, SpeakerPersonRow person)
    {
        // A box of a list that has since been replaced names nothing.
        if (_of is not { } of || !_people.Contains(person))
        {
            return;
        }

        var name = SpeakerLabels.CleanName(box.Text);
        box.Text = name;
        if (name == person.Typed && !_unsavedVoices.Contains(person.Voice))
        {
            return;
        }

        // The row learns the name first, so the list is not replaced under the box.
        person.Typed = name;
        NameEntered?.Invoke(of, person.Voice, name);
    }
}
