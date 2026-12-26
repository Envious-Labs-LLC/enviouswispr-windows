namespace EnviousWispr.ModelDelivery;

/// <summary>How long one run keeps asking over a connection that was working and stopped.</summary>
/// <remarks>
/// ONE FOR A WHOLE INSTALL, not one a file: a line that drops between two files is the same dropped line. It
/// only starts once bytes have arrived in this run, so a run with no line from the start ends after its
/// ordinary tries.
///
/// TIME SPENT TRYING, NOT THE TIME OF DAY. Each stretch of asking or waiting is added as it ends, and none of
/// them can honestly last longer than its own time limit. One that did was a computer that slept, and the
/// count starts again from there: whoever opens the lid gets the whole of it back. Ref: #36.
/// </remarks>
internal sealed class DownloadPatience(TimeProvider clock, TimeSpan limit, IModelDeliveryObserver observer)
{
    private bool _bytesSeen;
    private bool _waiting;
    private TimeSpan _spent;
    private long _since = clock.GetTimestamp();

    public TimeProvider Clock => clock;

    /// <summary>Whether a try that lost the line is still worth another.</summary>
    public bool StillTrying => _bytesSeen && _spent < limit;

    /// <summary>A try begins: what passed before it is not time spent asking.</summary>
    public void Begin() => _since = clock.GetTimestamp();

    /// <summary>Bytes that were not on disk before: the line works, and the count starts from them.</summary>
    public void NewBytes()
    {
        _bytesSeen = true;
        _spent = TimeSpan.Zero;
        _since = clock.GetTimestamp();
    }

    /// <summary>Adds the stretch that just ended, or starts again when it was longer than it could be.</summary>
    public void Spend(TimeSpan longestItCanBe)
    {
        var now = clock.GetTimestamp();
        var stretch = clock.GetElapsedTime(_since, now);
        _spent = stretch > longestItCanBe ? TimeSpan.Zero : _spent + stretch;
        _since = now;
    }

    /// <summary>The line is lost and will be asked for again. Said once, until bytes arrive.</summary>
    public void Lost()
    {
        if (!_bytesSeen || _waiting)
        {
            return;
        }

        _waiting = true;
        observer.Observe(new(DateTimeOffset.UtcNow, ModelDeliveryEventCode.ConnectionLost));
    }

    /// <summary>Bytes arrive again.</summary>
    public void Restored()
    {
        if (!_waiting)
        {
            return;
        }

        _waiting = false;
        observer.Observe(new(DateTimeOffset.UtcNow, ModelDeliveryEventCode.ConnectionRestored));
    }
}
