using System.Diagnostics;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.NoteApps;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Services.Diagnostics;

/// <summary>How a model download attempt ended.</summary>
public enum UsageModelResult
{
    Ok,
    Failed,
    Cancelled,
}

/// <summary>Why an update attempt ended without the new version.</summary>
public enum UsageUpdateFailure
{
    DownloadFailed,
    Unverified,
    NotUnpacked,
    NotInstalled,
    Busy,
    Cancelled,
    AppClosed,
    Failed,
}

/// <summary>What asked for an update to be installed.</summary>
public enum UpdateInstallSource
{
    Button,
    Automatic,
}

/// <summary>Why automatic updates stopped trying a version, which is then offered openly.</summary>
public enum AutomaticUpdateEnd
{
    DownloadFailed,
    Unverified,
    NotUnpacked,
    WaitedTooLong,
}

/// <summary>
/// Coordinates PostHog usage metrics and Sentry crash/error reporting on Windows.
/// Observes lifecycle transitions, pipeline diagnostic records, settings changes, worker abnormal exits,
/// and unhandled exception hooks without touching user content.
/// </summary>
public sealed class WindowsObservabilityService : IAsyncDisposable
{
    private readonly PostHogTelemetryClient _postHog;
    private readonly SentryCrashClient _sentry;
    private readonly WindowsObservabilityIdentity _identity;
    private readonly Lock _lock = new();

    private AppSettings _currentSettings = AppSettings.Default;
    private bool _processHandlersAttached;
    private bool _disposed;

    // One visit to setup: a first run, a resumed one, or Run setup again.
    private readonly HashSet<OnboardingStep> _setupScreensSeen = [];
    private Stopwatch? _setupClock;
    private OnboardingStep _setupScreen;
    private bool _setupAgain;

    // An update attempt that has started and not ended. Exactly one ending is counted for it.
    private bool _updateAttemptOpen;
    private string? _updateAttemptFrom;
    private UpdateInstallSource _updateAttemptSource;

    // Said once in one run of the app: an offered version, and a check that keeps failing.
    private readonly HashSet<string> _updatesOffered = new(StringComparer.Ordinal);
    private bool _updateCheckFailingSaid;

    public WindowsObservabilityService(
        PostHogTelemetryClient postHog,
        SentryCrashClient sentry,
        WindowsObservabilityIdentity identity,
        AppSettings? initialSettings = null)
    {
        ArgumentNullException.ThrowIfNull(postHog);
        ArgumentNullException.ThrowIfNull(sentry);
        ArgumentNullException.ThrowIfNull(identity);

        _postHog = postHog;
        _sentry = sentry;
        _identity = identity;
        if (initialSettings is not null)
        {
            _currentSettings = initialSettings;
        }
    }

    public PostHogTelemetryClient PostHog => _postHog;

    public SentryCrashClient Sentry => _sentry;

    public WindowsObservabilityIdentity Identity => _identity;

    public bool LaunchedCrashReports => _sentry.LaunchedCrashReports;

    public bool NeedsCrashReportsRestart(bool storedSendCrashReports) =>
        _sentry.NeedsRestart(storedSendCrashReports);

    public static WindowsObservabilityService CreateFromEnvironment(
        string dataDirectory,
        WindowsObservabilityIdentity identity,
        ObservabilityPreferences preferences,
        HttpMessageHandler? postHogHandler = null,
        HttpMessageHandler? sentryHandler = null,
        bool startBackgroundFlushLoop = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(preferences);

        var keys = ObservabilityKeyResolver.Resolve();
        var postHog = new PostHogTelemetryClient(
            apiKey: keys.PostHogApiKey,
            host: keys.PostHogHost,
            dataDirectory: dataDirectory,
            identity: identity,
            usageMetricsEnabled: preferences.ShareAnonymousTelemetry,
            messageHandler: postHogHandler,
            startBackgroundFlushLoop: startBackgroundFlushLoop);

        var sentry = new SentryCrashClient(
            dsn: keys.SentryDsn,
            identity: identity,
            sendCrashReportsAtLaunch: preferences.SendCrashReports,
            usageMetricsEnabled: preferences.ShareAnonymousTelemetry,
            postHogDistinctId: postHog.DistinctId,
            messageHandler: sentryHandler);

        return new WindowsObservabilityService(postHog, sentry, identity);
    }

    /// <summary>
    /// Attaches <see cref="AppDomain.CurrentDomain.UnhandledException"/> and
    /// <see cref="TaskScheduler.UnobservedTaskException"/> hooks once per instance.
    /// </summary>
    public void AttachProcessExceptionHandlers()
    {
        lock (_lock)
        {
            if (_processHandlersAttached || _disposed)
            {
                return;
            }

            _processHandlersAttached = true;
        }

        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnTaskSchedulerUnobservedTaskException;
    }

    public void ApplySettings(AppSettings settings, bool emitSettingsChangedEvent)
    {
        ArgumentNullException.ThrowIfNull(settings);
        AppSettings previous;
        lock (_lock)
        {
            previous = _currentSettings;
            _currentSettings = settings;
        }

        var observability = settings.Observability ?? ObservabilityPreferences.Default;
        _postHog.SetUsageMetricsEnabled(observability.ShareAnonymousTelemetry);
        _sentry.UpdateUsageMetricsState(observability.ShareAnonymousTelemetry, _postHog.DistinctId);

        var engineTag = settings.Preferences.Dictation.FinalEngine.ToString().ToLowerInvariant();
        _sentry.SetTag("runtime.asr_engine", engineTag);

        if (emitSettingsChangedEvent && !Equals(previous.Preferences, settings.Preferences))
        {
            RecordSettingsChanged(settings.Preferences);
        }
    }

    public bool RecordAppLaunched(
        HardwareSnapshot? hardware,
        bool isFreshInstall,
        bool aiCapable,
        bool aiEnabled,
        string? speechModelsInstalled = null,
        string? runtimeAcceleration = null)
    {
        var gpuVendors = FormatGpuVendors(hardware);
        var acceleration = !string.IsNullOrWhiteSpace(runtimeAcceleration)
            ? runtimeAcceleration!
            : DeriveAcceleration(hardware);
        var asrEngine = _currentSettings.Preferences.Dictation.FinalEngine.ToString().ToLowerInvariant();

        _sentry.UpdateRuntimeScope(asrEngine, acceleration, gpuVendors);
        _sentry.AddBreadcrumb("lifecycle", "Application launched", "info", new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["fresh_install"] = isFreshInstall,
            ["acceleration"] = acceleration,
            ["gpu_vendors"] = gpuVendors,
        });

        var props = BuildAppLaunchedProperties(
            _identity,
            hardware,
            isFreshInstall,
            aiCapable,
            aiEnabled,
            speechModelsInstalled,
            acceleration,
            gpuVendors);
        return _postHog.Capture("app.launched", props);
    }

    public static Dictionary<string, object?> BuildAppLaunchedProperties(
        WindowsObservabilityIdentity identity,
        HardwareSnapshot? hardware,
        bool isFreshInstall,
        bool aiCapable,
        bool aiEnabled,
        string? speechModelsInstalled = null,
        string? runtimeAcceleration = null,
        string? gpuVendorsOverride = null)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var gpuVendors = gpuVendorsOverride ?? FormatGpuVendors(hardware);
        var acceleration = runtimeAcceleration ?? DeriveAcceleration(hardware);
        var cudaAvailable = hardware is not null && hardware.Cuda.IsDriverAvailable && hardware.Cuda.DeviceCount > 0;
        var directMlAvailable = hardware?.IsDirectMlRuntimeAvailable == true;

        var props = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["version"] = identity.AppVersion,
            ["build"] = identity.OsBuild,
            ["os_version"] = identity.OsVersion,
            ["hardware"] = FormatArchitecture(hardware?.Architecture),
            ["cpu_vendor"] = FormatCpuVendor(hardware?.ProcessorVendor),
            ["physical_core_bucket"] = FormatCoreBucket(hardware?.PhysicalCoreCount),
            ["ram_gb_bucket"] = FormatRamBucket(hardware?.TotalPhysicalMemoryBytes),
            ["gpu_vendors"] = gpuVendors,
            ["cuda_available"] = cudaAvailable,
            ["directml_available"] = directMlAvailable,
            ["runtime_acceleration"] = acceleration,
            ["is_fresh_install"] = isFreshInstall,
            ["ai_capable"] = aiCapable,
            ["ai_enabled"] = aiEnabled,
        };

        if (!string.IsNullOrWhiteSpace(speechModelsInstalled))
        {
            props["speech_models_installed"] = speechModelsInstalled;
        }

        if (FormatSystemMemoryGb(hardware?.TotalPhysicalMemoryBytes) is { } systemMemoryGb)
        {
            props["system_memory_gb"] = systemMemoryGb;
        }

        return props;
    }

    public bool RecordDictationCompleted(
        string inputMode,
        string asrBackend,
        string llmProvider,
        string deliveryOutcome,
        long? elapsedMs = null,
        string? recognitionLanguage = null)
    {
        var props = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["result"] = "success",
            ["input_mode"] = inputMode,
            ["asr_backend"] = asrBackend,
            ["llm_provider"] = llmProvider,
            ["delivery_outcome"] = deliveryOutcome,
        };

        if (elapsedMs is { } ms and >= 0)
        {
            props["elapsed_ms"] = ms;
            props["e2e_seconds"] = ms / 1000.0;
        }

        if (!string.IsNullOrWhiteSpace(recognitionLanguage))
        {
            props["recognition_language"] = recognitionLanguage;
        }

        _sentry.AddBreadcrumb("dictation", "Dictation completed", "info", props);
        return _postHog.Capture("dictation.completed", props);
    }

    public bool RecordDictationCanceled(
        string inputMode,
        string asrBackend,
        long? elapsedMs = null)
    {
        var props = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["input_mode"] = inputMode,
            ["asr_backend"] = asrBackend,
        };

        if (elapsedMs is { } ms and >= 0)
        {
            props["elapsed_ms"] = ms;
        }

        _sentry.AddBreadcrumb("dictation", "Dictation canceled", "info", props);
        return _postHog.Capture("dictation.canceled", props);
    }

    public bool RecordPipelineFailed(
        string stage,
        AppFailureCategory failureCategory,
        AppErrorCode? errorCode = null,
        string? asrBackend = null,
        string? provider = null,
        long? elapsedMs = null)
    {
        var props = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["stage"] = stage,
            ["failure_category"] = failureCategory.ToString(),
        };

        if (errorCode is { } code)
        {
            props["error_code"] = code.ToString();
        }

        if (!string.IsNullOrWhiteSpace(asrBackend))
        {
            props["asr_backend"] = asrBackend;
        }

        if (!string.IsNullOrWhiteSpace(provider))
        {
            props["provider"] = provider;
        }

        if (elapsedMs is { } ms and >= 0)
        {
            props["elapsed_ms"] = ms;
        }

        _sentry.AddBreadcrumb(stage, $"Pipeline failed: {failureCategory}", "error", props);
        return _postHog.Capture("pipeline.failed", props);
    }

    public bool RecordLlmPolishCompleted(
        string provider,
        long? elapsedMs = null,
        string result = "success")
    {
        var props = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["provider"] = provider,
            ["result"] = result,
        };

        if (elapsedMs is { } ms and >= 0)
        {
            props["elapsed_ms"] = ms;
            props["latency_seconds"] = ms / 1000.0;
        }

        _sentry.AddBreadcrumb("polish", "LLM polish completed", "info", props);
        return _postHog.Capture("llm.polish_completed", props);
    }

    public bool RecordLlmPolishFailed(
        string provider,
        AppFailureCategory failureCategory,
        AppErrorCode? errorCode = null,
        long? elapsedMs = null)
    {
        var props = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["provider"] = provider,
            ["result"] = "failed",
            ["failure_category"] = failureCategory.ToString(),
        };

        if (errorCode is { } code)
        {
            props["error_code"] = code.ToString();
        }

        if (elapsedMs is { } ms and >= 0)
        {
            props["elapsed_ms"] = ms;
            props["latency_seconds"] = ms / 1000.0;
        }

        _sentry.AddBreadcrumb("polish", "LLM polish failed", "warning", props);
        return _postHog.Capture("llm.polish_failed", props);
    }

    public bool RecordSettingsChanged(UserPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var props = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["final_engine"] = preferences.Dictation.FinalEngine.ToString().ToLowerInvariant(),
            ["recording_mode"] = preferences.Dictation.RecordingMode.ToString().ToLowerInvariant(),
            ["live_preview_enabled"] = preferences.LivePreviewEnabled,
            ["live_preview_engine"] = preferences.LivePreviewEngine.ToString().ToLowerInvariant(),
            ["polish_provider"] = preferences.Polish.Provider.ToString().ToLowerInvariant(),
            ["english_spelling"] = preferences.Dictation.EnglishSpelling.ToString().ToLowerInvariant(),
            ["whisper_language"] = LanguageCatalog.NormalizeOrDefault(preferences.Dictation.WhisperLanguage),
            ["history_enabled"] = preferences.History.IsEnabled,
            ["casual_mode_enabled"] = preferences.Dictation.CasualModeEnabled,
            ["escape_recovery_enabled"] = preferences.Dictation.EscapeRecoveryEnabled,
            ["auto_stop_enabled"] = preferences.Dictation.AutoStopEnabled,
            ["copy_instead_of_paste"] = preferences.CopyInsteadOfPaste,
        };

        _sentry.AddBreadcrumb("settings", "Settings changed", "info", props);
        return _postHog.Capture("settings.changed", props);
    }

    public const string FileImportJourneyEventName = "file_import_journey";

    public bool CaptureFileImportJourney(FileImportJourneySummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        return _postHog.Capture(FileImportJourneyEventName, summary.ToProperties());
    }

    public bool RecordMeetingCallerObserved(bool callerRead, bool hasSpeakerNames)
    {
        var props = BuildMeetingCallerObservedProperties(callerRead, hasSpeakerNames);
        _sentry.AddBreadcrumb("meetings", "Meeting caller inspected", "info", props);
        return _postHog.Capture("meeting.caller_observed", props);
    }

    public static Dictionary<string, object?> BuildMeetingCallerObservedProperties(
        bool callerRead,
        bool hasSpeakerNames)
    {
        var props = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["caller_read"] = callerRead,
        };

        if (callerRead && hasSpeakerNames)
        {
            props["speaker_names_surface"] = "google_voice";
        }

        return props;
    }

    /// <summary>One finished send or update of a meeting note: where to, which, and how it ended. Ref: #842.</summary>
    public bool RecordMeetingNoteSent(NoteSendEvent sent) =>
        _postHog.Capture("meeting.note_sent", BuildMeetingNoteSentProperties(sent));

    public static Dictionary<string, object?> BuildMeetingNoteSentProperties(NoteSendEvent sent)
    {
        ArgumentNullException.ThrowIfNull(sent);
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["note_app"] = sent.App switch
            {
                NoteApp.Notion => "notion",
                NoteApp.OneNote => "onenote",
                _ => "obsidian",
            },
            ["action"] = sent.IsUpdate ? "updated" : "sent",
            ["result"] = sent.Outcome == NoteSendOutcome.Done ? "done" : sent.Reason switch
            {
                NoteSendReason.NotSetUp => "not_set_up",
                NoteSendReason.NothingToSend => "nothing_to_send",
                NoteSendReason.VaultMissing => "vault_missing",
                NoteSendReason.FolderMissing => "folder_missing",
                NoteSendReason.PlaceReadOnly => "place_read_only",
                NoteSendReason.NoteLocked => "note_locked",
                NoteSendReason.WriteFailed => "write_failed",
                NoteSendReason.NoteMissing => "note_missing",
                NoteSendReason.TimedOut => "timed_out",
                NoteSendReason.Unsure => "unsure",
                NoteSendReason.RecordNotSaved => "record_not_saved",
                NoteSendReason.NewerVersion => "newer_version",
                NoteSendReason.SignedOut => "signed_out",
                NoteSendReason.NotAllowed => "not_allowed",
                NoteSendReason.OtherWorkspace => "other_workspace",
                NoteSendReason.HasOtherPages => "has_other_pages",
                NoteSendReason.TooLong => "too_long",
                NoteSendReason.SignInUnreadable => "sign_in_unreadable",
                NoteSendReason.AppMissing => "app_missing",
                _ => sent.Outcome switch
                {
                    NoteSendOutcome.Conflict => "conflict",
                    NoteSendOutcome.Unsure => "unsure",
                    _ => "failed",
                },
            },
        };
    }

    public async Task<Guid?> RecordRuntimeWorkerFailedAsync(
        string asrBackend,
        int? exitCode = null,
        AppErrorCode? errorCode = null,
        CancellationToken cancellationToken = default)
    {
        var props = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["role"] = "runtime_worker",
            ["asr_backend"] = asrBackend,
            ["failure_category"] = AppFailureCategory.RuntimeWorker.ToString(),
        };

        if (exitCode is { } code)
        {
            props["exit_code"] = code;
        }

        if (errorCode is { } err)
        {
            props["error_code"] = err.ToString();
        }

        _postHog.Capture("runtime_worker.failed", props);
        _sentry.AddBreadcrumb("runtime_worker", "Owned runtime worker failed", "warning", props);

        return await _sentry.CaptureEventAsync(
            new SentryCaptureEvent(
                Level: "warning",
                Message: "Owned runtime worker process failed; underlying cause unknown",
                Tags: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["process.role"] = "runtime_worker",
                    ["diagnostic.kind"] = "child_exit",
                    ["error.category"] = "child_process_failed",
                },
                Extra: props,
                Fingerprint: ["handled_error", "child_process_failed", "runtime_worker", _identity.Environment]),
            cancellationToken).ConfigureAwait(false);
    }

    public Task<Guid?> CaptureInterruptedDictationNoteAsync(
        bool previousRunWasDictating,
        CancellationToken cancellationToken = default)
    {
        var category = previousRunWasDictating ? "transcription_interrupted" : "previous_run_interrupted";
        _sentry.AddBreadcrumb("recovery", $"Prior run interrupted (was_dictating={previousRunWasDictating})", "warning");
        return _sentry.CaptureEventAsync(
            new SentryCaptureEvent(
                Level: previousRunWasDictating ? "error" : "warning",
                Message: $"{category}: PreviousRunInterrupted",
                Tags: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["diagnostic.kind"] = category,
                    ["error.category"] = category,
                },
                Extra: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["previous_run_was_dictating"] = previousRunWasDictating,
                },
                Fingerprint: ["handled_error", category, _identity.Environment]),
            cancellationToken);
    }

    private static readonly TimeSpan DefaultUnhandledFlushTimeout = TimeSpan.FromSeconds(2);

    public Task<Guid?> CaptureUnhandledExceptionAsync(
        Exception exception,
        string mechanismType = "unhandled_exception",
        bool handled = false,
        string level = "fatal",
        CancellationToken cancellationToken = default) =>
        _sentry.CaptureExceptionAsync(
            exception,
            mechanismType: mechanismType,
            handled: handled,
            level: level,
            cancellationToken: cancellationToken);

    public Guid? CaptureUnhandledExceptionBlocking(
        Exception exception,
        string mechanismType = "unhandled_exception",
        bool handled = false,
        string level = "fatal",
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var effectiveTimeout = timeout ?? DefaultUnhandledFlushTimeout;
        try
        {
            using var cts = new CancellationTokenSource(effectiveTimeout);
            var token = cts.Token;
            return Task.Run(
                    () => CaptureUnhandledExceptionAsync(
                        exception,
                        mechanismType: mechanismType,
                        handled: handled,
                        level: level,
                        cancellationToken: token),
                    CancellationToken.None)
                .GetAwaiter()
                .GetResult();
        }
        catch
        {
            // Never throw from a fatal crash handler path.
            return null;
        }
    }

    /// <summary>
    /// Bridges typed <see cref="PrivacySafeDiagnosticRecord"/> emissions from <see cref="PrivacySafeObservabilityLogger"/>
    /// into PostHog usage metrics and Sentry breadcrumbs/warnings.
    /// </summary>
    public void ObserveDiagnosticRecord(PrivacySafeDiagnosticRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        AppSettings settingsSnapshot;
        lock (_lock)
        {
            settingsSnapshot = _currentSettings;
        }

        var inputMode = settingsSnapshot.Preferences.Dictation.RecordingMode == DictationRecordingMode.Toggle
            ? "toggle"
            : "push_to_talk";
        var asrBackend = (record.Engine?.ToString() ?? settingsSnapshot.Preferences.Dictation.FinalEngine.ToString())
            .ToLowerInvariant();
        var llmProvider = (record.Provider?.ToString() ?? settingsSnapshot.Preferences.Polish.Provider.ToString())
            .ToLowerInvariant();

        switch (record.Event)
        {
            case AppEventCode.DictationCompleted:
                RecordDictationCompleted(
                    inputMode: inputMode,
                    asrBackend: asrBackend,
                    llmProvider: llmProvider,
                    deliveryOutcome: record.TakeOutcome == DictationTakeOutcome.ClipboardOnly
                        ? "clipboard_only"
                        : "pasted",
                    elapsedMs: record.ElapsedMilliseconds,
                    recognitionLanguage: record.RecognitionLanguage?.ToString().ToLowerInvariant());
                break;

            case AppEventCode.DictationCancelled:
                RecordDictationCanceled(
                    inputMode: inputMode,
                    asrBackend: asrBackend,
                    elapsedMs: record.ElapsedMilliseconds);
                break;

            case AppEventCode.PolishCompleted:
                RecordLlmPolishCompleted(
                    provider: llmProvider,
                    elapsedMs: record.ElapsedMilliseconds,
                    result: "success");
                break;

            case AppEventCode.PolishDegraded:
            case AppEventCode.PolishOutputRefused:
                RecordLlmPolishFailed(
                    provider: llmProvider,
                    failureCategory: record.Failure,
                    errorCode: record.ErrorCode,
                    elapsedMs: record.ElapsedMilliseconds);
                break;

            case AppEventCode.DictationTranscriptionFailed:
                RecordPipelineFailed(
                    stage: "transcription",
                    failureCategory: record.Failure,
                    errorCode: record.ErrorCode,
                    asrBackend: asrBackend,
                    elapsedMs: record.ElapsedMilliseconds);
                break;

            case AppEventCode.TextDeliveryFailed:
                RecordPipelineFailed(
                    stage: "delivery",
                    failureCategory: record.Failure,
                    errorCode: record.ErrorCode,
                    asrBackend: asrBackend,
                    elapsedMs: record.ElapsedMilliseconds);
                break;

            case AppEventCode.DictationSessionFailed:
                RecordPipelineFailed(
                    stage: "session",
                    failureCategory: record.Failure,
                    errorCode: record.ErrorCode,
                    asrBackend: asrBackend,
                    elapsedMs: record.ElapsedMilliseconds);
                break;

            case AppEventCode.LivePreviewStarted:
                _postHog.Capture("live_preview.outcome", new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["engine"] = settingsSnapshot.Preferences.LivePreviewEngine.ToString().ToLowerInvariant(),
                    ["outcome"] = "started",
                });
                break;

            case AppEventCode.LivePreviewFailed:
            case AppEventCode.LivePreviewAborted:
                _postHog.Capture("live_preview.outcome", new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["engine"] = settingsSnapshot.Preferences.LivePreviewEngine.ToString().ToLowerInvariant(),
                    ["outcome"] = record.Event == AppEventCode.LivePreviewAborted ? "aborted" : "failed",
                });
                break;
        }
    }

    /// <summary>Setup is shown from its first screen, so the clock and the screens seen start over.</summary>
    public void BeginOnboardingVisit(bool again)
    {
        lock (_lock)
        {
            _setupClock = null;
            _setupScreensSeen.Clear();
            _setupAgain = again;
        }
    }

    /// <summary>A setup screen is on the glass. Says nothing for a screen already reported in this visit.</summary>
    /// <param name="step">The screen that was drawn.</param>
    /// <param name="resumed">Whether this run of setup was restored from where an earlier run stopped.</param>
    public void RecordOnboardingScreen(OnboardingStep step, bool resumed)
    {
        var entry = resumed ? "resume" : "forward";
        bool first;
        bool again;
        lock (_lock)
        {
            again = _setupAgain;
            first = _setupClock is null;
            if (first)
            {
                _setupClock = Stopwatch.StartNew();
            }
            else
            {
                // The steps are declared in the order setup shows them.
                entry = step < _setupScreen ? "back" : "forward";
            }

            _setupScreen = step;
            if (!_setupScreensSeen.Add(step) && !first)
            {
                return;
            }
        }

        if (first)
        {
            _postHog.Capture("onboarding.started", new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["entry"] = again ? "again" : resumed ? "resume" : "fresh",
            });
        }

        _postHog.Capture("onboarding.screen_viewed", new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["step"] = FormatSetupStep(step),
            ["entry"] = entry,
            ["elapsed_seconds"] = SetupSeconds(),
        });
    }

    public bool RecordOnboardingCompleted(bool practiceSucceeded, string speechModelId, OnboardingPolishChoiceKind polishChoice) =>
        _postHog.Capture("onboarding.completed", new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["elapsed_seconds"] = SetupSeconds(),
            ["practice"] = practiceSucceeded ? "succeeded" : "skipped",
            ["speech_model"] = FormatModelId(speechModelId),
            ["polish_choice"] = polishChoice switch
            {
                OnboardingPolishChoiceKind.None => "none",
                OnboardingPolishChoiceKind.EgOne => "eg_one",
                OnboardingPolishChoiceKind.Ollama => "ollama",
                OnboardingPolishChoiceKind.OpenAI => "openai",
                OnboardingPolishChoiceKind.Claude => "claude",
                OnboardingPolishChoiceKind.Gemini => "gemini",
                OnboardingPolishChoiceKind.S1Mini => "s1mini",
            },
        });

    public bool RecordModelDeliveryAttempt(
        string modelId,
        UsageModelResult result,
        Enum? failure,
        TimeSpan elapsed,
        bool duringSetup)
    {
        var props = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["model"] = FormatModelId(modelId),
            ["result"] = result switch
            {
                UsageModelResult.Ok => "ok",
                UsageModelResult.Failed => "failed",
                UsageModelResult.Cancelled => "cancelled",
            },
            ["seconds"] = Math.Max(0, (long)elapsed.TotalSeconds),
            ["during_setup"] = duringSetup,
        };

        // Only a named member of a list in code, never a number or a message.
        if (failure is not null && Enum.IsDefined(failure.GetType(), failure))
        {
            props["failure"] = failure.ToString();
        }

        return _postHog.Capture("model_delivery.attempt_completed", props);
    }

    public bool RecordUpdateInstallStarted(
        string? fromVersion, string? toVersion, UpdateInstallSource source)
    {
        lock (_lock)
        {
            _updateAttemptOpen = true;
            _updateAttemptFrom = fromVersion;
            _updateAttemptSource = source;
        }

        var props = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["source"] = FormatInstallSource(source),
        };
        AddVersion(props, "from_version", fromVersion);
        AddVersion(props, "to_version", toVersion);
        return _postHog.Capture("update.install_started", props);
    }

    /// <summary>Ends the attempt that is open. Several places see one attempt end; the first one names it, and with none open nothing is sent.</summary>
    public bool RecordUpdateInstallFailed(UsageUpdateFailure reason)
    {
        string? from;
        UpdateInstallSource source;
        lock (_lock)
        {
            if (!_updateAttemptOpen)
            {
                return false;
            }

            _updateAttemptOpen = false;
            from = _updateAttemptFrom;
            source = _updateAttemptSource;
        }

        return CaptureUpdateFailure(from, reason, source);
    }

    /// <summary>The updater takes over: the next start says whether the new version is here.</summary>
    public void LeaveUpdateOutcomeToNextStart()
    {
        lock (_lock)
        {
            _updateAttemptOpen = false;
        }
    }

    /// <summary>A newer version was found. Said once for each version in one run.</summary>
    public bool RecordUpdateOffered(string? fromVersion, string? toVersion, bool automatic)
    {
        var props = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["automatic"] = automatic,
        };
        AddVersion(props, "from_version", fromVersion);
        AddVersion(props, "to_version", toVersion);
        lock (_lock)
        {
            if (!_updatesOffered.Add(props.GetValueOrDefault("to_version") as string ?? string.Empty))
            {
                return false;
            }
        }

        return _postHog.Capture("update.offered", props);
    }

    /// <summary>The check for updates has gone unanswered for hours. Said once in one run.</summary>
    public bool RecordUpdateCheckFailing(string? fromVersion)
    {
        lock (_lock)
        {
            if (_updateCheckFailingSaid)
            {
                return false;
            }

            _updateCheckFailingSaid = true;
        }

        var props = new Dictionary<string, object?>(StringComparer.Ordinal);
        AddVersion(props, "from_version", fromVersion);
        return _postHog.Capture("update.check_failing", props);
    }

    /// <summary>Automatic updates stopped trying a version.</summary>
    public bool RecordAutomaticUpdateGivenUp(string? fromVersion, string? toVersion, AutomaticUpdateEnd reason)
    {
        var props = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["reason"] = reason switch
            {
                AutomaticUpdateEnd.DownloadFailed => "download_failed",
                AutomaticUpdateEnd.Unverified => "unverified",
                AutomaticUpdateEnd.NotUnpacked => "not_unpacked",
                AutomaticUpdateEnd.WaitedTooLong => "waited_too_long",
            },
        };
        AddVersion(props, "from_version", fromVersion);
        AddVersion(props, "to_version", toVersion);
        return _postHog.Capture("update.automatic_given_up", props);
    }

    private static string FormatInstallSource(UpdateInstallSource source) => source switch
    {
        UpdateInstallSource.Button => "button",
        UpdateInstallSource.Automatic => "automatic",
    };

    private bool CaptureUpdateFailure(string? fromVersion, UsageUpdateFailure reason, UpdateInstallSource source)
    {
        var props = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["reason"] = reason switch
            {
                UsageUpdateFailure.DownloadFailed => "download_failed",
                UsageUpdateFailure.Unverified => "unverified",
                UsageUpdateFailure.NotUnpacked => "not_unpacked",
                UsageUpdateFailure.NotInstalled => "not_installed",
                UsageUpdateFailure.Busy => "busy",
                UsageUpdateFailure.Cancelled => "cancelled",
                UsageUpdateFailure.AppClosed => "app_closed",
                UsageUpdateFailure.Failed => "failed",
            },
            ["source"] = FormatInstallSource(source),
        };
        AddVersion(props, "from_version", fromVersion);
        return _postHog.Capture("update.install_failed", props);
    }

    /// <summary>What a start that follows an update says: the new version is here, or the old one is back.</summary>
    public void RecordUpdateOutcomeOfStart(IReadOnlyList<string> arguments, string? runningVersion)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        // Only an update nobody watched starts the app again without its window.
        var source = DirectUpdatePolicy.StartedInBackground(arguments)
            ? UpdateInstallSource.Automatic
            : UpdateInstallSource.Button;
        if (DirectUpdatePolicy.UpdateDidNotInstall(arguments, runningVersion))
        {
            CaptureUpdateFailure(runningVersion, UsageUpdateFailure.NotInstalled, source);
            return;
        }

        var prefix = DirectUpdatePolicy.UpdatingFromArgument(null);
        var from = arguments.FirstOrDefault(argument => argument.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
        if (!UpdateUrgencyPolicy.TryParseVersion(from, out var previous) ||
            !UpdateUrgencyPolicy.TryParseVersion(runningVersion, out var running) ||
            running <= previous)
        {
            return;
        }

        var props = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["source"] = FormatInstallSource(source),
        };
        AddVersion(props, "from_version", from);
        AddVersion(props, "to_version", runningVersion);
        _postHog.Capture("update.install_completed", props);
    }

    private long SetupSeconds()
    {
        lock (_lock)
        {
            return (long)(_setupClock?.Elapsed.TotalSeconds ?? 0);
        }
    }

    private static void AddVersion(Dictionary<string, object?> props, string key, string? raw)
    {
        if (UpdateUrgencyPolicy.TryParseVersion(raw, out var version))
        {
            props[key] = version.ToDisplayString();
        }
    }

    private static string FormatModelId(string? modelId) => modelId switch
    {
        ParakeetModelIds.Final or
        CohereModelIds.Large or
        CohereModelIds.Small or
        WhisperModelIds.Final or
        WhisperModelIds.Preview or
        EgOneModelCatalog.FullId or
        EgOneModelCatalog.MiniId or
        EgOneModelCatalog.MicroId or
        EgOneModelCatalog.S1MiniId or
        EgMModelCatalog.ModelId => modelId,
        _ => "other",
    };

    private static string FormatSetupStep(OnboardingStep step) => step switch
    {
        OnboardingStep.Welcome => "welcome",
        OnboardingStep.Language => "language",
        OnboardingStep.SpeechPick => "speech_pick",
        OnboardingStep.SpeechCompare => "speech_compare",
        OnboardingStep.PolishIntro => "polish_intro",
        OnboardingStep.PolishPick => "polish_pick",
        OnboardingStep.PolishSeeAll => "polish_see_all",
        OnboardingStep.Downloads => "downloads",
        OnboardingStep.Permissions => "permissions",
        OnboardingStep.Key => "key",
        OnboardingStep.GettingReady => "getting_ready",
        OnboardingStep.Practice => "practice",
        OnboardingStep.Closing => "closing",
        OnboardingStep.Done => "done",
    };

    public async ValueTask DisposeAsync()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_processHandlersAttached)
            {
                AppDomain.CurrentDomain.UnhandledException -= OnAppDomainUnhandledException;
                TaskScheduler.UnobservedTaskException -= OnTaskSchedulerUnobservedTaskException;
                _processHandlersAttached = false;
            }
        }

        await _postHog.DisposeAsync().ConfigureAwait(false);
        _sentry.Dispose();
    }

    private void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
        {
            _ = CaptureUnhandledExceptionBlocking(
                exception,
                mechanismType: "appdomain_unhandled_exception",
                handled: false,
                level: e.IsTerminating ? "fatal" : "error");
        }
    }

    private void OnTaskSchedulerUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        if (e.Exception is { } exception)
        {
            _ = CaptureUnhandledExceptionAsync(
                exception,
                mechanismType: "unobserved_task_exception",
                handled: true,
                level: "error");
        }
    }

    public static string FormatGpuVendors(HardwareSnapshot? hardware)
    {
        if (hardware is null)
        {
            return "unknown";
        }

        var vendors = hardware.GraphicsAdapters
            .Where(adapter => adapter.IsActive && adapter.Vendor != GraphicsVendor.Unknown)
            .Select(adapter => adapter.Vendor.ToString().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        return vendors.Length == 0 ? "none" : string.Join(",", vendors);
    }

    public static string DeriveAcceleration(HardwareSnapshot? hardware)
    {
        if (hardware is null)
        {
            return "unknown";
        }

        if (hardware.Cuda.IsDriverAvailable && hardware.Cuda.DeviceCount > 0)
        {
            return "cuda";
        }

        if (hardware.IsDirectMlRuntimeAvailable &&
            hardware.GraphicsAdapters.Any(adapter => adapter.IsActive && adapter.IsDirectMlCandidate))
        {
            return "directml";
        }

        return "cpu";
    }

    private static string FormatArchitecture(ProcessorArchitectureKind? architecture) =>
        architecture switch
        {
            ProcessorArchitectureKind.X64 => "x64",
            ProcessorArchitectureKind.Arm64 => "arm64",
            _ => "unknown",
        };

    private static string FormatCpuVendor(ProcessorVendor? vendor) =>
        vendor switch
        {
            ProcessorVendor.Intel => "intel",
            ProcessorVendor.Amd => "amd",
            ProcessorVendor.Qualcomm => "qualcomm",
            _ => "unknown",
        };

    private static string FormatCoreBucket(int? cores) =>
        cores switch
        {
            null or <= 0 => "unknown",
            <= 4 => "1-4",
            <= 8 => "5-8",
            <= 16 => "9-16",
            _ => "17+",
        };

    /// <summary>
    /// Converts installed physical memory in bytes to whole GiB (rounded away from zero),
    /// returning <c>null</c> when unavailable, zero, or outside valid positive range.
    /// </summary>
    internal static int? FormatSystemMemoryGb(ulong? bytes)
    {
        if (bytes is null or 0)
        {
            return null;
        }

        var gb = bytes.Value / (double)EgOneMemoryFacts.BytesPerGiB;
        if (!double.IsFinite(gb) || gb <= 0d)
        {
            return null;
        }

        var rounded = Math.Round(gb, MidpointRounding.AwayFromZero);
        return rounded >= 1d && rounded <= int.MaxValue ? (int)rounded : null;
    }

    private static string FormatRamBucket(ulong? bytes)
    {
        if (bytes is null or 0)
        {
            return "unknown";
        }

        var gb = bytes.Value / (double)EgOneMemoryFacts.BytesPerGiB;
        return gb switch
        {
            <= 8.5 => "<=8",
            <= 17.0 => "16",
            <= 34.0 => "32",
            _ => "64+",
        };
    }
}
