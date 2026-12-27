using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace EnviousWispr.App.Overlay;

/// <summary>
/// A window backdrop that paints nothing, so only what XAML draws is visible. If Windows refuses it,
/// <paramref name="failed"/> runs and the window keeps a dark surface inside its pill shape.
/// </summary>
internal sealed class TransparentOverlayBackdrop(Action failed) : SystemBackdrop
{
    // Lives as long as the process: the system compositor needs its queue until exit.
    private static nint s_queueController;
    private Windows.UI.Composition.Compositor? _compositor;

    // NEITHER OVERRIDE CALLS THE BASE METHOD (#711). The base connect signs the backdrop up for theme, High
    // Contrast and active-window changes, none of which a transparent brush needs. WinUI keeps the window for
    // that call back only weakly: after a memory clean-up it passes none, and the app closes. The base
    // disconnect only undoes the sign-up.
    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        try
        {
            EnsureSystemDispatcherQueue();
            _compositor ??= new Windows.UI.Composition.Compositor();
            connectedTarget.SystemBackdrop =
                _compositor.CreateColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException
            or NotSupportedException or UnauthorizedAccessException)
        {
            failed();
        }
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        disconnectedTarget.SystemBackdrop = null;
        _compositor?.Dispose();
        _compositor = null;
    }

    // The system compositor needs a Windows.System dispatcher queue on this thread.
    private static void EnsureSystemDispatcherQueue()
    {
        if (Windows.System.DispatcherQueue.GetForCurrentThread() is not null || s_queueController != nint.Zero)
        {
            return;
        }

        var options = new DispatcherQueueOptions
        {
            Size = Marshal.SizeOf<DispatcherQueueOptions>(),
            ThreadType = 2,
            ApartmentType = 2,
        };
        Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(options, out var controller));
        s_queueController = controller;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions
    {
        public int Size;
        public int ThreadType;
        public int ApartmentType;
    }

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(DispatcherQueueOptions options, out nint controller);
}
