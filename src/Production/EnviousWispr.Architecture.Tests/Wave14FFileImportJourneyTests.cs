using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.Settings;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave14FFileImportJourneyTests
{
    private static readonly string[] SecretPathTokens =
    [
        "Zebra",
        "Secret",
        "Interview",
        "<user>",
        "C:\\Users",
    ];

    private sealed class FakeJourneyClock
    {
        private readonly TimeSpan _start = TimeSpan.FromSeconds(100);
        public TimeSpan Now { get; private set; }

        public FakeJourneyClock()
        {
            Now = _start;
        }

        public void Advance(double seconds) => Now += TimeSpan.FromSeconds(seconds);
    }

    [Fact]
    public void FullAttemptCapturesStepsTimingsPolishChoiceAndExtensionOnlySavesOnce()
    {
        var clock = new FakeJourneyClock();
        var usageMetricsOn = true;
        var tracker = new FileImportJourneyTracker(() => usageMetricsOn, () => clock.Now);

        tracker.NoteScreenOpened(isPolishActive: true, polishBlock: "needs_setup");
        tracker.NoteFilePickedAndReady(FileImportJourneySource.File);

        clock.Advance(5);
        tracker.NoteScreenVisibility(isVisible: false, isPolishActive: true, polishBlock: "needs_setup");
        clock.Advance(100);
        tracker.NoteScreenOpened(isPolishActive: true, polishBlock: "needs_setup");
        tracker.NotePolishChoiceChanged();
        tracker.NotePolishState(isPolishActive: true, polishBlock: null);
        clock.Advance(3);

        tracker.NoteStartRequested();
        tracker.NotePolishState(isPolishActive: false, polishBlock: null);
        clock.Advance(2);
        tracker.NoteAdmitted(polishFollowsDictation: false);
        tracker.NoteStepReached(FileImportJourneyStep.Done);
        tracker.NotePolishState(isPolishActive: false, polishBlock: null);
        tracker.NoteResultAvailable();

        tracker.NoteCopyPressed();
        tracker.NoteSaved(@"C:\Users\<user>\Zebra-Secret-Interview.srt");
        tracker.NoteSaved(".vtt");
        tracker.NoteSaved("Zebra-Secret-Interview.txt");

        var summary = tracker.Complete(FileImportJourneyEnd.StartOver);
        Assert.NotNull(summary);
        Assert.Equal(FileImportJourneyEnd.StartOver, summary.End);
        Assert.Equal(FileImportJourneySource.File, summary.Source);
        Assert.Equal(2, summary.ScreenOpens);
        Assert.True(summary.FileReady);
        Assert.Null(summary.UploadRefusal);
        Assert.Equal(FileImportJourneyStep.Done, summary.FurthestStep);
        Assert.Equal(0, summary.BackMoves);
        Assert.Equal(8.0, summary.PolishSeconds, precision: 3);
        Assert.Equal("needs_setup", summary.PolishBlocked);
        Assert.True(summary.PolishChangedInWizard);
        Assert.Equal(1, summary.StartRequests);
        Assert.Equal(1, summary.Starts);
        Assert.True(summary.Started);
        Assert.Equal(108.0, summary.StartSeconds!.Value, precision: 3);
        Assert.False(summary.PolishFollowsDictation);
        Assert.Equal(0, summary.Repolishes);
        Assert.Null(summary.LastStartRefusal);
        Assert.False(summary.Stopped);
        Assert.True(summary.ResultAvailable);
        Assert.False(summary.PlayedAudio);
        Assert.Equal(1, summary.CopyPresses);
        Assert.Equal(1, summary.SavesTxt);
        Assert.Equal(1, summary.SavesSrt);
        Assert.Equal(1, summary.SavesVtt);

        var props = summary.ToProperties();
        Assert.False(props.ContainsKey("$value"));
        Assert.False(props.ContainsKey("upload_refusal"));
        Assert.False(props.ContainsKey("last_start_refusal"));
        foreach (var pair in props)
        {
            var text = pair.Value?.ToString() ?? string.Empty;
            foreach (var secret in SecretPathTokens)
            {
                Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
            }
        }

        // StartOver closed the attempt; subsequent exit sees nothing until a new pick or visit.
        Assert.Null(tracker.CompleteForExit());
    }

    [Fact]
    public void EmptyAttemptSuppressionAndIdempotentExitFlushMatchContract()
    {
        var clock = new FakeJourneyClock();
        var tracker = new FileImportJourneyTracker(() => true, () => clock.Now);

        // Nothing visited and no file ready -> emits nothing.
        Assert.Null(tracker.CompleteForExit());

        // Off-screen invalid incoming path with screen_opens == 0 && !file_ready -> emits nothing.
        tracker.NoteUploadRefusal(FileImportJourneySource.Incoming, "cannot_read");
        Assert.Null(tracker.CompleteForExit());

        // Opening screen twice with no file ready does emit on exit and flushes at most once.
        tracker.NoteScreenOpened(isPolishActive: true, polishBlock: "off");
        clock.Advance(4);
        tracker.NoteScreenVisibility(isVisible: false, isPolishActive: true, polishBlock: "off");
        clock.Advance(50);
        tracker.NoteScreenOpened(isPolishActive: true, polishBlock: "off");
        clock.Advance(2);

        var summary = tracker.CompleteForExit();
        Assert.NotNull(summary);
        Assert.Equal(FileImportJourneyEnd.AppExit, summary.End);
        Assert.Null(summary.Source);
        Assert.Equal(2, summary.ScreenOpens);
        Assert.False(summary.FileReady);
        Assert.Equal(FileImportJourneyStep.ChooseFile, summary.FurthestStep);
        Assert.Equal(6.0, summary.PolishSeconds, precision: 3);
        Assert.False(summary.Started);

        var props = summary.ToProperties();
        Assert.False(props.ContainsKey("source"));
        Assert.False(props.ContainsKey("start_seconds"));
        Assert.False(props.ContainsKey("polish_follows_dictation"));

        // Second flush is idempotent.
        Assert.Null(tracker.CompleteForExit());
    }

    [Fact]
    public void EachPickEndsPreviousAttemptAndFirstPickAdoptsScreenOpens()
    {
        var clock = new FakeJourneyClock();
        var tracker = new FileImportJourneyTracker(() => true, () => clock.Now);

        tracker.NoteScreenOpened(isPolishActive: true, polishBlock: null);
        Assert.Null(tracker.CompleteIfPicked(FileImportJourneyEnd.NewFile));

        // Bad file drop on open screen sets upload_refusal, closed when next pick arrives.
        tracker.NoteUploadRefusal(FileImportJourneySource.Drop, "unsupported_format");
        Assert.True(tracker.HasPick);

        var refusedSummary = tracker.CompleteIfPicked(FileImportJourneyEnd.NewFile);
        Assert.NotNull(refusedSummary);
        Assert.Equal(FileImportJourneyEnd.NewFile, refusedSummary.End);
        Assert.Equal(FileImportJourneySource.Drop, refusedSummary.Source);
        Assert.Equal(1, refusedSummary.ScreenOpens);
        Assert.False(refusedSummary.FileReady);
        Assert.Equal("unsupported_format", refusedSummary.UploadRefusal);
        Assert.Null(refusedSummary.StartSeconds);

        // Next pick adopts no phantom screen opens when screen didn't re-appear.
        tracker.NoteFilePickedAndReady(FileImportJourneySource.Incoming);
        tracker.NoteBackMove();
        clock.Advance(4);
        tracker.NoteStartRequested();
        tracker.NoteAdmitted(polishFollowsDictation: true);
        var incomingSummary = tracker.CompleteIfPicked(FileImportJourneyEnd.NewFile);
        Assert.NotNull(incomingSummary);
        Assert.Equal(FileImportJourneySource.Incoming, incomingSummary.Source);
        Assert.Equal(0, incomingSummary.ScreenOpens);
        Assert.True(incomingSummary.FileReady);
        Assert.Null(incomingSummary.UploadRefusal);
        Assert.Equal(1, incomingSummary.BackMoves);
        Assert.Equal(FileImportJourneyStep.Transcribing, incomingSummary.FurthestStep);
    }

    [Fact]
    public void StartRefusalAndCancellationRulesAreRecordedAccurately()
    {
        var clock = new FakeJourneyClock();
        var tracker = new FileImportJourneyTracker(() => true, () => clock.Now);

        tracker.NoteScreenOpened();
        tracker.NoteFilePickedAndReady(FileImportJourneySource.File);
        clock.Advance(2);

        tracker.NoteStartRequested();
        tracker.NoteRefusal("dictation_active");

        clock.Advance(3);
        tracker.NoteStartRequested();
        tracker.NoteAdmitted(polishFollowsDictation: true);

        // Post-admission outcome refusal or failure does not clobber start or create upload_refusal.
        tracker.NoteRefusal("failed");
        tracker.NoteStopped();

        var summary = tracker.CompleteForExit();
        Assert.NotNull(summary);
        Assert.Equal(2, summary.StartRequests);
        Assert.Equal(1, summary.Starts);
        Assert.Equal(0, summary.Repolishes);
        Assert.Equal("dictation_active", summary.LastStartRefusal);
        Assert.Null(summary.UploadRefusal);
        Assert.True(summary.Stopped);
        Assert.Equal(5.0, summary.StartSeconds!.Value, precision: 3);
    }

    [Fact]
    public void PrivacyOptOutLatchNeverEmitsAttemptEvenIfReEnabledBeforeEnd()
    {
        var clock = new FakeJourneyClock();
        var metricsOn = true;
        var tracker = new FileImportJourneyTracker(() => metricsOn, () => clock.Now);

        // 1. Opened while enabled -> disabled mid-attempt -> re-enabled -> NEVER emits.
        tracker.NoteScreenOpened();
        tracker.NoteFilePickedAndReady(FileImportJourneySource.File);
        metricsOn = false;
        tracker.NoteUsageMetricsEnabled(false);
        metricsOn = true;
        tracker.NoteUsageMetricsEnabled(true);
        tracker.NoteScreenVisibility(isVisible: false, isPolishActive: true);
        tracker.NoteScreenOpened();
        Assert.Null(tracker.Complete(FileImportJourneyEnd.StartOver));

        // 2. Opened while disabled -> enabled before ending -> still NEVER emits.
        metricsOn = false;
        tracker.NoteScreenOpened();
        tracker.NoteFilePickedAndReady(FileImportJourneySource.Drop);
        metricsOn = true;
        Assert.Null(tracker.CompleteForExit());

        // 3. Subsequent brand-new attempt with sharing ON DOES emit cleanly.
        tracker.NoteScreenOpened();
        tracker.NoteFilePickedAndReady(FileImportJourneySource.File);
        var validSummary = tracker.CompleteForExit();
        Assert.NotNull(validSummary);
        Assert.Equal(FileImportJourneySource.File, validSummary.Source);
    }

    [Fact]
    public async Task WindowsObservabilityServiceCapturesAndRedactsFileImportJourneyWithoutPii()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            Assert.True(SentryDsnDescriptor.TryParse("https://publickey123@o99.ingest.sentry.io/456789", out var dsn));
            var postHogHandler = new RecordingHttpMessageHandler();
            var sentryHandler = new RecordingHttpMessageHandler();
            var identity = WindowsObservabilityIdentity.CreateDefault(ReleaseIdentity.Stable, installOrigin: InstallOrigin.MicrosoftStore, appVersion: "0.20.0");

            var postHog = new PostHogTelemetryClient(
                apiKey: "phc_test_key_for_windows_unit_test",
                host: new Uri("https://us.i.posthog.com"),
                dataDirectory: directory,
                identity: identity,
                usageMetricsEnabled: true,
                messageHandler: postHogHandler,
                startBackgroundFlushLoop: false);
            var sentry = new SentryCrashClient(
                dsn: dsn,
                identity: identity,
                sendCrashReportsAtLaunch: true,
                usageMetricsEnabled: true,
                postHogDistinctId: postHog.DistinctId,
                messageHandler: sentryHandler);

            await using var service = new WindowsObservabilityService(postHog, sentry, identity);
            var clock = new FakeJourneyClock();
            var tracker = new FileImportJourneyTracker(() => true, () => clock.Now);
            tracker.NoteScreenOpened(isPolishActive: true, polishBlock: "no_key");
            tracker.NoteFilePickedAndReady(FileImportJourneySource.Drop);
            clock.Advance(6);
            tracker.NoteStartRequested();
            tracker.NoteAdmitted(polishFollowsDictation: true);
            tracker.NoteStepReached(FileImportJourneyStep.Done);
            tracker.NoteResultAvailable();
            tracker.NoteSaved(@"C:\Users\<user>\Confidential-Acquisition-Audio.vtt");

            var summary = tracker.CompleteForExit();
            Assert.NotNull(summary);
            Assert.True(service.CaptureFileImportJourney(summary));
            Assert.Equal(1, await postHog.FlushAsync());
            Assert.Empty(sentryHandler.Requests);

            var request = Assert.Single(postHogHandler.Requests);
            Assert.DoesNotContain("<user>", request.Body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Confidential", request.Body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("$value", request.Body, StringComparison.Ordinal);

            using var doc = JsonDocument.Parse(request.Body);
            var item = Assert.Single(doc.RootElement.GetProperty("batch").EnumerateArray());
            Assert.Equal("file_import_journey", item.GetProperty("event").GetString());
            var props = item.GetProperty("properties");
            Assert.Equal("app_exit", props.GetProperty("end").GetString());
            Assert.Equal("drop", props.GetProperty("source").GetString());
            Assert.Equal(1, props.GetProperty("screen_opens").GetInt32());
            Assert.True(props.GetProperty("file_ready").GetBoolean());
            Assert.Equal("done", props.GetProperty("furthest_step").GetString());
            Assert.Equal("no_key", props.GetProperty("polish_blocked").GetString());
            Assert.True(props.GetProperty("started").GetBoolean());
            Assert.Equal(1, props.GetProperty("saves_vtt").GetInt32());
            Assert.Equal(6, props.GetProperty("telemetry_policy_version").GetInt32());
        });
    }

    [Fact]
    public void PresentationAndPipelineClassifiersCoverAllBlockersAndStartRefusals()
    {
        Assert.Null(FileTranscriptionPolishPresentation.ClassifyPolishBlockCategory(
            new HistoryPolishReadiness(PolishProvider.OpenAI, "OpenAI", IsEnabled: true, IsReady: true)));
        Assert.Equal("off", FileTranscriptionPolishPresentation.ClassifyPolishBlockCategory(
            new HistoryPolishReadiness(PolishProvider.None, "Off", IsEnabled: false, IsReady: false)));
        Assert.Equal("no_key", FileTranscriptionPolishPresentation.ClassifyPolishBlockCategory(
            new HistoryPolishReadiness(PolishProvider.OpenAI, "OpenAI \u00B7 No key", IsEnabled: true, IsReady: false, PolishBlockReason.NoKey)));
        Assert.Equal("key_rejected", FileTranscriptionPolishPresentation.ClassifyPolishBlockCategory(
            new HistoryPolishReadiness(PolishProvider.Anthropic, "Anthropic \u00B7 Key rejected", IsEnabled: true, IsReady: false, PolishBlockReason.KeyRejected)));
        Assert.Equal("sign_in", FileTranscriptionPolishPresentation.ClassifyPolishBlockCategory(
            new HistoryPolishReadiness(PolishProvider.OpenAI, "OpenAI \u00B7 Sign in", IsEnabled: true, IsReady: false, PolishBlockReason.SignIn)));
        Assert.Equal("limit_reached", FileTranscriptionPolishPresentation.ClassifyPolishBlockCategory(
            new HistoryPolishReadiness(PolishProvider.OpenAI, "OpenAI \u00B7 Limit reached", IsEnabled: true, IsReady: false, PolishBlockReason.LimitReached)));
        Assert.Equal("plan_unavailable", FileTranscriptionPolishPresentation.ClassifyPolishBlockCategory(
            new HistoryPolishReadiness(PolishProvider.OpenAI, "OpenAI \u00B7 Plan unavailable", IsEnabled: true, IsReady: false, PolishBlockReason.PlanUnavailable)));
        Assert.Equal("needs_model", FileTranscriptionPolishPresentation.ClassifyPolishBlockCategory(
            new HistoryPolishReadiness(PolishProvider.Gemini, "Gemini \u00B7 Pick a model", IsEnabled: true, IsReady: false, PolishBlockReason.NeedsModel)));
        Assert.Equal("invalid_endpoint", FileTranscriptionPolishPresentation.ClassifyPolishBlockCategory(
            new HistoryPolishReadiness(PolishProvider.Ollama, "Ollama \u00B7 Check endpoint", IsEnabled: true, IsReady: false, PolishBlockReason.InvalidEndpoint)));
        Assert.Equal("needs_setup", FileTranscriptionPolishPresentation.ClassifyPolishBlockCategory(
            new HistoryPolishReadiness(PolishProvider.EgOne, "EG-1 \u00B7 Setup needed", IsEnabled: true, IsReady: false)));

        var localReady = new HistoryPolishReadiness(PolishProvider.EgOne, "EG-1", IsEnabled: true, IsReady: true);
        Assert.True(FileTranscriptionPolishPresentation.DoesFollowDictationPolishPolicy(localReady, currentChoiceEnabled: true));
        Assert.False(FileTranscriptionPolishPresentation.DoesFollowDictationPolishPolicy(localReady, currentChoiceEnabled: false));

        var cloudReady = new HistoryPolishReadiness(PolishProvider.OpenAI, "OpenAI", IsEnabled: true, IsReady: true);
        Assert.False(FileTranscriptionPolishPresentation.DoesFollowDictationPolishPolicy(cloudReady, currentChoiceEnabled: false));
        Assert.True(FileTranscriptionPolishPresentation.DoesFollowDictationPolishPolicy(cloudReady, currentChoiceEnabled: true));

        Assert.Equal("dictation_active", FileTranscriptionStepState.ClassifyStartRefusal(
            new SessionHoldAttempt(null, SessionHoldRefusal.Dictation)));
        Assert.Equal("update_in_progress", FileTranscriptionStepState.ClassifyStartRefusal(
            new SessionHoldAttempt(null, SessionHoldRefusal.Held, SessionHolder.UpdateApply)));
        Assert.Equal("file_transcription_active", FileTranscriptionStepState.ClassifyStartRefusal(
            new SessionHoldAttempt(null, SessionHoldRefusal.Held, SessionHolder.FileTranscription)));
        Assert.Equal("engine_updating", FileTranscriptionStepState.ClassifyStartRefusal(
            new SessionHoldAttempt(null, SessionHoldRefusal.Held, SessionHolder.SpeechEngineSwitch)));
        Assert.Equal("data_deletion", FileTranscriptionStepState.ClassifyStartRefusal(
            new SessionHoldAttempt(null, SessionHoldRefusal.Held, SessionHolder.DataDeletion)));
        Assert.Equal("pasting", FileTranscriptionStepState.ClassifyStartRefusal(
            new SessionHoldAttempt(null, SessionHoldRefusal.Held, SessionHolder.LastDictationReuse)));
        Assert.Equal("engine_busy", FileTranscriptionStepState.ClassifyStartRefusal(null));
    }

    [Fact]
    public void AppLifecycleEmitsAppExitStrictlyFromPrepareForExitAsyncAndTracksLineLimitsCleanly()
    {
        var root = FindRepositoryRoot();
        var appDir = Path.Combine(root, "src", "Production", "EnviousWispr.App");
        var lifecyclePath = Path.Combine(appDir, "App.TrayAndLifecycle.cs");
        var appXamlCsPath = Path.Combine(appDir, "App.xaml.cs");
        var transcribePath = Path.Combine(appDir, "MainWindow.TranscribeFile.cs");
        var navigationPath = Path.Combine(appDir, "MainWindow.Navigation.cs");
        var journeyPath = Path.Combine(root, "src", "Production", "EnviousWispr.Core", "Diagnostics", "FileImportJourney.cs");

        string[] wave14FFiles = [journeyPath, transcribePath, navigationPath];
        foreach (var path in wave14FFiles)
        {
            var text = File.ReadAllText(path);
            Assert.DoesNotContain('\u2014', text);
            Assert.DoesNotContain('\u2013', text);
        }

        Assert.True(File.ReadAllLines(transcribePath).Length < 950);
        Assert.True(File.ReadAllLines(navigationPath).Length < 950);

        var lifecycleRoot = CSharpSyntaxTree.ParseText(File.ReadAllText(lifecyclePath)).GetCompilationUnitRoot();
        var flushCallers = lifecycleRoot.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Where(call => call.ToString().Contains("FlushFileImportJourneyForExit", StringComparison.Ordinal))
            .Select(call => call.Ancestors().OfType<MethodDeclarationSyntax>().First().Identifier.ValueText)
            .ToArray();
        Assert.Equal("PrepareForExitAsync", Assert.Single(flushCallers));

        var exitCalls = Directory.EnumerateFiles(appDir, "*.cs", SearchOption.AllDirectories)
            .SelectMany(file => CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            .Count(call => call.ToString().Contains("CompleteFileImportJourneysForExit", StringComparison.Ordinal));
        Assert.Equal(1, exitCalls);

        var appXamlCs = File.ReadAllText(appXamlCsPath);
        Assert.Contains("NotifyFileImportUsageMetricsChanged(observability.ShareAnonymousTelemetry);", appXamlCs, StringComparison.Ordinal);

        var settingsCs = File.ReadAllText(Path.Combine(appDir, "MainWindow.Settings.cs"));
        Assert.Contains("NotifyFileImportUsageMetricsToggle(ShareUsageMetricsToggle.IsOn);", settingsCs, StringComparison.Ordinal);

        var windowCs = File.ReadAllText(Path.Combine(appDir, "MainWindow.xaml.cs"));
        Assert.Contains("UpdateTranscribeFileJourneyScreenVisibility();", windowCs, StringComparison.Ordinal);

        var transcribeCs = string.Join('\n', Directory.EnumerateFiles(appDir, "MainWindow.TranscribeFile*.cs").Select(File.ReadAllText));
        Assert.Contains("AbortIfTranscribeFileBusy()", transcribeCs, StringComparison.Ordinal);
        Assert.Contains("_displayedResultJourney?.NoteCopyPressed()", transcribeCs, StringComparison.Ordinal);
        Assert.Contains("RecordDisplayedResultSaved(", transcribeCs, StringComparison.Ordinal);
        Assert.Contains("EmitAndClearDisplayedResultJourney(FileImportJourneyEnd.NewFile)", transcribeCs, StringComparison.Ordinal);
        Assert.Contains("EmitJourneysForStartOver()", transcribeCs, StringComparison.Ordinal);
        Assert.Contains("NoteStepReached(FileImportJourneyStep.SetUp)", transcribeCs, StringComparison.Ordinal);
        Assert.Contains("NoteAudioPlayed()", transcribeCs, StringComparison.Ordinal);
        Assert.Contains("IsTranscribeFilePolishSetupActive()", transcribeCs, StringComparison.Ordinal);
        Assert.Contains("NoteScreenVisibility(", transcribeCs, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "EnviousWispr.Windows.slnx")))
        {
            current = current.Parent;
        }

        Assert.NotNull(current);
        return current.FullName;
    }

    private sealed class RecordingHttpMessageHandler : HttpMessageHandler
    {
        private readonly Lock _lock = new();

        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            lock (_lock)
            {
                Requests.Add(new CapturedRequest(body));
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":1}", Encoding.UTF8, "application/json"),
            };
        }

        public sealed record CapturedRequest(string Body);
    }
}
