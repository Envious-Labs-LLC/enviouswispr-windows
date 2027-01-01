using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>Live state of local transcription for onboarding checklist, gate, and retry logic.</summary>
public enum SpeechEngineReadiness
{
    Preparing,
    Ready,
    NotInstalled,
    Unavailable,
}

/// <summary>Live delivery state for a model needed by onboarding.</summary>
public enum SpeechModelDelivery
{
    Unknown,
    Missing,
    Downloading,
    Activating,
    Failed,
    CannotDownload,
    Cancelled,
    Installed,
}

public enum OnboardingChecklistStatus
{
    Pending,
    InProgress,
    Completed,
    Error,
}

public enum OnboardingWarmingOutcome
{
    Waiting,
    Ready,
    Failed,
}

/// <summary>Result of evaluating the GettingReady gate step before Practice.</summary>
public enum OnboardingGateDecision
{
    /// <summary>Speech model + engine, selected polish model (if any), and microphone are all ready; auto-skip Gate.</summary>
    ReadyAutoSkip,

    /// <summary>Speech and microphone are ready while local EG-1 is still downloading; user can wait or Skip ahead.</summary>
    WaitingWithPolishDownloading,

    /// <summary>Speech and microphone are ready while local EG-1 download failed; user can retry or Continue without AI polish.</summary>
    PolishFailedContinueWithout,

    /// <summary>Speech model/engine or microphone permission is still pending or failed.</summary>
    PendingOrBlocked,
}

public enum OnboardingPracticeState
{
    Waiting,
    Listening,
    Worked,
    SaidNothing,
    MissedTheBox,
    SomethingBroke,
    CannotHear,
}

public enum OnboardingExit
{
    SkipPractice,
    SkipWarming,
    SkipUnavailableModel,
    SkipAheadWithoutPolish,
    ContinueWithoutPolish,
    FinishSetup,
}

public enum OnboardingTakeDelivery
{
    None,
    Delivered,
    Clipboard,
    Failed,
}

public static class OnboardingTakeDeliveries
{
    public static OnboardingTakeDelivery For(DeliveryLanding landing) => landing switch
    {
        DeliveryLanding.Landed => OnboardingTakeDelivery.Delivered,
        DeliveryLanding.Clipboard => OnboardingTakeDelivery.Clipboard,
        _ => OnboardingTakeDelivery.Failed,
    };
}

/// <summary>
/// Full Windows first-run onboarding state machine aligned with macOS #4528:
/// 14 steps with Back stack, durable checkpoint export/restore, hardware/language recommendation choices,
/// GettingReady gate recovery, key rehearsal, Practice loop, and 7-beat Closing walkthrough.
/// </summary>
public sealed class OnboardingFlow
{
    /// <summary>Number of steps in the legacy 5-panel shell projection until Wave C replaces MainWindow.xaml.</summary>
    public const int LegacyShellStepCount = 5;

    /// <summary>Total numbered milestone segments matching macOS Setup (0: Language .. 5: First dictation).</summary>
    public const int PrimaryStepCount = 6;

    public static readonly TimeSpan WarmingDisplayFloor = TimeSpan.FromMilliseconds(600);

    private readonly List<OnboardingStep> _backStack = [];
    private string _practiceBoxAtStart = string.Empty;
    private bool _takeFailed;
    private string? _takeFailure;
    private OnboardingTakeDelivery _takeDelivery;
    private bool _startedDownloadThisVisit;
    private bool _legacyChecklistMode;
    private bool _downloadsOpenedFromPill;

    public OnboardingStep Step { get; private set; } = OnboardingStep.Welcome;

    public IReadOnlyList<OnboardingStep> BackStack => _backStack;

    public bool CanGoBack =>
        _backStack.Count > 0 && Step is not (OnboardingStep.Welcome or OnboardingStep.Done);

    public OnboardingChoices Choices { get; private set; } = new();

    public WindowsSetupRecommendation? Recommendation { get; private set; }

    public DateTimeOffset StartedAtUtc { get; private set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAtUtc { get; private set; } = DateTimeOffset.UtcNow;

    public SpeechEngineReadiness Engine { get; private set; } = SpeechEngineReadiness.Preparing;

    public SpeechModelDelivery Model { get; private set; } = SpeechModelDelivery.Unknown;

    public SpeechModelDelivery PolishModel { get; private set; } = SpeechModelDelivery.Unknown;

    public bool CancelRequested { get; private set; }

    public MicrophoneConsent MicrophoneConsent { get; private set; } = MicrophoneConsent.Unknown;

    public bool MicrophoneAllowed => MicrophoneConsent != MicrophoneConsent.Blocked;

    public string? RecordingKey { get; private set; }

    public string? RecordingKeyProblem { get; private set; }

    public DictationRecordingMode RecordingMode { get; private set; } = DictationRecordingMode.PushToTalk;

    public bool RecordingKeyHasGestures =>
        RecordingKey is { } key &&
        HotkeyGestureParser.Parse(key) is { Succeeded: true, Gesture: { } gesture } &&
        HotkeyGestureParser.UnlocksGestures(gesture);

    public bool KeyRehearsalCompleted { get; private set; }

    public OnboardingPracticeState PracticeState { get; private set; } = OnboardingPracticeState.Waiting;

    public bool PracticeSucceeded { get; private set; }

    public OnboardingPracticeOutcome PracticeOutcome { get; private set; } = OnboardingPracticeOutcome.None;

    public OnboardingTakeDelivery MissedTo { get; private set; }

    /// <summary>The pill's own words about the last failed practice take, or null when it named no cause.</summary>
    public string? PracticeFailure { get; private set; }

    public int ClosingBeatIndex { get; private set; }

    public static int ClosingBeatCount => OnboardingCopy.ClosingBeats.Count;

    public OnboardingClosingBeat CurrentClosingBeat =>
        OnboardingCopy.ClosingBeats[Math.Clamp(ClosingBeatIndex, 0, OnboardingCopy.ClosingBeats.Count - 1)];

    public bool TakeInFlight => PracticeState == OnboardingPracticeState.Listening;

    public bool RequiresLocalEgOne =>
        Choices.PolishChoice == OnboardingPolishChoiceKind.EgOne;

    public bool IsSpeechReady => Engine == SpeechEngineReadiness.Ready;

    public bool IsPolishReadyForGate =>
        !RequiresLocalEgOne || PolishModel == SpeechModelDelivery.Installed;

    public OnboardingChecklistStatus ModelItem => IsSpeechReady
        ? OnboardingChecklistStatus.Completed
        : Model switch
        {
            SpeechModelDelivery.Installed => Engine == SpeechEngineReadiness.Unavailable
                ? OnboardingChecklistStatus.Error
                : OnboardingChecklistStatus.InProgress,
            SpeechModelDelivery.Failed or SpeechModelDelivery.CannotDownload => OnboardingChecklistStatus.Error,
            SpeechModelDelivery.Downloading or SpeechModelDelivery.Activating => OnboardingChecklistStatus.InProgress,
            SpeechModelDelivery.Cancelled or SpeechModelDelivery.Missing => OnboardingChecklistStatus.Pending,
            _ => Engine == SpeechEngineReadiness.Unavailable
                ? OnboardingChecklistStatus.Error
                : OnboardingChecklistStatus.InProgress,
        };

    public OnboardingChecklistStatus KeyItem => RecordingKey is not null
        ? OnboardingChecklistStatus.Completed
        : RecordingKeyProblem is not null
            ? OnboardingChecklistStatus.Error
            : OnboardingChecklistStatus.InProgress;

    public bool SetupPaused => Model == SpeechModelDelivery.Cancelled && Engine != SpeechEngineReadiness.Ready;

    public bool CanRetrySetup =>
        ModelItem == OnboardingChecklistStatus.Error && Model != SpeechModelDelivery.CannotDownload;

    public bool CanFinishWithoutModel =>
        Step is OnboardingStep.Downloads or OnboardingStep.GettingReady &&
        Model == SpeechModelDelivery.CannotDownload &&
        Engine != SpeechEngineReadiness.Ready;

    public bool CanCancelSetup => Model == SpeechModelDelivery.Downloading && !CancelRequested;

    public bool ChecklistComplete => Engine == SpeechEngineReadiness.Ready;

    public bool ShouldAdvanceFromChecklist =>
        _legacyChecklistMode &&
        Step == OnboardingStep.Downloads &&
        ChecklistComplete;

    public OnboardingWarmingOutcome WarmingOutcome => Engine switch
    {
        SpeechEngineReadiness.Ready => OnboardingWarmingOutcome.Ready,
        SpeechEngineReadiness.Preparing => OnboardingWarmingOutcome.Waiting,
        _ => OnboardingWarmingOutcome.Failed,
    };

    public bool CanSkipPractice => !TakeInFlight;

    public bool CanFinishPractice => PracticeSucceeded && !TakeInFlight;

    public bool ShouldStartDownload
    {
        get
        {
            if (Step != OnboardingStep.Downloads || _startedDownloadThisVisit)
            {
                return false;
            }

            if (Engine != SpeechEngineReadiness.NotInstalled || Model != SpeechModelDelivery.Missing)
            {
                return false;
            }

            return true;
        }
    }

    public bool NeedsDownloadStart =>
        Step == OnboardingStep.Downloads &&
        !_startedDownloadThisVisit &&
        (Model != SpeechModelDelivery.Installed ||
         (RequiresLocalEgOne && PolishModel != SpeechModelDelivery.Installed));

    public int LegacyStepNumber => Step switch
    {
        OnboardingStep.Welcome => 1,
        OnboardingStep.Downloads or OnboardingStep.Permissions => 2,
        OnboardingStep.Key => 3,
        OnboardingStep.GettingReady => 4,
        _ => 5,
    };

    /// <summary>
    /// 0-based progress strip segment index (0..5), or null for screens that hide the strip
    /// (Welcome, Closing, Done). Matches macOS SetupWindowRoot 6-segment milestones.
    /// </summary>
    public static int? MilestoneIndexFor(OnboardingStep step) => step switch
    {
        OnboardingStep.Language => 0,
        OnboardingStep.SpeechPick or OnboardingStep.SpeechCompare => 1,
        OnboardingStep.PolishIntro or OnboardingStep.PolishPick or OnboardingStep.PolishSeeAll or OnboardingStep.Downloads => 2,
        OnboardingStep.Permissions => 3,
        OnboardingStep.Key => 4,
        OnboardingStep.GettingReady or OnboardingStep.Practice => 5,
        _ => null,
    };

    public static bool ShowsProgressStrip(OnboardingStep step) => MilestoneIndexFor(step).HasValue;

    public static string? MilestoneNameFor(OnboardingStep step) => MilestoneIndexFor(step) switch
    {
        0 => Loc.T("Language"),
        1 => Loc.T("Speech model"),
        2 => Loc.T("AI polish"),
        3 => Loc.T("Permissions"),
        4 => Loc.T("Your key"),
        5 => Loc.T("First dictation"),
        _ => null,
    };

    public static int PrimaryStepNumberFor(OnboardingStep step) => step switch
    {
        OnboardingStep.Welcome => 1,
        OnboardingStep.Language => 1,
        OnboardingStep.SpeechPick or OnboardingStep.SpeechCompare => 2,
        OnboardingStep.PolishIntro or OnboardingStep.PolishPick or OnboardingStep.PolishSeeAll or OnboardingStep.Downloads => 3,
        OnboardingStep.Permissions => 4,
        OnboardingStep.Key => 5,
        OnboardingStep.GettingReady or OnboardingStep.Practice => 6,
        OnboardingStep.Closing or OnboardingStep.Done => 6,
        _ => 1,
    };

    public OnboardingGateDecision EvaluateGate()
    {
        if (!IsSpeechReady || !MicrophoneAllowed)
        {
            return OnboardingGateDecision.PendingOrBlocked;
        }

        if (!RequiresLocalEgOne || PolishModel == SpeechModelDelivery.Installed)
        {
            return OnboardingGateDecision.ReadyAutoSkip;
        }

        if (PolishModel is SpeechModelDelivery.Failed or SpeechModelDelivery.CannotDownload or SpeechModelDelivery.Cancelled)
        {
            return OnboardingGateDecision.PolishFailedContinueWithout;
        }

        return OnboardingGateDecision.WaitingWithPolishDownloading;
    }

    public bool CanSkipAheadDuringGate =>
        Step == OnboardingStep.GettingReady &&
        EvaluateGate() == OnboardingGateDecision.WaitingWithPolishDownloading;

    public bool CanContinueWithoutAiPolishOnGate =>
        Step == OnboardingStep.GettingReady &&
        EvaluateGate() == OnboardingGateDecision.PolishFailedContinueWithout;

    public bool MayFinish(OnboardingExit exit) => exit switch
    {
        OnboardingExit.SkipWarming => Step == OnboardingStep.GettingReady,
        OnboardingExit.SkipUnavailableModel => CanFinishWithoutModel,
        OnboardingExit.SkipAheadWithoutPolish => CanSkipAheadDuringGate,
        OnboardingExit.ContinueWithoutPolish => CanContinueWithoutAiPolishOnGate,
        OnboardingExit.SkipPractice => Step == OnboardingStep.Practice && CanSkipPractice,
        OnboardingExit.FinishSetup => Step is OnboardingStep.Practice or OnboardingStep.Closing && CanFinishPractice,
        _ => false,
    };

    public static AppSettings Completed(AppSettings current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return current with { HasCompletedOnboarding = true };
    }

    public static AppSettings Restarted(AppSettings current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return current with { HasCompletedOnboarding = false };
    }

    /// <summary>What Setup starts from when it runs again: the choices the person has saved, not a suggestion.</summary>
    public static OnboardingChoices ChoicesFrom(AppSettings saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        var dictation = saved.Preferences.Dictation;
        var polish = saved.Preferences.Polish;
        var kind = polish.Provider switch
        {
            PolishProvider.EgOne => OnboardingPolishChoiceKind.EgOne,
            PolishProvider.Ollama => OnboardingPolishChoiceKind.Ollama,
            PolishProvider.OpenAI => OnboardingPolishChoiceKind.OpenAI,
            PolishProvider.Anthropic => OnboardingPolishChoiceKind.Claude,
            PolishProvider.Gemini => OnboardingPolishChoiceKind.Gemini,
            PolishProvider.S1Mini => OnboardingPolishChoiceKind.S1Mini,
            _ => OnboardingPolishChoiceKind.None,
        };
        return new OnboardingChoices(
            LanguageCode: LanguageCatalog.ResolveSelection(dictation.WhisperLanguage, dictation.EnglishSpelling)?.Code
                ?? LanguageCatalog.AutomaticCode,
            SpeechEngine: dictation.FinalEngine,
            SpeechModelId: SpeechModels.For(dictation.FinalEngine).ModelId,
            PolishChoice: kind,
            EgOneModelId: kind == OnboardingPolishChoiceKind.EgOne
                ? EgOneModelCatalog.NormalizeOrDefault(
                    EgOneModelCatalog.IsSize(polish.EgOneModelId) ? polish.EgOneModelId
                    : EgOneModelCatalog.IsSize(polish.ModelId) ? polish.ModelId
                    : null)
                : null,
            CloudModelId: polish.Provider is PolishProvider.OpenAI or PolishProvider.Anthropic or PolishProvider.Gemini
                ? polish.ModelId
                : null,
            RecordingMode: dictation.RecordingMode,
            HotkeyGestureText: dictation.PushToTalkGesture);
    }

    /// <summary>Writes Setup's speech and AI polish choices. What the person did not change stays as it was.</summary>
    /// <param name="current">The saved settings.</param>
    /// <param name="choices">What Setup shows.</param>
    /// <param name="suggestedModel">The model to use for a service that has none yet.</param>
    /// <param name="openAiKeyStored">Whether Windows holds an OpenAI key.</param>
    /// <param name="openAiKeyEntered">Whether the person put an OpenAI key in during this Setup.</param>
    public static AppSettings WithEngineChoices(
        AppSettings current,
        OnboardingChoices choices,
        Func<PolishProvider, OpenAiAuthMode, string?> suggestedModel,
        bool openAiKeyStored,
        bool openAiKeyEntered)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(choices);
        ArgumentNullException.ThrowIfNull(suggestedModel);
        var polish = current.Preferences.Polish;
        var provider = choices.PolishChoice switch
        {
            OnboardingPolishChoiceKind.EgOne => PolishProvider.EgOne,
            OnboardingPolishChoiceKind.Ollama => PolishProvider.Ollama,
            OnboardingPolishChoiceKind.OpenAI => PolishProvider.OpenAI,
            OnboardingPolishChoiceKind.Claude => PolishProvider.Anthropic,
            OnboardingPolishChoiceKind.Gemini => PolishProvider.Gemini,
            OnboardingPolishChoiceKind.S1Mini => PolishProvider.S1Mini,
            _ => PolishProvider.None,
        };
        var same = provider == polish.Provider;
        // A stored key does not move somebody off their ChatGPT plan: only picking OpenAI or giving a key does.
        var authMode = provider == PolishProvider.OpenAI && openAiKeyStored && (!same || openAiKeyEntered)
            ? OpenAiAuthMode.ApiKey
            : polish.OpenAiAuthMode;
        var egOneId = provider == PolishProvider.EgOne
            ? EgOneModelCatalog.NormalizeOrDefault(choices.EgOneModelId)
            : polish.EgOneModelId;
        var modelId = provider switch
        {
            PolishProvider.EgOne => egOneId,
            PolishProvider.S1Mini => EgOneModelCatalog.S1MiniId,
            PolishProvider.OpenAI or PolishProvider.Anthropic or PolishProvider.Gemini =>
                !string.IsNullOrWhiteSpace(choices.CloudModelId) ? choices.CloudModelId.Trim()
                : same && !string.IsNullOrWhiteSpace(polish.ModelId) ? polish.ModelId
                : suggestedModel(provider, authMode),
            // Setup has no list of Ollama models, so a model the person picked in Settings is kept, or brought back.
            PolishProvider.Ollama => same ? polish.ModelId : suggestedModel(provider, authMode),
            _ => same ? polish.ModelId : null,
        };
        return current with
        {
            Preferences = current.Preferences with
            {
                Dictation = current.Preferences.Dictation with { FinalEngine = choices.SpeechEngine },
                Polish = polish with
                {
                    Provider = provider,
                    EgOneModelId = egOneId,
                    ModelId = modelId,
                    OpenAiAuthMode = authMode,
                },
            },
        };
    }

    /// <summary>Writes every choice Setup shows: the speech and polish choices, the language, the key and how it records.</summary>
    public static AppSettings WithChoices(
        AppSettings current,
        OnboardingChoices choices,
        Func<PolishProvider, OpenAiAuthMode, string?> suggestedModel,
        bool openAiKeyStored,
        bool openAiKeyEntered)
    {
        var engines = WithEngineChoices(current, choices, suggestedModel, openAiKeyStored, openAiKeyEntered);
        var dictation = engines.Preferences.Dictation;
        var (whisperLanguage, englishSpelling) = LanguageCatalog.ApplyPickerSelection(
            choices.LanguageCode,
            dictation.EnglishSpelling);
        var recents = string.Equals(choices.LanguageCode, ChoicesFrom(current).LanguageCode, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(choices.LanguageCode, LanguageCatalog.AutomaticCode, StringComparison.OrdinalIgnoreCase)
                ? engines.RecentLanguages
                : LanguageCatalog.RecordRecentLanguage(engines.RecentLanguages, choices.LanguageCode);
        return engines with
        {
            RecentLanguages = recents,
            Preferences = engines.Preferences with
            {
                Dictation = dictation with
                {
                    WhisperLanguage = whisperLanguage,
                    EnglishSpelling = englishSpelling,
                    PushToTalkGesture = string.IsNullOrWhiteSpace(choices.HotkeyGestureText)
                        ? dictation.PushToTalkGesture
                        : choices.HotkeyGestureText,
                    RecordingMode = choices.RecordingMode,
                },
            },
        };
    }

    /// <summary>Begins Setup again for somebody who has choices saved: those are where it starts.</summary>
    public void BeginAgain(AppSettings saved, DateTimeOffset? nowUtc = null)
    {
        var choices = ChoicesFrom(saved);
        Begin(nowUtc);
        Choices = choices;
        RecordingMode = choices.RecordingMode;
        RecordingKey = choices.HotkeyGestureText;
    }

    public void Begin(DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        Step = OnboardingStep.Welcome;
        _backStack.Clear();
        Choices = new OnboardingChoices(RecordingMode: RecordingMode, HotkeyGestureText: RecordingKey);
        Recommendation = null;
        StartedAtUtc = now;
        UpdatedAtUtc = now;
        _startedDownloadThisVisit = false;
        _legacyChecklistMode = false;
        _downloadsOpenedFromPill = false;
        CancelRequested = false;
        KeyRehearsalCompleted = false;
        ClosingBeatIndex = 0;
        ResetPractice();
    }

    public OnboardingRestoreDecision Restore(
        OnboardingCheckpoint? checkpoint,
        bool hasCompletedOnboarding,
        OnboardingStep? resumeStepOverride = null)
    {
        var decision = OnboardingRestore.Resolve(checkpoint, hasCompletedOnboarding, resumeStepOverride);
        if (!decision.ShouldResume)
        {
            Begin();
            return decision;
        }

        Step = decision.Step;
        _backStack.Clear();
        _backStack.AddRange(decision.BackStack);
        Choices = decision.Choices;
        RecordingMode = decision.Choices.RecordingMode;
        if (!string.IsNullOrWhiteSpace(decision.Choices.HotkeyGestureText))
        {
            RecordingKey = decision.Choices.HotkeyGestureText;
        }

        PracticeSucceeded = decision.PracticeSucceeded;
        PracticeOutcome = decision.PracticeOutcome;
        PracticeState = decision.Step == OnboardingStep.Practice && MicrophoneConsent == MicrophoneConsent.Blocked
            ? OnboardingPracticeState.CannotHear
            : OnboardingPracticeState.Waiting;
        MissedTo = OnboardingTakeDelivery.None;
        _takeDelivery = OnboardingTakeDelivery.None;
        _takeFailed = false;
        _takeFailure = null;
        PracticeFailure = null;
        _legacyChecklistMode = false;
        _downloadsOpenedFromPill = false;
        ClosingBeatIndex = 0;
        StartedAtUtc = checkpoint!.StartedAtUtc;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
        return decision;
    }

    public OnboardingCheckpoint ToCheckpoint(DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        UpdatedAtUtc = now;
        var safeChoices = Choices with
        {
            RecordingMode = RecordingMode,
            HotkeyGestureText = RecordingKey ?? Choices.HotkeyGestureText,
        };
        // A look at the downloads from the "Models" button is not where Setup should resume.
        var visiting = _downloadsOpenedFromPill && Step == OnboardingStep.Downloads && _backStack.Count > 0;
        return new OnboardingCheckpoint(
            SchemaVersion: OnboardingCheckpoint.CurrentSchemaVersion,
            Step: visiting ? _backStack[^1] : Step,
            BackStack: visiting ? [.. _backStack.SkipLast(1)] : [.. _backStack],
            Choices: safeChoices,
            PracticeSucceeded: PracticeSucceeded,
            PracticeOutcome: PracticeOutcome,
            UpdatedAtUtc: now,
            StartedAtUtc: StartedAtUtc);
    }

    public void ApplyRecommendation(WindowsSetupRecommendation recommendation, bool applyPrimaryChoices = true)
    {
        ArgumentNullException.ThrowIfNull(recommendation);
        Recommendation = recommendation;
        if (!applyPrimaryChoices)
        {
            return;
        }

        ApplySelectedChoices(
            speechEngine: recommendation.Speech.PrimaryEngine,
            speechModelId: recommendation.Speech.PrimaryModelId,
            polishChoice: OnboardingPolishChoiceKind.EgOne,
            egOneModelId: recommendation.Polish.PrimaryModelId,
            cloudModelId: Choices.CloudModelId,
            updatePolish: true);
        Touch();
    }

    public bool GoBack()
    {
        if (!CanGoBack)
        {
            return false;
        }

        if (ReturnFromDownloads())
        {
            return true;
        }

        if (Step == OnboardingStep.SpeechCompare)
        {
            Step = OnboardingStep.SpeechPick;
            if (_backStack.Count > 0 && _backStack[^1] == OnboardingStep.SpeechPick)
            {
                _backStack.RemoveAt(_backStack.Count - 1);
            }

            Touch();
            return true;
        }

        if (Step == OnboardingStep.PolishSeeAll)
        {
            Step = OnboardingStep.PolishPick;
            if (_backStack.Count > 0 && _backStack[^1] == OnboardingStep.PolishPick)
            {
                _backStack.RemoveAt(_backStack.Count - 1);
            }

            Touch();
            return true;
        }

        var target = _backStack[^1];
        _backStack.RemoveAt(_backStack.Count - 1);
        if (target == OnboardingStep.GettingReady &&
            EvaluateGate() == OnboardingGateDecision.ReadyAutoSkip &&
            _backStack.Count > 0)
        {
            target = _backStack[^1];
            _backStack.RemoveAt(_backStack.Count - 1);
        }

        Step = target;
        Touch();
        return true;
    }

    public void AdvanceFromWelcome()
    {
        if (Step != OnboardingStep.Welcome)
        {
            return;
        }

        NavigateForwardTo(OnboardingStep.Language);
    }

    /// <summary>Minimal bridge for the untouched 5-panel MainWindow.xaml until Wave C adds full XAML steps.</summary>
    public void StartLegacyShellFromWelcome()
    {
        if (Step != OnboardingStep.Welcome)
        {
            return;
        }

        _legacyChecklistMode = true;
        NavigateForwardTo(OnboardingStep.Downloads);
    }

    public void SelectLanguage(string? languageCode, WindowsSetupRecommendation? recommendation = null)
    {
        var normalized = string.IsNullOrWhiteSpace(languageCode) ||
            string.Equals(languageCode.Trim(), LanguageCatalog.AutomaticCode, StringComparison.OrdinalIgnoreCase)
                ? LanguageCatalog.AutomaticCode
                : LanguageCatalog.TryGetEntry(languageCode, out var entry)
                    ? entry.Code
                    : LanguageCatalog.AutomaticCode;

        // A new language picks the speech model again. It picks the polish again only while the polish on show is
        // still the suggested one: "off", a cloud service or another size is the person's own.
        var polishIsSuggested = Recommendation is not { } before ||
            (Choices.PolishChoice == OnboardingPolishChoiceKind.EgOne &&
                string.Equals(Choices.EgOneModelId, before.Polish.PrimaryModelId, StringComparison.Ordinal));
        var changed = !string.Equals(normalized, Choices.LanguageCode, StringComparison.Ordinal);
        Choices = Choices with { LanguageCode = normalized };
        if (recommendation is not null)
        {
            Recommendation = recommendation;
            if (changed)
            {
                ApplySelectedChoices(
                    speechEngine: recommendation.Speech.PrimaryEngine,
                    speechModelId: recommendation.Speech.PrimaryModelId,
                    polishChoice: OnboardingPolishChoiceKind.EgOne,
                    egOneModelId: recommendation.Polish.PrimaryModelId,
                    cloudModelId: Choices.CloudModelId,
                    updatePolish: polishIsSuggested);
            }
        }

        Touch();
    }

    public void ContinueFromLanguage()
    {
        if (Step != OnboardingStep.Language)
        {
            return;
        }

        NavigateForwardTo(OnboardingStep.SpeechPick);
    }

    public void SelectSpeech(FinalAsrEngine engine, string? modelId = null)
    {
        var normalizedModel = SpeechModels.For(engine).ModelId;
        if (!string.IsNullOrWhiteSpace(modelId))
        {
            normalizedModel = modelId.Trim();
        }

        ApplySelectedChoices(
            speechEngine: engine,
            speechModelId: normalizedModel);
        Touch();
    }

    public void OpenSpeechCompare()
    {
        if (Step != OnboardingStep.SpeechPick)
        {
            return;
        }

        NavigateForwardTo(OnboardingStep.SpeechCompare);
    }

    public void CloseSpeechCompare()
    {
        if (Step == OnboardingStep.SpeechCompare)
        {
            _ = GoBack();
        }
    }

    public void ContinueFromSpeechPick()
    {
        if (Step is not (OnboardingStep.SpeechPick or OnboardingStep.SpeechCompare))
        {
            return;
        }

        if (Step == OnboardingStep.SpeechCompare)
        {
            if (_backStack.Count > 0 && _backStack[^1] == OnboardingStep.SpeechPick)
            {
                _backStack.RemoveAt(_backStack.Count - 1);
            }

            _backStack.Add(OnboardingStep.SpeechPick);
            Step = OnboardingStep.PolishIntro;
            Touch();
            return;
        }

        NavigateForwardTo(OnboardingStep.PolishIntro);
    }

    public void ContinueFromPolishIntro()
    {
        if (Step != OnboardingStep.PolishIntro)
        {
            return;
        }

        NavigateForwardTo(OnboardingStep.PolishPick);
    }

    public void SelectPolish(
        OnboardingPolishChoiceKind choiceKind,
        string? egOneModelId = null,
        string? cloudModelId = null)
    {
        var normalizedEgOne = choiceKind == OnboardingPolishChoiceKind.EgOne
            ? EgOneModelCatalog.NormalizeOrDefault(egOneModelId ?? Choices.EgOneModelId)
            : null;
        var normalizedCloud = string.IsNullOrWhiteSpace(cloudModelId) ? null : cloudModelId.Trim();
        ApplySelectedChoices(
            polishChoice: choiceKind,
            egOneModelId: normalizedEgOne,
            cloudModelId: normalizedCloud,
            updatePolish: true);
        Touch();
    }

    public void OpenPolishSeeAll()
    {
        if (Step != OnboardingStep.PolishPick)
        {
            return;
        }

        NavigateForwardTo(OnboardingStep.PolishSeeAll);
    }

    public void ClosePolishSeeAll()
    {
        if (Step == OnboardingStep.PolishSeeAll)
        {
            _ = GoBack();
        }
    }

    public void ContinueFromPolishPick(bool? downloadsNeededOverride = null)
    {
        if (Step is not (OnboardingStep.PolishPick or OnboardingStep.PolishSeeAll))
        {
            return;
        }

        if (Step == OnboardingStep.PolishSeeAll)
        {
            if (_backStack.Count > 0 && _backStack[^1] == OnboardingStep.PolishPick)
            {
                _backStack.RemoveAt(_backStack.Count - 1);
            }

            _backStack.Add(OnboardingStep.PolishPick);
        }
        else
        {
            _backStack.Add(OnboardingStep.PolishPick);
        }

        var needsDownloads = downloadsNeededOverride ??
            (Model != SpeechModelDelivery.Installed || (RequiresLocalEgOne && PolishModel != SpeechModelDelivery.Installed));

        Step = needsDownloads ? OnboardingStep.Downloads : OnboardingStep.Permissions;
        Touch();
    }

    /// <summary>Shows the downloads from a step that has the "Models" button. Continue or Back returns there.</summary>
    public void OpenDownloads()
    {
        if (Step is OnboardingStep.Welcome or OnboardingStep.Downloads or OnboardingStep.Closing or OnboardingStep.Done)
        {
            return;
        }

        NavigateForwardTo(OnboardingStep.Downloads);
        _downloadsOpenedFromPill = true;
    }

    public void ContinueFromDownloads()
    {
        if (Step != OnboardingStep.Downloads || ReturnFromDownloads())
        {
            return;
        }

        NavigateForwardTo(OnboardingStep.Permissions);
    }

    private bool ReturnFromDownloads()
    {
        if (!_downloadsOpenedFromPill || Step != OnboardingStep.Downloads || _backStack.Count == 0)
        {
            return false;
        }

        _downloadsOpenedFromPill = false;
        Step = _backStack[^1];
        _backStack.RemoveAt(_backStack.Count - 1);
        Touch();
        return true;
    }

    public bool AdvanceLegacyChecklistToPermissions()
    {
        if (Step != OnboardingStep.Downloads || !ChecklistComplete)
        {
            return false;
        }

        NavigateForwardTo(OnboardingStep.Permissions);
        return true;
    }

    public bool ContinueFromPermissions(MicrophoneConsent liveConsent)
    {
        MicrophoneConsent = liveConsent;
        if (Step != OnboardingStep.Permissions || !MicrophoneAllowed)
        {
            return false;
        }

        NavigateForwardTo(OnboardingStep.Key);
        return true;
    }

    public void MarkKeyRehearsalCompleted()
    {
        KeyRehearsalCompleted = true;
        Touch();
    }

    public void ContinueFromKey()
    {
        if (Step != OnboardingStep.Key)
        {
            return;
        }

        var gate = EvaluateGate();
        if (gate == OnboardingGateDecision.ReadyAutoSkip)
        {
            NavigateForwardTo(OnboardingStep.Practice);
            ResetPractice();
            return;
        }

        NavigateForwardTo(OnboardingStep.GettingReady);
    }

    public void BeginLegacyWarming()
    {
        if (Step == OnboardingStep.Key)
        {
            NavigateForwardTo(OnboardingStep.GettingReady);
        }
    }

    public bool TryAdvanceFromGate()
    {
        if (Step != OnboardingStep.GettingReady || EvaluateGate() != OnboardingGateDecision.ReadyAutoSkip)
        {
            return false;
        }

        NavigateForwardTo(OnboardingStep.Practice);
        ResetPractice();
        return true;
    }

    public bool BeginPractice()
    {
        if (Step != OnboardingStep.GettingReady || WarmingOutcome != OnboardingWarmingOutcome.Ready)
        {
            return false;
        }

        NavigateForwardTo(OnboardingStep.Practice);
        ResetPractice();
        return true;
    }

    public bool SkipAheadWithoutPolish()
    {
        if (!CanSkipAheadDuringGate)
        {
            return false;
        }

        NavigateForwardTo(OnboardingStep.Practice);
        ResetPractice();
        return true;
    }

    public bool ContinueWithoutAiPolish()
    {
        if (Step != OnboardingStep.GettingReady ||
            EvaluateGate() != OnboardingGateDecision.PolishFailedContinueWithout)
        {
            return false;
        }

        Choices = Choices with
        {
            PolishChoice = OnboardingPolishChoiceKind.None,
            EgOneModelId = null,
        };
        NavigateForwardTo(OnboardingStep.Practice);
        ResetPractice();
        return true;
    }

    public bool SkipPractice()
    {
        if (Step != OnboardingStep.Practice || !CanSkipPractice)
        {
            return false;
        }

        if (!PracticeSucceeded)
        {
            PracticeOutcome = OnboardingPracticeOutcome.Skipped;
        }

        ClosingBeatIndex = 0;
        NavigateForwardTo(OnboardingStep.Closing);
        return true;
    }

    public bool ContinueFromPractice()
    {
        if (Step != OnboardingStep.Practice || !CanFinishPractice)
        {
            return false;
        }

        ClosingBeatIndex = 0;
        NavigateForwardTo(OnboardingStep.Closing);
        return true;
    }

    public bool AdvanceClosingBeat()
    {
        if (Step != OnboardingStep.Closing)
        {
            return false;
        }

        if (ClosingBeatIndex + 1 < OnboardingCopy.ClosingBeats.Count)
        {
            ClosingBeatIndex++;
            Touch();
            return false;
        }

        CompleteClosing();
        return true;
    }

    public void SetClosingBeat(int index)
    {
        if (Step != OnboardingStep.Closing)
        {
            return;
        }

        var clamped = Math.Clamp(index, 0, OnboardingCopy.ClosingBeats.Count - 1);
        if (ClosingBeatIndex != clamped)
        {
            ClosingBeatIndex = clamped;
            Touch();
        }
    }

    public void RestartClosing()
    {
        if (Step != OnboardingStep.Closing)
        {
            return;
        }

        ClosingBeatIndex = 0;
        Touch();
    }

    public void CompleteClosing()
    {
        if (Step != OnboardingStep.Closing)
        {
            return;
        }

        Step = OnboardingStep.Done;
        _backStack.Clear();
        Touch();
    }

    /// <summary>
    /// Pins onboarding directly to a specific step for isolated UAT inspection (honored only when an
    /// isolated data directory is active), populating a realistic back stack so Back chrome matches
    /// the normal user journey without normalizing sub-steps like SpeechCompare or PolishSeeAll.
    /// </summary>
    public void ForceStepForUat(OnboardingStep targetStep)
    {
        if (targetStep == OnboardingStep.Done)
        {
            return;
        }

        _backStack.Clear();
        switch (targetStep)
        {
            case OnboardingStep.Welcome:
                break;
            case OnboardingStep.Language:
                _backStack.Add(OnboardingStep.Welcome);
                break;
            case OnboardingStep.SpeechPick:
                _backStack.AddRange([OnboardingStep.Welcome, OnboardingStep.Language]);
                break;
            case OnboardingStep.SpeechCompare:
                _backStack.AddRange([OnboardingStep.Welcome, OnboardingStep.Language, OnboardingStep.SpeechPick]);
                break;
            case OnboardingStep.PolishIntro:
                _backStack.AddRange([OnboardingStep.Welcome, OnboardingStep.Language, OnboardingStep.SpeechPick]);
                break;
            case OnboardingStep.PolishPick:
                _backStack.AddRange([OnboardingStep.Welcome, OnboardingStep.Language, OnboardingStep.SpeechPick, OnboardingStep.PolishIntro]);
                break;
            case OnboardingStep.PolishSeeAll:
                _backStack.AddRange([OnboardingStep.Welcome, OnboardingStep.Language, OnboardingStep.SpeechPick, OnboardingStep.PolishIntro, OnboardingStep.PolishPick]);
                break;
            case OnboardingStep.Downloads:
                _backStack.AddRange([OnboardingStep.Welcome, OnboardingStep.Language, OnboardingStep.SpeechPick, OnboardingStep.PolishIntro, OnboardingStep.PolishPick]);
                break;
            case OnboardingStep.Permissions:
                _backStack.AddRange([OnboardingStep.Welcome, OnboardingStep.Language, OnboardingStep.SpeechPick, OnboardingStep.PolishIntro, OnboardingStep.PolishPick]);
                break;
            case OnboardingStep.Key:
                _backStack.AddRange([OnboardingStep.Welcome, OnboardingStep.Language, OnboardingStep.SpeechPick, OnboardingStep.PolishIntro, OnboardingStep.PolishPick, OnboardingStep.Permissions]);
                break;
            case OnboardingStep.GettingReady:
                _backStack.AddRange([OnboardingStep.Welcome, OnboardingStep.Language, OnboardingStep.SpeechPick, OnboardingStep.PolishIntro, OnboardingStep.PolishPick, OnboardingStep.Permissions, OnboardingStep.Key]);
                break;
            case OnboardingStep.Practice:
                _backStack.AddRange([OnboardingStep.Welcome, OnboardingStep.Language, OnboardingStep.SpeechPick, OnboardingStep.PolishIntro, OnboardingStep.PolishPick, OnboardingStep.Permissions, OnboardingStep.Key]);
                break;
            case OnboardingStep.Closing:
                _backStack.AddRange([OnboardingStep.Welcome, OnboardingStep.Language, OnboardingStep.SpeechPick, OnboardingStep.PolishIntro, OnboardingStep.PolishPick, OnboardingStep.Permissions, OnboardingStep.Key, OnboardingStep.Practice]);
                break;
        }

        Step = targetStep;
        ClosingBeatIndex = 0;
        if (targetStep == OnboardingStep.Practice)
        {
            ResetPractice();
        }

        Touch();
    }

    public void DownloadStarted() => _startedDownloadThisVisit = true;

    public void RetrySetup()
    {
        CancelRequested = false;
        _startedDownloadThisVisit = false;
    }

    public void RequestCancel() => CancelRequested = true;

    public void ReportEngine(SpeechEngineReadiness readiness) => Engine = readiness;

    public void ReportModel(SpeechModelDelivery delivery)
    {
        Model = delivery;
        if (delivery != SpeechModelDelivery.Downloading)
        {
            CancelRequested = false;
        }
    }

    public void ReportPolishModel(SpeechModelDelivery delivery) => PolishModel = delivery;

    public void ReportMicrophone(MicrophoneConsent consent)
    {
        MicrophoneConsent = consent;
        if (Step != OnboardingStep.Practice)
        {
            return;
        }

        if (consent == MicrophoneConsent.Blocked)
        {
            if (!TakeInFlight)
            {
                PracticeState = OnboardingPracticeState.CannotHear;
            }
        }
        else if (PracticeState == OnboardingPracticeState.CannotHear)
        {
            PracticeState = OnboardingPracticeState.Waiting;
        }
    }

    public void ReportRecordingKey(string gesture, DictationRecordingMode mode)
    {
        RecordingKey = string.IsNullOrWhiteSpace(gesture) ? null : gesture;
        RecordingKeyProblem = null;
        RecordingMode = mode;
        Choices = Choices with
        {
            RecordingMode = mode,
            HotkeyGestureText = RecordingKey,
        };
    }

    public void ReportRecordingKeyUnavailable(string problem)
    {
        RecordingKey = null;
        RecordingKeyProblem = string.IsNullOrWhiteSpace(problem) ? null : problem;
    }

    public void TakeStarted(string boxText)
    {
        if (Step != OnboardingStep.Practice || PracticeState == OnboardingPracticeState.CannotHear)
        {
            return;
        }

        _practiceBoxAtStart = boxText ?? string.Empty;
        _takeFailed = false;
        _takeFailure = null;
        PracticeFailure = null;
        _takeDelivery = OnboardingTakeDelivery.None;
        PracticeState = OnboardingPracticeState.Listening;
    }

    public void TakeDelivered(OnboardingTakeDelivery delivery)
    {
        if (PracticeState == OnboardingPracticeState.Listening)
        {
            _takeDelivery = delivery;
        }
    }

    /// <param name="said">What the recording pill said about the failure, when it named a cause the person can act on.</param>
    public void TakeFailed(string? said = null)
    {
        if (PracticeState == OnboardingPracticeState.Listening)
        {
            _takeFailed = true;
            _takeFailure = said ?? _takeFailure;
        }
    }

    /// <param name="acceptChangedText">False when the microphone never opened, so new text in the box is not this take's.</param>
    public void TakeEnded(string boxText, bool acceptChangedText = true)
    {
        if (PracticeState != OnboardingPracticeState.Listening)
        {
            return;
        }

        var current = boxText ?? string.Empty;
        if (acceptChangedText &&
            !string.IsNullOrWhiteSpace(current) &&
            !string.Equals(current, _practiceBoxAtStart, StringComparison.Ordinal))
        {
            PracticeSucceeded = true;
            PracticeOutcome = OnboardingPracticeOutcome.Worked;
            PracticeState = OnboardingPracticeState.Worked;
            return;
        }

        if (_takeFailed || _takeDelivery == OnboardingTakeDelivery.Failed)
        {
            PracticeFailure = _takeFailure;
            PracticeState = OnboardingPracticeState.SomethingBroke;
            return;
        }

        if (_takeDelivery is OnboardingTakeDelivery.Delivered or OnboardingTakeDelivery.Clipboard)
        {
            MissedTo = _takeDelivery;
            PracticeState = OnboardingPracticeState.MissedTheBox;
            return;
        }

        PracticeState = OnboardingPracticeState.SaidNothing;
    }

    public void PracticeTextChanged(string boxText)
    {
        if (Step != OnboardingStep.Practice || string.IsNullOrWhiteSpace(boxText))
        {
            return;
        }

        if ((PracticeState is OnboardingPracticeState.SaidNothing or OnboardingPracticeState.MissedTheBox) &&
            !string.Equals(boxText, _practiceBoxAtStart, StringComparison.Ordinal))
        {
            PracticeSucceeded = true;
            PracticeOutcome = OnboardingPracticeOutcome.Worked;
            PracticeState = OnboardingPracticeState.Worked;
        }
    }

    private void NavigateForwardTo(OnboardingStep target)
    {
        if (Step != target)
        {
            _backStack.Add(Step);
            Step = target;
            Touch();
        }
    }

    private void ResetPractice()
    {
        PracticeState = MicrophoneConsent == MicrophoneConsent.Blocked && Step == OnboardingStep.Practice
            ? OnboardingPracticeState.CannotHear
            : OnboardingPracticeState.Waiting;
        PracticeSucceeded = false;
        PracticeOutcome = OnboardingPracticeOutcome.None;
        MissedTo = OnboardingTakeDelivery.None;
        _practiceBoxAtStart = string.Empty;
        _takeDelivery = OnboardingTakeDelivery.None;
        _takeFailed = false;
        _takeFailure = null;
        PracticeFailure = null;
    }

    private void ApplySelectedChoices(
        FinalAsrEngine? speechEngine = null,
        string? speechModelId = null,
        OnboardingPolishChoiceKind? polishChoice = null,
        string? egOneModelId = null,
        string? cloudModelId = null,
        bool updatePolish = false)
    {
        var targetSpeechEngine = speechEngine ?? Choices.SpeechEngine;
        var targetSpeechModelId = speechModelId ?? Choices.SpeechModelId;
        var speechChanged =
            targetSpeechEngine != Choices.SpeechEngine ||
            !string.Equals(targetSpeechModelId, Choices.SpeechModelId, StringComparison.Ordinal);

        var targetPolishChoice = updatePolish ? polishChoice!.Value : Choices.PolishChoice;
        var targetEgOneModelId = updatePolish ? egOneModelId : Choices.EgOneModelId;
        var targetCloudModelId = updatePolish ? cloudModelId : Choices.CloudModelId;
        var polishChanged = updatePolish && (
            targetPolishChoice != Choices.PolishChoice ||
            !string.Equals(targetEgOneModelId, Choices.EgOneModelId, StringComparison.Ordinal));

        Choices = Choices with
        {
            SpeechEngine = targetSpeechEngine,
            SpeechModelId = targetSpeechModelId,
            PolishChoice = targetPolishChoice,
            EgOneModelId = targetEgOneModelId,
            CloudModelId = targetCloudModelId,
        };

        if (speechChanged)
        {
            Engine = SpeechEngineReadiness.Preparing;
            Model = SpeechModelDelivery.Unknown;
            _startedDownloadThisVisit = false;
            CancelRequested = false;
        }

        if (polishChanged)
        {
            PolishModel = SpeechModelDelivery.Unknown;
            _startedDownloadThisVisit = false;
            CancelRequested = false;
        }
    }

    private void Touch() => UpdatedAtUtc = DateTimeOffset.UtcNow;
}
