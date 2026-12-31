using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Core.Presentation;

/// <summary>Which recording pill the user sees, and therefore how bad the news is.</summary>
public enum DictationOverlayState
{
    /// <summary>The status line still says this; no pill appears.</summary>
    Hidden,
    Recording,
    Processing,
    ColdStart,
    EngineReady,
    ImportStatus,
    Success,

    /// <summary>
    /// The user's setup needs attention. Deliberately NOT an error.
    /// </summary>
    Advisory,

    /// <summary>
    /// The app noticed something it could do better, and is asking.
    /// </summary>
    Suggestion,
    Warning,

    /// <summary>
    /// Something outside the app interrupted a live dictation.
    /// </summary>
    Distress,
    Error,

    /// <summary>
    /// A record press was refused because something else has the session - a file being transcribed.
    /// </summary>
    Busy,

    /// <summary>An Escape Recovery copy is waiting and the pill offers a one-shot Undo button.</summary>
    EscapeRecovery,

    /// <summary>The Self-Learning Dictionary just learned a correction and offers an Undo pill.</summary>
    CorrectionLearned,

    /// <summary>Floating theme-aware awareness card explaining Bluetooth microphone cold starts.</summary>
    BluetoothCard,

    /// <summary>Floating theme-aware card inviting the user to finish AI polish setup.</summary>
    PolishSetupCard,

    /// <summary>Floating theme-aware card explaining remote desktop copy-only default.</summary>
    RemoteDesktopDiscovery,

    /// <summary>Floating theme-aware card asking whether to record a newly detected call.</summary>
    MeetingCallAsk,

    /// <summary>Floating theme-aware card counting down to stop after a detected call ended.</summary>
    MeetingCallEndCountdown,

    /// <summary>A recording started by itself and says so.</summary>
    MeetingCallNote,

    /// <summary>Replaying encrypted interrupted audio from a previous run into History.</summary>
    Recovering,

    /// <summary>Checked paste arrival was not observed; dictated text remains on the clipboard.</summary>
    RetainedPaste,

    /// <summary>The one-time card with the person's word count that asks for a GitHub star.</summary>
    StarCard,
}

/// <summary>Inline notice shown inside an active recording overlay surface.</summary>
public enum RecordingNoticeKind
{
    None,
    ApproachingCap,
    AutoStopUnavailable,
    MicSilentCalm,
    MicSilentStrong,
    MicMuted,
}

/// <summary>Visual variant for rich error capsules that offer a recovery action.</summary>
public enum RichErrorVariant
{
    None,
    PermissionDenied,
    MicNotResponding,
}

/// <summary>What pressing a pill's button asks the app to do.</summary>
/// <remarks>
/// AN INTENT, NOT A DESTINATION. The pill lives in Core and the pages it would send someone to are
/// named in the app, so a page tag here would make the vocabulary of the overlay depend on the
/// spelling of a navigation row. The app owns that translation, and a gate holds it to answering
/// every member.
/// </remarks>
public enum PillActionKind
{
    /// <summary>Show the page where the cleanup provider is chosen and configured.</summary>
    OpenPolishSettings,

    /// <summary>Show the page where the speech engine is chosen and installed.</summary>
    OpenTranscriptionSettings,

    /// <summary>Show the Microphone and Input tab in Dictation Settings.</summary>
    OpenMicrophoneSettings,

    /// <summary>Open Windows Microphone privacy settings to restore mic access.</summary>
    OpenMicrophonePrivacySettings,

    /// <summary>Pin recognition to the language the app keeps hearing.</summary>
    LockDetectedLanguage,

    /// <summary>Show the Transcribe a File page, where the job that has the session can be watched or stopped.</summary>
    OpenFileTranscription,

    /// <summary>Restore the Escape-cancelled dictation straight back into the field it came from.</summary>
    UndoEscapeRecovery,

    /// <summary>Undo an automatically learned correction from the Self-Learning Dictionary pill.</summary>
    UndoLearnedCorrection,

    /// <summary>Discard the pending startup recovery spool rather than saving it to History.</summary>
    DiscardRecovery,

    /// <summary>Open the Clipboard settings section in Settings.</summary>
    OpenClipboardSettings,

    /// <summary>Permanently dismiss the once-per-launch remote desktop discovery card.</summary>
    DismissRemoteDesktopDiscovery,

    /// <summary>Dismiss the active persistent overlay card without opening settings.</summary>
    DismissOverlayCard,

    /// <summary>Start an EnviousMeet recording from a detected call ask prompt.</summary>
    StartDetectedMeeting,

    /// <summary>Dismiss the detected call ask prompt without recording.</summary>
    DismissMeetingCallPrompt,

    /// <summary>Stop and save the active call-detected meeting immediately.</summary>
    StopDetectedMeetingNow,

    /// <summary>Cancel automatic call-end countdown and keep recording manually.</summary>
    KeepDetectedMeetingRecording,

    /// <summary>Show History, where an entry being transcribed again can be watched or stopped.</summary>
    OpenHistory,

    /// <summary>Open the app's GitHub page from the star card.</summary>
    StarOnGitHub,

    /// <summary>Answer the star card with "No thanks".</summary>
    DismissStarCard,
}

/// <summary>The one button a notice may carry.</summary>
/// <param name="Label">What is printed on the button.</param>
/// <param name="Kind">What pressing it asks for.</param>
/// <param name="AccessibilityLabel">
/// What a screen reader says instead, where the printed label is too terse to stand alone.
/// Null means the label speaks for itself.
/// </param>
public sealed record PillAction(string Label, PillActionKind Kind, string? AccessibilityLabel = null)
{
    /// <summary>What a screen reader should read, resolved here so two leaves cannot differ.</summary>
    public string SpokenLabel => AccessibilityLabel ?? Label;
}

/// <summary>
/// One sentence for the user, carrying the pill it is meant to appear on.
/// </summary>
public readonly record struct DictationStatus(
    string Text,
    DictationOverlayState State,
    PillAction? Action = null,
    bool DescribesTranscriptionEngine = false,
    bool IsHandsFree = false,
    string? Subtitle = null,
    RecordingNoticeKind RecordingNotice = RecordingNoticeKind.None,
    RichErrorVariant ErrorVariant = RichErrorVariant.None,
    double? DwellSeconds = null,
    PillAction? SecondaryAction = null,
    bool OnlyOntoEmptyPill = false,
    bool LeavesThePill = false,
    // Drawn only while the pill still shows this line: a later word about the same wait. Ref: #755.
    string? OnlyOver = null,
    // The person's word count on the star card. Ref: #845.
    long Words = 0)
{
    /// <summary>A dictation History did not keep, in the Mac's words. Ref: #627.</summary>
    /// <remarks>
    /// IT ARRIVES LATE, so it never covers what is on the pill: a newer take, a card, or the words
    /// "paste did not land". The reason is the store's own; one it does not name is "a storage error".
    /// </remarks>
    public static DictationStatus HistoryNotSaved(AppErrorCode reason) =>
        Warning(reason switch
        {
            AppErrorCode.LowDiskSpace => Loc.T("Couldn't save to history: disk is full"),
            AppErrorCode.AccessDenied => Loc.T("Couldn't save to history: permission denied"),
            _ => Loc.T("Couldn't save to history: a storage error"),
        }) with { OnlyOntoEmptyPill = true };

    /// <summary>This take is being transcribed again after the speech engine failed: nothing to discard.</summary>
    public static DictationStatus RecoveringSpeech() => new(Loc.T("Recovering speech..."), DictationOverlayState.Recovering);

    /// <summary>The same status, drawn only when the pill is empty if <paramref name="only"/>. Ref: #650.</summary>
    public DictationStatus KeepingWhatIsOnThePill(bool only) => this with { OnlyOntoEmptyPill = only };

    /// <summary>The same wait, said again: drawn only over <paramref name="line"/>, never over what replaced it. Ref: #755.</summary>
    public DictationStatus ReplacingOnly(string line) => this with { OnlyOver = line };

    /// <summary>False for a later line once the pill has moved on from the one it replaces.</summary>
    public bool MayShowOver(string? shown) => OnlyOver is null || OnlyOver == shown;

    /// <summary>The same status once it stands where that line stood.</summary>
    public DictationStatus InItsPlace() => this with { OnlyOver = null };

    /// <summary>A status from background work, which never covers or takes down a message. Ref: #699.</summary>
    public DictationStatus BehindWhatIsOnThePill() => this with { LeavesThePill = true };

    /// <summary>Marks a status as one the Transcription card should show.</summary>
    public DictationStatus AboutTheTranscriptionEngine() =>
        this with { DescribesTranscriptionEngine = true };

    /// <summary>Adds the way to the held words; the notice stays long enough to be pressed. Ref: #646.</summary>
    public DictationStatus OfferingHeldText() => this with
    {
        Action = new PillAction(Loc.T("Show text"), PillActionKind.OpenHistory, Loc.T("Show the held text in History")),
        DwellSeconds = 8.0,
    };

    /// <summary>Attaches an in-panel notice to a live recording status.</summary>
    public DictationStatus WithRecordingNotice(RecordingNoticeKind notice) =>
        this with { RecordingNotice = notice };

    /// <summary>Shown on the settings status line only. No pill.</summary>
    public static DictationStatus Quiet(string text) => new(text, DictationOverlayState.Hidden);

    /// <summary>A recording is live.</summary>
    public static DictationStatus Recording(string text, bool isHandsFree = false) =>
        new(text, DictationOverlayState.Recording, IsHandsFree: isHandsFree);

    /// <summary>A recording is live with an in-panel status notice.</summary>
    public static DictationStatus Recording(
        string text,
        bool isHandsFree,
        RecordingNoticeKind notice) =>
        new(text, DictationOverlayState.Recording, IsHandsFree: isHandsFree, RecordingNotice: notice);

    /// <summary>Work is under way and the user is waiting on it.</summary>
    public static DictationStatus Processing(string text) =>
        new(text, DictationOverlayState.Processing);

    /// <summary>The local engine is warming up or downloading before dictation is ready.</summary>
    public static DictationStatus ColdStart(
        string? text = null,
        string? subtitle = null) =>
        new(text ?? Loc.T("Getting dictation ready..."), DictationOverlayState.ColdStart, Subtitle: subtitle);

    /// <summary>The speech engine finished warming up and is ready for dictation.</summary>
    public static DictationStatus EngineReady(string? text = null) =>
        new(text ?? Loc.T("Ready, press to dictate"), DictationOverlayState.EngineReady, DwellSeconds: 1.5);

    /// <summary>Dictation already works while a graphics card is being timed; long enough to read.</summary>
    public static DictationStatus ReadyWhileCheckingGraphics() =>
        new(Loc.T("Dictation is ready. Checking if your graphics card is faster"), DictationOverlayState.EngineReady, DwellSeconds: 4.0);

    /// <summary>A dictionary or profile import notice is shown temporarily.</summary>
    public static DictationStatus ImportStatus(string text) =>
        new(text, DictationOverlayState.ImportStatus, DwellSeconds: 3.0);

    /// <summary>The dictation arrived where it was meant to go (or copied to clipboard).</summary>
    public static DictationStatus Success(string text) =>
        new(text, DictationOverlayState.Success, DwellSeconds: 2.5);

    /// <summary>The user's setup needs attention, and the app is not what broke.</summary>
    public static DictationStatus Advisory(string text, PillAction? action = null) =>
        new(text, DictationOverlayState.Advisory, action, DwellSeconds: 8.0);

    /// <summary>The app has a suggestion about how it is being used, and is asking.</summary>
    public static DictationStatus Suggestion(string text, PillAction action) =>
        new(text, DictationOverlayState.Suggestion, action, DwellSeconds: 6.0);

    /// <summary>The app has a suggestion offering an affirmative action and an explicit dismiss button.</summary>
    public static DictationStatus Suggestion(
        string text,
        PillAction action,
        PillAction? secondaryAction) =>
        new(
            text,
            DictationOverlayState.Suggestion,
            action,
            DwellSeconds: 6.0,
            SecondaryAction: secondaryAction);

    /// <summary>The text is safe, but it did not arrive the way the user asked.</summary>
    public static DictationStatus Warning(string text) =>
        new(text, DictationOverlayState.Warning, DwellSeconds: 2.5);

    /// <summary>The words are on the clipboard and did not go in: long enough to act on. Ref: #699.</summary>
    public static DictationStatus CopiedOnly(string text) =>
        new(text, DictationOverlayState.Warning, DwellSeconds: 4.5);

    /// <summary>Something was lost: a warning that stays long enough to read. Ref: #620, #621.</summary>
    /// <remarks>
    /// The amber sign, so it cannot pass for good news, and as long on screen as an advisory: these
    /// sentences are too long to read in a warning's own time.
    /// </remarks>
    public static DictationStatus LastingWarning(string text, PillAction? action = null) =>
        Warning(text) with { DwellSeconds = Advisory(text).DwellSeconds, Action = action };

    /// <summary>The button that goes to the AI polish page.</summary>
    public static PillAction OpenPolishAction =>
        new(Loc.T("Open settings"), PillActionKind.OpenPolishSettings, Loc.T("Open AI polish settings"));

    /// <summary>Polish or translation was asked for and did not happen: the line, why, and the way out. Ref: #652.</summary>
    /// <remarks>The bare polish line keeps a warning's short time; anything more stays long enough to read.</remarks>
    public static DictationStatus WithoutPolish(PolishShortfall shortfall) =>
        shortfall.Reason is null && shortfall.Headline == PolishShortfall.Unpolished
            ? Warning(shortfall.Headline)
            : LastingWarning(shortfall.Headline) with
            {
                Subtitle = shortfall.Reason,
                Action = shortfall.SettingsCanHelp ? OpenPolishAction : null,
            };

    /// <summary>The capture ended by itself, so the words may stop short. The Mac's sentences. Ref: #621.</summary>
    /// <remarks>IT FOLLOWS THE TAKE'S OWN PILL, so like a late History notice it covers nothing.</remarks>
    public static DictationStatus CutShort(AppErrorCode reason) =>
        LastingWarning(reason == AppErrorCode.AudioDeviceLost
            ? Loc.T("Microphone disconnected. Text may be cut short.")
            : Loc.T("Recording interrupted. Text may be cut short.")) with { OnlyOntoEmptyPill = true };

    /// <summary>A press was refused because something else has the session, and the pill says what.</summary>
    public static DictationStatus Busy(string text, PillAction? action = null) =>
        new(text, DictationOverlayState.Busy, action, DwellSeconds: 6.0);

    /// <summary>Something outside the app interrupted a live dictation.</summary>
    public static DictationStatus Distress(string text) =>
        new(text, DictationOverlayState.Distress, DwellSeconds: 2.0);

    /// <summary>A cancelled dictation was saved for recovery and offers one-shot Undo.</summary>
    public static DictationStatus EscapeRecovery(string text, PillAction action) =>
        new(text, DictationOverlayState.EscapeRecovery, action, DwellSeconds: 3.0);

    /// <summary>Something failed and the user has to know.</summary>
    public static DictationStatus Error(string text) =>
        new(text, DictationOverlayState.Error, DwellSeconds: 3.0);

    /// <summary>An actionable error card with a soft-red icon badge, subtitle, and capsule button.</summary>
    public static DictationStatus RichError(
        string title,
        string subtitle,
        PillAction action,
        RichErrorVariant variant,
        double? dwellSeconds = null) =>
        new(
            title,
            DictationOverlayState.Error,
            action,
            Subtitle: subtitle,
            ErrorVariant: variant,
            DwellSeconds: dwellSeconds ?? (variant == RichErrorVariant.MicNotResponding ? 8.0 : 6.0));

    /// <summary>Floating educational card shown once per launch when a Bluetooth mic is selected.</summary>
    public static DictationStatus BluetoothCard() =>
        new(
            OverlayCardCopy.BluetoothCardTitle,
            DictationOverlayState.BluetoothCard,
            Action: new(OverlayCardCopy.BluetoothAdjustSettingsLabel, PillActionKind.OpenMicrophoneSettings, Loc.T("Adjust microphone settings")),
            Subtitle: OverlayCardCopy.BluetoothCardSubtitle);

    /// <summary>Floating prompt card shown when AI polish needs model setup or credentials.</summary>
    public static DictationStatus PolishSetupCard(
        string? title = null,
        string? buttonLabel = null,
        string? subtitle = null) =>
        new(
            title ?? OverlayCardCopy.PolishSetupDefaultTitle,
            DictationOverlayState.PolishSetupCard,
            Action: new(buttonLabel ?? OverlayCardCopy.PolishSetupDefaultPrimaryLabel, PillActionKind.OpenPolishSettings, Loc.T("Open AI polish settings")),
            Subtitle: subtitle ?? OverlayCardCopy.PolishSetupDefaultSubtitle);

    /// <summary>Floating discovery card shown once per launch when dictating into a remote desktop or VM viewer.</summary>
    public static DictationStatus RemoteDesktopDiscovery(string? appName = null) =>
        new(
            RemoteDesktopDiscoveryCopy.Title(appName),
            DictationOverlayState.RemoteDesktopDiscovery,
            Action: new(RemoteDesktopDiscoveryCopy.OpenSettingsLabel, PillActionKind.OpenClipboardSettings, Loc.T("Open Clipboard settings")),
            Subtitle: RemoteDesktopDiscoveryCopy.Body,
            SecondaryAction: new(
                RemoteDesktopDiscoveryCopy.DontShowAgainLabel,
                PillActionKind.DismissRemoteDesktopDiscovery,
                Loc.T("Don't show remote desktop discovery card again")));

    /// <summary>The one-time card that asks for a GitHub star. It stays until answered or the next recording.</summary>
    public static DictationStatus StarCard(long words) =>
        new(
            StarCardCopy.AskLine,
            DictationOverlayState.StarCard,
            Action: new(StarCardCopy.StarLabel, PillActionKind.StarOnGitHub),
            SecondaryAction: new(StarCardCopy.NoThanksLabel, PillActionKind.DismissStarCard),
            Words: words);

    /// <summary>Floating prompt card asking whether to record an active detected call.</summary>
    public static DictationStatus MeetingCallAsk(string? appName = null) =>
        new(
            MeetingCallCardCopy.AskTitle(appName),
            DictationOverlayState.MeetingCallAsk,
            Action: new(MeetingCallCardCopy.AskRecordLabel, PillActionKind.StartDetectedMeeting, Loc.T("Record this call")),
            Subtitle: MeetingCallCardCopy.AskBody,
            SecondaryAction: new(
                MeetingCallCardCopy.AskNotNowLabel,
                PillActionKind.DismissMeetingCallPrompt,
                Loc.T("Dismiss call recording prompt")));

    /// <summary>Card shown once when a recording started by itself. It leaves on its own.</summary>
    public static DictationStatus MeetingCallNote(string? appName = null) =>
        new(
            MeetingCallCardCopy.NoteTitle(appName),
            DictationOverlayState.MeetingCallNote,
            Action: new(MeetingCallCardCopy.EndStopNowLabel, PillActionKind.StopDetectedMeetingNow, Loc.T("Stop and save meeting now")),
            DwellSeconds: MeetingCallCardCopy.NoteSeconds,
            SecondaryAction: new(MeetingCallCardCopy.NoteCloseLabel, PillActionKind.DismissOverlayCard, Loc.T("Close recording note")));

    /// <summary>Floating countdown card offered when a call releases the microphone, or has gone quiet.</summary>
    public static DictationStatus MeetingCallEndCountdown(string? appName = null, int remainingSeconds = 10, bool isQuietCheck = false) =>
        new(
            isQuietCheck ? MeetingCallCardCopy.QuietTitle : MeetingCallCardCopy.EndCountdownTitle(remainingSeconds),
            DictationOverlayState.MeetingCallEndCountdown,
            Action: new(MeetingCallCardCopy.EndStopNowLabel, PillActionKind.StopDetectedMeetingNow, Loc.T("Stop and save meeting now")),
            Subtitle: isQuietCheck
                ? MeetingCallCardCopy.QuietBody(remainingSeconds)
                : MeetingCallCardCopy.EndCountdownBody(appName),
            SecondaryAction: new(
                MeetingCallCardCopy.EndKeepRecordingLabel,
                PillActionKind.KeepDetectedMeetingRecording,
                Loc.T("Keep recording meeting")));

    /// <summary>Replaying an orphaned recovery spool into History on startup, with a Discard action.</summary>
    public static DictationStatus Recovering(string? text = null) =>
        new(
            text ?? Loc.T("Recovering last recording..."),
            DictationOverlayState.Recovering,
            Action: new(Loc.T("Discard"), PillActionKind.DiscardRecovery, Loc.T("Discard last recording recovery")),
            DwellSeconds: null);

    /// <summary>Warning pill shown when a checked paste did not register and the text stayed on the clipboard.</summary>
    public static DictationStatus RetainedPaste(string? text = null) =>
        new(text ?? Loc.T("Paste did not land. Text kept on clipboard. Press Ctrl+V"), DictationOverlayState.RetainedPaste, DwellSeconds: 4.5);

    /// <summary>The sentence, so a status can still be used where only words are wanted.</summary>
    public override string ToString() => Text;
}
