using System.Globalization;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Polish;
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
            ? Loc.Format("Stop meeting ({0})", FormatElapsed(elapsed))
            : Loc.T("Record a meeting");

    public static string FormatStatusLabel(MeetingRecord record, string? count = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record is { SpeakerState: MeetingSpeakerState.Pending, State: MeetingLifecycleState.Ready or MeetingLifecycleState.Processing })
        {
            return count is null ? Loc.T("Finding who said what") : Loc.Format("Finding who said what, {0}", count);
        }

        return record.State switch
        {
            MeetingLifecycleState.Recording => Loc.T("Recording"),
            MeetingLifecycleState.Stopping => Loc.T("Stopping..."),
            MeetingLifecycleState.Interrupted => Loc.T("Interrupted (recovering)"),
            MeetingLifecycleState.Queued => Loc.T("Queued for transcription"),
            MeetingLifecycleState.Processing => count is null ? Loc.T("Transcribing...") : Loc.Format("Transcribing {0}", count),
            MeetingLifecycleState.Ready => MeetingMissingParts.Lines(record).Count > 0
                ? Loc.T("Ready, part missing")
                : Loc.T("Ready"),
            MeetingLifecycleState.Failed => Loc.T("Transcription failed"),
            _ => Loc.T("Meeting"),
        };
    }

    public static string? FormatTrackWarning(MeetingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var micOnly = record.MicStatus == MeetingTrackStatus.Captured &&
            record.SystemStatus != MeetingTrackStatus.Captured &&
            record.SystemStatus != MeetingTrackStatus.Off
            ? Loc.T("Microphone only (call audio capture was unavailable).")
            : null;
        var fallback = string.IsNullOrWhiteSpace(record.EngineFallbackNote)
            ? null
            : MeetingShownText.FallbackNote(record.EngineFallbackNote.Trim());
        string?[] notes = [micOnly, .. MeetingMissingParts.Lines(record), fallback];
        var warning = string.Join(' ', notes.Where(static note => note is not null));
        return warning.Length == 0 ? null : warning;
    }

    public static string FormatEngineDisplayName(MeetingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return TranscriptionEngineNames.DisplayName(record.EffectiveEngineId);
    }

    public static string FormatDetailMetadata(MeetingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var createdText = record.CreatedAtUtc.ToLocalTime().ToString("f", Loc.Dates);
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
        return string.IsNullOrWhiteSpace(record.Title) ? Loc.T("Untitled meeting") : record.Title.Trim();
    }
}

/// <summary>What a saved meeting says about the stretches it did not record.</summary>
public static class MeetingMissingParts
{
    /// <summary>Stretches closer together than this are told as one.</summary>
    private const long JoinWithinMs = 10_000;

    /// <summary>A routine switch of microphone is shorter than this and is not worth saying.</summary>
    private const long WorthSayingMs = 3_000;

    private const int Named = 3;

    /// <summary>One sentence for each side that has a part missing, your own side first.</summary>
    public static IReadOnlyList<string> Lines(MeetingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.MissingParts is not { Count: > 0 } parts)
        {
            return [];
        }

        var lines = new List<string>(2);
        foreach (var track in new[] { MeetingTrackKind.Microphone, MeetingTrackKind.System })
        {
            var ranges = Ranges(parts.Where(part => part.Track == track), record.EffectiveDurationMs);
            if (ranges.Count == 0)
            {
                continue;
            }

            var named = string.Join(", ", ranges.Take(Named));
            if (ranges.Count > Named)
            {
                named = Loc.Format("{0} and {1} more", named, ranges.Count - Named);
            }

            // Whole sentences: the words around the subject change with it in the other languages.
            lines.Add((track == MeetingTrackKind.Microphone, ranges.Count == 1) switch
            {
                (true, true) => Loc.Format("Part of what you said is missing: {0}.", named),
                (true, false) => Loc.Format("Parts of what you said are missing: {0}.", named),
                (false, true) => Loc.Format("Part of the call sound is missing: {0}.", named),
                (false, false) => Loc.Format("Parts of the call sound are missing: {0}.", named),
            });
        }

        return lines;
    }

    private static List<string> Ranges(IEnumerable<MeetingMissingPart> parts, long durationMs)
    {
        var joined = new List<(long From, long To, long Missing, bool ToTheEnd)>();
        foreach (var part in parts.OrderBy(static part => part.FromMs))
        {
            var to = part.ToMs ?? Math.Max(durationMs, part.FromMs);
            var missing = Math.Max(0, to - part.FromMs);
            if (joined.Count > 0 && part.FromMs - joined[^1].To < JoinWithinMs)
            {
                var last = joined[^1];
                joined[^1] = (last.From, Math.Max(last.To, to), last.Missing + missing, part.ToMs is null);
            }
            else
            {
                joined.Add((part.FromMs, to, missing, part.ToMs is null));
            }
        }

        return
        [
            .. joined
                // A side still missing at the end is said however short: it was not a switch that worked.
                .Where(static range => range.ToTheEnd || range.Missing >= WorthSayingMs)
                .Select(static range => range.ToTheEnd
                    ? Loc.Format("from {0} to the end", At(range.From))
                    : Loc.Format("{0} to {1}", At(range.From), At(range.To))),
        ];
    }

    private static string At(long ms) => MeetingFormatters.FormatElapsed(TimeSpan.FromMilliseconds(ms));
}

/// <summary>One thing to say about a meeting being recorded: in the pill, and for bad news as a Windows notice.</summary>
public sealed record MeetingCaptureNotice(string Pill, string? Title = null, string? Body = null, PillAction? Action = null);

/// <summary>The words for a meeting that is not recording everything it should.</summary>
public static class MeetingCaptureCopy
{
    /// <summary>History would not take a change to a meeting it already lists.</summary>
    public const string NotSaved = "A change to a meeting could not be saved. Its last saved state is kept.";

    /// <summary>History would not take a meeting at all, so its page is the only way to it.</summary>
    public const string NotInHistory =
        "This meeting could not be saved to History. Copy its text before you leave its page.";

    public const string SubtitleWhileWarning = "Stop anytime from History or the tray icon.";

    /// <summary>Said as a meeting starts with no speech engine to write it out with afterwards.</summary>
    public static readonly MeetingCaptureNotice NoSpeechEngine = new(
        "No speech engine downloaded. The meeting is being recorded.",
        "No speech engine downloaded",
        "The meeting is being recorded. Download one in Settings, then use Transcribe again.",
        new("Open settings", PillActionKind.OpenTranscriptionSettings, "Open speech engine settings"));

    private const string Lost = "Microphone disconnected.";
    private const string CallLost = "Call sound stopped recording.";
    private const string VoiceLost = "Your voice is not being recorded.";
    private const string NothingLost = "Nothing is being recorded.";
    private const string Reconnect = "Connect a microphone and recording goes on.";
    private const string OnlyMicrophone = "Only your microphone is being recorded. Trying to get it back.";

    private const string NotSaving =
        "This meeting is no longer being saved. Your disk may be full. What was recorded until now is kept.";

    /// <summary>The warning on the meeting page, or null when everything wanted is being recorded.</summary>
    /// <param name="callSoundWanted">Whether this meeting set out to record the call sound and could.</param>
    public static string? Warning(MeetingCaptureHealth health, bool callSoundWanted)
    {
        ArgumentNullException.ThrowIfNull(health);
        if (health.NotSaving)
        {
            return NotSaving;
        }

        if (health.MicrophoneDown)
        {
            return $"{Lost} {MicrophoneBody(health, callSoundWanted)}";
        }

        return health.CallSoundDown ? $"The call sound stopped recording. {OnlyMicrophone}" : null;
    }

    /// <summary>What to say when a meeting's recording goes from one state to another, or null.</summary>
    public static MeetingCaptureNotice? Notice(
        MeetingCaptureHealth before,
        MeetingCaptureHealth after,
        bool callSoundWanted)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        if (after.NotSaving)
        {
            return before.NotSaving ? null : new(NotSaving, "Meeting not being saved", NotSaving);
        }

        var lostMicrophone = after.MicrophoneDown && !before.MicrophoneDown;
        var lostCallSound = after.CallSoundDown && !before.CallSoundDown;
        if ((lostMicrophone || lostCallSound) && after.MicrophoneDown && after.CallSoundDown)
        {
            return new(
                $"Microphone and call sound disconnected. {NothingLost}",
                "Microphone disconnected",
                $"{NothingLost} {Reconnect}");
        }

        if (lostMicrophone)
        {
            return new($"{Lost} {VoiceLost}", "Microphone disconnected", MicrophoneBody(after, callSoundWanted));
        }

        if (lostCallSound)
        {
            return new(CallLost, "Call sound stopped recording", OnlyMicrophone);
        }

        if (before.MicrophoneDown && !after.MicrophoneDown)
        {
            return new("Microphone is back. Recording again.");
        }

        return before.CallSoundDown && !after.CallSoundDown ? new("Call sound is recording again.") : null;
    }

    private static string MicrophoneBody(MeetingCaptureHealth health, bool callSoundWanted) =>
        callSoundWanted && !health.CallSoundDown
            ? $"{VoiceLost} The call sound still is. {Reconnect}"
            : $"{NothingLost} {Reconnect}";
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
    public static string NothingToSummarize => Loc.T("Nothing to summarize");

    public static string KeepNewLabel => Loc.T("Keep new");

    public static string KeepCurrentLabel => Loc.T("Keep current");

    public static string WaitingForAnother => Loc.T("Waiting for another summary to finish.");

    public static string FailureMessage(MeetingSummaryOutcome outcome, PolishProvider provider = PolishProvider.None)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        return outcome.FailureReason switch
        {
            MeetingSummaryFailureReason.EmptyTranscript => NothingToSummarize,
            MeetingSummaryFailureReason.NotesUnreadable => Loc.T("Your notes could not be read, so no summary was written."),
            MeetingSummaryFailureReason.ProviderNotConfigured =>
                Loc.T("Choose a summary engine in EnviousMeet settings first."),
            MeetingSummaryFailureReason.UnsupportedModel =>
                Loc.T("The selected model is too small to summarize meetings. Choose another model in EnviousMeet settings."),
            MeetingSummaryFailureReason.InputTooLarge =>
                Loc.T("This meeting was too long for the selected model's context limit."),
            MeetingSummaryFailureReason.OutputTruncated =>
                Loc.T("The summary was cut off before finishing. Try again or choose a larger model."),
            MeetingSummaryFailureReason.OllamaTooOld =>
                Loc.T("Summaries need Ollama 0.12.6 or later. Update Ollama if it is older, make sure it is running, then try again."),
            MeetingSummaryFailureReason.TimedOut when provider == PolishProvider.Ollama =>
                Loc.T("Ollama took too long to write the summary. Try again, or choose a smaller model."),
            MeetingSummaryFailureReason.TimedOut =>
                Loc.T("The summary request timed out. Check your connection and try again."),
            MeetingSummaryFailureReason.CredentialMissing =>
                Loc.T("Add or refresh your API credential for the summary provider in AI Polish settings."),
            MeetingSummaryFailureReason.ProviderUnavailable =>
                Loc.T("The summary provider is currently unreachable."),
            MeetingSummaryFailureReason.Rejected =>
                Loc.T("The summary provider rejected this request. Check the selected model name and account access."),
            MeetingSummaryFailureReason.Cancelled => Loc.T("Summary generation was cancelled."),
            _ => Loc.T("Could not write a summary for this meeting."),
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

    public const string CallMuteUnavailable =
        "EnviousMeet can't see your mute button, so your voice is being recorded.";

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

    public static IReadOnlyList<MeetingTranscriptEngineChoiceItem> BuildEngineOptions(
        FinalAsrEngine dictationEngine,
        IReadOnlyCollection<FinalAsrEngine> installedEngines)
    {
        var items = new List<MeetingTranscriptEngineChoiceItem>(MeetingTranscriptEngineCatalog.AllEngines.Count + 1)
        {
            new(
                null,
                "Match dictation engine",
                dictationEngine,
                installedEngines.Contains(dictationEngine),
                MatchesDictation: true),
        };

        foreach (var engine in MeetingTranscriptEngineCatalog.AllEngines)
        {
            var installed = installedEngines.Contains(engine);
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
        IReadOnlyCollection<FinalAsrEngine> installedEngines,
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
        if (!installedEngines.Contains(requestedEngine))
        {
            return requestedEngine != dictationEngine
                ? $"{requestedName} is not installed on this PC yet. Meetings will use {dictationName} until downloaded."
                : $"{requestedName} is not installed on this PC yet. Download it in Dictation Settings, Engine, to transcribe meetings.";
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
        IReadOnlyCollection<FinalAsrEngine> installedEngines)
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
            var installed = installedEngines.Contains(engine);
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

/// <summary>Closed-card readiness state for the EnviousMeet AI Summary engine.</summary>
public enum MeetingSummaryCardState
{
    None = 0,
    SelectedNeedsSetup = 1,
    Ready = 2,
}

/// <summary>Settings page destination that resolves a summary readiness blocker.</summary>
public enum MeetingSummarySettingsTarget
{
    None = 0,
    MeetingsSummarySettings = 1,
    AiPolishSettings = 2,
}

/// <summary>Inputs needed to evaluate EnviousMeet AI Summary readiness without touching UI controls or stores.</summary>
public sealed record MeetingSummaryReadinessContext(
    PolishProvider SummaryProvider,
    string? SummaryModelId,
    bool IsOllamaEndpointValid,
    bool HasCloudCredential,
    bool IsCloudKeyRejected = false,
    OpenAiAuthMode OpenAiAuthMode = OpenAiAuthMode.ApiKey,
    ChatGptSessionSnapshot? ChatGptSession = null,
    bool ChatGptStorageUnreadable = false);

/// <summary>Presentation state for the closed/open AI Summary engine card in EnviousMeet settings.</summary>
public sealed record MeetingSummarySettingsCardModel(
    MeetingSummaryCardState State,
    string EngineTitle,
    string DetailText,
    string StatusBadgeText,
    string ChipStyleKey,
    string ChipTextStyleKey,
    string ChangeButtonText,
    string ChangeButtonAccessibleName,
    bool ShowCredentialLink,
    string CredentialLinkText);

/// <summary>Single-source readiness presentation for the AI Summary card on a meeting detail view.</summary>
public sealed record MeetingSummaryDetailCardModel(
    MeetingSummaryCardState ProviderState,
    bool IsReady,
    bool CanWriteSummary,
    string ButtonText,
    string HintText,
    bool ShowReadinessExplanation,
    string ExplanationText,
    bool ShowSettingsAction,
    string SettingsActionText,
    MeetingSummarySettingsTarget SettingsTarget);

/// <summary>Pure readiness and disclosure rules for the EnviousMeet summary cards.</summary>
public static class MeetingSummaryCardPresentation
{
    public const string ReadyHintText =
        "Generate a structured overview with key points, decisions, and action items.";

    public const string ChangeButtonClosedText = "Change";

    public const string ChangeButtonOpenText = "Done";

    public static MeetingSummaryCardState ResolveState(MeetingSummaryReadinessContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return EvaluateProviderReadiness(context).State;
    }

    public static MeetingSummarySettingsCardModel DescribeSettings(
        MeetingSummaryReadinessContext context,
        bool isExpanded)
    {
        ArgumentNullException.ThrowIfNull(context);
        var providerEval = EvaluateProviderReadiness(context);
        var showCredentialLink = providerEval.State == MeetingSummaryCardState.SelectedNeedsSetup &&
            providerEval.SettingsTarget == MeetingSummarySettingsTarget.AiPolishSettings;
        return new MeetingSummarySettingsCardModel(
            State: providerEval.State,
            EngineTitle: providerEval.EngineTitle,
            DetailText: providerEval.SettingsDetailText,
            StatusBadgeText: providerEval.StatusBadgeText,
            ChipStyleKey: providerEval.ChipStyleKey,
            ChipTextStyleKey: providerEval.ChipTextStyleKey,
            ChangeButtonText: isExpanded ? ChangeButtonOpenText : ChangeButtonClosedText,
            ChangeButtonAccessibleName: isExpanded ? "Done changing summary engine" : "Change summary engine",
            ShowCredentialLink: showCredentialLink,
            CredentialLinkText: "Open AI Polish settings");
    }

    public static MeetingSummaryDetailCardModel DescribeDetail(
        MeetingRecord record,
        string? notesText,
        bool hasExistingSummary,
        MeetingSummaryReadinessContext readiness)
    {
        ArgumentNullException.ThrowIfNull(record);
        return DescribeDetail(
            record.State,
            record.TranscriptText,
            notesText,
            hasExistingSummary,
            readiness);
    }

    public static MeetingSummaryDetailCardModel DescribeDetail(
        MeetingLifecycleState state,
        string? transcriptText,
        string? notesText,
        bool hasExistingSummary,
        MeetingSummaryReadinessContext readiness)
    {
        ArgumentNullException.ThrowIfNull(readiness);

        var buttonText = hasExistingSummary ? "Write again" : "Write summary";
        var providerEval = EvaluateProviderReadiness(readiness);

        if (state is MeetingLifecycleState.Recording
            or MeetingLifecycleState.Stopping
            or MeetingLifecycleState.Interrupted
            or MeetingLifecycleState.Queued
            or MeetingLifecycleState.Processing)
        {
            return new MeetingSummaryDetailCardModel(
                ProviderState: providerEval.State,
                IsReady: false,
                CanWriteSummary: false,
                ButtonText: buttonText,
                HintText: ReadyHintText,
                ShowReadinessExplanation: true,
                ExplanationText: "Finish transcribing the meeting first.",
                ShowSettingsAction: false,
                SettingsActionText: string.Empty,
                SettingsTarget: MeetingSummarySettingsTarget.None);
        }

        if (string.IsNullOrWhiteSpace(transcriptText) && string.IsNullOrWhiteSpace(notesText))
        {
            var emptyReason = state == MeetingLifecycleState.Failed
                ? "Transcribe this meeting or add notes before writing a summary."
                : "Nothing to summarize yet. No transcript speech or notes were captured.";
            return new MeetingSummaryDetailCardModel(
                ProviderState: providerEval.State,
                IsReady: false,
                CanWriteSummary: false,
                ButtonText: buttonText,
                HintText: ReadyHintText,
                ShowReadinessExplanation: true,
                ExplanationText: emptyReason,
                ShowSettingsAction: false,
                SettingsActionText: string.Empty,
                SettingsTarget: MeetingSummarySettingsTarget.None);
        }

        if (providerEval.State != MeetingSummaryCardState.Ready)
        {
            var showAction = providerEval.SettingsTarget != MeetingSummarySettingsTarget.None;
            return new MeetingSummaryDetailCardModel(
                ProviderState: providerEval.State,
                IsReady: false,
                CanWriteSummary: false,
                ButtonText: buttonText,
                HintText: ReadyHintText,
                ShowReadinessExplanation: true,
                ExplanationText: providerEval.DetailExplanation,
                ShowSettingsAction: showAction,
                SettingsActionText: providerEval.SettingsActionText,
                SettingsTarget: providerEval.SettingsTarget);
        }

        return new MeetingSummaryDetailCardModel(
            ProviderState: MeetingSummaryCardState.Ready,
            IsReady: true,
            CanWriteSummary: true,
            ButtonText: buttonText,
            HintText: ReadyHintText,
            ShowReadinessExplanation: false,
            ExplanationText: string.Empty,
            ShowSettingsAction: false,
            SettingsActionText: string.Empty,
            SettingsTarget: MeetingSummarySettingsTarget.None);
    }

    private static ProviderReadinessEvaluation EvaluateProviderReadiness(MeetingSummaryReadinessContext context)
    {
        switch (context.SummaryProvider)
        {
            case PolishProvider.EgOne:
                return new ProviderReadinessEvaluation(
                    State: MeetingSummaryCardState.SelectedNeedsSetup,
                    EngineTitle: "EG-1",
                    SettingsDetailText: "EG-1 cannot write meeting summaries. Choose another provider.",
                    StatusBadgeText: "Needs setup",
                    ChipStyleKey: "BrandWarningChipStyle",
                    ChipTextStyleKey: "BrandWarningChipTextStyle",
                    DetailExplanation: "EG-1 cannot write meeting summaries. Choose another AI Summary provider in EnviousMeet settings.",
                    SettingsActionText: "EnviousMeet settings",
                    SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);

            case PolishProvider.OpenAI when context.OpenAiAuthMode == OpenAiAuthMode.ChatGptPlan:
                return EvaluateChatGptPlanSummaryProvider(context);

            case PolishProvider.OpenAI:
            case PolishProvider.Anthropic:
            case PolishProvider.Gemini:
                return EvaluateApiKeyCloudSummaryProvider(context);

            case PolishProvider.Ollama:
                return EvaluateOllamaSummaryProvider(context);

            case PolishProvider.None:
            default:
                return new ProviderReadinessEvaluation(
                    State: MeetingSummaryCardState.None,
                    EngineTitle: "No summary engine chosen",
                    SettingsDetailText: "Choose an engine when you are ready. Meetings are not summarized until then.",
                    StatusBadgeText: "Off",
                    ChipStyleKey: "BrandNeutralChipStyle",
                    ChipTextStyleKey: "BrandNeutralChipTextStyle",
                    DetailExplanation: "Choose an AI Summary provider in EnviousMeet settings.",
                    SettingsActionText: "EnviousMeet settings",
                    SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);
        }
    }

    private static ProviderReadinessEvaluation EvaluateChatGptPlanSummaryProvider(
        MeetingSummaryReadinessContext context)
    {
        if (ChatGptSignInPresentation.IsPlanReady(context.ChatGptSession, context.ChatGptStorageUnreadable))
        {
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.Ready,
                EngineTitle: "OpenAI",
                SettingsDetailText: FormatModelSummary(context.SummaryModelId, PolishProvider.OpenAI, isChatGptPlan: true),
                StatusBadgeText: "Ready",
                ChipStyleKey: "BrandSuccessChipStyle",
                ChipTextStyleKey: "BrandSuccessChipTextStyle",
                DetailExplanation: string.Empty,
                SettingsActionText: string.Empty,
                SettingsTarget: MeetingSummarySettingsTarget.None);
        }

        var block = context.ChatGptSession?.Block;
        var (badge, explanation) = block switch
        {
            ChatGptPlanBlock.LimitReached => (
                "Limit reached",
                "Your ChatGPT plan reached its usage limit. Switch to an API key in AI Polish settings or choose another provider."),
            ChatGptPlanBlock.NotEligible => (
                "Needs setup",
                "Your ChatGPT plan cannot be used for summaries. Switch to an API key in AI Polish settings or choose another provider."),
            ChatGptPlanBlock.PlanUseDisabled => (
                "Needs setup",
                "Turn on ChatGPT plan use in AI Polish settings to write summaries."),
            _ when context.ChatGptSession?.Status == ChatGptSessionStatus.SignedOutByServer => (
                "Sign in",
                "Sign in with ChatGPT again in AI Polish settings to write summaries."),
            _ => (
                "Sign in",
                "Sign in with ChatGPT in AI Polish settings to write summaries."),
        };

        return new ProviderReadinessEvaluation(
            State: MeetingSummaryCardState.SelectedNeedsSetup,
            EngineTitle: "OpenAI",
            SettingsDetailText: explanation,
            StatusBadgeText: badge,
            ChipStyleKey: "BrandWarningChipStyle",
            ChipTextStyleKey: "BrandWarningChipTextStyle",
            DetailExplanation: explanation,
            SettingsActionText: "AI Polish settings",
            SettingsTarget: MeetingSummarySettingsTarget.AiPolishSettings);
    }

    private static ProviderReadinessEvaluation EvaluateApiKeyCloudSummaryProvider(
        MeetingSummaryReadinessContext context)
    {
        var catalogTitle = CatalogLabelFor(context.SummaryProvider);
        var shortName = PolishProviderCopy.DisplayName(context.SummaryProvider);

        if (!context.HasCloudCredential)
        {
            var missingDetail = $"Add an API key for {shortName} in AI Polish settings to write summaries.";
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.SelectedNeedsSetup,
                EngineTitle: catalogTitle,
                SettingsDetailText: missingDetail,
                StatusBadgeText: "Needs key",
                ChipStyleKey: "BrandWarningChipStyle",
                ChipTextStyleKey: "BrandWarningChipTextStyle",
                DetailExplanation: $"Add an API key for {shortName} to write summaries.",
                SettingsActionText: "AI Polish settings",
                SettingsTarget: MeetingSummarySettingsTarget.AiPolishSettings);
        }

        if (context.IsCloudKeyRejected)
        {
            var rejectedDetail = $"Replace your rejected {shortName} API key in AI Polish settings.";
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.SelectedNeedsSetup,
                EngineTitle: catalogTitle,
                SettingsDetailText: rejectedDetail,
                StatusBadgeText: "Key rejected",
                ChipStyleKey: "BrandErrorChipStyle",
                ChipTextStyleKey: "BrandErrorChipTextStyle",
                DetailExplanation: $"Replace your rejected {shortName} API key in AI Polish settings to write summaries.",
                SettingsActionText: "AI Polish settings",
                SettingsTarget: MeetingSummarySettingsTarget.AiPolishSettings);
        }

        return new ProviderReadinessEvaluation(
            State: MeetingSummaryCardState.Ready,
            EngineTitle: catalogTitle,
            SettingsDetailText: FormatModelSummary(context.SummaryModelId, context.SummaryProvider, isChatGptPlan: false),
            StatusBadgeText: "Ready",
            ChipStyleKey: "BrandSuccessChipStyle",
            ChipTextStyleKey: "BrandSuccessChipTextStyle",
            DetailExplanation: string.Empty,
            SettingsActionText: string.Empty,
            SettingsTarget: MeetingSummarySettingsTarget.None);
    }

    private static ProviderReadinessEvaluation EvaluateOllamaSummaryProvider(
        MeetingSummaryReadinessContext context)
    {
        const string engineTitle = "Ollama (local or cloud)";

        if (!context.IsOllamaEndpointValid)
        {
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.SelectedNeedsSetup,
                EngineTitle: engineTitle,
                SettingsDetailText: "Enter a valid local Ollama endpoint URL.",
                StatusBadgeText: "Needs setup",
                ChipStyleKey: "BrandWarningChipStyle",
                ChipTextStyleKey: "BrandWarningChipTextStyle",
                DetailExplanation: "Enter a valid local Ollama endpoint in EnviousMeet settings.",
                SettingsActionText: "EnviousMeet settings",
                SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);
        }

        if (string.IsNullOrWhiteSpace(context.SummaryModelId))
        {
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.SelectedNeedsSetup,
                EngineTitle: engineTitle,
                SettingsDetailText: "Enter an Ollama model ID to write summaries.",
                StatusBadgeText: "Needs model",
                ChipStyleKey: "BrandWarningChipStyle",
                ChipTextStyleKey: "BrandWarningChipTextStyle",
                DetailExplanation: "Add an Ollama model ID in EnviousMeet settings to write summaries.",
                SettingsActionText: "EnviousMeet settings",
                SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);
        }

        if (IsSmallDictationOnlyModel(context.SummaryModelId))
        {
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.SelectedNeedsSetup,
                EngineTitle: engineTitle,
                SettingsDetailText: "This model is too small to summarize meetings. Choose another model.",
                StatusBadgeText: "Unsupported",
                ChipStyleKey: "BrandWarningChipStyle",
                ChipTextStyleKey: "BrandWarningChipTextStyle",
                DetailExplanation: "The selected Ollama model is too small to summarize meetings. Choose another model in EnviousMeet settings.",
                SettingsActionText: "EnviousMeet settings",
                SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);
        }

        return new ProviderReadinessEvaluation(
            State: MeetingSummaryCardState.Ready,
            EngineTitle: engineTitle,
            SettingsDetailText: $"Model: {context.SummaryModelId.Trim()}. Local models stay on this PC; hosted models "
                + "send the transcript, your notes and meeting details to Ollama's servers.",
            StatusBadgeText: "Configured",
            ChipStyleKey: "BrandNeutralChipStyle",
            ChipTextStyleKey: "BrandNeutralChipTextStyle",
            DetailExplanation: string.Empty,
            SettingsActionText: string.Empty,
            SettingsTarget: MeetingSummarySettingsTarget.None);
    }

    private static string CatalogLabelFor(PolishProvider provider)
    {
        foreach (var choice in MeetingSummaryEngineCatalog.Choices)
        {
            if (choice.Provider == provider)
            {
                return choice.Label;
            }
        }

        return PolishProviderCopy.DisplayName(provider);
    }

    private static string FormatModelSummary(string? modelId, PolishProvider provider, bool isChatGptPlan)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return isChatGptPlan
                ? "Using your ChatGPT plan with the default OpenAI model."
                : "Using the default cloud model.";
        }

        var formatted = CloudModelDisplayNames.Format(modelId.Trim(), provider);
        return isChatGptPlan
            ? $"Using your ChatGPT plan ({formatted})."
            : $"Model: {formatted}";
    }

    private static bool IsSmallDictationOnlyModel(string modelId)
    {
        var lower = modelId.Trim().ToLowerInvariant();
        return lower.StartsWith("eg-1", StringComparison.Ordinal) ||
               lower.StartsWith("eg1", StringComparison.Ordinal) ||
               lower.Contains("s1-mini", StringComparison.Ordinal);
    }

    private sealed record ProviderReadinessEvaluation(
        MeetingSummaryCardState State,
        string EngineTitle,
        string SettingsDetailText,
        string StatusBadgeText,
        string ChipStyleKey,
        string ChipTextStyleKey,
        string DetailExplanation,
        string SettingsActionText,
        MeetingSummarySettingsTarget SettingsTarget);
}
