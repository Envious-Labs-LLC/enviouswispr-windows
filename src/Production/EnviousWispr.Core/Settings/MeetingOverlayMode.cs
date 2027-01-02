namespace EnviousWispr.Core.Settings;

/// <summary>What floats on the screen while a meeting is recorded.</summary>
public enum MeetingOverlayMode
{
    /// <summary>Shown as Max Stealth: no window at all. The start value.</summary>
    MaxStealth = 0,
    FloatingPill = 1,
    NotesOverlay = 2,
}
