using System.Globalization;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Runtime;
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
        var micOnly = record.MicStatus == MeetingTrackStatus.Captured &&
            record.SystemStatus != MeetingTrackStatus.Captured &&
            record.SystemStatus != MeetingTrackStatus.Off
            ? "Microphone only (call audio capture was unavailable)."
            : null;
        var fallback = string.IsNullOrWhiteSpace(record.EngineFallbackNote)
            ? null
            : record.EngineFallbackNote.Trim();
        if (micOnly is not null && fallback is not null)
        {
            return $"{micOnly} {fallback}";
        }

        return micOnly ?? fallback;
    }

    public static string FormatEngineDisplayName(MeetingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return TranscriptionEngineNames.DisplayName(record.EffectiveEngineId);
    }

    public static string FormatDetailMetadata(MeetingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var createdText = record.CreatedAtUtc.ToLocalTime().ToString("f", CultureInfo.CurrentCulture);
        var durationText = FormatElapsed(TimeSpan.FromMilliseconds(record.EffectiveDurationMs));
        var showEngine = record.State == MeetingLifecycleState.Ready ||
            !string.IsNullOrWhiteSpace(record.TranscriptEngineId ?? record.EngineId);
        return showEngine
            ? $"{createdText} \u00B7 {durationText} \u00B7 {FormatEngineDisplayName(record)}"
            : $"{createdText} \u00B7 {durationText}";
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

public sealed record MeetingTranscriptEngineChoiceItem(
    string? EngineId,
    string Label,
    FinalAsrEngine EffectiveEngine,
    bool IsInstalled,
    bool MatchesDictation);

public sealed record MeetingTranscriptLanguageChoiceItem(
    string? LanguageCode,
    string Label);

public sealed record MeetingTranscribeAgainChoiceItem(
    FinalAsrEngine Engine,
    string PersistedEngineId,
    string Label,
    bool IsCurrent,
    bool IsInstalled,
    bool IsConfigured);

/// <summary>Headless view-model options for EnviousMeet transcript engine &amp; language selection.</summary>
public static class MeetingTranscriptEngineOptions
{
    public const string MidMeetingLockHelperText =
        "Finish the current meeting before changing the transcript engine or language.";

    public static FinalAsrEngine ResolveEffectiveEngineForSettings(
        MeetingPreferences preferences,
        FinalAsrEngine dictationEngine)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return MeetingTranscriptEngineCatalog.ResolveRequestedEngine(preferences.TranscriptEngineId, dictationEngine);
    }

    public static bool IsEngineInstalled(FinalAsrEngine engine, bool isParakeetInstalled, bool isWhisperInstalled) =>
        engine == FinalAsrEngine.Whisper ? isWhisperInstalled : isParakeetInstalled;

    public static IReadOnlyList<MeetingTranscriptEngineChoiceItem> BuildEngineOptions(
        FinalAsrEngine dictationEngine,
        bool isParakeetInstalled,
        bool isWhisperInstalled)
    {
        var items = new List<MeetingTranscriptEngineChoiceItem>(MeetingTranscriptEngineCatalog.AllEngines.Count + 1)
        {
            new(
                null,
                "Match dictation engine",
                dictationEngine,
                IsEngineInstalled(dictationEngine, isParakeetInstalled, isWhisperInstalled),
                MatchesDictation: true),
        };

        foreach (var engine in MeetingTranscriptEngineCatalog.AllEngines)
        {
            var installed = IsEngineInstalled(engine, isParakeetInstalled, isWhisperInstalled);
            var displayName = MeetingTranscriptEngineCatalog.DisplayNameForEngine(engine);
            var label = installed ? displayName : $"{displayName} (Not installed)";
            items.Add(new MeetingTranscriptEngineChoiceItem(
                FinalAsrEngineChoices.ToPersistedValue(engine),
                label,
                engine,
                installed,
                MatchesDictation: false));
        }

        return items;
    }

    public static int IndexForEngineSelection(
        IReadOnlyList<MeetingTranscriptEngineChoiceItem> items,
        string? configuredEngineId)
    {
        ArgumentNullException.ThrowIfNull(items);
        var normalized = MeetingTranscriptEngineCatalog.NormalizePreferenceEngineId(configuredEngineId);
        if (normalized is null)
        {
            return 0;
        }

        for (var i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i].EngineId, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    public static string FormatEngineHelperText(
        MeetingPreferences preferences,
        FinalAsrEngine dictationEngine,
        bool isParakeetInstalled,
        bool isWhisperInstalled,
        bool isLockedMidMeeting)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        if (isLockedMidMeeting)
        {
            return MidMeetingLockHelperText;
        }

        var normalizedId = MeetingTranscriptEngineCatalog.NormalizePreferenceEngineId(preferences.TranscriptEngineId);
        var dictationName = MeetingTranscriptEngineCatalog.DisplayNameForEngine(dictationEngine);
        if (normalizedId is null)
        {
            return $"Follows your Speech engine setting ({dictationName}). Live dictation keeps priority.";
        }

        var requestedEngine = MeetingTranscriptEngineCatalog.ResolveRequestedEngine(normalizedId, dictationEngine);
        var requestedName = MeetingTranscriptEngineCatalog.DisplayNameForEngine(requestedEngine);
        if (!IsEngineInstalled(requestedEngine, isParakeetInstalled, isWhisperInstalled))
        {
            return requestedEngine != dictationEngine
                ? $"{requestedName} is not installed on this PC yet. Meetings will use {dictationName} until downloaded."
                : $"{requestedName} is not installed on this PC yet. Download it in Transcription settings to transcribe meetings.";
        }

        return $"Always transcribes finished meetings with {requestedName}. Live dictation keeps priority.";
    }

    public static IReadOnlyList<MeetingTranscriptLanguageChoiceItem> BuildLanguageOptions(FinalAsrEngine effectiveEngine)
    {
        var items = new List<MeetingTranscriptLanguageChoiceItem>
        {
            new(null, "Match dictation"),
            new(LanguageCatalog.AutomaticCode, "Automatic (detect)"),
        };

        var seenCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in LanguageCatalog.EntriesForEngine(effectiveEngine))
        {
            if (entry.IsAutomatic || !seenCodes.Add(entry.LockCode))
            {
                continue;
            }

            items.Add(new MeetingTranscriptLanguageChoiceItem(entry.LockCode, entry.DisplayName));
        }

        return items;
    }

    public static int IndexForLanguageSelection(
        IReadOnlyList<MeetingTranscriptLanguageChoiceItem> items,
        string? configuredLanguageCode)
    {
        ArgumentNullException.ThrowIfNull(items);
        var normalized = MeetingTranscriptEngineCatalog.NormalizePreferenceLanguageCode(configuredLanguageCode);
        if (normalized is null)
        {
            return 0;
        }

        for (var i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i].LanguageCode, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    public static string FormatLanguageHelperText(
        MeetingPreferences preferences,
        string? dictationLanguageCode)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var normalized = MeetingTranscriptEngineCatalog.NormalizePreferenceLanguageCode(preferences.TranscriptLanguageCode);
        if (normalized is null)
        {
            var dictationLanguage = LanguageCatalog.EnglishNameFor(dictationLanguageCode);
            return $"Follows your dictation language ({dictationLanguage}).";
        }

        if (string.Equals(normalized, LanguageCatalog.AutomaticCode, StringComparison.OrdinalIgnoreCase))
        {
            return "Automatically detects the spoken language in each meeting segment.";
        }

        return $"Transcribes finished meetings in {LanguageCatalog.EnglishNameFor(normalized)}.";
    }

    public static IReadOnlyList<MeetingTranscribeAgainChoiceItem> BuildTranscribeAgainChoices(
        MeetingRecord record,
        MeetingPreferences preferences,
        FinalAsrEngine dictationEngine,
        bool isParakeetInstalled,
        bool isWhisperInstalled)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(preferences);

        var configuredEngine = ResolveEffectiveEngineForSettings(preferences, dictationEngine);
        var hasCurrentEngine = record.State == MeetingLifecycleState.Ready ||
            !string.IsNullOrWhiteSpace(record.TranscriptEngineId ?? record.EngineId);
        var currentEngine = hasCurrentEngine
            ? (MeetingTranscriptEngineCatalog.TryParseEngine(record.EffectiveEngineId, out var parsed)
                ? parsed
                : record.Engine)
            : (FinalAsrEngine?)null;

        var ordered = new List<FinalAsrEngine>(MeetingTranscriptEngineCatalog.AllEngines.Count) { configuredEngine };
        foreach (var candidate in MeetingTranscriptEngineCatalog.AllEngines)
        {
            if (!ordered.Contains(candidate))
            {
                ordered.Add(candidate);
            }
        }

        var items = new List<MeetingTranscribeAgainChoiceItem>(ordered.Count);
        foreach (var engine in ordered)
        {
            var installed = IsEngineInstalled(engine, isParakeetInstalled, isWhisperInstalled);
            var isCurrent = currentEngine == engine;
            var name = MeetingTranscriptEngineCatalog.DisplayNameForEngine(engine);
            var label = !installed
                ? $"{name} (Not installed)"
                : isCurrent
                    ? $"{name} (current)"
                    : name;
            items.Add(new MeetingTranscribeAgainChoiceItem(
                engine,
                FinalAsrEngineChoices.ToPersistedValue(engine),
                label,
                isCurrent,
                installed,
                IsConfigured: engine == configuredEngine));
        }

        return items;
    }
}
