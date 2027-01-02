using System.Xml.Linq;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.History;
using EnviousWispr.Services.Lifecycle;
using EnviousWispr.Services.Meetings;
using EnviousWispr.Services.Runtime;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The setting "Record only my voice": what is recorded, when the recording ends and what the page says.</summary>
public sealed class RecordOnlyMyVoiceTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly DateTimeOffset T0 = new(2027, 1, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly DetectedCallSignal Zoom = new("Zoom", "zoom", false, 11);

    // The three ways the app starts a meeting, each as its call site writes it.
    [Theory]
    [InlineData("detector", false)]
    [InlineData("tray", false)]
    [InlineData("page", false)]
    [InlineData("detector", true)]
    [InlineData("tray", true)]
    [InlineData("page", true)]
    public Task EveryStartPathReadsTheSettingOnceWhenTheRecordingStarts(string path, bool onlyMyVoice) =>
        WithMeetingsAsync(new MeetingPreferences(RecordOnlyMyVoice: onlyMyVoice), async rig =>
        {
            var started = path switch
            {
                "detector" => await rig.Coordinator.StartMeetingAsync(
                    captureSystemAudio: true, initialTitle: "Zoom call", isDefaultCallTitle: true),
                "tray" => await rig.Coordinator.StartMeetingAsync(),
                _ => await rig.Coordinator.StartMeetingAsync(cancellationToken: CancellationToken.None),
            };

            Assert.True(started.Succeeded);
            Assert.Equal(!onlyMyVoice, rig.Recorder.Options!.CaptureSystemAudio);
            Assert.Equal(onlyMyVoice, rig.Coordinator.ActiveRecordsOnlyMyVoice);
            Assert.Equal(!onlyMyVoice, rig.Coordinator.ActiveCallSoundWanted);

            rig.Preferences = rig.Preferences with { RecordOnlyMyVoice = !onlyMyVoice };

            Assert.Equal(1, rig.Recorder.Starts);
            Assert.Equal(onlyMyVoice, rig.Coordinator.ActiveRecordsOnlyMyVoice);
            Assert.Equal(!onlyMyVoice, rig.Coordinator.ActiveCallSoundWanted);
        });

    // When this fails, somebody turns the switch on, starts at once, and the others on the call are recorded after all.
    [Fact]
    public async Task ARecordingThatStartsWhileTheSwitchIsStillBeingSavedLeavesCallSoundOut()
    {
        var disk = new SlowStore();
        using var settings = new SettingsPresenter(disk, AppSettings.Default);
        await WithMeetingsAsync(new MeetingPreferences(), async rig =>
        {
            var saving = settings.SaveAsync(current => current with
            {
                Preferences = current.Preferences with { Meetings = new(RecordOnlyMyVoice: true) },
            });
            await disk.Saving.Task;

            var starting = rig.Coordinator.StartMeetingAsync();
            Assert.Equal(0, rig.Recorder.Starts);
            disk.Finish.SetResult();

            Assert.True((await starting).Succeeded);
            Assert.True((await saving).Saved);
            Assert.False(rig.Recorder.Options!.CaptureSystemAudio);
            Assert.Equal(1, disk.Saves);
        }, async () =>
        {
            await settings.SaveAsync(current => current);
            return settings.Current.Preferences.EffectiveMeetings;
        });
    }

    [Fact]
    public Task CallSoundThatFailedIsNotTakenForTheSetting() =>
        WithMeetingsAsync(new MeetingPreferences(), async rig =>
        {
            rig.Recorder.CallSoundFails = true;
            await rig.Coordinator.StartMeetingAsync();

            Assert.False(rig.Coordinator.ActiveRecordsOnlyMyVoice);
            Assert.False(rig.Coordinator.ActiveCallSoundWanted);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AReleasedMicrophoneEndsItOnlyAfterTheHoldCap(bool onlyMyVoice)
    {
        var policy = new CallDetectionPolicy();
        policy.Evaluate(T0, MeetingCallDetectionMode.AutoStart, Zoom, isMeetingRecording: false, isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.None, Poll(policy, 60, Zoom, onlyMyVoice).Action);

        double? endedAfter = null;
        for (var after = 0.0; after <= 30 && endedAfter is null; after += 0.5)
        {
            var decision = Poll(policy, 61 + after, call: null, onlyMyVoice);
            if (decision.Action == CallDetectionActionKind.ShowEndCountdown)
            {
                Assert.False(decision.IsQuietCheck);
                endedAfter = after;
            }
        }

        Assert.Equal(
            (onlyMyVoice ? CallDetectionPolicy.CallSoundHoldCap : CallDetectionPolicy.ReleaseDebounce).TotalSeconds,
            endedAfter);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheQuietCheckNeverAsksAboutIt(bool onlyMyVoice)
    {
        var policy = new CallDetectionPolicy();
        policy.Evaluate(T0, MeetingCallDetectionMode.AutoStart, Zoom, isMeetingRecording: false, isDictationActive: false);

        var asked = false;
        for (var minute = 1; minute <= 40; minute++)
        {
            asked |= Poll(policy, minute * 60, Zoom, onlyMyVoice) is
                { Action: CallDetectionActionKind.ShowEndCountdown, IsQuietCheck: true };
        }

        Assert.Equal(!onlyMyVoice, asked);
    }

    [Fact]
    public void TheAppAsksTheRunningRecordingAndNotTheSetting()
    {
        var source = File.ReadAllText(Path.Combine(AppRoot(), "App.MeetingCalls.cs"));

        Assert.Equal(2, source.Split("_meetingCoordinator?.ActiveRecordsOnlyMyVoice == true").Length - 1);
        Assert.Contains("hasRecentMeetingAudio: () => CallDetectionPolicy.HasRecentAudio(", source, StringComparison.Ordinal);
        Assert.Contains("callSoundHeardAtUtc: () => CallDetectionPolicy.CallSoundHeardAt(", source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ItIsOffAtFirstAndSurvivesSaveLoadAndAProfile()
    {
        Assert.False(MeetingPreferences.Default.RecordOnlyMyVoice);
        var settings = AppSettings.Default with
        {
            Preferences = AppSettings.Default.Preferences with { Meetings = new(RecordOnlyMyVoice: true) },
        };
        Assert.Null(AppSettingsValidator.Validate(settings, AppErrorStage.SettingsSave));

        await WithFolderAsync(async folder =>
        {
            var store = new JsonSettingsStore(Path.Combine(folder, "settings.json"));
            await store.SaveAsync(settings);
            Assert.True((await store.LoadAsync()).Settings.Preferences.EffectiveMeetings.RecordOnlyMyVoice);
        });

        var profile = settings.ToPortableProfile();
        Assert.True(AppSettings.Default.Apply(profile).Preferences.EffectiveMeetings.RecordOnlyMyVoice);
    }

    [Fact]
    public void WhatTheScreenSaysNamesTheCallOnlyWhileItsSoundIsRecorded()
    {
        foreach (var text in new[] { MeetingCaptureCopy.RecordingSubtitle(false), MeetingCaptureCopy.ListeningForWords(false) })
        {
            Assert.Contains("mic", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("call", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("system", text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("system playback", MeetingCaptureCopy.RecordingSubtitle(true), StringComparison.Ordinal);
        Assert.Contains("call audio", MeetingCaptureCopy.ListeningForWords(true), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(MicrophoneConsent.Blocked, false)]
    [InlineData(MicrophoneConsent.Allowed, true)]
    [InlineData(MicrophoneConsent.Allowed, false)]
    public void TheMicrophoneRowSpeaksOfMeetings(MicrophoneConsent consent, bool listFailed)
    {
        var text = MeetingCaptureCopy.MicrophoneStatus(MicrophoneReadinessReport.For(consent, null, listFailed), consent);

        Assert.NotEmpty(text);
        Assert.DoesNotContain("dictation", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheGeneralAndPermissionsTabsAreInOrderAndCallSoundHasAState()
    {
        var page = XDocument.Load(Path.Combine(AppRoot(), "Pages", "MeetingsPageView.xaml"));
        XElement Named(string name) => page.Descendants().Single(e => (string?)e.Attribute(X + "Name") == name);
        string[] Names(string panel, params string[] wanted) => Named(panel).Descendants()
            .Select(e => (string?)e.Attribute(X + "Name") ?? "").Where(wanted.Contains).ToArray();

        string[] general =
        [
            "MeetingsViewHistoryButton", "CallDetectionAskButton", "LiveRecordingOverlayRow",
            "RecordOnlyMyVoiceSwitch", "PauseDictationDuringMeetingsToggle", "FollowCallMuteSwitch", "MeetingsRecordingNotice",
        ];
        Assert.Equal(general, Names("MeetingsPanelGeneral", [.. general, "LiveWordsDuringMeetingsToggle"]));
        Assert.Single(
            XDocument.Load(Path.Combine(AppRoot(), "Pages", "MeetingTranscriptionView.xaml")).Descendants(),
            e => (string?)e.Attribute(X + "Name") == "LiveWordsDuringMeetingsToggle");
        Assert.Equal(2, Names("MeetingsPanelPermissions", "MeetingsPermissionCallSoundText", "MeetingsPermissionCallSoundBadge").Length);
        Assert.Equal("Collapsed", (string?)Named("MeetingsPermissionCallSoundText").Attribute("Visibility"));
        Assert.Null(Named("MeetingsPermissionCallSoundBadge").Attribute("Visibility"));
    }

    private static CallDetectionDecision Poll(CallDetectionPolicy policy, double seconds, DetectedCallSignal? call, bool onlyMyVoice)
    {
        var now = T0.AddSeconds(seconds);
        return policy.Evaluate(
            now,
            MeetingCallDetectionMode.AutoStart,
            call,
            isMeetingRecording: true,
            isDictationActive: false,
            CallDetectionPolicy.HasRecentAudio(onlyMyVoice, heardAudio: false),
            CallDetectionPolicy.CallSoundHeardAt(onlyMyVoice, now, heardAtUtc: null));
    }

    private static Task WithMeetingsAsync(
        MeetingPreferences preferences, Func<Rig, Task> test, Func<Task<MeetingPreferences>>? saved = null) => WithFolderAsync(async folder =>
    {
        using var store = new MeetingStore(Path.Combine(folder, "Meetings"));
        using var history = new SqliteHistoryStore(Path.Combine(folder, "history.db"));
        using var arbiter = new RuntimeResourceArbiter();
        var rig = new Rig { Preferences = preferences };
        await using var coordinator = new MeetingCoordinator(new MeetingCoordinatorEnvironment(
            rig.Recorder,
            store,
            history,
            arbiter,
            () => null,
            () => FinalAsrEngine.Parakeet,
            _ => Task.FromResult<AudioDeviceId?>(null),
            () => [],
            _ => null,
            () => false,
            () => arbiter.CurrentBackgroundToken,
            () => 30,
            GetMeetingPreferences: () => rig.Preferences,
            GetSavedMeetingPreferencesAsync: saved));
        rig.Coordinator = coordinator;
        await test(rig);
    });

    private static async Task WithFolderAsync(Func<string, Task> test)
    {
        var folder = Directory.CreateTempSubdirectory("EnviousWispr.RecordOnlyMyVoice.").FullName;
        try
        {
            await test(folder);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string AppRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !Directory.Exists(Path.Combine(folder.FullName, "src", "Production")))
        {
            folder = folder.Parent;
        }

        return Path.Combine(folder!.FullName, "src", "Production", "EnviousWispr.App");
    }

    private sealed class SlowStore : ISettingsStore
    {
        public TaskCompletionSource Saving { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Saves { get; private set; }

        public Task<SettingsLoadResult> LoadAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            Saves++;
            Saving.SetResult();
            await Finish.Task;
        }

        public Task<SettingsResetResult> ResetAsync(AppSettings replacement, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class Rig
    {
        public MeetingPreferences Preferences { get; set; } = new();

        public Recorder Recorder { get; } = new();

        public MeetingCoordinator Coordinator { get; set; } = null!;
    }

    /// <summary>Answers as the real recorder does: Off when call sound was not asked for, Failed when it could not start.</summary>
    private sealed class Recorder : IMeetingRecorder
    {
        public MeetingStartOptions? Options { get; private set; }

        public int Starts { get; private set; }

        public bool CallSoundFails { get; set; }

        public Task<IMeetingRecordingSession> StartAsync(MeetingStartOptions options, CancellationToken cancellationToken = default)
        {
            (Options, Starts) = (options, Starts + 1);
            return Task.FromResult<IMeetingRecordingSession>(new Session(
                options.MeetingId,
                !options.CaptureSystemAudio ? MeetingTrackStatus.Off
                    : CallSoundFails ? MeetingTrackStatus.Failed : MeetingTrackStatus.Captured));
        }

        public Task<bool> TryMixAudioToWavAsync(
            string meetingDirectory,
            IReadOnlyList<MeetingSegmentInfo> micSegments,
            IReadOnlyList<MeetingSegmentInfo> systemSegments,
            string outputWavPath,
            CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class Session(Guid id, MeetingTrackStatus callSound) : IMeetingRecordingSession
    {
        public Guid MeetingId => id;

        public DateTimeOffset StartedAtUtc => T0;

        public MeetingTrackStatus MicStatus => MeetingTrackStatus.Captured;

        public MeetingTrackStatus SystemStatus => callSound;

        public bool UsedMicOnlyFallback => callSound == MeetingTrackStatus.Failed;

        public Task<MeetingRecordingStopResult> StopAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new MeetingRecordingStopResult(MicStatus, SystemStatus, [], [], 0, UsedMicOnlyFallback));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
