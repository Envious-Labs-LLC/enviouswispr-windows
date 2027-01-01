using System.Collections.Concurrent;
using System.Security;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>Why a settings change was not kept, in the terms the window answers in.</summary>
/// <remarks>
/// THREE CAUSES, THREE ANSWERS, AND FOLDING THEM COST THE MOST USEFUL ONE. The store reports invalid
/// settings as an ArgumentException; collapsing that into "storage is unavailable" tells somebody
/// their disk is broken when a value they typed is out of range, which sends them looking in exactly
/// the wrong place. And THE APP CLOSING IS NOT A STORAGE FAILURE: a click that lands as the window
/// is going away is refused on purpose, and telling somebody their settings storage broke as they
/// quit is both alarming and untrue - so that case has a name of its own, and the window says nothing.
/// </remarks>
public enum SettingsSaveRefusal
{
    /// <summary>The window is closing and the writer has stopped taking changes. Not an error.</summary>
    Closing,

    /// <summary>One or more values are invalid; the previous settings remain active.</summary>
    InvalidValues,

    /// <summary>Windows refused the write; the previous settings remain active.</summary>
    StorageBlocked,

    /// <summary>The store could not be written for some other reason; the previous settings remain active.</summary>
    StorageUnavailable,
}

/// <summary>The sentence a dialog shows when a settings change was refused, one per cause.</summary>
/// <remarks>
/// <para>
/// THE CAUSE IS SAID, NOT GUESSED AT. The two refusals a person acts on differently stay apart - a
/// value they typed is out of range, versus Windows refusing the write - and both say the previous
/// settings are still active, because they are.
/// </para>
/// <para>
/// <see cref="SettingsSaveRefusal.Closing"/> IS NOT ANSWERED HERE AND CANNOT BE. It is a click that
/// landed as the window went away, which is not a failure, so both callers check for it first and
/// show nothing. This mapper has no case for it and would fall through to the unavailable sentence,
/// so the silence belongs to the caller and a future caller has to keep that check.
/// </para>
/// <para>
/// A null refusal, or any refusal with no sentence of its own, reads as storage being unavailable
/// rather than throwing, because such a case must still leave the person with a true answer and
/// their settings intact.
/// </para>
/// </remarks>
public static class SettingsSaveRefusalCopy
{
    /// <summary>What the dialog says, in the terms the window answers in.</summary>
    public static string Describe(SettingsSaveRefusal? refusal) => refusal switch
    {
        SettingsSaveRefusal.InvalidValues =>
            Loc.T("Settings were not saved. One or more values are invalid or the limit was reached. Your previous settings remain active."),
        SettingsSaveRefusal.StorageBlocked =>
            Loc.T("Windows blocked settings storage. Your previous settings remain active."),
        _ => Loc.T("Settings storage is unavailable. Your previous settings remain active."),
    };
}

/// <summary>How a settings change went.</summary>
/// <param name="Refusal">Why it was not kept, or null when it was.</param>
/// <param name="Failure">The exception behind a refusal, for the log.</param>
public readonly record struct SettingsSaveResult(SettingsSaveRefusal? Refusal, Exception? Failure)
{
    public bool Saved => Refusal is null;

    public static SettingsSaveResult Kept => new(null, null);
}

/// <summary>How a settings change went, with what it worked out while it held the gate.</summary>
public readonly record struct SettingsSaveResult<T>(SettingsSaveRefusal? Refusal, Exception? Failure, T Value)
{
    public bool Saved => Refusal is null;
}

/// <summary>The Appearance page's choices, read off the controls on the UI thread before any wait.</summary>
/// <remarks>
/// A SNAPSHOT, NOT A CLOSURE OVER THE CONTROLS. The change is applied inside the writer's gate, after
/// a wait of unknown length on another save; a function that read the radio buttons at that moment
/// would read them off the wrong thread. The three values are captured now and applied later.
/// </remarks>
public readonly record struct AppearanceChoices(
    AppTheme Theme,
    OverlayPillPosition OverlayPosition,
    RecordingPillDesign PillDesignWithoutWords);

/// <summary>
/// The General page as its Save button reads it, on the UI thread, before any wait: every control's
/// value, raw - text as typed, choices as their index, numbers as the field holds them (NaN when
/// empty). What each means is the presenter's to decide.
/// </summary>
/// <remarks>
/// VALUES, NOT A TRANSFORMATION. The window used to read its controls and build the whole
/// preferences record itself - the parse of three shortcuts, the clash check between them, the
/// clamps that turn an index into an engine or a language, the defaults an empty field means, the
/// retention bounds, whether telemetry may be shared at all, and which fields a Save replaces. None
/// of that needs a window; all of it needed proving, and a WinUI handler cannot be run under a test.
/// The window reads the controls into this and gets back what to do; the meaning lives with the
/// presenter, where SettingsPresenterTests can reach it. A choice with nothing selected comes across
/// as -1 (a null pairing), and what that means - the first, safe option: Parakeet, None, System, Top,
/// the whisper tick - is decided here too.
/// </remarks>
public sealed record GeneralSettingsInput(
    string RecordingShortcut,
    string CancelShortcut,
    string QuickAddShortcut,
    int FinalEngineIndex,
    bool WordCorrection,
    bool FillerRemoval,
    bool EmojiFormatter,
    bool SpokenPunctuation,
    string? WhisperLanguage,
    int EnglishSpellingIndex,
    int RecordingModeIndex,
    bool EscapeRecovery,
    bool AutoStop,
    double AutoStopSeconds,
    int PolishProviderIndex,
    string PolishModel,
    string OllamaEndpoint,
    bool HistoryEnabled,
    double HistoryRetentionDays,
    int ThemeIndex,
    bool LivePreview,
    int OverlayPositionIndex,
    bool LevelRailPill,
    bool PlayRecordingSounds,
    RecordingSoundPairing? RecordingSoundPairing,
    bool CopyInsteadOfPaste,
    bool LocalDiagnostics,
    double DiagnosticRetentionDays,
    bool ShareTelemetry,
    bool TelemetryAvailable,
    string PasteLastShortcut,
    string CopyLastShortcut,
    bool CasualMode = false,
    int LivePreviewEngineIndex = 0,
    bool SendCrashReports = true,
    string? EgOneModelId = null,
    int PolishUnloadPolicyIndex = 0,
    bool ReturnToStartWindow = true,
    bool LearnFromEdits = true,
    bool FixLearnedWords = true,
    bool SmartInsertionEnabled = true,
    bool ScreenAwarenessEnabled = true,
    int WarmMicrophonePolicyIndex = (int)MicrophoneWarmPolicy.Seconds30,
    bool SilentMicWarningsEnabled = true,
    int OtherAudioBehaviorIndex = (int)OtherAudioBehavior.Off,
    bool OpenAiFasterPolish = false,
    bool AnthropicFasterPolish = false,
    IReadOnlyDictionary<string, string>? SpokenPunctuationStartWords = null,
    bool EnglishPeriodWordEnabled = true,
    string RecordUnpolishedShortcut = "",
    string RecordTranslateShortcut = "",
    string TranslationTargetLanguage = EnviousWispr.Core.Dictation.TranslationTargetCatalog.DefaultCode,
    OpenAiAuthMode? OpenAiAuthMode = null,
    int RemoteDesktopPasteModeIndex = (int)RemoteDesktopPasteMode.Off,
    bool ExcludeDictationsFromClipboardHistory = true,
    bool ShowTrayUpdateAlert = true,
    bool ShowBluetoothTips = true,
    bool InstallUpdatesAutomatically = true,
    EnviousWispr.Core.Polish.S1ControlSettings? S1Control = null);

/// <summary>Which shortcut field a General save found wanting, for the window to put the focus in.</summary>
public enum GeneralShortcutField
{
    None,
    Recording,
    Cancel,
    QuickAdd,
    PasteLast,
    CopyLast,
    RecordUnpolished,
    RecordTranslate,
}

/// <summary>How a General save went.</summary>
public enum GeneralSaveStatus
{
    /// <summary>Every value was stored; the theme returned is the one now in force.</summary>
    Saved,

    /// <summary>A shortcut could not be read; the field named keeps what was stored, the rest was saved.</summary>
    InvalidShortcut,

    /// <summary>Two shortcuts are the same gesture, or Windows owns one; those keep what was stored.</summary>
    OverlappingShortcuts,

    /// <summary>The values were sound and the store refused or failed; the previous settings remain active.</summary>
    NotSaved,
}

/// <summary>What a General save established, in the terms the window answers in.</summary>
/// <param name="Status">Saved, or why not.</param>
/// <param name="InvalidField">The shortcut field to focus, when a shortcut could not be read.</param>
/// <param name="Overlap">The clashes, described, when shortcuts overlap.</param>
/// <param name="Theme">The theme to apply now, when the store kept the values.</param>
/// <param name="Save">The store's answer.</param>
public sealed record GeneralSaveOutcome(
    GeneralSaveStatus Status,
    GeneralShortcutField InvalidField = GeneralShortcutField.None,
    string? Overlap = null,
    AppTheme? Theme = null,
    SettingsSaveResult? Save = null)
{
    public bool Saved => Status == GeneralSaveStatus.Saved;

    /// <summary>What the Save button tells the person: which choices apply now and which on the next launch.</summary>
    public const string SavedTitle = "Settings saved";

    public const string SavedMessage =
        "Theme, Live Preview, pill design, pill position, recording sounds, and local data choices apply now. "
        + "Engine, microphone, shortcut, and polish changes apply safely on the next launch.";

    public static string InvalidShortcutTitle => Loc.T("Shortcut needs attention");

    public static string InvalidShortcutMessage => Loc.T("Use supported keys such as F8, Escape, or Ctrl+Alt+W.");

    public static string OverlappingShortcutsTitle => Loc.T("Shortcuts overlap");
}

/// <summary>The decisions the settings window makes about writing, without the window.</summary>
/// <remarks>
/// ONE AT A TIME, AND EACH CHANGE DERIVED FROM WHAT IS ACTUALLY STORED. Every writer in the window
/// built its record first and saved second, so two of them overlapping wrote two different
/// whole-settings snapshots and whichever finished last won - silently discarding the other person's
/// change. The fix is to derive inside the gate, not to pass a record across it, and the gate is
/// <see cref="SerialSettingsWriter"/>, which this owns for the life of the window.
///
/// THIS IS THE HEADLESS HALF. What the window keeps is reading its controls, drawing the outcome and
/// applying a theme; what moves here is the transaction, the classification of a failure into the
/// answer the window gives, and the rule that an Appearance click writes three fields and no more.
/// Two windows would each have one of these; nothing here is shared between instances.
/// </remarks>
public sealed class SettingsPresenter : IDisposable
{
    private readonly SerialSettingsWriter _writer;

    public SettingsPresenter(ISettingsStore store, AppSettings current)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(current);
        _writer = new SerialSettingsWriter(store, current);
    }

    /// <summary>The settings as last successfully written.</summary>
    public AppSettings Current => _writer.Current;

    /// <summary>Applies a change to the stored settings and says how it went.</summary>
    /// <remarks>
    /// A TRANSFORM, NOT A RECORD. A record built before the gate is stale by the time the gate opens,
    /// and writing it back discards whatever ran in between - a profile import preserves
    /// machine-local choices and app state, so even the "replace everything" callers are partial
    /// changes like every other.
    /// </remarks>
    public async Task<SettingsSaveResult> SaveAsync(Func<AppSettings, AppSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var failure = await _writer.UpdateAsync(change).ConfigureAwait(false);
        return failure is null ? SettingsSaveResult.Kept : new SettingsSaveResult(Classify(failure), failure);
    }

    /// <summary>Applies a change that also has something to say about what it did.</summary>
    /// <remarks>
    /// AN IMPORT DECIDES WHAT TO ADD BY LOOKING AT WHAT IS ALREADY THERE, so that decision is a
    /// question about the CURRENT words and has to be answered inside the gate. Answered outside, the
    /// plan describes a list that may have changed - and saving its result then overwrites whatever
    /// changed it. The value comes back so the message describes what was actually stored.
    /// </remarks>
    public async Task<SettingsSaveResult<T>> SaveAsync<T>(Func<AppSettings, (AppSettings Settings, T Value)> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var outcome = await _writer.UpdateAsync(change).ConfigureAwait(false);
        return outcome.Failure is null
            ? new SettingsSaveResult<T>(null, null, outcome.Value)
            : new SettingsSaveResult<T>(Classify(outcome.Failure), outcome.Failure, outcome.Value);
    }

    /// <summary>Writes the Appearance choices, and nothing else.</summary>
    /// <remarks>
    /// ONLY THESE THREE FIELDS, DELIBERATELY. The Save button builds a whole settings object out of
    /// every control in the window, which is right for a button the user pressed and wrong for a side
    /// effect of clicking a theme card: it would commit half-finished edits sitting on other pages
    /// that the user has not chosen to save yet. Derived inside the gate, so a click that overlaps
    /// another writer builds on what is actually stored rather than on a snapshot taken before the
    /// wait - and a change to any other field that landed meanwhile survives.
    ///
    /// The pill's look joined the Appearance page and had to join this write: Appearance is the one
    /// settings page with no Save button, so a card that only the Save button reads is a card that
    /// does nothing.
    /// </remarks>
    public Task<SettingsSaveResult> SaveAppearanceAsync(AppearanceChoices choices) =>
        SaveAsync(current => current with
        {
            Preferences = current.Preferences with
            {
                Theme = choices.Theme,
                OverlayPosition = choices.OverlayPosition,
                PillDesignWithoutWords = choices.PillDesignWithoutWords,
            },
        });

    /// <summary>Writes the recording pill style choice and its coupled Live Preview toggle atomically.</summary>
    public Task<SettingsSaveResult> SaveRecordingPillSelectionAsync(
        bool livePreviewEnabled,
        RecordingPillDesign pillDesignWithoutWords) =>
        SaveAsync(current => current with
        {
            Preferences = current.Preferences with
            {
                LivePreviewEnabled = livePreviewEnabled,
                PillDesignWithoutWords = pillDesignWithoutWords == RecordingPillDesign.LevelRail
                    ? RecordingPillDesign.LevelRail
                    : RecordingPillDesign.Classic,
            },
        });

    /// <summary>The General page's Save: every value the page holds, checked, normalised and stored as one change.</summary>
    /// <remarks>
    /// THE REPLACEMENT SCOPE IS EXACTLY TWO FIELDS OF THE STORED SETTINGS: the preferences and the
    /// observability choices. Everything else - the microphone (chosen from the tray, setup or its own
    /// picker, each of which writes it alone), the vocabulary and the rest of the reusable data, the
    /// launch count, onboarding, the release notes seen, the language offers - is whatever is stored
    /// when the gate opens, so a save that waited behind an import or a pinned language keeps what they
    /// wrote. Within the preferences, the pill design with words is always
    /// Reading Well: the page offers no other, and a save must not lose the one it has.
    ///
    /// AN EMPTY NUMBER MEANS THE DEFAULT, NOT ZERO. The auto-stop threshold and the two retentions come
    /// off number boxes that read NaN when cleared; a zero stored there would be clamped up by the
    /// policy anyway, but would show a threshold nobody chose. A CHOICE WITH NOTHING SELECTED MEANS
    /// THE FIRST, SAFE OPTION: an index of -1 becomes Parakeet, None, System or Top, and no sound
    /// pairing becomes the whisper tick - a -1 fed to a clamp would throw or quietly become a
    /// different setting. Telemetry is shared only when the build can share it at all, whatever the
    /// toggle says.
    ///
    /// A SHORTCUT THAT CANNOT BE USED KEEPS WHAT IS STORED, AND HOLDS NOTHING ELSE BACK: one that cannot
    /// be read is named; two that are the same gesture are described - by the same detector the page's
    /// live warning asks, so the warning and the refusal never disagree.
    /// </remarks>
    public async Task<GeneralSaveOutcome> SaveGeneralAsync(GeneralSettingsInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var recording = HotkeyGestureParser.Parse(input.RecordingShortcut);
        var cancel = HotkeyGestureParser.ParseKeyed(input.CancelShortcut);
        var quickAdd = HotkeyGestureParser.ParseKeyed(input.QuickAddShortcut);

        // THE LAST-DICTATION SHORTCUTS MAY BE LEFT EMPTY, and otherwise need an ordinary key (#206).
        var pasteLast = HotkeyGestureParser.ParseOneShot(input.PasteLastShortcut);
        var copyLast = HotkeyGestureParser.ParseOneShot(input.CopyLastShortcut);
        var recordUnpolished = HotkeyGestureParser.ParseOptional(input.RecordUnpolishedShortcut);
        var recordTranslate = HotkeyGestureParser.ParseOptional(input.RecordTranslateShortcut);
        var unreadable =
            !recording.Succeeded ? GeneralShortcutField.Recording
            : !cancel.Succeeded ? GeneralShortcutField.Cancel
            : !quickAdd.Succeeded ? GeneralShortcutField.QuickAdd
            : !pasteLast.Succeeded ? GeneralShortcutField.PasteLast
            : !copyLast.Succeeded ? GeneralShortcutField.CopyLast
            : !recordUnpolished.Succeeded ? GeneralShortcutField.RecordUnpolished
            : !recordTranslate.Succeeded ? GeneralShortcutField.RecordTranslate
            : GeneralShortcutField.None;

        var clashes = HotkeyConflictDetector.Find(ShortcutRoles(input));
        var blockedSystem = BlockedBySystem(ShortcutRoles(input));
        var putBack = new List<HotkeyConflictDetector.Clash>();
        var status = unreadable != GeneralShortcutField.None ? GeneralSaveStatus.InvalidShortcut
            : clashes.Count > 0 || blockedSystem.Length > 0 ? GeneralSaveStatus.OverlappingShortcuts
            : GeneralSaveStatus.Saved;
        var overlap = status != GeneralSaveStatus.OverlappingShortcuts ? null
            : clashes.Count > 0 ? HotkeyConflictDetector.Describe(clashes)
            : HotkeyConflictDetector.DescribeSystemConflicts(blockedSystem);

        var dictation = new DictationPreferences(
            SpeechModels.All[Math.Clamp(Chosen(input.FinalEngineIndex), 0, SpeechModels.All.Count - 1)].Engine,
            recording.Gesture?.ToString() ?? string.Empty,
            input.WordCorrection,
            input.FillerRemoval,
            input.EmojiFormatter,
            input.SpokenPunctuation,
            LanguageCatalog.NormalizeOrDefault(input.WhisperLanguage),
            (DictationRecordingMode)Math.Clamp(Chosen(input.RecordingModeIndex), 0, 1),
            cancel.Gesture?.ToString() ?? string.Empty,
            input.EscapeRecovery,
            quickAdd.Gesture?.ToString() ?? string.Empty,
            input.AutoStop,
            double.IsNaN(input.AutoStopSeconds) ? DictationPreferences.Default.AutoStopSilenceSeconds : input.AutoStopSeconds,
            (EnglishSpelling)Math.Clamp(Chosen(input.EnglishSpellingIndex), 0, 1),
            pasteLast.Gesture?.ToString() ?? string.Empty,
            copyLast.Gesture?.ToString() ?? string.Empty,
            input.CasualMode,
            input.LearnFromEdits,
            input.FixLearnedWords,
            WarmMicrophonePolicyFromIndex(input.WarmMicrophonePolicyIndex),
            input.SilentMicWarningsEnabled,
            SpokenPunctuationRules.NormalizeStartWordOverrides(input.SpokenPunctuationStartWords),
            input.EnglishPeriodWordEnabled,
            recordUnpolished.Gesture?.ToString() ?? string.Empty,
            recordTranslate.Gesture?.ToString() ?? string.Empty,
            EnviousWispr.Core.Dictation.TranslationTargetCatalog.NormalizeOrDefault(input.TranslationTargetLanguage));
        var polishProvider = PolishProviderFromIndex(Chosen(input.PolishProviderIndex));
        var normalizedEgOneModelId = EnginePolishPresentation.NormalizeOptionalEgOneModelId(input.EgOneModelId);
        if (normalizedEgOneModelId is null &&
            polishProvider == PolishProvider.EgOne &&
            EnginePolishPresentation.IsKnownEgOneModelId(input.PolishModel))
        {
            normalizedEgOneModelId = EnginePolishPresentation.NormalizeEgOneModelId(input.PolishModel);
        }

        var polishModelId = polishProvider == PolishProvider.EgOne && normalizedEgOneModelId is not null
            ? normalizedEgOneModelId
            : polishProvider == PolishProvider.S1Mini
            ? EnviousWispr.Core.Polish.EgOneModelCatalog.S1MiniId
            : NullIfBlank(input.PolishModel);
        var polish = new PolishPreferences(
            polishProvider,
            polishModelId,
            NullIfBlank(input.OllamaEndpoint),
            normalizedEgOneModelId,
            PolishUnloadPolicyFromIndex(Chosen(input.PolishUnloadPolicyIndex)),
            OpenAiFasterPolish: input.OpenAiFasterPolish,
            AnthropicFasterPolish: input.AnthropicFasterPolish);
        var history = new HistoryPreferences(
            input.HistoryEnabled,
            RetentionDays.FromField(input.HistoryRetentionDays, HistoryPreferences.Default.RetentionDays, RetentionDays.HistoryMinimum, RetentionDays.HistoryMaximum));
        var theme = ThemeFromIndex(Chosen(input.ThemeIndex));
        var observability = new ObservabilityPreferences(
            input.LocalDiagnostics,
            RetentionDays.FromField(
                input.DiagnosticRetentionDays,
                ObservabilityPreferences.Default.DiagnosticRetentionDays,
                RetentionDays.DiagnosticMinimum,
                RetentionDays.DiagnosticMaximum),
            input.TelemetryAvailable && input.ShareTelemetry,
            input.SendCrashReports);
        var preferences = new UserPreferences(
            dictation,
            polish,
            history,
            theme,
            input.LivePreview,
            OverlayPositionFromIndex(Chosen(input.OverlayPositionIndex)),
            input.LevelRailPill ? RecordingPillDesign.LevelRail : RecordingPillDesign.Classic,
            RecordingPillDesign.ReadingWell,
            input.PlayRecordingSounds,
            input.RecordingSoundPairing ?? RecordingSoundPairing.WhisperTick,
            input.CopyInsteadOfPaste,
            LivePreviewEngineFromIndex(Chosen(input.LivePreviewEngineIndex)),
            input.ReturnToStartWindow
                ? PasteTargetMode.WhereDictationStarted
                : PasteTargetMode.WhereCursorIsAtRelease,
            SmartInsertionEnabled: input.SmartInsertionEnabled,
            OtherAudioBehavior: OtherAudioBehaviorFromIndex(input.OtherAudioBehaviorIndex),
            RemoteDesktopPasteMode: RemoteDesktopPasteModeFromIndex(input.RemoteDesktopPasteModeIndex),
            ExcludeDictationsFromClipboardHistory: input.ExcludeDictationsFromClipboardHistory,
            ShowTrayUpdateAlert: input.ShowTrayUpdateAlert,
            ShowBluetoothTips: input.ShowBluetoothTips,
            InstallUpdatesAutomatically: input.InstallUpdatesAutomatically,
            ScreenAwarenessEnabled: input.ScreenAwarenessEnabled);

        // THE VALUES WERE READ ON THE UI THREAD AND ARE APPLIED INSIDE THE GATE: the record above is
        // built now, from what was read; the transform below touches the two fields it replaces and
        // nothing else, so whatever else moved while this waited is kept.
        var save = await SaveAsync(current =>
        {
            var stored = current.Preferences.Dictation;
            var readable = preferences.Dictation with
            {
                PushToTalkGesture = recording.Succeeded ? dictation.PushToTalkGesture : stored.PushToTalkGesture,
                CancelGesture = cancel.Succeeded ? dictation.CancelGesture : stored.CancelGesture,
                QuickAddGesture = quickAdd.Succeeded ? dictation.QuickAddGesture : stored.QuickAddGesture,
                PasteLastGesture = pasteLast.Succeeded ? dictation.PasteLastGesture : stored.PasteLastGesture,
                CopyLastGesture = copyLast.Succeeded ? dictation.CopyLastGesture : stored.CopyLastGesture,
                RecordUnpolishedGesture = recordUnpolished.Succeeded
                    ? dictation.RecordUnpolishedGesture
                    : stored.RecordUnpolishedGesture,
                RecordTranslateGesture = recordTranslate.Succeeded
                    ? dictation.RecordTranslateGesture
                    : stored.RecordTranslateGesture,
            };
            return current with
            {
                Preferences = preferences with
                {
                    Dictation = WithoutClashes(readable, stored, putBack),
                    Polish = preferences.Polish with
                    {
                        OpenAiAuthMode = input.OpenAiAuthMode ?? current.Preferences.Polish.OpenAiAuthMode,
                        // Null is a page that never showed S1-mini's three settings, so what is saved stays.
                        S1Control = input.S1Control ?? current.Preferences.Polish.S1Control,
                    },
                    InputChannelByDeviceId = current.Preferences.InputChannelByDeviceId,
                    Meetings = current.Preferences.Meetings,
                    ScreenSkippedApps = current.Preferences.ScreenSkippedApps,
                },
                Observability = observability,
            };
        }).ConfigureAwait(false);
        // Putting one back can collide with another typed one, and the sentence names that one too.
        if (status == GeneralSaveStatus.OverlappingShortcuts && putBack.Except(clashes).Any())
        {
            // A shortcut Windows keeps for itself is still explained beside them.
            overlap = string.Join(
                " ",
                HotkeyConflictDetector.DescribeSystemConflicts(blockedSystem),
                HotkeyConflictDetector.Describe(clashes.Union(putBack).ToArray())).Trim();
        }

        return save.Saved
            ? new GeneralSaveOutcome(status, unreadable, overlap, theme, save)
            : new GeneralSaveOutcome(GeneralSaveStatus.NotSaved, Save: save);
    }

    private static SystemConflict[] BlockedBySystem((string Role, string Text)[] roles) =>
        HotkeyConflictDetector.FindSystemConflicts(roles)
            .Where(conflict => conflict.Severity == SystemShortcutConflictSeverity.Blocked)
            .ToArray();

    /// <summary>The typed shortcuts, with each one that clashes put back to what is stored.</summary>
    /// <remarks>
    /// PUTTING ONE BACK CAN COLLIDE WITH A FRESHLY TYPED ONE, so the check repeats until nothing more
    /// goes back; it ends because each shortcut can go back only once.
    /// </remarks>
    private static DictationPreferences WithoutClashes(
        DictationPreferences typed,
        DictationPreferences stored,
        List<HotkeyConflictDetector.Clash> found)
    {
        while (true)
        {
            var roles = ShortcutRoles(
                typed.PushToTalkGesture,
                typed.CancelGesture,
                typed.QuickAddGesture,
                typed.PasteLastGesture,
                typed.CopyLastGesture,
                typed.RecordUnpolishedGesture,
                typed.RecordTranslateGesture);
            var clashes = HotkeyConflictDetector.Find(roles);
            found.AddRange(clashes);
            var refused = clashes
                .SelectMany(clash => new[] { clash.FirstRole, clash.SecondRole })
                .Concat(BlockedBySystem(roles).Select(conflict => conflict.Role))
                .ToHashSet(StringComparer.Ordinal);
            var next = typed with
            {
                PushToTalkGesture = Back("Recording", typed.PushToTalkGesture, stored.PushToTalkGesture),
                RecordUnpolishedGesture = Back("Record without AI Polish", typed.RecordUnpolishedGesture, stored.RecordUnpolishedGesture),
                RecordTranslateGesture = Back("Record and translate", typed.RecordTranslateGesture, stored.RecordTranslateGesture),
                CancelGesture = Back("Cancel", typed.CancelGesture, stored.CancelGesture),
                QuickAddGesture = Back("Add selected word to Dictionary", typed.QuickAddGesture, stored.QuickAddGesture),
                PasteLastGesture = Back("Paste last dictation", typed.PasteLastGesture, stored.PasteLastGesture),
                CopyLastGesture = Back("Copy last dictation", typed.CopyLastGesture, stored.CopyLastGesture),
            };
            if (next.Equals(typed))
            {
                return typed;
            }

            typed = next;

            string Back(string role, string now, string before) => refused.Contains(role) ? before : now;
        }
    }

    /// <summary>Persists a remembered 0-based input channel index for a specific multi-channel microphone.</summary>
    public Task<SettingsSaveResult> SaveInputChannelAsync(
        string deviceId,
        int channelIndex,
        int channelCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);

        return SaveAsync(current =>
        {
            var updatedChannels = EnviousWispr.Core.Audio.InputChannelSelectionPolicy.WithUpdatedChannel(
                current.Preferences.InputChannelByDeviceId,
                deviceId,
                channelIndex,
                channelCount);
            return current with
            {
                Preferences = current.Preferences with
                {
                    InputChannelByDeviceId = updatedChannels,
                },
            };
        });
    }

    // The switches moved but not yet saved. Which move is which keeps an earlier save from clearing a later one.
    private readonly ConcurrentDictionary<string, (bool On, long Move)> _headsetChoices = new(StringComparer.Ordinal);
    private long _headsetMoves;

    /// <summary>The newest choice for a headset, saved or on its way to being saved.</summary>
    public bool IsFastBluetoothHeadsetOn(string deviceId) =>
        _headsetChoices.TryGetValue(deviceId, out var choice)
            ? choice.On
            : Current.FastBluetoothHeadsets?.ContainsKey(deviceId) == true;

    /// <summary>Switches Fast Bluetooth Mode on or off for one headset.</summary>
    public async Task<SettingsSaveResult> SaveFastBluetoothHeadsetAsync(string deviceId, string name, bool on)
    {
        var choice = (On: on, Move: Interlocked.Increment(ref _headsetMoves));
        _headsetChoices[deviceId] = choice;
        try
        {
            return await SaveAsync(current => current with
            {
                FastBluetoothHeadsets = EnviousWispr.Core.Audio.FastBluetoothHeadsetList.With(
                    current.FastBluetoothHeadsets,
                    deviceId,
                    name,
                    on,
                    AppSettings.MaximumFastBluetoothHeadsets,
                    AppSettings.MaximumHeadsetNameLength),
            }).ConfigureAwait(false);
        }
        finally
        {
            _headsetChoices.TryRemove(new(deviceId, choice));
        }
    }

    /// <summary>Adds or removes one app on the list of apps whose windows are never read.</summary>
    public Task<SettingsSaveResult> SaveScreenSkippedAppAsync(string processName, bool skip)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(processName);

        return SaveAsync(current =>
        {
            var apps = (current.Preferences.ScreenSkippedApps ?? [])
                .Where(app => !string.Equals(app, processName, StringComparison.OrdinalIgnoreCase));
            var updated = (skip ? apps.Append(processName) : apps)
                .Order(StringComparer.OrdinalIgnoreCase)
                .Take(UserPreferences.MaximumScreenSkippedApps)
                .ToArray();
            return current with { Preferences = current.Preferences with { ScreenSkippedApps = updated } };
        });
    }

    /// <summary>The three shortcut fields as the conflict detector reads them; the page's live warning asks with the same roles.</summary>
    public static (string Role, string Text)[] ShortcutRoles(GeneralSettingsInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return ShortcutRoles(
            input.RecordingShortcut,
            input.CancelShortcut,
            input.QuickAddShortcut,
            input.PasteLastShortcut,
            input.CopyLastShortcut,
            input.RecordUnpolishedShortcut,
            input.RecordTranslateShortcut);
    }

    public static (string Role, string Text)[] ShortcutRoles(
        string recording,
        string cancel,
        string quickAdd,
        string pasteLast,
        string copyLast) =>
        ShortcutRoles(recording, cancel, quickAdd, pasteLast, copyLast, string.Empty, string.Empty);

    public static (string Role, string Text)[] ShortcutRoles(
        string recording,
        string cancel,
        string quickAdd,
        string pasteLast,
        string copyLast,
        string recordUnpolished,
        string recordTranslate) =>
    [
        ("Recording", recording),
        ("Record without AI Polish", recordUnpolished),
        ("Record and translate", recordTranslate),
        ("Cancel", cancel),
        ("Add selected word to Dictionary", quickAdd),
        ("Paste last dictation", pasteLast),
        ("Copy last dictation", copyLast),
    ];

    /// <summary>The theme a choice index means; the window applies a theme the moment it is chosen and needs the same map.</summary>
    public static AppTheme ThemeFromIndex(int index) => index switch
    {
        1 => AppTheme.Light,
        2 => AppTheme.Dark,
        _ => AppTheme.System,
    };

    public static int ThemeIndex(AppTheme theme) => theme switch
    {
        AppTheme.Light => 1,
        AppTheme.Dark => 2,
        _ => 0,
    };

    public static OverlayPillPosition OverlayPositionFromIndex(int index) =>
        index == 1 ? OverlayPillPosition.Bottom : OverlayPillPosition.Top;

    public static int OverlayPositionIndex(OverlayPillPosition position) =>
        position == OverlayPillPosition.Bottom ? 1 : 0;

    public static LivePreviewEngineChoice LivePreviewEngineFromIndex(int index) =>
        index == 1 ? LivePreviewEngineChoice.Whisper : LivePreviewEngineChoice.Parakeet;

    public static int LivePreviewEngineIndex(LivePreviewEngineChoice choice) =>
        choice == LivePreviewEngineChoice.Whisper ? 1 : 0;

    public static PolishProvider PolishProviderFromIndex(int index) => index switch
    {
        1 => PolishProvider.EgOne,
        2 => PolishProvider.S1Mini,
        3 => PolishProvider.Ollama,
        4 => PolishProvider.OpenAI,
        5 => PolishProvider.Anthropic,
        6 => PolishProvider.Gemini,
        _ => PolishProvider.None,
    };

    public static int PolishProviderIndex(PolishProvider provider) => provider switch
    {
        PolishProvider.EgOne => 1,
        PolishProvider.S1Mini => 2,
        PolishProvider.Ollama => 3,
        PolishProvider.OpenAI => 4,
        PolishProvider.Anthropic => 5,
        PolishProvider.Gemini => 6,
        _ => 0,
    };

    public static PolishUnloadPolicy PolishUnloadPolicyFromIndex(int index) => index switch
    {
        1 => PolishUnloadPolicy.Immediately,
        2 => PolishUnloadPolicy.TwoMinutes,
        3 => PolishUnloadPolicy.FiveMinutes,
        4 => PolishUnloadPolicy.TenMinutes,
        5 => PolishUnloadPolicy.FifteenMinutes,
        6 => PolishUnloadPolicy.SixtyMinutes,
        _ => PolishUnloadPolicy.Never,
    };

    public static int PolishUnloadPolicyIndex(PolishUnloadPolicy policy) => policy switch
    {
        PolishUnloadPolicy.Immediately => 1,
        PolishUnloadPolicy.TwoMinutes => 2,
        PolishUnloadPolicy.FiveMinutes => 3,
        PolishUnloadPolicy.TenMinutes => 4,
        PolishUnloadPolicy.FifteenMinutes => 5,
        PolishUnloadPolicy.SixtyMinutes => 6,
        _ => 0,
    };

    public static MicrophoneWarmPolicy WarmMicrophonePolicyFromIndex(int index) => index switch
    {
        0 => MicrophoneWarmPolicy.Off,
        1 => MicrophoneWarmPolicy.Seconds10,
        2 => MicrophoneWarmPolicy.Seconds30,
        3 => MicrophoneWarmPolicy.Seconds60,
        4 => MicrophoneWarmPolicy.Always,
        _ => MicrophoneWarmPolicy.Seconds30,
    };

    public static int WarmMicrophonePolicyIndex(MicrophoneWarmPolicy policy) => policy switch
    {
        MicrophoneWarmPolicy.Off => 0,
        MicrophoneWarmPolicy.Seconds10 => 1,
        MicrophoneWarmPolicy.Seconds30 => 2,
        MicrophoneWarmPolicy.Seconds60 => 3,
        MicrophoneWarmPolicy.Always => 4,
        _ => 2,
    };

    public static OtherAudioBehavior OtherAudioBehaviorFromIndex(int index) => index switch
    {
        1 => OtherAudioBehavior.TurnDown,
        2 => OtherAudioBehavior.Mute,
        3 => OtherAudioBehavior.Pause,
        _ => OtherAudioBehavior.Off,
    };

    public static int OtherAudioBehaviorIndex(OtherAudioBehavior behavior) => behavior switch
    {
        OtherAudioBehavior.TurnDown => 1,
        OtherAudioBehavior.Mute => 2,
        OtherAudioBehavior.Pause => 3,
        _ => 0,
    };

    public static RemoteDesktopPasteMode RemoteDesktopPasteModeFromIndex(int index) => index switch
    {
        1 => RemoteDesktopPasteMode.SendCtrlV,
        _ => RemoteDesktopPasteMode.Off,
    };

    public static int RemoteDesktopPasteModeIndex(RemoteDesktopPasteMode mode) => mode switch
    {
        RemoteDesktopPasteMode.SendCtrlV => 1,
        _ => 0,
    };

    private static string? NullIfBlank(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>A choice's index with nothing selected read as the first option.</summary>
    private static int Chosen(int index) => index >= 0 ? index : 0;

    /// <summary>Waits for any settings write to finish, then stops accepting new ones.</summary>
    /// <remarks>
    /// AWAITED AT EXIT, BECAUSE ABANDONING THE WRITER LETS THE PROCESS END MID-WRITE. Synchronous
    /// teardown cannot wait, so it does not try; this is the asynchronous half that can. A change
    /// that arrives afterwards is refused as <see cref="SettingsSaveRefusal.Closing"/>.
    /// </remarks>
    public Task DrainAsync() => _writer.DrainAsync();

    /// <summary>Closes the writer without waiting. Prefer <see cref="DrainAsync"/>; the window's teardown is synchronous and cannot.</summary>
    public void Dispose() => _writer.Dispose();

    /// <summary>The answer the window gives for a failure the writer reported.</summary>
    public static SettingsSaveRefusal Classify(Exception failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        return failure switch
        {
            ObjectDisposedException => SettingsSaveRefusal.Closing,
            ArgumentException => SettingsSaveRefusal.InvalidValues,
            UnauthorizedAccessException or SecurityException => SettingsSaveRefusal.StorageBlocked,
            _ => SettingsSaveRefusal.StorageUnavailable,
        };
    }
}
