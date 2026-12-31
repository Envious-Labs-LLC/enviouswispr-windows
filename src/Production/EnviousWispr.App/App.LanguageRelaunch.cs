using EnviousWispr.App.Localization;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Localization;
using EnviousWispr.Pipeline;

namespace EnviousWispr.App;

public partial class App
{
    private IDisposable? _relaunchHold;

    /// <summary>"Relaunch to apply": closes the app and opens it again, or says why it cannot (#834).</summary>
    /// <remarks>
    /// IDLE ONLY, AS AN UPDATE INSTALL IS: nothing the person started is cut off. The session is held from the
    /// question until the app has left, so no press can start a recording on the way out.
    /// </remarks>
    /// <returns>Null when the app is leaving; otherwise the sentence to show, with the app still running.</returns>
    private string? RelaunchForLanguage()
    {
        if (Leaving)
        {
            return null;
        }

        if (_modelDownload is not null || _onboardingDelivery is { IsCompleted: false })
        {
            return Loc.T("A model is downloading. Relaunch when it finishes.");
        }

        if (DirectInstallRunning)
        {
            return Loc.T("An update is being installed. Relaunch when it finishes.");
        }

        var attempt = _sessionCoordinator?.TryHold(SessionHolder.AppRelaunch) ?? new SessionHoldAttempt(NoScope.Instance);
        if (attempt.Hold is not { } hold)
        {
            return attempt switch
            {
                { Refusal: SessionHoldRefusal.Dictation } => Loc.T("A dictation is running. Relaunch when it finishes."),
                { HeldBy: SessionHolder.FileTranscription } => Loc.T("A file is being transcribed. Relaunch when it finishes."),
                { HeldBy: SessionHolder.UpdateApply } => Loc.T("An update is being installed. Relaunch when it finishes."),
                _ => Loc.T("EnviousWispr is busy. Try the relaunch again in a moment."),
            };
        }

        if (_meetingCoordinator?.HasPendingWork == true)
        {
            hold.Dispose();
            return Loc.T("A meeting is being recorded or written up. Relaunch when it finishes.");
        }

        // THE NEXT COPY FIRST. It waits for this one to end, and when Windows will not start it the app stays.
        if (!AppRelaunch.TryStartNextCopy())
        {
            hold.Dispose();
            return Loc.T("EnviousWispr could not relaunch. Close it and open it again.");
        }

        Volatile.Write(ref _relaunchHold, hold);
        _exitRequested = true;
        _ = LeaveForRelaunchAsync();
        return null;
    }

    private async Task LeaveForRelaunchAsync()
    {
        await PrepareForExitAsync().ConfigureAwait(true);
        Exit();
    }
}
