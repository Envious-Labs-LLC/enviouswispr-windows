using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Settings;
using EnviousWispr.Core.Speakers;

namespace EnviousWispr.Core.Meetings;

public static partial class MeetingAudioFormat
{
    public const int SampleRate = 16_000;
    public const int Channels = 1;
    public const int BitsPerSample = 16;
    public const int BytesPerSample = BitsPerSample / 8;
    public const int SegmentSeconds = 60;
    public const int WavHeaderBytes = 44;
    public const long MaxSegmentPcmBytes = (long)SampleRate * Channels * BytesPerSample * SegmentSeconds;
    public const string FileExtension = ".wav";
    public const string PartialExtension = ".wav.partial";
    public const string PlaybackMixFileName = "playback-mix.wav";

    public static string FileStem(this MeetingTrackKind track) => track switch
    {
        MeetingTrackKind.Microphone => "mic",
        MeetingTrackKind.System => "system",
        _ => throw new ArgumentOutOfRangeException(nameof(track), track, null),
    };

    public static string SpeakerLabel(this MeetingTrackKind track) => track switch
    {
        MeetingTrackKind.Microphone => "You",
        MeetingTrackKind.System => "Call audio",
        _ => "Speaker",
    };

    public static string FormatSegmentFileName(MeetingTrackKind track, int index, long startMs, bool partial = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(index, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(startMs);
        var extension = partial ? PartialExtension : FileExtension;
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0}-{1:D5}-s{2:D9}{3}",
            track.FileStem(),
            index,
            startMs,
            extension);
    }

    public static bool TryParseSegmentFileName(
        string? fileName,
        out MeetingTrackKind track,
        out int index,
        out long startMs,
        out bool isPartial)
    {
        track = default;
        index = 0;
        startMs = 0;
        isPartial = false;
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        var match = SegmentFileNameRegex().Match(fileName);
        if (!match.Success)
        {
            return false;
        }

        track = string.Equals(match.Groups["track"].Value, "mic", StringComparison.OrdinalIgnoreCase)
            ? MeetingTrackKind.Microphone
            : MeetingTrackKind.System;
        if (!int.TryParse(match.Groups["index"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out index) ||
            index < 1 ||
            !long.TryParse(match.Groups["start"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out startMs))
        {
            return false;
        }

        isPartial = match.Groups["partial"].Success;
        return true;
    }

    [GeneratedRegex(@"^(?<track>mic|system)-(?<index>\d{5})-s(?<start>\d+)\.wav(?<partial>\.partial)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SegmentFileNameRegex();
}

public enum MeetingTrackKind
{
    Microphone = 0,
    System = 1,
}

public enum MeetingTrackStatus
{
    Captured = 0,
    Off = 1,
    Denied = 2,
    Unsupported = 3,
    Failed = 4,
}

public enum MeetingLifecycleState
{
    Recording = 0,
    Stopping = 1,
    Interrupted = 2,
    Queued = 3,
    Processing = 4,
    Ready = 5,
    Failed = 6,
}

public sealed record MeetingSegmentInfo(
    int Index,
    string FileName,
    long StartMs,
    long FrameCount)
{
    public long DurationMs =>
        FrameCount <= 0
            ? 0
            : (long)Math.Round(FrameCount * 1000.0 / MeetingAudioFormat.SampleRate, MidpointRounding.AwayFromZero);

    public long EndMs => StartMs + DurationMs;
}

/// <summary>A stretch of a meeting that one side did not record. No end: from then to the end.</summary>
public sealed record MeetingMissingPart(MeetingTrackKind Track, long FromMs, long? ToMs);

/// <summary>What a meeting being recorded is not getting just now.</summary>
public sealed record MeetingCaptureHealth(bool MicrophoneDown, bool CallSoundDown, bool NotSaving)
{
    public static MeetingCaptureHealth Fine { get; } = new(false, false, false);
}

/// <param name="TextTimings">Three numbers for each timed part of <paramref name="RawText"/>: where it starts in the text, then its start and end in meeting time. Null where the engine gave no word times.</param>
/// <param name="Voice">Who spoke it, numbered in the order the voices are first heard on the one side that was told apart, or <see cref="Speakers.SpeakerTurn.Both"/>. Null where nobody was told apart: the side names it.</param>
public sealed record MeetingTranscriptTurn(
    Guid Id,
    MeetingTrackKind Track,
    long StartMs,
    long EndMs,
    string Text,
    string? RawText = null,
    IReadOnlyList<long>? TextTimings = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Voice = null);

/// <summary>Where a meeting stands with telling its speakers apart, while that is not simply done. Ref: #837.</summary>
public enum MeetingSpeakerState
{
    /// <summary>The words are written; who said them is still being worked out.</summary>
    Pending = 0,
    Failed = 1,
    DidNotFinish = 2,

    /// <summary>Two or more voices, but the speech engine gives no time for each word.</summary>
    NoWordTimes = 3,
}

/// <summary>What a line of a meeting is headed with. Ref: #837.</summary>
public static class MeetingSpeakerLabel
{
    /// <summary>The number the user's own side is named under: the microphone's lines that no voice was given.</summary>
    public const int You = -1;

    public static string Of(MeetingTrackKind track, int? voice, IReadOnlyDictionary<int, string>? names)
    {
        var key = voice ?? (track == MeetingTrackKind.Microphone ? You : (int?)null);
        if (key is { } number && number != SpeakerTurn.Both &&
            names is not null && names.TryGetValue(number, out var typed) && !string.IsNullOrWhiteSpace(typed))
        {
            return typed;
        }

        return voice switch
        {
            null => track.SpeakerLabel(),
            SpeakerTurn.Both => "Both",
            { } heard => string.Create(CultureInfo.InvariantCulture, $"Speaker {heard}"),
        };
    }
}

public sealed record MeetingSummaryCandidate(
    string CurrentSummary,
    string ProposedSummary,
    string? ProposedTitle,
    DateTimeOffset GeneratedAtUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int SpeakerRevision = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProposedSubtitle = null,
    // Which change of the notes it was written from. Null: an earlier version wrote it.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? NotesRevision = null);

/// <summary>
/// The pieces of a meeting already written out, by segment file and position, so that a pass cut short goes on
/// instead of starting again. Only the same engine and language may use them.
/// </summary>
public sealed record MeetingTranscriptProgress(
    FinalAsrEngine Engine,
    string? LanguageCode,
    IReadOnlyDictionary<string, IReadOnlyList<MeetingTranscriptTurn>> Pieces);

public sealed record MeetingCallParty(
    string? Name,
    string? Number,
    string Source = "google_voice");

public enum GoogleVoiceCallerReadStatus
{
    Ok = 0,
    NoActiveCall = 1,
    AmbiguousMultiplePages = 2,
    SkippedDictation = 3,
    SkippedInFlight = 4,
    TimedOut = 5,
    Unreadable = 6,
}

public sealed record GoogleVoiceCallerReading(
    GoogleVoiceCallerReadStatus Status,
    IReadOnlyList<MeetingCallParty> Parties,
    bool IsMergedCall = false,
    bool UsedUatOverride = false)
{
    public bool HasSingleParty =>
        Status == GoogleVoiceCallerReadStatus.Ok && !IsMergedCall && Parties.Count == 1;

    public static GoogleVoiceCallerReading Empty(
        GoogleVoiceCallerReadStatus status,
        bool usedUatOverride = false) =>
        new(status, Array.Empty<MeetingCallParty>(), IsMergedCall: false, UsedUatOverride: usedUatOverride);
}

public interface IGoogleVoiceCallerReader
{
    int SkippedDictationTicks { get; }

    Task<GoogleVoiceCallerReading> ReadActiveCallerAsync(
        bool isDictationActive,
        CancellationToken cancellationToken = default);
}

public sealed record MeetingRecord(
    int FormatVersion,
    Guid Id,
    Guid HistoryEntryId,
    string? Title,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? EndedAtUtc,
    MeetingLifecycleState State,
    FinalAsrEngine Engine,
    MeetingTrackStatus MicStatus,
    MeetingTrackStatus SystemStatus,
    IReadOnlyList<MeetingSegmentInfo> MicSegments,
    IReadOnlyList<MeetingSegmentInfo> SystemSegments,
    IReadOnlyList<MeetingTranscriptTurn> Turns,
    string TranscriptText,
    string? RawTranscriptText = null,
    bool AudioKept = true,
    bool DeletionRequested = false,
    string? FailureCode = null,
    bool WasInterrupted = false,
    string? EngineId = null,
    long? TotalDurationMs = null,
    int NotesRevision = 0,
    bool SummaryPending = false,
    string? TranscriptEngineId = null,
    string? RequestedEngineId = null,
    string? EngineFallbackNote = null,
    string? TranscriptLanguageCode = null,
    IReadOnlyList<MeetingCallParty>? CallParties = null,
    bool HasCustomTitle = false,
    IReadOnlyList<MeetingMissingPart>? MissingParts = null,
    // The names a person typed, by voice number; MeetingSpeakerLabel.You for their own side.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<int, string>? SpeakerNames = null,
    // Counts the changes of those names, so a summary knows whether it was written from the present ones.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int SpeakerRevision = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int SummarySpeakerRevision = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MeetingSpeakerState? SpeakerState = null,
    // Typed names that fitted no voice when the meeting was transcribed again. Kept, not shown.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? UnplacedSpeakerNames = null,
    // Names a person emptied from a box. A name read from the call page is not put back for them.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? DismissedCallNames = null,
    // Where the summary this meeting is still owed was going when it ended: service, model and address, never a key
    // or an account. With SummaryPending; a summary owed to one place is not sent to another. Ref: #904.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SummaryPendingFor = null,
    // Why the last summary of this meeting was not written, so the meeting still says so after a restart.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MeetingSummaryFailureReason? SummaryFailure = null,
    // The service that try went to, so the reason still names it after another one is chosen.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PolishProvider? SummaryFailureProvider = null,
    // The NotesRevision the summary was written from. Null: not known, as on a meeting from an earlier version.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SummaryNotesRevision = null,
    // How far into the recording the call let go of the microphone, only where that stopped the recording.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? MicReleasedMs = null)
{
    public const int CurrentFormatVersion = 1;

    [System.Text.Json.Serialization.JsonIgnore]
    public string EffectiveEngineId =>
        TranscriptEngineId ?? EngineId ?? Settings.FinalAsrEngineChoices.ToPersistedValue(Engine);

    public bool HasAudioSegments =>
        AudioKept && (MicSegments.Count > 0 || SystemSegments.Count > 0);

    /// <summary>Why a failed meeting has no words, on its page and its History card. The Mac's wording.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string FailedTranscriptText =>
        !AudioKept ? AudioDeletedText
        : FailureCode == nameof(AppErrorCode.ModelPackUnavailable)
            ? NoEngineText
        : FailureCode == nameof(AppErrorCode.InvalidData) || !HasAudioSegments
            ? NoAudioText
            : NotMadeText;

    private const string AudioDeletedText = "The audio was deleted before it was transcribed.";
    private const string NoEngineText = "No speech engine was downloaded. Download one in Settings, then use Transcribe again.";
    private const string NoAudioText = "No audio could be read from this recording.";
    private const string NotMadeText = "The transcript could not be made. Transcribe again to try once more.";

    /// <summary>Whether a History row's words are only the sentence saying why there is no transcript.</summary>
    public static bool IsFailedTranscriptText(string text) =>
        text is AudioDeletedText or NoEngineText or NoAudioText or NotMadeText;

    public long EffectiveDurationMs
    {
        get
        {
            if (TotalDurationMs is { } explicitMs and >= 0)
            {
                return explicitMs;
            }

            long maxEnd = 0;
            foreach (var segment in MicSegments)
            {
                if (segment.EndMs > maxEnd)
                {
                    maxEnd = segment.EndMs;
                }
            }

            foreach (var segment in SystemSegments)
            {
                if (segment.EndMs > maxEnd)
                {
                    maxEnd = segment.EndMs;
                }
            }

            if (maxEnd > 0)
            {
                return maxEnd;
            }

            if (EndedAtUtc is { } ended && ended > CreatedAtUtc)
            {
                return (long)(ended - CreatedAtUtc).TotalMilliseconds;
            }

            return 0;
        }
    }

    /// <summary>What a meeting with no name is listed as in History.</summary>
    public const string UntitledHistoryName = "Untitled meeting";

    public static MeetingRecord CreateNew(
        Guid id,
        Guid historyEntryId,
        DateTimeOffset createdAtUtc,
        FinalAsrEngine engine,
        string? title = null,
        bool? hasCustomTitle = null)
    {
        var normalizedTitle = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
        var effectiveHasCustomTitle = (hasCustomTitle ?? true) && normalizedTitle is not null;
        return new(
            CurrentFormatVersion,
            id,
            historyEntryId,
            normalizedTitle,
            createdAtUtc,
            EndedAtUtc: null,
            MeetingLifecycleState.Recording,
            engine,
            MeetingTrackStatus.Off,
            MeetingTrackStatus.Off,
            [],
            [],
            [],
            TranscriptText: string.Empty,
            HasCustomTitle: effectiveHasCustomTitle);
    }
}

public sealed record MeetingStartOptions(
    Guid MeetingId,
    string MeetingDirectory,
    AudioDeviceId? PreferredMicrophoneId,
    bool CaptureSystemAudio = true,
    Action<MeetingTrackKind, ReadOnlyMemory<float>, long>? OnLiveSamples = null,
    Func<bool>? ShouldMuteMicrophone = null);

public sealed record MeetingRecordingStopResult(
    MeetingTrackStatus MicStatus,
    MeetingTrackStatus SystemStatus,
    IReadOnlyList<MeetingSegmentInfo> MicSegments,
    IReadOnlyList<MeetingSegmentInfo> SystemSegments,
    long TotalDurationMs,
    bool UsedMicOnlyFallback,
    AppError? CaptureWarning = null,
    IReadOnlyList<MeetingMissingPart>? MissingParts = null);

public interface IMeetingRecordingSession : IAsyncDisposable
{
    Guid MeetingId { get; }

    DateTimeOffset StartedAtUtc { get; }

    MeetingTrackStatus MicStatus { get; }

    MeetingTrackStatus SystemStatus { get; }

    bool UsedMicOnlyFallback { get; }

    MeetingCaptureHealth Health => MeetingCaptureHealth.Fine;

    IReadOnlyList<MeetingMissingPart> MissingParts => [];

    /// <summary><see cref="Health"/> or <see cref="MissingParts"/> moved. Raised on the recorder's threads.</summary>
    event EventHandler? CaptureChanged
    {
        add { }
        remove { }
    }

    Task<MeetingRecordingStopResult> StopAsync(CancellationToken cancellationToken = default);
}

public interface IMeetingRecorder
{
    Task<IMeetingRecordingSession> StartAsync(
        MeetingStartOptions options,
        CancellationToken cancellationToken = default);

    Task<bool> TryMixAudioToWavAsync(
        string meetingDirectory,
        IReadOnlyList<MeetingSegmentInfo> micSegments,
        IReadOnlyList<MeetingSegmentInfo> systemSegments,
        string outputWavPath,
        CancellationToken cancellationToken = default);
}

/// <summary>The place a summary would be sent. <paramref name="Key"/> names it without any secret.</summary>
public sealed record MeetingSummaryDestination(string Key, bool OnThisPc);

public enum MeetingSummaryFailureReason
{
    None = 0,
    EmptyTranscript = 1,
    ProviderNotConfigured = 2,
    UnsupportedModel = 3,
    InputTooLarge = 4,
    OutputTruncated = 5,
    TimedOut = 6,
    ProviderUnavailable = 7,
    CredentialMissing = 8,
    Rejected = 9,
    Cancelled = 10,
    Failed = 11,
    NotesUnreadable = 12,
    OllamaTooOld = 13,
    EgMNotInstalled = 14,
    EgMMemoryTooLow = 15,
}

public sealed record EgMSummaryRequest(
    string Transcript,
    string Notes,
    DateTimeOffset CreatedAtUtc,
    string? CallWithLine,
    string? UserName,
    string? UserContext,
    IReadOnlyDictionary<int, string>? SpeakerNames,
    string? CustomVocabularyHint,
    string? LanguageCode = null,
    bool HasUserTypedTitle = false);

public interface IEgMSummaryProvider : IPromptCompletionProvider
{
    Task<PromptCompletionResult> SummarizeAsync(
        EgMSummaryRequest request,
        IPromptCompletionProvider? callTransport,
        CancellationToken cancellationToken = default);
}

public sealed record MeetingSummaryOutcome(
    bool Succeeded,
    string? SummaryText,
    string? SuggestedTitle,
    bool RequiresCompareConfirmation,
    MeetingSummaryFailureReason FailureReason = MeetingSummaryFailureReason.None,
    AppError? Error = null)
{
    public static MeetingSummaryOutcome SavedDirectly(string summaryText, string? suggestedTitle) =>
        new(true, summaryText, suggestedTitle, RequiresCompareConfirmation: false);

    public static MeetingSummaryOutcome PendingCompare(string summaryText, string? suggestedTitle) =>
        new(true, summaryText, suggestedTitle, RequiresCompareConfirmation: true);

    public static MeetingSummaryOutcome Failed(
        MeetingSummaryFailureReason reason,
        AppError? error = null) =>
        new(false, SummaryText: null, SuggestedTitle: null, RequiresCompareConfirmation: false, reason, error);
}

public enum MeetingExportFormat
{
    MixedWav = 0,
    Srt = 1,
    Vtt = 2,
    Markdown = 3,
}

/// <summary>
/// What History has of a meeting, kept as the name of an empty file in the meeting's folder: made with the
/// meeting's first save and only renamed after, which needs no free disk space.
/// </summary>
public enum MeetingHistoryMark
{
    /// <summary>A meeting saved before this mark existed.</summary>
    None,

    /// <summary>History has never listed it.</summary>
    NeverListed,

    /// <summary>History listed it, and the last change may not have reached it.</summary>
    Behind,

    /// <summary>History is owed nothing: it lists the meeting, or the person removed it.</summary>
    Settled,
}

public interface IMeetingStore
{
    string MeetingsRootDirectory { get; }

    string GetMeetingDirectory(Guid meetingId);

    Task<IReadOnlyList<MeetingRecord>> LoadAllAsync(CancellationToken cancellationToken = default);

    Task<MeetingRecord?> TryGetAsync(Guid meetingId, CancellationToken cancellationToken = default);

    Task SaveRecordAsync(MeetingRecord record, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes a saved meeting with nothing else able to write it in between, so two writers cannot undo each other.
    /// The record written, or null when there is no such meeting or <paramref name="change"/> gave none. A write
    /// that fails throws.
    /// </summary>
    Task<MeetingRecord?> UpdateAsync(
        Guid meetingId,
        Func<MeetingRecord, MeetingRecord?> change,
        CancellationToken cancellationToken = default);

    Task<string> LoadNotesAsync(Guid meetingId, CancellationToken cancellationToken = default);

    Task<int> SaveNotesAsync(Guid meetingId, string notes, CancellationToken cancellationToken = default);

    Task<string> LoadSummaryAsync(Guid meetingId, CancellationToken cancellationToken = default);

    /// <summary>Null when a summary is there and cannot be opened now; LoadSummaryAsync reads that as empty.</summary>
    Task<string?> TryLoadSummaryAsync(Guid meetingId, CancellationToken cancellationToken = default);

    Task SaveSummaryAsync(Guid meetingId, string summary, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ticks or unticks the action item on this line of the summary, and returns the summary as saved. Null, with
    /// nothing written, when the saved summary is not <paramref name="shownSummary"/>. A failed write throws.
    /// </summary>
    Task<string?> SetActionItemAsync(
        Guid meetingId,
        string shownSummary,
        int line,
        bool done,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The line that says what the meeting was about. Null when it has none, or when the summary it was written with
    /// is no longer the saved one.
    /// </summary>
    Task<string?> LoadSummaryLineAsync(Guid meetingId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Keeps that line, or removes it when there is none or <paramref name="summary"/> is not the saved one.
    /// True when something was written or removed.
    /// </summary>
    Task<bool> SaveSummaryLineAsync(Guid meetingId, string? line, string summary, CancellationToken cancellationToken = default);

    Task<MeetingSummaryCandidate?> LoadSummaryCandidateAsync(Guid meetingId, CancellationToken cancellationToken = default);

    Task SaveSummaryCandidateAsync(Guid meetingId, MeetingSummaryCandidate candidate, CancellationToken cancellationToken = default);

    Task ClearSummaryCandidateAsync(Guid meetingId, CancellationToken cancellationToken = default);

    /// <summary>The finished pieces of a pass that was cut short, or null. A store without them redoes the work.</summary>
    Task<MeetingTranscriptProgress?> LoadProgressAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
        Task.FromResult<MeetingTranscriptProgress?>(null);

    Task SaveProgressAsync(Guid meetingId, MeetingTranscriptProgress progress, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    Task ClearProgressAsync(Guid meetingId, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Who the meeting's call page showed, or null. It goes when the audio does.</summary>
    Task<CallSpeakerLog?> LoadCallSpeakersAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
        Task.FromResult<CallSpeakerLog?>(null);

    Task SaveCallSpeakersAsync(Guid meetingId, CallSpeakerLog log, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    Task DeleteAudioAsync(Guid meetingId, CancellationToken cancellationToken = default);

    Task DeleteMeetingAsync(Guid meetingId, CancellationToken cancellationToken = default);

    MeetingHistoryMark ReadHistoryMark(Guid meetingId) => MeetingHistoryMark.None;

    void SetHistoryMark(Guid meetingId, MeetingHistoryMark mark)
    {
    }

    Task<IReadOnlyList<MeetingRecord>> RecoverInterruptedOnLaunchAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MeetingRecord>>([]);
}
