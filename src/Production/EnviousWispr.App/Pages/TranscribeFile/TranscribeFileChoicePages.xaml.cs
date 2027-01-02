using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App.Pages;

/// <summary>
/// The choice opened from Set up (#924). A picked row is only a draft: Use reports it, Cancel drops it. The draft
/// lives as long as the same choice stays open, however often the page shows it again.
/// </summary>
public sealed partial class TranscribeFileChoicePages : UserControl
{
    // Narrower than this the list and its description stand one above the other.
    private const double StackedWidth = 760;
    private const double ShortHeight = 520;
    private const double MinimumListHeight = 240;
    private const double AroundTheList = 300;

    private TranscribeFileSubPage _page;
    private FileSpeechModelRow[] _speech = [];
    private TranscribeFileLanguageRow[] _languages = [];
    private TranscribeFilePolishRow[] _polish = [];
    private FinalAsrEngine? _speechDraft;
    private string? _languageDraft;
    private TranscribeFilePolishRow? _polishDraft;
    private bool _filling;
    private bool _isShort;

    public TranscribeFileChoicePages() => InitializeComponent();

    public event EventHandler? CancelRequested;

    public event EventHandler<FinalAsrEngine>? SpeechChosen;

    public event EventHandler<string>? LanguageChosen;

    public event EventHandler<bool>? PolishChosen;

    public event EventHandler? OpenPolishSettingsRequested;

    public void Show(TranscribeFileSetupModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var opened = _page != model.SubPage;
        if (opened)
        {
            Forget();
            _page = model.SubPage;
        }

        SpeechList.Visibility = Shown(_page == TranscribeFileSubPage.SpeechModel);
        LanguagePanel.Visibility = Shown(_page == TranscribeFileSubPage.Language);
        PolishPanel.Visibility = Shown(_page == TranscribeFileSubPage.AiPolish);
        FootnoteText.Visibility = SpeechList.Visibility;
        switch (_page)
        {
            case TranscribeFileSubPage.SpeechModel:
                TitleText.Text = Loc.T("Choose a speech model");
                LeadText.Text = model.SpeechLead;
                FootnoteText.Text = FileSpeechModelPresentation.ChooserFootnote;
                if (opened || !_speech.SequenceEqual(model.SpeechRows))
                {
                    ShowSpeech([.. model.SpeechRows]);
                }

                break;
            case TranscribeFileSubPage.Language:
                TitleText.Text = Loc.T("Language of this file");
                LeadText.Text = Loc.T("The main language that people speak.");
                if (opened || !_languages.SequenceEqual(model.LanguageRows))
                {
                    _languages = [.. model.LanguageRows];
                    _languageDraft ??= _languages.FirstOrDefault(row => row.IsSelected)?.Code;
                    ShowLanguages();
                }

                break;
            case TranscribeFileSubPage.AiPolish:
                TitleText.Text = Loc.T("Choose the AI polish");
                LeadText.Text = Loc.T("Only for file imports. Dictation keeps its own choice.");
                if (opened || !_polish.SequenceEqual(model.PolishRows))
                {
                    ShowPolish([.. model.PolishRows]);
                }

                break;
        }

        LeadText.Visibility = Shown(!(_isShort && _page == TranscribeFileSubPage.AiPolish));
        ShowUse();
    }

    /// <param name="width">The width of the step.</param>
    /// <param name="height">The height of the page, 0 while not known.</param>
    public void Fit(double width, double height)
    {
        _isShort = height is > 0 and < ShortHeight;
        LeadText.Visibility = Shown(!(_isShort && _page == TranscribeFileSubPage.AiPolish));
        // A list of every language is long: its own height keeps Use and Cancel close.
        LanguageList.MaxHeight = Math.Max(MinimumListHeight, height - AroundTheList);
        var stacked = width < StackedWidth;
        Grid.SetColumnSpan(PolishList, stacked ? 2 : 1);
        Grid.SetRow(PolishAbout, stacked ? 1 : 0);
        Grid.SetColumn(PolishAbout, stacked ? 0 : 1);
        Grid.SetColumnSpan(PolishAbout, stacked ? 2 : 1);
    }

    /// <summary>Puts the keyboard on the chosen row, or in the search box of the long list.</summary>
    internal void FocusChosen()
    {
        var rows = _page == TranscribeFileSubPage.SpeechModel ? SpeechList.Children : PolishList.Children;
        Control? chosen = _page == TranscribeFileSubPage.Language
            ? SearchBox
            : rows.OfType<RadioButton>().FirstOrDefault(row => row.IsChecked == true) ?? rows.OfType<Control>().FirstOrDefault();
        chosen?.Focus(FocusState.Programmatic);
    }

    private static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

    private static TextBlock Words(string text, string style) => new()
    {
        Text = text,
        Style = (Style)Application.Current.Resources[style],
        TextWrapping = TextWrapping.Wrap,
    };

    private static RadioButton Card(string group, UIElement content, bool chosen) => new()
    {
        GroupName = group,
        Style = (Style)Application.Current.Resources["BrandSelectableCardStyle"],
        Content = content,
        IsChecked = chosen,
        // Room on the right for the check mark of the chosen card.
        Padding = new Thickness(16, 12, 44, 12),
    };

    private void Forget()
    {
        _page = TranscribeFileSubPage.None;
        _speech = [];
        _languages = [];
        _polish = [];
        _speechDraft = null;
        _languageDraft = null;
        _polishDraft = null;
        SearchBox.Text = "";
    }

    private void ShowSpeech(FileSpeechModelRow[] rows)
    {
        _speech = rows;
        if (!rows.Any(row => row.Engine == _speechDraft))
        {
            _speechDraft = rows.FirstOrDefault(row => row.IsSelected)?.Engine;
        }

        SpeechList.Children.Clear();
        foreach (var row in rows)
        {
            var line = new Grid { ColumnSpacing = 12 };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition());
            var icon = new FontIcon { Glyph = row.IconGlyph, FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            line.Children.Add(icon);
            var words = new StackPanel();
            words.Children.Add(Words(row.Name, "BrandRowTitleStyle"));
            words.Children.Add(Words(row.Tagline, "BrandHelperStyle"));
            if (row.Note is { } note)
            {
                words.Children.Add(Words(note, "BrandHelperStyle"));
            }

            Grid.SetColumn(words, 1);
            line.Children.Add(words);

            var card = Card("TranscribeFileSpeech", line, row.Engine == _speechDraft);
            AutomationProperties.SetName(card, row.Note is { } said ? $"{row.Name}, {row.Tagline}, {said}" : $"{row.Name}, {row.Tagline}");
            card.Checked += (_, _) =>
            {
                _speechDraft = row.Engine;
                ShowUse();
            };
            SpeechList.Children.Add(card);
        }
    }

    private void ShowLanguages()
    {
        var sought = SearchBox.Text.Trim();
        ListViewItem[] items = _languages
            .Where(row => sought.Length == 0
                || row.Name.Contains(sought, StringComparison.CurrentCultureIgnoreCase)
                || row.Code.Equals(sought, StringComparison.OrdinalIgnoreCase))
            .Select(row =>
            {
                var words = new StackPanel { Padding = new Thickness(0, 4, 0, 4) };
                words.Children.Add(Words(row.Name, "BrandLanguageNameStyle"));
                if (row.Note is { } note)
                {
                    words.Children.Add(Words(note, "BrandHelperStyle"));
                }

                var item = new ListViewItem { Content = words, Tag = row.Code };
                AutomationProperties.SetName(item, row.Note is { } said ? $"{row.Name}, {said}" : row.Name);
                return item;
            })
            .ToArray();

        _filling = true;
        LanguageList.ItemsSource = items;
        LanguageList.SelectedItem = items.FirstOrDefault(item => (string)item.Tag == _languageDraft);
        _filling = false;
        NoLanguagesText.Visibility = Shown(items.Length == 0);
    }

    private void ShowPolish(TranscribeFilePolishRow[] rows)
    {
        _polish = rows;
        var kept = _polishDraft is { } draft ? rows.FirstOrDefault(row => row.Engine == draft.Engine) : null;
        _polishDraft = kept ?? rows.FirstOrDefault(row => row.IsSelected);
        PolishList.Children.Clear();
        foreach (var row in rows)
        {
            var (chip, word) = row.Engine is null ? ("BrandNeutralChipStyle", "BrandNeutralChipTextStyle")
                : row.IsReady ? ("BrandSuccessChipStyle", "BrandSuccessChipTextStyle")
                : ("BrandWarningChipStyle", "BrandWarningChipTextStyle");
            var line = new StackPanel { Spacing = 4 };
            line.Children.Add(Words(row.Name, "BrandRowTitleStyle"));
            line.Children.Add(new Border
            {
                Style = (Style)Application.Current.Resources[chip],
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = Words(row.Status, word),
            });

            var card = Card("TranscribeFilePolish", line, row.Engine == _polishDraft?.Engine);
            AutomationProperties.SetName(card, $"{row.Name}, {row.Status}");
            card.Checked += (_, _) =>
            {
                _polishDraft = row;
                ShowAbout();
                ShowUse();
            };
            PolishList.Children.Add(card);
        }

        ShowAbout();
    }

    private void ShowAbout()
    {
        AboutName.Text = _polishDraft?.Name ?? "";
        AboutText.Text = _polishDraft?.Description ?? "";
    }

    // The button says what will be used, and waits for a pick that can be used.
    private void ShowUse()
    {
        var name = _page switch
        {
            TranscribeFileSubPage.SpeechModel => _speech.FirstOrDefault(row => row.Engine == _speechDraft)?.Name,
            TranscribeFileSubPage.Language => _languages.FirstOrDefault(row => row.Code == _languageDraft)?.Name,
            TranscribeFileSubPage.AiPolish => _polishDraft?.Name,
            _ => null,
        };
        UseButton.Content = Loc.Format("Use {0}", name ?? "");
        UseButton.Visibility = Shown(name is not null);
        UseButton.IsEnabled = _page != TranscribeFileSubPage.AiPolish || _polishDraft?.IsReady == true;
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_page == TranscribeFileSubPage.Language)
        {
            ShowLanguages();
        }
    }

    private void Language_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // A search that hides the picked language keeps the pick.
        if (!_filling && LanguageList.SelectedItem is ListViewItem { Tag: string code })
        {
            _languageDraft = code;
            ShowUse();
        }
    }

    private void Use_Click(object sender, RoutedEventArgs e)
    {
        switch (_page)
        {
            case TranscribeFileSubPage.SpeechModel when _speechDraft is { } engine:
                SpeechChosen?.Invoke(this, engine);
                break;
            case TranscribeFileSubPage.Language when _languageDraft is { } code:
                LanguageChosen?.Invoke(this, code);
                break;
            case TranscribeFileSubPage.AiPolish when _polishDraft is { } row:
                PolishChosen?.Invoke(this, row.Engine is not null);
                break;
        }
    }

    private void PolishSettings_Click(object sender, RoutedEventArgs e) => OpenPolishSettingsRequested?.Invoke(this, EventArgs.Empty);

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Forget();
        CancelRequested?.Invoke(this, EventArgs.Empty);
    }
}
