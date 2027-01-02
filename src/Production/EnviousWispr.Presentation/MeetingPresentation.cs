using System.Globalization;
using EnviousWispr.Core.Audio;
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

    /// <param name="elapsed">The running time of the meeting being recorded, whose record has no length yet.</param>
    public static string FormatDetailMetadata(MeetingRecord record, TimeSpan? elapsed = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        var createdText = record.CreatedAtUtc.ToLocalTime().ToString("f", Loc.Dates);
        var durationText = FormatElapsed(elapsed ?? TimeSpan.FromMilliseconds(record.EffectiveDurationMs));
        var showEngine = record.State == MeetingLifecycleState.Ready ||
            !string.IsNullOrWhiteSpace(record.TranscriptEngineId ?? record.EngineId);
        return showEngine
            ? $"{createdText} \u00B7 {durationText} \u00B7 {FormatEngineDisplayName(record)}"
            : $"{createdText} \u00B7 {durationText}";
    }

    public static string DisplayTitle(MeetingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var title = MeetingShownText.Title(record);
        return string.IsNullOrWhiteSpace(title) ? Loc.T("Untitled meeting") : title.Trim();
    }
}

public enum MeetingLiveWordsShow
{
    Hidden = 0,
    Live = 1,
    /// <summary>Recording has ended: shown greyed until the transcript replaces the words.</summary>
    Superseded = 2,
}

/// <summary>Whether a meeting's own page shows the live words.</summary>
public static class MeetingLiveWordsCard
{
    public static MeetingLiveWordsShow For(MeetingRecord record, Guid? wordsMeetingId, bool enabled, string words)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!enabled || wordsMeetingId != record.Id)
        {
            return MeetingLiveWordsShow.Hidden;
        }

        if (record.State == MeetingLifecycleState.Recording)
        {
            return MeetingLiveWordsShow.Live;
        }

        var waitsForTranscript = record.State is MeetingLifecycleState.Stopping or MeetingLifecycleState.Queued
            or MeetingLifecycleState.Processing or MeetingLifecycleState.Failed;
        return waitsForTranscript && string.IsNullOrWhiteSpace(record.TranscriptText) && !string.IsNullOrWhiteSpace(words)
            ? MeetingLiveWordsShow.Superseded
            : MeetingLiveWordsShow.Hidden;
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
    public static string NotSaved => Loc.T("A change to a meeting could not be saved. Its last saved state is kept.");

    /// <summary>History would not take a meeting at all, so its page is the only way to it.</summary>
    public static string NotInHistory =>
        Loc.T("This meeting could not be saved to History. Copy its text before you leave its page.");

    /// <summary>The line under "Recording meeting...": the call is named only while its sound is recorded.</summary>
    public static string RecordingSubtitle(bool callSoundWanted) => callSoundWanted
        ? Loc.T("Capturing microphone and system playback tracks locally. Stop anytime from History or the tray icon.")
        : Loc.T("Only your microphone is recorded. Stop anytime from History or the tray icon.");

    /// <summary>What the live words say before the first word is heard.</summary>
    public static string ListeningForWords(bool callSoundWanted) => callSoundWanted
        ? Loc.T("Listening for speech from your mic and call audio...")
        : Loc.T("Listening for speech from your mic...");

    /// <summary>The microphone line on EnviousMeet's Permissions tab: what the problem means for a meeting.</summary>
    public static string MicrophoneStatus(MicrophoneReadiness readiness, MicrophoneConsent consent)
    {
        ArgumentNullException.ThrowIfNull(readiness);
        if (consent == MicrophoneConsent.Blocked)
        {
            return Loc.T("Windows is blocking microphone access for desktop apps, so EnviousMeet cannot record your voice. Turn it on in microphone privacy settings.");
        }

        // The shared line for a list that failed speaks of dictation.
        return readiness == MicrophoneReadinessReport.For(consent, defaultDeviceName: null, enumerationFailed: true)
            ? Loc.T("Windows could not list microphones, so EnviousMeet may not be able to record your voice.")
            : readiness.Sentence;
    }

    public static string SubtitleWhileWarning => Loc.T("Stop anytime from History or the tray icon.");

    /// <summary>Said as a meeting starts with no speech engine to write it out with afterwards.</summary>
    public static MeetingCaptureNotice NoSpeechEngine => new(
        Loc.T("No speech engine downloaded. The meeting is being recorded."),
        Loc.T("No speech engine downloaded"),
        Loc.T("The meeting is being recorded. Download one in Settings, then use Transcribe again."),
        new(Loc.T("Open settings"), PillActionKind.OpenTranscriptionSettings, Loc.T("Open speech engine settings")));

    private static string Lost => Loc.T("Microphone disconnected.");
    private static string CallLost => Loc.T("Call sound stopped recording.");
    private static string VoiceLost => Loc.T("Your voice is not being recorded.");
    private static string NothingLost => Loc.T("Nothing is being recorded.");
    private static string Reconnect => Loc.T("Connect a microphone and recording goes on.");
    private static string OnlyMicrophone => Loc.T("Only your microphone is being recorded. Trying to get it back.");

    private static string NotSaving =>
        Loc.T("This meeting is no longer being saved. Your disk may be full. What was recorded until now is kept.");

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

        return health.CallSoundDown ? $"{Loc.T("The call sound stopped recording.")} {OnlyMicrophone}" : null;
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
            return before.NotSaving ? null : new(NotSaving, Loc.T("Meeting not being saved"), NotSaving);
        }

        var lostMicrophone = after.MicrophoneDown && !before.MicrophoneDown;
        var lostCallSound = after.CallSoundDown && !before.CallSoundDown;
        if ((lostMicrophone || lostCallSound) && after.MicrophoneDown && after.CallSoundDown)
        {
            return new(
                $"{Loc.T("Microphone and call sound disconnected.")} {NothingLost}",
                Loc.T("Microphone disconnected"),
                $"{NothingLost} {Reconnect}");
        }

        if (lostMicrophone)
        {
            return new($"{Lost} {VoiceLost}", Loc.T("Microphone disconnected"), MicrophoneBody(after, callSoundWanted));
        }

        if (lostCallSound)
        {
            return new(CallLost, Loc.T("Call sound stopped recording"), OnlyMicrophone);
        }

        if (before.MicrophoneDown && !after.MicrophoneDown)
        {
            return new(Loc.T("Microphone is back. Recording again."));
        }

        return before.CallSoundDown && !after.CallSoundDown ? new(Loc.T("Call sound is recording again.")) : null;
    }

    private static string MicrophoneBody(MeetingCaptureHealth health, bool callSoundWanted) =>
        callSoundWanted && !health.CallSoundDown
            ? $"{VoiceLost} {Loc.T("The call sound still is.")} {Reconnect}"
            : $"{NothingLost} {Reconnect}";
}

public static class MeetingDictationPolicy
{
    public static string PauseSettingLabel => Loc.T("Turn off dictation during meetings");

    public static string PauseSettingDescription =>
        Loc.T("Prevent push-to-talk or toolbar dictation from starting while a meeting recording is active.");

    public static string DictationPausedNoticeText => Loc.T("Dictation paused during meetings");

    public static bool ShouldPauseDictation(bool isMeetingRecording, MeetingPreferences? preferences) =>
        isMeetingRecording && (preferences?.PauseDictationDuringMeetings ?? false);
}

/// <param name="Group">Where the engine runs, as the page says it.</param>
public sealed record MeetingSummaryEngineChoice(PolishProvider Provider, string Name, string Group);

/// <summary>The engines offered for meeting summaries, in the Mac's order.</summary>
public static class MeetingSummaryEngineCatalog
{
    public static IReadOnlyList<MeetingSummaryEngineChoice> Choices =>
    [
        new(PolishProvider.EgM, EgMModelCatalog.DisplayName, Loc.T("On this PC")),
        new(PolishProvider.Ollama, "Ollama", Loc.T("Your own setup")),
        new(PolishProvider.OpenAI, "OpenAI", Loc.T("Cloud")),
        new(PolishProvider.Gemini, "Google Gemini", Loc.T("Cloud")),
        new(PolishProvider.Anthropic, "Claude", Loc.T("Cloud")),
    ];

    public static MeetingSummaryEngineChoice? Find(PolishProvider provider) =>
        Choices.FirstOrDefault(choice => choice.Provider == provider);

    /// <summary>The preferences once this engine is chosen: with the model last used with it, never another engine's (#700).</summary>
    public static MeetingPreferences Choose(MeetingPreferences preferences, PolishProvider provider)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return provider == preferences.SummaryProvider
            ? preferences
            : preferences with { SummaryProvider = provider, SummaryModelId = preferences.RememberedSummaryModel(provider) };
    }

    /// <summary>The page on which a service hands out keys, or null for an engine without one.</summary>
    public static Uri? KeyPage(PolishProvider provider) => provider switch
    {
        PolishProvider.OpenAI => new Uri("https://platform.openai.com/api-keys"),
        PolishProvider.Gemini => new Uri("https://aistudio.google.com/apikey"),
        PolishProvider.Anthropic => new Uri("https://platform.claude.com/settings/keys"),
        _ => null,
    };
}

/// <summary>The models the Summaries tab offers, and the one it picks by itself. An empty id is the service's own default.</summary>
public static class MeetingSummaryModelChoices
{
    public static IReadOnlyList<string> Build(PolishProvider provider, IReadOnlyList<string> listed, string? saved)
    {
        ArgumentNullException.ThrowIfNull(listed);
        var ids = new List<string>();
        if (provider != PolishProvider.Ollama)
        {
            // Ollama has no default: a summary names the model it uses.
            ids.Add(string.Empty);
        }

        ids.AddRange(provider == PolishProvider.Ollama
            ? listed.Where(id => !MeetingSummaryCardPresentation.IsSmallDictationOnlyModel(id))
            : listed);
        if (!string.IsNullOrWhiteSpace(saved) && !ids.Exists(id => Same(provider, id, saved)))
        {
            ids.Add(saved.Trim());
        }

        return ids;
    }

    /// <summary>Where the saved model stands among the choices, or -1.</summary>
    public static int IndexOf(PolishProvider provider, IReadOnlyList<string> choices, string? saved)
    {
        ArgumentNullException.ThrowIfNull(choices);
        for (var i = 0; i < choices.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(saved) ? choices[i].Length == 0 : Same(provider, choices[i], saved))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// The Ollama model to save after a look: null to leave the saved one alone, empty when it was removed and nothing
    /// takes its place. A hosted model is taken only when the person has just added it.
    /// </summary>
    public static string? OllamaPick(PolishModelDiscovery discovery, OllamaModelChange? change, string? saved)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        var removed = change is { Removed: true } && OllamaModelCatalog.SameModel(change.Changed, saved);
        if (!string.IsNullOrWhiteSpace(saved) && !removed)
        {
            return null;
        }

        var usable = discovery.ModelIds.Where(id => !MeetingSummaryCardPresentation.IsSmallDictationOnlyModel(id)).ToArray();
        var fetched = change is { Downloaded: true }
            ? Array.Find(usable, id => OllamaModelCatalog.SameModel(id, change.Changed))
            : null;
        return fetched ??
            Array.Find(usable, id =>
                discovery.RemoteModelIds?.Any(remote => OllamaModelCatalog.SameModel(remote, id)) != true &&
                !OllamaModelCatalog.LooksLikeHostedCloudModel(id)) ??
            (removed ? string.Empty : null);
    }

    private static bool Same(PolishProvider provider, string left, string right) => provider == PolishProvider.Ollama
        ? OllamaModelCatalog.SameModel(left, right)
        : string.Equals(left, right.Trim(), StringComparison.OrdinalIgnoreCase);
}

public static class MeetingSummaryCopy
{
    /// <summary>The line under the key field: whether a key is stored, and what the service said about it.</summary>
    public static string KeyState(
        PolishProvider provider,
        ApiKeyReadStatus status,
        bool rejected,
        MeetingSummaryKeyHealth health,
        bool listingDenied)
    {
        var name = PolishProviderCopy.DisplayName(provider);
        return status switch
        {
            ApiKeyReadStatus.Missing => Loc.Format("Add an API key for {0} to write summaries.", name),
            ApiKeyReadStatus.Found when rejected => Loc.Format("Replace your rejected {0} API key to write summaries.", name),
            ApiKeyReadStatus.Found when listingDenied =>
                Loc.Format("The saved {0} key cannot list models. Summaries can still use the default model.", name),
            ApiKeyReadStatus.Found when health == MeetingSummaryKeyHealth.CouldNotCheck =>
                Loc.Format("EnviousWispr could not reach {0} to check the saved key. Check your connection and refresh the models.", name),
            _ => PolishProviderCopy.CloudKeyStatus(provider, status),
        };
    }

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
            MeetingSummaryFailureReason.EgMNotInstalled =>
                Loc.T("EG-M is not installed on this PC yet. Download it in EnviousMeet settings or choose another summary engine."),
            MeetingSummaryFailureReason.EgMMemoryTooLow =>
                Loc.T("EG-M requires 16 GB memory on this PC. Choose another summary engine in EnviousMeet settings."),
            MeetingSummaryFailureReason.TimedOut when provider == PolishProvider.EgM =>
                Loc.T("EG-M took too long to write the summary. Try again or choose another summary engine."),
            MeetingSummaryFailureReason.TimedOut when provider == PolishProvider.Ollama =>
                Loc.T("Ollama took too long to write the summary. Try again, or choose a smaller model."),
            MeetingSummaryFailureReason.TimedOut =>
                Loc.T("The summary request timed out. Check your connection and try again."),
            MeetingSummaryFailureReason.CredentialMissing =>
                Loc.T("Add or refresh your API credential for the summary provider in AI Polish settings."),
            MeetingSummaryFailureReason.ProviderUnavailable when provider == PolishProvider.EgM =>
                Loc.T("EG-M could not run on this PC right now. Try again or choose another summary engine in EnviousMeet settings."),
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
    public static string FollowSwitchTitle => Loc.T("Leave my voice out when I'm muted");

    public static string FollowSwitchDescription =>
        Loc.T("Pause microphone recording on your voice track while you are muted in a call app. Leaves system audio and your Windows microphone mute untouched.");

    public static string MicMutedViaCall => Loc.T("Mic muted via call");

    public static string FollowingCallMute => Loc.T("Leaving your voice out when you're muted");

    public static string CallMuteUnavailable =>
        Loc.T("EnviousMeet can't see your mute button, so your voice is being recorded.");

    public static string? FormatStatusBadge(MeetingMuteFollowState state) => state switch
    {
        MeetingMuteFollowState.Muted => MicMutedViaCall,
        MeetingMuteFollowState.Unmuted or MeetingMuteFollowState.Checking => FollowingCallMute,
        MeetingMuteFollowState.CannotSee => CallMuteUnavailable,
        _ => null,
    };
}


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
    public static FinalAsrEngine ResolveEffectiveEngineForSettings(
        MeetingPreferences preferences,
        FinalAsrEngine dictationEngine)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return MeetingTranscriptEngineCatalog.ResolveRequestedEngine(preferences.TranscriptEngineId, dictationEngine);
    }

    public static string FormatEngineHelperText(
        MeetingPreferences preferences,
        FinalAsrEngine dictationEngine,
        IReadOnlyCollection<FinalAsrEngine> installedEngines)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var normalizedId = MeetingTranscriptEngineCatalog.NormalizePreferenceEngineId(preferences.TranscriptEngineId);
        var dictationName = MeetingTranscriptEngineCatalog.DisplayNameForEngine(dictationEngine);
        if (normalizedId is null)
        {
            return Loc.Format("Follows your Speech engine setting ({0}). Live dictation keeps priority.", dictationName);
        }

        var requestedEngine = MeetingTranscriptEngineCatalog.ResolveRequestedEngine(normalizedId, dictationEngine);
        var requestedName = MeetingTranscriptEngineCatalog.DisplayNameForEngine(requestedEngine);
        if (!installedEngines.Contains(requestedEngine))
        {
            return requestedEngine != dictationEngine
                ? Loc.Format("{0} is not installed on this PC yet. Meetings will use {1} until downloaded.", requestedName, dictationName)
                : Loc.Format("{0} is not installed on this PC yet. Download it here to transcribe meetings.", requestedName);
        }

        return Loc.Format("Always transcribes finished meetings with {0}. Live dictation keeps priority.", requestedName);
    }

    public static IReadOnlyList<MeetingTranscriptLanguageChoiceItem> BuildLanguageOptions(FinalAsrEngine effectiveEngine)
    {
        var items = new List<MeetingTranscriptLanguageChoiceItem>
        {
            new(null, Loc.T("Match dictation")),
            new(LanguageCatalog.AutomaticCode, Loc.T("Automatic")),
        };

        var seenCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in LanguageScreenNames.InScreenOrder(LanguageCatalog.EntriesForEngine(effectiveEngine)))
        {
            if (entry.IsAutomatic || !seenCodes.Add(entry.LockCode))
            {
                continue;
            }

            items.Add(new MeetingTranscriptLanguageChoiceItem(entry.LockCode, LanguageScreenNames.InList(entry)));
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
            return Loc.Format("Follows your dictation language ({0}).", LanguageInSentence(dictationLanguageCode));
        }

        if (string.Equals(normalized, LanguageCatalog.AutomaticCode, StringComparison.OrdinalIgnoreCase))
        {
            return Loc.T("Automatically detects the spoken language in each meeting segment.");
        }

        return Loc.Format("Transcribes finished meetings in {0}.", LanguageInSentence(normalized));
    }

    private static string LanguageInSentence(string? code)
    {
        var english = LanguageCatalog.EnglishNameFor(code);
        if (Loc.Language == LocCatalog.English.Language)
        {
            return english;
        }

        return LanguageCatalog.TryGetEntry(code, out var entry) && !entry.IsAutomatic
            ? LanguageScreenNames.InSentence(code, english)
            : Loc.T("Automatic detection");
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
                ? Loc.Format("{0} (Not installed)", name)
                : isCurrent
                    ? Loc.Format("{0} (current)", name)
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

public enum MeetingModelAction
{
    None = 0,
    Download = 1,
    Cancel = 2,
    TryAgain = 3,
}

/// <summary>The chip and the button beside a model on the EnviousMeet Transcription tab.</summary>
public sealed record MeetingModelStatus(
    string Text,
    string ChipStyleKey,
    string ChipTextStyleKey,
    MeetingModelAction Action = MeetingModelAction.None,
    double? DownloadPercent = null)
{
    public string? ActionText => Action switch
    {
        MeetingModelAction.Download => Loc.T("Download"),
        MeetingModelAction.Cancel => Loc.T("Cancel"),
        MeetingModelAction.TryAgain => Loc.T("Try again"),
        _ => null,
    };
}

/// <summary>What the EnviousMeet Transcription tab says about its models.</summary>
public static class MeetingTranscriptionTab
{
    public const string WhisperSmallName = "Whisper Small";

    public static string LiveEngineName(LivePreviewEngineChoice engine) =>
        engine == LivePreviewEngineChoice.Whisper ? WhisperSmallName : TranscriptionEngineNames.Parakeet;

    /// <summary>EnviousMeet's own choice, or dictation's while it has none.</summary>
    public static LivePreviewEngineChoice EffectiveLiveEngine(
        MeetingPreferences preferences,
        LivePreviewEngineChoice dictationEngine)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return preferences.LiveWordsEngine ?? dictationEngine;
    }

    /// <summary>EnviousMeet's own live words language, or dictation's while it has none.</summary>
    public static string EffectiveLiveLanguage(MeetingPreferences preferences, string dictationLanguage)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return preferences.LiveWordsLanguageCode ?? dictationLanguage;
    }

    /// <summary>A usable model says so even while a newer copy of it downloads.</summary>
    public static MeetingModelStatus DescribeModel(
        bool installed,
        SpeechModelDelivery stage,
        double? percent,
        bool canDownload,
        string installedText)
    {
        if (installed)
        {
            return Chip(installedText, "Success");
        }

        return stage switch
        {
            SpeechModelDelivery.Downloading => Chip(
                percent is { } done
                    ? Loc.Format("Downloading {0}%", Math.Clamp((int)Math.Floor(done), 0, 100))
                    : Loc.T("Downloading..."),
                "Accent",
                MeetingModelAction.Cancel) with { DownloadPercent = percent ?? 0 },
            SpeechModelDelivery.Activating => Chip(Loc.T("Starting..."), "Accent"),
            SpeechModelDelivery.Unknown => Chip(Loc.T("Checking..."), "Neutral"),
            SpeechModelDelivery.CannotDownload => Chip(Loc.T("Unavailable"), "Error"),
            _ when !canDownload => Chip(Loc.T("Unavailable"), "Error"),
            SpeechModelDelivery.Failed => Chip(Loc.T("Download failed"), "Error", MeetingModelAction.TryAgain),
            _ => Chip(Loc.T("Needs a download"), "Warning", MeetingModelAction.Download),
        };
    }

    public static MeetingModelStatus DescribeSpeakerLabels(bool available) => available
        ? Chip(Loc.T("Ready"), "Success")
        : Chip(Loc.T("Not available"), "Neutral");

    private static MeetingModelStatus Chip(string text, string kind, MeetingModelAction action = MeetingModelAction.None) =>
        new(text, $"Brand{kind}ChipStyle", $"Brand{kind}ChipTextStyle", action);

    /// <summary>Which engine shows words until the wanted one is ready, or null when nothing stands in.</summary>
    public static string? StandInText(LivePreviewEngineChoice wanted, bool parakeetInstalled, bool whisperInstalled)
    {
        var (wantedInstalled, other, otherInstalled) = wanted == LivePreviewEngineChoice.Whisper
            ? (whisperInstalled, LivePreviewEngineChoice.Parakeet, parakeetInstalled)
            : (parakeetInstalled, LivePreviewEngineChoice.Whisper, whisperInstalled);
        if (wantedInstalled)
        {
            return null;
        }

        return otherInstalled
            ? Loc.Format("{0} shows live words until {1} is ready.", LiveEngineName(other), LiveEngineName(wanted))
            : Loc.T("Live words start when this model is on your PC. Meetings are still saved and transcribed.");
    }

    public static IReadOnlyList<MeetingTranscriptLanguageChoiceItem> BuildLiveLanguageOptions(LivePreviewEngineChoice engine) =>
        MeetingTranscriptEngineOptions.BuildLanguageOptions(SpeechEngineFor(engine));

    /// <summary>A language the new engine does not know goes back to following dictation, as it does for the transcript.</summary>
    public static string? KeepLanguage(string? languageCode, LivePreviewEngineChoice engine) =>
        languageCode is null ||
        languageCode == LanguageCatalog.AutomaticCode ||
        LanguageCatalog.IsSupported(SpeechEngineFor(engine), languageCode)
            ? languageCode
            : null;

    private static FinalAsrEngine SpeechEngineFor(LivePreviewEngineChoice engine) =>
        engine == LivePreviewEngineChoice.Whisper ? FinalAsrEngine.Whisper : FinalAsrEngine.Parakeet;

    /// <summary>What EnviousMeet loses when a model goes, or null when it does not use it.</summary>
    /// <param name="removed">The speech model, or null for the small Whisper model of Live Preview.</param>
    public static string? RemovalNote(
        MeetingPreferences preferences,
        LivePreviewEngineChoice dictationPreviewEngine,
        bool parakeetInstalled,
        bool whisperPreviewInstalled,
        FinalAsrEngine? removed)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var notes = new List<string>(2);
        if (removed is { } engine &&
            MeetingTranscriptEngineCatalog.TryParseEngine(preferences.TranscriptEngineId, out var transcriptEngine) &&
            transcriptEngine == engine)
        {
            notes.Add(Loc.T("EnviousMeet uses it for meeting transcripts. After you remove it, meetings use another speech model on this PC if there is one."));
        }

        var wanted = EffectiveLiveEngine(preferences, dictationPreviewEngine);
        var running = wanted == LivePreviewEngineChoice.Whisper
            ? whisperPreviewInstalled ? LivePreviewEngineChoice.Whisper : LivePreviewEngineChoice.Parakeet
            : parakeetInstalled ? LivePreviewEngineChoice.Parakeet : LivePreviewEngineChoice.Whisper;
        var losesLiveWords = running == LivePreviewEngineChoice.Whisper
            ? removed is null
            : removed == FinalAsrEngine.Parakeet;
        if (preferences.LiveWordsEnabled && losesLiveWords)
        {
            notes.Add(Loc.T("EnviousMeet uses it for live words during a call. After you remove it, live words use the other Live Preview model if it is on this PC."));
        }

        return notes.Count == 0 ? null : string.Join(' ', notes);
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

/// <summary>Runtime installation, memory eligibility, and download state for the local EG-M meeting summary model.</summary>
public sealed record EgMModelState(
    bool IsInstalled,
    bool CanRemove,
    bool HasBundledManifest,
    bool HasServerExecutable,
    bool IsRamSupported,
    double InstalledRamGb,
    SpeechModelDelivery DeliveryStage = SpeechModelDelivery.Missing,
    double? DownloadPercent = null,
    string? StatusDetail = null,
    string? BundleSizeText = null,
    string? InstalledVersion = null)
{
    public static EgMModelState Unknown(
        double installedRamGb = EgMModelCatalog.MinimumMemoryGb,
        string? bundleSizeText = null) => new(
        IsInstalled: false,
        CanRemove: false,
        HasBundledManifest: false,
        HasServerExecutable: false,
        IsRamSupported: EgMModelCatalog.IsRamSupported(installedRamGb),
        InstalledRamGb: installedRamGb,
        DeliveryStage: SpeechModelDelivery.Unknown,
        BundleSizeText: bundleSizeText);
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
    bool ChatGptStorageUnreadable = false,
    EgMModelState? EgMState = null,
    bool IsCredentialStoreUnreadable = false,
    MeetingSummaryKeyHealth KeyHealth = MeetingSummaryKeyHealth.NotChecked,
    MeetingSummaryOllamaState? Ollama = null);

/// <summary>What the service last said about the stored key.</summary>
public enum MeetingSummaryKeyHealth
{
    NotChecked,
    Checking,
    Accepted,
    Rejected,
    CouldNotCheck,
}

/// <summary>What the last look at Ollama found.</summary>
/// <param name="IsModelListed">Whether Ollama has the chosen model; null while its list has not been read.</param>
public sealed record MeetingSummaryOllamaState(
    OllamaServerState? Server,
    bool IsOllamaMissing = false,
    bool IsDownloading = false,
    bool? IsModelListed = null);

/// <summary>Presentation state for the AI Summary engine card in EnviousMeet settings.</summary>
public sealed record MeetingSummarySettingsCardModel(
    MeetingSummaryCardState State,
    string EngineTitle,
    string DetailText,
    string StatusBadgeText,
    string ChipStyleKey,
    string ChipTextStyleKey,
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
    public static string ReadyHintText =>
        Loc.T("Generate a structured overview with key points, decisions, and action items.");

    public static MeetingSummaryCardState ResolveState(MeetingSummaryReadinessContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return EvaluateProviderReadiness(context).State;
    }

    public static MeetingSummarySettingsCardModel DescribeSettings(
        MeetingSummaryReadinessContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var providerEval = EvaluateProviderReadiness(context);
        var showCredentialLink = providerEval.State == MeetingSummaryCardState.SelectedNeedsSetup &&
            providerEval.SettingsTarget == MeetingSummarySettingsTarget.AiPolishSettings;
        var (word, tone) = DescribeState(context);
        return new MeetingSummarySettingsCardModel(
            State: providerEval.State,
            EngineTitle: providerEval.EngineTitle,
            DetailText: providerEval.SettingsDetailText,
            StatusBadgeText: word,
            ChipStyleKey: $"Brand{tone}ChipStyle",
            ChipTextStyleKey: $"Brand{tone}ChipTextStyle",
            ShowCredentialLink: showCredentialLink,
            CredentialLinkText: Loc.T("Open AI Polish settings"));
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

        var buttonText = hasExistingSummary ? Loc.T("Write again") : Loc.T("Write summary");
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
                ExplanationText: Loc.T("Finish transcribing the meeting first."),
                ShowSettingsAction: false,
                SettingsActionText: string.Empty,
                SettingsTarget: MeetingSummarySettingsTarget.None);
        }

        if (string.IsNullOrWhiteSpace(transcriptText) && string.IsNullOrWhiteSpace(notesText))
        {
            var emptyReason = state == MeetingLifecycleState.Failed
                ? Loc.T("Transcribe this meeting or add notes before writing a summary.")
                : Loc.T("Nothing to summarize yet. No transcript speech or notes were captured.");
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

    /// <summary>The one word on the engine's chip, and the name of its tone in the theme.</summary>
    private static (string Word, string Tone) DescribeState(MeetingSummaryReadinessContext context) => context.SummaryProvider switch
    {
        PolishProvider.None => (string.Empty, "Neutral"),
        PolishProvider.EgM => DescribeEgMState(context.EgMState),
        PolishProvider.Ollama => DescribeOllamaState(context),
        PolishProvider.OpenAI when context.OpenAiAuthMode == OpenAiAuthMode.ChatGptPlan => DescribePlanState(context),
        PolishProvider.OpenAI or PolishProvider.Anthropic or PolishProvider.Gemini => DescribeKeyState(context),
        _ => (Loc.T("Needs setup"), "Warning"),
    };

    private static (string Word, string Tone) DescribeEgMState(EgMModelState? state) => state switch
    {
        null or { DeliveryStage: SpeechModelDelivery.Unknown } => (Loc.T("Checking"), "Neutral"),
        { IsRamSupported: false } => (Loc.T("Unavailable"), "Warning"),
        { DeliveryStage: SpeechModelDelivery.Downloading } => (Loc.T("Downloading"), "Neutral"),
        { DeliveryStage: SpeechModelDelivery.Activating } => (Loc.T("Verifying"), "Neutral"),
        { IsInstalled: true, HasServerExecutable: true } => (Loc.T("Installed"), "Success"),
        { IsInstalled: true } or { DeliveryStage: SpeechModelDelivery.Failed } => (Loc.T("Needs attention"), "Error"),
        { DeliveryStage: SpeechModelDelivery.CannotDownload } or { HasBundledManifest: false } => (Loc.T("Unavailable"), "Neutral"),
        _ => (Loc.T("Not installed"), "Warning"),
    };

    private static (string Word, string Tone) DescribeOllamaState(MeetingSummaryReadinessContext context)
    {
        if (!context.IsOllamaEndpointValid)
        {
            return (Loc.T("Error"), "Error");
        }

        return context.Ollama switch
        {
            null or { Server: null or OllamaServerState.Starting } => (Loc.T("Checking"), "Neutral"),
            { Server: OllamaServerState.NotListening, IsOllamaMissing: true } => (Loc.T("Not installed"), "Warning"),
            { Server: OllamaServerState.NotListening } => (Loc.T("Not running"), "Warning"),
            { Server: OllamaServerState.NotResponding or OllamaServerState.EndpointInvalid } => (Loc.T("Error"), "Error"),
            { IsDownloading: true } => (Loc.T("Downloading"), "Neutral"),
            _ when string.IsNullOrWhiteSpace(context.SummaryModelId) ||
                context.Ollama.IsModelListed == false ||
                context.Ollama.Server == OllamaServerState.NoModels ||
                IsSmallDictationOnlyModel(context.SummaryModelId) => (Loc.T("No model"), "Warning"),
            // A hosted model is set up, but it is not on this PC.
            _ when OllamaModelCatalog.LooksLikeHostedCloudModel(context.SummaryModelId) => (Loc.T("Ready"), "Success"),
            _ => (Loc.T("Installed"), "Success"),
        };
    }

    private static (string Word, string Tone) DescribePlanState(MeetingSummaryReadinessContext context) =>
        ChatGptSignInPresentation.IsPlanReady(context.ChatGptSession, context.ChatGptStorageUnreadable)
            ? (Loc.T("Ready"), "Success")
            : context.ChatGptSession?.Block switch
            {
                ChatGptPlanBlock.LimitReached => (Loc.T("Limit reached"), "Warning"),
                ChatGptPlanBlock.NotEligible or ChatGptPlanBlock.PlanUseDisabled => (Loc.T("Needs setup"), "Warning"),
                _ => (Loc.T("Sign in"), "Warning"),
            };

    private static (string Word, string Tone) DescribeKeyState(MeetingSummaryReadinessContext context) => context switch
    {
        { IsCredentialStoreUnreadable: true } => (Loc.T("Could not check"), "Error"),
        { HasCloudCredential: false } => (Loc.T("Key needed"), "Warning"),
        { IsCloudKeyRejected: true } or { KeyHealth: MeetingSummaryKeyHealth.Rejected } => (Loc.T("Key rejected"), "Error"),
        { KeyHealth: MeetingSummaryKeyHealth.Checking } => (Loc.T("Checking"), "Neutral"),
        { KeyHealth: MeetingSummaryKeyHealth.Accepted } => (Loc.T("Key valid"), "Success"),
        { KeyHealth: MeetingSummaryKeyHealth.CouldNotCheck } => (Loc.T("Could not check"), "Warning"),
        _ => (Loc.T("Key saved"), "Neutral"),
    };

    private static ProviderReadinessEvaluation EvaluateProviderReadiness(MeetingSummaryReadinessContext context)
    {
        switch (context.SummaryProvider)
        {
            case PolishProvider.EgM:
                return EvaluateEgMSummaryProvider(context);

            case PolishProvider.EgOne:
                return new ProviderReadinessEvaluation(
                    State: MeetingSummaryCardState.SelectedNeedsSetup,
                    EngineTitle: "EG-1",
                    SettingsDetailText: Loc.T("EG-1 cannot write meeting summaries. Choose another provider."),
                    DetailExplanation: Loc.T("EG-1 cannot write meeting summaries. Choose another AI Summary provider in EnviousMeet settings."),
                    SettingsActionText: Loc.T("EnviousMeet settings"),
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
                    EngineTitle: Loc.T("No summary engine chosen"),
                    SettingsDetailText: Loc.T("Choose an engine when you are ready. Meetings are not summarized until then."),
                    DetailExplanation: Loc.T("Choose an AI Summary provider in EnviousMeet settings."),
                    SettingsActionText: Loc.T("EnviousMeet settings"),
                    SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);
        }
    }

    private static ProviderReadinessEvaluation EvaluateEgMSummaryProvider(
        MeetingSummaryReadinessContext context)
    {
        var egm = context.EgMState;
        var enMeetSettings = Loc.T("EnviousMeet settings");

        if (egm is null)
        {
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.SelectedNeedsSetup,
                EngineTitle: EgMModelCatalog.DisplayName,
                SettingsDetailText: Loc.T("Download EG-M (~6.1 GB) to summarize meetings locally on this PC."),
                DetailExplanation: Loc.T("Set up EG-M in EnviousMeet settings to write local summaries."),
                SettingsActionText: enMeetSettings,
                SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);
        }

        if (!egm.IsRamSupported)
        {
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.SelectedNeedsSetup,
                EngineTitle: EgMModelCatalog.DisplayName,
                SettingsDetailText: Loc.T("Requires 16 GB memory on this PC. Choose another summary engine."),
                DetailExplanation: Loc.T("Requires 16 GB memory on this PC. Choose another AI Summary provider in EnviousMeet settings."),
                SettingsActionText: enMeetSettings,
                SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);
        }

        if (egm.DeliveryStage == SpeechModelDelivery.Downloading)
        {
            var detail = !string.IsNullOrWhiteSpace(egm.StatusDetail)
                ? egm.StatusDetail!
                : egm.DownloadPercent is { } pct
                    ? Loc.Format("Downloading EG-M ({0}%).", Math.Clamp((int)Math.Round(pct, MidpointRounding.AwayFromZero), 0, 100))
                    : Loc.T("Downloading EG-M on this PC.");
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.SelectedNeedsSetup,
                EngineTitle: EgMModelCatalog.DisplayName,
                SettingsDetailText: detail,
                DetailExplanation: Loc.T("EG-M is still downloading. Wait for it to finish or choose another summary engine in EnviousMeet settings."),
                SettingsActionText: enMeetSettings,
                SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);
        }

        if (egm.DeliveryStage == SpeechModelDelivery.Activating)
        {
            var detail = !string.IsNullOrWhiteSpace(egm.StatusDetail)
                ? egm.StatusDetail!
                : Loc.T("Verifying EG-M files on this PC.");
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.SelectedNeedsSetup,
                EngineTitle: EgMModelCatalog.DisplayName,
                SettingsDetailText: detail,
                DetailExplanation: Loc.T("EG-M is finishing setup on this PC. Try again in a moment."),
                SettingsActionText: enMeetSettings,
                SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);
        }

        if (egm.IsInstalled && egm.HasServerExecutable)
        {
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.Ready,
                EngineTitle: EgMModelCatalog.DisplayName,
                SettingsDetailText: Loc.T("Summarizes meetings on this PC with EG-M."),
                DetailExplanation: string.Empty,
                SettingsActionText: string.Empty,
                SettingsTarget: MeetingSummarySettingsTarget.None);
        }

        if (egm.IsInstalled)
        {
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.SelectedNeedsSetup,
                EngineTitle: EgMModelCatalog.DisplayName,
                SettingsDetailText: Loc.T("EG-M model files are installed, but the local summary runtime was not found."),
                DetailExplanation: Loc.T("EG-M model files are present on this PC, but the local summary runtime is missing. Reinstall EnviousWispr or choose another summary engine in EnviousMeet settings."),
                SettingsActionText: enMeetSettings,
                SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);
        }

        if (egm.DeliveryStage == SpeechModelDelivery.Failed)
        {
            var detail = !string.IsNullOrWhiteSpace(egm.StatusDetail)
                ? egm.StatusDetail!
                : Loc.T("EG-M download failed. Retry below or choose another summary engine.");
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.SelectedNeedsSetup,
                EngineTitle: EgMModelCatalog.DisplayName,
                SettingsDetailText: detail,
                DetailExplanation: Loc.T("EG-M could not finish downloading. Open EnviousMeet settings to retry or choose another summary engine."),
                SettingsActionText: enMeetSettings,
                SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);
        }

        if (egm.DeliveryStage == SpeechModelDelivery.Cancelled)
        {
            var detail = !string.IsNullOrWhiteSpace(egm.StatusDetail)
                ? egm.StatusDetail!
                : Loc.T("Download cancelled. Download EG-M (~6.1 GB) to summarize meetings locally on this PC.");
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.SelectedNeedsSetup,
                EngineTitle: EgMModelCatalog.DisplayName,
                SettingsDetailText: detail,
                DetailExplanation: Loc.T("Download EG-M in EnviousMeet settings to write local summaries."),
                SettingsActionText: enMeetSettings,
                SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);
        }

        if (egm.DeliveryStage == SpeechModelDelivery.CannotDownload || !egm.HasBundledManifest)
        {
            var detail = !string.IsNullOrWhiteSpace(egm.StatusDetail)
                ? egm.StatusDetail!
                : Loc.T("EG-M cannot be downloaded in this build. Choose another summary engine.");
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.SelectedNeedsSetup,
                EngineTitle: EgMModelCatalog.DisplayName,
                SettingsDetailText: detail,
                DetailExplanation: Loc.T("EG-M is not available in this build. Choose another AI Summary provider in EnviousMeet settings."),
                SettingsActionText: enMeetSettings,
                SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);
        }

        var missingDetail = !string.IsNullOrWhiteSpace(egm.StatusDetail)
            ? egm.StatusDetail!
            : Loc.T("Download EG-M (~6.1 GB) to summarize meetings locally on this PC.");
        return new ProviderReadinessEvaluation(
            State: MeetingSummaryCardState.SelectedNeedsSetup,
            EngineTitle: EgMModelCatalog.DisplayName,
            SettingsDetailText: missingDetail,
            DetailExplanation: Loc.T("Download EG-M in EnviousMeet settings to write local summaries."),
            SettingsActionText: enMeetSettings,
            SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);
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
                DetailExplanation: string.Empty,
                SettingsActionText: string.Empty,
                SettingsTarget: MeetingSummarySettingsTarget.None);
        }

        var block = context.ChatGptSession?.Block;
        var explanation = block switch
        {
            ChatGptPlanBlock.LimitReached =>
                Loc.T("Your ChatGPT plan reached its usage limit. Switch to an API key in AI Polish settings or choose another provider."),
            ChatGptPlanBlock.NotEligible =>
                Loc.T("Your ChatGPT plan cannot be used for summaries. Switch to an API key in AI Polish settings or choose another provider."),
            ChatGptPlanBlock.PlanUseDisabled =>
                Loc.T("Turn on ChatGPT plan use in AI Polish settings to write summaries."),
            _ when context.ChatGptSession?.Status == ChatGptSessionStatus.SignedOutByServer =>
                Loc.T("Sign in with ChatGPT again in AI Polish settings to write summaries."),
            _ => Loc.T("Sign in with ChatGPT in AI Polish settings to write summaries."),
        };

        return new ProviderReadinessEvaluation(
            State: MeetingSummaryCardState.SelectedNeedsSetup,
            EngineTitle: "OpenAI",
            SettingsDetailText: explanation,
            DetailExplanation: explanation,
            SettingsActionText: Loc.T("AI Polish settings"),
            SettingsTarget: MeetingSummarySettingsTarget.AiPolishSettings);
    }

    private static ProviderReadinessEvaluation EvaluateApiKeyCloudSummaryProvider(
        MeetingSummaryReadinessContext context)
    {
        var catalogTitle = MeetingSummaryEngineCatalog.Find(context.SummaryProvider)!.Name;
        var shortName = PolishProviderCopy.DisplayName(context.SummaryProvider);

        if (!context.HasCloudCredential)
        {
            var missingDetail = Loc.Format("Add an API key for {0} to write summaries.", shortName);
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.SelectedNeedsSetup,
                EngineTitle: catalogTitle,
                SettingsDetailText: missingDetail,
                DetailExplanation: missingDetail,
                SettingsActionText: Loc.T("EnviousMeet settings"),
                SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);
        }

        if (context.IsCloudKeyRejected)
        {
            var rejectedDetail = Loc.Format("Replace your rejected {0} API key to write summaries.", shortName);
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.SelectedNeedsSetup,
                EngineTitle: catalogTitle,
                SettingsDetailText: rejectedDetail,
                DetailExplanation: rejectedDetail,
                SettingsActionText: Loc.T("EnviousMeet settings"),
                SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);
        }

        return new ProviderReadinessEvaluation(
            State: MeetingSummaryCardState.Ready,
            EngineTitle: catalogTitle,
            SettingsDetailText: FormatModelSummary(context.SummaryModelId, context.SummaryProvider, isChatGptPlan: false),
            DetailExplanation: string.Empty,
            SettingsActionText: string.Empty,
            SettingsTarget: MeetingSummarySettingsTarget.None);
    }

    private static ProviderReadinessEvaluation EvaluateOllamaSummaryProvider(
        MeetingSummaryReadinessContext context)
    {
        const string engineTitle = "Ollama";

        if (!context.IsOllamaEndpointValid)
        {
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.SelectedNeedsSetup,
                EngineTitle: engineTitle,
                SettingsDetailText: Loc.T("Enter a valid local Ollama endpoint URL."),
                DetailExplanation: Loc.T("Enter a valid local Ollama endpoint in EnviousMeet settings."),
                SettingsActionText: Loc.T("EnviousMeet settings"),
                SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);
        }

        if (string.IsNullOrWhiteSpace(context.SummaryModelId))
        {
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.SelectedNeedsSetup,
                EngineTitle: engineTitle,
                SettingsDetailText: Loc.T("Choose an Ollama model to write summaries."),
                DetailExplanation: Loc.T("Choose an Ollama model in EnviousMeet settings to write summaries."),
                SettingsActionText: Loc.T("EnviousMeet settings"),
                SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);
        }

        if (IsSmallDictationOnlyModel(context.SummaryModelId))
        {
            return new ProviderReadinessEvaluation(
                State: MeetingSummaryCardState.SelectedNeedsSetup,
                EngineTitle: engineTitle,
                SettingsDetailText: Loc.T("This model is too small to summarize meetings. Choose another model."),
                DetailExplanation: Loc.T("The selected Ollama model is too small to summarize meetings. Choose another model in EnviousMeet settings."),
                SettingsActionText: Loc.T("EnviousMeet settings"),
                SettingsTarget: MeetingSummarySettingsTarget.MeetingsSummarySettings);
        }

        return new ProviderReadinessEvaluation(
            State: MeetingSummaryCardState.Ready,
            EngineTitle: engineTitle,
            SettingsDetailText: Loc.Format("Model: {0}. Local models stay on this PC; hosted models send the transcript, your notes and meeting details to Ollama's servers.", context.SummaryModelId.Trim()),
            DetailExplanation: string.Empty,
            SettingsActionText: string.Empty,
            SettingsTarget: MeetingSummarySettingsTarget.None);
    }

    private static string FormatModelSummary(string? modelId, PolishProvider provider, bool isChatGptPlan)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return isChatGptPlan
                ? Loc.T("Using your ChatGPT plan with the default OpenAI model.")
                : Loc.T("Using the default cloud model.");
        }

        var formatted = CloudModelDisplayNames.Format(modelId.Trim(), provider);
        return isChatGptPlan
            ? Loc.Format("Using your ChatGPT plan ({0}).", formatted)
            : Loc.Format("Model: {0}", formatted);
    }

    /// <summary>EG-1 and S1-mini clean up dictations and cannot write a summary, so the page never offers them.</summary>
    public static bool IsSmallDictationOnlyModel(string modelId)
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
        string DetailExplanation,
        string SettingsActionText,
        MeetingSummarySettingsTarget SettingsTarget);
}

/// <summary>Presentation model for the EG-M download and install block inside EnviousMeet Summaries.</summary>
public sealed record MeetingEgMCardModel(
    string Title,
    string Subtitle,
    string SpecsText,
    string StatusText,
    string StatusDetail,
    string ChipStyleKey,
    string ChipTextStyleKey,
    bool IsReady,
    bool IsInstalled,
    bool IsRamSupported,
    bool IsBlockedByMemory,
    bool ShowDownloadButton,
    string DownloadButtonText,
    bool DownloadButtonEnabled,
    string DownloadButtonAccessibleName,
    bool ShowProgress,
    double DownloadPercent,
    string ProgressText,
    bool ShowCancelButton,
    string CancelButtonText,
    string CancelButtonAccessibleName,
    bool ShowRemoveButton,
    string RemoveButtonText,
    bool RemoveButtonEnabled,
    string RemoveButtonAccessibleName,
    string AutomationName);

/// <summary>Confirmation dialog copy shown before removing downloaded EG-M model files.</summary>
public sealed record MeetingEgMRemovalConfirmation(
    string Title,
    string Message,
    string ConfirmButtonText,
    string CancelButtonText);

/// <summary>Pure presentation builder for the EG-M download/install card inside EnviousMeet Summaries.</summary>
public static class MeetingEgMCardPresentation
{
    public const string DefaultBundleSizeLabel = "~6.1 GB";

    public static string FormatBundleSize(string? bundleSizeText) =>
        SizeText.Shown(
            string.IsNullOrWhiteSpace(bundleSizeText) ? DefaultBundleSizeLabel : bundleSizeText.Trim(),
            Loc.Language);

    public static MeetingEgMRemovalConfirmation DescribeRemovalDialog(string? bundleSizeText = null) =>
        new(
            Title: Loc.Format("Remove {0}?", EgMModelCatalog.DisplayName),
            Message: Loc.Format(
                "Removing EG-M deletes its local model files ({0}) from this PC. You can download it again anytime.",
                FormatBundleSize(bundleSizeText)),
            ConfirmButtonText: Loc.T("Remove model"),
            CancelButtonText: Loc.T("Keep model"));

    public static MeetingEgMCardModel Describe(
        EgMModelState? state,
        bool otherDownloadInFlight = false,
        bool isRemoving = false)
    {
        var effective = state ?? new EgMModelState(
            IsInstalled: false,
            CanRemove: false,
            HasBundledManifest: true,
            HasServerExecutable: false,
            IsRamSupported: true,
            InstalledRamGb: EgMModelCatalog.MinimumMemoryGb,
            DeliveryStage: SpeechModelDelivery.Missing);

        var bundleSize = FormatBundleSize(effective.BundleSizeText);
        var title = EgMModelCatalog.DisplayName;
        var subtitle = Loc.T("Built-in local meeting summary model");
        var versionTag = string.IsNullOrWhiteSpace(effective.InstalledVersion)
            ? null
            : effective.InstalledVersion.StartsWith("v", StringComparison.OrdinalIgnoreCase)
                ? effective.InstalledVersion.Trim()
                : $"v{effective.InstalledVersion.Trim()}";
        var specsPrefix = versionTag is not null ? $"{versionTag} \u00B7 {bundleSize}" : bundleSize;
        var specsText = effective.IsInstalled
            ? Loc.Format("{0} · Runs offline on this PC", specsPrefix)
            : Loc.Format("{0} download · Runs offline on this PC", bundleSize);

        var downloadAccessibleName = Loc.T("Download EG-M model");
        var cancelText = Loc.T("Cancel");
        var cancelAccessibleName = Loc.T("Cancel EG-M download");
        var removeText = Loc.T("Remove");
        var removeAccessibleName = Loc.T("Remove EG-M model");

        string statusText;
        string statusDetail;
        string chipStyleKey;
        string chipTextStyleKey;
        bool isReady = false;
        bool isBlockedByMemory = !effective.IsRamSupported;
        bool showDownload = false;
        string downloadButtonText = string.Empty;
        bool downloadEnabled = false;
        bool showProgress = false;
        double downloadPercent = 0;
        string progressText = string.Empty;
        bool showCancel = false;
        bool showRemove = false;
        bool removeEnabled = false;

        if (isRemoving)
        {
            statusText = Loc.T("Removing...");
            statusDetail = Loc.T("Removing EG-M model files from this PC.");
            chipStyleKey = "BrandNeutralChipStyle";
            chipTextStyleKey = "BrandNeutralChipTextStyle";
        }
        else if (!effective.IsRamSupported)
        {
            statusText = Loc.T("Requires 16 GB memory");
            statusDetail = effective.InstalledRamGb > 0
                ? Loc.Format(
                    "This PC has {0} of memory. EG-M requires 16 GB memory to run locally.",
                    SizeText.Measured(effective.InstalledRamGb, "0.#", "GB", Loc.Language))
                : Loc.T("Requires 16 GB memory on this PC. Choose another summary engine.");
            chipStyleKey = "BrandWarningChipStyle";
            chipTextStyleKey = "BrandWarningChipTextStyle";
            showDownload = !effective.IsInstalled;
            downloadButtonText = Loc.Format("Download ({0})", bundleSize);
            downloadEnabled = false;
            showRemove = effective.IsInstalled && effective.CanRemove;
            removeEnabled = showRemove && !otherDownloadInFlight;
        }
        else if (effective.DeliveryStage == SpeechModelDelivery.Downloading)
        {
            var hasPercent = effective.DownloadPercent is not null;
            downloadPercent = hasPercent ? Math.Clamp(effective.DownloadPercent!.Value, 0d, 100d) : 0d;
            var roundedPercent = (int)Math.Round(downloadPercent, MidpointRounding.AwayFromZero);
            progressText = hasPercent ? Loc.Format("{0}%", roundedPercent) : string.Empty;
            statusText = hasPercent ? Loc.Format("Downloading ({0}%)", roundedPercent) : Loc.T("Downloading...");
            statusDetail = !string.IsNullOrWhiteSpace(effective.StatusDetail)
                ? effective.StatusDetail!
                : Loc.Format("Downloading EG-M ({0}) to this PC.", bundleSize);
            chipStyleKey = "BrandAccentChipStyle";
            chipTextStyleKey = "BrandAccentChipTextStyle";
            showProgress = hasPercent;
            showCancel = true;
        }
        else if (effective.DeliveryStage == SpeechModelDelivery.Activating)
        {
            statusText = Loc.T("Activating...");
            statusDetail = !string.IsNullOrWhiteSpace(effective.StatusDetail)
                ? effective.StatusDetail!
                : Loc.T("Verifying EG-M files on this PC.");
            chipStyleKey = "BrandAccentChipStyle";
            chipTextStyleKey = "BrandAccentChipTextStyle";
        }
        else if (effective.DeliveryStage == SpeechModelDelivery.Failed)
        {
            statusText = Loc.T("Download failed");
            statusDetail = !string.IsNullOrWhiteSpace(effective.StatusDetail)
                ? effective.StatusDetail!
                : Loc.T("EG-M download failed. Check your connection and disk space, then try again.");
            chipStyleKey = "BrandErrorChipStyle";
            chipTextStyleKey = "BrandErrorChipTextStyle";
            showDownload = !effective.IsInstalled && effective.HasBundledManifest;
            downloadButtonText = Loc.T("Retry download");
            downloadEnabled = showDownload && !otherDownloadInFlight;
            showRemove = effective.IsInstalled && effective.CanRemove;
            removeEnabled = showRemove && !otherDownloadInFlight;
        }
        else if (effective.IsInstalled && effective.HasServerExecutable)
        {
            isReady = true;
            statusText = Loc.T("Installed · Ready");
            statusDetail = Loc.T("Summarizes meetings on this PC with EG-M.");
            chipStyleKey = "BrandSuccessChipStyle";
            chipTextStyleKey = "BrandSuccessChipTextStyle";
            showRemove = effective.CanRemove;
            removeEnabled = showRemove && !otherDownloadInFlight;
        }
        else if (effective.IsInstalled)
        {
            statusText = Loc.T("Needs setup");
            statusDetail = Loc.T("EG-M model files are installed, but the local summary runtime was not found.");
            chipStyleKey = "BrandWarningChipStyle";
            chipTextStyleKey = "BrandWarningChipTextStyle";
            showRemove = effective.CanRemove;
            removeEnabled = showRemove && !otherDownloadInFlight;
        }
        else if (effective.DeliveryStage == SpeechModelDelivery.Cancelled)
        {
            statusText = Loc.T("Download cancelled");
            statusDetail = !string.IsNullOrWhiteSpace(effective.StatusDetail)
                ? effective.StatusDetail!
                : Loc.T("Download cancelled. Download EG-M (~6.1 GB) to summarize meetings locally on this PC.");
            chipStyleKey = "BrandWarningChipStyle";
            chipTextStyleKey = "BrandWarningChipTextStyle";
            showDownload = effective.HasBundledManifest;
            downloadButtonText = Loc.T("Retry download");
            downloadEnabled = showDownload && !otherDownloadInFlight;
        }
        else if (effective.DeliveryStage == SpeechModelDelivery.CannotDownload || !effective.HasBundledManifest)
        {
            statusText = Loc.T("Not available yet");
            statusDetail = !string.IsNullOrWhiteSpace(effective.StatusDetail)
                ? effective.StatusDetail!
                : Loc.T("EG-M cannot be downloaded in this build. Choose another summary engine.");
            chipStyleKey = "BrandNeutralChipStyle";
            chipTextStyleKey = "BrandNeutralChipTextStyle";
        }
        else
        {
            statusText = Loc.T("Not installed");
            statusDetail = !string.IsNullOrWhiteSpace(effective.StatusDetail)
                ? effective.StatusDetail!
                : Loc.T("Download EG-M (~6.1 GB) to summarize meetings locally on this PC.");
            chipStyleKey = "BrandNeutralChipStyle";
            chipTextStyleKey = "BrandNeutralChipTextStyle";
            showDownload = true;
            downloadButtonText = Loc.Format("Download ({0})", bundleSize);
            downloadEnabled = !otherDownloadInFlight;
        }

        var automationName = $"{title}. {subtitle}. {statusText}. {statusDetail}";

        return new MeetingEgMCardModel(
            Title: title,
            Subtitle: subtitle,
            SpecsText: specsText,
            StatusText: statusText,
            StatusDetail: statusDetail,
            ChipStyleKey: chipStyleKey,
            ChipTextStyleKey: chipTextStyleKey,
            IsReady: isReady,
            IsInstalled: effective.IsInstalled,
            IsRamSupported: effective.IsRamSupported,
            IsBlockedByMemory: isBlockedByMemory,
            ShowDownloadButton: showDownload,
            DownloadButtonText: downloadButtonText,
            DownloadButtonEnabled: downloadEnabled,
            DownloadButtonAccessibleName: downloadAccessibleName,
            ShowProgress: showProgress,
            DownloadPercent: downloadPercent,
            ProgressText: progressText,
            ShowCancelButton: showCancel,
            CancelButtonText: cancelText,
            CancelButtonAccessibleName: cancelAccessibleName,
            ShowRemoveButton: showRemove,
            RemoveButtonText: removeText,
            RemoveButtonEnabled: removeEnabled,
            RemoveButtonAccessibleName: removeAccessibleName,
            AutomationName: automationName);
    }
}
