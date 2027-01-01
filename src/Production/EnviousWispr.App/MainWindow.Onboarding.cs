using System.Globalization;
using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.ModelDelivery;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.Input;
using EnviousWispr.Services.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace EnviousWispr.App;

/// <summary>13-screen Fluent 2 onboarding walkthrough, checkpoint resume, key rehearsal, and dual model delivery.</summary>
public sealed partial class MainWindow
{
    private static readonly TimeSpan MicrophonePollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RehearsalHoldThreshold = TimeSpan.FromMilliseconds(260);
    private static readonly TimeSpan RehearsalDoubleTapWindow = TimeSpan.FromMilliseconds(480);
    private static readonly TimeSpan SlowPolishGateDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SlowDownloadBannerDelay = TimeSpan.FromSeconds(30);

    private readonly OnboardingFlow _onboarding = new();
    private readonly DispatcherTimer _onboardingMicrophonePoll = new() { Interval = MicrophonePollInterval };
    private readonly DispatcherTimer _onboardingKeyHoldTimer = new() { Interval = RehearsalHoldThreshold };
    private readonly DispatcherTimer _onboardingSlowPolishTimer = new() { Interval = SlowPolishGateDelay };
    private readonly DispatcherTimer _onboardingSlowDownloadTimer = new() { Interval = SlowDownloadBannerDelay };

    private OnboardingCheckpointStore? _onboardingCheckpointStore;
    private Task _checkpointWriteQueue = Task.CompletedTask;
    private bool _onboardingStateLoaded;
    private bool _onboardingCheckpointSuppress;
    private OnboardingStep? _onboardingUatPinnedStep;

    private string _onboardingEngineSentence = OnboardingCopy.StartingEngine;
    private SpeechEngineReadiness _latestEngineReadiness = SpeechEngineReadiness.Preparing;
    private FinalAsrEngine? _latestEngineReadinessEngine;
    private bool _finishingOnboarding;
    private ModelDeliveryPresentation? _onboardingModel;
    private MicrophoneReadiness? _onboardingMicrophone;
    private MicrophoneConsent _onboardingMicConsent = MicrophoneConsent.Unknown;
    private WindowsSetupRecommendation? _onboardingRecommendation;
    private OnboardingDownloadSnapshot? _onboardingDownloadSnapshot;

    private OnboardingLanguageRow[] _onboardingAllLanguageRows = [];
    private Border[] _onboardingProgressSegments = [];
    private Button[] _onboardingClosingDotButtons = [];
    private Border[] _onboardingClosingSegmentTracks = [];
    private Border[] _onboardingClosingSegmentFills = [];
    private ScaleTransform[] _onboardingClosingSegmentScales = [];
    private bool _onboardingClosingFilmWired;
    private string? _suggestedSystemLanguageCode;

    private OnboardingStep? _drawnStep;
    private OnboardingPracticeState? _drawnPractice;
    private OnboardingGateDecision? _drawnGate;
    private bool _onboardingFocusOrphaned;
    private readonly SetupLipsStateTracker _onboardingLipsTracker = new();

    private PolishProvider _onboardingCloudProvider = PolishProvider.OpenAI;
    private int _onboardingCloudCheckGeneration;
    private (string SpeechModelId, string? PolishModelId)? _activeRequestedDownloadPair;
    private bool _onboardingSeeAllCloudTab;
    private bool _onboardingOpenAiKeyEntered;
    private bool _windowInFront;
    private bool _onboardingIsUpdatingLanguageUi;
    private bool _onboardingIsUpdatingCards;
    private bool _onboardingIsUpdatingCloudModels;
    private bool _onboardingIsUpdatingPracticeMic;

    /// <summary>Whether an OpenAI key was pasted and saved during this Setup.</summary>
    internal bool OnboardingEnteredOpenAiKey => _onboardingOpenAiKeyEntered;

    private WindowsKeybindCaptureSession? _onboardingKeyCaptureSession;
    private bool _onboardingRehearsalKeyDown;
    private bool _onboardingHoldRehearsed;
    private bool _onboardingDoubleTapRehearsed;
    private DateTimeOffset? _onboardingLastTapUpUtc;
    private bool _onboardingSlowPolishCardVisible;
    private bool _onboardingSlowDownloadBannerVisible;
    private bool _onboardingPolishDeferredInPractice;
    private double _onboardingAudioRms;
    private bool _dictationActive;
    private string? _lastLanguageQuery;
    private string? _lastSelectedLanguageCode;

    /// <summary>Raised when setup asks the speech engine to re-initialize after failure.</summary>
    public event Action? TranscriptionRetryRequested;

    /// <summary>Raised when a live dictation finishes on the window so pending model switches can drain.</summary>
    public event Action? DictationEnded;

    /// <summary>Raised when onboarding asks to provision Speech and optional EG-1 models concurrently or sequentially.</summary>
    public event Action<string, string?, bool>? OnboardingDualDownloadRequested;

    /// <summary>Raised when onboarding cancels active dual downloads.</summary>
    public event Action? OnboardingDualDownloadCancelRequested;

    /// <summary>Raised when onboarding drops EG-1 so speech downloads can continue unaffected.</summary>
    public event Action? OnboardingDualDownloadSkipPolishRequested;

    /// <summary>Raised when onboarding retries failed/cancelled dual downloads.</summary>
    public event Action? OnboardingDualDownloadRetryRequested;

    /// <summary>Raised true while onboarding Screen 10 is actively listening for key rehearsal gestures.</summary>
    public event Action<bool>? OnboardingKeyRehearsalActiveChanged;

    /// <summary>Raised with the onboarding language selection while onboarding Practice is active, or null otherwise.</summary>
    public event Action<string?>? OnboardingPracticeLanguageOverrideChanged;

    /// <summary>Validates, persists, and rebinds the global recording key immediately during setup.</summary>
    public Func<string, DictationRecordingMode, Task<(bool Applied, string? Error)>>? ApplyOnboardingRecordingKey { get; set; }

    /// <summary>Applies selected speech/polish engines in the background when skipping the Downloads screen.</summary>
    public Func<FinalAsrEngine?, OnboardingPolishChoiceKind, string?, string?, Task<bool>>? ApplyOnboardingEnginesChoice { get; set; }

    /// <summary>Refreshes on-disk model probe state before deciding whether the Downloads screen can be skipped.</summary>
    public Func<FinalAsrEngine, string?, Task<(bool SpeechInstalled, bool PolishInstalled)>>? ProbeOnboardingModelsInstalled { get; set; }

    internal static SpeechModelDelivery ToSpeechModelDelivery(OnboardingDownloadStage stage) => stage switch
    {
        OnboardingDownloadStage.Pending => SpeechModelDelivery.Missing,
        OnboardingDownloadStage.Downloading => SpeechModelDelivery.Downloading,
        OnboardingDownloadStage.Activating => SpeechModelDelivery.Activating,
        OnboardingDownloadStage.Installed => SpeechModelDelivery.Installed,
        OnboardingDownloadStage.Cancelled => SpeechModelDelivery.Cancelled,
        OnboardingDownloadStage.Failed => SpeechModelDelivery.Failed,
        OnboardingDownloadStage.CannotDownload => SpeechModelDelivery.CannotDownload,
        _ => SpeechModelDelivery.Unknown,
    };

    internal void ObserveAudioLevelForOnboarding(double rootMeanSquare)
    {
        _onboardingAudioRms = Math.Clamp(rootMeanSquare, 0d, 1d);
    }

    internal void RequestOnboardingDualDownload(string speechModelId, string? polishModelId, bool parallelDownloads) =>
        OnboardingDualDownloadRequested?.Invoke(speechModelId, polishModelId, parallelDownloads);

    internal void CancelOnboardingDualDownload()
    {
        _activeRequestedDownloadPair = null;
        _onboardingSlowDownloadTimer.Stop();
        _onboardingSlowDownloadBannerVisible = false;
        OnboardingDualDownloadCancelRequested?.Invoke();
    }

    internal void SkipOnboardingPolishDownload()
    {
        if (_activeRequestedDownloadPair is { } pair)
        {
            _activeRequestedDownloadPair = (pair.SpeechModelId, null);
        }

        if (_onboardingDownloadSnapshot is { Polish: not null } snap)
        {
            var updatedPlan = snap.Plan with
            {
                PolishModelId = null,
                PolishTotalBytes = 0,
                PolishAlreadyInstalled = true,
                PolishDiskBytes = 0,
            };
            var speechReady = snap.Speech.Stage == OnboardingDownloadStage.Installed;
            var speechTotal = Math.Max(snap.Speech.TotalBytes, snap.Speech.CompletedBytes);
            var speechDone = speechReady ? speechTotal : snap.Speech.CompletedBytes;
            var percent = speechTotal > 0 ? Math.Clamp(100.0 * speechDone / speechTotal, 0d, 100d) : (speechReady ? 100d : 0d);
            var provisional = snap with
            {
                Plan = updatedPlan,
                Polish = null,
                CombinedPercent = percent,
                IsPolishReady = true,
                FailureMessage = snap.Speech.Stage is OnboardingDownloadStage.Failed
                    or OnboardingDownloadStage.CannotDownload
                    or OnboardingDownloadStage.Cancelled
                    ? snap.Speech.StatusDetail
                    : null,
            };
            _onboardingDownloadSnapshot = provisional with
            {
                BackgroundPillSummary = OnboardingDownloadCoordinator.FormatBackgroundPillSummary(provisional),
            };
        }

        _onboardingPolishDeferredInPractice = false;
        OnboardingDualDownloadSkipPolishRequested?.Invoke();
    }

    internal void RetryOnboardingDualDownload() =>
        OnboardingDualDownloadRetryRequested?.Invoke();

    internal void ObserveOnboardingDownloadSnapshot(OnboardingDownloadSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _onboardingDownloadSnapshot = snapshot;
        _onboarding.ReportModel(ToSpeechModelDelivery(snapshot.Speech.Stage));
        if (snapshot.Polish is { } polish)
        {
            _onboarding.ReportPolishModel(ToSpeechModelDelivery(polish.Stage));
            if (polish.Stage == OnboardingDownloadStage.Installed)
            {
                _onboardingPolishDeferredInPractice = false;
            }
        }

        if (!snapshot.IsRunning)
        {
            _onboardingSlowDownloadTimer.Stop();
            _onboardingSlowDownloadBannerVisible = false;
        }

        if (_onboarding.Step == OnboardingStep.GettingReady &&
            _onboardingUatPinnedStep != OnboardingStep.GettingReady &&
            _onboarding.TryAdvanceFromGate())
        {
            QueueOnboardingCheckpointSave();
        }

        RenderOnboarding();
    }

    public void SetTranscriptionReadiness(SpeechEngineReadiness readiness, FinalAsrEngine? engine = null)
    {
        _latestEngineReadiness = readiness;
        if (engine is { } knownEngine)
        {
            _latestEngineReadinessEngine = knownEngine;
        }

        // A reload keeps the last answer, so Live Preview does not ask for a model while one is loading.
        if (readiness != SpeechEngineReadiness.Preparing)
        {
            _livePreviewNoSpeechModel = readiness != SpeechEngineReadiness.Ready;
            RefreshLivePreviewSectionPresentation();
        }

        RefreshLanguageControls();
        RefreshTranscribeFilePage();
        UpdateSpeechLoadRetry();
        SyncLiveInventoryToOnboarding();
        if (_onboarding.Step == OnboardingStep.GettingReady &&
            _onboardingUatPinnedStep != OnboardingStep.GettingReady &&
            _onboarding.TryAdvanceFromGate())
        {
            QueueOnboardingCheckpointSave();
        }

        RenderOnboarding();
    }

    public void SetDictationActive(bool active)
    {
        var ended = _dictationActive && !active;
        _dictationActive = active;
        if (active)
        {
            // This takes back a file that has not been heard yet, too.
            _audioPlayback.Stop();
            _filePlayer?.Pause();
        }

        if (RunSetupAgainButton is not null)
        {
            RunSetupAgainButton.IsEnabled = !active;
        }

        var practiceText = OnboardingPracticeBox?.Text ?? string.Empty;
        if (ended)
        {
            DictationEnded?.Invoke();
        }

        // A press whose microphone would not start was never active; the practice take it showed ends here too.
        if (!active && (ended || _onboarding.TakeInFlight))
        {
            _onboarding.TakeEnded(practiceText, acceptChangedText: ended);

            if (_onboarding.PracticeState == OnboardingPracticeState.MissedTheBox
                && OnboardingView is { Visibility: Visibility.Visible }
                && OnboardingPracticeBox is not null)
            {
                OnboardingPracticeBox.Focus(FocusState.Programmatic);
            }
        }

        if (active)
        {
            _onboarding.TakeStarted(practiceText);
        }

        RenderOnboarding();
    }

    // The shortcut step tries the key only while Setup is in front; in any other program the key dictates.
    private void ReportOnboardingKeyRehearsal() =>
        OnboardingKeyRehearsalActiveChanged?.Invoke(
            _windowInFront &&
            OnboardingView is { Visibility: Visibility.Visible } &&
            _onboarding.Step == OnboardingStep.Key &&
            _onboardingKeyCaptureSession is null);

    private void ObserveStatusForOnboarding(DictationStatus status)
    {
        if (OnboardingView is not { Visibility: Visibility.Visible })
        {
            return;
        }

        if (_onboarding.Step == OnboardingStep.Practice && OnboardingPracticeBox is not null)
        {
            if (status.State == DictationOverlayState.Recording && !_onboarding.TakeInFlight)
            {
                _onboarding.TakeStarted(OnboardingPracticeBox.Text);
            }
            else if (status.State is DictationOverlayState.Error or DictationOverlayState.Distress
                or DictationOverlayState.Advisory)
            {
                // A blocked, muted or silent microphone is the person's to fix, so the pill's words go under the box.
                var ours = status is { State: DictationOverlayState.Error, ErrorVariant: RichErrorVariant.None };
                _onboarding.TakeFailed(ours ? null
                    : status.Subtitle is { } detail ? $"{status.Text}. {detail}" : status.Text);
            }
        }

        RenderOnboarding();
    }

    private void ObserveDeliveryForOnboarding(DeliveryLanding landing)
    {
        _onboarding.TakeDelivered(OnboardingTakeDeliveries.For(landing));
        RenderOnboarding();
    }

    private void ObserveModelForOnboarding(ModelDeliveryPresentation presentation)
    {
        if (presentation.Stage == SpeechModelDelivery.Unknown)
        {
            return;
        }

        _onboardingModel = presentation;
        SyncLiveInventoryToOnboarding();
        if (_onboarding.Step == OnboardingStep.GettingReady &&
            _onboardingUatPinnedStep != OnboardingStep.GettingReady &&
            _onboarding.TryAdvanceFromGate())
        {
            QueueOnboardingCheckpointSave();
        }

        RenderOnboarding();
    }

    private void ObserveMicrophoneForOnboarding(MicrophoneReadiness readiness, MicrophoneConsent consent)
    {
        _onboardingMicrophone = readiness;
        _onboardingMicConsent = consent;
        _onboarding.ReportMicrophone(consent);
        if (_onboarding.Step == OnboardingStep.GettingReady &&
            _onboardingUatPinnedStep != OnboardingStep.GettingReady &&
            _onboarding.TryAdvanceFromGate())
        {
            QueueOnboardingCheckpointSave();
        }

        RenderOnboarding();
    }

    private void ObserveRecordingKeyForOnboarding(string gesture, DictationRecordingMode mode)
    {
        _onboarding.ReportRecordingKey(gesture, mode);
        RenderOnboarding();
    }

    private void ObserveRecordingKeyProblemForOnboarding(string problem)
    {
        if (string.IsNullOrWhiteSpace(_onboarding.RecordingKey))
        {
            _onboarding.ReportRecordingKey(
                _settings.Preferences.Dictation.PushToTalkGesture,
                _settings.Preferences.Dictation.RecordingMode);
        }

        RenderOnboarding();
    }

    internal void ObserveOnboardingKeyRehearsalSignal(PushToTalkSignalEvent args)
    {
        if (OnboardingView is not { Visibility: Visibility.Visible } ||
            _onboarding.Step != OnboardingStep.Key ||
            _onboardingKeyCaptureSession is not null)
        {
            return;
        }

        if (args.Signal == PushToTalkSignal.Pressed)
        {
            if (args.IsHandsFree)
            {
                _onboardingRehearsalKeyDown = false;
                _onboardingKeyHoldTimer.Stop();
                _onboardingDoubleTapRehearsed = true;
                _onboarding.MarkKeyRehearsalCompleted();
            }
            else
            {
                _onboardingRehearsalKeyDown = true;
                _onboardingHoldRehearsed = true;
                _onboarding.MarkKeyRehearsalCompleted();
            }
        }
        else if (args.Signal == PushToTalkSignal.Released)
        {
            _onboardingRehearsalKeyDown = false;
            _onboardingKeyHoldTimer.Stop();
            _onboardingHoldRehearsed = true;
            _onboarding.MarkKeyRehearsalCompleted();
        }

        RenderOnboarding();
    }

    internal async Task InitializeOnboardingStateAsync()
    {
        EnsureOnboardingChromeBuilt();
        _onboardingCheckpointStore ??= OnboardingCheckpointStore.ForDataDirectory(_dataDirectory);
        _hardwareProfile = HardwareProfileSummary.GetCurrent();
        _suggestedSystemLanguageCode = SetupLanguageMetadata.ResolveSystemLanguageCode(CultureInfo.CurrentUICulture);
        _onboardingMicConsent = WindowsMicrophoneConsent.Read();
        _onboarding.ReportMicrophone(_onboardingMicConsent);

        var initialKey = string.IsNullOrWhiteSpace(_settings.Preferences.Dictation.PushToTalkGesture)
            ? DictationPreferences.Default.PushToTalkGesture
            : _settings.Preferences.Dictation.PushToTalkGesture;
        _onboarding.ReportRecordingKey(initialKey, _settings.Preferences.Dictation.RecordingMode);

        var pinnedUatStep = TryGetUatPinnedOnboardingStep();
        if (!_settings.HasCompletedOnboarding)
        {
            _onboardingCheckpointSuppress = true;
            try
            {
                var checkpointResult = await _onboardingCheckpointStore.LoadAsync().ConfigureAwait(true);
                var decision = _onboarding.Restore(checkpointResult.Checkpoint, hasCompletedOnboarding: false);
                var rec = ComputeOnboardingRecommendation(_onboarding.Choices.LanguageCode);
                _onboarding.ApplyRecommendation(rec, applyPrimaryChoices: !decision.ShouldResume);
                _onboardingRecommendation = rec;
                _onboardingResumed = decision.ShouldResume;

                if (decision.ShouldResume && TryGetCloudProvider(_onboarding.Choices.PolishChoice, out var savedCloud))
                {
                    _onboardingCloudProvider = savedCloud;
                    _onboardingSeeAllCloudTab = true;
                }

                if (pinnedUatStep is { } uatStep)
                {
                    _onboardingUatPinnedStep = uatStep;
                    _onboarding.ForceStepForUat(uatStep);
                }
            }
            finally
            {
                _onboardingCheckpointSuppress = false;
            }
        }

        _onboardingStateLoaded = true;
        SyncLiveInventoryToOnboarding();
        SyncOnboardingLipsBaselines();
        if (_onboardingUatPinnedStep is null &&
            _onboarding.Step >= OnboardingStep.Downloads &&
            _onboarding.Step < OnboardingStep.Closing)
        {
            StartOnboardingDownloadsIfNeeded();
            if (_onboarding.Model == SpeechModelDelivery.Installed &&
                _onboarding.Engine != SpeechEngineReadiness.Ready &&
                _onboarding.PolishModel == SpeechModelDelivery.Installed &&
                _settings.Preferences.Dictation.FinalEngine != _onboarding.Choices.SpeechEngine &&
                _onboardingDownloadSnapshot?.IsRunning != true &&
                ApplyOnboardingEnginesChoice is { } applyEngines)
            {
                _ = applyEngines(
                    _onboarding.Choices.SpeechEngine,
                    _onboarding.Choices.PolishChoice,
                    _onboarding.Choices.EgOneModelId,
                    _onboarding.Choices.CloudModelId);
            }
        }

        RenderOnboarding();
    }

    // Setup keeps the window until it is finished, so a page asked for meanwhile is answered inside Setup.
    private bool HeldForSetup()
    {
        if (OnboardingView?.Visibility != Visibility.Visible || _settings.HasCompletedOnboarding)
        {
            return false;
        }

        // A notice already there says something the person has nowhere else to read, so it stays.
        if (_pendingOnboardingReliabilityNotice is null)
        {
            SetOnboardingReliabilityNotice(Loc.T("Finish setting up EnviousWispr"), Loc.T("You can open that page once setup is done."));
        }

        return true;
    }

    /// <param name="startFrom">The saved settings when Setup runs again; null on a first run.</param>
    private void BeginOnboardingVisit(AppSettings? startFrom = null)
    {
        EnsureOnboardingChromeBuilt();
        _hardwareProfile ??= HardwareProfileSummary.GetCurrent();
        _suggestedSystemLanguageCode ??= SetupLanguageMetadata.ResolveSystemLanguageCode(CultureInfo.CurrentUICulture);
        _onboardingMicConsent = WindowsMicrophoneConsent.Read();

        CancelOnboardingKeyCapture();
        _onboardingDownloadSnapshot = null;
        _activeRequestedDownloadPair = null;
        _onboardingCloudCheckGeneration++;
        _onboardingHoldRehearsed = false;
        _onboardingDoubleTapRehearsed = false;
        _onboardingRehearsalKeyDown = false;
        _onboardingLastTapUpUtc = null;
        _onboardingSeeAllCloudTab = false;
        _onboardingOpenAiKeyEntered = false;
        _onboardingSlowPolishCardVisible = false;
        _onboardingSlowDownloadBannerVisible = false;
        _onboardingPolishDeferredInPractice = false;
        _onboardingAudioRms = 0d;
        _drawnStep = null;
        _drawnPractice = null;
        _drawnGate = null;
        BeginOnboardingUsageVisit(again: startFrom is not null);

        if (startFrom is null)
        {
            _onboarding.Begin();
        }
        else
        {
            _onboarding.BeginAgain(startFrom);
        }

        _onboarding.ReportMicrophone(_onboardingMicConsent);
        var activeKey = string.IsNullOrWhiteSpace(_settings.Preferences.Dictation.PushToTalkGesture)
            ? DictationPreferences.Default.PushToTalkGesture
            : _settings.Preferences.Dictation.PushToTalkGesture;
        _onboarding.ReportRecordingKey(activeKey, _settings.Preferences.Dictation.RecordingMode);

        var rec = ComputeOnboardingRecommendation(_onboarding.Choices.LanguageCode);
        _onboardingRecommendation = rec;
        _onboarding.ApplyRecommendation(rec, applyPrimaryChoices: startFrom is null);
        SyncOnboardingLipsBaselines();

        if (TryGetUatPinnedOnboardingStep() is { } uatStep)
        {
            _onboardingUatPinnedStep = uatStep;
            _onboarding.ForceStepForUat(uatStep);
        }
        else
        {
            _onboardingUatPinnedStep = null;
        }

        SyncLiveInventoryToOnboarding();

        if (OnboardingPracticeBox is not null)
        {
            OnboardingPracticeBox.Text = string.Empty;
        }

        if (OnboardingLanguageSearchBox is not null)
        {
            OnboardingLanguageSearchBox.Text = string.Empty;
        }

        _lastLanguageQuery = null;
        _lastSelectedLanguageCode = null;
        RenderOnboarding();
    }

    private void EnsureOnboardingChromeBuilt()
    {
        WatchOnboardingScreens();
        if (OnboardingRainbowLips is not null && OnboardingRainbowLips.VoiceLevelSource is null)
        {
            OnboardingRainbowLips.VoiceLevelSource = SampleOnboardingVoiceLevel;
        }

        if (_onboardingProgressSegments.Length == 0 && OnboardingProgressGrid is not null)
        {
            OnboardingProgressGrid.ColumnDefinitions.Clear();
            OnboardingProgressGrid.Children.Clear();
            var width = LayoutDouble("BrandOnboardingProgressSegmentWidth");
            var height = LayoutDouble("BrandOnboardingProgressSegmentHeight");
            var radius = new CornerRadius(height / 2.0);
            var segments = new Border[OnboardingFlow.PrimaryStepCount];
            for (var i = 0; i < OnboardingFlow.PrimaryStepCount; i++)
            {
                OnboardingProgressGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var segment = new Border
                {
                    Width = width,
                    Height = height,
                    CornerRadius = radius,
                };
                Grid.SetColumn(segment, i);
                OnboardingProgressGrid.Children.Add(segment);
                segments[i] = segment;
            }

            _onboardingProgressSegments = segments;
        }

        if (_onboardingClosingDotButtons.Length == 0 && OnboardingClosingDotsPanel is not null)
        {
            OnboardingClosingDotsPanel.ColumnDefinitions.Clear();
            OnboardingClosingDotsPanel.Children.Clear();
            var count = OnboardingClosingFilmEngine.SceneCount;
            var hitTestBrush = ResolveWindowThemeBrush("BrandHitTestBrush");
            var trackBrush = ResolveWindowThemeBrush("BrandDividerBrush");
            var fillBrush = ResolveWindowThemeBrush("BrandAccentSolidBrush");
            var dots = new Button[count];
            var tracks = new Border[count];
            var fills = new Border[count];
            var scales = new ScaleTransform[count];

            for (var i = 0; i < count; i++)
            {
                var sceneIndex = i;
                OnboardingClosingDotsPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var scale = new ScaleTransform { ScaleX = 0d };
                var fill = new Border
                {
                    Height = 4,
                    CornerRadius = new CornerRadius(2),
                    Background = fillBrush,
                    RenderTransformOrigin = new Point(0, 0.5),
                    RenderTransform = scale,
                };
                var track = new Border
                {
                    Height = 4,
                    CornerRadius = new CornerRadius(2),
                    Background = trackBrush,
                    Child = fill,
                };
                var button = new Button
                {
                    Tag = sceneIndex,
                    Background = hitTestBrush,
                    BorderThickness = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    MinWidth = 0,
                    MinHeight = 20,
                    Padding = new Thickness(0, 8, 0, 8),
                    Content = track,
                };
                var beatTitle = sceneIndex < OnboardingCopy.ClosingBeats.Count
                    ? OnboardingCopy.ClosingBeats[sceneIndex].Title
                    : Loc.Format("Scene {0}", sceneIndex + 1);
                AutomationProperties.SetName(button, Loc.Format("Scene {0} of {1}: {2}", sceneIndex + 1, count, beatTitle));
                button.Click += OnboardingClosingDot_Click;
                Grid.SetColumn(button, sceneIndex);
                OnboardingClosingDotsPanel.Children.Add(button);

                dots[sceneIndex] = button;
                tracks[sceneIndex] = track;
                fills[sceneIndex] = fill;
                scales[sceneIndex] = scale;
            }

            _onboardingClosingDotButtons = dots;
            _onboardingClosingSegmentTracks = tracks;
            _onboardingClosingSegmentFills = fills;
            _onboardingClosingSegmentScales = scales;
        }

        if (!_onboardingClosingFilmWired && OnboardingClosingFilm is not null)
        {
            _onboardingClosingFilmWired = true;
            OnboardingClosingFilm.FrameEvaluated += OnOnboardingClosingFilmFrameEvaluated;
            OnboardingClosingFilm.SceneChanged += OnOnboardingClosingFilmSceneChanged;
            OnboardingClosingFilm.PlaybackStateChanged += OnOnboardingClosingFilmPlaybackStateChanged;
            OnboardingClosingFilm.SceneAnnounced = Announce;
        }

        if (_onboardingAllLanguageRows.Length == 0)
        {
            _onboardingAllLanguageRows = LanguageCatalog.PickerEntries
                .Select(entry => new OnboardingLanguageRow(
                    entry.Code,
                    LanguageScreenNames.InList(entry),
                    entry.PickerSubtitle,
                    OnboardingLanguageModels(entry.Code)))
                .ToArray();
        }
    }

    private double SampleOnboardingVoiceLevel() =>
        _onboarding.Step == OnboardingStep.Practice && _onboarding.PracticeState == OnboardingPracticeState.Listening
            ? _onboardingAudioRms
            : 0d;

    private WindowsSetupRecommendation ComputeOnboardingRecommendation(string? selectedLanguageCode) =>
        WindowsSetupRecommender.RecommendForSetup(BuildSetupHardwareSnapshot(selectedLanguageCode));

    private void SyncLiveInventoryToOnboarding()
    {
        var speechState = ModelStateFor(_onboarding.Choices.SpeechEngine);

        if (speechState.IsInstalled)
        {
            _onboarding.ReportModel(SpeechModelDelivery.Installed);
            var selectedEngine = _onboarding.Choices.SpeechEngine;
            var readinessMatchesSelection = _settings.Preferences.Dictation.FinalEngine == selectedEngine &&
                _latestEngineReadinessEngine == selectedEngine;
            _onboarding.ReportEngine(readinessMatchesSelection
                ? _latestEngineReadiness
                : SpeechEngineReadiness.Preparing);
        }
        else if (speechState.DeliveryStage != SpeechModelDelivery.Unknown)
        {
            _onboarding.ReportModel(speechState.DeliveryStage);
            _onboarding.ReportEngine(speechState.DeliveryStage switch
            {
                SpeechModelDelivery.Downloading or SpeechModelDelivery.Activating => SpeechEngineReadiness.Preparing,
                SpeechModelDelivery.Failed or SpeechModelDelivery.CannotDownload => SpeechEngineReadiness.Unavailable,
                _ => SpeechEngineReadiness.NotInstalled,
            });
        }
        else
        {
            _onboarding.ReportModel(SpeechModelDelivery.Missing);
            _onboarding.ReportEngine(SpeechEngineReadiness.NotInstalled);
        }

        if (_onboarding.Choices.PolishChoice == OnboardingPolishChoiceKind.EgOne)
        {
            var egOneId = EgOneModelCatalog.NormalizeOrDefault(_onboarding.Choices.EgOneModelId);
            var egState = ResolveEgOneDisplayState(egOneId);
            if (egState.IsInstalled)
            {
                _onboarding.ReportPolishModel(SpeechModelDelivery.Installed);
                _onboardingPolishDeferredInPractice = false;
            }
            else if (egState.DeliveryStage != SpeechModelDelivery.Unknown)
            {
                _onboarding.ReportPolishModel(egState.DeliveryStage);
            }
            else
            {
                _onboarding.ReportPolishModel(SpeechModelDelivery.Missing);
            }
        }
        else
        {
            _onboarding.ReportPolishModel(SpeechModelDelivery.Installed);
        }
    }

    internal void OnboardingBackButton_Click(object sender, RoutedEventArgs e)
    {
        ForgetSetupRefusal();
        _onboardingUatPinnedStep = null;
        CancelOnboardingKeyCapture();
        if (_onboarding.GoBack())
        {
            QueueOnboardingCheckpointSave();
            RenderOnboarding();
        }
    }

    internal void OnboardingDownloadPillButton_Click(object sender, RoutedEventArgs e)
    {
        _onboardingUatPinnedStep = null;
        CancelOnboardingKeyCapture();
        _onboarding.OpenDownloads();
        QueueOnboardingCheckpointSave();
        RenderOnboarding();
    }

    internal async void FinishOnboardingButton_Click(object sender, RoutedEventArgs e)
    {
        ForgetSetupRefusal();
        _onboardingUatPinnedStep = null;
        CancelOnboardingKeyCapture();
        switch (_onboarding.Step)
        {
            case OnboardingStep.Welcome:
                _onboarding.AdvanceFromWelcome();
                QueueOnboardingCheckpointSave();
                RenderOnboarding();
                break;

            case OnboardingStep.Language:
                _onboarding.ContinueFromLanguage();
                QueueOnboardingCheckpointSave();
                RenderOnboarding();
                break;

            case OnboardingStep.SpeechPick:
            case OnboardingStep.SpeechCompare:
                _onboarding.ContinueFromSpeechPick();
                QueueOnboardingCheckpointSave();
                RenderOnboarding();
                break;

            case OnboardingStep.PolishIntro:
                _onboarding.ContinueFromPolishIntro();
                QueueOnboardingCheckpointSave();
                RenderOnboarding();
                break;

            case OnboardingStep.PolishSeeAll when _onboardingSeeAllCloudTab:
                if (await CommitOnboardingCloudChoiceAsync().ConfigureAwait(true))
                {
                    await AdvanceFromPolishChoiceAsync().ConfigureAwait(true);
                }

                break;

            case OnboardingStep.PolishPick:
            case OnboardingStep.PolishSeeAll:
                await AdvanceFromPolishChoiceAsync().ConfigureAwait(true);
                break;

            case OnboardingStep.Downloads:
                _onboarding.ContinueFromDownloads();
                QueueOnboardingCheckpointSave();
                RenderOnboarding();
                break;

            case OnboardingStep.Permissions:
                var consent = WindowsMicrophoneConsent.Read();
                _onboardingMicConsent = consent;
                if (_onboarding.ContinueFromPermissions(consent))
                {
                    QueueOnboardingCheckpointSave();
                }

                RenderOnboarding();
                break;

            case OnboardingStep.Key:
                SyncLiveInventoryToOnboarding();
                _onboarding.ContinueFromKey();
                QueueOnboardingCheckpointSave();
                RenderOnboarding();
                break;

            case OnboardingStep.GettingReady:
                if (_onboarding.TryAdvanceFromGate())
                {
                    QueueOnboardingCheckpointSave();
                }
                else if (TrySkipAheadWithDeferredPolish())
                {
                    QueueOnboardingCheckpointSave();
                }
                else if (TryContinueWithoutFailedPolishFromGate())
                {
                    QueueOnboardingCheckpointSave();
                }
                else if (_onboarding.Model == SpeechModelDelivery.Installed &&
                         _settings.Preferences.Dictation.FinalEngine != _onboarding.Choices.SpeechEngine &&
                         _onboardingDownloadSnapshot?.IsRunning != true &&
                         ApplyOnboardingEnginesChoice is { } applySelected)
                {
                    _onboarding.RetrySetup();
                    _ = applySelected(
                        _onboarding.Choices.SpeechEngine,
                        _onboarding.Choices.PolishChoice,
                        _onboarding.Choices.EgOneModelId,
                        _onboarding.Choices.CloudModelId);
                }
                else
                {
                    _onboarding.RetrySetup();
                    RetryOnboardingDualDownload();
                }

                RenderOnboarding();
                break;

            case OnboardingStep.Practice:
                if (_onboarding.ContinueFromPractice())
                {
                    QueueOnboardingCheckpointSave();
                    RenderOnboarding();
                }
                else if (_onboarding.MayFinish(OnboardingExit.SkipPractice))
                {
                    _onboarding.SkipPractice();
                    QueueOnboardingCheckpointSave();
                    RenderOnboarding();
                }

                break;

            case OnboardingStep.Closing:
                await FinishOnboardingAsync().ConfigureAwait(true);
                break;
        }
    }

    internal async void OnboardingSkipButton_Click(object sender, RoutedEventArgs e)
    {
        ForgetSetupRefusal();
        _onboardingUatPinnedStep = null;
        CancelOnboardingKeyCapture();
        switch (_onboarding.Step)
        {
            case OnboardingStep.PolishIntro:
                _onboarding.ContinueFromPolishIntro();
                _onboarding.SelectPolish(OnboardingPolishChoiceKind.None);
                await AdvanceFromPolishChoiceAsync().ConfigureAwait(true);
                break;

            case OnboardingStep.Practice:
                if (_onboarding.SkipPractice())
                {
                    QueueOnboardingCheckpointSave();
                    RenderOnboarding();
                }

                break;

            case OnboardingStep.GettingReady:
                _ = TryContinueWithoutFailedPolishFromGate() || TryDropPolishAndAdvanceFromGate();
                QueueOnboardingCheckpointSave();
                RenderOnboarding();
                break;
        }
    }

    internal async void RunSetupAgainButton_Click(object sender, RoutedEventArgs e)
    {
        if (_dictationActive)
        {
            return;
        }

        if (!await UpdateSettingsAsync(OnboardingFlow.Restarted).ConfigureAwait(true))
        {
            if (ExplainNotSaved() is null)
            {
                ShowMessage(
                    Loc.T("Setup could not be restarted"),
                    _whyNotSaved ?? Loc.T("Your settings could not be saved just now. Nothing was changed; try again in a moment."),
                    InfoBarSeverity.Warning);
            }

            return;
        }

        await ClearOnboardingCheckpointAsync().ConfigureAwait(true);
        ShowOnboarding(show: true, startFrom: _settings);
        // Saved now, so closing the app on the first screen still resumes with these choices.
        QueueOnboardingCheckpointSave();
    }

    private async Task FinishOnboardingAsync()
    {
        if (_finishingOnboarding)
        {
            return;
        }

        _finishingOnboarding = true;
        FinishOnboardingButton.IsEnabled = false;
        try
        {
            var choices = _onboarding.Choices;
            var openAiKeyStored = _session.Provider.KeyStatus(PolishProvider.OpenAI) == ApiKeyReadStatus.Found;
            var saved = await TrySaveAsync(
                current => OnboardingFlow.WithChoices(
                    OnboardingFlow.Completed(current),
                    choices,
                    (provider, mode) => _session.Provider.SuggestedModel(provider, mode, current.Preferences.Polish) ??
                        (ProviderSettingsPresenter.IsCloudProvider(provider) ? GetDefaultCloudModelFallback(provider) : null),
                    openAiKeyStored,
                    _onboardingOpenAiKeyEntered),
                Loc.T("Setup complete"),
                Loc.T("Your choices were saved on this PC.")).ConfigureAwait(true);
            if (!saved)
            {
                return;
            }

            ReportOnboardingCompleted(choices);

            // Only after the save: this takes the closing film down, and a refused save leaves the screen as it was.
            StopOnboardingTimers();
            CancelOnboardingKeyCapture();
            OnboardingKeyRehearsalActiveChanged?.Invoke(false);
            OnboardingPracticeLanguageOverrideChanged?.Invoke(null);

            if (_onboarding.Step == OnboardingStep.Closing)
            {
                _onboarding.CompleteClosing();
            }

            await ClearOnboardingCheckpointAsync().ConfigureAwait(true);
            ApplySettingsToControls();
            // What Setup said does not come back when Setup is run again.
            ClearOnboardingReliabilityNotice();
            ShowOnboarding(show: false);
            ProductNavigation.SelectedItem = HistoryNavItem;
            ProductNavigation.UpdateLayout(); // Only just shown: it refuses the focus until it is laid out (#798).
            HistoryNavItem.Focus(FocusState.Programmatic);
        }
        finally
        {
            _finishingOnboarding = false;
            if (OnboardingView is { Visibility: Visibility.Visible })
            {
                DrawOnboardingFooter(_onboarding.Step);
            }
        }
    }

    private void QueueOnboardingCheckpointSave()
    {
        if (!_onboardingStateLoaded ||
            _onboardingCheckpointSuppress ||
            _onboardingUatPinnedStep.HasValue ||
            _settings.HasCompletedOnboarding ||
            _onboarding.Step is OnboardingStep.Done)
        {
            return;
        }

        _onboardingCheckpointStore ??= OnboardingCheckpointStore.ForDataDirectory(_dataDirectory);
        var store = _onboardingCheckpointStore;
        var snapshot = _onboarding.ToCheckpoint();
        _checkpointWriteQueue = _checkpointWriteQueue.ContinueWith(
            async _ =>
            {
                try
                {
                    await store.SaveAsync(snapshot).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
                {
                }
            },
            TaskScheduler.Default).Unwrap();
    }

    private async Task ClearOnboardingCheckpointAsync()
    {
        _onboardingCheckpointStore ??= OnboardingCheckpointStore.ForDataDirectory(_dataDirectory);
        try
        {
            await _checkpointWriteQueue.ConfigureAwait(true);
            await _onboardingCheckpointStore.ClearAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
        }
    }
}
