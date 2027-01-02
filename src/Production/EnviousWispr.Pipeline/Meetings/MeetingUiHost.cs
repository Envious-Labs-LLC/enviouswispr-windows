using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Pipeline.Meetings;

public sealed record MeetingDetailSnapshot(
    MeetingRecord Record,
    string? Notes, // null: there are notes and they could not be read
    string Summary,
    MeetingSummaryCandidate? PendingCandidate,
    IReadOnlyList<string>? CallNames = null,
    string? SummaryLine = null);

public sealed record MeetingRuntimeSnapshot(
    bool IsRecording,
    Guid? ActiveMeetingId,
    TimeSpan Elapsed,
    bool UsedMicOnlyFallback,
    MeetingPreferences Preferences,
    string LiveWordsText = "",
    bool IsLiveWordsAvailable = true,
    bool HasPendingTranscriptWork = false,
    FinalAsrEngine DictationEngine = FinalAsrEngine.Parakeet,
    string DictationLanguageCode = LanguageCatalog.AutomaticCode,
    IReadOnlyCollection<FinalAsrEngine>? InstalledEngines = null,
    MeetingCaptureHealth? CaptureHealth = null,
    bool CallSoundWanted = false,
    MeetingPress NextPress = MeetingPress.Nothing,
    LivePreviewEngineChoice DictationLivePreviewEngine = LivePreviewEngineChoice.Parakeet,
    bool HasSpeakerLabels = true);

public enum MeetingPress
{
    Nothing = 0,
    Start = 1,
    Stop = 2,
}

/// <summary>Headless bridge connecting MainWindow EnviousMeet views with App-owned coordinators and stores.</summary>
public interface IMeetingUiHost
{
    /// <summary>Sends to Obsidian; null where there is none.</summary>
    NoteApps.NoteSendService? NoteSend { get; }

    /// <summary>Obsidian's setup and vaults; its notes are sent through <see cref="NoteSend"/>.</summary>
    NoteApps.ObsidianDestination? Obsidian { get; }

    /// <summary>Sends to Notion; null where there is none.</summary>
    NoteApps.NoteSendService? NotionSend { get; }

    /// <summary>Notion's sign-in, pages and setup; its notes are sent through <see cref="NotionSend"/>.</summary>
    NoteApps.NotionDestination? Notion { get; }

    /// <summary>Sends to OneNote; null where there is none.</summary>
    NoteApps.NoteSendService? OneNoteSend { get; }

    /// <summary>OneNote's setup and sections; its notes are sent through <see cref="OneNoteSend"/>.</summary>
    NoteApps.OneNoteDestination? OneNote { get; }

    /// <summary>The saved clients and the rule for everyone else. The app has this one only.</summary>
    NoteApps.NoteClientStore? NoteClients { get; }

    /// <summary>Sends finished meetings by itself and says how each stands. The app has this one only.</summary>
    NoteApps.NoteAutoSender? NoteAuto { get; }

    event Action? StateChanged;

    /// <summary>"12 of 60 minutes" of this meeting's transcription or speaker step, while it is the one running.</summary>
    string? TranscriptionCountFor(Guid meetingId) => null;

    event Action<Guid>? MeetingUpdated;

    event Action? LiveWordsUpdated;

    string GetLiveWordsText();

    /// <summary>The meeting <see cref="GetLiveWordsText"/> belongs to, also after it has stopped.</summary>
    Guid? LiveWordsMeetingId => null;

    MeetingRuntimeSnapshot GetRuntimeSnapshot();

    Task<MeetingStartResult> StartMeetingAsync(CancellationToken cancellationToken = default);

    Task<MeetingStopResult> StopMeetingAsync(CancellationToken cancellationToken = default);

    Task<MeetingDetailSnapshot?> LoadDetailAsync(Guid meetingId, CancellationToken cancellationToken = default);

    /// <summary>What the meeting was about, in one line; null where there is none.</summary>
    Task<string?> LoadSummaryLineAsync(Guid meetingId, CancellationToken cancellationToken = default);

    /// <summary>The saved notes, empty when there are none, null when they could not be read.</summary>
    Task<string?> LoadNotesAsync(Guid meetingId, CancellationToken cancellationToken = default);

    Task<int> SaveNotesAsync(Guid meetingId, string notes, CancellationToken cancellationToken = default);

    Task<bool> RenameMeetingAsync(Guid meetingId, string? newTitle, CancellationToken cancellationToken = default);

    /// <summary>Names one voice of a meeting; false when it could not be saved. Ref: #837.</summary>
    Task<bool> NameSpeakerAsync(
        Guid meetingId,
        int voice,
        string? typed,
        Guid assignment,
        CancellationToken cancellationToken = default);

    Task<bool> TranscribeAgainAsync(
        Guid meetingId,
        string? engineIdOverride = null,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteAudioAsync(Guid meetingId, CancellationToken cancellationToken = default);

    Task<bool> DeleteMeetingAsync(Guid meetingId, CancellationToken cancellationToken = default);

    Task<MeetingSummaryOutcome> GenerateSummaryAsync(
        Guid meetingId,
        IProgress<bool>? waitsForTurn = null,
        MeetingAutoSummaryRun? automatic = null,
        CancellationToken cancellationToken = default);

    Task<string?> SetActionItemAsync(
        Guid meetingId, string shownSummary, int line, bool done, CancellationToken cancellationToken = default);

    /// <summary>The window can write now: look for summaries meetings are still owed.</summary>
    void WakeAutoSummaries();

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

    Task<bool> SetTranscriptEnginePreferencesAsync(
        string? transcriptEngineId,
        string? transcriptLanguageCode,
        CancellationToken cancellationToken = default);

    Task StartDetectedMeetingFromPromptAsync(CancellationToken cancellationToken = default);

    void DismissDetectedCallPrompt();

    Task StopDetectedMeetingFromCountdownAsync(CancellationToken cancellationToken = default);

    void KeepDetectedMeetingRecording();
}
