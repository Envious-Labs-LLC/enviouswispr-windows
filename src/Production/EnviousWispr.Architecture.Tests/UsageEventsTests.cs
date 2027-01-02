using System.Net;
using System.Text.Json;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Services.Diagnostics;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The usage events about a new install: setup, model downloads and updates.</summary>
public sealed class UsageEventsTests
{
    private static readonly string[] EventNames =
    [
        "onboarding.started",
        "onboarding.screen_viewed",
        "onboarding.completed",
        "model_delivery.attempt_completed",
        "update.install_started",
        "update.install_completed",
        "update.install_failed",
        "update.offered",
        "update.check_failing",
        "update.automatic_given_up",
    ];

    private static readonly string[] GivenUpReasons =
        ["download_failed", "unverified", "not_unpacked", "waited_too_long"];

    private static readonly string[] ScreensAfterResume = ["permissions:resume", "downloads:back", "key:forward"];

    private static readonly string[] UpdateEvents =
        ["update.install_started", "update.install_completed", "update.install_failed"];

    private static readonly string[] TwoVisits = ["fresh", "again"];

    private static readonly string[] TwoStartsOneEnding =
        ["update.install_started", "update.install_failed", "update.install_started"];

    [Fact]
    public async Task SetupScreensAreReportedOnceWithTheirDirection()
    {
        var events = await CaptureAsync(service =>
        {
            service.RecordOnboardingScreen(OnboardingStep.Permissions, resumed: true);
            service.RecordOnboardingScreen(OnboardingStep.Permissions, resumed: true);
            service.RecordOnboardingScreen(OnboardingStep.Downloads, resumed: true);
            service.RecordOnboardingScreen(OnboardingStep.Permissions, resumed: true);
            service.RecordOnboardingScreen(OnboardingStep.Key, resumed: true);
            service.RecordOnboardingCompleted(false, WhisperModelIds.Final, OnboardingPolishChoiceKind.OpenAI);
        });

        Assert.Equal("resume", Assert.Single(events, e => e.Name == "onboarding.started").Text("entry"));
        Assert.Equal(
            ScreensAfterResume,
            events.Where(e => e.Name == "onboarding.screen_viewed").Select(e => e.Text("step") + ":" + e.Text("entry")));
        var completed = Assert.Single(events, e => e.Name == "onboarding.completed");
        Assert.Equal("skipped", completed.Text("practice"));
        Assert.Equal(WhisperModelIds.Final, completed.Text("speech_model"));
        Assert.Equal("openai", completed.Text("polish_choice"));
        Assert.True(completed.Properties.GetProperty("elapsed_seconds").GetInt64() >= 0);
    }

    [Fact]
    public async Task RunningSetupAgainCountsFromTheStart()
    {
        var events = await CaptureAsync(service =>
        {
            service.BeginOnboardingVisit(again: false);
            service.RecordOnboardingScreen(OnboardingStep.Welcome, resumed: false);
            service.RecordOnboardingCompleted(true, ParakeetModelIds.Final, OnboardingPolishChoiceKind.None);
            service.BeginOnboardingVisit(again: true);
            service.RecordOnboardingScreen(OnboardingStep.Welcome, resumed: false);
            service.RecordOnboardingCompleted(true, ParakeetModelIds.Final, OnboardingPolishChoiceKind.None);
        });

        Assert.Equal(TwoVisits, events.Where(e => e.Name == "onboarding.started").Select(e => e.Text("entry")));
        Assert.Equal(2, events.Count(e => e.Name == "onboarding.screen_viewed"));
        Assert.Equal(2, events.Count(e => e.Name == "onboarding.completed"));
    }

    [Fact]
    public async Task AnUpdateAttemptEndsOnce()
    {
        var events = await CaptureAsync(service =>
        {
            service.RecordUpdateInstallFailed(UsageUpdateFailure.AppClosed);
            service.RecordUpdateInstallStarted("1.0.0", "1.0.1", UpdateInstallSource.Button);
            service.RecordUpdateInstallFailed(UsageUpdateFailure.AppClosed);
            service.RecordUpdateInstallFailed(UsageUpdateFailure.DownloadFailed);
            service.RecordUpdateInstallStarted("1.0.0", "1.0.1", UpdateInstallSource.Automatic);
            service.LeaveUpdateOutcomeToNextStart();
            service.RecordUpdateInstallFailed(UsageUpdateFailure.AppClosed);
        });

        Assert.Equal(TwoStartsOneEnding, events.Select(e => e.Name));
        Assert.Equal("app_closed", events[1].Text("reason"));
        Assert.Equal("1.0.0", events[1].Text("from_version"));
        Assert.Equal("button", events[1].Text("source"));
        Assert.Equal("automatic", events[2].Text("source"));
    }

    [Fact]
    public void TheExitEndsAnOpenUpdateBeforeTelemetryCloses()
    {
        var exit = AppMethod("PrepareForExitAsync").ToString();
        var ending = exit.IndexOf("RecordUpdateInstallFailed(UsageUpdateFailure.AppClosed)", StringComparison.Ordinal);

        Assert.True(ending >= 0 && ending < exit.IndexOf("Lifetime().ExitAsync()", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADownloadAttemptNamesOnlyOurModels()
    {
        var events = await CaptureAsync(service =>
        {
            service.RecordModelDeliveryAttempt(EgOneModelCatalog.FullId, UsageModelResult.Ok, null, TimeSpan.FromSeconds(61.9), duringSetup: true);
            service.RecordModelDeliveryAttempt(EgMModelCatalog.ModelId, UsageModelResult.Ok, null, TimeSpan.FromSeconds(12.2), duringSetup: false);
            service.RecordModelDeliveryAttempt(
                "somebody's own model", UsageModelResult.Failed, DayOfWeek.Friday, TimeSpan.Zero, duringSetup: false);
        });

        Assert.Equal(3, events.Count);
        Assert.Equal(EgOneModelCatalog.FullId, events[0].Text("model"));
        Assert.Equal("ok", events[0].Text("result"));
        Assert.Equal(61, events[0].Properties.GetProperty("seconds").GetInt64());
        Assert.True(events[0].Properties.GetProperty("during_setup").GetBoolean());
        Assert.False(events[0].Properties.TryGetProperty("failure", out _));
        Assert.Equal(EgMModelCatalog.ModelId, events[1].Text("model"));
        Assert.Equal("ok", events[1].Text("result"));
        Assert.False(events[1].Properties.GetProperty("during_setup").GetBoolean());
        Assert.Equal("other", events[2].Text("model"));
        Assert.Equal("Friday", events[2].Text("failure"));
    }

    [Fact]
    public async Task UpdatesSayHowTheyEndedAndSendOnlyRealVersionNumbers()
    {
        var events = await CaptureAsync(service =>
        {
            service.RecordUpdateInstallStarted("1.0.0", "C:\\not a version", UpdateInstallSource.Button);
            service.RecordUpdateOutcomeOfStart([DirectUpdatePolicy.UpdatingFromArgument("1.0.0")], "1.0.1");
            service.RecordUpdateOutcomeOfStart([DirectUpdatePolicy.UpdatingFromArgument("1.0.0")], "1.0.0");
            service.RecordUpdateOutcomeOfStart(["app.exe"], "1.0.1");
        });

        Assert.Equal(
            UpdateEvents,
            events.Select(e => e.Name));
        Assert.Equal("1.0.0", events[0].Text("from_version"));
        Assert.False(events[0].Properties.TryGetProperty("to_version", out _));
        Assert.Equal("1.0.1", events[1].Text("to_version"));
        Assert.Equal("not_installed", events[2].Text("reason"));
        Assert.Equal("button", events[1].Text("source"));
        Assert.Equal("button", events[2].Text("source"));
    }

    [Fact]
    public async Task AStartAfterAnUnwatchedUpdateSaysItWasAutomatic()
    {
        var events = await CaptureAsync(service =>
        {
            string[] arguments =
                [DirectUpdatePolicy.UpdatingFromArgument("1.0.0"), DirectUpdatePolicy.InBackgroundArgument];
            service.RecordUpdateOutcomeOfStart(arguments, "1.0.1");
            service.RecordUpdateOutcomeOfStart(arguments, "1.0.0");
        });

        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal("automatic", e.Text("source")));
    }

    [Fact]
    public async Task OffersAndAFailingCheckAreSaidOnceAndGivingUpSaysWhy()
    {
        var events = await CaptureAsync(service =>
        {
            service.RecordUpdateOffered("1.0.0", "1.0.1", automatic: true);
            service.RecordUpdateOffered("1.0.0", "1.0.1", automatic: false);
            service.RecordUpdateOffered("1.0.0", "1.0.2", automatic: false);
            service.RecordUpdateCheckFailing("1.0.0");
            service.RecordUpdateCheckFailing("1.0.0");
            foreach (var reason in Enum.GetValues<AutomaticUpdateEnd>())
            {
                service.RecordAutomaticUpdateGivenUp("1.0.0", "C:\\not a version", reason);
            }
        });

        var offered = events.Where(e => e.Name == "update.offered").ToArray();
        Assert.Equal(["1.0.1", "1.0.2"], offered.Select(e => e.Text("to_version")));
        Assert.True(offered[0].Properties.GetProperty("automatic").GetBoolean());
        Assert.Equal("1.0.0", Assert.Single(events, e => e.Name == "update.check_failing").Text("from_version"));
        var givenUp = events.Where(e => e.Name == "update.automatic_given_up").ToArray();
        Assert.Equal(GivenUpReasons, givenUp.Select(e => e.Text("reason")));
        Assert.All(givenUp, e => Assert.False(e.Properties.TryGetProperty("to_version", out _)));
    }

    [Theory]
    [InlineData(false, "phc_test_key_for_windows_unit_test")]
    [InlineData(true, null)]
    public async Task TheUsageSwitchAndAMissingKeySendNothing(bool usageEnabled, string? apiKey)
    {
        var events = await CaptureAsync(
            service =>
            {
                service.RecordOnboardingScreen(OnboardingStep.Welcome, resumed: false);
                service.RecordOnboardingCompleted(true, ParakeetModelIds.Final, OnboardingPolishChoiceKind.None);
                service.RecordModelDeliveryAttempt(ParakeetModelIds.Final, UsageModelResult.Ok, null, TimeSpan.Zero, true);
                service.RecordUpdateInstallStarted("1.0.0", "1.0.1", UpdateInstallSource.Button);
                service.RecordUpdateInstallFailed(UsageUpdateFailure.Cancelled);
                service.RecordUpdateOutcomeOfStart([DirectUpdatePolicy.UpdatingFromArgument("1.0.0")], "1.0.1");
                service.RecordUpdateOffered("1.0.0", "1.0.1", automatic: true);
                service.RecordUpdateCheckFailing("1.0.0");
                service.RecordAutomaticUpdateGivenUp("1.0.0", "1.0.1", AutomaticUpdateEnd.WaitedTooLong);
            },
            usageEnabled,
            apiKey);

        Assert.Empty(events);
    }

    [Fact]
    public void ThePrivacyDocumentNamesEveryNewEvent()
    {
        var text = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "docs", "privacy", "observability.md"));
        Assert.All(EventNames, name => Assert.Contains("`" + name + "`", text, StringComparison.Ordinal));
    }

    [Fact]
    public void EveryBusyAnswerToAPressedUpdateIsCounted()
    {
        var answers = AppMethod("ExecuteStoreUpdateInstallAsync").DescendantNodes().OfType<ExpressionStatementSyntax>()
            .Where(line => line.ToString().Contains("SetUpdateStatus(", StringComparison.Ordinal) &&
                line.ToString().Contains("Busy", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(3, answers.Length);
        Assert.All(answers, answer => Assert.Contains(
            "RecordUpdateInstallFailed(UsageUpdateFailure.Busy)", answer.Parent!.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public void AMissingModelIsAFailureOnlyAfterSetup()
    {
        var write = Assert.Single(
            MissingModelBranch().DescendantNodes().OfType<InvocationExpressionSyntax>(),
            call => call.ToString().Contains("AppEventCode.DictationTranscriptionFailed", StringComparison.Ordinal));

        Assert.Contains(
            write.Ancestors().OfType<IfStatementSyntax>(),
            guard => guard.Condition.ToString() == "_settings.HasCompletedOnboarding");
    }

    [Fact]
    public void AStartWithoutAModelProbesTheHardwareBeforeCounting()
    {
        var branch = MissingModelBranch().ToString();

        Assert.Contains("RecordAppLaunchedWithHardwareAsync(", branch, StringComparison.Ordinal);
        Assert.DoesNotContain("hardware: null", branch, StringComparison.Ordinal);
    }

    private static MethodDeclarationSyntax AppMethod(string name)
    {
        var path = Path.Combine(
            FindRepositoryRoot(), "src", "Production", "EnviousWispr.App", "App.TrayAndLifecycle.cs");
        return Assert.Single(
            CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>(),
            method => method.Identifier.Text == name);
    }

    private static IfStatementSyntax MissingModelBranch()
    {
        var path = Path.Combine(
            FindRepositoryRoot(), "src", "Production", "EnviousWispr.App", "App.Transcription.cs");
        var start = Assert.Single(
            CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>(),
            method => method.Identifier.Text == "ConfigureTranscriptionCoreAsync");
        return Assert.Single(
            start.DescendantNodes().OfType<IfStatementSyntax>(),
            candidate => candidate.Condition.ToString() == "modelDirectory is null");
    }

    private static async Task<List<SentEvent>> CaptureAsync(
        Action<WindowsObservabilityService> act,
        bool usageEnabled = true,
        string? apiKey = "phc_test_key_for_windows_unit_test")
    {
        var sent = new List<SentEvent>();
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var handler = new BodyHandler();
            var identity = WindowsObservabilityIdentity.CreateDefault(
                ReleaseIdentity.Stable, installOrigin: InstallOrigin.MicrosoftStore, appVersion: "1.0.0");
            var postHog = new PostHogTelemetryClient(
                apiKey: apiKey,
                host: new Uri("https://us.i.posthog.com"),
                dataDirectory: directory,
                identity: identity,
                usageMetricsEnabled: usageEnabled,
                messageHandler: handler,
                startBackgroundFlushLoop: false);
            var sentry = new SentryCrashClient(
                dsn: null,
                identity: identity,
                sendCrashReportsAtLaunch: false,
                usageMetricsEnabled: usageEnabled,
                postHogDistinctId: postHog.DistinctId);
            await using var service = new WindowsObservabilityService(postHog, sentry, identity);

            act(service);
            await postHog.FlushAsync();

            foreach (var body in handler.Bodies)
            {
                using var document = JsonDocument.Parse(body);
                sent.AddRange(document.RootElement.GetProperty("batch").EnumerateArray().Select(item => new SentEvent(
                    item.GetProperty("event").GetString()!,
                    item.GetProperty("properties").Clone())));
            }
        });
        return sent;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }

    private sealed record SentEvent(string Name, JsonElement Properties)
    {
        public string? Text(string property) => Properties.GetProperty(property).GetString();
    }

    private sealed class BodyHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
