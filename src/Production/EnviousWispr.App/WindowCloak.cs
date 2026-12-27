using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Media;

namespace EnviousWispr.App;

/// <summary>Keeps a window off the screen until what it holds is drawn. The pill and the main window both use it.</summary>
/// <remarks>
/// A cloaked window is shown, laid out and drawn as usual, and Windows simply does not put it on the screen.
/// </remarks>
internal static class WindowCloak
{
    private const int DwmwaCloak = 13;

    /// <summary>Cloaks or reveals the window. False when Windows refused, which leaves the window as it was.</summary>
    public static bool TrySet(nint windowHandle, bool cloaked)
    {
        var value = cloaked ? 1u : 0u;
        return DwmSetWindowAttribute(windowHandle, DwmwaCloak, ref value, sizeof(uint)) >= 0;
    }

    /// <summary>
    /// Completes once XAML has drawn the current content AND the compositor has committed it, or once each
    /// of those has had <paramref name="limit"/> and not reported. Call it on the window thread, before the
    /// change whose frame is wanted can be drawn. True when both reported in time.
    /// </summary>
    public static async Task<bool> FrameCommittedAsync(TimeSpan limit)
    {
        var rendered = new TaskCompletionSource();
        EventHandler<RenderedEventArgs> onRendered = (_, _) => rendered.TrySetResult();
        CompositionTarget.Rendered += onRendered;
        bool renderedInTime;
        try
        {
            renderedInTime = await WithinAsync(rendered.Task, limit).ConfigureAwait(true);
        }
        finally
        {
            CompositionTarget.Rendered -= onRendered;
        }

        var commit = CompositionTarget.GetCompositorForCurrentThread().RequestCommitAsync().AsTask();
        var committedInTime = await WithinAsync(commit, limit).ConfigureAwait(true);
        return renderedInTime && committedInTime;
    }

    // Returns when the work ends or the limit passes, on the window thread, and throws for neither.
    // Asked of the bounded wait, not of the work: work that finished after the limit did not finish in time.
    private static async Task<bool> WithinAsync(Task work, TimeSpan limit)
    {
        var wait = work.WaitAsync(limit);
        await wait.ConfigureAwait(
            ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        return wait.IsCompletedSuccessfully;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        nint windowHandle, int attribute, ref uint value, int size);
}
