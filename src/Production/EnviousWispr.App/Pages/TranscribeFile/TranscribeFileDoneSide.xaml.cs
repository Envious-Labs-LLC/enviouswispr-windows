using EnviousWispr.App.Controls;
using EnviousWispr.Core.Localization;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation;
using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App.Pages;

/// <summary>How much room the Done view gives its side.</summary>
internal enum TranscribeFileDoneSideForm
{
    /// <summary>A column: every kind of file, and what it is for.</summary>
    Full,

    /// <summary>A low column: Copy, Save as and Share.</summary>
    Short,

    /// <summary>The same three on one line, without the people.</summary>
    Slim,
}

/// <summary>Who is talking, and the ways to take the words along. The Done view places it and answers its events.</summary>
public sealed partial class TranscribeFileDoneSide : UserControl
{
    // At least one name stays readable however low the window is.
    private const double LowestPeople = 140;

    private readonly List<(SpeakerPersonRow Person, Button Button, FontIcon Glyph, TextBlock Name, ToggleMenuFlyoutItem Item)> _hear = [];
    private readonly DispatcherQueueTimer _copied;
    // The same voices the card of names counts as not saved, for when that card is not there.
    private readonly HashSet<int> _unsavedVoices = [];
    private TranscribeFileDoneModel? _model;
    private FilePlayerSnapshot _player = FilePlayerSnapshot.Closed;
    private TranscribeFileDoneSideForm _form;
    private IReadOnlyList<(TimeSpan Start, TimeSpan End)> _parts = [];
    private int? _hearing;
    private bool _showing;

    public TranscribeFileDoneSide()
    {
        InitializeComponent();
        _copied = DispatcherQueue.CreateTimer();
        _copied.Interval = TimeSpan.FromSeconds(2);
        _copied.IsRepeating = false;
        _copied.Tick += (_, _) => ShowCopy(copied: false);
        DoneSideNames.NameEntered += (document, voice, name) => NameEntered?.Invoke(document, voice, name);
        DoneSideTakeCard.SizeChanged += (_, _) => FitPeople();
        SizeChanged += (_, _) => FitPeople();
    }

    internal event Action<string, int, string>? NameEntered;

    internal event EventHandler? CopyRequested;

    internal event EventHandler? SaveTextRequested;

    internal event Action<SubtitleFormat>? SaveSubtitlesRequested;

    internal event EventHandler? ShareRequested;

    internal event Action<bool>? IncludeNamesToggled;

    /// <summary>Play only these parts: everything one person says.</summary>
    internal event Action<IReadOnlyList<(TimeSpan Start, TimeSpan End)>>? HearRequested;

    internal event EventHandler? PauseRequested;

    internal TranscribeFileDoneSideForm Form
    {
        get => _form;
        set
        {
            if (_form != value)
            {
                _form = value;
                Arrange();
            }
        }
    }

    internal void Show(TranscribeFileDoneModel model)
    {
        if (_model?.DocumentId != model.DocumentId)
        {
            _hearing = null;
            _copied.Stop();
            ShowCopy(copied: false);
        }

        if (NamesOf(_model) != NamesOf(model))
        {
            _unsavedVoices.Clear();
        }

        _model = model;
        DoneSideNames.Show(NamesOf(model), model.People);
        ListHearButtons(model);

        var any = model.Lines.Count > 0;
        var subtitles = any && model.SubtitleHint is null;
        DoneSideCopyButton.IsEnabled = DoneSideSaveAsButton.IsEnabled = DoneSideShareButton.IsEnabled = DoneSideTextRow.IsEnabled = DoneSideShareRow.IsEnabled = any;
        DoneSideSrtRow.IsEnabled = DoneSideVttRow.IsEnabled = DoneSideSrtItem.IsEnabled = DoneSideVttItem.IsEnabled = subtitles;
        DoneSideSubtitleHint.Text = model.SubtitleHint ?? string.Empty;
        _showing = true;
        DoneSideNamesCheck.IsChecked = DoneSideNamesItem.IsChecked = model.IncludeSpeakerNames;
        _showing = false;
        Arrange();
    }

    internal void ShowPlayer(FilePlayerSnapshot now)
    {
        _player = now;
        // Another place was asked for, or somebody paused: no person is heard alone any more.
        if (_hearing is not null &&
            (!now.IsPlaying || !_parts.Any(part => now.Position >= part.Start - Near && now.Position <= part.End + Near)))
        {
            _hearing = null;
        }

        var plays = now is { IsReady: true, CanSeek: true } && _hear.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (DoneSideHearButtons.Visibility != plays)
        {
            DoneSideHearButtons.Visibility = plays;
        }

        var menu = _form == TranscribeFileDoneSideForm.Slim ? plays : Visibility.Collapsed;
        if (DoneSideHearMenuButton.Visibility != menu)
        {
            DoneSideHearMenuButton.Visibility = menu;
        }

        foreach (var (person, button, glyph, _, item) in _hear)
        {
            var heard = person.Voice == _hearing;
            if (item.IsChecked != heard)
            {
                item.IsChecked = heard;
            }

            var sign = heard ? "\uE769" : "\uE768";
            if (glyph.Glyph != sign)
            {
                glyph.Glyph = sign;
                AutomationProperties.SetItemStatus(button, heard ? Loc.T("Playing") : string.Empty);
            }
        }
    }

    private static TimeSpan Near => TimeSpan.FromSeconds(1);

    /// <summary>The words are on the clipboard: the button says so for two seconds.</summary>
    internal void ShowCopied()
    {
        ShowCopy(copied: true);
        _copied.Stop();
        _copied.Start();
        // A changed label inside a button is not read out.
        MainWindow.AnnounceCopied(DoneSideCopyButton);
    }

    internal bool TakeUnsaved(int voice)
    {
        _unsavedVoices.Remove(voice);
        ShowNameProblem();
        return DoneSideNames.TakeUnsaved(voice);
    }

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

        ShowNameProblem();
        DoneSideNames.Saved(voice, saved);
    }

    // Which transcript the card of names is about, or null for no card.
    private static string? NamesOf(TranscribeFileDoneModel? model) => model is { People.Count: > 0 } ? model.DocumentId : null;

    private void ShowNameProblem()
    {
        var shown = _form == TranscribeFileDoneSideForm.Slim && _unsavedVoices.Count > 0;
        MainWindow.SetLiveRegion(
            DoneSideNameProblem, shown ? SpeakerTranscriptPresentation.NameNotSavedSentence : string.Empty, Shown(shown));
    }

    private bool IsMarkedUp => _model?.View == TranscribeFileTextView.MarkedUp;

    private void ShowCopy(bool copied)
    {
        DoneSideCopyGlyph.Glyph = copied ? "\uE73E" : "\uE8C8";
        var copies = IsMarkedUp ? Loc.T("Copy cleaned") : Loc.T("Copy everything");
        DoneSideCopyText.Text = copied
            ? Loc.T("Copied")
            : _form == TranscribeFileDoneSideForm.Slim ? Loc.T("Copy") : copies;
        AutomationProperties.SetName(DoneSideCopyButton, copied ? DoneSideCopyText.Text : copies);
    }

    // The marked up view has no text of its own to give away, so every way out says that the cleaned text goes.
    private void SayWhatGoesOut(bool full)
    {
        var marked = IsMarkedUp;
        SayFor(DoneSideSrtRow, DoneSideSrtLine, marked ? Loc.T("Saves the cleaned text") : Loc.T("For video editors and YouTube"));
        SayFor(DoneSideVttRow, DoneSideVttLine, marked ? Loc.T("Saves the cleaned text") : Loc.T("For video on a website"));
        SayFor(DoneSideTextRow, DoneSideTextLine, marked ? Loc.T("Saves the cleaned text") : Loc.T("For notes and documents"));
        DoneSideShareTitle.Text = marked ? Loc.T("Share cleaned") : Loc.T("Share");
        AutomationProperties.SetName(DoneSideShareRow, DoneSideShareTitle.Text);

        // Save as and Share beside each other have no room for longer words, so one line above them says it.
        DoneSideCleanedNote.Visibility = Shown(marked && !full);
        var note = marked ? DoneSideCleanedNote.Text : string.Empty;
        AutomationProperties.SetHelpText(DoneSideShareButton, note);
        AutomationProperties.SetHelpText(DoneSideSaveAsButton, $"{note} {_model?.SubtitleHint}".Trim());
    }

    private static void SayFor(Button row, TextBlock line, string words)
    {
        line.Text = words;
        AutomationProperties.SetHelpText(row, words);
    }

    private void Arrange()
    {
        var slim = _form == TranscribeFileDoneSideForm.Slim;
        var full = _form == TranscribeFileDoneSideForm.Full;
        var people = _model is { People.Count: > 0 };
        DoneSidePeopleScroll.Visibility = Shown(!slim && people);
        DoneSideTakeCard.Style = slim ? null : (Style)Application.Current.Resources["BrandSettingsCardStyle"];
        if (!slim)
        {
            DoneSideTakeCard.Padding = new Thickness(full ? 16 : 12);
        }
        else
        {
            DoneSideTakeCard.ClearValue(Border.PaddingProperty);
        }

        DoneSideTakeTitle.Visibility = Shown(!slim);
        DoneSideFileRows.Visibility = Shown(full);
        DoneSideSaveAsButton.Visibility = DoneSideShareButton.Visibility = Shown(!full);
        // On one line the choice about the names and the reason against subtitles have room in the menu and its tip only.
        DoneSideNamesCheck.Visibility = Shown(!slim && people);
        DoneSideNamesItem.Visibility = DoneSideNamesSeparator.Visibility = Shown(slim && people);
        DoneSideSubtitleHint.Visibility = Shown(!slim && _model?.SubtitleHint is not null);
        ToolTipService.SetToolTip(DoneSideSaveAsButton, slim ? _model?.SubtitleHint : null);
        SayWhatGoesOut(full);
        ShowNameProblem();

        DoneSideThirdColumn.Width = slim ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        DoneSideActions.ColumnSpacing = slim ? 8 : 4;
        Grid.SetColumnSpan(DoneSideCopyButton, slim ? 1 : 2);
        Grid.SetRow(DoneSideSaveAsButton, slim ? 0 : 1);
        Grid.SetColumn(DoneSideSaveAsButton, slim ? 1 : 0);
        Grid.SetRow(DoneSideShareButton, slim ? 0 : 1);
        Grid.SetColumn(DoneSideShareButton, slim ? 2 : 1);
        ShowCopy(_copied.IsRunning);
        ShowPlayer(_player);
        FitPeople();
    }

    private static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

    private void FitPeople()
    {
        if (_form != TranscribeFileDoneSideForm.Slim && ActualHeight > 0)
        {
            DoneSidePeopleScroll.MaxHeight = Math.Max(LowestPeople, ActualHeight - DoneSideTakeCard.ActualHeight - DoneSideColumn.Spacing);
        }
    }

    private void ListHearButtons(TranscribeFileDoneModel model)
    {
        var people = model.People.Where(person => PartsOf(person.Voice).Count > 0).ToList();
        if (!people.Select(person => person.Voice).SequenceEqual(_hear.Select(hear => hear.Person.Voice)))
        {
            _hear.Clear();
            DoneSideHearButtons.Children.Clear();
            DoneSideHearMenu.Items.Clear();
            foreach (var person in people)
            {
                var voice = person.Voice;
                var glyph = new FontIcon { FontSize = 12, Glyph = "\uE768" };
                AutomationProperties.SetAccessibilityView(glyph, AccessibilityView.Raw);
                var name = new TextBlock
                {
                    MaxWidth = (double)Application.Current.Resources["BrandSpeakerNameMaxWidth"] / 2,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                var button = new Button
                {
                    Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"],
                    Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { glyph, name } },
                };
                button.Click += (_, _) => Hear(voice);
                DoneSideHearButtons.Children.Add(button);
                var item = new ToggleMenuFlyoutItem();
                item.Click += (_, _) => Hear(voice);
                DoneSideHearMenu.Items.Add(item);
                _hear.Add((person, button, glyph, name, item));
            }
        }

        for (var i = 0; i < people.Count; i++)
        {
            var (_, button, _, name, item) = _hear[i];
            name.Text = people[i].ToString();
            var spoken = Loc.Format("Play only {0}", name.Text);
            AutomationProperties.SetName(button, spoken);
            ToolTipService.SetToolTip(button, spoken);
            item.Text = spoken;
        }
    }

    private List<(TimeSpan Start, TimeSpan End)> PartsOf(int voice) =>
        [.. (_model?.Lines ?? [])
            .Where(line => line.Voice == voice && line.StartMs is long start && line.EndMs > start)
            .Select(line => (TimeSpan.FromMilliseconds(line.StartMs!.Value), TimeSpan.FromMilliseconds(line.EndMs!.Value)))];

    private void Hear(int voice)
    {
        if (_hearing == voice)
        {
            PauseRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        var parts = PartsOf(voice);
        if (parts.Count == 0)
        {
            ShowPlayer(_player);
            return;
        }

        HearRequested?.Invoke(parts);
        // After the request: what the player said meanwhile was still about the person before.
        (_hearing, _parts) = (voice, parts);
        ShowPlayer(_player);
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => CopyRequested?.Invoke(this, EventArgs.Empty);

    private void SaveText_Click(object sender, RoutedEventArgs e) => SaveTextRequested?.Invoke(this, EventArgs.Empty);

    private void SaveSrt_Click(object sender, RoutedEventArgs e) => SaveSubtitlesRequested?.Invoke(SubtitleFormat.Srt);

    private void SaveVtt_Click(object sender, RoutedEventArgs e) => SaveSubtitlesRequested?.Invoke(SubtitleFormat.Vtt);

    private void Share_Click(object sender, RoutedEventArgs e) => ShareRequested?.Invoke(this, EventArgs.Empty);

    private void NamesItem_Click(object sender, RoutedEventArgs e) => IncludeNamesToggled?.Invoke(DoneSideNamesItem.IsChecked);

    // Checked and Unchecked, not Click: a screen reader changes the box without a click.
    private void NamesCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_showing)
        {
            IncludeNamesToggled?.Invoke(DoneSideNamesCheck.IsChecked == true);
        }
    }
}
