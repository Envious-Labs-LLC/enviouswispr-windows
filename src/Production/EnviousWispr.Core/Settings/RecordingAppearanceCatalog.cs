using EnviousWispr.Core.Localization;

namespace EnviousWispr.Core.Settings;

public static class RecordingPillCatalog
{
    public static string DisplayName(RecordingPillDesign design) => design switch
    {
        RecordingPillDesign.Classic => Loc.T("Capsule"),
        RecordingPillDesign.ReadingWell => Loc.T("Reading Well"),
        RecordingPillDesign.LevelRail => Loc.T("Level Rail"),
        _ => throw new ArgumentOutOfRangeException(nameof(design)),
    };

    public static string Summary(RecordingPillDesign design) => design switch
    {
        RecordingPillDesign.Classic =>
            Loc.T("A small capsule with the rainbow mark and a timer. The pill EnviousWispr has always shown."),
        RecordingPillDesign.ReadingWell =>
            Loc.T("A wide panel that shows your words as you speak, growing a line at a time."),
        RecordingPillDesign.LevelRail =>
            Loc.T("A wider capsule with a live rainbow meter of your voice beside the timer."),
        _ => throw new ArgumentOutOfRangeException(nameof(design)),
    };

    public static bool CanHoldWords(RecordingPillDesign design) =>
        design is RecordingPillDesign.ReadingWell;

    public static RecordingPillDesign Resolve(
        bool livePreviewEnabled,
        RecordingPillDesign withoutWords,
        RecordingPillDesign withWords)
    {
        var selected = livePreviewEnabled ? withWords : withoutWords;
        if (livePreviewEnabled && !CanHoldWords(selected))
        {
            return RecordingPillDesign.ReadingWell;
        }

        if (!livePreviewEnabled && CanHoldWords(selected))
        {
            return RecordingPillDesign.Classic;
        }

        return selected;
    }
}

public sealed record RecordingSoundChoice(
    RecordingSoundPairing Pairing,
    string DisplayName,
    string Description);

public static class RecordingSoundCatalog
{
    public static IReadOnlyList<RecordingSoundChoice> Choices { get; } =
    [
        new(RecordingSoundPairing.DustMote, Loc.T("Dust Mote"), Loc.T("Soft filtered air, no tone.")),
        new(RecordingSoundPairing.VelvetHush, Loc.T("Velvet Hush"), Loc.T("Two close tones, gentle warmth.")),
        new(RecordingSoundPairing.MutedConfirm, Loc.T("Muted Confirm"), Loc.T("Same pitch both ways, plain.")),
        new(RecordingSoundPairing.WhisperTick, Loc.T("Whisper Tick"), Loc.T("Barely-there tick.")),
        new(RecordingSoundPairing.RoundPebble, Loc.T("Round Pebble"), Loc.T("Rounded, no edge.")),
        new(RecordingSoundPairing.PaperTap, Loc.T("Paper Tap"), Loc.T("Soft paper-like tap.")),
        new(RecordingSoundPairing.SoftHush, Loc.T("Soft Hush"), Loc.T("Slow fade, like a breath.")),
        new(RecordingSoundPairing.LowNod, Loc.T("Low Nod"), Loc.T("Low, warm, unhurried.")),
        new(RecordingSoundPairing.CloudPop, Loc.T("Cloud Pop"), Loc.T("Tiny filtered-air pop.")),
        new(RecordingSoundPairing.VelvetTap, Loc.T("Velvet Tap"), Loc.T("Muted, compact tap.")),
        new(RecordingSoundPairing.SatinShift, Loc.T("Satin Shift"), Loc.T("Smooth two-tone shift.")),
        new(RecordingSoundPairing.AirGlint, Loc.T("Air Glint"), Loc.T("Clean, airy glint.")),
    ];

    public static RecordingSoundChoice Find(RecordingSoundPairing pairing) =>
        Choices.First(choice => choice.Pairing == pairing);
}
