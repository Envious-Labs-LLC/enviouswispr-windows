using EnviousWispr.App.Controls;
using EnviousWispr.App.Services;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace EnviousWispr.App.Pages;

/// <summary>
/// Step 4 of Transcribe a File: the finished transcript with the recording under it, and the ways to take it along.
/// It shows a model and raises events. The page that holds it saves, copies and renames.
/// </summary>
public sealed partial class TranscribeFileDoneView : UserControl
{
    private const double SideFrom = 840;
    private const double CompactBelow = 640;
    private const double ShortBelow = 520;
    private const double SideWidth = 300;
    private const double Gap = 16;

    // What the transcript, its player and its side need to stay usable. Under this the page itself scrolls.
    private const double LowestBody = 360;

    private readonly FilePageViewport _viewport;
    private TranscribeFileDoneModel? _model;
    private IFilePlayer? _player;
    private FilePlayerSnapshot _now = FilePlayerSnapshot.Closed;
    private bool _following;
    private bool _showing;
    private (bool Side, bool Short, bool HasVideo, bool Picture, TranscribeFileDoneSideForm Form, double Height)? _layout;

    public TranscribeFileDoneView()
    {
        InitializeComponent();
        _viewport = new FilePageViewport(this, InvalidateMeasure);
        DoneHeader.SizeChanged += (_, _) => InvalidateMeasure();
        DoneDocument.NameEntered += (document, voice, name) => NameEntered?.Invoke(document, voice, name);
        DoneDocument.PlayFrom += PlayFrom;
        DoneSide.NameEntered += (document, voice, name) => NameEntered?.Invoke(document, voice, name);
        DoneSide.CopyRequested += (_, _) => CopyRequested?.Invoke(this, EventArgs.Empty);
        DoneSide.SaveTextRequested += (_, _) => SaveTextRequested?.Invoke(this, EventArgs.Empty);
        DoneSide.SaveSubtitlesRequested += format => SaveSubtitlesRequested?.Invoke(format);
        DoneSide.ShareRequested += (_, _) => ShareRequested?.Invoke(this, EventArgs.Empty);
        DoneSide.IncludeNamesToggled += include => IncludeNamesToggled?.Invoke(include);
        DoneSide.HearRequested += Hear;
        DoneSide.PauseRequested += (_, _) => _player?.Pause();
        DoneVideo.HiddenChanged += hidden =>
        {
            InvalidateMeasure();
            VideoHiddenChanged?.Invoke(hidden);
        };
        Loaded += (_, _) => Follow();
        Unloaded += (_, _) => StopFollowing();
    }

    internal event Action<TranscribeFileTextView>? ViewChosen;

    internal event Action<bool>? TimestampsToggled;

    internal event Action<bool>? IncludeNamesToggled;

    /// <summary>A name entered in the transcript or the card, already cleaned: which transcript, which voice, what.</summary>
    internal event Action<string, int, string>? NameEntered;

    internal event EventHandler? CopyRequested;

    internal event EventHandler? SaveTextRequested;

    internal event Action<SubtitleFormat>? SaveSubtitlesRequested;

    internal event EventHandler? ShareRequested;

    internal event EventHandler? GoToReviewRequested;

    /// <summary>The person hid the picture (true) or asked for it again. The page remembers it.</summary>
    internal event Action<bool>? VideoHiddenChanged;

    internal event EventHandler? ProblemHelpRequested;

    /// <summary>The remembered choice about the picture. Setting it raises nothing.</summary>
    internal bool IsVideoHidden
    {
        get => DoneVideo.IsHidden;
        set
        {
            DoneVideo.IsHidden = value;
            InvalidateMeasure();
        }
    }

    internal void AttachPlayer(IFilePlayer player)
    {
        StopFollowing();
        _player = player;
        DoneBar.Attach(player);
        DoneVideo.Attach(player);
        ShowPlayer(player.Current);
        if (IsLoaded)
        {
            Follow();
        }
    }

    internal void Show(TranscribeFileDoneModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var another = _model?.DocumentId != model.DocumentId;
        _model = model;
        _showing = true;
        DoneTitleText.Text = model.Title;
        ToolTipService.SetToolTip(DoneTitleText, model.Title);
        DoneFactsText.Text = model.Facts;
        ShowChips(model.Chips);
        DoneSavedText.Text = DoneUnsavedText.Text = model.SavedText;
        DoneSavedPill.Visibility = Shown(model.IsSaved);
        DoneUnsavedPill.Visibility = Shown(!model.IsSaved);
        ShowProblem(model.Problem);
        ShowNotices(model);

        DoneViewStrip.Visibility = Shown(model.HasCleanedVersion);
        Choose(DoneCleanedButton, model.View == TranscribeFileTextView.Cleaned);
        Choose(DoneMarkedUpButton, model.View == TranscribeFileTextView.MarkedUp);
        Choose(DoneOriginalButton, model.View == TranscribeFileTextView.Original);
        DoneTimes.Visibility = Shown(model.HasTimes);
        DoneTimesSwitch.IsOn = model.ShowTimestamps;
        DoneToolbar.Visibility = Shown(model.HasCleanedVersion || model.HasTimes);
        DoneChangeText.Text = model.ChangeSummary ?? string.Empty;
        DoneChangeText.Visibility = Shown(model.ChangeSummary is not null);
        _showing = false;

        DoneDocument.Show(model.DocumentId, model.Lines, model.People, model.ShowTimestamps && model.HasTimes);
        DoneSide.Show(model);
        if (another)
        {
            DonePage.ChangeView(null, 0, null, disableAnimation: true);
        }

        InvalidateMeasure();
    }

    /// <summary>The words are on the clipboard: the copy button says so for two seconds.</summary>
    internal void ShowCopied() => DoneSide.ShowCopied();

    /// <summary>Whether this voice's last name was not saved; it stops counting as that.</summary>
    internal bool TakeUnsaved(int voice) => DoneSide.TakeUnsaved(voice);

    /// <summary>How the latest save of a voice's name went.</summary>
    internal void Saved(int voice, bool saved) => DoneSide.Saved(voice, saved);

    // The page is as tall as its window, so the transcript gets a height of its own even inside another scroller.
    protected override Size MeasureOverride(Size availableSize)
    {
        var height = double.IsInfinity(availableSize.Height) ? _viewport.Height : availableSize.Height;
        if (height <= 0)
        {
            height = CompactBelow;
        }

        Fit(availableSize.Width, height);
        return base.MeasureOverride(new Size(availableSize.Width, height));
    }

    private void Fit(double width, double height)
    {
        var side = width >= SideFrom;
        var isShort = height < ShortBelow;
        var picture = _now.HasVideo && !DoneVideo.IsHidden;
        var pictureHeight = side ? 169 : Math.Clamp(height * 0.25, 96, 166);
        var lowest = LowestBody + (picture ? side ? 60 : pictureHeight : 0);
        var above = DoneRoot.Padding.Top + DoneRoot.Padding.Bottom + DoneHeader.ActualHeight;
        var total = Math.Max(height, above + lowest);
        // Every kind of file with its explanation needs a tall column; beside a picture or the names there is less room.
        var tall = total - above >= (_model is { People.Count: > 0 } ? 560 : 420);
        var form = !side
            ? TranscribeFileDoneSideForm.Slim
            : tall && !picture && height >= CompactBelow ? TranscribeFileDoneSideForm.Full : TranscribeFileDoneSideForm.Short;
        var layout = (side, isShort, _now.HasVideo, picture, form, total);
        if (_layout == layout)
        {
            return;
        }

        _layout = layout;
        DoneRoot.Height = total;
        DoneRightColumn.Width = new GridLength(side ? SideWidth + Gap : 0);
        // Without a picture its margin must not stay behind.
        DoneVideo.Visibility = Shown(_now.HasVideo);
        DoneVideo.PictureHeight = pictureHeight;
        Place(DoneVideo, 0, side ? 1 : 0, new Thickness(side ? Gap : 0, 0, 0, 12));
        Place(DoneSide, side ? 1 : 2, side ? 1 : 0, side ? new Thickness(Gap, 0, 0, 0) : new Thickness(0, 12, 0, 0));
        // Beside the column the words begin at the top; under a picture of their own they begin below it.
        Grid.SetRow(DoneWords, side ? 0 : 1);
        Grid.SetRowSpan(DoneWords, side ? 3 : 1);
        DoneBar.IsSmall = !side && isShort;
        DoneSide.Form = form;
        // In a narrow window the title keeps the whole line.
        Grid.SetRow(DonePill, !side ? 1 : 0);
        Grid.SetColumn(DonePill, !side ? 0 : 1);
    }

    private static void Place(FrameworkElement view, int row, int column, Thickness margin)
    {
        Grid.SetRow(view, row);
        Grid.SetColumn(view, column);
        view.Margin = margin;
    }

    private static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

    private void ShowChips(IReadOnlyList<string> chips)
    {
        if (chips.SequenceEqual(DoneChips.Children.OfType<Border>().Select(chip => ((TextBlock)chip.Child).Text)))
        {
            return;
        }

        DoneChips.Children.Clear();
        foreach (var chip in chips)
        {
            DoneChips.Children.Add(new Border
            {
                Style = (Style)Application.Current.Resources["BrandNeutralChipStyle"],
                Child = new TextBlock { Text = chip, Style = (Style)Application.Current.Resources["BrandNeutralChipTextStyle"] },
            });
        }
    }

    private void ShowProblem(TranscribeFileProblem? problem)
    {
        DoneProblemLine.Visibility = Shown(problem is not null);
        DoneWarningGlyph.Visibility = Shown(problem is { IsWarning: true });
        DoneNoteGlyph.Visibility = Shown(problem is { IsWarning: false });
        MainWindow.SetLiveRegion(
            DoneProblemText,
            problem is null ? string.Empty : $"{problem.Title}\n{problem.Sentence}",
            Shown(problem is not null));
    }

    private void ShowNotices(TranscribeFileDoneModel model)
    {
        DoneNoticeLine.Visibility = Shown(model.Notices.Count > 0 || model.ShowGoToReview);
        DoneReviewButton.Visibility = Shown(model.ShowGoToReview);
        MainWindow.SetLiveRegion(DoneNoticeText, string.Join('\n', model.Notices), Shown(model.Notices.Count > 0));
    }

    private static void Choose(Button button, bool chosen)
    {
        var chosenStyle = (Style)Application.Current.Resources["BrandSegmentedActiveButtonStyle"];
        if (ReferenceEquals(button.Style, chosenStyle) != chosen)
        {
            MainWindow.ApplyChosenState(
                button, chosen, chosenStyle, (Style)Application.Current.Resources["BrandSegmentedButtonStyle"]);
        }
    }

    // The player lives as long as the app, so a view that left the page must not hang on it.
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
        var picture = _now.HasVideo != now.HasVideo;
        _now = now;
        DoneDocument.ShowPlayer(now);
        DoneSide.ShowPlayer(now);
        if (picture)
        {
            InvalidateMeasure();
        }
    }

    private void PlayFrom(TimeSpan position)
    {
        if (_player is { } player)
        {
            player.Seek(position);
            player.Play();
            DoneDocument.FollowAgain();
        }
    }

    private void Hear(IReadOnlyList<(TimeSpan Start, TimeSpan End)> parts)
    {
        if (_player is { } player)
        {
            player.PlayOnly(parts);
            DoneDocument.FollowAgain();
        }
    }

    private void View_Click(object sender, RoutedEventArgs e)
    {
        var view = ReferenceEquals(sender, DoneCleanedButton)
            ? TranscribeFileTextView.Cleaned
            : ReferenceEquals(sender, DoneMarkedUpButton) ? TranscribeFileTextView.MarkedUp : TranscribeFileTextView.Original;
        if (_model is { } model && model.View != view)
        {
            // After the click is over: the two looks have templates of their own, and a button must not lose its
            // template while it is being pressed.
            DispatcherQueue.TryEnqueue(() => ViewChosen?.Invoke(view));
        }
    }

    // Checked and Unchecked, not Click: a screen reader changes the box without a click.
    // The words beside the switch turn it as well; the switch itself has already done so.
    private void SettingRow_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, DoneTimesLabel) || ReferenceEquals(e.OriginalSource, DoneTimes))
        {
            DoneTimesSwitch.IsOn = !DoneTimesSwitch.IsOn;
        }
    }

    private void Times_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_showing)
        {
            TimestampsToggled?.Invoke(DoneTimesSwitch.IsOn);
        }
    }

    private void Help_Click(object sender, RoutedEventArgs e) => ProblemHelpRequested?.Invoke(this, EventArgs.Empty);

    private void Review_Click(object sender, RoutedEventArgs e) => GoToReviewRequested?.Invoke(this, EventArgs.Empty);
}
