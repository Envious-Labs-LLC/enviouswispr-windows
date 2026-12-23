namespace EnviousWispr.App.Composition;

/// <summary>
/// A polish warm-up somebody has asked for: run at once when nothing is in the way, otherwise when
/// nothing is, and again if it was interrupted before it warmed anything.
/// </summary>
/// <remarks>
/// WHOEVER ASKS NEVER ASKS WHETHER THE APP IS BUSY. The code that rebuilds the polish engine holds the
/// session while it does so, and a warm-up that checked "is anything holding it?" from inside that hold
/// was refused by its own caller and never ran. A request is kept here until a warm-up has happened, so
/// there is no check for the caller to get wrong. Used from the UI thread only.
/// </remarks>
/// <param name="isBlocked">A take, a session hold, a meeting, or closing.</param>
/// <param name="run">One warm-up; false when it was interrupted or refused and warmed nothing.</param>
/// <param name="deferred">A request had to wait.</param>
public sealed class PolishWarmup(Func<bool> isBlocked, Func<Task<bool>> run, Action deferred)
{
    private int _request;
    private bool _running;
    private bool _idleWhileRunning;

    public bool IsPending { get; private set; }

    public void Request()
    {
        _request++;
        IsPending = true;
        _running = false;
        if (isBlocked())
        {
            deferred();
            return;
        }

        _ = RunAsync();
    }

    /// <summary>Whatever was in the way may have gone.</summary>
    public void OnIdle()
    {
        if (_running)
        {
            _idleWhileRunning = true;
        }
        else if (IsPending && !isBlocked())
        {
            _ = RunAsync();
        }
    }

    private async Task RunAsync()
    {
        var request = _request;
        IsPending = false;
        _running = true;
        _idleWhileRunning = false;
        bool warmed;
        try
        {
            warmed = await run().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // A warm-up that faulted is not retried: the take that needs the engine will say so.
            warmed = true;
        }

        // A newer request replaced this one, so what it did no longer matters.
        if (request != _request)
        {
            return;
        }

        _running = false;
        if (warmed)
        {
            return;
        }

        IsPending = true;

        // What interrupted it has already gone. Otherwise the next idle runs it, never this one again at once.
        if (_idleWhileRunning && !isBlocked())
        {
            await RunAsync().ConfigureAwait(true);
        }
    }
}
