using EnviousWispr.App.Controls;
using EnviousWispr.App.Services;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace EnviousWispr.App.Pages;

/// <summary>
/// Step 2 of Transcribe a File (#924), with the choices opened from it. It is told what to show and reports what
/// was pressed. The large buttons belong to the page's footer.
/// </summary>
public sealed partial class TranscribeFileSetupView : UserControl
{
    private const double CompactWidth = 640;
    private const double ShortHeight = 520;

    private readonly FilePageViewport _page;
    private readonly FileWaveformView _wave = new();
    private IFilePlayer? _player;
    private TranscribeFileSetupModel? _model;
    private bool _following;
    private bool _hasStill;
    private TranscribeFileSubPage _shownPage;
    private string? _spokenPlay;

    public TranscribeFileSetupView()
    {
        InitializeComponent();
        WaveHost.Children.Add(_wave);
        Choices.CancelRequested += (_, _) => SubPageRequested?.Invoke(this, TranscribeFileSubPage.None);
        Choices.SpeechChosen += (_, engine) => SpeechChosen?.Invoke(this, engine);
        Choices.LanguageChosen += (_, code) => LanguageChosen?.Invoke(this, code);
        Choices.PolishChosen += (_, on) => PolishChosen?.Invoke(this, on);
        Choices.OpenPolishSettingsRequested += (_, _) => OpenPolishSettingsRequested?.Invoke(this, EventArgs.Empty);
        Loaded += (_, _) => Follow();
        Unloaded += (_, _) => StopFollowing();
        _page = new FilePageViewport(this, Fit);
    }

    public event EventHandler? ChangeFileRequested;

    public event EventHandler? RemoveRequested;

    /// <summary>A choice is to be opened, or with <see cref="TranscribeFileSubPage.None"/> closed unused.</summary>
    public event EventHandler<TranscribeFileSubPage>? SubPageRequested;

    public event EventHandler<FinalAsrEngine>? SpeechChosen;

    public event EventHandler<string>? LanguageChosen;

    /// <summary>Whether this file goes through AI polish.</summary>
    public event EventHandler<bool>? PolishChosen;

    public event EventHandler? OpenPolishSettingsRequested;

    /// <summary>"Show help" on the problem line.</summary>
    public event EventHandler? ProblemHelpRequested;

    public void Show(TranscribeFileSetupModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        _model = model;
        SubtitleText.Text = model.Subtitle ?? "";
        SubtitleText.Visibility = Shown(model.Subtitle is not null);
        ProblemLine.Visibility = Shown(model.Problem is not null);
        ProblemText.Text = model.Problem?.Title ?? "";
        FileName.Text = model.File.Name;
        ShowFileDetail();
        LengthText.Text = model.File.Duration is { } length ? Clock(length) : "";
        ShowCell(model.Speech, SpeechLabel, SpeechValue, SpeechDetail, SpeechChange);
        ShowCell(model.Polish, PolishLabel, PolishValue, PolishDetail, PolishChange);
        ShowCell(model.Language, LanguageLabel, LanguageValue, LanguageDetail, LanguageChange);
        ShowCell(model.Speakers, SpeakersLabel, SpeakersValue, SpeakersDetail, change: null);
        EstimateRow.Visibility = Shown(model.TimeEstimate is not null);
        EstimateText.Text = model.TimeEstimate ?? "";
        var choosing = model.SubPage != TranscribeFileSubPage.None;
        Overview.Visibility = Shown(!choosing);
        Choices.Visibility = Shown(choosing);
        Choices.Show(model);
        Fit();
        if (_shownPage != model.SubPage)
        {
            var left = _shownPage;
            _shownPage = model.SubPage;
            FocusAfterChoice(left);
        }
    }

    /// <summary>The loudness of the recording for the bars, or null for a flat line.</summary>
    public void SetPeaks(IReadOnlyList<float>? peaks) => _wave.ShowPeaks(peaks);

    internal void AttachPlayer(IFilePlayer player)
    {
        StopFollowing();
        _player = player;
        _wave.Attach(player);
        SoundRow.Visibility = Visibility.Visible;
        ShowPlayer(player.Current);
        if (IsLoaded)
        {
            Follow();
        }
    }

    /// <summary>A picture from the video, or null for the sound picture.</summary>
    public void SetStill(ImageSource? image)
    {
        _hasStill = image is not null;
        StillTile.Background = image is null ? null : new ImageBrush { ImageSource = image, Stretch = Stretch.UniformToFill };
        Fit();
    }

    // The pressed button is gone with its page: the keyboard goes to the chosen row, and afterwards back to the button.
    private void FocusAfterChoice(TranscribeFileSubPage left)
    {
        if (!IsLoaded)
        {
            return;
        }

        UpdateLayout();
        if (_shownPage != TranscribeFileSubPage.None)
        {
            Choices.FocusChosen();
            return;
        }

        (left switch
        {
            TranscribeFileSubPage.SpeechModel => SpeechChange,
            TranscribeFileSubPage.AiPolish => PolishChange,
            _ => LanguageChange,
        }).Focus(FocusState.Programmatic);
    }

    private static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

    private static string Clock(TimeSpan time) => HistoryPlaybackPresentation.FormatClock((long)time.TotalMilliseconds);

    private static void ShowCell(TranscribeFileChoice choice, TextBlock label, TextBlock value, TextBlock detail, Button? change)
    {
        label.Text = choice.Label;
        value.Text = choice.Value;
        detail.Text = choice.Detail;
        detail.Visibility = Shown(choice.Detail.Length > 0);
        if (change is not null)
        {
            change.Visibility = Shown(choice.CanChange);
        }
    }

    private void Follow()
    {
        if (_player is { } player && !_following)
        {
            _following = true;
            player.StateChanged += ShowPlayer;
            ShowPlayer(player.Current);
        }
    }

    private void StopFollowing()
    {
        if (_player is { } player && _following)
        {
            _following = false;
            player.StateChanged -= ShowPlayer;
        }
    }

    private void ShowPlayer(FilePlayerSnapshot now)
    {
        var (glyph, name) = now.IsPlaying ? ("\uE769", Loc.T("Pause")) : ("\uE768", Loc.T("Play the recording"));
        if (_spokenPlay != name)
        {
            _spokenPlay = name;
            PlayGlyph.Glyph = glyph;
            AutomationProperties.SetName(PlayButton, name);
            ToolTipService.SetToolTip(PlayButton, name);
        }

        PlayButton.IsEnabled = now.IsReady || now.IsPlaying;
        PositionText.Text = Clock(now.Position);
        PlayerProblemText.Text = now.Problem ?? "";
        PlayerProblemText.Visibility = Shown(now.Problem is not null);
    }

    // Not left to Fit alone, which waits for a width: another file must never keep the last one's details.
    private void ShowFileDetail()
    {
        var compact = ActualWidth is > 0 and < CompactWidth;
        ChangeFileButton.Visibility = Shown(!compact && _model?.CanChangeFile == true);
        FileDetail.Text = (compact ? _model?.File.ShortDetail : _model?.File.Detail) ?? "";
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

        var compact = width < CompactWidth;
        var isShort = height is > 0 and < ShortHeight;
        TitleText.Style = (Style)Application.Current.Resources[isShort ? "BrandDayTitleStyle" : "BrandPageTitleStyle"];

        var side = compact ? 84 : 119;
        ArtTile.Width = ArtTile.Height = StillTile.Height = side;
        StillTile.Width = compact ? side : 212;
        ArtTile.Visibility = Shown(!_hasStill);
        StillTile.Visibility = Shown(_hasStill);
        ShowFileDetail();
        WaveHost.Visibility = Shown(!compact);

        SettingRow[] cells = [SpeechCell, PolishCell, LanguageCell, SpeakersCell];
        for (var i = 0; i < cells.Length; i++)
        {
            Grid.SetRow(cells[i], compact ? i : i / 2);
            Grid.SetColumn(cells[i], compact ? 0 : i % 2);
            Grid.SetColumnSpan(cells[i], compact ? 2 : 1);
            var (left, first) = (!compact && i % 2 == 0, i < (compact ? 1 : 2));
            cells[i].BorderThickness = new Thickness(0, first ? 0 : 1, left ? 1 : 0, 0);
        }

        Choices.Fit(width, height);
    }

    private void Play_Click(object sender, RoutedEventArgs e)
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

    private void ChangeFile_Click(object sender, RoutedEventArgs e) => ChangeFileRequested?.Invoke(this, EventArgs.Empty);

    private void Remove_Click(object sender, RoutedEventArgs e) => RemoveRequested?.Invoke(this, EventArgs.Empty);

    private void ChangeSpeech_Click(object sender, RoutedEventArgs e) => Open(TranscribeFileSubPage.SpeechModel);

    private void ChangePolish_Click(object sender, RoutedEventArgs e) => Open(TranscribeFileSubPage.AiPolish);

    private void ChangeLanguage_Click(object sender, RoutedEventArgs e) => Open(TranscribeFileSubPage.Language);

    private void Open(TranscribeFileSubPage page) => SubPageRequested?.Invoke(this, page);

    private void Help_Click(object sender, RoutedEventArgs e) => ProblemHelpRequested?.Invoke(this, EventArgs.Empty);
}
