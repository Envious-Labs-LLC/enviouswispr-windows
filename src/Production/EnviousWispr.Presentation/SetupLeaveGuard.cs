using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>Normalized page and optional sub-tab destination within the main settings window.</summary>
public readonly record struct SettingsRoute(string PageTag, string? TabKey)
{
    public bool IsDictationEngine =>
        string.Equals(PageTag, "settings-dictation", StringComparison.Ordinal) &&
        (string.IsNullOrEmpty(TabKey) || string.Equals(TabKey, "engine", StringComparison.Ordinal));

    public bool IsAiPolish =>
        string.Equals(PageTag, "settings-ai-polish", StringComparison.Ordinal);

    public static SettingsRoute Normalize(string tag, string? tabKey = null)
    {
        var (resolvedTag, resolvedTab) = tag switch
        {
            "home" => ("history", (string?)null),
            "settings-transcription" => ("settings-dictation", "engine"),
            "settings-microphone" => ("settings-dictation", "microphone"),
            "settings-live-preview" => ("settings-dictation", "live-preview"),
            "settings-pill" => ("settings-dictation", "pill"),
            "settings-sounds" or "settings-chimes" => ("settings-dictation", "chimes"),
            "settings-clipboard" => ("settings-dictation", "clipboard"),
            "settings-appearance" => ("settings-app", "appearance"),
            "settings-permissions" or "help-permissions" => ("settings-app", "permissions"),
            "settings-privacy" => ("settings-app", "privacy"),
            "settings-history" or "settings-recordings" => ("settings-app", "recordings"),
            "settings-profile" or "settings-backup" => ("settings-app", "backup"),
            "settings-updates" or "settings-licenses" or "help-updates" or "help-licenses" => ("settings-app", "updates-licenses"),
            _ => (tag, (string?)null),
        };

        var effectiveTab = tabKey ?? resolvedTab;
        if (string.Equals(resolvedTag, "settings-dictation", StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(effectiveTab))
            {
                effectiveTab = "engine";
            }
            else if (string.Equals(effectiveTab, "sounds", StringComparison.Ordinal))
            {
                effectiveTab = "chimes";
            }
        }
        else if (string.Equals(resolvedTag, "settings-app", StringComparison.Ordinal) &&
            string.IsNullOrWhiteSpace(effectiveTab))
        {
            effectiveTab = "appearance";
        }

        return new SettingsRoute(resolvedTag, effectiveTab);
    }
}

public enum SetupLeaveDialogAction
{
    Stay,
    SetUpEngine,
    GoBackToEngine,
    GoBackToProvider,
    LeaveAnyway,
    Ok,
}

public sealed record SetupLeaveDialogButton(
    string Title,
    bool IsPrimary,
    SetupLeaveDialogAction Action);

public sealed record SetupLeaveDialogContent(
    string Title,
    string Message,
    IReadOnlyList<SetupLeaveDialogButton> Buttons,
    bool IsInformationalNotice);

/// <summary>Live installation and download facts for evaluating a speech engine leave guard.</summary>
public sealed record SpeechSetupFacts(
    FinalAsrEngine PickedEngine,
    IReadOnlyDictionary<FinalAsrEngine, bool?> Installed,
    IReadOnlyCollection<FinalAsrEngine> Downloading,
    FinalAsrEngine? RunningEngine = null)
{
    /// <summary>Null while that model's state is not known yet, which never prompts.</summary>
    public bool? IsInstalled(FinalAsrEngine engine) => Installed.GetValueOrDefault(engine);

    public bool IsDownloading(FinalAsrEngine engine) => Downloading.Contains(engine);
}

public sealed record SpeechSetupLeaveRequest(
    SettingsRoute Target,
    FinalAsrEngine Engine,
    bool Downloading,
    FinalAsrEngine? GoBackEngine,
    FinalAsrEngine? StandInEngine = null);

public enum SpeechSetupLeaveOutcomeKind
{
    Stay,
    SetUp,
    Navigate,
    RestoreAndNavigate,
}

public sealed record SpeechSetupLeaveOutcome(
    SpeechSetupLeaveOutcomeKind Kind,
    FinalAsrEngine? Engine = null,
    SettingsRoute? Target = null);

/// <summary>
/// Pure leave-guard policy for Dictation Settings > Engine when leaving with a picked engine
/// that is not installed yet (macOS SpeechSetupLeave parity).
/// </summary>
public static class SpeechSetupLeaveGuard
{
    public static SpeechSetupLeaveRequest? CreateRequest(
        SettingsRoute current,
        SettingsRoute target,
        SpeechSetupFacts facts,
        FinalAsrEngine? previousEngineWhenVisitBegan)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (!current.IsDictationEngine || target.IsDictationEngine)
        {
            return null;
        }

        var engine = facts.PickedEngine;
        if (facts.IsInstalled(engine) != false)
        {
            return null;
        }

        var downloading = facts.IsDownloading(engine);
        FinalAsrEngine? goBack = null;
        if (!downloading &&
            previousEngineWhenVisitBegan is { } previous &&
            previous != engine &&
            facts.IsInstalled(previous) == true)
        {
            goBack = previous;
        }

        var standIn = facts.RunningEngine == engine ? null : facts.RunningEngine;
        return new SpeechSetupLeaveRequest(target, engine, downloading, goBack, standIn);
    }

    public static SetupLeaveDialogContent BuildContent(SpeechSetupLeaveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var name = FormatEngineName(request.Engine);
        var untilThen = request.StandInEngine is { } standIn
            ? Loc.Format("Until then, {0} takes your dictation.", FormatEngineName(standIn))
            : Loc.T("Until then, dictation won't work.");

        if (request.Downloading)
        {
            return new SetupLeaveDialogContent(
                Title: Loc.T("Speech engine still downloading"),
                Message: Loc.Format("{0} is still downloading. {1}", name, untilThen),
                Buttons:
                [
                    new SetupLeaveDialogButton(Loc.T("OK"), IsPrimary: true, SetupLeaveDialogAction.Ok),
                ],
                IsInformationalNotice: true);
        }

        var buttons = new List<SetupLeaveDialogButton>
        {
            new(Loc.T("Set up model"), IsPrimary: true, SetupLeaveDialogAction.SetUpEngine),
        };
        if (request.GoBackEngine is { } goBack)
        {
            buttons.Add(new(Loc.Format("Go back to {0}", FormatEngineName(goBack)), IsPrimary: false, SetupLeaveDialogAction.GoBackToEngine));
        }

        buttons.Add(new(Loc.T("Leave anyway"), IsPrimary: false, SetupLeaveDialogAction.LeaveAnyway));
        return new SetupLeaveDialogContent(
            Title: Loc.T("Finish speech engine setup"),
            Message: Loc.Format("{0} is not downloaded yet. {1}", name, untilThen),
            Buttons: buttons,
            IsInformationalNotice: false);
    }

    public static SpeechSetupLeaveOutcome Resolve(
        SetupLeaveDialogAction? action,
        SpeechSetupLeaveRequest request,
        SpeechSetupFacts currentFacts,
        FinalAsrEngine? previousEngineWhenVisitBegan)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(currentFacts);

        if (action is null or SetupLeaveDialogAction.Stay)
        {
            return new SpeechSetupLeaveOutcome(SpeechSetupLeaveOutcomeKind.Stay);
        }

        var live = CreateRequest(
            new SettingsRoute("settings-dictation", "engine"),
            request.Target,
            currentFacts,
            previousEngineWhenVisitBegan);

        if (live is null)
        {
            return action is SetupLeaveDialogAction.GoBackToEngine or SetupLeaveDialogAction.LeaveAnyway or SetupLeaveDialogAction.Ok
                ? new SpeechSetupLeaveOutcome(SpeechSetupLeaveOutcomeKind.Navigate, Target: request.Target)
                : new SpeechSetupLeaveOutcome(SpeechSetupLeaveOutcomeKind.Stay);
        }

        if (live.Engine != request.Engine || live.Downloading != request.Downloading)
        {
            return new SpeechSetupLeaveOutcome(SpeechSetupLeaveOutcomeKind.Stay);
        }

        return action switch
        {
            SetupLeaveDialogAction.SetUpEngine => new SpeechSetupLeaveOutcome(
                SpeechSetupLeaveOutcomeKind.SetUp,
                Engine: request.Engine),
            SetupLeaveDialogAction.GoBackToEngine when live.GoBackEngine is { } goBack =>
                new SpeechSetupLeaveOutcome(
                    SpeechSetupLeaveOutcomeKind.RestoreAndNavigate,
                    Engine: goBack,
                    Target: request.Target),
            SetupLeaveDialogAction.LeaveAnyway or SetupLeaveDialogAction.Ok =>
                new SpeechSetupLeaveOutcome(SpeechSetupLeaveOutcomeKind.Navigate, Target: request.Target),
            _ => new SpeechSetupLeaveOutcome(SpeechSetupLeaveOutcomeKind.Stay),
        };
    }

    public static string FormatEngineName(FinalAsrEngine engine) => SpeechModels.For(engine).Name;
}

public enum PolishSetupProblemKind
{
    None,
    CloudKeyMissing,
    CloudKeyUnsavedDraft,
    CloudKeyRejected,
    CloudModelUnavailable,
    CloudNoModel,
    OllamaNotInstalled,
    OllamaNotRunning,
    OllamaNoModel,
    OllamaModelNotInstalled,
    OllamaModelDownloading,
    EgOneDownloading,
    EgOneActivating,
    EgOneNotDownloaded,
    EgOneDownloadPaused,
    EgOneDownloadFailed,
    EgOneUnavailable,
    ChatGptPlanSignInRequired,
    ChatGptPlanBlocked,
    ChatGptPlanSignInInProgress,
}

/// <summary>Live AI Polish readiness facts used to decide whether leaving needs confirmation.</summary>
public sealed record PolishSetupFacts(
    PolishProvider Provider,
    bool CloudHasStoredKey,
    bool CloudKeyRejected,
    bool CloudHasUnsavedKeyDraft,
    string SelectedModelId,
    bool OllamaSnapshotKnown,
    OllamaServerState? OllamaServer,
    bool OllamaFound,
    bool OllamaDownloading,
    bool OllamaSelectedModelInstalled,
    EgOneModelState? SelectedEgOneState,
    bool EgOneServerExecutableExists,
    bool CloudModelUnavailable = false,
    OpenAiAuthMode OpenAiAuthMode = OpenAiAuthMode.ApiKey,
    ChatGptSessionSnapshot? ChatGptSession = null,
    bool ChatGptStorageUnreadable = false,
    bool ChatGptSignInInProgress = false);

public sealed record PolishSetupLeaveRequest(
    SettingsRoute Target,
    PolishProvider Provider,
    PolishSetupProblemKind Problem,
    bool KeyNotSaved,
    string? EgOneModelId,
    PolishProvider? GoBackProvider,
    string? SelectedModelId = null);

public enum PolishSetupLeaveOutcomeKind
{
    Stay,
    Navigate,
    RestoreAndNavigate,
}

public sealed record PolishSetupLeaveOutcome(
    PolishSetupLeaveOutcomeKind Kind,
    PolishProvider? Provider = null,
    SettingsRoute? Target = null);

/// <summary>
/// Pure leave-guard policy for AI Polish when leaving while AI Polish is enabled with an
/// incomplete provider setup (macOS PolishSetupLeaveDialog parity).
/// </summary>
public static class PolishSetupLeaveGuard
{
    public static PolishSetupProblemKind DiagnoseProblem(PolishSetupFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        switch (facts.Provider)
        {
            case PolishProvider.None:
                return PolishSetupProblemKind.None;

            case PolishProvider.OpenAI when facts.OpenAiAuthMode == OpenAiAuthMode.ChatGptPlan:
                if (facts.ChatGptSignInInProgress)
                {
                    return PolishSetupProblemKind.ChatGptPlanSignInInProgress;
                }

                if (facts.ChatGptStorageUnreadable ||
                    facts.ChatGptSession is not { Status: ChatGptSessionStatus.Ready })
                {
                    return PolishSetupProblemKind.ChatGptPlanSignInRequired;
                }

                if (facts.ChatGptSession.Block is not null)
                {
                    return PolishSetupProblemKind.ChatGptPlanBlocked;
                }

                if (string.IsNullOrWhiteSpace(facts.SelectedModelId))
                {
                    return PolishSetupProblemKind.CloudNoModel;
                }

                return facts.CloudModelUnavailable
                    ? PolishSetupProblemKind.CloudModelUnavailable
                    : PolishSetupProblemKind.None;

            case PolishProvider.OpenAI:
            case PolishProvider.Anthropic:
            case PolishProvider.Gemini:
                if (facts.CloudKeyRejected)
                {
                    return PolishSetupProblemKind.CloudKeyRejected;
                }

                if (!facts.CloudHasStoredKey)
                {
                    return PolishSetupProblemKind.CloudKeyMissing;
                }

                if (facts.CloudHasUnsavedKeyDraft)
                {
                    return PolishSetupProblemKind.CloudKeyUnsavedDraft;
                }

                if (string.IsNullOrWhiteSpace(facts.SelectedModelId))
                {
                    return PolishSetupProblemKind.CloudNoModel;
                }

                return facts.CloudModelUnavailable
                    ? PolishSetupProblemKind.CloudModelUnavailable
                    : PolishSetupProblemKind.None;

            case PolishProvider.Ollama:
                if (facts.OllamaDownloading)
                {
                    return PolishSetupProblemKind.OllamaModelDownloading;
                }

                if (!facts.OllamaSnapshotKnown)
                {
                    return PolishSetupProblemKind.None;
                }

                if (facts.OllamaServer == OllamaServerState.NotListening && !facts.OllamaFound)
                {
                    return PolishSetupProblemKind.OllamaNotInstalled;
                }

                if (facts.OllamaServer is OllamaServerState.NotListening or OllamaServerState.NotResponding or OllamaServerState.EndpointInvalid or OllamaServerState.Starting)
                {
                    return PolishSetupProblemKind.OllamaNotRunning;
                }

                if (facts.OllamaServer == OllamaServerState.NoModels || string.IsNullOrWhiteSpace(facts.SelectedModelId))
                {
                    return PolishSetupProblemKind.OllamaNoModel;
                }

                return facts.OllamaSelectedModelInstalled
                    ? PolishSetupProblemKind.None
                    : PolishSetupProblemKind.OllamaModelNotInstalled;

            // S1-mini is a model the app downloads and runs too, so it is not ready in the same ways.
            case PolishProvider.EgOne:
            case PolishProvider.S1Mini:
                var state = facts.SelectedEgOneState;
                if (state?.DeliveryStage == SpeechModelDelivery.Downloading)
                {
                    return PolishSetupProblemKind.EgOneDownloading;
                }

                if (state?.DeliveryStage == SpeechModelDelivery.Activating)
                {
                    return PolishSetupProblemKind.EgOneActivating;
                }

                if (state is not { IsInstalled: true })
                {
                    return state?.DeliveryStage switch
                    {
                        SpeechModelDelivery.Cancelled => PolishSetupProblemKind.EgOneDownloadPaused,
                        SpeechModelDelivery.Failed => PolishSetupProblemKind.EgOneDownloadFailed,
                        _ when state is null || !state.HasBundledManifest || state.DeliveryStage == SpeechModelDelivery.CannotDownload =>
                            PolishSetupProblemKind.EgOneUnavailable,
                        _ => PolishSetupProblemKind.EgOneNotDownloaded,
                    };
                }

                return facts.EgOneServerExecutableExists
                    ? PolishSetupProblemKind.None
                    : PolishSetupProblemKind.EgOneUnavailable;

            default:
                return PolishSetupProblemKind.None;
        }
    }

    public static bool IsInformationalProblem(PolishSetupProblemKind problem) => problem is
        PolishSetupProblemKind.OllamaModelDownloading or
        PolishSetupProblemKind.EgOneDownloading or
        PolishSetupProblemKind.EgOneActivating or
        PolishSetupProblemKind.ChatGptPlanSignInInProgress;

    public static PolishSetupLeaveRequest? CreateRequest(
        SettingsRoute current,
        SettingsRoute target,
        PolishSetupFacts facts,
        PolishProvider? previousProviderWhenVisitBegan,
        Func<PolishProvider, bool> isProviderReady)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(isProviderReady);

        if (!current.IsAiPolish || target.IsAiPolish || facts.Provider == PolishProvider.None)
        {
            return null;
        }

        var problem = DiagnoseProblem(facts);
        if (problem == PolishSetupProblemKind.None)
        {
            return null;
        }

        PolishProvider? goBack = null;
        if (!IsInformationalProblem(problem) &&
            previousProviderWhenVisitBegan is { } previous &&
            previous != PolishProvider.None &&
            previous != facts.Provider &&
            isProviderReady(previous))
        {
            goBack = previous;
        }

        var keyNotSaved = (problem is PolishSetupProblemKind.CloudKeyMissing or PolishSetupProblemKind.CloudKeyUnsavedDraft)
            && facts.CloudHasUnsavedKeyDraft;
        var egOneModelId = facts.Provider == PolishProvider.EgOne
            ? EnginePolishPresentation.NormalizeEgOneModelId(facts.SelectedEgOneState?.ModelId ?? facts.SelectedModelId)
            : facts.Provider == PolishProvider.S1Mini
            ? EnviousWispr.Core.Polish.EgOneModelCatalog.S1MiniId
            : null;

        return new PolishSetupLeaveRequest(
            target,
            facts.Provider,
            problem,
            keyNotSaved,
            egOneModelId,
            goBack,
            facts.SelectedModelId);
    }

    public static SetupLeaveDialogContent BuildContent(PolishSetupLeaveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var untilThen = Loc.T("Until then, text is pasted without AI polish.");
        var providerName = FormatProviderName(request.Provider);
        var modelName = request.Provider == PolishProvider.EgOne
            ? EnginePolishPresentation.DescribeEgOneTier(request.EgOneModelId).Title
            : providerName;

        if (IsInformationalProblem(request.Problem))
        {
            var title = request.Problem switch
            {
                PolishSetupProblemKind.EgOneActivating => Loc.Format("Checking the downloaded {0}", modelName),
                PolishSetupProblemKind.EgOneDownloading => Loc.Format("{0} is still downloading", modelName),
                PolishSetupProblemKind.ChatGptPlanSignInInProgress => Loc.T("ChatGPT sign-in is still in progress"),
                _ => Loc.T("Ollama model is still downloading"),
            };
            var message = request.Problem switch
            {
                PolishSetupProblemKind.EgOneActivating => Loc.T("Until this check finishes, text is pasted without AI polish."),
                PolishSetupProblemKind.ChatGptPlanSignInInProgress => Loc.T("Finish signing in with ChatGPT in your browser. Until then, text is pasted without AI polish."),
                _ => Loc.T("The download is still in progress. Until setup finishes, text is pasted without AI polish."),
            };
            return new SetupLeaveDialogContent(
                Title: title,
                Message: message,
                Buttons:
                [
                    new SetupLeaveDialogButton(Loc.T("OK"), IsPrimary: true, SetupLeaveDialogAction.Ok),
                ],
                IsInformationalNotice: true);
        }

        var reason = request.Problem switch
        {
            PolishSetupProblemKind.CloudKeyMissing when request.KeyNotSaved =>
                Loc.Format("Your {0} key is not saved yet.", providerName),
            PolishSetupProblemKind.CloudKeyUnsavedDraft =>
                Loc.Format("Your new {0} key is not saved yet.", providerName),
            PolishSetupProblemKind.CloudKeyMissing =>
                Loc.Format("Add your {0} API key to use AI polish.", providerName),
            PolishSetupProblemKind.CloudKeyRejected =>
                Loc.Format("{0} did not accept your API key.", providerName),
            PolishSetupProblemKind.CloudModelUnavailable =>
                FormatUnavailableCloudModelMessage(providerName, request.Provider, request.SelectedModelId),
            PolishSetupProblemKind.CloudNoModel =>
                Loc.Format("Choose a {0} model to use AI polish.", providerName),
            PolishSetupProblemKind.ChatGptPlanSignInRequired =>
                Loc.T("Sign in with ChatGPT to use AI polish."),
            PolishSetupProblemKind.ChatGptPlanBlocked =>
                Loc.T("Your ChatGPT plan needs attention before it can polish dictations."),
            PolishSetupProblemKind.OllamaNotInstalled =>
                Loc.T("Install Ollama to use AI polish."),
            PolishSetupProblemKind.OllamaNotRunning =>
                Loc.T("Start Ollama to use AI polish."),
            PolishSetupProblemKind.OllamaNoModel =>
                Loc.T("Choose an Ollama model to use AI polish."),
            PolishSetupProblemKind.OllamaModelNotInstalled =>
                Loc.T("Download the selected Ollama model, or choose another."),
            PolishSetupProblemKind.EgOneDownloadPaused =>
                Loc.Format("The {0} download is paused.", modelName),
            PolishSetupProblemKind.EgOneDownloadFailed =>
                Loc.Format("The {0} download did not finish.", modelName),
            PolishSetupProblemKind.EgOneUnavailable =>
                Loc.Format("{0} is not available to run on this PC yet.", modelName),
            _ => Loc.Format("{0} is not downloaded yet.", modelName),
        };

        var buttons = new List<SetupLeaveDialogButton>
        {
            new(Loc.T("Finish setup"), IsPrimary: true, SetupLeaveDialogAction.Stay),
        };
        if (request.GoBackProvider is { } goBack)
        {
            buttons.Add(new(Loc.Format("Go back to {0}", FormatProviderName(goBack)), IsPrimary: false, SetupLeaveDialogAction.GoBackToProvider));
        }

        buttons.Add(new(Loc.T("Leave anyway"), IsPrimary: false, SetupLeaveDialogAction.LeaveAnyway));
        var dialogMessage = request.Problem == PolishSetupProblemKind.CloudKeyUnsavedDraft
            ? Loc.Format("{0} Leaving now keeps your previously saved key and discards what you typed.", reason)
            : $"{reason} {untilThen}";
        return new SetupLeaveDialogContent(
            Title: Loc.T("Finish AI polish setup"),
            Message: dialogMessage,
            Buttons: buttons,
            IsInformationalNotice: false);
    }

    private static string FormatUnavailableCloudModelMessage(
        string providerName,
        PolishProvider provider,
        string? modelId)
    {
        var label = EnviousWispr.Core.Polish.CloudModelDisplayNames.Format(modelId, provider);
        return string.IsNullOrWhiteSpace(label)
            ? Loc.Format("Your selected {0} model is no longer available on this account.", providerName)
            : Loc.Format("{0} no longer lists {1} on this account.", providerName, label);
    }

    public static PolishSetupLeaveOutcome Resolve(
        SetupLeaveDialogAction? action,
        PolishSetupLeaveRequest request,
        PolishSetupFacts currentFacts,
        PolishProvider? previousProviderWhenVisitBegan,
        Func<PolishProvider, bool> isProviderReady)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(currentFacts);
        ArgumentNullException.ThrowIfNull(isProviderReady);

        if (action is null or SetupLeaveDialogAction.Stay)
        {
            return new PolishSetupLeaveOutcome(PolishSetupLeaveOutcomeKind.Stay);
        }

        var live = CreateRequest(
            new SettingsRoute("settings-ai-polish", null),
            request.Target,
            currentFacts,
            previousProviderWhenVisitBegan,
            isProviderReady);

        if (live is null)
        {
            return action is SetupLeaveDialogAction.GoBackToProvider or SetupLeaveDialogAction.LeaveAnyway or SetupLeaveDialogAction.Ok
                ? new PolishSetupLeaveOutcome(PolishSetupLeaveOutcomeKind.Navigate, Target: request.Target)
                : new PolishSetupLeaveOutcome(PolishSetupLeaveOutcomeKind.Stay);
        }

        if (live.Provider != request.Provider || live.Problem != request.Problem)
        {
            return new PolishSetupLeaveOutcome(PolishSetupLeaveOutcomeKind.Stay);
        }

        return action switch
        {
            SetupLeaveDialogAction.GoBackToProvider when live.GoBackProvider is { } goBack =>
                new PolishSetupLeaveOutcome(
                    PolishSetupLeaveOutcomeKind.RestoreAndNavigate,
                    Provider: goBack,
                    Target: request.Target),
            SetupLeaveDialogAction.LeaveAnyway or SetupLeaveDialogAction.Ok =>
                new PolishSetupLeaveOutcome(PolishSetupLeaveOutcomeKind.Navigate, Target: request.Target),
            _ => new PolishSetupLeaveOutcome(PolishSetupLeaveOutcomeKind.Stay),
        };
    }

    public static string FormatProviderName(PolishProvider provider) => provider switch
    {
        PolishProvider.EgOne => "EG-1",
        PolishProvider.S1Mini => "S1-mini",
        PolishProvider.Ollama => "Ollama",
        PolishProvider.OpenAI => "OpenAI",
        PolishProvider.Anthropic => "Claude",
        PolishProvider.Gemini => "Gemini",
        _ => "Off",
    };
}
