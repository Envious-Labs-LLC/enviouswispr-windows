using EnviousWispr.App.Localization;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Overlay;

/// <summary>
/// Floats on the screen while a meeting is recorded, as a small pill or as a card with the notes. A window of its
/// own: the dictation overlay shows dictations and call cards at the same time. What is shown is decided by
/// <see cref="MeetingOverlayState"/>, and where by <see cref="MeetingOverlayPlacement"/>.
/// </summary>
public sealed partial class MeetingRecordingOverlayWindow : Window, IDisposable
{
    private const double CardCornerRadius = 12;

    private readonly OverlayWin32Host _win32Host;
    private readonly OverlayShadow _shadow;
    private readonly MeetingNotesDraft _notes;
    private readonly PointerEventHandler _notesBoxPressed;
    private MeetingOverlayState _state = new();
    private MeetingOverlayShape _shownShape;
    private MeetingOverlayPlace? _place;
    private MeetingNotesEditor? _editor;
    private Guid? _openingNotesOf;
    private XamlRoot? _observedXamlRoot;
    private bool _dragging;
    private bool _closed;

    public MeetingRecordingOverlayWindow(MeetingNotesDraft notes)
    {
        ArgumentNullException.ThrowIfNull(notes);
        InitializeComponent();
        Title = Loc.T("EnviousWispr meeting recording"); // screen readers say it
        InterfaceLanguageStartup.Mark(MeetingOverlaySurface);
        _notes = notes;
        _win32Host = new OverlayWin32Host(this, AppWindow, MeetingOverlayHost);
        _win32Host.DisplaysChanged += OnDisplaysChanged;
        _shadow = new OverlayShadow(MeetingOverlayShadow);

        // The box marks a press as handled, so a handler in the markup would never run.
        _notesBoxPressed = NotesBox_PointerPressed;
        MeetingOverlayNotesBox.AddHandler(UIElement.PointerPressedEvent, _notesBoxPressed, handledEventsToo: true);
        MeetingOverlaySurface.ActualThemeChanged += OnThemeChanged;
        MeetingOverlaySurface.Loaded += OnSurfaceLoaded;
        AppWindow.Closing += OnClosing;
        Closed += OnClosed;
    }

    /// <summary>The newest typing is already with the notes draft when this is raised.</summary>
    public event Action? StopRequested;

    public event Action<Guid>? OpenInHistoryRequested;

    /// <summary>The person moved the overlay: the place to remember.</summary>
    public event Action<MeetingOverlayPlace>? PlaceChanged;

    public void SetMode(MeetingOverlayMode mode) => Apply(_state.WithMode(mode));

    /// <param name="meetingId">The meeting being recorded right now; null while one starts, stops or none runs.</param>
    public void SetRecording(Guid? meetingId)
    {
        if (meetingId != _state.MeetingId)
        {
            CloseNotes();
        }

        Apply(_state.WithRecording(meetingId));
    }

    public void SetElapsed(TimeSpan elapsed)
    {
        if (!_closed)
        {
            MeetingOverlayPillTime.Text = MeetingOverlayCardTime.Text = MeetingFormatters.FormatElapsed(elapsed);
        }
    }

    /// <summary>The remembered place, or null for the start place.</summary>
    public void SetPlace(MeetingOverlayPlace? place)
    {
        _place = place;
        PlaceWindow();
    }

    /// <summary>Hands the card's newest words to the notes draft: a text box reports a change a moment late.</summary>
    private void CommitNotes() => _editor?.Type(MeetingOverlayNotesBox.Text);

    // The window root, so everything inside it follows.
    public void ApplyTheme(ElementTheme theme) => MeetingOverlayHost.RequestedTheme = theme;

    /// <summary>The Windows error number when the overlay could not be left out of captures; reported once a run.</summary>
    public int? TakeCaptureRefusal() => _win32Host.TakeCaptureRefusal();

    /// <summary>Saves the card's words and closes the window.</summary>
    public void Dispose()
    {
        if (!_closed)
        {
            Cleanup();
            Close();
        }
    }

    private void Apply(MeetingOverlayState state)
    {
        _state = state;
        if (_closed)
        {
            return;
        }

        // Also when the card stays up and only the meeting behind it changed.
        if (state.Shape == MeetingOverlayShape.Notes && state.MeetingId is { } meetingId
            && _editor is null && _openingNotesOf != meetingId)
        {
            _ = OpenNotesAsync(meetingId);
        }

        if (state.Shape == _shownShape)
        {
            return;
        }

        if (_shownShape == MeetingOverlayShape.Notes)
        {
            CommitNotes();
            _win32Host.ReturnKeyboard();
        }

        _shownShape = state.Shape;
        if (_shownShape == MeetingOverlayShape.None)
        {
            EndDrag();
            _win32Host.Hide();
            return;
        }

        var notes = _shownShape == MeetingOverlayShape.Notes;
        MeetingOverlayPill.Visibility = notes ? Visibility.Collapsed : Visibility.Visible;
        MeetingOverlayCard.Visibility = notes ? Visibility.Visible : Visibility.Collapsed;
        PlaceWindow();
        _win32Host.ShowUnactivated(hiddenFromCapture: true);
    }

    private static double CornerRadiusOf(MeetingOverlayShape shape) => shape == MeetingOverlayShape.Pill
        ? MeetingOverlayPlacement.SizeOf(shape).Height / 2d
        : CardCornerRadius;

    private void PlaceWindow()
    {
        if (_closed || _dragging || _shownShape == MeetingOverlayShape.None)
        {
            return;
        }

        if (MeetingOverlayPlacement.Fit(_place, _shownShape, OverlayWin32Host.Displays()) is { } bounds)
        {
            Resize(bounds.Scale, new OverlayPosition(bounds.Left, bounds.Top));
        }
        else
        {
            Resize(_win32Host.RasterScale, origin: null);
        }
    }

    private void Resize(double scale, OverlayPosition? origin)
    {
        var (width, height) = MeetingOverlayPlacement.SizeOf(_shownShape);
        var radius = CornerRadiusOf(_shownShape);
        MeetingOverlayPlate.Width = width;
        MeetingOverlayPlate.Height = height;
        MeetingOverlayPlate.Margin = new Thickness(OverlayHostGeometry.ShadowMargin);
        MeetingOverlaySurface.CornerRadius = MeetingOverlayEdge.CornerRadius = new CornerRadius(radius);
        _shadow.Update(MeetingOverlayShadow, width, height, radius);
        _win32Host.MoveAndResizeFree(width, height, radius, scale, origin);
    }

    private async Task OpenNotesAsync(Guid meetingId)
    {
        _openingNotesOf = meetingId;
        var editor = await _notes.OpenAsync(meetingId).ConfigureAwait(true);
        if (_closed || _openingNotesOf != meetingId)
        {
            editor.Dispose(); // another meeting, or none, by now
            return;
        }

        _openingNotesOf = null;
        _editor = editor;
        editor.TextChanged += OnNotesTextChanged;
        editor.StatusChanged += ShowNotesStatus;
        MeetingOverlayNotesBox.Text = editor.Take(null);
        editor.BoxText = () => MeetingOverlayNotesBox.Text;
        ShowNotesStatus();
    }

    private void CloseNotes()
    {
        _openingNotesOf = null;
        if (_editor is not { } editor)
        {
            return;
        }

        _editor = null;
        editor.TextChanged -= OnNotesTextChanged;
        editor.StatusChanged -= ShowNotesStatus;
        editor.Dispose(); // takes the box's newest words and saves them
        MeetingOverlayNotesBox.Text = string.Empty;
        MeetingOverlayNotesBox.IsEnabled = false;
        MeetingOverlayNotesStatus.Text = string.Empty;
        MeetingOverlayTryAgainButton.Visibility = Visibility.Collapsed;
    }

    private void OnNotesTextChanged()
    {
        if (_editor is { } editor)
        {
            ShowChangedNotes(MeetingOverlayNotesBox, editor);
        }
    }

    /// <summary>Puts notes that changed somewhere else into a box, and leaves the cursor where it was.</summary>
    internal static void ShowChangedNotes(TextBox box, MeetingNotesEditor editor)
    {
        var text = editor.Take(box.Text);
        if (text != box.Text.ReplaceLineEndings("\n"))
        {
            var caret = box.SelectionStart;
            box.Text = text;
            box.SelectionStart = Math.Min(caret, box.Text.Length);
        }
    }

    private void ShowNotesStatus()
    {
        if (_editor is not { } editor)
        {
            return;
        }

        var status = editor.Status;
        MeetingOverlayNotesBox.IsEnabled = status != MeetingNotesStatus.Unreadable;
        var stuck = status is MeetingNotesStatus.Refused or MeetingNotesStatus.Unreadable;
        MeetingOverlayTryAgainButton.Visibility = stuck ? Visibility.Visible : Visibility.Collapsed;
        var text = MeetingNotesDraft.StatusText(status);
        if (text == MeetingOverlayNotesStatus.Text)
        {
            return;
        }

        MeetingOverlayNotesStatus.Text = text;
        if (stuck)
        {
            // Only what needs the person is read out: "Saved" comes after every pause in the typing.
            (FrameworkElementAutomationPeer.FromElement(MeetingOverlayNotesStatus)
                    ?? FrameworkElementAutomationPeer.CreatePeerForElement(MeetingOverlayNotesStatus))
                ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    private void NotesBox_TextChanged(object sender, TextChangedEventArgs e) => CommitNotes();

    private void NotesBox_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _win32Host.TakeKeyboard();
        _ = MeetingOverlayNotesBox.Focus(FocusState.Pointer);
    }

    private async void TryAgainButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editor is { } editor)
        {
            CommitNotes();
            await editor.TryAgainAsync().ConfigureAwait(true);
        }
    }

    private void NotesButton_Click(object sender, RoutedEventArgs e) => Apply(_state.Expand());

    private void CollapseButton_Click(object sender, RoutedEventArgs e) => Apply(_state.Collapse());

    private void HideButton_Click(object sender, RoutedEventArgs e) => Apply(_state.Hide());

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        CommitNotes();
        StopRequested?.Invoke();
    }

    private void HistoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_state.MeetingId is { } meetingId)
        {
            CommitNotes();
            OpenInHistoryRequested?.Invoke(meetingId);
        }
    }

    private void Surface_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(null).Properties.IsLeftButtonPressed && MeetingOverlaySurface.CapturePointer(e.Pointer))
        {
            _dragging = true;
            _win32Host.BeginDrag(e.Pointer.PointerId);
        }
    }

    private void Surface_PointerMoved(object sender, PointerRoutedEventArgs e) =>
        _win32Host.TryMoveDrag(e.Pointer.PointerId);

    private void Surface_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_win32Host.EndDrag(e.Pointer.PointerId))
        {
            return;
        }

        MeetingOverlaySurface.ReleasePointerCapture(e.Pointer);
        var moved = _win32Host.DraggedThisPresentation;
        EndDrag();
        if (!moved || _shownShape == MeetingOverlayShape.None)
        {
            return;
        }

        var origin = _win32Host.FreeOrigin;
        var width = (int)Math.Ceiling(MeetingOverlayPlacement.SizeOf(_shownShape).Width * _win32Host.RasterScale);
        var dropped = new MeetingOverlayPlace(origin.X + width, origin.Y);
        var place = MeetingOverlayPlacement.Drop(dropped, _shownShape, OverlayWin32Host.Displays())?.Place ?? dropped;
        SetPlace(place);
        PlaceChanged?.Invoke(place);
    }

    private void EndDrag()
    {
        _dragging = false;
        _win32Host.ResetDrag();
    }

    private void OnDisplaysChanged() => DispatcherQueue.TryEnqueue(PlaceWindow);

    private void OnThemeChanged(FrameworkElement sender, object args)
    {
        if (_shownShape != MeetingOverlayShape.None)
        {
            var (width, height) = MeetingOverlayPlacement.SizeOf(_shownShape);
            _shadow.Update(MeetingOverlayShadow, width, height, CornerRadiusOf(_shownShape));
        }
    }

    private void OnSurfaceLoaded(object sender, RoutedEventArgs e)
    {
        if (_observedXamlRoot is null && MeetingOverlaySurface.XamlRoot is { } root)
        {
            _observedXamlRoot = root;
            root.Changed += OnXamlRootChanged;
        }
    }

    // Windows resizes a window itself when it reaches a display with another scale, so the size is set again.
    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (_closed || _shownShape == MeetingOverlayShape.None)
        {
            return;
        }

        if (_dragging)
        {
            Resize(sender.RasterizationScale, origin: null);
        }
        else
        {
            PlaceWindow();
        }
    }

    // Alt+F4 in the notes card hides the overlay for this recording: a closed window could not show the next one.
    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        args.Cancel = true;
        Apply(_state.Hide());
    }

    private void OnClosed(object sender, WindowEventArgs args) => Cleanup();

    private void Cleanup()
    {
        if (_closed)
        {
            return;
        }

        CloseNotes();
        _closed = true;
        AppWindow.Closing -= OnClosing;
        Closed -= OnClosed;
        MeetingOverlayNotesBox.RemoveHandler(UIElement.PointerPressedEvent, _notesBoxPressed);
        MeetingOverlaySurface.ActualThemeChanged -= OnThemeChanged;
        MeetingOverlaySurface.Loaded -= OnSurfaceLoaded;
        if (_observedXamlRoot is not null)
        {
            _observedXamlRoot.Changed -= OnXamlRootChanged;
        }

        _win32Host.DisplaysChanged -= OnDisplaysChanged;
        _win32Host.Dispose();
    }
}
