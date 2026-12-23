namespace EnviousWispr.App.Composition;

/// <summary>
/// A polish warm-up somebody has asked for: run at once when the app is idle, otherwise when it next is.
/// </summary>
/// <remarks>
/// WHOEVER ASKS NEVER ASKS WHETHER THE APP IS BUSY. The code that rebuilds the polish engine holds the
/// session while it does so, and a warm-up that checked "is anything holding it?" from inside that hold
/// was refused by its own caller and never ran. A request is kept here until it can run, so there is no
/// check for the caller to get wrong. Used from the UI thread only.
/// </remarks>
public sealed class PolishWarmup(Func<bool> isBusy, Action start, Action deferred)
{
    public bool IsPending { get; private set; }

    public void Request()
    {
        IsPending = true;
        if (!TryRun())
        {
            deferred();
        }
    }

    /// <summary>The app may have become idle.</summary>
    public void OnIdle() => TryRun();

    /// <summary>A warm-up that started found it could not run after all; it waits for the next idle.</summary>
    public void Requeue() => IsPending = true;

    private bool TryRun()
    {
        if (!IsPending || isBusy())
        {
            return false;
        }

        IsPending = false;
        start();
        return true;
    }
}
