using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace EnviousWispr.Services.Meetings;

/// <summary>
/// Whether a browser window shows the button that leaves a Slack huddle. The page is searched on a thread of its
/// own, so a slow browser holds up no one, and an answer is asked again after a few seconds.
/// </summary>
internal sealed class SlackHuddlePage(Func<IntPtr, bool?> search, TimeProvider timeProvider)
{
    private static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(3);

    public static SlackHuddlePage Shared { get; } = new(Search, TimeProvider.System);

    private readonly Dictionary<IntPtr, (string Title, bool? Shown, DateTimeOffset At, Task Search)> _windows = [];

    /// <summary>The last answer for this window under this title, or null while there is none yet.</summary>
    public bool? Shows(IntPtr window, string title)
    {
        lock (_windows)
        {
            var known = _windows.TryGetValue(window, out var entry) && entry.Title == title;
            var now = timeProvider.GetUtcNow();
            if (!known || (entry.Search.IsCompleted && now - entry.At >= FreshFor))
            {
                var last = known ? entry.Shown : null;
                _windows[window] = (title, last, now, Task.Run(() => Answer(window, title)));
            }

            return _windows[window].Shown;
        }
    }

    /// <summary>Done when no search for this window is still running.</summary>
    internal Task Searching(IntPtr window)
    {
        lock (_windows)
        {
            return _windows.TryGetValue(window, out var entry) ? entry.Search : Task.CompletedTask;
        }
    }

    private void Answer(IntPtr window, string title)
    {
        var shown = search(window);
        lock (_windows)
        {
            if (_windows.TryGetValue(window, out var entry) && entry.Title == title)
            {
                _windows[window] = entry with { Shown = shown, At = timeProvider.GetUtcNow() };
            }
        }
    }

    private static bool? Search(IntPtr window)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            return AutomationElement.FromHandle(window).FindFirst(
                TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                    new PropertyCondition(
                        AutomationElement.NameProperty, "Leave Huddle", PropertyConditionFlags.IgnoreCase))) is not null;
        }
        catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException or COMException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
