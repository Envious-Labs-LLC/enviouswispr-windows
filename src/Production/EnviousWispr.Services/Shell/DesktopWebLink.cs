using System.Diagnostics;
using System.Runtime.InteropServices;

namespace EnviousWispr.Services.Shell;

public enum WebLinkResult
{
    Opened,

    NotOpened,

    /// <summary>Windows' desktop did not answer in time. The page may still appear, so it is not asked twice.</summary>
    NoAnswer,
}

/// <summary>
/// The one way the app opens a web address. A browser the app starts itself (<c>Process.Start</c> or
/// <c>Launcher.LaunchUriAsync</c>) is its child, and a meeting records every sound except the app's own
/// process tree, so a call in that browser would be silent. The desktop's shell is asked to open it instead.
/// An address can carry one-time sign-in values: it is never logged and never put into an exception.
/// </summary>
public static class DesktopWebLink
{
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(10);
    private static readonly Guid ShellWindowsClass = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");

    public static Task<WebLinkResult> OpenAsync(Uri address) =>
        OpenAsync(address, OpenThroughDesktopShell, OpenFromThisProcess, AnswerLimit);

    internal static async Task<WebLinkResult> OpenAsync(
        Uri address,
        Func<string, bool> desktopShell,
        Func<string, bool> fromThisProcess,
        TimeSpan answerLimit)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!address.IsAbsoluteUri || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp))
        {
            return WebLinkResult.NotOpened;
        }

        var url = address.AbsoluteUri;
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Its own thread: the call goes into another program, which may not come back.
        var thread = new Thread(() => answer.TrySetResult(Attempt(desktopShell, url)))
        {
            IsBackground = true,
            Name = "EnviousWispr-WebLink",
        };
        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(ApartmentState.STA);
        }

        thread.Start();
        try
        {
            if (await answer.Task.WaitAsync(answerLimit).ConfigureAwait(false))
            {
                return WebLinkResult.Opened;
            }
        }
        catch (TimeoutException)
        {
            return WebLinkResult.NoAnswer;
        }

        // No desktop shell, or it refused: the link still has to open.
        return Attempt(fromThisProcess, url) ? WebLinkResult.Opened : WebLinkResult.NotOpened;
    }

    private static bool Attempt(Func<string, bool> open, string url)
    {
        try
        {
            return open(url);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return false;
        }
    }

    private static bool OpenThroughDesktopShell(string url)
    {
        if (!OperatingSystem.IsWindows() ||
            Type.GetTypeFromCLSID(ShellWindowsClass) is not { } type ||
            Activator.CreateInstance(type) is not { } shellWindows)
        {
            return false;
        }

        // The desktop's own view (SWC_DESKTOP, with its dispatch object): what it starts is Explorer's child.
        object location = 0;
        object root = 0;
        var window = 0;
        dynamic windows = shellWindows;
        dynamic? desktop = windows.FindWindowSW(ref location, ref root, 8, ref window, 1);
        if (desktop is null)
        {
            return false;
        }

        // The person just clicked us, so the browser may come to the front.
        _ = AllowSetForegroundWindow(-1);
        desktop.Document.Application.ShellExecute(url);
        return true;
    }

    private static bool OpenFromThisProcess(string url)
    {
        using var started = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        return true;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}
