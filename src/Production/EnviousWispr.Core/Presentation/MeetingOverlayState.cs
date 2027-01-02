using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Presentation;

public enum MeetingOverlayShape
{
    None,
    Pill,
    Notes,
}

/// <summary>
/// Which shape of the recording overlay is on the screen. Collapse, expand and hide are choices for this meeting in
/// this mode only: another mode, another meeting or the end of the recording drops them.
/// </summary>
public sealed record MeetingOverlayState
{
    private MeetingOverlayShape? _choice;

    public MeetingOverlayMode Mode { get; private init; }

    /// <summary>The meeting being recorded right now; null while one starts, stops or none runs.</summary>
    public Guid? MeetingId { get; private init; }

    public MeetingOverlayShape Shape => MeetingId is null
        ? MeetingOverlayShape.None
        : Mode switch
        {
            MeetingOverlayMode.FloatingPill => _choice ?? MeetingOverlayShape.Pill,
            MeetingOverlayMode.NotesOverlay => _choice ?? MeetingOverlayShape.Notes,
            _ => MeetingOverlayShape.None,
        };

    public MeetingOverlayState WithMode(MeetingOverlayMode mode) =>
        mode == Mode ? this : this with { Mode = mode, _choice = null };

    public MeetingOverlayState WithRecording(Guid? meetingId) =>
        meetingId == MeetingId ? this : this with { MeetingId = meetingId, _choice = null };

    public MeetingOverlayState Expand() => Choose(MeetingOverlayShape.Notes);

    public MeetingOverlayState Collapse() => Choose(MeetingOverlayShape.Pill);

    public MeetingOverlayState Hide() => Choose(MeetingOverlayShape.None);

    // Only what is on the screen has buttons, so a late click on a window that just went away changes nothing.
    private MeetingOverlayState Choose(MeetingOverlayShape shape) =>
        Shape == MeetingOverlayShape.None ? this : this with { _choice = shape };
}
