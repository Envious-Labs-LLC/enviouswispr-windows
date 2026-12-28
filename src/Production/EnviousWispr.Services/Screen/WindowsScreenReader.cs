using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Screen;
using EnviousWispr.Services.Input;

namespace EnviousWispr.Services.Screen;

/// <summary>
/// Reads the window a dictation starts in, on a thread of its own. Port of the macOS <c>ScreenReader</c>.
/// </summary>
/// <remarks>
/// IT NEVER HOLDS UP A TAKE. <see cref="Begin"/> returns at once, <see cref="Ready"/> hands out what is there
/// without waiting, and a window that does not answer keeps its own thread: no new read starts while an
/// earlier one is still out there. What was read is dropped when the take ends, and none of it is logged.
/// </remarks>
public sealed class WindowsScreenReader : IScreenReader
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan FocusRetry = TimeSpan.FromMilliseconds(300);
    private const int FocusTries = 3;

    private readonly IAppLogger? _logger;
    private readonly Func<TargetWindowId, IScreenWindow> _open;
    private readonly Func<uint, bool?> _isElevated;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private Read? _current;
    private bool _isReading;

    public WindowsScreenReader(IAppLogger? logger = null)
        : this(logger, target => new UiaScreenWindow(target), WindowsWindowIdentity.TryIsHigherIntegrityProcess,
            TimeProvider.System)
    {
    }

    internal WindowsScreenReader(
        IAppLogger? logger,
        Func<TargetWindowId, IScreenWindow> open,
        Func<uint, bool?> isElevated,
        TimeProvider clock)
    {
        _logger = logger;
        _open = open;
        _isElevated = isElevated;
        _clock = clock;
    }

    /// <summary>For tests: the latest read, which completes when its thread ends.</summary>
    internal Task LastRead { get; private set; } = Task.CompletedTask;

    public void Begin(DictationSessionId session, TargetWindowId target, ScreenReadSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            if (_current?.Session == session)
            {
                return;
            }
        }

        Forget();
        if (!settings.Enabled || !target.IsValid)
        {
            return;
        }

        Read read;
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_isReading)
            {
                return;
            }

            _isReading = true;
            _current = read = new Read(session, target, [.. settings.SkippedApps]);
            LastRead = ended.Task;
        }

        var thread = new Thread(() => Run(read, ended)) { IsBackground = true, Name = "EnviousWispr screen reader" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    public ScreenTake? Ready(DictationSessionId session)
    {
        lock (_gate)
        {
            return _current is { BoxId: { } box } read && read.Session == session
                ? new ScreenTake(read.Target, box, read.IsMailBody, [.. read.Items])
                : null;
        }
    }

    public void Forget()
    {
        lock (_gate)
        {
            _current?.Drop();
            _current = null;
        }
    }

    private void Run(Read read, TaskCompletionSource ended)
    {
        var started = _clock.GetTimestamp();
        var reached = false;
        try
        {
            if (!read.IsDropped &&
                read.Target.ProcessId != (uint)Environment.ProcessId &&
                !ScreenRefusals.Refuses(read.Target.ProcessName, read.SkippedApps) &&
                _isElevated(read.Target.ProcessId) != true)
            {
                reached = true;
                ReadWindow(read, started);
            }
        }
#pragma warning disable CA1031 // A read is a limb: whatever a window does to it, the take goes on without it.
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
#pragma warning restore CA1031
        {
            _logger?.Write(new AppLogEntry(_clock.GetUtcNow(), AppEventCode.ScreenReadFailed));
        }
        finally
        {
            if (reached)
            {
                _logger?.Write(new AppLogEntry(
                    _clock.GetUtcNow(),
                    AppEventCode.ScreenReadFinished,
                    ElapsedMilliseconds: (long)_clock.GetElapsedTime(started).TotalMilliseconds));
            }

            lock (_gate)
            {
                _isReading = false;
            }

            ended.SetResult();
        }
    }

    private void ReadWindow(Read read, long started)
    {
        var window = _open(read.Target);
        IScreenElement? box = null;
        for (var attempt = 0; attempt < FocusTries; attempt++)
        {
            box = window.Focused();
            if (box?.TakesText() == true || read.IsDropped)
            {
                break;
            }

            // A web page can take a moment to say where the cursor is.
            if (attempt + 1 < FocusTries)
            {
                Thread.Sleep(FocusRetry);
            }
        }

        // ELIGIBILITY FIRST: nothing of a password box, or of a window with no text box, is read.
        if (read.IsDropped || box is null || box.IsPassword || !box.TakesText())
        {
            return;
        }

        if (window.Root() is not { } root || !ScreenWalk.IsInside(box, root))
        {
            return;
        }

        // The page's address is looked at here and dropped.
        var isMail = MailDestination.IsMailApp(read.Target.ProcessName) ||
            MailDestination.IsMailPage(ScreenWalk.PageAddress(box));
        var isMailBody = isMail && ScreenWalk.IsMessageBox(box, window.Scale);
        lock (_gate)
        {
            if (read.IsDropped)
            {
                return;
            }

            read.BoxId = box.RuntimeId;
            read.IsMailBody = isMailBody;
        }

        ScreenWalk.Read(
            box,
            root,
            isMail,
            item =>
            {
                lock (_gate)
                {
                    if (!read.IsDropped)
                    {
                        read.Items.Add(item);
                    }
                }
            },
            () => read.IsDropped || _clock.GetElapsedTime(started) > Limit);
    }

    private sealed class Read(DictationSessionId session, TargetWindowId target, string[] skippedApps)
    {
        private volatile bool _dropped;

        public DictationSessionId Session { get; } = session;

        public TargetWindowId Target { get; } = target;

        public string[] SkippedApps { get; } = skippedApps;

        public string? BoxId { get; set; }

        public bool IsMailBody { get; set; }

        public List<ScreenItem> Items { get; } = [];

        public bool IsDropped => _dropped;

        public void Drop()
        {
            _dropped = true;
            Items.Clear();
            BoxId = null;
        }
    }
}
