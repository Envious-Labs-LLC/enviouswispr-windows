using EnviousWispr.Core.Speakers;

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

    public int LagMs { get; init; } = (int)CallPageRule.TalkingLag.TotalMilliseconds;
}

/// <summary>
/// Which voice of a meeting's call side each name on its call page belongs to. The Mac app's rule: every moment
/// the page showed exactly one person talking is one vote for that name, for whichever voice was speaking then; a
/// voice takes a name with three votes or more that are at least seven in ten of its votes, and a name goes to one
/// voice only. Anything less names nobody.
/// </summary>
public static class CallSpeakerNamer
{
    public const int MinimumVotes = 3;
    public const double MinimumShare = 0.7;

    /// <summary>Voice number to the name it is given; the voices it says nothing about are left out.</summary>
    public static IReadOnlyDictionary<int, string> Propose(CallSpeakerLog? log, IReadOnlyList<MeetingTranscriptTurn> turns)
    {
        ArgumentNullException.ThrowIfNull(turns);
        var proposals = new Dictionary<int, string>();
        // A file of a newer form, or a delay no page takes, is not guessed at.
        if (log is not { FormatVersion: 1, LagMs: >= 0 and <= 10_000, Sightings: not null })
        {
            return proposals;
        }

        var speech = turns
            .Where(turn => turn is { Track: MeetingTrackKind.System, Voice: > SpeakerTurn.Both })
            .ToLookup(turn => turn.Voice!.Value);
        var votes = new Dictionary<int, Dictionary<string, int>>();
        foreach (var sighting in log.Sightings)
        {
            if (sighting.Talking is not [var name] || string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            // The page shows a talker a moment after the voice is heard.
            var heard = sighting.AtMs - log.LagMs;
            foreach (var voice in speech.Where(voice => voice.Any(turn => turn.StartMs <= heard && heard < turn.EndMs)))
            {
                var tally = votes.TryGetValue(voice.Key, out var known) ? known : votes[voice.Key] = new(StringComparer.Ordinal);
                tally[name] = tally.GetValueOrDefault(name) + 1;
            }
        }

        var claims = new Dictionary<string, List<(int Voice, int Votes)>>(StringComparer.Ordinal);
        foreach (var (voice, tally) in votes)
        {
            var top = tally.Values.Max();
            if (top < MinimumVotes || top < MinimumShare * tally.Values.Sum() || tally.Values.Count(count => count == top) > 1)
            {
                continue;
            }

            var winner = tally.First(pair => pair.Value == top).Key;
            (claims.TryGetValue(winner, out var claimed) ? claimed : claims[winner] = []).Add((voice, top));
        }

        foreach (var (name, claimants) in claims)
        {
            var strongest = claimants.Max(claim => claim.Votes);
            if (claimants.Where(claim => claim.Votes == strongest).ToList() is [var only])
            {
                proposals[only.Voice] = name;
            }
        }

        return proposals;
    }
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

/// <summary>
/// One look at the call page. <see cref="Step"/> names where a failure happened, with nothing of the page.
/// <see cref="Clocks"/> is what the page's clocks said, in seconds, for a call app whose page is checked by its call
/// clock (none found is an empty list); null for one that is not.
/// </summary>
public sealed record CallPageRead(
    CallPageStatus Status, IReadOnlyList<CallTile> Tiles, string? Step = null, IReadOnlyList<int>? Clocks = null)
{
    public static CallPageRead Without(CallPageStatus status, string? step = null) => new(status, [], step);
}

public interface ICallPageReader
{
    Task<CallPageRead> ReadAsync(CancellationToken cancellationToken = default);

    /// <summary>Forgets what was found, at the start of a recording.</summary>
    void Reset();
}
