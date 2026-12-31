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
    ];

    private static readonly string[] ScreensAfterResume = ["permissions:resume", "downloads:back", "key:forward"];

    private static readonly string[] UpdateEvents =
        ["update.install_started", "update.install_completed", "update.install_failed"];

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
    public async Task ADownloadAttemptNamesOnlyOurModels()
    {
        var events = await CaptureAsync(service =>
        {
            service.RecordModelDeliveryAttempt(EgOneModelCatalog.FullId, UsageModelResult.Ok, null, TimeSpan.FromSeconds(61.9), duringSetup: true);
            service.RecordModelDeliveryAttempt(
                "somebody's own model", UsageModelResult.Failed, DayOfWeek.Friday, TimeSpan.Zero, duringSetup: false);
        });

        Assert.Equal(2, events.Count);
        Assert.Equal(EgOneModelCatalog.FullId, events[0].Text("model"));
        Assert.Equal("ok", events[0].Text("result"));
        Assert.Equal(61, events[0].Properties.GetProperty("seconds").GetInt64());
        Assert.True(events[0].Properties.GetProperty("during_setup").GetBoolean());
        Assert.False(events[0].Properties.TryGetProperty("failure", out _));
        Assert.Equal("other", events[1].Text("model"));
        Assert.Equal("Friday", events[1].Text("failure"));
    }

    [Fact]
    public async Task UpdatesSayHowTheyEndedAndSendOnlyRealVersionNumbers()
    {
        var events = await CaptureAsync(service =>
        {
            service.RecordUpdateInstallStarted("1.0.0", "C:\\not a version");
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
                service.RecordUpdateInstallStarted("1.0.0", "1.0.1");
                service.RecordUpdateInstallFailed("1.0.0", UsageUpdateFailure.Cancelled);
                service.RecordUpdateOutcomeOfStart([DirectUpdatePolicy.UpdatingFromArgument("1.0.0")], "1.0.1");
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
        var path = Path.Combine(
            FindRepositoryRoot(), "src", "Production", "EnviousWispr.App", "App.TrayAndLifecycle.cs");
        var install = Assert.Single(
            CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>(),
            method => method.Identifier.Text == "ExecuteStoreUpdateInstallAsync");
        var answers = install.DescendantNodes().OfType<ExpressionStatementSyntax>()
            .Where(line => line.ToString().Contains("SetUpdateStatus(", StringComparison.Ordinal) &&
                line.ToString().Contains("Busy", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(3, answers.Length);
        Assert.All(answers, answer => Assert.Contains(
            "ReportUpdateBusy();", answer.Parent!.ToString(), StringComparison.Ordinal));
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
