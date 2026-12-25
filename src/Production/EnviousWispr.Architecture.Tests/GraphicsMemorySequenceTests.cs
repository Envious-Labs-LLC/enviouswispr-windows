using System.Globalization;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The card policy walked through orders of events the app can produce, sampled with a fixed seed, with
/// the rules checked after every step (#549). The walk drives it the way the app does: a reading, then
/// the take, then the check that waited for room.
/// </summary>
public sealed class GraphicsMemorySequenceTests
{
    private const long MiB = 1024 * 1024;
    private const string Model = "model";
    private const int SequencesPerStart = 2000;
    private static readonly TimeSpan Clip = TimeSpan.FromSeconds(6);

    private enum Start
    {
        Checked,
        Unchecked,
        RuledOut,
    }

    private enum Step
    {
        Reading,
        FastTake,
        SlowTake,
        Failure,
        Unreadable,
    }

    [Fact]
    public void NoOrderOfEventsSaysTheWrongThingOrStaysOffACardThatHasRoom()
    {
        var random = new Random(549);
        var reached = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var cardGiB in new[] { 2, 3, 4, 6, 8, 12 })
        foreach (var engine in new[] { FinalAsrEngine.CohereLarge, FinalAsrEngine.CohereSmall, FinalAsrEngine.Whisper })
        foreach (var cleanup in new[] { null, "eg-1-mini", "eg-1" })
        foreach (var start in Enum.GetValues<Start>())
        {
            var polish = cleanup is null ? 0 : GraphicsMemoryNeeds.Polish(cleanup);
            var load = GraphicsMemoryNeeds.SpeechOnceLoaded(engine, WhisperModelPack.Quantized)!.Value + polish;
            var most = GraphicsMemoryNeeds.Speech(engine, WhisperModelPack.Quantized)!.Value + polish;
            for (var sequence = 0; sequence < SequencesPerStart; sequence++)
            {
                var world = new World(cardGiB, load, most, start, random, reached);
                var steps = 5 + random.Next(2);
                for (var step = 0; step < steps; step++)
                {
                    if (world.Next() is { } broken)
                    {
                        Assert.Fail($"{cardGiB} GB, {engine}, cleanup {cleanup ?? "none"}, {start}: {broken}\n{world.Trail}");
                    }
                }
            }
        }

        // A walk that never gets somewhere proves nothing about it.
        foreach (var place in new[]
        {
            "moved by slow takes", "moved while grown", "moved by a failure", "ruled out by a failure",
            "back with room", "back because the others left", "stayed after slow with nothing else",
            "check waited for room", "said close games", "said too little memory", "unread while grown",
        })
        {
            Assert.True(reached.GetValueOrDefault(place) > 0, $"never reached: {place}");
        }
    }

    private sealed class World
    {
        private static readonly int[] OtherProgramsMiB = [300, 900, 1500, 3500, int.MaxValue];
        private readonly long _total;
        private readonly long _load;
        private readonly long _most;
        private readonly Random _random;
        private readonly Dictionary<string, int> _reached;
        private readonly Deterministic.ManualClock _clock = new();
        private readonly GraphicsMemoryPolicy _policy;
        private readonly List<string> _trail = [];
        private bool _unchecked;
        private bool _ruledOut;
        private long _others;

        // The last reading that told the policy anything, and what a move was made beside.
        private GraphicsMemoryReading? _told;
        private bool _movedBesideOthers;
        private bool _movedGrown;

        public World(int cardGiB, long load, long most, Start start, Random random, Dictionary<string, int> reached)
        {
            (_total, _load, _most, _random, _reached) = (cardGiB * 1024 * MiB, load, most, random, reached);
            _policy = new GraphicsMemoryPolicy(_clock);
            _policy.Follow(Model);
            _unchecked = start == Start.Unchecked;
            _ruledOut = start == Start.RuledOut;
            _others = PickOthers();
        }

        public string Trail => string.Join("\n", _trail);

        private bool OnCard => !_unchecked && !_ruledOut && !_policy.CheckWaitsForRoom &&
            _policy.Placement != GraphicsMemoryPlacement.Processor;

        private string? Sentence => EnginePolishPresentation.GraphicsMemoryNotice(
            _policy.Shown, "M", _policy.CardTooSmall);

        public string? Next()
        {
            _clock.Advance(GraphicsMemoryPolicy.ReturnCheckInterval);

            // A game stays open for a while more often than it comes and goes between two dictations.
            if (_random.Next(2) == 0)
            {
                _others = PickOthers();
            }

            var step = (Step)_random.Next(5);
            var wasOnCard = OnCard;
            var before = _policy.Placement;
            var sentenceBefore = Sentence;
            var toldBefore = _told;
            var reading = Read(wasOnCard);
            string? broken = null;

            if (_unchecked && !_ruledOut)
            {
                Check(reading);
            }
            else if (step == Step.Failure && wasOnCard)
            {
                Fail(reading);
            }
            else if (step == Step.Unreadable)
            {
                broken = Tell(null, take: null);
                reading = null;
            }
            else
            {
                var take = wasOnCard && step is Step.FastTake or Step.SlowTake ? step : (Step?)null;
                broken = Tell(reading, take);
            }

            _trail.Add(
                string.Create(
                    CultureInfo.InvariantCulture, $"{step}: others {_others / MiB}, in PC {reading?.SpeechInPcMemoryBytes / MiB}") +
                $" -> {_policy.Placement}, shown {_policy.Shown}, too small {_policy.CardTooSmall}," +
                $" waits {_policy.CheckWaitsForRoom}, ruled out {_ruledOut}");
            return broken ?? BrokenRule(step, wasOnCard, before, sentenceBefore, toldBefore, reading);
        }

        private long PickOthers()
        {
            var picked = OtherProgramsMiB[_random.Next(OtherProgramsMiB.Length)];
            return Math.Min(picked == int.MaxValue ? _total : picked * MiB, _total - (100 * MiB));
        }

        // Only a speech process on the card can have spilled; the figure can always go unread.
        private GraphicsMemoryReading Read(bool onCard)
        {
            long? inPcMemory = _random.Next(onCard ? 5 : 3) switch
            {
                0 => null,
                1 or 2 => 20 * MiB,
                _ => 1000 * MiB,
            };
            return new GraphicsMemoryReading(_total, _others, 0, onCard ? inPcMemory : inPcMemory is null ? null : 0);
        }

        private static GraphicsMemoryFit Fit(GraphicsMemoryReading reading, long need) => GraphicsMemoryNeeds.Fit(reading, need);

        private void Count(string place) => _reached[place] = _reached.GetValueOrDefault(place) + 1;

        // The first check of the card: it waits with no room, and otherwise either passes or loses.
        private void Check(GraphicsMemoryReading reading)
        {
            if (Fit(reading, _load) == GraphicsMemoryFit.DoesNotFit)
            {
                _policy.WaitForRoom(Model);
                _told = reading;
                Count("check waited for room");
                return;
            }

            _policy.RoomFound();
            var passes = _random.Next(3) > 0;
            _unchecked = false;
            _ruledOut = !passes;
            Tell(Read(onCard: false), take: null);
        }

        private void Fail(GraphicsMemoryReading reading)
        {
            if (Fit(reading, _load) != GraphicsMemoryFit.DoesNotFit)
            {
                _ruledOut = true;
                Count("ruled out by a failure");
                Tell(Read(onCard: false), take: null);
                return;
            }

            _policy.CardFailed(Model);
            (_told, _movedBesideOthers, _movedGrown) = (reading, true, false);
            Count("moved by a failure");
        }

        // What the app does with a reading, in its order. Rules a to c are about the way back.
        private string? Tell(GraphicsMemoryReading? reading, Step? take)
        {
            var wasProcessor = _policy.Placement == GraphicsMemoryPlacement.Processor;
            _policy.Reading(Model, reading, _load, _ruledOut, _most);
            if (reading is not null)
            {
                _told = reading;
            }

            if (reading is not null && wasProcessor)
            {
                var back = _policy.Placement != GraphicsMemoryPlacement.Processor;
                var room = Fit(reading, _movedGrown ? _most : _load) == GraphicsMemoryFit.Fits;
                var othersLeft = _movedBesideOthers &&
                    reading.OtherProgramsBytes <= GraphicsMemoryNeeds.DesktopAllowanceBytes;
                if (room && !back)
                {
                    return "a: on the processor although it has room and the return check is due";
                }

                if (othersLeft && !back)
                {
                    return "b: moved beside other programs, they are gone, and it stays on the processor";
                }

                if (back && !room && !othersLeft)
                {
                    return "c: back on the card with no room and nothing gone";
                }

                if (back)
                {
                    Count(room ? "back with room" : "back because the others left");
                }
                else if (!_movedBesideOthers)
                {
                    Count("stayed after slow with nothing else");
                }
            }

            if (take is not null)
            {
                var before = _policy.Placement;
                _policy.CardTake(
                    Model,
                    TimeSpan.FromSeconds(take == Step.SlowTake ? 9 : 0.5),
                    Clip,
                    TimeSpan.FromSeconds(1),
                    Clip);
                if (before != GraphicsMemoryPlacement.Processor &&
                    _policy.Placement == GraphicsMemoryPlacement.Processor)
                {
                    _movedBesideOthers = _told!.OtherProgramsBytes > GraphicsMemoryNeeds.DesktopAllowanceBytes;
                    _movedGrown = Fit(_told, _load) == GraphicsMemoryFit.Fits;
                    Count(_movedGrown ? "moved while grown" : "moved by slow takes");
                }
            }

            if (_policy.CheckWaitsForRoom && reading is not null &&
                Fit(reading, _load) is GraphicsMemoryFit.Fits or GraphicsMemoryFit.TooSmall)
            {
                _policy.RoomFound();
            }

            return null;
        }

        private string? BrokenRule(
            Step step,
            bool wasOnCard,
            GraphicsMemoryPlacement before,
            string? sentenceBefore,
            GraphicsMemoryReading? toldBefore,
            GraphicsMemoryReading? reading)
        {
            var sentence = Sentence;
            if (sentence?.Contains("close games", StringComparison.Ordinal) == true)
            {
                Count("said close games");
                if (_told!.OtherProgramsBytes <= GraphicsMemoryNeeds.DesktopAllowanceBytes)
                {
                    return "d: asks to close games with nothing but the desktop on the card";
                }

                if (sentence.Contains("too little memory", StringComparison.Ordinal))
                {
                    return "d: both reasons at once";
                }
            }

            if (sentence?.Contains("too little memory", StringComparison.Ordinal) == true)
            {
                Count("said too little memory");
            }

            if (OnCard && reading?.SpeechInPcMemoryBytes is { } inPcMemory && inPcMemory < 150 * MiB &&
                sentence is not null)
            {
                return "e: a sentence although speech is on the card and has not spilled";
            }

            if ((_policy.Placement == GraphicsMemoryPlacement.Processor || _policy.CheckWaitsForRoom) &&
                sentence is null)
            {
                return "f: on the processor for memory with nothing said";
            }

            // Ruled out for its size is on the processor for memory too, whatever then fills the card.
            if (_ruledOut && sentence is null && reading is not null &&
                sentenceBefore?.Contains("too little memory", StringComparison.Ordinal) == true &&
                Fit(reading, _load) != GraphicsMemoryFit.Fits)
            {
                return "f: a card ruled out for its size stopped saying so while still short";
            }

            if (OnCard && reading?.SpeechInPcMemoryBytes >= 150 * MiB && Fit(reading, _most) != GraphicsMemoryFit.Fits &&
                sentence is null)
            {
                return "h: spilled, short of what the model holds, and nothing said";
            }

            // The model had grown (a load fits, what it holds does not) and the figure then went unread.
            if (wasOnCard && step is Step.Reading && before == GraphicsMemoryPlacement.CardButShort &&
                reading is { SpeechInPcMemoryBytes: null } && toldBefore is not null &&
                Fit(toldBefore, _load) == GraphicsMemoryFit.Fits && Fit(reading, _load) == GraphicsMemoryFit.Fits &&
                Fit(reading, _most) != GraphicsMemoryFit.Fits)
            {
                Count("unread while grown");
                if (sentence is null && sentenceBefore is not null)
                {
                    return "g: an unread figure took down the sentence of a grown model";
                }
            }

            return null;
        }
    }
}
