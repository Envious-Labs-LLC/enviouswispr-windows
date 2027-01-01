using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Speakers;

namespace EnviousWispr.Pipeline.Meetings;

/// <summary>What the speaker step made of one side's lines. <see cref="Turns"/> is null where nothing was labelled.</summary>
/// <param name="Problem">Why nothing was labelled, where that is worth saying.</param>
public sealed record MeetingSpeakerDivision(
    IReadOnlyList<MeetingTranscriptTurn>? Turns,
    MeetingSpeakerState? Problem);

/// <summary>
/// Telling the people of a meeting apart: which side is told apart, its lines divided between the voices heard, and
/// typed names carried to a new transcript. The voices and the word rules are #836's. Ref: #837.
/// </summary>
public static class MeetingSpeakers
{
    private const int SamplesPerMs = MeetingAudioFormat.SampleRate / 1000;

    /// <summary>
    /// The call side where it said anything: the microphone is then the user. Else the microphone, for a meeting in
    /// one room. Null where there are no words at all.
    /// </summary>
    public static MeetingTrackKind? SideToTellApart(IReadOnlyList<MeetingTranscriptTurn> turns)
    {
        ArgumentNullException.ThrowIfNull(turns);
        return HasWords(MeetingTrackKind.System) ? MeetingTrackKind.System
            : HasWords(MeetingTrackKind.Microphone) ? MeetingTrackKind.Microphone
            : null;

        bool HasWords(MeetingTrackKind side) =>
            turns.Any(turn => turn.Track == side && !string.IsNullOrWhiteSpace(turn.Text));
    }

    /// <summary>
    /// The voice numbers that can be given a name, the user's own side first: none for a meeting whose speakers
    /// were never told apart.
    /// </summary>
    public static IReadOnlyList<int> Nameable(MeetingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var voices = record.Turns.Where(turn => turn.Voice is > SpeakerTurn.Both)
            .Select(turn => turn.Voice!.Value).Distinct().Order().ToList();
        if (voices.Count > 0 &&
            record.Turns.Any(turn => turn is { Track: MeetingTrackKind.Microphone, Voice: null }))
        {
            voices.Insert(0, MeetingSpeakerLabel.You);
        }

        return voices;
    }

    /// <summary>
    /// Which dealing of voices to lines this is. A new transcript deals the numbers again, so a name typed for one
    /// voice must not land on whoever holds that number afterwards.
    /// </summary>
    public static Guid Assignment(MeetingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record.Turns.FirstOrDefault(turn => turn.Voice is > SpeakerTurn.Both)?.Id ?? Guid.Empty;
    }

    /// <summary>
    /// The meeting with a voice called what was typed, already cleaned; empty puts the number back. Null where the
    /// meeting has no such voice.
    /// </summary>
    public static MeetingRecord? WithName(MeetingRecord record, int voice, string name)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(name);
        if (!Nameable(record).Contains(voice))
        {
            return null;
        }

        var names = record.SpeakerNames is null ? [] : new Dictionary<int, string>(record.SpeakerNames);
        if (names.GetValueOrDefault(voice, string.Empty) == name)
        {
            return record;
        }

        if (name.Length == 0)
        {
            names.Remove(voice);
        }
        else
        {
            names[voice] = name;
        }

        var kept = names.Count == 0 ? null : names;
        // Emptied stays emptied, also after Transcribe again; typing the name again takes that back.
        var dismissed = (record.DismissedCallNames ?? [])
            .Where(one => !string.Equals(one, name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (name.Length == 0 && record.SpeakerNames?.GetValueOrDefault(voice) is { } emptied)
        {
            dismissed.Add(emptied);
        }

        return record with
        {
            DismissedCallNames = dismissed.Count == 0 ? null : dismissed,
            SpeakerNames = kept,
            SpeakerRevision = record.SpeakerRevision + 1,
            TranscriptText = MeetingTextUtilities.ComposePlainTranscript(record.Turns, kept),
            RawTranscriptText = MeetingTextUtilities.ComposePlainTranscript(MeetingTextUtilities.AsHeard(record.Turns), kept),
        };
    }

    /// <summary>
    /// The names read from a meeting's call to pick from for one voice: each once, without those another voice already
    /// has. The person still types anything they like.
    /// </summary>
    public static IReadOnlyList<string> Offered(
        IReadOnlyList<string>? callNames,
        IReadOnlyDictionary<int, string>? names,
        int voice)
    {
        var elsewhere = (names ?? new Dictionary<int, string>())
            .Where(name => name.Key != voice)
            .Select(name => name.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return
        [
            .. (callNames ?? [])
                .Select(SpeakerLabels.CleanName)
                .Where(name => name.Length > 0 && !elsewhere.Contains(name))
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];
    }

    /// <summary>
    /// The names a meeting has, with those read from its call page added to the voices that have none. A name a
    /// person typed stays, a name already on a voice is not given to a second one, and a name a person emptied is
    /// not put back.
    /// </summary>
    public static IReadOnlyDictionary<int, string>? WithCallNames(
        IReadOnlyDictionary<int, string>? names,
        IReadOnlyList<string>? dismissed,
        IReadOnlyDictionary<int, string> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var result = names is null ? [] : new Dictionary<int, string>(names);
        foreach (var (voice, found) in read.OrderBy(pair => pair.Key))
        {
            var name = SpeakerLabels.CleanName(found);
            if (name.Length == 0 || result.ContainsKey(voice) ||
                result.Values.Contains(name, StringComparer.OrdinalIgnoreCase) ||
                (dismissed?.Contains(name, StringComparer.OrdinalIgnoreCase) ?? false))
            {
                continue;
            }

            result[voice] = name;
        }

        return result.Count == 0 ? null : result;
    }

    /// <summary>One side's sound as one recording in meeting time, so a voice's times are the meeting's.</summary>
    /// <param name="waitForTurn">Held here while something else matters more, such as a dictation.</param>
    public static IAudioSampleSource SideAudio(
        string meetingDirectory,
        IReadOnlyList<MeetingSegmentInfo> segments,
        Func<string, float[]?> read,
        Action waitForTurn) =>
        new SideAudioSource(meetingDirectory, [.. segments.OrderBy(segment => segment.StartMs)], read, waitForTurn);

    /// <summary>
    /// One side's lines given to the voices heard on it. A line two voices share is cut where the voice changes, so
    /// the other side's reply can stand between them. One voice on the call side needs no word times; one voice at
    /// the microphone is the user, and stays as it was.
    /// </summary>
    /// <param name="correct">What a cut line's words go through again, such as the user's custom words.</param>
    public static MeetingSpeakerDivision Divide(
        IReadOnlyList<MeetingTranscriptTurn> turns,
        MeetingTrackKind side,
        IReadOnlyList<SpeakerSegment> heard,
        Func<string, string> correct)
    {
        ArgumentNullException.ThrowIfNull(turns);
        ArgumentNullException.ThrowIfNull(heard);
        ArgumentNullException.ThrowIfNull(correct);
        var voices = SpeakerTurnAssembler.WithoutShortVoices(heard).Select(segment => segment.Voice).Distinct().Count();
        if (voices == 0)
        {
            return new(null, MeetingSpeakerState.Failed);
        }

        if (voices == 1)
        {
            return side == MeetingTrackKind.System
                ? new([.. turns.Select(turn => turn.Track == side ? turn with { Voice = 1 } : turn)], null)
                : new(null, null);
        }

        // The side's words as one text, with where each line and each word of it starts.
        var text = new System.Text.StringBuilder();
        var spans = new List<TranscriptTimingSpan>();
        var starts = new Dictionary<Guid, int>();
        foreach (var turn in turns.Where(turn => turn.Track == side && HasTimes(turn)))
        {
            if (text.Length > 0)
            {
                text.Append(' ');
            }

            var raw = turn.RawText ?? turn.Text;
            var start = text.Length;
            starts[turn.Id] = start;
            text.Append(raw);
            var timings = turn.TextTimings!;
            for (var i = 0; i < timings.Count; i += 3)
            {
                var from = (int)timings[i];
                var to = i + 3 < timings.Count ? (int)timings[i + 3] : raw.Length;
                while (to > from && char.IsWhiteSpace(raw[to - 1]))
                {
                    to--;
                }

                if (to <= from)
                {
                    continue;
                }

                var several = raw.AsSpan(from, to - from).Contains(' ');
                spans.Add(new TranscriptTimingSpan(
                    start + from,
                    start + to,
                    (int)Math.Clamp(timings[i + 1], 0, int.MaxValue),
                    (int)Math.Clamp(timings[i + 2], 0, int.MaxValue),
                    several ? TranscriptTimingProvenance.Segment : TranscriptTimingProvenance.Word));
            }
        }

        var sideText = text.ToString();
        var assembly = SpeakerTurnAssembler.Assemble(
            sideText,
            spans.Count == 0
                ? null
                : new TranscriptTimingSidecar(TranscriptTimingSidecar.CurrentVersion, string.Empty, null, spans),
            heard);
        return assembly.Outcome switch
        {
            SpeakerAssemblyOutcome.Labelled => new(Cut(turns, side, starts, assembly.Turns, correct), null),
            SpeakerAssemblyOutcome.NoWordTimes => new(null, MeetingSpeakerState.NoWordTimes),
            SpeakerAssemblyOutcome.NoVoices => new(null, MeetingSpeakerState.Failed),
            // Several voices, but the words could be given to one only: no label rather than a guess.
            _ => new(null, null),
        };
    }

    /// <summary>A transcript's voiced lines as the stretches they were heard in, for when a new pass cannot listen.</summary>
    public static IReadOnlyList<SpeakerSegment> Stretches(
        IReadOnlyList<MeetingTranscriptTurn> turns,
        MeetingTrackKind side) =>
        [.. turns
            .Where(turn => turn.Track == side && turn.Voice is > SpeakerTurn.Both)
            .Select(turn => new SpeakerSegment(turn.Voice!.Value, turn.StartMs, turn.EndMs))];

    /// <summary>
    /// The typed names after a new transcript. A voice's number says nothing about who it is, so a name moves to the
    /// new voice that shares most of its time, and only where the two clearly are each other's. The user's own name
    /// stays. A name that fits no voice is kept aside.
    /// </summary>
    public static (IReadOnlyDictionary<int, string>? Names, IReadOnlyList<string>? Unplaced) CarryNames(
        IReadOnlyList<MeetingTranscriptTurn> oldTurns,
        IReadOnlyDictionary<int, string>? names,
        IReadOnlyList<string>? unplaced,
        IReadOnlyList<MeetingTranscriptTurn> newTurns)
    {
        ArgumentNullException.ThrowIfNull(oldTurns);
        ArgumentNullException.ThrowIfNull(newTurns);
        if (names is null || names.Count == 0)
        {
            return (null, unplaced);
        }

        var carried = new Dictionary<int, string>();
        var kept = new List<string>(unplaced ?? []);
        if (names.TryGetValue(MeetingSpeakerLabel.You, out var you))
        {
            carried[MeetingSpeakerLabel.You] = you;
        }

        var before = Voiced(oldTurns);
        var after = Voiced(newTurns);
        var shared = new Dictionary<(int Old, int New), long>();
        foreach (var old in before)
        {
            foreach (var now in after.Where(now => now.Side == old.Side))
            {
                var overlap = Math.Min(old.EndMs, now.EndMs) - Math.Max(old.StartMs, now.StartMs);
                if (overlap > 0)
                {
                    shared[(old.Voice, now.Voice)] = shared.GetValueOrDefault((old.Voice, now.Voice)) + overlap;
                }
            }
        }

        foreach (var (voice, name) in names.Where(pair => pair.Key != MeetingSpeakerLabel.You).OrderBy(pair => pair.Key))
        {
            var best = shared.Where(pair => pair.Key.Old == voice).OrderByDescending(pair => pair.Value).FirstOrDefault();
            var spoke = before.Where(turn => turn.Voice == voice).Sum(turn => turn.EndMs - turn.StartMs);
            // Each must be the other's only best: a tie on either side names nobody.
            var clear = best.Value * 2 > spoke &&
                shared.Count(pair => pair.Key.New == best.Key.New && pair.Value >= best.Value) == 1 &&
                shared.Count(pair => pair.Key.Old == voice && pair.Value >= best.Value) == 1;
            if (clear)
            {
                carried[best.Key.New] = name;
            }
            else
            {
                kept.Add(name);
            }
        }

        return (carried.Count == 0 ? null : carried, kept.Count == 0 ? null : kept);

        static (MeetingTrackKind Side, int Voice, long StartMs, long EndMs)[] Voiced(IReadOnlyList<MeetingTranscriptTurn> turns) =>
            [.. turns
                .Where(turn => turn.Voice is > SpeakerTurn.Both)
                .Select(turn => (turn.Track, turn.Voice!.Value, turn.StartMs, turn.EndMs))];
    }

    private static bool HasTimes(MeetingTranscriptTurn turn)
    {
        var length = (turn.RawText ?? turn.Text).Length;
        if (turn.TextTimings is not { Count: > 0 } timings || timings.Count % 3 != 0)
        {
            return false;
        }

        for (var i = 0; i < timings.Count; i += 3)
        {
            if (timings[i] < (i == 0 ? 0 : timings[i - 3]) || timings[i] >= length)
            {
                return false;
            }
        }

        return true;
    }

    private static List<MeetingTranscriptTurn> Cut(
        IReadOnlyList<MeetingTranscriptTurn> turns,
        MeetingTrackKind side,
        Dictionary<Guid, int> starts,
        IReadOnlyList<SpeakerTurn> voices,
        Func<string, string> correct)
    {
        var cut = new List<MeetingTranscriptTurn>(turns.Count);
        foreach (var turn in turns)
        {
            if (!starts.TryGetValue(turn.Id, out var start))
            {
                // In a room, a line with no word times is nobody's in particular; unmarked it would read as the user's.
                cut.Add(side == MeetingTrackKind.Microphone && turn.Track == side
                    ? turn with { Voice = SpeakerTurn.Both }
                    : turn);
                continue;
            }

            var raw = turn.RawText ?? turn.Text;
            var breaks = voices
                .Where(voice => voice.Start > start && voice.Start < start + raw.Length)
                .Select(voice => voice.Start - start)
                .Prepend(0)
                .Append(raw.Length)
                .ToArray();
            if (breaks.Length == 2)
            {
                cut.Add(turn with { Voice = VoiceAt(start) });
                continue;
            }

            var timings = turn.TextTimings!;
            for (var part = 0; part + 1 < breaks.Length; part++)
            {
                var (from, to) = (breaks[part], breaks[part + 1]);
                var said = raw[from..to].TrimEnd();
                var own = new List<long>();
                var startMs = long.MaxValue;
                var endMs = 0L;
                for (var i = 0; i < timings.Count; i += 3)
                {
                    if (timings[i] < from || timings[i] >= to)
                    {
                        continue;
                    }

                    own.AddRange([timings[i] - from, timings[i + 1], timings[i + 2]]);
                    startMs = Math.Min(startMs, timings[i + 1]);
                    endMs = Math.Max(endMs, timings[i + 2]);
                }

                cut.Add(turn with
                {
                    Id = part == 0 ? turn.Id : Guid.NewGuid(),
                    StartMs = own.Count > 0 ? startMs : turn.StartMs,
                    EndMs = own.Count > 0 ? endMs : turn.EndMs,
                    Text = correct(said),
                    RawText = said,
                    TextTimings = own.Count > 0 ? own : null,
                    Voice = VoiceAt(start + from),
                });
            }
        }

        cut.Sort(static (a, b) =>
        {
            var order = a.StartMs.CompareTo(b.StartMs);
            return order != 0 ? order : a.Track.CompareTo(b.Track);
        });
        return cut;

        int VoiceAt(int offset) => voices.Last(voice => voice.Start <= offset).Voice;
    }

    private sealed class SideAudioSource(
        string directory,
        MeetingSegmentInfo[] segments,
        Func<string, float[]?> read,
        Action waitForTurn) : IAudioSampleSource
    {
        private float[]? _current;
        private int _offset;
        private int _next;
        private long _position;

        public TimeSpan? Duration =>
            TimeSpan.FromMilliseconds(segments.Length == 0 ? 0 : segments.Max(segment => segment.EndMs));

        public int Read(Span<float> buffer)
        {
            waitForTurn();
            var written = 0;
            while (written < buffer.Length)
            {
                if (_current is null)
                {
                    if (_next >= segments.Length)
                    {
                        break;
                    }

                    // Silence where this side has no saved sound, so what comes after keeps its place in time.
                    var segment = segments[_next];
                    var start = segment.StartMs * SamplesPerMs;
                    if (_position < start)
                    {
                        var quiet = (int)Math.Min(start - _position, buffer.Length - written);
                        buffer.Slice(written, quiet).Clear();
                        written += quiet;
                        _position += quiet;
                        continue;
                    }

                    // A piece that cannot be read is silence of its own length.
                    _current = read(Path.Combine(directory, segment.FileName)) ?? new float[Math.Max(0, segment.FrameCount)];
                    _offset = (int)Math.Min(_position - start, _current.Length);
                    _next++;
                }

                var count = Math.Min(_current.Length - _offset, buffer.Length - written);
                _current.AsSpan(_offset, count).CopyTo(buffer[written..]);
                _offset += count;
                _position += count;
                written += count;
                if (_offset >= _current.Length)
                {
                    _current = null;
                }
            }

            return written;
        }
    }
}
