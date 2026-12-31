using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Audio;

/// <summary>
/// User-facing copy for the "Media during dictation" setting, matching macOS wording.
/// </summary>
public static class OtherAudioCopy
{
    public static string Title => Loc.T("Media during dictation");
    public static string Subtitle => Loc.T("What music and video do while you dictate.");
    public static string HelpDescription => Loc.T("Quiet or pause other music and video while EnviousWispr listens, then restore it cleanly as soon as you finish. Recording chimes still play normally.");

    public static string Label(OtherAudioBehavior behavior) => behavior switch
    {
        OtherAudioBehavior.Off => Loc.T("Continue"),
        OtherAudioBehavior.TurnDown => Loc.T("Lower"),
        OtherAudioBehavior.Mute => Loc.T("Mute", "media"),
        OtherAudioBehavior.Pause => Loc.T("Pause", "media"),
        _ => Loc.T("Continue"),
    };

    public static string Footnote(OtherAudioBehavior behavior) => behavior switch
    {
        OtherAudioBehavior.Off => Loc.T("Leaves other audio untouched."),
        OtherAudioBehavior.TurnDown => Loc.T("Lowers other apps playing sound to half while you dictate, then puts them back."),
        OtherAudioBehavior.Mute => Loc.T("Mutes other apps playing sound while you dictate, then unmutes them."),
        OtherAudioBehavior.Pause => Loc.T("Pauses media that reports playback controls, then resumes it when dictation ends."),
        _ => Loc.T("Leaves other audio untouched."),
    };
}

/// <summary>
/// Active Windows audio render session snapshot captured before applying a hold.
/// </summary>
public sealed record OutputAudioSessionSnapshot(
    string DeviceId,
    string SessionInstanceIdentifier,
    int ProcessId,
    bool IsActive,
    float MasterVolume,
    bool IsMuted,
    string? SessionIdentifier = null);

/// <summary>
/// Current live state of a previously held Windows audio render session.
/// </summary>
public sealed record OutputAudioSessionState(
    bool Exists,
    float MasterVolume,
    bool IsMuted);

/// <summary>
/// Crash-recovery record for one audio render session whose volume or mute state was held.
/// </summary>
public sealed record HeldAudioSessionRecord(
    string DeviceId,
    string SessionInstanceIdentifier,
    int ProcessId,
    float OriginalVolume,
    bool OriginalMuted,
    float? IntendedVolume = null,
    bool? IntendedMuted = null,
    float? AppliedVolume = null,
    bool? AppliedMuted = null,
    // Windows' name for the program's session, the same across its runs; the instance one is per run.
    string? SessionIdentifier = null);

/// <summary>
/// Snapshot identifying a specific media transport session paused during dictation
/// so switching apps or tracks mid-take does not erroneously resume something else.
/// </summary>
public sealed record HeldMediaSessionRecord(
    string SourceAppUserModelId,
    string? MediaTitle = null,
    string? MediaArtist = null);

/// <summary>
/// Persisted crash-safe journal entry written before applying an audio hold and deleted on clean restore.
/// </summary>
public sealed record OtherAudioHoldJournalEntry(
    int SchemaVersion,
    string HoldId,
    OtherAudioBehavior Behavior,
    DateTimeOffset StartedAtUtc,
    IReadOnlyList<HeldAudioSessionRecord> AudioSessions,
    IReadOnlyList<HeldMediaSessionRecord> MediaSessions)
{
    public const int CurrentSchemaVersion = 1;
}

/// <summary>
/// Abstraction over per-session render volume and mute control (e.g. Core Audio IAudioSessionManager2).
/// </summary>
public interface IOutputAudioSessionController
{
    // Each session argument takes an instance identifier, or a session identifier to reach a later run.
    Task<IReadOnlyList<OutputAudioSessionSnapshot>> SnapshotActiveSessionsAsync(
        int excludedProcessId,
        CancellationToken cancellationToken);

    Task<OutputAudioSessionState> ReadSessionStateAsync(
        string deviceId,
        string sessionInstanceIdentifier,
        int processId,
        CancellationToken cancellationToken);

    Task<bool> TrySetSessionVolumeAsync(
        string deviceId,
        string sessionInstanceIdentifier,
        int processId,
        float volume,
        CancellationToken cancellationToken);

    Task<bool> TrySetSessionMuteAsync(
        string deviceId,
        string sessionInstanceIdentifier,
        int processId,
        bool muted,
        CancellationToken cancellationToken);
}

/// <summary>
/// Abstraction over system media transport pause/resume (e.g. WinRT SMTC).
/// </summary>
public interface IMediaPlaybackController
{
    Task<IReadOnlyList<HeldMediaSessionRecord>> PausePlayingSessionsAsync(
        int excludedProcessId,
        CancellationToken cancellationToken);

    Task<int> ResumePausedSessionsAsync(
        IReadOnlyList<HeldMediaSessionRecord> sessions,
        CancellationToken cancellationToken);
}

/// <summary>
/// Atomic local-app-data persistence for active other-audio hold recovery journals.
/// </summary>
public interface IOtherAudioHoldJournalStore
{
    Task WriteAsync(OtherAudioHoldJournalEntry entry, CancellationToken cancellationToken);

    Task<IReadOnlyList<OtherAudioHoldJournalEntry>> ListAsync(CancellationToken cancellationToken);

    Task DeleteAsync(string holdId, CancellationToken cancellationToken);
}
