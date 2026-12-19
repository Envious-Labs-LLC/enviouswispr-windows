using System.Globalization;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

public static class MeetingFormatters
{
    public static string FormatElapsed(TimeSpan elapsed)
    {
        var clamped = elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
        return clamped.TotalHours >= 1
            ? string.Format(
                CultureInfo.InvariantCulture,
                "{0}:{1:D2}:{2:D2}",
                (int)clamped.TotalHours,
                clamped.Minutes,
                clamped.Seconds)
            : string.Format(
                CultureInfo.InvariantCulture,
                "{0:D2}:{1:D2}",
                clamped.Minutes,
                clamped.Seconds);
    }

    public static string FormatRecordButtonLabel(bool isRecording, TimeSpan elapsed) =>
        isRecording
            ? $"Stop meeting ({FormatElapsed(elapsed)})"
            : "Record a meeting";

    public static string FormatStatusLabel(MeetingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record.State switch
        {
            MeetingLifecycleState.Recording => "Recording",
            MeetingLifecycleState.Stopping => "Stopping...",
            MeetingLifecycleState.Interrupted => "Interrupted (recovering)",
            MeetingLifecycleState.Queued => "Queued for transcription",
            MeetingLifecycleState.Processing => "Transcribing...",
            MeetingLifecycleState.Ready => "Ready",
            MeetingLifecycleState.Failed => "Transcription failed",
            _ => "Meeting",
        };
    }

    public static string? FormatTrackWarning(MeetingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.MicStatus == MeetingTrackStatus.Captured &&
            record.SystemStatus != MeetingTrackStatus.Captured &&
            record.SystemStatus != MeetingTrackStatus.Off)
        {
            return "Microphone only (call audio capture was unavailable).";
        }

        return null;
    }

    public static string DisplayTitle(MeetingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return string.IsNullOrWhiteSpace(record.Title) ? "Untitled meeting" : record.Title.Trim();
    }
}

public static class MeetingDictationPolicy
{
    public const string PauseSettingLabel = "Turn off dictation during meetings";

    public const string PauseSettingDescription =
        "Prevent push-to-talk or toolbar dictation from starting while a meeting recording is active.";

    public const string DictationPausedNoticeText = "Dictation paused during meetings";

    public static bool ShouldPauseDictation(bool isMeetingRecording, MeetingPreferences? preferences) =>
        isMeetingRecording && (preferences?.PauseDictationDuringMeetings ?? false);
}

public sealed record MeetingSummaryEngineChoice(PolishProvider Provider, string Label);

public static class MeetingSummaryEngineCatalog
{
    public static IReadOnlyList<MeetingSummaryEngineChoice> Choices { get; } =
    [
        new(PolishProvider.None, "Off"),
        new(PolishProvider.OpenAI, "OpenAI"),
        new(PolishProvider.Anthropic, "Anthropic (Claude)"),
        new(PolishProvider.Gemini, "Google Gemini"),
        new(PolishProvider.Ollama, "Ollama (local or cloud)"),
    ];

    public static int IndexFor(PolishProvider provider)
    {
        for (var i = 0; i < Choices.Count; i++)
        {
            if (Choices[i].Provider == provider)
            {
                return i;
            }
        }

        return 0;
    }

    public static PolishProvider ProviderForIndex(int index) =>
        index >= 0 && index < Choices.Count
            ? Choices[index].Provider
            : PolishProvider.None;
}

public static class MeetingSummaryCopy
{
    public const string NothingToSummarize = "Nothing to summarize";

    public const string KeepNewLabel = "Keep new";

    public const string KeepCurrentLabel = "Keep current";

    public static string FailureMessage(MeetingSummaryOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        return outcome.FailureReason switch
        {
            MeetingSummaryFailureReason.EmptyTranscript => NothingToSummarize,
            MeetingSummaryFailureReason.ProviderNotConfigured =>
                "Choose a summary engine in EnviousMeet settings first.",
            MeetingSummaryFailureReason.UnsupportedModel =>
                "The selected model is too small to summarize meetings. Choose another model in EnviousMeet settings.",
            MeetingSummaryFailureReason.InputTooLarge =>
                "This meeting was too long for the selected model's context limit.",
            MeetingSummaryFailureReason.OutputTruncated =>
                "The summary was cut off before finishing. Try again or choose a larger model.",
            MeetingSummaryFailureReason.TimedOut =>
                "The summary request timed out. Check your connection and try again.",
            MeetingSummaryFailureReason.CredentialMissing =>
                "Add or refresh your API credential for the summary provider in AI Polish settings.",
            MeetingSummaryFailureReason.ProviderUnavailable =>
                "The summary provider is currently unreachable.",
            MeetingSummaryFailureReason.Rejected =>
                "The summary provider rejected this request. Check the selected model name and account access.",
            MeetingSummaryFailureReason.Cancelled => "Summary generation was cancelled.",
            _ => "Could not write a summary for this meeting.",
        };
    }
}

public static class MeetingMuteCopy
{
    public const string FollowSwitchTitle = "Follow call mute";

    public const string FollowSwitchDescription =
        "Pause microphone recording on your voice track while you are muted in a call app. Leaves system audio and your Windows microphone mute untouched.";

    public const string MicMutedViaCall = "Mic muted via call";

    public const string FollowingCallMute = "Following call mute";

    public const string CallMuteUnavailable = "Call mute unavailable (recording mic)";

    public static string? FormatStatusBadge(MeetingMuteFollowState state) => state switch
    {
        MeetingMuteFollowState.Muted => MicMutedViaCall,
        MeetingMuteFollowState.Unmuted or MeetingMuteFollowState.Checking => FollowingCallMute,
        MeetingMuteFollowState.CannotSee => CallMuteUnavailable,
        _ => null,
    };
}

public static class MeetingStorageCopy
{
    public const string AboutYouDisabledNote =
        "Choose a summary provider above to include your name and role in summaries.";

    public static string FormatRetentionAndStorageSummary(
        bool historyEnabled,
        int retentionDays,
        DictationAudioStorageSnapshot? dictationStorage = null)
    {
        string retentionText;
        if (!historyEnabled)
        {
            if (retentionDays <= 0)
            {
                retentionText = "Dictation history is off. Saved meeting entries and audio stay until deleted; delete audio alone anytime in a meeting's detail view.";
            }
            else
            {
                var dayUnit = retentionDays == 1 ? "1 day" : $"{retentionDays.ToString(CultureInfo.InvariantCulture)} days";
                retentionText = $"Dictation history is off, while saved meeting entries follow the {dayUnit} retention window. Delete meeting audio alone anytime to save space.";
            }
        }
        else if (retentionDays <= 0)
        {
            retentionText = "Recordings and transcripts are kept until deleted. Delete audio alone anytime in a meeting's detail view.";
        }
        else
        {
            var dayUnit = retentionDays == 1 ? "1 day" : $"{retentionDays.ToString(CultureInfo.InvariantCulture)} days";
            retentionText = $"History keeps items for {dayUnit}, then removes older entries. Delete meeting audio alone anytime to save space.";
        }

        if (dictationStorage is { RecordingCount: > 0 } stats)
        {
            var mb = Math.Max(0.1, stats.TotalBytes / (1024d * 1024d));
            var countLabel = stats.RecordingCount == 1
                ? "1 saved audio item"
                : $"{stats.RecordingCount.ToString(CultureInfo.InvariantCulture)} saved audio items";
            return $"{retentionText} Currently using {mb.ToString("0.#", CultureInfo.InvariantCulture)} MB ({countLabel}).";
        }

        return retentionText;
    }
}
