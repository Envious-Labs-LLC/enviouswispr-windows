using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>
/// Which meetings are having a summary written, and what went wrong with each one's last try (#700).
/// </summary>
/// <remarks>
/// KEPT PER MEETING, NOT PER PAGE. The page shows one meeting at a time, so anything held on it was lost on
/// leaving: a failure said nothing, and one slow summary greyed the button on every other meeting. Used from
/// the window's thread only.
/// </remarks>
public sealed class MeetingSummaryActivity
{
    private readonly Dictionary<Guid, CancellationTokenSource> _writing = [];
    private readonly Dictionary<Guid, PolishProvider> _providers = [];
    private readonly Dictionary<Guid, string> _failures = [];
    private readonly HashSet<Guid> _waiting = [];

    public bool IsWriting(Guid meetingId) => _writing.ContainsKey(meetingId);

    /// <summary>Whether a summary of any meeting is unfinished, waiting ones included. It is lost when the app closes.</summary>
    public bool IsWritingAny => _writing.Count > 0;

    /// <summary>Being written, but behind another meeting's summary.</summary>
    public bool IsWaiting(Guid meetingId) => _waiting.Contains(meetingId);

    /// <summary>A write started or stopped waiting. False when nothing changed or that write is over.</summary>
    public bool SetWaiting(Guid meetingId, bool waiting, CancellationToken token) =>
        _writing.TryGetValue(meetingId, out var cancellation) && cancellation.Token == token &&
        (waiting ? _waiting.Add(meetingId) : _waiting.Remove(meetingId));

    public string? FailureFor(Guid meetingId) => _failures.GetValueOrDefault(meetingId);

    /// <summary>The token to write under, or null while this meeting's summary is already being written.</summary>
    public CancellationToken? Begin(Guid meetingId, PolishProvider? provider = null)
    {
        if (_writing.ContainsKey(meetingId))
        {
            return null;
        }

        var cancellation = new CancellationTokenSource();
        _writing[meetingId] = cancellation;
        if (provider is { } assigned)
        {
            _providers[meetingId] = assigned;
        }

        _failures.Remove(meetingId);
        return cancellation.Token;
    }

    /// <summary>Records how a try ended. False when it was forgotten meanwhile, so nothing is said about it.</summary>
    public bool Finish(Guid meetingId, string? failure, CancellationToken token)
    {
        if (!_writing.TryGetValue(meetingId, out var cancellation) || cancellation.Token != token)
        {
            return false;
        }

        _writing.Remove(meetingId);
        _providers.Remove(meetingId);
        _waiting.Remove(meetingId);
        cancellation.Dispose();
        if (failure is not null)
        {
            _failures[meetingId] = failure;
        }

        return true;
    }

    /// <summary>The meeting was deleted: stop writing about it and drop what was to be said.</summary>
    public void Forget(Guid meetingId)
    {
        _failures.Remove(meetingId);
        _waiting.Remove(meetingId);
        _providers.Remove(meetingId);
        if (_writing.Remove(meetingId, out var cancellation))
        {
            cancellation.Cancel();
            cancellation.Dispose();
        }
    }

    /// <summary>Cancels only active summary writes started under <paramref name="provider"/>.</summary>
    public void CancelProvider(PolishProvider provider)
    {
        foreach (var meetingId in _writing.Keys.ToArray())
        {
            if (_providers.TryGetValue(meetingId, out var assigned) && assigned == provider)
            {
                Forget(meetingId);
            }
        }
    }

    /// <summary>The app is closing.</summary>
    public void CancelAll()
    {
        foreach (var meetingId in _writing.Keys.ToArray())
        {
            Forget(meetingId);
        }
    }
}
