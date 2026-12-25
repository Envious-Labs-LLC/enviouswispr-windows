using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Runtime;

/// <summary>What the graphics card holds right now, in bytes, for the card a speech library opens.</summary>
/// <param name="SpeechInPcMemoryBytes">Null when the speech process's figure could not be read.</param>
public sealed record GraphicsMemoryReading(long TotalBytes, long UsedBytes, long OwnBytes, long? SpeechInPcMemoryBytes = null)
{
    /// <summary>
    /// Whether the speech model is in the PC's memory instead of the card's, which is what a load onto a
    /// full card does (#549, measured 2026-12-25). A speech process on the card keeps 12 to 39 MiB of the
    /// PC's memory there; one that spilled kept 380 MiB or more.
    /// </summary>
    public bool SpeechSpilled => SpeechInPcMemoryBytes > 150 * 1024 * 1024;

    /// <summary>The card less what every other program holds: what this app's own processes hold is free to it.</summary>
    public long AvailableToAppBytes => Math.Max(0, TotalBytes - Math.Max(0, UsedBytes - OwnBytes));
}

/// <summary>How the library that runs a model chooses its card, so the card measured is the card used (#549).</summary>
public enum GraphicsCardChoice
{
    /// <summary>The first card with memory of its own, in Vulkan's order: what the Cohere library does.</summary>
    VulkanOwnMemoryFirst,

    /// <summary>The first graphics device of any kind, in Vulkan's order: what Whisper does.</summary>
    VulkanFirstDevice,

    /// <summary>The first CUDA device: what Whisper does with NVIDIA's files.</summary>
    Cuda,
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
        CancellationToken cancellationToken);
}

/// <summary>Whether what the app wants on the card fits in what other programs leave.</summary>
public enum GraphicsMemoryFit
{
    Unknown,
    Fits,
    DoesNotFit,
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
            // 50 to 100 dictations. NVIDIA's own path held 930 over 90, so one figure covers both paths.
            WhisperModelPack.Quantized => 1007 * MiB,
            // Seen on the other path before the step was turned off; NVIDIA's path, which the preview
            // uses, held 562 over 40.
            WhisperModelPack.PreviewSmall => 674 * MiB,
            WhisperModelPack.FullPrecision => null,
        },

        // The Parakeet the app installs runs on the processor.
        FinalAsrEngine.Parakeet => null,
    };

    /// <summary>What a polish server with all its layers on the card holds.</summary>
    public static long Polish(string? egOneModelId) => EgOneMemoryFacts.PeakMemoryBytes(egOneModelId);

    public static GraphicsMemoryFit Fit(GraphicsMemoryReading? reading, long? needBytes) =>
        reading is null || reading.TotalBytes <= 0 || needBytes is not { } need
            ? GraphicsMemoryFit.Unknown
            : reading.AvailableToAppBytes >= need + MarginBytes
                ? GraphicsMemoryFit.Fits
                : GraphicsMemoryFit.DoesNotFit;

    /// <summary>For Setup: whether a card of this size can hold it beside the desktop. A card of unknown size can.</summary>
    public static bool CardCanHold(double? dedicatedGiB, long needBytes) =>
        dedicatedGiB is not > 0 ||
        dedicatedGiB.Value * BytesPerGiB - DesktopAllowanceBytes >= needBytes + MarginBytes;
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

    public GraphicsMemoryPlacement Placement { get; private set; }

    /// <summary>
    /// A card never tried on this PC is not checked while it has no room for the model, because the answer
    /// would be about memory. Speech waits on the processor meanwhile.
    /// </summary>
    public bool CheckWaitsForRoom { get; private set; }

    /// <summary>What to say about the card now: a check that waits leaves speech on the processor.</summary>
    public GraphicsMemoryPlacement Shown => CheckWaitsForRoom ? GraphicsMemoryPlacement.Processor : Placement;

    /// <summary>Another model's check is ignored: it says nothing about the one in use.</summary>
    public void WaitForRoom(string model)
    {
        if (IsAbout(model))
        {
            CheckWaitsForRoom = true;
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
    /// PC's memory with room to spare (#549). A spilled model moves back by itself once there is room; one
    /// moved to the processor goes back only with room for a whole load.
    /// </remarks>
    public void Reading(string model, GraphicsMemoryReading? reading, long? needBytes)
    {
        if (!IsAbout(model))
        {
            return;
        }

        _lastReading = clock.GetUtcNow();
        switch (GraphicsMemoryNeeds.Fit(reading, needBytes))
        {
            case GraphicsMemoryFit.DoesNotFit when Placement == GraphicsMemoryPlacement.Processor:
            case GraphicsMemoryFit.DoesNotFit when reading!.SpeechInPcMemoryBytes is null:
            case GraphicsMemoryFit.Unknown:
                break;
            case GraphicsMemoryFit.DoesNotFit when reading!.SpeechSpilled:
                Placement = GraphicsMemoryPlacement.CardButShort;
                break;
            default:
                Placement = GraphicsMemoryPlacement.Card;
                _slowTakes = 0;
                break;
        }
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
        _slowTakes = 0;
        _lastReading = clock.GetUtcNow();
        return true;
    }

    /// <summary>Back on the card with nothing learned.</summary>
    public void Reset()
    {
        Placement = GraphicsMemoryPlacement.Card;
        CheckWaitsForRoom = false;
        _slowTakes = 0;
    }
}
