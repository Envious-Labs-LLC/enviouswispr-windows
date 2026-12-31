using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Runtime;

/// <summary>What the graphics card holds right now, in bytes, for the card a speech library opens.</summary>
/// <param name="SpeechInPcMemoryBytes">Null when the speech process's figure could not be read.</param>
/// <param name="PolishInPcMemoryBytes">The same for the AI polish server.</param>
public sealed record GraphicsMemoryReading(
    long TotalBytes,
    long UsedBytes,
    long OwnBytes,
    long? SpeechInPcMemoryBytes = null,
    long? PolishInPcMemoryBytes = null)
{
    // A process on the card keeps less than this in the PC's memory; a model that spilled keeps far more.
    private const long SpilledBytes = 150 * 1024 * 1024;

    /// <summary>
    /// Whether the speech model is in the PC's memory instead of the card's, which is what a load onto a
    /// full card does (#549, measured 2026-12-25). A speech process on the card keeps 12 to 39 MiB of the
    /// PC's memory there; one that spilled kept 380 MiB or more.
    /// </summary>
    public bool SpeechSpilled => SpeechInPcMemoryBytes > SpilledBytes;

    /// <summary>
    /// The same for the AI polish server (#562): on the card it kept 47 to 57 MiB in the PC's memory, on a
    /// full card 923 MiB and more, and a short sentence then took 3 to 9 s instead of 0.2 s.
    /// </summary>
    public bool PolishSpilled => PolishInPcMemoryBytes > SpilledBytes;

    public long OtherProgramsBytes => Math.Max(0, UsedBytes - OwnBytes);

    /// <summary>The card less what every other program holds: what this app's own processes hold is free to it.</summary>
    public long AvailableToAppBytes => Math.Max(0, TotalBytes - OtherProgramsBytes);
}

/// <summary>How the library that runs a model chooses its card, so the card measured is the card used (#549).</summary>
public enum GraphicsCardChoice
{
    /// <summary>The first card with memory of its own, in Vulkan's order: what the speech library does.</summary>
    VulkanOwnMemoryFirst,
}

public interface IGraphicsMemoryReader
{
    /// <summary>
    /// Null when the card's own memory cannot be known: graphics that share the PC's memory, a reading
    /// that failed, or one that did not answer in time. It is never read as an empty card.
    /// </summary>
    Task<GraphicsMemoryReading?> ReadAsync(
        GraphicsCardChoice card,
        IReadOnlyCollection<int> ownProcessIds,
        int? speechProcessId,
        int? polishProcessId,
        CancellationToken cancellationToken);
}

/// <summary>Whether what the app wants on the card fits in what other programs leave.</summary>
public enum GraphicsMemoryFit
{
    Unknown,
    Fits,

    /// <summary>Short of room that closing other programs would give back.</summary>
    DoesNotFit,

    /// <summary>Short, with nothing to close that would help: the card's size is the limit.</summary>
    TooSmall,
}

/// <summary>
/// What each model takes on the card. The one place that answers whether something fits: Setup, the
/// speech page and a model load all ask here (#549).
/// </summary>
public static class GraphicsMemoryNeeds
{
    private const long MiB = 1024 * 1024;
    private const double BytesPerGiB = 1024d * 1024 * 1024;

    /// <summary>
    /// Room kept beyond the measured figures. Windows keeps part of a card back from a program that is
    /// loading (#549): a load spilled with 0.84 GiB to spare and fit with 0.92.
    /// </summary>
    public const long MarginBytes = 1024 * MiB;

    /// <summary>What Windows and other programs hold on a card. For Setup, which judges a card and not a moment.</summary>
    public const long DesktopAllowanceBytes = 1024 * MiB;

    /// <summary>
    /// The most a speech process was seen to hold, with the driver's memory step off (#549, measured
    /// 2026-12-25 on an NVIDIA card through the app's own speech process). The step shows only after 30 to 60
    /// varied dictations, so the figures come from runs of 50 or more. Null where nothing was measured.
    /// </summary>
    public static long? Speech(FinalAsrEngine engine, WhisperModelPack whisperPack) => engine switch
    {
        // 50 to 91 dictations. Two runs of 16 saw 1913 once; the margin covers it.
        FinalAsrEngine.CohereLarge => 1741 * MiB,
        // 50 dictations of up to 27 seconds; 762 over 100 short ones.
        FinalAsrEngine.CohereSmall => 948 * MiB,
        FinalAsrEngine.Whisper => whisperPack switch
        {
            // 88 takes: 674 over the first 40 dictations, 883 by the 60th, 894 after 28 more pieces of 30 s
            // with word times (#547).
            WhisperModelPack.Quantized => 894 * MiB,

            // The preview's own process, kept between takes on the card (#557): 534 idle after most takes, 567
            // after long ones, which the margin covers.
            WhisperModelPack.PreviewSmall => 534 * MiB,

            // Nothing installs full precision.
            WhisperModelPack.FullPrecision => null,
        },

        // The Parakeet the app installs runs on the processor.
        FinalAsrEngine.Parakeet => null,
    };

    /// <summary>
    /// What a speech model holds once loaded, before its first dictation (#549, same day and card): what a
    /// load, the card check, the notice and the way back must find room for. Asking for the most it ever
    /// holds would leave a small card waiting for room it never has.
    /// </summary>
    public static long? SpeechOnceLoaded(FinalAsrEngine engine, WhisperModelPack whisperPack) =>
        (engine, whisperPack) switch
        {
            (FinalAsrEngine.CohereLarge, _) => 1355 * MiB,
            (FinalAsrEngine.CohereSmall, _) => 381 * MiB,
            (FinalAsrEngine.Whisper, WhisperModelPack.Quantized) => 562 * MiB,

            // Not measured right after a load: the most it was seen to hold stands in.
            _ => Speech(engine, whisperPack),
        };

    /// <summary>What a polish server with all its layers on the card holds.</summary>
    public static long Polish(string? egOneModelId) => EgOneMemoryFacts.PeakMemoryBytes(egOneModelId);

    /// <summary>
    /// The most that server was seen to hold (#562, measured on an NVIDIA card through the app's own
    /// server, 50 texts of 150 to 600 words). After a few long texts the driver takes up to 1.4 GB more and
    /// keeps it. Turning that driver path off made short requests slower, so the memory is counted instead.
    /// </summary>
    public static long PolishMost(string? egOneModelId) =>
        EgOneModelCatalog.NormalizeOrDefault(egOneModelId) switch
        {
            EgOneModelCatalog.MiniId => 2940 * MiB,
            EgOneModelCatalog.MicroId => 1352 * MiB,
            // #841: the same 50 texts against llama-server on the same kind of card.
            EgOneModelCatalog.S1MiniId => 1891 * MiB,
            _ => 4639 * MiB,
        };

    /// <summary>
    /// What our own models need on the card together: speech, what AI polish takes beside it, and the Live
    /// Preview's model when its process runs there. A reading counts that process as our own, so its size has
    /// to be asked for here, or room is seen that is not there (#557, #562). Null when speech was not measured.
    /// </summary>
    public static long? Together(long? speech, long polish, bool previewOnCard) =>
        speech + polish +
        (previewOnCard ? Speech(FinalAsrEngine.Whisper, WhisperModelPack.PreviewSmall) : 0);

    /// <remarks>
    /// Other programs holding no more than the desktop does is nothing to close.
    /// </remarks>
    public static GraphicsMemoryFit Fit(GraphicsMemoryReading? reading, long? needBytes)
    {
        if (reading is null || reading.TotalBytes <= 0 || needBytes is not { } need)
        {
            return GraphicsMemoryFit.Unknown;
        }

        if (reading.AvailableToAppBytes >= need + MarginBytes)
        {
            return GraphicsMemoryFit.Fits;
        }

        return need + MarginBytes > reading.TotalBytes || reading.OtherProgramsBytes <= DesktopAllowanceBytes
            ? GraphicsMemoryFit.TooSmall
            : GraphicsMemoryFit.DoesNotFit;
    }

    /// <summary>
    /// For Setup: whether a card of this size can load it, with Windows' reserve, and hold the most it
    /// takes in long use, both beside the desktop. A card of unknown size can.
    /// </summary>
    public static bool CardCanHold(double? dedicatedGiB, long onceLoadedBytes, long mostBytes) =>
        dedicatedGiB is not > 0 ||
        dedicatedGiB.Value * BytesPerGiB - DesktopAllowanceBytes >=
            Math.Max(onceLoadedBytes + MarginBytes, mostBytes);
}

/// <summary>Where speech runs when the card's memory is taken into account.</summary>
public enum GraphicsMemoryPlacement
{
    Card,

    /// <summary>Meant for the card, but it did not fit there, so dictation may be slower.</summary>
    CardButShort,

    /// <summary>Moved to the processor because the card is short on memory.</summary>
    Processor,
}

/// <summary>
/// What to do about a card that is short on memory (#549). The chosen model never changes, only the
/// device, and it moves to the processor only when this PC's own times say the processor is faster.
/// </summary>
/// <remarks>
/// It is about one model at a time, named to <see cref="Follow"/>. A reading, a take or a failure that
/// names another is ignored: it was asked for before the model changed, or by a meeting's own model.
/// </remarks>
public sealed class GraphicsMemoryPolicy(TimeProvider clock)
{
    public static readonly TimeSpan ReturnCheckInterval = TimeSpan.FromMinutes(10);

    private const int SlowTakesToMove = 2;

    private DateTimeOffset _lastReading;
    private int _slowTakes;
    private string? _model;
    private long _otherProgramsBytes;

    // Speech left the card while other programs held more of it than a desktop does.
    private bool _movedBesideOthers;

    // The model spilled although a load would fit, so it had grown: a whole load is then not room enough.
    private bool _grown;
    private bool _movedGrown;

    // The AI polish model is partly off a short card (#562). Said, and never acted on.
    private string? _polishModel;
    private bool _polishShort;
    private bool _polishCardTooSmall;

    public GraphicsMemoryPlacement Placement { get; private set; }

    /// <summary>
    /// A card never tried on this PC is not checked while it has no room for the model, because the answer
    /// would be about memory. Speech waits on the processor meanwhile.
    /// </summary>
    public bool CheckWaitsForRoom { get; private set; }

    /// <summary>The card's size is what is short, so closing programs would not help.</summary>
    public bool CardTooSmall { get; private set; }

    /// <summary>The card was tried, or checked, and speech stays on the processor.</summary>
    public bool CardRuledOut { get; private set; }

    /// <summary>
    /// What to say about the card now. A check that waits leaves speech on the processor, and so does a
    /// card too small that was ruled out.
    /// </summary>
    public GraphicsMemoryPlacement Shown =>
        SpeechShownOnProcessor ? GraphicsMemoryPlacement.Processor
        : OnlyPolishShort ? GraphicsMemoryPlacement.CardButShort
        : Placement;

    private bool SpeechShownOnProcessor => CheckWaitsForRoom || (CardRuledOut && CardTooSmall);

    /// <summary>Speech has nothing to say and AI polish is short, so what is said is about AI polish.</summary>
    public bool OnlyPolishShort =>
        _polishShort && !SpeechShownOnProcessor && Placement == GraphicsMemoryPlacement.Card;

    /// <summary>Whether it is the card's size that is short, for whichever model is being spoken about.</summary>
    public bool ShownCardTooSmall => OnlyPolishShort ? _polishCardTooSmall : CardTooSmall;

    /// <summary>
    /// The AI polish server's side of a reading (#562). Polish is short when its model spilled AND the card
    /// is short, the rule speech follows. A model that has left memory says nothing about room, so only a
    /// reading with room clears it then: an idle polish model must not take the words away and bring them
    /// back at every wake-up. Switching it off, or to another model, clears it at once.
    /// </summary>
    /// <param name="model">The local polish model meant for the card, or null when there is none.</param>
    /// <param name="loaded">Whether that model is in memory now.</param>
    /// <param name="needBytes">What speech on the card and this model need together, once loaded.</param>
    /// <param name="mostBytes">The same with the most they hold after long use, asked only when the loaded sizes fit a card that has spilled.</param>
    public void PolishReading(
        string? model, bool loaded, GraphicsMemoryReading? reading, long? needBytes, long? mostBytes)
    {
        if (!string.Equals(_polishModel, model, StringComparison.Ordinal))
        {
            _polishModel = model;
            _polishShort = false;
        }

        var fit = GraphicsMemoryNeeds.Fit(reading, needBytes);
        // Raising the words takes a loaded model that spilled; taking them from an idle one takes the same room.
        if (fit == GraphicsMemoryFit.Fits && (loaded ? reading!.PolishSpilled : _polishShort))
        {
            fit = GraphicsMemoryNeeds.Fit(reading, mostBytes);
        }

        if (model is null || fit == GraphicsMemoryFit.Unknown)
        {
            return;
        }

        if (fit == GraphicsMemoryFit.Fits)
        {
            _polishShort = false;
        }
        else if (loaded && reading!.PolishInPcMemoryBytes is not null)
        {
            _polishShort = reading.PolishSpilled;
            _polishCardTooSmall = fit == GraphicsMemoryFit.TooSmall;
        }
    }

    /// <summary>Another model's check is ignored: it says nothing about the one in use.</summary>
    public void WaitForRoom(string model)
    {
        if (IsAbout(model))
        {
            CheckWaitsForRoom = true;
            CardTooSmall = false;
        }
    }

    /// <summary>The card has room, so its check is due.</summary>
    public void RoomFound() => CheckWaitsForRoom = false;

    /// <summary>On the card every take is followed by a reading; after a move there is one in ten minutes.</summary>
    public bool ReadingDue =>
        Placement != GraphicsMemoryPlacement.Processor || clock.GetUtcNow() - _lastReading >= ReturnCheckInterval;

    public bool IsAbout(string model) => string.Equals(_model, model, StringComparison.Ordinal);

    /// <summary>The model that takes dictation now. Nothing learned about another applies to it.</summary>
    public void Follow(string model)
    {
        if (!IsAbout(model))
        {
            _model = model;
            Reset();
        }
    }

    /// <remarks>
    /// On the card, speech is short only when its model spilled AND the card is short: a model that loaded
    /// and stayed is as fast on a card other programs then filled, and another driver may keep more in the
    /// PC's memory with room to spare (#549). A spilled model moves back by itself once there is room. One
    /// moved to the processor goes back with room for a whole load, or, if other programs were on the card
    /// when it moved, once they are gone: it served that card before them, whatever the sum says.
    /// A model can also grow past the room in long use: <paramref name="mostBytes"/> is what it holds then.
    /// </remarks>
    public void Reading(
        string model,
        GraphicsMemoryReading? reading,
        long? needBytes,
        bool cardRuledOut = false,
        long? mostBytes = null)
    {
        if (!IsAbout(model))
        {
            return;
        }

        _lastReading = clock.GetUtcNow();
        CardRuledOut = cardRuledOut;
        var fit = GraphicsMemoryNeeds.Fit(reading, needBytes);
        if (fit == GraphicsMemoryFit.Unknown)
        {
            return;
        }

        _otherProgramsBytes = reading!.OtherProgramsBytes;
        if (Placement != GraphicsMemoryPlacement.Processor)
        {
            // An unread figure leaves a grown model grown: only one that could be read says it is not.
            var spilled = reading.SpeechInPcMemoryBytes is null ? _grown : reading.SpeechSpilled;
            _grown = fit == GraphicsMemoryFit.Fits && spilled &&
                GraphicsMemoryNeeds.Fit(reading, mostBytes) is
                    GraphicsMemoryFit.DoesNotFit or GraphicsMemoryFit.TooSmall;
            if (_grown)
            {
                fit = GraphicsMemoryNeeds.Fit(reading, mostBytes);
            }
        }
        else if (_movedGrown)
        {
            // It went there for what it grows to, so that is what is short and what must fit.
            fit = GraphicsMemoryNeeds.Fit(reading, mostBytes);
        }

        // A card ruled out for its size stays said that way, whatever else then fills it.
        CardTooSmall = fit == GraphicsMemoryFit.TooSmall ||
            (cardRuledOut && CardTooSmall && fit == GraphicsMemoryFit.DoesNotFit);
        var isShort = fit != GraphicsMemoryFit.Fits;
        if (Placement == GraphicsMemoryPlacement.Processor)
        {
            // Speech is not on the card, so there is no spill figure to wait for.
            if (isShort &&
                !(_movedBesideOthers && _otherProgramsBytes <= GraphicsMemoryNeeds.DesktopAllowanceBytes))
            {
                return;
            }
        }
        else if (isShort)
        {
            if (reading.SpeechInPcMemoryBytes is null)
            {
                return;
            }

            if (reading.SpeechSpilled)
            {
                Placement = GraphicsMemoryPlacement.CardButShort;
                return;
            }
        }

        Placement = GraphicsMemoryPlacement.Card;
        _slowTakes = 0;
    }

    /// <summary>
    /// A take the card made. Short on memory, two in a row slower than the processor move speech there.
    /// The processor's time is for its known clip; audio longer than the clip is given that much longer,
    /// and shorter audio no less, so a short piece never moves speech on a guess.
    /// </summary>
    public void CardTake(
        string model,
        TimeSpan took,
        TimeSpan audio,
        TimeSpan? processorTime,
        TimeSpan processorClip)
    {
        if (!IsAbout(model))
        {
            return;
        }

        if (Placement != GraphicsMemoryPlacement.CardButShort ||
            processorTime is not { } processor ||
            processorClip <= TimeSpan.Zero)
        {
            _slowTakes = 0;
            return;
        }

        _slowTakes = took > processor * Math.Max(1.0, audio / processorClip) ? _slowTakes + 1 : 0;
        if (_slowTakes >= SlowTakesToMove)
        {
            Placement = GraphicsMemoryPlacement.Processor;
            _movedBesideOthers = _otherProgramsBytes > GraphicsMemoryNeeds.DesktopAllowanceBytes;
            _movedGrown = _grown;
            _slowTakes = 0;
        }
    }

    /// <summary>
    /// The card failed while short on memory: the processor serves, and the card is not blamed. False
    /// when the failure was another model's, which moves nothing.
    /// </summary>
    public bool CardFailed(string model)
    {
        if (!IsAbout(model))
        {
            return false;
        }

        Placement = GraphicsMemoryPlacement.Processor;
        CardTooSmall = false;

        // Short on memory is "DoesNotFit", which only other programs can cause.
        _movedBesideOthers = true;
        _movedGrown = false;
        _slowTakes = 0;
        _lastReading = clock.GetUtcNow();
        return true;
    }

    /// <summary>Back on the card with nothing learned.</summary>
    public void Reset()
    {
        Placement = GraphicsMemoryPlacement.Card;
        CheckWaitsForRoom = false;
        CardTooSmall = false;
        CardRuledOut = false;
        _movedBesideOthers = false;
        _grown = false;
        _movedGrown = false;
        _otherProgramsBytes = 0;
        _slowTakes = 0;
    }
}
