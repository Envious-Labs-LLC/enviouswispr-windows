using System.Numerics;
using EnviousWispr.App.Services;
using EnviousWispr.Core.Localization;
using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;

namespace EnviousWispr.App.Controls;

/// <summary>
/// The picture of the file an <see cref="IFilePlayer"/> plays: a press plays or pauses, and it can be hidden. Takes no
/// room while the file has no picture. The player draws in one element at a time, so a page keeps one of these. Ref: #924.
/// </summary>
public sealed partial class FileVideoView : UserControl
{
    private IFilePlayer? _player;
    private bool _following;
    private bool _isHidden;
    private bool _canHide = true;

    public FileVideoView()
    {
        InitializeComponent();
        PictureHeight = 169;
        Loaded += (_, _) => Follow();
        Unloaded += (_, _) => StopFollowing();
    }

    /// <summary>The person hid the picture (true) or asked for it again. Not raised when <see cref="IsHidden"/> is set.</summary>
    internal event Action<bool>? HiddenChanged;

    /// <summary>Only the "Show video" link is left of a hidden picture.</summary>
    public bool IsHidden
    {
        get => _isHidden;
        set
        {
            _isHidden = value;
            Show(_player?.Current ?? FilePlayerSnapshot.Closed);
        }
    }

    /// <summary>False where the picture has its own place and never needs to make room.</summary>
    public bool CanHide
    {
        get => _canHide;
        set
        {
            _canHide = value;
            HideButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            Show(_player?.Current ?? FilePlayerSnapshot.Closed);
        }
    }

    public double PictureHeight
    {
        get => Picture.Height;
        set => Picture.Height = value;
    }

    internal void Attach(IFilePlayer player)
    {
        StopFollowing();
        _player = player;
        if (IsLoaded)
        {
            Follow();
        }
    }

    private void Follow()
    {
        if (_player is { } player && !_following)
        {
            _following = true;
            player.ShowPictureIn(Screen);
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
            player.ShowPictureIn(null);
        }
    }

    private void Show(FilePlayerSnapshot now)
    {
        var hidden = _isHidden && _canHide;
        Picture.Visibility = now.HasVideo && !hidden ? Visibility.Visible : Visibility.Collapsed;
        ShowLink.Visibility = now.HasVideo && hidden ? Visibility.Visible : Visibility.Collapsed;
        PlaySign.Visibility = now.IsPlaying ? Visibility.Collapsed : Visibility.Visible;
        PlaySignGlyph.Glyph = now.HasEnded ? "\uE72C" : "\uE768";
        AutomationProperties.SetItemStatus(PressArea, now.IsPlaying ? Loc.T("Playing") : Loc.T("Paused"));
    }

    private void PressArea_Click(object sender, RoutedEventArgs e)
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

    private void HideButton_Click(object sender, RoutedEventArgs e) => ChangeHidden(true, HideButton, ShowLink);

    private void ShowLink_Click(object sender, RoutedEventArgs e) => ChangeHidden(false, ShowLink, HideButton);

    private void ChangeHidden(bool hidden, Control pressed, Control next)
    {
        // The pressed control goes away. Its counterpart takes the keyboard, or it would land somewhere else on the page.
        var focus = pressed.FocusState;
        IsHidden = hidden;
        if (focus != FocusState.Unfocused)
        {
            UpdateLayout();
            next.Focus(focus);
        }

        HiddenChanged?.Invoke(hidden);
    }

    // A corner radius on the grid does not cut the video, which Windows draws on a surface of its own.
    private void Picture_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var visual = ElementCompositionPreview.GetElementVisual(Picture);
        var radius = new Vector2((float)Outline.CornerRadius.TopLeft);
        visual.Clip = visual.Compositor.CreateRectangleClip(
            0, 0, (float)e.NewSize.Width, (float)e.NewSize.Height, radius, radius, radius, radius);
    }
}
