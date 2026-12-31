namespace EnviousWispr.Core.Meetings;

/// <summary>A moment at which the call page showed somebody talking, counted from the start of the meeting.</summary>
public sealed record CallSighting(long AtMs, IReadOnlyList<string> Talking);

/// <summary>
/// Who a meeting's call page showed, kept in the meeting's own folder. Names and times only: nothing else of the
/// page, and no address.
/// </summary>
public sealed record CallSpeakerLog(IReadOnlyList<string> Names, IReadOnlyList<CallSighting> Sightings)
{
    public int FormatVersion { get; init; } = 1;

    public int LagMs { get; init; } = (int)MeetCallPage.TalkingLag.TotalMilliseconds;
}

public enum CallPageStatus
{
    /// <summary>The tiles were read.</summary>
    Read,

    /// <summary>No browser window is showing a call.</summary>
    NoCallPage,

    /// <summary>More than one is, and none is chosen.</summary>
    SeveralCallPages,

    /// <summary>A call page is open and shows no tile the rule knows.</summary>
    NoTiles,

    /// <summary>The page could not be read in time, or reading it threw.</summary>
    Failed,

    /// <summary>The read before this one has not come back.</summary>
    Busy,
}

/// <summary>One look at the call page. <see cref="Step"/> names where a failure happened, with nothing of the page.</summary>
public sealed record CallPageRead(CallPageStatus Status, IReadOnlyList<CallTile> Tiles, string? Step = null)
{
    public static CallPageRead Without(CallPageStatus status, string? step = null) => new(status, [], step);
}

public interface ICallPageReader
{
    Task<CallPageRead> ReadAsync(CancellationToken cancellationToken = default);

    /// <summary>Forgets what was found, at the start of a recording.</summary>
    void Reset();
}
