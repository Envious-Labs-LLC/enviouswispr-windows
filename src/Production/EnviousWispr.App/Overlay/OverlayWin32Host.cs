using System.Runtime.InteropServices;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Lifecycle;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace EnviousWispr.App.Overlay;

/// <summary>
/// Owns the overlay's window: one transparent window that keeps its size while the pill inside it
/// changes, its click shape, its position and drag, how it appears and disappears, and the cached
/// system animation preference for <see cref="DictationOverlayWindow"/>.
/// </summary>
/// <remarks>
/// The window is shown once and then CLOAKED between dictations rather than hidden, so there is always a
/// composed frame to reveal. It is uncloaked only after the new content has been committed, and cloaked
/// only after the empty content has, which is what keeps a blank or stale frame off the screen.
/// </remarks>
internal sealed class OverlayWin32Host : IDisposable
{
    private const int WorkAreaMargin = 28;
    private const uint MonitorDefaultToNearest = 2;

    private const uint WmGetMinMaxInfo = 0x0024;
    private const uint WmSettingChange = 0x001A;
    private const uint WmNcDestroy = 0x0082;
    private const uint WmEraseBkgnd = 0x0014;
    private const uint WmMouseActivate = 0x0021;
    private const uint WmDisplayChange = 0x007E;
    private const uint MonitorInfoPrimary = 1;
    private const nint MaNoActivate = 3;
    private const int GwlExStyle = -20;
    private const nint WsExNoActivate = 0x08000000;
    private const nuint OverlaySubclassId = 0x45573335;

    private const uint SpiGetClientAreaAnimation = 0x1042;
    private const uint DwmColorNone = 0xFFFFFFFE;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaNcRenderingPolicy = 2;
    private const int DwmwaWindowCornerPreference = 33;
    private const int GwlStyle = -16;
    private const uint WsPopup = 0x80000000;
    private const int BlackBrush = 4;
    private const uint SwpFrameChanged = 0x0020;
    private const uint WdaNone = 0x00;
    private const uint WdaExcludeFromCapture = 0x11;

    // A frame the compositor never reports must not leave the pill stuck in or out of sight.
    private static readonly TimeSpan FrameWaitLimit = TimeSpan.FromMilliseconds(100);

    // Longer before a card is let back into captures: being late only keeps the next content out a moment more.
    private static readonly TimeSpan CardGoneWaitLimit = TimeSpan.FromSeconds(1);

    private delegate nint SubclassProc(
        nint hWnd, uint uMsg, nint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData);

    private readonly AppWindow _appWindow;
    private readonly FrameworkElement _surface;
    private readonly nint _windowHandle;
    private SubclassProc? _subclassProc;
    private nint _subclassedHandle;
    private bool? _animationsEnabledCache;

    private double _rasterScale;
    private int _logicalWidth;
    private int _logicalHeight;
    private double _cornerRadius;
    private bool _bottomAnchored;
    private int _hostWidth;
    private int _hostHeight;
    private int _lastWindowX = int.MinValue;
    private int _lastWindowY = int.MinValue;
    private bool _hasWindowPosition;
    private OverlayRect _shape;
    private int _shapeRadius;
    private bool _hasShape;
    private bool _shown;
    private bool _wanted;
    private bool _cloaked;
    private int _visibilityGeneration;
    private int _shapeGeneration;
    private int _captureGeneration;
    private bool _hiddenFromCapture;
    private bool _captureRefused;
    private int? _captureRefusal;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const nint HwndTopmost = -1;

    private uint? _dragPointer;
    private nint _keyboardFrom;
    private OverlayRect _freePill;
    private PointInt32 _dragFromWindow;
    private NativePoint _dragFromCursor;
    private bool _disposed;

    public OverlayWin32Host(Window window, AppWindow appWindow, Microsoft.UI.Xaml.Controls.Panel surface)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(appWindow);
        ArgumentNullException.ThrowIfNull(surface);
        _appWindow = appWindow;
        _surface = surface;
        _windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(window);

        var dpi = GetDpiForWindow(_windowHandle);
        _rasterScale = dpi > 0 ? dpi / 96d : 1d;

        _ = WindowsToolWindowStyle.HideFromTaskSwitchers(
            () => _appWindow.IsShownInSwitchers = false,
            _windowHandle);
        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.SetBorderAndTitleBar(hasBorder: false, hasTitleBar: false);
        }

        var borderColour = DwmColorNone;
        _ = DwmSetWindowAttribute(_windowHandle, DwmwaBorderColor, ref borderColour, sizeof(uint));
        InstallMinTrackOverride();
        MakeTransparent(window, surface);
        _surface.Opacity = 0;
        _ = SetCloaked(true);
    }

    private void MakeTransparent(Window window, Microsoft.UI.Xaml.Controls.Panel surface)
    {
        window.SystemBackdrop = new TransparentOverlayBackdrop(() =>
            surface.Background =
                ThemeResourceLookup.Resolve<Microsoft.UI.Xaml.Media.Brush>(surface, "PillBackdropFallbackBrush"));

        // A plain popup has no frame, so the client area is the window and Windows draws nothing around it.
        _ = SetWindowLongPtr(_windowHandle, GwlStyle, unchecked((nint)WsPopup));

        // A CLICK ON THE PILL MUST NOT TAKE THE KEYBOARD (#699): the person's words are going into the program
        // in front. Its buttons still answer the mouse and a screen reader.
        _ = SetWindowLongPtr(_windowHandle, GwlExStyle, GetWindowLongPtr(_windowHandle, GwlExStyle) | WsExNoActivate);
        var off = 1u;
        _ = DwmSetWindowAttribute(_windowHandle, DwmwaNcRenderingPolicy, ref off, sizeof(uint));
        _ = DwmSetWindowAttribute(_windowHandle, DwmwaWindowCornerPreference, ref off, sizeof(uint));
        var margins = default(Margins);
        _ = DwmExtendFrameIntoClientArea(_windowHandle, ref margins);

        // Per-pixel transparency: blur-behind over an empty region, with black as the clear colour.
        var empty = CreateRectRgn(-2, -2, -1, -1);
        var blur = new BlurBehind { Flags = 3, Enable = 1, Region = empty };
        _ = DwmEnableBlurBehindWindow(_windowHandle, ref blur);
        if (empty != nint.Zero)
        {
            _ = DeleteObject(empty);
        }

        _ = SetWindowPos(
            _windowHandle, nint.Zero, 0, 0, 0, 0,
            SwpFrameChanged | SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate);
    }

    public int LogicalWidth => _logicalWidth;

    public int LogicalHeight => _logicalHeight;

    public double RasterScale => _rasterScale;

    public bool DraggedThisPresentation { get; private set; }

    /// <summary>A display came, went or changed its work area. Raised inside a window message: answer it later.</summary>
    public event Action? DisplaysChanged;

    /// <summary>Top left of the pill on the screen, for a window placed with <see cref="MoveAndResizeFree"/>.</summary>
    public OverlayPosition FreeOrigin =>
        new(_appWindow.Position.X + _freePill.Left, _appWindow.Position.Y + _freePill.Top);

    public bool AnimationsEnabled => _animationsEnabledCache ??= QueryAnimationsEnabled();

    public void InvalidateAnimationsCache() => _animationsEnabledCache = null;

    public void ResetDrag()
    {
        DraggedThisPresentation = false;
        _hasWindowPosition = false;
        _dragPointer = null;
    }

    /// <summary>
    /// Places a pill of this logical size: sizes the window only if it must, anchors the PILL to the
    /// requested screen edge, and gives the window the pill's shape.
    /// </summary>
    public void MoveAndResize(int width, int height, double cornerRadius, OverlayPillPosition? position)
    {
        _logicalWidth = width;
        _logicalHeight = height;
        _cornerRadius = cornerRadius;
        if (position is { } requested)
        {
            _bottomAnchored = requested == OverlayPillPosition.Bottom;
        }

        var host = OverlayHostGeometry.HostSize(width, height);
        var hostWidth = (int)Math.Ceiling(host.Width * _rasterScale);
        var hostHeight = (int)Math.Ceiling(host.Height * _rasterScale);
        var pill = OverlayHostGeometry.PillRect(hostWidth, hostHeight, width, height, _rasterScale, _bottomAnchored);

        var flags = SwpNoActivate | SwpNoZOrder | SwpNoMove | SwpNoSize;
        var x = 0;
        var y = 0;
        if (hostWidth != _hostWidth || hostHeight != _hostHeight)
        {
            _hostWidth = hostWidth;
            _hostHeight = hostHeight;
            flags &= ~SwpNoSize;
        }

        if (position is { } target && !DraggedThisPresentation &&
            TryComputeTargetOrigin(target, pill.Width, pill.Height, out var pillX, out var pillY))
        {
            x = pillX - pill.Left;
            y = pillY - pill.Top;
            if (!_hasWindowPosition || x != _lastWindowX || y != _lastWindowY)
            {
                _lastWindowX = x;
                _lastWindowY = y;
                _hasWindowPosition = true;
                flags &= ~SwpNoMove;
            }
        }

        if (NeedsWindowGeometryUpdate(flags))
        {
            _ = SetWindowPos(_windowHandle, nint.Zero, x, y, hostWidth, hostHeight, flags);
        }

        ApplyShape(OverlayHostGeometry.WindowShape(pill, _rasterScale));
    }

    /// <summary>
    /// The same for a window with a place of its own anywhere on the screen. The window is only as large as the
    /// pill and its shadow, so Windows scales it for the display the pill is on.
    /// </summary>
    /// <param name="origin">Top left of the pill in screen pixels; null leaves the window where it is.</param>
    public void MoveAndResizeFree(int width, int height, double cornerRadius, double scale, OverlayPosition? origin)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(scale);
        _logicalWidth = width;
        _logicalHeight = height;
        _cornerRadius = cornerRadius;
        if (Math.Abs(scale - _rasterScale) >= 0.001)
        {
            _rasterScale = scale;
            _hasShape = false;
        }

        _hostWidth = (int)Math.Ceiling((width + (OverlayHostGeometry.ShadowMargin * 2)) * scale);
        _hostHeight = (int)Math.Ceiling((height + (OverlayHostGeometry.ShadowMargin * 2)) * scale);
        _freePill = OverlayHostGeometry.PillRect(_hostWidth, _hostHeight, width, height, scale, bottom: false);
        var target = origin ?? default;
        _ = SetWindowPos(
            _windowHandle,
            nint.Zero,
            target.X - _freePill.Left,
            target.Y - _freePill.Top,
            _hostWidth,
            _hostHeight,
            SwpNoActivate | SwpNoZOrder | (origin is null ? SwpNoMove : 0));
        ApplyShape(OverlayHostGeometry.WindowShape(_freePill, scale));
    }

    public static IReadOnlyList<MeetingOverlayDisplay> Displays()
    {
        var displays = new List<MeetingOverlayDisplay>();
        _ = EnumDisplayMonitors(
            nint.Zero,
            nint.Zero,
            (nint monitor, nint deviceContext, ref NativeRect area, nint data) =>
            {
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (GetMonitorInfo(monitor, ref info))
                {
                    var scale = GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0 ? dpi / 96d : 1d;
                    displays.Add(new MeetingOverlayDisplay(
                        new DisplayWorkArea(
                            info.WorkArea.Left, info.WorkArea.Top, info.WorkArea.Right, info.WorkArea.Bottom),
                        scale,
                        (info.Flags & MonitorInfoPrimary) != 0));
                }

                return true;
            },
            nint.Zero);
        return displays.ToArray();
    }

    /// <summary>
    /// Gives this window the keyboard because the person clicked into its text. Nothing else does: every click
    /// still leaves the program in front as it is (<see cref="WmMouseActivate"/>).
    /// </summary>
    public void TakeKeyboard()
    {
        var front = GetForegroundWindow();
        if (front != _windowHandle)
        {
            _keyboardFrom = front;
            _ = SetForegroundWindow(_windowHandle);
        }
    }

    /// <summary>
    /// Call before the text goes away: a concealed window that still had the keyboard would swallow the typing.
    /// </summary>
    public void ReturnKeyboard()
    {
        if (GetForegroundWindow() != _windowHandle)
        {
            return;
        }

        if (_keyboardFrom == nint.Zero || IsIconic(_keyboardFrom) || !SetForegroundWindow(_keyboardFrom))
        {
            // That program is gone. Hiding the window makes Windows choose the next one.
            _shown = false;
            _appWindow.Hide();
        }
    }

    private static bool NeedsWindowGeometryUpdate(uint flags) =>
        (flags & (SwpNoMove | SwpNoSize)) != (SwpNoMove | SwpNoSize);

    public bool ApplyScale(double scale, double cornerRadius, OverlayPillPosition? position = null)
    {
        if (scale <= 0 || Math.Abs(scale - _rasterScale) < 0.001)
        {
            return false;
        }

        _rasterScale = scale;
        _hasShape = false;
        if (_logicalWidth > 0 && _logicalHeight > 0)
        {
            MoveAndResize(_logicalWidth, _logicalHeight, cornerRadius, position);
        }

        return true;
    }

    // While the pill is changing size the window takes both shapes, so neither the old frame nor the
    // new one is ever cut; it narrows once the new frame is on screen.
    private void ApplyShape(OverlayRect shape)
    {
        // Cancels a narrowing still waiting for an older size.
        var generation = ++_shapeGeneration;
        var radius = (int)Math.Ceiling((_cornerRadius + OverlayHostGeometry.ShadowMargin) * _rasterScale * 2);
        if (!NeedsRegionClipUpdate(shape, radius))
        {
            return;
        }

        if (!_hasShape || _cloaked || !_wanted)
        {
            SetShape(shape, radius);
            return;
        }

        // The tighter of the two roundings, so neither pill's corners are cut.
        SetShape(_shape.Union(shape), Math.Min(_shapeRadius, radius));
        _ = NarrowShapeAfterCommitAsync(shape, radius, generation);
    }

    private bool NeedsRegionClipUpdate(OverlayRect shape, int radius) =>
        !_hasShape || shape != _shape || radius != _shapeRadius;

    private async Task NarrowShapeAfterCommitAsync(OverlayRect shape, int radius, int generation)
    {
        await FrameCommittedAsync().ConfigureAwait(true);
        if (generation == _shapeGeneration && !_disposed)
        {
            SetShape(shape, radius);
        }
    }

    private void SetShape(OverlayRect shape, int radius)
    {
        _shape = shape;
        _shapeRadius = radius;
        _hasShape = true;
        var region = CreateRoundRectRgn(shape.Left, shape.Top, shape.Right + 1, shape.Bottom + 1, radius, radius);
        if (region == nint.Zero)
        {
            return;
        }

        if (SetWindowRgn(_windowHandle, region, bRedraw: false) == 0)
        {
            _ = DeleteObject(region);
        }
    }

    private bool TryComputeTargetOrigin(
        OverlayPillPosition position,
        int physicalWidth,
        int physicalHeight,
        out int targetX,
        out int targetY)
    {
        var foreground = GetForegroundWindow();
        var monitor = MonitorFromWindow(foreground, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == nint.Zero || !GetMonitorInfo(monitor, ref info))
        {
            targetX = 0;
            targetY = 0;
            return false;
        }

        var workArea = new DisplayWorkArea(
            info.WorkArea.Left,
            info.WorkArea.Top,
            info.WorkArea.Right,
            info.WorkArea.Bottom);
        var physicalMargin = Math.Max(1, (int)Math.Ceiling(WorkAreaMargin * _rasterScale));
        var target = position == OverlayPillPosition.Bottom
            ? OverlayPlacement.BottomCenter(workArea, physicalWidth, physicalHeight, physicalMargin)
            : OverlayPlacement.TopCenter(workArea, physicalWidth, physicalHeight, physicalMargin);
        targetX = target.X;
        targetY = target.Y;
        return true;
    }

    /// <summary>Composes the window once while cloaked, so the first real show has nothing left to create.</summary>
    public void PreWarm() => EnsureShown();

    /// <summary>Reveals the pill, never taking focus. Call after its content has been set.</summary>
    /// <param name="hiddenFromCapture">Whether screen sharing, recordings and screenshots leave this content out.</param>
    public void ShowUnactivated(bool hiddenFromCapture)
    {
        EnsureShown();
        SetCaptureVisibility(hiddenFromCapture);
        _surface.Opacity = 1;

        // Other topmost windows may have arrived since the last dictation.
        _ = SetWindowPos(
            _windowHandle, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        if (_wanted)
        {
            return;
        }

        _wanted = true;
        _ = CloakAfterCommitAsync(cloaked: false, ++_visibilityGeneration);
    }

    /// <summary>The Windows error number when a card could not be left out of captures; reported once a run.</summary>
    public int? TakeCaptureRefusal()
    {
        var refusal = _captureRefusal;
        _captureRefusal = null;
        return refusal;
    }

    // ON BEFORE A CARD'S FIRST FRAME, OFF ONLY ONCE ITS LAST ONE IS GONE (#707). Both happen in the same turn as the
    // content change, ahead of the frame that draws it. Hiding the pill leaves the setting as it was.
    private void SetCaptureVisibility(bool hidden)
    {
        var generation = ++_captureGeneration;
        if (hidden)
        {
            SetDisplayAffinity(hidden: true);
        }
        else if (_hiddenFromCapture)
        {
            _ = AllowCaptureAfterCommitAsync(generation);
        }
    }

    private async Task AllowCaptureAfterCommitAsync(int generation)
    {
        // NOT CONFIRMED MEANS THE CARD MAY STILL BE THE LAST FRAME: the setting stays on until a later show.
        if (!await WindowCloak.FrameCommittedAsync(CardGoneWaitLimit).ConfigureAwait(true))
        {
            return;
        }

        // Committed is handed to the compositor; this waits for it to have put that frame on the screen.
        _ = DwmFlush();
        if (generation == _captureGeneration && !_disposed)
        {
            SetDisplayAffinity(hidden: false);
        }
    }

    // A refusal leaves the window as it was and the next show tries again. Only a refusal to hide a card is noted.
    private void SetDisplayAffinity(bool hidden)
    {
        if (hidden == _hiddenFromCapture)
        {
            return;
        }

        if (SetWindowDisplayAffinity(_windowHandle, hidden ? WdaExcludeFromCapture : WdaNone))
        {
            _hiddenFromCapture = hidden;
        }
        else if (hidden && !_captureRefused)
        {
            _captureRefused = true;
            _captureRefusal = Marshal.GetLastWin32Error();
        }
    }

    public void Hide()
    {
        if (!_wanted)
        {
            return;
        }

        _wanted = false;
        _surface.Opacity = 0;
        _ = CloakAfterCommitAsync(cloaked: true, ++_visibilityGeneration);
    }

    private void EnsureShown()
    {
        if (_shown)
        {
            return;
        }

        _shown = true;
        _appWindow.Show(activateWindow: false);
    }

    // Reveals or conceals once the frame that goes with it is committed, unless a later show or hide
    // has taken over.
    private async Task CloakAfterCommitAsync(bool cloaked, int generation)
    {
        await FrameCommittedAsync().ConfigureAwait(true);
        if (generation != _visibilityGeneration || _disposed)
        {
            return;
        }

        if (!SetCloaked(cloaked) && cloaked)
        {
            // Invisible either way; hiding outright keeps it from taking clicks.
            _shown = false;
            _appWindow.Hide();
        }
    }

    private bool SetCloaked(bool cloaked)
    {
        var applied = WindowCloak.TrySet(_windowHandle, cloaked);
        if (applied)
        {
            _cloaked = cloaked;
        }

        return applied;
    }

    private static Task<bool> FrameCommittedAsync() => WindowCloak.FrameCommittedAsync(FrameWaitLimit);

    public void BeginDrag(uint pointerId)
    {
        _dragPointer = pointerId;
        _dragFromWindow = new PointInt32(_appWindow.Position.X, _appWindow.Position.Y);
        GetCursorPos(out var cursor);
        _dragFromCursor = cursor;
    }

    public void TryMoveDrag(uint pointerId)
    {
        if (_dragPointer != pointerId)
        {
            return;
        }

        GetCursorPos(out var cursor);
        var moveX = cursor.X - _dragFromCursor.X;
        var moveY = cursor.Y - _dragFromCursor.Y;
        if (moveX == 0 && moveY == 0)
        {
            return;
        }

        DraggedThisPresentation = true;
        _hasWindowPosition = false;
        _appWindow.Move(new PointInt32(_dragFromWindow.X + moveX, _dragFromWindow.Y + moveY));
    }

    public bool EndDrag(uint pointerId)
    {
        if (_dragPointer != pointerId)
        {
            return false;
        }

        _dragPointer = null;
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_subclassedHandle != nint.Zero && _subclassProc is not null)
        {
            _ = RemoveWindowSubclass(_subclassedHandle, _subclassProc, OverlaySubclassId);
            _subclassedHandle = nint.Zero;
        }

        _subclassProc = null;
    }

    private static bool QueryAnimationsEnabled()
    {
        try
        {
            var enabled = true;
            if (SystemParametersInfo(SpiGetClientAreaAnimation, 0, ref enabled, 0))
            {
                return enabled;
            }
        }
        catch
        {
        }

        return true;
    }

    private void InstallMinTrackOverride()
    {
        if (_windowHandle == nint.Zero || _subclassedHandle != nint.Zero)
        {
            return;
        }

        _subclassProc = OnOverlayWindowMessage;
        if (SetWindowSubclass(_windowHandle, _subclassProc, OverlaySubclassId, 0))
        {
            _subclassedHandle = _windowHandle;
        }
        else
        {
            _subclassProc = null;
        }
    }

    private nint OnOverlayWindowMessage(
        nint hWnd, uint uMsg, nint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (uMsg == WmEraseBkgnd && GetClientRect(hWnd, out var client))
        {
            // Black is the clear colour under blur-behind; the theme's own brush is white in Light.
            _ = FillRect(wParam, ref client, GetStockObject(BlackBrush));
            return 1;
        }

        if (uMsg == WmGetMinMaxInfo && lParam != nint.Zero)
        {
            var result = DefSubclassProc(hWnd, uMsg, wParam, lParam);
            var minMax = Marshal.PtrToStructure<MinMaxInfo>(lParam);
            minMax.PtMinTrackSize.X = 1;
            minMax.PtMinTrackSize.Y = 1;
            Marshal.StructureToPtr(minMax, lParam, fDeleteOld: false);
            return result;
        }

        if (uMsg == WmMouseActivate)
        {
            return MaNoActivate;
        }

        if (uMsg == WmSettingChange)
        {
            _animationsEnabledCache = null;
        }

        if (uMsg is WmDisplayChange or WmSettingChange)
        {
            DisplaysChanged?.Invoke();
        }

        if (uMsg == WmNcDestroy && _subclassProc is not null)
        {
            _ = RemoveWindowSubclass(hWnd, _subclassProc, uIdSubclass);
            _subclassedHandle = nint.Zero;
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, ref bool pvParam, uint fWinIni);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(nint windowHandle, uint affinity);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        nint windowHandle, int attribute, ref uint value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmEnableBlurBehindWindow(nint windowHandle, ref BlurBehind blur);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(nint windowHandle, ref Margins margins);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint windowHandle, int index, nint value);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint windowHandle, int index);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint windowHandle, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern int FillRect(nint deviceContext, ref NativeRect rect, nint brush);

    [DllImport("gdi32.dll")]
    private static extern nint GetStockObject(int index);

    [DllImport("gdi32.dll")]
    private static extern nint CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    private static extern nint CreateRoundRectRgn(
        int left, int top, int right, int bottom, int ellipseWidth, int ellipseHeight);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint handle);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(nint windowHandle, nint region, bool bRedraw);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(
        nint hWnd, SubclassProc pfnSubclass, nuint uIdSubclass, nuint dwRefData);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(
        nint hWnd, SubclassProc pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(
        nint hWnd, uint uMsg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint windowHandle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint windowHandle);

    private delegate bool MonitorEnumProc(nint monitor, nint deviceContext, ref NativeRect area, nint data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(nint deviceContext, nint clip, MonitorEnumProc callback, nint data);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint windowHandle);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint windowHandle, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo monitorInfo);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlurBehind
    {
        public uint Flags;
        public int Enable;
        public nint Region;
        public int TransitionOnMaximized;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint PtReserved;
        public NativePoint PtMaxSize;
        public NativePoint PtMaxPosition;
        public NativePoint PtMinTrackSize;
        public NativePoint PtMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect WorkArea;
        public uint Flags;
    }
}
