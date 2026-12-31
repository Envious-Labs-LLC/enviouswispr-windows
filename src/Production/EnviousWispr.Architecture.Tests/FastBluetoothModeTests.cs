using System.Collections.Concurrent;
using System.Text.Json;
using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Feedback;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.Feedback;
using EnviousWispr.Services.Settings;
using NAudio.CoreAudioApi.Interfaces;
using FakeRecorderFactory = EnviousWispr.Architecture.Tests.WasapiAudioCaptureTests.FakeRecorderFactory;
using FakeRecorderSession = EnviousWispr.Architecture.Tests.WasapiAudioCaptureTests.FakeRecorderSession;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Fast Bluetooth Mode (#840): the hold after a dictation, when it lets go, and what is saved about it.</summary>
public sealed class FastBluetoothModeTests
{
    private static readonly AudioDeviceId Headset = new("headset-a");
    private static readonly AudioDeviceId Wired = new("wired-b");
    private static readonly TimeSpan TestTimeout = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan Check = HeadsetHold.PlaybackCheckInterval;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AHeldHeadsetStaysReadyForTwoMinutesWithReadinessOffAndTheNextDictationKeepsItsStart()
    {
        await using var rig = await Rig.CreateAsync(MicrophoneWarmPolicy.Off, Headset);

        await rig.DictateAsync(Headset);
        Assert.Equal(Headset, rig.Capture.HeldHeadset);

        rig.Clock.Advance(HeadsetHold.Duration - Check);
        var ready = rig.Recorders[0];
        Assert.False(ready.Disposed);
        ready.Emit(0.6f);

        Assert.True((await rig.Capture.StartAsync(new AudioCaptureRequest(DictationSessionId.Create(), Headset))).Succeeded);
        ready.Emit(0.75f);
        var second = await rig.Capture.StopAsync();

        // The sound from before the press is in the dictation: the first word is not lost.
        Assert.Equal([0.6f, 0.75f], second.Samples.ToArray());
        Assert.Single(rig.Recorders);

        rig.Clock.Advance(HeadsetHold.Duration);
        Assert.True(ready.Disposed);
        Assert.Null(rig.Capture.HeldHeadset);
    }

    [Fact]
    public async Task MusicThatComesBackAfterADictationLetsTheHeadsetGo()
    {
        // "Media during dictation" pauses the music while recording and resumes it afterwards.
        var musicPlaying = false;
        await using var rig = await Rig.CreateAsync(MicrophoneWarmPolicy.Seconds30, Headset, () => !musicPlaying);

        await rig.DictateAsync(Headset);
        rig.Clock.Advance(Check);
        Assert.False(rig.Recorders[0].Disposed);

        musicPlaying = true;
        rig.Clock.Advance(Check);

        Assert.True(rig.Recorders[0].Disposed);
        Assert.Null(rig.Capture.HeldHeadset);
    }

    [Fact]
    public async Task AHeadsetNobodyCanVouchForIsLetGo()
    {
        await using var rig = await Rig.CreateAsync(
            MicrophoneWarmPolicy.Seconds30, Headset, () => throw new InvalidOperationException("no answer"));

        await rig.DictateAsync(Headset);
        rig.Clock.Advance(Check);

        Assert.True(rig.Recorders[0].Disposed);
    }

    [Fact]
    public async Task TheCheckRunsOnlyWhileASwitchedOnHeadsetIsHeld()
    {
        await using var rig = await Rig.CreateAsync(MicrophoneWarmPolicy.Seconds30, Headset);

        // Another microphone, kept open by readiness: nothing to ask.
        await rig.DictateAsync(Wired);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, rig.Checks);

        // The headset, held: asked twice a second.
        await rig.DictateAsync(Headset);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(4, rig.Checks);

        // While it records: not asked.
        Assert.True((await rig.Capture.StartAsync(new AudioCaptureRequest(DictationSessionId.Create(), Headset))).Succeeded);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(4, rig.Checks);
        rig.Recorders[^1].Emit(0.1f);
        await rig.Capture.StopAsync();
    }

    [Fact]
    public async Task SwitchingTheHeadsetOffGivesItBackAtOnce()
    {
        await using var rig = await Rig.CreateAsync(MicrophoneWarmPolicy.Always, Headset);
        await rig.DictateAsync(Headset);

        await rig.Capture.SetHeldHeadsetsAsync([]);

        Assert.True(rig.Recorders[0].Disposed);
        Assert.Null(rig.Capture.HeldHeadset);
    }

    [Fact]
    public async Task ChangingMicrophoneReadinessDoesNotShortenTheHold()
    {
        await using var rig = await Rig.CreateAsync(MicrophoneWarmPolicy.Seconds30, Headset);
        await rig.DictateAsync(Headset);

        await rig.Capture.SetWarmPolicyAsync(MicrophoneWarmPolicy.Off);
        rig.Clock.Advance(TimeSpan.FromSeconds(60));

        Assert.False(rig.Recorders[0].Disposed);
    }

    [Fact]
    public async Task SwitchingOnWhileTheMicrophoneWaitsGivesItTheHeadsetTime()
    {
        await using var rig = await Rig.CreateAsync(MicrophoneWarmPolicy.Seconds30, held: null);
        await rig.DictateAsync(Headset);

        await rig.Capture.SetHeldHeadsetsAsync([Headset]);
        rig.Clock.Advance(TimeSpan.FromSeconds(60));

        Assert.Equal(Headset, rig.Capture.HeldHeadset);
    }

    [Fact]
    public async Task WithTheSwitchOffAHeadsetFollowsMicrophoneReadinessAsBefore()
    {
        await using var rig = await Rig.CreateAsync(MicrophoneWarmPolicy.Seconds30, held: null);
        await rig.DictateAsync(Headset);

        Assert.Null(rig.Capture.HeldHeadset);
        rig.Clock.Advance(TimeSpan.FromSeconds(30));

        Assert.True(rig.Recorders[0].Disposed);
        Assert.Equal(0, rig.Checks);
    }

    [Fact]
    public async Task APressIsNotHeldUpWhileALetGoHeadsetIsStillStopping()
    {
        using var driver = new ManualResetEventSlim();
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var made = 0;
        await using var rig = await Rig.CreateAsync(
            MicrophoneWarmPolicy.Off,
            Headset,
            quiet: () => false,
            recorder: () => Interlocked.Increment(ref made) == 1
                ? new FakeRecorderSession { HangStop = driver, OnStop = () => stopping.TrySetResult() }
                : new FakeRecorderSession());
        await rig.DictateAsync(Headset);

        var letGo = Task.Run(() => rig.Clock.Advance(Check));
        await stopping.Task.WaitAsync(Patience);
        var press = await rig.Capture
            .StartAsync(new AudioCaptureRequest(DictationSessionId.Create(), Headset))
            .WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(press.Succeeded);
        Assert.Equal(2, rig.Recorders.Count);
        driver.Set();
        await letGo.WaitAsync(Patience);
        rig.Recorders[1].Emit(0.1f);
        await rig.Capture.StopAsync();
    }

    [Fact]
    public async Task AQuestionThatNeverAnswersStillLetsTheHeadsetGoAndIsNotAskedAgain()
    {
        using var driver = new ManualResetEventSlim();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await Rig.CreateAsync(MicrophoneWarmPolicy.Off, Headset, () =>
        {
            asked.TrySetResult();
            driver.Wait();
            return true;
        });
        await rig.DictateAsync(Headset);

        var hanging = Task.Run(() => rig.Clock.Advance(Check));
        await asked.Task.WaitAsync(Patience);
        rig.Clock.Advance(HeadsetHold.PlaybackCheckDeadline);
        Assert.True(rig.Recorders[0].Disposed);

        // The next dictation is held, and let go without a second question on top of the stuck one.
        await rig.DictateAsync(Headset);
        rig.Clock.Advance(Check);
        Assert.True(rig.Recorders[1].Disposed);
        Assert.Equal(1, rig.Checks);

        driver.Set();
        await hanging.WaitAsync(Patience);
    }

    [Theory]
    // Another program making sound on the headset.
    [InlineData(AudioSessionState.AudioSessionStateActive, 200, 0.2f, true)]
    // Windows' own notification sound plays through the headset too.
    [InlineData(AudioSessionState.AudioSessionStateActive, 0, 0.2f, true)]
    // Our own start and stop sounds.
    [InlineData(AudioSessionState.AudioSessionStateActive, 100, 0.9f, false)]
    // A paused player that holds its stream open.
    [InlineData(AudioSessionState.AudioSessionStateActive, 200, 0f, false)]
    [InlineData(AudioSessionState.AudioSessionStateInactive, 200, 0.2f, false)]
    public void OnlySoundFromAnotherProgramCounts(AudioSessionState state, int processId, float peak, bool counts) =>
        Assert.Equal(counts, WindowsHeadsetPlaybackProbe.CountsAsPlaying(state, processId, peak, ownProcessId: 100));

    [Fact]
    public void TheListHoldsConnectedBluetoothMicrophonesAndEverySwitchedOnOneTheUsedOneFirst()
    {
        AudioDeviceInfo[] devices =
        [
            new(new("wired"), "Desk microphone", IsDefault: true, IsActive: true, AudioDeviceTransport.Usb),
            new(new("buds"), "Buds", IsDefault: false, IsActive: true, AudioDeviceTransport.Bluetooth),
            new(new("cans"), "Cans", IsDefault: false, IsActive: true, AudioDeviceTransport.Bluetooth),
        ];
        var saved = new Dictionary<string, string> { ["away"] = "Car headset", ["cans"] = "Cans" };

        var list = FastBluetoothHeadsetList.Build(devices, saved, preferredDeviceId: "cans");

        Assert.Equal(
            [
                new FastBluetoothHeadset("cans", "Cans", Enabled: true, Connected: true),
                new FastBluetoothHeadset("buds", "Buds", Enabled: false, Connected: true),
                new FastBluetoothHeadset("away", "Car headset", Enabled: true, Connected: false),
            ],
            list);
        Assert.Empty(FastBluetoothHeadsetList.Build(devices[..1], enabled: null, preferredDeviceId: null));
    }

    [Fact]
    public void SwitchingOnAndOffKeepsTheOthersAndNeverMoreThanTheLimit()
    {
        var two = FastBluetoothHeadsetList.With(
            FastBluetoothHeadsetList.With(null, "a", "A", on: true, maximum: 2, maximumNameLength: 4),
            "b", "Longer name", on: true, maximum: 2, maximumNameLength: 4)!;
        Assert.Equal(["A", "Long"], two.Values);

        var three = FastBluetoothHeadsetList.With(two, "c", "C", on: true, maximum: 2, maximumNameLength: 4)!;
        Assert.Equal(["b", "c"], three.Keys);

        var one = FastBluetoothHeadsetList.With(three, "b", "Longer name", on: false, maximum: 2, maximumNameLength: 4)!;
        Assert.Equal(["c"], one.Keys);
        Assert.Null(FastBluetoothHeadsetList.With(one, "c", "C", on: false, maximum: 2, maximumNameLength: 4));
    }

    [Fact]
    public async Task HeadsetsAreSavedAndReadBackAndNeverLeaveInAProfile()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            var store = new JsonSettingsStore(path);
            var settings = AppSettings.Default with
            {
                FastBluetoothHeadsets = new Dictionary<string, string> { ["id-1"] = "Anna's AirPods" },
            };

            await store.SaveAsync(settings);
            var loaded = (await new JsonSettingsStore(path).LoadAsync()).Settings;

            Assert.Equal("Anna's AirPods", loaded.FastBluetoothHeadsets!["id-1"]);
            var profile = JsonSerializer.Serialize(loaded.ToPortableProfile());
            Assert.DoesNotContain("Anna", profile, StringComparison.Ordinal);
            Assert.DoesNotContain("id-1", profile, StringComparison.Ordinal);
            // Importing a profile keeps this PC's headsets.
            Assert.Equal(
                loaded.FastBluetoothHeadsets,
                loaded.Apply(AppSettings.Default.ToPortableProfile()).FastBluetoothHeadsets);
        });
    }

    [Fact]
    public async Task AVersion47FileWithAMouseButtonShortcutOpensUnchanged()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            var settings = AppSettings.Default with
            {
                LaunchCount = 7,
                Preferences = AppSettings.Default.Preferences with
                {
                    Dictation = AppSettings.Default.Preferences.Dictation with { PushToTalkGesture = "MouseBack" },
                },
            };
            await new JsonSettingsStore(path).SaveAsync(settings);
            // As a used app leaves it: the first load has already added what a new file is given once.
            await new JsonSettingsStore(path).SaveAsync((await new JsonSettingsStore(path).LoadAsync()).Settings);
            var current = await File.ReadAllTextAsync(path);
            // As the version before this one wrote it: no headsets, and its own number.
            var older = System.Text.RegularExpressions.Regex.Replace(current, $"\"schemaVersion\": ?{AppSettings.CurrentSchemaVersion}", "\"schemaVersion\": 47");
            Assert.NotEqual(current, older);
            Assert.DoesNotContain("fastBluetoothHeadsets\": {", older, StringComparison.Ordinal);
            await File.WriteAllTextAsync(path, older);

            var result = await new JsonSettingsStore(path).LoadAsync();

            Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
            Assert.Equal(47, result.SourceSchemaVersion);
            Assert.Equal("MouseBack", result.Settings.Preferences.Dictation.PushToTalkGesture);
            Assert.Null(result.Settings.FastBluetoothHeadsets);
            var saved = Path.Combine(directory, "saved-again.json");
            await new JsonSettingsStore(saved).SaveAsync(result.Settings);
            Assert.Equal(current, await File.ReadAllTextAsync(saved));
        });
    }

    [Fact]
    public void TooManyHeadsetsOrAnOverlongNameAreRefused()
    {
        var tooMany = Enumerable.Range(0, AppSettings.MaximumFastBluetoothHeadsets + 1)
            .ToDictionary(index => $"id-{index}", index => "name");
        var tooLong = new Dictionary<string, string> { ["id"] = new string('x', AppSettings.MaximumHeadsetNameLength + 1) };

        Assert.NotNull(AppSettingsValidator.Validate(
            AppSettings.Default with { FastBluetoothHeadsets = tooMany }, AppErrorStage.SettingsSave));
        Assert.NotNull(AppSettingsValidator.Validate(
            AppSettings.Default with { FastBluetoothHeadsets = tooLong }, AppErrorStage.SettingsSave));
    }

    [Fact]
    public async Task AHeadsetsNameIsInNoUsageCountCrashReportOrFeedbackDiagnostics()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            Assert.True(SentryDsnDescriptor.TryParse("https://publickey123@o99.ingest.sentry.io/456789", out var dsn));
            var handler = new BodyRecordingHandler();
            var identity = WindowsObservabilityIdentity.CreateDefault(
                ReleaseIdentity.Stable, installOrigin: InstallOrigin.MicrosoftStore, appVersion: "0.19.0");
            var postHog = new PostHogTelemetryClient(
                apiKey: "phc_test_key_for_windows_unit_test",
                host: new Uri("https://us.i.posthog.com"),
                dataDirectory: directory,
                identity: identity,
                usageMetricsEnabled: true,
                messageHandler: handler,
                startBackgroundFlushLoop: false);
            var sentry = new SentryCrashClient(
                dsn: dsn,
                identity: identity,
                sendCrashReportsAtLaunch: true,
                usageMetricsEnabled: true,
                postHogDistinctId: postHog.DistinctId,
                messageHandler: handler);
            await using var service = new WindowsObservabilityService(postHog, sentry, identity);
            var settings = AppSettings.Default with
            {
                Preferences = UserPreferences.Default with { LivePreviewEnabled = true },
                FastBluetoothHeadsets = new Dictionary<string, string> { ["headset-id-1"] = "Zebedee's earbuds" },
            };

            service.ApplySettings(settings, emitSettingsChangedEvent: true);
            Assert.True(await postHog.FlushAsync() > 0);
            service.CaptureUnhandledExceptionBlocking(
                new InvalidOperationException("boom"), mechanismType: "test", handled: false, level: "fatal");

            using var outbox = new FeedbackOutbox(directory);
            using var sender = new SentryFeedbackSender(dsn, identity, handler);
            using var coordinator = new FeedbackCoordinator(new FeedbackDraftStore(directory), outbox, sender, identity);
            var diagnostics = JsonSerializer.Serialize(coordinator.BuildDiagnosticsSnapshot(settings));

            Assert.NotEmpty(handler.Bodies);
            foreach (var sent in handler.Bodies.Append(diagnostics))
            {
                Assert.DoesNotContain("Zebedee", sent, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("headset-id-1", sent, StringComparison.OrdinalIgnoreCase);
            }
        });
    }

    [Fact]
    public void TheSettingsPageSaysExactlyTheSharedSentences()
    {
        var xaml = File.ReadAllText(Path.Combine(
            RepositoryRoot(), "src", "Production", "EnviousWispr.App", "Pages", "Settings", "DictationMicrophoneSectionView.xaml"));

        foreach (var sentence in new[]
                 {
                     BluetoothTipsCopy.FastMode,
                     BluetoothTipsCopy.FastModeHold,
                     BluetoothTipsCopy.FastModeTradeoff,
                     BluetoothTipsCopy.FastModeMedia,
                 })
        {
            Assert.Contains(sentence, xaml, StringComparison.Ordinal);
        }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.slnx")) &&
               !File.Exists(Path.Combine(directory.FullName, "scripts", "validate.ps1")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private sealed class BodyRecordingHandler : HttpMessageHandler
    {
        public ConcurrentQueue<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Content is not null)
            {
                Bodies.Enqueue(await request.Content.ReadAsStringAsync(cancellationToken));
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }
    }

    /// <summary>The capture over a fake microphone and a hand-driven clock.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private int _checks;

        public required WasapiAudioCapture Capture { get; init; }

        public required Deterministic.ManualClock Clock { get; init; }

        public required List<FakeRecorderSession> Recorders { get; init; }

        public int Checks => Volatile.Read(ref _checks);

        public static async Task<Rig> CreateAsync(
            MicrophoneWarmPolicy policy,
            AudioDeviceId? held,
            Func<bool>? quiet = null,
            Func<FakeRecorderSession>? recorder = null)
        {
            var recorders = new List<FakeRecorderSession>();
            var factory = new FakeRecorderFactory(_ =>
            {
                var session = recorder?.Invoke() ?? new FakeRecorderSession();
                recorders.Add(session);
                return session;
            });
            var clock = new Deterministic.ManualClock();
            Rig? rig = null;
            var capture = new WasapiAudioCapture(
                factory,
                TestTimeout,
                timeProvider: clock,
                isHeadsetQuiet: _ =>
                {
                    Interlocked.Increment(ref rig!._checks);
                    return quiet?.Invoke() ?? true;
                });
            rig = new Rig { Capture = capture, Clock = clock, Recorders = recorders };
            await capture.SetWarmPolicyAsync(policy);
            if (held is { } device)
            {
                await capture.SetHeldHeadsetsAsync([device]);
            }

            return rig;
        }

        public async Task DictateAsync(AudioDeviceId device)
        {
            Assert.True((await Capture.StartAsync(new AudioCaptureRequest(DictationSessionId.Create(), device))).Succeeded);
            Recorders[^1].Emit(0.1f, 0.2f);
            await Capture.StopAsync();
        }

        public ValueTask DisposeAsync() => Capture.DisposeAsync();
    }
}
