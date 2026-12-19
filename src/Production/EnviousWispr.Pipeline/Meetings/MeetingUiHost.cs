using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Pipeline.Meetings;

public sealed record MeetingDetailSnapshot(
    MeetingRecord Record,
    string Notes,
    string Summary,
    MeetingSummaryCandidate? PendingCandidate);

public sealed record MeetingRuntimeSnapshot(
    bool IsRecording,
    Guid? ActiveMeetingId,
    TimeSpan Elapsed,
    bool UsedMicOnlyFallback,
    MeetingPreferences Preferences);

/// <summary>Headless bridge connecting MainWindow EnviousMeet views with App-owned coordinators and stores.</summary>
public interface IMeetingUiHost
{
    event Action? StateChanged;

    event Action<Guid>? MeetingUpdated;

    MeetingRuntimeSnapshot GetRuntimeSnapshot();

    Task<MeetingStartResult> StartMeetingAsync(CancellationToken cancellationToken = default);

    Task<MeetingStopResult> StopMeetingAsync(CancellationToken cancellationToken = default);

    Task<MeetingDetailSnapshot?> LoadDetailAsync(Guid meetingId, CancellationToken cancellationToken = default);

    Task<int> SaveNotesAsync(Guid meetingId, string notes, CancellationToken cancellationToken = default);

    Task<bool> RenameMeetingAsync(Guid meetingId, string? newTitle, CancellationToken cancellationToken = default);

    Task<bool> TranscribeAgainAsync(Guid meetingId, CancellationToken cancellationToken = default);

    Task<bool> DeleteAudioAsync(Guid meetingId, CancellationToken cancellationToken = default);

    Task<bool> DeleteMeetingAsync(Guid meetingId, CancellationToken cancellationToken = default);

    Task<MeetingSummaryOutcome> GenerateSummaryAsync(Guid meetingId, CancellationToken cancellationToken = default);

    Task<bool> AcceptSummaryCandidateAsync(Guid meetingId, CancellationToken cancellationToken = default);

    Task KeepCurrentSummaryAsync(Guid meetingId, CancellationToken cancellationToken = default);

    Task<MeetingExportResult> ExportAsync(
        Guid meetingId,
        MeetingExportFormat format,
        string destinationPath,
        CancellationToken cancellationToken = default);

    Task<string?> EnsureMixedPlaybackWavAsync(Guid meetingId, CancellationToken cancellationToken = default);

    Task SaveMeetingPreferencesAsync(
        Func<MeetingPreferences, MeetingPreferences> update,
        CancellationToken cancellationToken = default);
}
