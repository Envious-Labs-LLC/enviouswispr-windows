using EnviousWispr.Core.Input;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>Kinds of scenes in the 7-beat closing walkthrough aligned with macOS FilmScript.</summary>
public enum OnboardingClosingBeatKind
{
    Ready,
    Apps,
    Land,
    Copied,
    Learn,
    More,
    Yours,
}

/// <summary>Static title, caption, timing, and screen-reader summary for one Closing walkthrough beat.</summary>
public sealed record OnboardingClosingBeat(
    int Index,
    OnboardingClosingBeatKind Kind,
    double DurationSeconds,
    string Title,
    string Subtitle,
    string SpokenSummaryTemplate);

/// <summary>One value proposition row displayed on the Welcome screen.</summary>
public sealed record OnboardingWelcomeValueRow(
    string Glyph,
    string Title,
    string Body);

/// <summary>Every sentence the first-run flow chooses from its state, in one place.</summary>
/// <remarks>
/// Aligned with macOS #4528 and adapted truthfully for Windows (Microphone-only permissions, Ctrl+V paste,
/// system tray icon, Your Words import, and Windows hardware notes). Must remain free of em-dashes and en-dashes.
/// </remarks>
public static class OnboardingCopy
{
    public static string WelcomeTitle => Loc.T("Talk naturally.\nCapture perfectly.");

    public static string WelcomeSubtitle => Loc.T("Turn spoken thoughts into polished text in the apps you use.");

    public static string WelcomePrimaryCta => Loc.T("Set up dictation");

    public static string WelcomeFooterNote => Loc.T("Six short steps to your first dictation.");

    public static IReadOnlyList<OnboardingWelcomeValueRow> WelcomeValueRows { get; } =
    [
        new("\uEA18", Loc.T("Private"), Loc.T("Your voice stays on this PC.")),
        new("\uE945", Loc.T("Fast, even offline"), Loc.T("Runs locally on GPU or CPU. Works offline once models download.")),
        new("\uE734", Loc.T("Polished for you"), Loc.T("Filler words, grammar, and formatting get fixed.")),
        new("\uE77B", Loc.T("Free and open source"), Loc.T("No account. No subscription. Anonymous usage and crash reports.")),
    ];

    public static string PermissionsTitle => Loc.T("One quick permission");

    public static string PermissionsReadyTitle => Loc.T("Microphone is ready");

    public static string PermissionsSubtitle => Loc.T("Your audio never leaves this PC.");

    public static string PermissionsCardTitle => Loc.T("Microphone access");

    public static string PermissionsCardBody =>
        Loc.T("EnviousWispr listens only while you hold or toggle your dictation key.");

    public static string SetupPaused => Loc.T("Setup paused. Start it again whenever you're ready.");

    public static string TrySetupAgain => Loc.T("Try setup again");

    public static string Retry => Loc.T("Retry");

    public static string Cancelling => Loc.T("Cancelling\u2026");

    /// <summary>The speech model row's line while nothing more specific is known.</summary>
    public static string OneTimeSetup => Loc.T("One-time setup");

    /// <summary>The engine is here and would not start: said without the mechanism, with the way on.</summary>
    public static string EngineUnavailable =>
        Loc.T("Local transcription could not start on this PC. Try again, or check Dictation Settings, Engine, later.");

    public static string StartingEngine => Loc.T("Starting local transcription\u2026");

    public static string WarmingTitle => Loc.T("Warming up");

    public static string WarmingFailedTitle => Loc.T("Nearly there");

    public static string WarmingSubtitle => Loc.T("Getting the speech engine ready\nso your first go is instant.");

    public static string WarmingFailedSubtitle => Loc.T("The speech engine did not finish waking up.");

    public static string WarmingFailedMessage =>
        Loc.T("You can try again, or skip ahead and fix it later in Dictation Settings, Engine.");

    public static string WarmingCaption => Loc.T("This usually takes a moment. Nothing else is needed from you.");

    public static string WarmingSkip => Loc.T("In a hurry? Skip ahead");

    public static string WarmingSkipAfterFailure => Loc.T("Skip and finish setup");

    public static string GateTitle => Loc.T("Getting ready");

    public static string GateSubtitle => Loc.T("Waiting for your chosen downloads or microphone check to finish.");

    // THE TITLE OVER THE DOWNLOADS SAYS WHAT THE CARDS UNDER IT SAY. "Downloading your models" over two cards
    // that read Failed, or Ready, is untrue (#36).
    public static string DownloadsTitle => Loc.T("Downloading your models");

    public static string DownloadsSubtitle => Loc.T("Downloads keep running in the background while you finish setup.");

    public static string DownloadsReadyTitle => Loc.T("Your models are ready");

    public static string DownloadsReadySubtitle => Loc.T("Next: your microphone and shortcut.");

    public static string DownloadStoppedTitle => Loc.T("Your download stopped");

    public static string DownloadPausedTitle => Loc.T("Your download is paused");

    public static string DownloadGoOnSubtitle => Loc.T("Press Retry download to go on where it stopped.");

    public static string DownloadResumeSubtitle => Loc.T("Press Resume download to go on where it stopped.");

    public static string DownloadDriveFullSubtitle => Loc.T("Free up space on this drive, then press Retry download.");

    public static string DownloadUnavailableSubtitle => Loc.T("See what is shown below.");

    public static string SpeechWouldNotStartDownloadsSubtitle => Loc.T("Press Retry download to try again.");

    public static string DownloadsContinueNote =>
        Loc.T("You can click Continue right now to set up your microphone and shortcut while your models finish downloading.");

    public static string DownloadsStoppedNote =>
        Loc.T("You can set up your microphone and shortcut now. Dictation works once the speech model has downloaded. Setup is saved if you close it.");

    public static string SpeechNotReadyTitle => Loc.T("Speech model is not ready yet");

    public static string SpeechFailedSubtitle =>
        Loc.T("Dictation needs it. Fix what is shown below, then press Retry downloads. You can close setup: nothing is lost.");

    public static string SpeechPausedSubtitle =>
        Loc.T("Dictation needs it. Press Resume downloads to go on where it stopped. You can close setup: nothing is lost.");

    // The person paused the speech model and another download had failed: the button says Retry.
    public static string SpeechGoOnSubtitle =>
        Loc.T("Dictation needs it. Press Retry downloads to go on where it stopped. You can close setup: nothing is lost.");

    public static string SpeechWouldNotStartSubtitle =>
        Loc.T("Dictation needs it. Press Retry downloads to try again. You can close setup: nothing is lost.");

    public static string SpeechUnavailableSubtitle =>
        Loc.T("Dictation needs it. See what is shown below. You can close setup: nothing is lost.");

    public static string PolishNotReadyTitle => Loc.T("AI polish is not ready");

    public static string PolishPausedTitle => Loc.T("AI polish download is paused");

    public static string PolishNotReadySubtitle =>
        Loc.T("Dictation works without it. Press Retry downloads, or continue without AI polish.");

    public static string PolishPausedSubtitle =>
        Loc.T("Dictation works without it. Press Resume downloads, or continue without AI polish.");

    /// <summary>Whether everything that stands still was paused by the person, so going on is not a retry.</summary>
    public static bool OnlyPaused(IReadOnlyList<SpeechModelDelivery> cards, bool speechWouldNotStart)
    {
        ArgumentNullException.ThrowIfNull(cards);
        var standing = cards.Where(card => card != SpeechModelDelivery.Installed && !IsUnderWay(card)).ToList();
        return !speechWouldNotStart &&
            standing.Count > 0 &&
            standing.All(card => card == SpeechModelDelivery.Cancelled);
    }

    public static string DownloadsRetryLabel(bool onlyPaused) => onlyPaused ? Loc.T("Resume download") : Loc.T("Retry download");

    public static string GateRetryLabel(bool onlyPaused) => onlyPaused ? Loc.T("Resume downloads") : Loc.T("Retry downloads");

    /// <summary>The title and line over the download cards, from what the cards show.</summary>
    /// <param name="cards">One per card. A download still waiting its turn counts as downloading.</param>
    /// <param name="speechWouldNotStart">The speech model arrived and would not start.</param>
    /// <param name="driveFull">A download stopped for want of room on the drive.</param>
    public static (string Title, string Subtitle) DownloadsHeader(
        IReadOnlyList<SpeechModelDelivery> cards,
        bool speechWouldNotStart,
        bool driveFull)
    {
        ArgumentNullException.ThrowIfNull(cards);
        if (cards.Any(IsUnderWay))
        {
            return (DownloadsTitle, DownloadsSubtitle);
        }

        if (speechWouldNotStart)
        {
            return (SpeechNotReadyTitle, SpeechWouldNotStartDownloadsSubtitle);
        }

        var stopped = cards.Where(card => card != SpeechModelDelivery.Installed).ToList();
        if (stopped.Count == 0)
        {
            return (DownloadsReadyTitle, DownloadsReadySubtitle);
        }

        if (stopped.All(card => card == SpeechModelDelivery.Cancelled))
        {
            return (DownloadPausedTitle, DownloadResumeSubtitle);
        }

        if (driveFull)
        {
            return (DownloadStoppedTitle, DownloadDriveFullSubtitle);
        }

        return (DownloadStoppedTitle, stopped.Any(card => card is SpeechModelDelivery.Failed or SpeechModelDelivery.Cancelled)
            ? DownloadGoOnSubtitle
            : DownloadUnavailableSubtitle);
    }

    /// <summary>The note under the download cards; null when there is nothing true to say.</summary>
    public static string? DownloadsFooter(
        SpeechModelDelivery speech,
        IReadOnlyList<SpeechModelDelivery> cards,
        bool speechWouldNotStart)
    {
        ArgumentNullException.ThrowIfNull(cards);
        if (speechWouldNotStart)
        {
            return null;
        }

        if (speech is SpeechModelDelivery.Failed or SpeechModelDelivery.Cancelled or SpeechModelDelivery.CannotDownload)
        {
            return DownloadsStoppedNote;
        }

        return cards.Any(IsUnderWay) ? DownloadsContinueNote : null;
    }

    /// <summary>The title and line over the last check before the first dictation.</summary>
    /// <param name="cards">The speech model first, then local AI polish when setup asked for it.</param>
    public static (string Title, string Subtitle) GateHeader(
        IReadOnlyList<SpeechModelDelivery> cards,
        bool speechWouldNotStart,
        OnboardingGateDecision decision)
    {
        ArgumentNullException.ThrowIfNull(cards);
        var speech = cards[0];
        var onlyPaused = OnlyPaused(cards, speechWouldNotStart);
        if (speechWouldNotStart)
        {
            return (SpeechNotReadyTitle, SpeechWouldNotStartSubtitle);
        }

        switch (speech)
        {
            case SpeechModelDelivery.Failed:
                return (SpeechNotReadyTitle, SpeechFailedSubtitle);
            case SpeechModelDelivery.Cancelled:
                return (SpeechNotReadyTitle, onlyPaused ? SpeechPausedSubtitle : SpeechGoOnSubtitle);
            case SpeechModelDelivery.CannotDownload:
                return (SpeechNotReadyTitle, SpeechUnavailableSubtitle);
        }

        if (decision == OnboardingGateDecision.PolishFailedContinueWithout)
        {
            var paused = cards.Count > 1 && cards[1] == SpeechModelDelivery.Cancelled;
            return paused
                ? (PolishPausedTitle, PolishPausedSubtitle)
                : (PolishNotReadyTitle, PolishNotReadySubtitle);
        }

        return (GateTitle, GateSubtitle);
    }

    private static bool IsUnderWay(SpeechModelDelivery card) =>
        card is SpeechModelDelivery.Downloading or SpeechModelDelivery.Activating;

    public static string GateSkipAhead => Loc.T("Skip ahead");

    public static string GateKeepWaiting => Loc.T("Keep waiting");

    public static string GateContinueWithoutPolish => Loc.T("Continue without AI polish");

    public static string GateSlowPolishTitle => Loc.T("This download is taking longer than expected.");

    public static string GateSlowPolishBody =>
        Loc.T("You can skip ahead and start dictating now. AI polish keeps downloading while EnviousWispr is open and turns on by itself when it is done.");

    public static string GatePolishDownloadingNotice =>
        Loc.T("AI polish keeps downloading while EnviousWispr is open and turns on by itself when it is done.");

    public static string GatePolishFailedNotice =>
        Loc.T("The AI polish model could not be downloaded just now. You can retry, or continue without AI polish for now.");

    public const string PracticePrompt = SetupLanguageMetadata.EnglishPracticeLine;

    public static string PracticeWorkedWithoutPolishHeadline => Loc.T("Dictation worked");

    public static string PracticeBasicCleanupTitle => Loc.T("Basic cleanup for now");

    public static string PracticeBasicCleanupBody =>
        Loc.T("AI polish keeps downloading while EnviousWispr is open and turns on by itself when it is done.");

    public static string PracticeFootnote => Loc.T("Your recording indicator appears while you hold the key.");

    /// <summary>What setup says when a cloud service refuses a pasted key. It never shows the key.</summary>
    public static string KeyRefused(string service, bool earlierKeyKept) => earlierKeyKept
        ? Loc.Format("{0} refused that key, so it was not saved. Your earlier key is still there.", service)
        : Loc.Format("{0} refused that key, so it was not saved. Paste it again, or press Continue to go on without it.", service);

    /// <summary>The line under the practice box, for the way this person's key records.</summary>
    public static string PracticeFootnoteFor(DictationRecordingMode mode) => mode == DictationRecordingMode.Toggle
        ? Loc.T("Your recording indicator appears while you record.")
        : PracticeFootnote;

    /// <summary>The words waiting in the practice box, for the way this person's key records.</summary>
    public static string PracticePlaceholderFor(DictationRecordingMode mode) => mode == DictationRecordingMode.Toggle
        ? Loc.T("Click here, press your key, speak naturally, then press it again...")
        : Loc.T("Click here, hold your key, speak naturally, then release...");

    /// <summary>The line under "Meet EG-1". It says what is chosen now when that is not an EG-1 size.</summary>
    public static string PolishPickSubtitle(OnboardingPolishChoiceKind choice) => choice switch
    {
        OnboardingPolishChoiceKind.EgOne => Loc.T("Our local AI polish model, picked to match your PC memory and graphics."),
        OnboardingPolishChoiceKind.None => Loc.T("AI polish is off. Continue keeps it off, or pick EG-1 below."),
        // The model's name is its license's spelling, not the choice's code name.
        OnboardingPolishChoiceKind.S1Mini => Loc.Format("You use {0} now. Continue keeps it, or pick EG-1 below.", "S1-mini"),
        _ => Loc.Format("You use {0} now. Continue keeps it, or pick EG-1 below.", choice),
    };

    public static string PracticeSkip => Loc.T("Skip practice");

    public static string PracticeBusy => Loc.T("One moment, still working on that");

    public static string TurnOnMicrophone => Loc.T("Turn on the microphone");

    public static string FinishWithoutModel => Loc.T("Finish setup without it");

    public static IReadOnlyList<OnboardingClosingBeat> ClosingBeats { get; } =
    [
        new(
            Index: 0,
            Kind: OnboardingClosingBeatKind.Ready,
            DurationSeconds: OnboardingClosingFilmEngine.Scenes[0].DurationSeconds,
            Title: Loc.T("Congratulations! You are all set."),
            Subtitle: Loc.T("Here is a quick refresher."),
            SpokenSummaryTemplate: Loc.T("Congratulations! You are all set. Speech model: {speech}. AI polish: {polish}. Dictation key: {key}.")),
        new(
            Index: 1,
            Kind: OnboardingClosingBeatKind.Apps,
            DurationSeconds: OnboardingClosingFilmEngine.Scenes[1].DurationSeconds,
            Title: Loc.T("Works in any app with a text box."),
            Subtitle: Loc.T("Email, chat, docs, code and more."),
            SpokenSummaryTemplate: Loc.T("Works in any app with a text box. Email, chat, docs, code and more.")),
        new(
            Index: 2,
            Kind: OnboardingClosingBeatKind.Land,
            DurationSeconds: OnboardingClosingFilmEngine.Scenes[2].DurationSeconds,
            Title: Loc.T("Hold your key and talk."),
            Subtitle: Loc.T("Click away if you need to. Your words land where you started."),
            SpokenSummaryTemplate: Loc.T("Hold {key} and talk. Click away if you need to. Your words land where you started.")),
        new(
            Index: 3,
            Kind: OnboardingClosingBeatKind.Copied,
            DurationSeconds: OnboardingClosingFilmEngine.Scenes[3].DurationSeconds,
            Title: Loc.T("No text box selected?"),
            Subtitle: Loc.T("EnviousWispr copies your words. Press Ctrl+V wherever you want them."),
            SpokenSummaryTemplate: Loc.T("No text box selected? EnviousWispr copies your words. Click any text box and press Ctrl+V to paste them.")),
        new(
            Index: 4,
            Kind: OnboardingClosingBeatKind.Learn,
            DurationSeconds: OnboardingClosingFilmEngine.Scenes[4].DurationSeconds,
            Title: Loc.T("Fix a word once."),
            Subtitle: Loc.T("It heard \"twist\". You type \"Tuist\". EnviousWispr learns it."),
            SpokenSummaryTemplate: Loc.T("Fix a word once and EnviousWispr learns it. Use Undo if it learned the wrong word.")),
        new(
            Index: 5,
            Kind: OnboardingClosingBeatKind.More,
            DurationSeconds: OnboardingClosingFilmEngine.Scenes[5].DurationSeconds,
            Title: Loc.T("And there is a lot more."),
            Subtitle: Loc.T("Find all of it in Settings whenever you like."),
            SpokenSummaryTemplate: Loc.T("And there is a lot more in Settings, including Transcribe a File, Snippets, Your Words, History, and Live preview.")),
        new(
            Index: 6,
            Kind: OnboardingClosingBeatKind.Yours,
            DurationSeconds: OnboardingClosingFilmEngine.Scenes[6].DurationSeconds,
            Title: Loc.T("You're all set."),
            Subtitle: OnboardingClosingFilmEngine.TrayTeachingText,
            SpokenSummaryTemplate: Loc.T("You're all set. Find EnviousWispr in your system tray. Bring your words with you: open Dictionary, then Your Words, then Import.")),
    ];

    public static string FormatClosingSummary(
        OnboardingClosingBeat beat,
        string speechModelName,
        string? polishName,
        string keyLabel)
    {
        ArgumentNullException.ThrowIfNull(beat);
        var effectiveSpeech = string.IsNullOrWhiteSpace(speechModelName) ? "Parakeet" : speechModelName;
        var effectivePolish = string.IsNullOrWhiteSpace(polishName) ? Loc.T("Off for now") : polishName;
        var effectiveKey = string.IsNullOrWhiteSpace(keyLabel) ? Loc.T("your dictation key") : keyLabel;

        return beat.SpokenSummaryTemplate
            .Replace("{speech}", effectiveSpeech, StringComparison.Ordinal)
            .Replace("{polish}", effectivePolish, StringComparison.Ordinal)
            .Replace("{key}", effectiveKey, StringComparison.Ordinal);
    }

    public static string StepOf(int step) => StepOf(step, OnboardingFlow.LegacyShellStepCount);

    public static string StepOf(int step, int totalSteps) => Loc.Format("Step {0} of {1}", step, totalSteps);

    public static string StepOf(OnboardingStep step) =>
        StepOf(OnboardingFlow.PrimaryStepNumberFor(step), OnboardingFlow.PrimaryStepCount);

    /// <summary>Accessible milestone announcement matching macOS ("Step N of 6: Language").</summary>
    public static string MilestoneLabel(OnboardingStep step) =>
        OnboardingFlow.MilestoneNameFor(step) is { } name
            ? Loc.Format("{0}: {1}", StepOf(step), name)
            : StepOf(step);

    /// <summary>The recording key's checklist line.</summary>
    public static string KeyLine(OnboardingFlow flow)
    {
        ArgumentNullException.ThrowIfNull(flow);
        return flow.RecordingKey is { } key
            ? Loc.Format("Your key: {0}", HotkeyGestureText.Readable(key))
            : flow.RecordingKeyProblem ?? Loc.T("Getting your keybind ready\u2026");
    }

    /// <summary>What the Ready screen says the key does.</summary>
    public static string KeyUsage(DictationRecordingMode mode) => mode == DictationRecordingMode.Toggle
        ? Loc.T("Press to dictate. Press again to transcribe.")
        : Loc.T("Hold to dictate. Release to transcribe.");

    public static string PermissionsHeadline(bool microphoneAllowed) =>
        microphoneAllowed ? PermissionsReadyTitle : PermissionsTitle;

    public static string PracticeHeadline(
        OnboardingPracticeState state,
        bool succeeded,
        bool polishSkippedOrFailed = false)
    {
        var youAreSet = Loc.T("That is it. You are set.");
        var workedTitle = polishSkippedOrFailed ? PracticeWorkedWithoutPolishHeadline : youAreSet;
        return state switch
        {
            OnboardingPracticeState.CannotHear => Loc.T("We cannot hear you"),
            OnboardingPracticeState.Listening => Loc.T("Listening\u2026"),
            OnboardingPracticeState.SomethingBroke => Loc.T("That did not work"),
            OnboardingPracticeState.MissedTheBox => Loc.T("Click the box first"),
            OnboardingPracticeState.SaidNothing => Loc.T("All quiet"),
            OnboardingPracticeState.Worked => workedTitle,
            _ => succeeded ? workedTitle : Loc.T("Time for your first dictation!"),
        };
    }

    public static string PracticeWorkedWithoutPolishSubhead(string shortcut, DictationRecordingMode mode) =>
        mode == DictationRecordingMode.Toggle
            ? Loc.Format("Basic cleanup ran while AI polish finishes downloading. Once it is ready, press {0} to try it, or continue now.", shortcut)
            : Loc.Format("Basic cleanup ran while AI polish finishes downloading. Once it is ready, hold {0} to try it, or continue now.", shortcut);

    /// <param name="shortcut">The recording key as the Ready screen showed it, so the two never disagree about its name.</param>
    public static string PracticeSubhead(
        OnboardingPracticeState state,
        bool succeeded,
        string shortcut,
        DictationRecordingMode mode,
        OnboardingTakeDelivery missedTo,
        bool polishSkippedOrFailed = false,
        string? practicePrompt = null,
        string? failure = null)
    {
        var worked = Loc.T("Those are your words, typed for you.\nIn any other app, click into a text box first.");
        var workedMessage = polishSkippedOrFailed ? PracticeWorkedWithoutPolishSubhead(shortcut, mode) : worked;
        var toggle = mode == DictationRecordingMode.Toggle;
        var promptLine = string.IsNullOrWhiteSpace(practicePrompt) ? PracticePrompt : practicePrompt;
        return state switch
        {
            OnboardingPracticeState.CannotHear =>
                Loc.T("EnviousWispr needs permission to use your microphone.\nYou can turn it on and come back, or skip ahead."),
            OnboardingPracticeState.Listening => toggle
                ? Loc.Format("Go ahead. Press {0} again when you are done.", shortcut)
                : Loc.Format("Go ahead. Let go of {0} when you are done.", shortcut),
            OnboardingPracticeState.SomethingBroke =>
                Loc.Format(
                    "{0}\nTry once more, or skip ahead and dictate anywhere.",
                    failure ?? Loc.T("Something went wrong on our side, not yours.")),
            OnboardingPracticeState.MissedTheBox => missedTo == OnboardingTakeDelivery.Delivered
                ? toggle
                    ? Loc.Format("We heard you. The box was not selected, so your words went to another window.\nClick inside the box, then press {0} again.", shortcut)
                    : Loc.Format("We heard you. The box was not selected, so your words went to another window.\nClick inside the box, then hold {0} again.", shortcut)
                : toggle
                    ? Loc.Format("We heard you. The box was not selected, so your words went to the clipboard.\nClick inside the box, then press {0} again.", shortcut)
                    : Loc.Format("We heard you. The box was not selected, so your words went to the clipboard.\nClick inside the box, then hold {0} again.", shortcut),
            OnboardingPracticeState.SaidNothing =>
                toggle
                    ? Loc.Format("Your microphone is working. We just did not hear anything.\nTry pressing {0} and saying: {1}", shortcut, promptLine)
                    : Loc.Format("Your microphone is working. We just did not hear anything.\nTry holding {0} and saying: {1}", shortcut, promptLine),
            OnboardingPracticeState.Worked => workedMessage,
            _ => succeeded
                ? workedMessage
                : toggle
                    ? Loc.Format("Press {0} and say something.\nPress it again when you are done.", shortcut)
                    : Loc.Format("Hold {0} and say something.\nLet go when you are done.", shortcut),
        };
    }
}
