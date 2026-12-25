namespace EnviousWispr.Core.Dictation;

/// <summary>
/// The one place a paste that is waiting for held keys can be stopped from. Ref: #499.
/// </summary>
/// <remarks>
/// ONE TAKE AT A TIME: the session opens it when its take enters delivery and closes it when the take ends, so a
/// paste of saved words (tray, History) finds nothing open and never waits. A STOP STICKS for that take, and
/// writing and stopping exclude each other: whichever claims first wins, so a stopped take writes nothing.
/// </remarks>
public sealed class PasteKeyGate
{
    private readonly Lock _sync = new();
    private Take? _take;
    private bool _closedForGood;

    /// <summary>True while a paste is waiting for keys: Escape is armed for it and a stop ends it.</summary>
    public event Action<bool>? WaitingChanged;

    public void Open(DictationSessionId session)
    {
        lock (_sync)
        {
            _take = new Take(session) { Stopped = _closedForGood };
        }
    }

    public void Close(DictationSessionId session)
    {
        lock (_sync)
        {
            if (_take?.Session != session)
            {
                return;
            }

            _take.Stopped = true;
            _take = null;
        }
    }

    /// <summary>Ends the take's wait, or its coming wait. True only when a wait was running.</summary>
    public bool Stop()
    {
        lock (_sync)
        {
            if (_take is not { Writing: false } take)
            {
                return false;
            }

            take.Stopped = true;
            return take.Waiting;
        }
    }

    /// <summary>The app is leaving: every wait from now on starts stopped.</summary>
    public void StopForGood()
    {
        lock (_sync)
        {
            _closedForGood = true;
        }

        Stop();
    }

    /// <summary>Starts the wait for this take's paste; null when this delivery is not the session's live take.</summary>
    public PasteKeyWait? BeginWait(DictationSessionId session)
    {
        Take take;
        lock (_sync)
        {
            if (_take is not { } open || open.Session != session)
            {
                return null;
            }

            take = open;
            take.Waiting = true;
        }

        WaitingChanged?.Invoke(true);
        return new PasteKeyWait(this, take);
    }

    private void End(Take take)
    {
        lock (_sync)
        {
            take.Waiting = false;
        }

        WaitingChanged?.Invoke(false);
    }

    private bool TryClaimWrite(Take take)
    {
        lock (_sync)
        {
            if (take.Stopped)
            {
                return false;
            }

            take.Writing = true;
            return true;
        }
    }

    private bool IsStopped(Take take)
    {
        lock (_sync)
        {
            return take.Stopped;
        }
    }

    internal sealed class Take(DictationSessionId session)
    {
        public DictationSessionId Session { get; } = session;

        public bool Stopped { get; set; }

        public bool Waiting { get; set; }

        public bool Writing { get; set; }
    }

    /// <summary>One paste's wait. Disposing it ends the wait, written or not.</summary>
    public sealed class PasteKeyWait : IDisposable
    {
        private readonly PasteKeyGate _gate;
        private readonly Take _take;

        internal PasteKeyWait(PasteKeyGate gate, Take take)
        {
            _gate = gate;
            _take = take;
        }

        public bool IsStopped => _gate.IsStopped(_take);

        /// <summary>Asked immediately before anything is put on the clipboard: false means a stop got there first.</summary>
        public bool TryClaimWrite() => _gate.TryClaimWrite(_take);

        public void Dispose() => _gate.End(_take);
    }
}
