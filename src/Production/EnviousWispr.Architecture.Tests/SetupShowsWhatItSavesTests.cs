using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

/// <summary>What Setup shows is what it saves, on the first run and on every later one. Ref: #648.</summary>
public sealed class SetupShowsWhatItSavesTests
{
    [Fact]
    public void AFirstRunWithOnlyContinueSavesWhatSetupSuggests()
    {
        var recommendation = Recommend(LanguageCatalog.AutomaticCode);
        var flow = new OnboardingFlow();
        flow.Begin();
        flow.ReportRecordingKey(AppSettings.Default.Preferences.Dictation.PushToTalkGesture, DictationRecordingMode.PushToTalk);
        flow.ApplyRecommendation(recommendation);
        flow.AdvanceFromWelcome();
        flow.ContinueFromLanguage();
        flow.ContinueFromSpeechPick();
        flow.ContinueFromPolishIntro();
        flow.ContinueFromPolishPick(downloadsNeededOverride: false);

        var saved = Finish(AppSettings.Default, flow.Choices);

        Assert.True(saved.HasCompletedOnboarding);
        Assert.Equal(recommendation.Speech.PrimaryEngine, saved.Preferences.Dictation.FinalEngine);
        Assert.Equal(PolishProvider.EgOne, saved.Preferences.Polish.Provider);
        Assert.Equal(recommendation.Polish.PrimaryModelId, saved.Preferences.Polish.EgOneModelId);
        Assert.Equal(recommendation.Polish.PrimaryModelId, saved.Preferences.Polish.ModelId);
        Assert.Equal(DictationRecordingMode.PushToTalk, saved.Preferences.Dictation.RecordingMode);
        Assert.Equal(LanguageCatalog.AutomaticCode, saved.Preferences.Dictation.WhisperLanguage);
        Assert.Equal(AppSettings.Default.Preferences.Dictation.PushToTalkGesture, saved.Preferences.Dictation.PushToTalkGesture);
    }

    [Theory]
    [InlineData(PolishProvider.None, null, null)]
    [InlineData(PolishProvider.OpenAI, "gpt-own", null)]
    [InlineData(PolishProvider.Ollama, "llama-own", null)]
    [InlineData(PolishProvider.EgOne, EgOneModelCatalog.FullId, EgOneModelCatalog.FullId)]
    public void RunningSetupAgainChangesOnlyWhatThePersonChanges(PolishProvider provider, string? modelId, string? egOneId)
    {
        var chosen = Saved(new PolishPreferences(provider, modelId, EgOneModelId: egOneId));
        var flow = new OnboardingFlow();
        flow.BeginAgain(OnboardingFlow.Restarted(chosen));
        flow.ApplyRecommendation(Recommend(flow.Choices.LanguageCode), applyPrimaryChoices: false);

        Assert.Equal(chosen, Finish(OnboardingFlow.Restarted(chosen), flow.Choices));

        var japanese = Recommend("ja");
        flow.SelectLanguage("ja", japanese);
        var after = Finish(OnboardingFlow.Restarted(chosen), flow.Choices);
        Assert.Equal(japanese.Speech.PrimaryEngine, after.Preferences.Dictation.FinalEngine);
        Assert.Equal(chosen.Preferences.Polish, after.Preferences.Polish);
    }

    [Theory]
    [InlineData(PolishProvider.OpenAI, false, OpenAiAuthMode.ChatGptPlan)]
    [InlineData(PolishProvider.OpenAI, true, OpenAiAuthMode.ApiKey)]
    [InlineData(PolishProvider.None, false, OpenAiAuthMode.ApiKey)]
    public void OnlyPickingOpenAiOrGivingAKeyLeavesTheChatGptPlan(PolishProvider before, bool keyEntered, OpenAiAuthMode expected)
    {
        var after = OnboardingFlow.WithEngineChoices(
            Saved(new PolishPreferences(before, ModelId: null)),
            new OnboardingChoices(PolishChoice: OnboardingPolishChoiceKind.OpenAI),
            (_, _) => "suggested",
            openAiKeyStored: true,
            keyEntered);

        Assert.Equal(expected, after.Preferences.Polish.OpenAiAuthMode);
    }

    [Theory]
    [InlineData(PolishModelDiscoveryStatus.KeyRejected, null)]
    [InlineData(PolishModelDiscoveryStatus.Ready, "pasted")]
    [InlineData(PolishModelDiscoveryStatus.ProviderUnavailable, "pasted")]
    public async Task APastedKeyIsKeptUnlessItsServiceRefusesIt(PolishModelDiscoveryStatus answer, string? stored)
    {
        var keys = new Keys();
        var presenter = new ProviderSettingsPresenter(keys, new Models(answer));

        var check = await presenter.CheckThenSaveKeyAsync(PolishProvider.OpenAI, " pasted ");

        Assert.Equal(stored is null, check!.Refused);
        Assert.Equal(stored, keys.Stored);
    }

    [Fact]
    public async Task AKeyCheckThePersonWalkedAwayFromStoresNothing()
    {
        var keys = new Keys();
        var presenter = new ProviderSettingsPresenter(keys, new Models(PolishModelDiscoveryStatus.Ready));

        Assert.Null(await presenter.CheckThenSaveKeyAsync(PolishProvider.OpenAI, "pasted", () => false));
        Assert.Null(keys.Stored);
    }

    [Fact]
    public void TheModelsButtonShowsTheDownloadsAndContinueComesBack()
    {
        var flow = new OnboardingFlow();
        flow.Begin();
        flow.AdvanceFromWelcome();
        flow.ContinueFromLanguage();

        flow.OpenDownloads();
        Assert.Equal(OnboardingStep.Downloads, flow.Step);
        Assert.Equal(OnboardingStep.SpeechPick, flow.ToCheckpoint().Step);

        flow.ContinueFromDownloads();
        Assert.Equal(OnboardingStep.SpeechPick, flow.Step);
    }

    [Fact]
    public void AFailedPracticeSaysWhatThePillSaidAndHandsFreeIsNeverToldToHold()
    {
        var flow = new OnboardingFlow();
        flow.ForceStepForUat(OnboardingStep.Practice);
        flow.TakeStarted(string.Empty);
        flow.TakeFailed("Your microphone is muted.");
        // Text pasted while a microphone that never opened was starting is not a take that worked.
        flow.TakeEnded("pasted meanwhile", acceptChangedText: false);

        Assert.StartsWith(
            "Your microphone is muted.\n",
            OnboardingCopy.PracticeSubhead(
                flow.PracticeState, false, "F8", DictationRecordingMode.Toggle, OnboardingTakeDelivery.None,
                failure: flow.PracticeFailure),
            StringComparison.Ordinal);
        Assert.DoesNotContain("hold", OnboardingCopy.PracticePlaceholderFor(DictationRecordingMode.Toggle), StringComparison.OrdinalIgnoreCase);
        var film = new ClosingFilmSummary("Parakeet", null, "F8", "F8", PressToTalk: true);
        Assert.StartsWith(
            "Press F8",
            OnboardingClosingFilmEngine.GetSpokenSummary(ClosingFilmSceneKind.Land, film),
            StringComparison.Ordinal);
    }

    // Setup is a window nobody can build in a test, so what its handlers do is read from their source.
    [Theory]
    [InlineData("MainWindow.Onboarding.cs", "private void BeginOnboardingVisit", "BeginAgain(startFrom)", true)]
    [InlineData("MainWindow.Onboarding.cs", "internal async void RunSetupAgainButton_Click", "startFrom: _settings", true)]
    [InlineData("MainWindow.Onboarding.Rendering.cs", "private void DrawOnboardingPolishPick", "selectedEgOne = primaryId;", false)]
    [InlineData("MainWindow.Onboarding.Steps.cs", "private void SelectOnboardingCloudProvider", "SelectPolish(", false)]
    [InlineData("MainWindow.Onboarding.CloudKey.cs", "private async Task<bool> CommitOnboardingCloudChoiceAsync", "SaveOnboardingCloudKeyAsync", true)]
    [InlineData("MainWindow.Onboarding.cs", "private void ObserveStatusForOnboarding", "status.Subtitle", true)]
    [InlineData("MainWindow.Onboarding.cs", "private void ReportOnboardingKeyRehearsal", "_windowInFront", true)]
    [InlineData("MainWindow.xaml.cs", "private void OnWindowActivated", "ReportOnboardingKeyRehearsal", true)]
    [InlineData("MainWindow.Navigation.cs", "public void OpenPage(string tag, string? tabKey)", "HeldForSetup", true)]
    [InlineData("MainWindow.Onboarding.Rendering.cs", "private void DrawOnboardingClosing", "KeyAndTalk(OnboardingClosingFilm.PressToTalk)", true)]
    [InlineData("MainWindow.Onboarding.cs", "public void SetDictationActive", "!active && (ended || _onboarding.TakeInFlight)", true)]
    [InlineData("MainWindow.Onboarding.Steps.cs", "private async Task ApplyOnboardingHotkeySelectionAsync", "DictationRecordingMode.PushToTalk;", false)]
    [InlineData("App.ModelDelivery.Onboarding.cs", "private void OnOnboardingDualDownloadRetryRequested", "_pendingOnboardingDownloadRequest = req", true)]
    [InlineData("App.ModelDelivery.Operations.cs", "private void OnModelDownloadCancelRequested", "OnOnboardingDualDownloadCancelRequested", true)]
    [InlineData("App.ModelDelivery.Onboarding.cs", "private void OnEgOneModelDownloadCancelRequested", "OnOnboardingDualDownloadSkipPolishRequested", true)]
    [InlineData("MainWindow.Onboarding.Rendering.cs", "private void RenderOnboarding", "previousStep is not null", true)]
    [InlineData("MainWindow.Onboarding.cs", "internal void OnboardingDownloadPillButton_Click", "OpenDownloads", true)]
    [InlineData("App.DictationRuntime.cs", "private void OnPushToTalkSignalled", "IsStartingOrRecording", true)]
    [InlineData("App.ModelDelivery.Onboarding.cs", "private async Task<bool> ApplyOnboardingPolishChoiceAsync", "OnboardingFlow.WithEngineChoices", true)]
    [InlineData("App.ModelDelivery.Onboarding.cs", "private async Task<bool> ApplyOnboardingPolishChoiceAsync", "Provider = PolishProvider", false)]
    [InlineData("MainWindow.Onboarding.Steps.cs", "private async Task AdvanceFromPolishChoiceAsync", "applyPolishNow", true)]
    [InlineData("App.ModelDelivery.Onboarding.cs", "private async Task<bool> ApplyOnboardingSelectedEnginesAsync", "?? latest.Preferences.Dictation.FinalEngine }", true)]
    [InlineData("App.ModelDelivery.Onboarding.cs", "private void OnOnboardingDualDownloadRequested", "_pendingOnboardingDownloadRequest ?? _lastOnboardingDownloadRequest", true)]
    [InlineData("MainWindow.Settings.cs", "private void PutControlsBackToSaved", "ApplySettingsToControls(afterRefusal: true)", true)]
    [InlineData("MainWindow.Settings.cs", "private void ApplySettingsToControls", "_isApplyingSettings = true", true)]
    [InlineData("MainWindow.Settings.cs", "private void ApplySettingsToControls", "pickModels: !afterRefusal", true)]
    [InlineData("MainWindow.Onboarding.Steps.cs", "private async Task AdvanceFromPolishChoiceAsync", "if (!saved || _onboarding.Choices != asked)", true)]
    [InlineData("MainWindow.SpeechEngine.cs", "private async Task ApplyPickedLanguageAsync", "say: true", true)]
    [InlineData("MainWindow.xaml.cs", "public MainWindow(", "SetOnboardingReliabilityNotice(savedFiles.Title", true)]
    [InlineData("MainWindow.Onboarding.cs", "private bool HeldForSetup", "_pendingOnboardingReliabilityNotice is null", true)]
    public void TheHandlerDoesWhatThePersonSees(string file, string method, string text, bool present)
    {
        var body = Body(file, method);

        Assert.Equal(present, body.Contains(text, StringComparison.Ordinal));
    }

    // Stopping Setup's timers also takes the closing film down, so a refused finish has to leave before it. Ref: #783.
    [Fact]
    public void ARefusedFinishLeavesTheLastScreenAsItWas()
    {
        var body = Body("MainWindow.Onboarding.cs", "private async Task FinishOnboardingAsync");
        var refused = body.IndexOf("if (!saved)", StringComparison.Ordinal);

        Assert.True(refused >= 0 && body.IndexOf("StopOnboardingTimers()", StringComparison.Ordinal) > refused);
    }

    private static AppSettings Saved(PolishPreferences polish) => AppSettings.Default with
    {
        HasCompletedOnboarding = true,
        Preferences = AppSettings.Default.Preferences with
        {
            Dictation = AppSettings.Default.Preferences.Dictation with
            {
                FinalEngine = FinalAsrEngine.Whisper,
                WhisperLanguage = "en",
                EnglishSpelling = EnglishSpelling.British,
                PushToTalkGesture = "F8",
                RecordingMode = DictationRecordingMode.Toggle,
            },
            Polish = polish,
        },
    };

    private static AppSettings Finish(AppSettings current, OnboardingChoices choices) => OnboardingFlow.WithChoices(
        OnboardingFlow.Completed(current),
        choices,
        (_, _) => "suggested",
        openAiKeyStored: true,
        openAiKeyEntered: false);

    private static WindowsSetupRecommendation Recommend(string language) => WindowsSetupRecommender.RecommendForSetup(
        new SetupHardwareSnapshot(
            InstalledRamGb: 8,
            GpuKind: GpuAccelerationKind.None,
            DedicatedVramGb: null,
            PhysicalCoreCount: 8,
            PerformanceCoreCount: 8,
            Architecture: ProcessorArchitectureKind.X64,
            AvailableDiskGb: 100,
            SelectedLanguageCode: language,
            SystemLanguageCode: "en-US"));

    private static string Body(string file, string method)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        var source = File.ReadAllText(Path.Combine(AppXamlSources.AppDirectory(directory!.FullName), file))
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        var start = source.IndexOf(method, StringComparison.Ordinal);
        Assert.True(start >= 0, $"'{method}' not found in {file}.");
        var braces = source.IndexOf("\n    }\n", start, StringComparison.Ordinal);
        var arrow = source.IndexOf(";\n", start, StringComparison.Ordinal);
        var firstBrace = source.IndexOf("\n    {\n", start, StringComparison.Ordinal);

        // A one-line "=>" method ends at its semicolon.
        var end = firstBrace < 0 || arrow < firstBrace ? arrow + 1 : braces;
        return source[start..end];
    }

    private sealed class Keys : IApiKeyStore
    {
        public string? Stored { get; private set; }

        public ApiKeyReadResult Read(PolishProvider provider) =>
            Stored is null ? ApiKeyReadResult.Missing : ApiKeyReadResult.Found(Stored);

        public void Store(PolishProvider provider, string value) => Stored = value;

        public void Delete(PolishProvider provider) => Stored = null;
    }

    private sealed class Models(PolishModelDiscoveryStatus answer) : IPolishModelSource
    {
        public string? RecommendedModel(PolishProvider provider) => null;

        public bool ModelIdBelongsTo(string? modelId, PolishProvider provider) => true;

        public Task<PolishModelDiscovery> DiscoverAsync(PolishProvider provider, string? ollamaEndpoint, CancellationToken cancellationToken) =>
            Task.FromResult(new PolishModelDiscovery(PolishModelDiscoveryStatus.Ready, []));

        public Task<PolishModelDiscovery> DiscoverWithKeyAsync(PolishProvider provider, string candidateKey, CancellationToken cancellationToken) =>
            Task.FromResult(new PolishModelDiscovery(answer, []));
    }
}
