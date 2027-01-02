using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Meetings;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Architecture.Tests;

public sealed partial class Wave7BEnviousMeetMuteAndClarityTests
{
    private const string UatMuteEnvVar = "ENVIOUSWISPR_UAT_MEETING_MUTE";
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public async Task SettingsSchemaV40AndProfileV33MigrateToFollowCallMuteDefaultAndRoundTrip()
    {
        Assert.True(AppSettings.CurrentSchemaVersion >= 41);
        Assert.True(PortableProfile.CurrentSchemaVersion >= 34);
        Assert.True(MeetingPreferences.Default.FollowCallMuteInMeetings);

        await WithTempDirAsync(async dir =>
        {
            var settingsPath = Path.Combine(dir, "settings.json");
            var v40Node = JsonSerializer.SerializeToNode(
                AppSettings.Default with { SchemaVersion = 40 },
                JsonSettingsStore.SerializerOptions)!.AsObject();
            var prefsNode = v40Node["preferences"]!.AsObject();
            prefsNode["installUpdatesAutomatically"] = false;
            prefsNode["meetings"] = new JsonObject
            {
                ["summaryProvider"] = (int)PolishProvider.OpenAI,
                ["pauseDictationDuringMeetings"] = true,
                ["showOnboardingIntro"] = false,
                ["callDetectionMode"] = (int)MeetingCallDetectionMode.Ask,
                ["liveWordsEnabled"] = false,
            };

            await File.WriteAllTextAsync(settingsPath, v40Node.ToJsonString());

            var store = new JsonSettingsStore(settingsPath);
            var migrated = await store.LoadAsync();
            Assert.Equal(SettingsLoadStatus.Migrated, migrated.Status);
            Assert.Equal(40, migrated.SourceSchemaVersion);
            Assert.Equal(AppSettings.CurrentSchemaVersion, migrated.Settings.SchemaVersion);
            Assert.False(migrated.Settings.Preferences.InstallUpdatesAutomatically);

            var meetings = migrated.Settings.Preferences.EffectiveMeetings;
            Assert.Equal(PolishProvider.OpenAI, meetings.SummaryProvider);
            Assert.True(meetings.PauseDictationDuringMeetings);
            Assert.False(meetings.ShowOnboardingIntro);
            Assert.Equal(MeetingCallDetectionMode.Ask, meetings.CallDetectionMode);
            Assert.False(meetings.LiveWordsEnabled);
            Assert.True(meetings.FollowCallMuteInMeetings);

            var updated = migrated.Settings with
            {
                Preferences = migrated.Settings.Preferences with
                {
                    Meetings = meetings with { FollowCallMuteInMeetings = false },
                },
            };
            Assert.Null(AppSettingsValidator.Validate(updated, AppErrorStage.SettingsSave));
            await store.SaveAsync(updated);

            var reloaded = await store.LoadAsync();
            Assert.Equal(SettingsLoadStatus.Loaded, reloaded.Status);
            Assert.False(reloaded.Settings.Preferences.EffectiveMeetings.FollowCallMuteInMeetings);

            // Portable profile v33 without followCallMuteInMeetings migrates cleanly to true (while keeping v40/v33 flags),
            // and an explicit false value round-trips across export/import.
            var profileV33Path = Path.Combine(dir, "profile-v33.json");
            var profileV33Node = JsonSerializer.SerializeToNode(
                AppSettings.Default.ToPortableProfile() with { SchemaVersion = 33 },
                JsonSettingsStore.SerializerOptions)!.AsObject();
            var profilePrefs = profileV33Node["preferences"]!.AsObject();
            profilePrefs["installUpdatesAutomatically"] = false;
            profilePrefs["meetings"] = new JsonObject
            {
                ["summaryProvider"] = (int)PolishProvider.Gemini,
                ["callDetectionMode"] = (int)MeetingCallDetectionMode.AutoStart,
            };
            await File.WriteAllTextAsync(profileV33Path, profileV33Node.ToJsonString());

            var profileService = new JsonPortableProfileService();
            var migratedProfile = await profileService.ImportAsync(profileV33Path);
            Assert.Equal(PortableProfileImportStatus.Imported, migratedProfile.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, migratedProfile.Profile?.SchemaVersion);
            Assert.False(migratedProfile.Profile?.Preferences.InstallUpdatesAutomatically ?? true);
            Assert.True(migratedProfile.Profile?.Preferences.EffectiveMeetings.FollowCallMuteInMeetings ?? false);

            var exportedFalsePath = Path.Combine(dir, "profile-false.json");
            var falseProfile = updated.ToPortableProfile();
            await File.WriteAllTextAsync(
                exportedFalsePath,
                JsonSerializer.Serialize(falseProfile, JsonSettingsStore.SerializerOptions));
            var reimported = await profileService.ImportAsync(exportedFalsePath);
            Assert.Equal(PortableProfileImportStatus.Imported, reimported.Status);
            Assert.False(reimported.Profile?.Preferences.EffectiveMeetings.FollowCallMuteInMeetings ?? true);
        });
    }

    [Fact]
    public void MeetingMuteFollowerEnforcesFailOpenDebounceStalenessAndDisableRules()
    {
        var t0 = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

        // Disabled follower never mutes even when bound and fed Muted readings.
        var disabled = new MeetingMuteFollower(enabled: false);
        Assert.Equal(MeetingMuteFollowState.Disabled, disabled.Current.State);
        Assert.False(disabled.Current.ShouldMuteMicrophone);
        Assert.Equal(MeetingMuteFollowState.Disabled, disabled.Bind("Zoom").State);
        var disabledApplied = disabled.ApplyReading(new CallSelfMuteReading(CallSelfMuteState.Muted, "Zoom", t0), t0);
        Assert.Equal(MeetingMuteFollowState.Disabled, disabledApplied.State);
        Assert.False(disabledApplied.ShouldMuteMicrophone);

        // Enabled follower starts Unbound, moves to Checking on Bind, and debounces Muted at 120ms.
        var follower = new MeetingMuteFollower(enabled: true);
        Assert.Equal(MeetingMuteFollowState.Unbound, follower.Current.State);
        Assert.False(follower.Current.ShouldMuteMicrophone);

        var bound = follower.Bind("Zoom");
        Assert.Equal(MeetingMuteFollowState.Checking, bound.State);
        Assert.False(bound.ShouldMuteMicrophone);

        // First unreadable reading transitions immediately out of Checking -> CannotSee (never sticks green).
        var initialUnavailable = follower.ApplyReading(CallSelfMuteReading.Unavailable("Zoom", t0), t0);
        Assert.Equal(MeetingMuteFollowState.CannotSee, initialUnavailable.State);
        Assert.False(initialUnavailable.ShouldMuteMicrophone);

        var glitch1 = follower.ApplyReading(new CallSelfMuteReading(CallSelfMuteState.Muted, "Zoom", t0.AddMilliseconds(10)), t0.AddMilliseconds(10));
        Assert.Equal(MeetingMuteFollowState.CannotSee, glitch1.State);
        Assert.False(glitch1.ShouldMuteMicrophone);

        var glitch2 = follower.ApplyReading(
            new CallSelfMuteReading(CallSelfMuteState.Muted, "Zoom", t0.AddMilliseconds(80)),
            t0.AddMilliseconds(80));
        Assert.Equal(MeetingMuteFollowState.CannotSee, glitch2.State);
        Assert.False(glitch2.ShouldMuteMicrophone);

        var confirmedMute = follower.ApplyReading(
            new CallSelfMuteReading(CallSelfMuteState.Muted, "Zoom", t0.AddMilliseconds(140)),
            t0.AddMilliseconds(140));
        Assert.Equal(MeetingMuteFollowState.Muted, confirmedMute.State);
        Assert.True(confirmedMute.ShouldMuteMicrophone);
        Assert.Equal("Zoom", confirmedMute.AppName);

        // Confirmed Unmuted opens the microphone immediately on the very first reading (zero unmute debounce).
        var instantUnmute = follower.ApplyReading(
            new CallSelfMuteReading(CallSelfMuteState.Unmuted, "Zoom", t0.AddMilliseconds(150)),
            t0.AddMilliseconds(150));
        Assert.Equal(MeetingMuteFollowState.Unmuted, instantUnmute.State);
        Assert.False(instantUnmute.ShouldMuteMicrophone);

        // CannotSee and Unknown fail open immediately without waiting for debounce.
        _ = follower.ApplyReading(new CallSelfMuteReading(CallSelfMuteState.Muted, "Zoom", t0.AddMilliseconds(160)), t0.AddMilliseconds(160));
        _ = follower.ApplyReading(new CallSelfMuteReading(CallSelfMuteState.Muted, "Zoom", t0.AddMilliseconds(290)), t0.AddMilliseconds(290));
        Assert.True(follower.Current.ShouldMuteMicrophone);

        var unavailable = follower.ApplyReading(
            CallSelfMuteReading.Unavailable("Zoom", t0.AddMilliseconds(300)),
            t0.AddMilliseconds(300));
        Assert.Equal(MeetingMuteFollowState.CannotSee, unavailable.State);
        Assert.False(unavailable.ShouldMuteMicrophone);

        // Re-muting respects 120ms debounce again, then stalls fail open past staleness timeout.
        _ = follower.ApplyReading(
            new CallSelfMuteReading(CallSelfMuteState.Muted, "Zoom", t0.AddMilliseconds(300)),
            t0.AddMilliseconds(300));
        var mutedAgain = follower.ApplyReading(
            new CallSelfMuteReading(CallSelfMuteState.Muted, "Zoom", t0.AddMilliseconds(430)),
            t0.AddMilliseconds(430));
        Assert.True(mutedAgain.ShouldMuteMicrophone);

        var staleAdvance = follower.Advance(t0.AddSeconds(4));
        Assert.Equal(MeetingMuteFollowState.CannotSee, staleAdvance.State);
        Assert.False(staleAdvance.ShouldMuteMicrophone);

        // Unmuted -> Muted -> SetEnabled(false) fails open immediately.
        _ = follower.ApplyReading(new CallSelfMuteReading(CallSelfMuteState.Muted, "Zoom", t0.AddSeconds(5)), t0.AddSeconds(5));
        _ = follower.ApplyReading(new CallSelfMuteReading(CallSelfMuteState.Muted, "Zoom", t0.AddSeconds(5).AddMilliseconds(150)), t0.AddSeconds(5).AddMilliseconds(150));
        Assert.True(follower.Current.ShouldMuteMicrophone);

        var disabledMidCall = follower.SetEnabled(false);
        Assert.Equal(MeetingMuteFollowState.Disabled, disabledMidCall.State);
        Assert.False(disabledMidCall.ShouldMuteMicrophone);

        _ = follower.SetEnabled(true);
        Assert.Equal(MeetingMuteFollowState.Checking, follower.Current.State);
        Assert.False(follower.Reset().ShouldMuteMicrophone);
        Assert.Equal(MeetingMuteFollowState.Unbound, follower.Current.State);
    }

    [Fact]
    public async Task WasapiMeetingRecorderZeroesOnlyMicTrackWhileMuteGateActiveAndLeavesSystemIntact()
    {
        await WithTempDirAsync(async dir =>
        {
            var meetingDir = Path.Combine(dir, Guid.NewGuid().ToString("D"));
            var factory = new FakeTrackCaptureFactory();
            // A clock that stands still: a slow machine between two buffers must not read as a gap in the sound.
            var recorder = new WasapiMeetingRecorder(factory, new Deterministic.ManualClock());
            var liveMicSamples = 0;
            var liveSystemSamples = 0;

            await using var session = await recorder.StartAsync(new MeetingStartOptions(
                Guid.NewGuid(),
                meetingDir,
                PreferredMicrophoneId: null,
                CaptureSystemAudio: true,
                OnLiveSamples: (track, samples, _) =>
                {
                    if (track == MeetingTrackKind.Microphone)
                    {
                        liveMicSamples += samples.Length;
                    }
                    else if (track == MeetingTrackKind.System)
                    {
                        liveSystemSamples += samples.Length;
                    }
                }));

            // Phase 1: unmuted (4000 samples each)
            factory.Mic!.EmitTone(4_000, amplitude: 0.4f);
            factory.System!.EmitTone(4_000, amplitude: 0.35f);
            Assert.Equal(4_000, liveMicSamples);
            Assert.Equal(4_000, liveSystemSamples);

            // Phase 2: muted via call follow -> mic WAV gets 4000 zeros & Live Words skips mic;
            // system WAV and system Live Words stay fully intact.
            recorder.MuteGate.SetMicMutedByCallFollow(true);
            factory.Mic.EmitTone(4_000, amplitude: 0.4f);
            factory.System.EmitTone(4_000, amplitude: 0.35f);
            Assert.Equal(4_000, liveMicSamples);
            Assert.Equal(8_000, liveSystemSamples);

            // Phase 3: unmuted again -> mic audio and Live Words resume.
            recorder.MuteGate.SetMicMutedByCallFollow(false);
            factory.Mic.EmitTone(4_000, amplitude: 0.4f);
            factory.System.EmitTone(4_000, amplitude: 0.35f);
            Assert.Equal(8_000, liveMicSamples);
            Assert.Equal(12_000, liveSystemSamples);

            var stop = await session.StopAsync();
            Assert.Single(stop.MicSegments);
            Assert.Single(stop.SystemSegments);

            var micSamples = MeetingWaveMixer.ReadMono16KhzWav(Path.Combine(meetingDir, stop.MicSegments[0].FileName));
            var sysSamples = MeetingWaveMixer.ReadMono16KhzWav(Path.Combine(meetingDir, stop.SystemSegments[0].FileName));
            Assert.NotNull(micSamples);
            Assert.NotNull(sysSamples);
            Assert.Equal(12_000, micSamples!.Length);
            Assert.Equal(12_000, sysSamples!.Length);

            var phase1Max = micSamples.AsSpan(0, 4_000).ToArray().Max(Math.Abs);
            var phase2Max = micSamples.AsSpan(4_000, 4_000).ToArray().Max(Math.Abs);
            var phase3Max = micSamples.AsSpan(8_000, 4_000).ToArray().Max(Math.Abs);
            var systemMiddleMax = sysSamples.AsSpan(4_000, 4_000).ToArray().Max(Math.Abs);

            Assert.True(phase1Max > 0.25f);
            Assert.Equal(0f, phase2Max);
            Assert.True(phase3Max > 0.25f);
            Assert.True(systemMiddleMax > 0.2f);
        });
    }

    [Fact]
    public async Task WindowsCallMuteReaderClassifiesLabelsSafelyFailsOpenAndHonorsUatEnv()
    {
        // Recognized self-mute labels across Zoom, Teams, Google Meet, Discord, Slack, Webex.
        Assert.Equal(CallSelfMuteState.Unmuted, WindowsCallMuteReader.ClassifyControlLabel("Mute"));
        Assert.Equal(CallSelfMuteState.Unmuted, WindowsCallMuteReader.ClassifyControlLabel("Mute my microphone (Alt+A)"));
        Assert.Equal(CallSelfMuteState.Unmuted, WindowsCallMuteReader.ClassifyControlLabel("Turn off microphone (Ctrl+D)"));
        Assert.Equal(CallSelfMuteState.Unmuted, WindowsCallMuteReader.ClassifyControlLabel("Mute mic, Ctrl+Shift+M"));

        Assert.Equal(CallSelfMuteState.Muted, WindowsCallMuteReader.ClassifyControlLabel("Unmute"));
        Assert.Equal(CallSelfMuteState.Muted, WindowsCallMuteReader.ClassifyControlLabel("Unmute my microphone (Alt+A)"));
        Assert.Equal(CallSelfMuteState.Muted, WindowsCallMuteReader.ClassifyControlLabel("Unmute my audio (Alt+A)"));
        Assert.Equal(CallSelfMuteState.Muted, WindowsCallMuteReader.ClassifyControlLabel("Turn on microphone (Ctrl+D)"));
        Assert.Equal(CallSelfMuteState.Muted, WindowsCallMuteReader.ClassifyControlLabel("Unmute microphone"));

        // Participant / host / deafen / speaker / ambiguous labels must always fail open (Unknown).
        Assert.Equal(CallSelfMuteState.Unknown, WindowsCallMuteReader.ClassifyControlLabel("Mute all"));
        Assert.Equal(CallSelfMuteState.Unknown, WindowsCallMuteReader.ClassifyControlLabel("Ask to Unmute"));
        Assert.Equal(CallSelfMuteState.Unknown, WindowsCallMuteReader.ClassifyControlLabel("Mute participant"));
        Assert.Equal(CallSelfMuteState.Unknown, WindowsCallMuteReader.ClassifyControlLabel("Deafen"));
        Assert.Equal(CallSelfMuteState.Unknown, WindowsCallMuteReader.ClassifyControlLabel("Undeafen"));
        Assert.Equal(CallSelfMuteState.Unknown, WindowsCallMuteReader.ClassifyControlLabel("Mute speaker"));
        Assert.Equal(CallSelfMuteState.Unknown, WindowsCallMuteReader.ClassifyControlLabel("Audio settings"));
        Assert.Equal(CallSelfMuteState.Unknown, WindowsCallMuteReader.ClassifyControlLabel(null));
        Assert.Equal(CallSelfMuteState.Unknown, WindowsCallMuteReader.ClassifyControlLabel("   "));

        // Browser call verification requires an active Leave/Hang up control and rejects pre-join lobbies.
        Assert.Equal(
            CallSelfMuteState.Muted,
            WindowsCallMuteReader.EvaluateWindowControls(
                isBrowserWindow: true,
                [(true, "Turn on microphone (Ctrl+D)"), (true, "Leave call")]));
        Assert.Equal(
            CallSelfMuteState.Unmuted,
            WindowsCallMuteReader.EvaluateWindowControls(
                isBrowserWindow: true,
                [(true, "Mute mic"), (true, "Leave")]));
        Assert.Equal(
            CallSelfMuteState.Unknown,
            WindowsCallMuteReader.EvaluateWindowControls(
                isBrowserWindow: true,
                [(true, "Turn on microphone"), (true, "Join now")]));
        Assert.Equal(
            CallSelfMuteState.Unknown,
            WindowsCallMuteReader.EvaluateWindowControls(
                isBrowserWindow: true,
                [(true, "Turn on microphone")]));
        Assert.Equal(
            CallSelfMuteState.Muted,
            WindowsCallMuteReader.EvaluateWindowControls(
                isBrowserWindow: false,
                [(true, "Unmute my microphone (Alt+A)")]));

        var previous = Environment.GetEnvironmentVariable(UatMuteEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(UatMuteEnvVar, null);
            var reader = new WindowsCallMuteReader(new Microphone([]));
            var noCall = await reader.ReadSelfMuteAsync(null);
            Assert.Equal(CallSelfMuteState.Unknown, noCall.State);
            Assert.False(noCall.CanSeeMuteState);

            Environment.SetEnvironmentVariable(UatMuteEnvVar, "muted");
            Assert.True(WindowsCallMuteReader.TryReadUatOverride("Microsoft Teams", DateTimeOffset.UtcNow, out var uatMuted));
            Assert.Equal(CallSelfMuteState.Muted, uatMuted.State);
            Assert.True(uatMuted.CanSeeMuteState);
            Assert.Equal("Microsoft Teams", uatMuted.AppName);

            Environment.SetEnvironmentVariable(UatMuteEnvVar, "unmuted");
            Assert.True(WindowsCallMuteReader.TryReadUatOverride(null, DateTimeOffset.UtcNow, out var uatUnmuted));
            Assert.Equal(CallSelfMuteState.Unmuted, uatUnmuted.State);
            Assert.Equal("Zoom", uatUnmuted.AppName);

            Environment.SetEnvironmentVariable(UatMuteEnvVar, "cannot-see");
            Assert.True(WindowsCallMuteReader.TryReadUatOverride("Google Meet", DateTimeOffset.UtcNow, out var uatUnavailable));
            Assert.Equal(CallSelfMuteState.Unknown, uatUnavailable.State);
            Assert.False(uatUnavailable.CanSeeMuteState);

            Environment.SetEnvironmentVariable(UatMuteEnvVar, "bogus");
            Assert.False(WindowsCallMuteReader.TryReadUatOverride("Zoom", DateTimeOffset.UtcNow, out _));
        }
        finally
        {
            Environment.SetEnvironmentVariable(UatMuteEnvVar, previous);
        }
    }

    [Fact]
    public async Task MeetingMuteFollowCoordinatorPollsBindTransitionsAndFailsOpenOnErrors()
    {
        var clock = new MutableTestClock(new DateTimeOffset(2026, 12, 19, 13, 0, 0, TimeSpan.Zero));
        var signalSource = new FakeCallSignalSource
        {
            NextSignal = new DetectedCallSignal("Zoom", "zoom", IsBrowser: false, ProcessId: 4242),
        };
        var muteReader = new FakeCallMuteReader
        {
            NextReading = new CallSelfMuteReading(CallSelfMuteState.Muted, "Zoom"),
        };

        var enabled = true;
        var recording = true;
        var gateStates = new List<bool>();
        var published = new List<MeetingMuteFollowSnapshot>();

        await using var coordinator = new MeetingMuteFollowCoordinator(
            muteReader,
            signalSource,
            isEnabled: () => enabled,
            isMeetingRecording: () => recording,
            setMicMutedGate: muted => gateStates.Add(muted),
            timeProvider: clock,
            debounce: TimeSpan.FromMilliseconds(120),
            stalenessTimeout: TimeSpan.FromSeconds(2.5));
        coordinator.StatusChanged += published.Add;

        coordinator.StartSession();
        await coordinator.EvaluateOnceAsync();
        Assert.Equal(MeetingMuteFollowState.Checking, coordinator.CurrentStatus.State);
        Assert.False(coordinator.CurrentStatus.ShouldMuteMicrophone);

        clock.Advance(TimeSpan.FromMilliseconds(130));
        await coordinator.EvaluateOnceAsync();
        Assert.Equal(MeetingMuteFollowState.Muted, coordinator.CurrentStatus.State);
        Assert.True(coordinator.CurrentStatus.ShouldMuteMicrophone);
        Assert.True(gateStates[^1]);

        // Exception inside mute reader must fail open immediately.
        muteReader.ThrowOnRead = true;
        clock.Advance(TimeSpan.FromMilliseconds(50));
        await coordinator.EvaluateOnceAsync();
        Assert.Equal(MeetingMuteFollowState.CannotSee, coordinator.CurrentStatus.State);
        Assert.False(coordinator.CurrentStatus.ShouldMuteMicrophone);
        Assert.False(gateStates[^1]);

        // Recovery back to Muted after debounce, then disabling immediately fails open.
        muteReader.ThrowOnRead = false;
        clock.Advance(TimeSpan.FromMilliseconds(50));
        await coordinator.EvaluateOnceAsync();
        clock.Advance(TimeSpan.FromMilliseconds(130));
        await coordinator.EvaluateOnceAsync();
        Assert.True(coordinator.CurrentStatus.ShouldMuteMicrophone);

        enabled = false;
        coordinator.NotifyPreferencesChanged();
        Assert.Equal(MeetingMuteFollowState.Disabled, coordinator.CurrentStatus.State);
        Assert.False(coordinator.CurrentStatus.ShouldMuteMicrophone);
        Assert.False(gateStates[^1]);

        await coordinator.StopSessionAsync();
        Assert.Contains(published, s => s.State == MeetingMuteFollowState.Muted);
        Assert.Contains(published, s => s.State == MeetingMuteFollowState.CannotSee);
        Assert.Contains(published, s => s.State == MeetingMuteFollowState.Disabled);
    }

    [Fact] // #914
    public async Task AMuteHoldsWhileATeamsCallMovesBetweenItsTwoPrograms()
    {
        var clock = new MutableTestClock(new DateTimeOffset(2027, 1, 1, 13, 0, 0, TimeSpan.Zero));
        var signals = new FakeCallSignalSource { NextSignal = new("Microsoft Teams", "ms-teams", false, 11) };
        var reader = new FakeCallMuteReader { NextReading = new(CallSelfMuteState.Muted, "Microsoft Teams") };
        var gate = new List<bool>();
        await using var coordinator = new MeetingMuteFollowCoordinator(
            reader, signals, isEnabled: () => true, isMeetingRecording: () => true, setMicMutedGate: gate.Add,
            timeProvider: clock, debounce: TimeSpan.FromMilliseconds(120), stalenessTimeout: TimeSpan.FromSeconds(2.5));
        coordinator.StartSession();
        await coordinator.EvaluateOnceAsync();
        clock.Advance(TimeSpan.FromMilliseconds(130));
        await coordinator.EvaluateOnceAsync();
        Assert.True(gate[^1]);

        var reads = gate.Count;
        signals.NextSignal = new("Microsoft Teams", "ms-teams_modulehost", false, 12);
        await coordinator.EvaluateOnceAsync();

        Assert.All(gate.Skip(reads), Assert.True);
    }

    [Fact]
    public async Task CoordinatorUatPollsTransitionToMutedGateAcrossConsecutiveTicksAndStalenessRunsIndependently()
    {
        var previous = Environment.GetEnvironmentVariable(UatMuteEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(UatMuteEnvVar, "muted");
            var clock = new MutableTestClock(new DateTimeOffset(2026, 12, 19, 14, 0, 0, TimeSpan.Zero));
            var muteGate = new MeetingMuteGate();
            var signalSource = new FakeCallSignalSource { NextSignal = null };
            var uatReader = new WindowsCallMuteReader(new Microphone([]), timeProvider: clock);

            await using var coordinator = new MeetingMuteFollowCoordinator(
                uatReader,
                signalSource,
                isEnabled: () => true,
                isMeetingRecording: () => true,
                setMicMutedGate: muteGate.SetMicMutedByCallFollow,
                timeProvider: clock,
                debounce: TimeSpan.FromMilliseconds(120),
                stalenessTimeout: TimeSpan.FromSeconds(2.5));

            coordinator.StartSession();
            await coordinator.EvaluateOnceAsync();
            Assert.Equal(MeetingMuteFollowState.Checking, coordinator.CurrentStatus.State);
            Assert.False(muteGate.IsMicMuted);

            clock.Advance(TimeSpan.FromMilliseconds(130));
            await coordinator.EvaluateOnceAsync();
            Assert.Equal(MeetingMuteFollowState.Muted, coordinator.CurrentStatus.State);
            Assert.True(muteGate.IsMicMuted);

            clock.Advance(TimeSpan.FromMilliseconds(350));
            await coordinator.EvaluateOnceAsync();
            Assert.Equal(MeetingMuteFollowState.Muted, coordinator.CurrentStatus.State);
            Assert.True(muteGate.IsMicMuted);

            // Stopping with resetMuteGate: false lets recorder drain & dispose mic before resetting gate.
            await coordinator.StopSessionAsync(resetMuteGate: false);
            Assert.True(muteGate.IsMicMuted);
            muteGate.Reset();
            Assert.False(muteGate.IsMicMuted);
        }
        finally
        {
            Environment.SetEnvironmentVariable(UatMuteEnvVar, previous);
        }

        // Independent staleness fails open even if no new reading succeeds after 2.5s.
        var staleClock = new MutableTestClock(new DateTimeOffset(2026, 12, 19, 15, 0, 0, TimeSpan.Zero));
        var staleGate = new MeetingMuteGate();
        var activeSignal = new FakeCallSignalSource
        {
            NextSignal = new DetectedCallSignal("Zoom", "zoom", IsBrowser: false, ProcessId: 777),
        };
        var muteReader = new FakeCallMuteReader
        {
            NextReading = new CallSelfMuteReading(CallSelfMuteState.Muted, "Zoom"),
        };

        await using var staleCoordinator = new MeetingMuteFollowCoordinator(
            muteReader,
            activeSignal,
            isEnabled: () => true,
            isMeetingRecording: () => true,
            setMicMutedGate: staleGate.SetMicMutedByCallFollow,
            timeProvider: staleClock,
            debounce: TimeSpan.FromMilliseconds(120),
            stalenessTimeout: TimeSpan.FromSeconds(2.5));

        staleCoordinator.StartSession();
        await staleCoordinator.EvaluateOnceAsync();
        staleClock.Advance(TimeSpan.FromMilliseconds(130));
        await staleCoordinator.EvaluateOnceAsync();
        Assert.True(staleGate.IsMicMuted);

        staleClock.Advance(TimeSpan.FromSeconds(3));
        staleCoordinator.AdvanceStaleness();
        Assert.Equal(MeetingMuteFollowState.CannotSee, staleCoordinator.CurrentStatus.State);
        Assert.False(staleGate.IsMicMuted);

        // Late probe completions from an ended session must be discarded by session epoch.
        var lateSignalClock = new MutableTestClock(new DateTimeOffset(2026, 12, 19, 16, 0, 0, TimeSpan.Zero));
        var delayedGate = new MeetingMuteGate();
        var probeTcs = new TaskCompletionSource<CallSelfMuteReading>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingReader = new BlockingCallMuteReader(probeTcs.Task);
        var lateRecording = true;

        await using var epochCoordinator = new MeetingMuteFollowCoordinator(
            blockingReader,
            activeSignal,
            isEnabled: () => true,
            isMeetingRecording: () => lateRecording,
            setMicMutedGate: delayedGate.SetMicMutedByCallFollow,
            timeProvider: lateSignalClock,
            debounce: TimeSpan.Zero,
            stalenessTimeout: TimeSpan.FromSeconds(2.5));

        epochCoordinator.StartSession();
        await blockingReader.EnteredRead.Task;
        var inFlightPoll = epochCoordinator.EvaluateOnceAsync();

        lateRecording = false;
        await epochCoordinator.StopSessionAsync();
        Assert.False(delayedGate.IsMicMuted);

        probeTcs.SetResult(new CallSelfMuteReading(CallSelfMuteState.Muted, "Zoom"));
        await inFlightPoll;
        Assert.False(delayedGate.IsMicMuted);
        Assert.Equal(MeetingMuteFollowState.Unbound, epochCoordinator.CurrentStatus.State);
    }

    [Fact]
    public void MeetingPresentationAndMeetingsPageMarkupSatisfyMuteFollowAnd5490ClarityContracts()
    {
        Assert.Equal("Mic muted via call", MeetingMuteCopy.FormatStatusBadge(MeetingMuteFollowState.Muted));
        Assert.Equal("Leaving your voice out when you're muted", MeetingMuteCopy.FormatStatusBadge(MeetingMuteFollowState.Unmuted));
        Assert.Equal("Leaving your voice out when you're muted", MeetingMuteCopy.FormatStatusBadge(MeetingMuteFollowState.Checking));
        Assert.Equal("EnviousMeet can't see your mute button, so your voice is being recorded.", MeetingMuteCopy.FormatStatusBadge(MeetingMuteFollowState.CannotSee));
        Assert.Null(MeetingMuteCopy.FormatStatusBadge(MeetingMuteFollowState.Unbound));
        Assert.Null(MeetingMuteCopy.FormatStatusBadge(MeetingMuteFollowState.Disabled));

        var root = FindRepositoryRoot();
        var xamlPath = Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "MeetingsPageView.xaml");
        var xamlText = File.ReadAllText(xamlPath);
        Assert.DoesNotContain('\u2014', xamlText);
        Assert.DoesNotContain('\u2013', xamlText);
        // The History keep time does not apply to meetings, so the settings line is fixed text.
        Assert.Contains("Text=\"Meetings stay until you delete them.", xamlText, StringComparison.Ordinal);
        Assert.DoesNotContain('\u2014', MeetingMuteCopy.FollowSwitchDescription);
        Assert.DoesNotContain('\u2013', MeetingMuteCopy.FollowSwitchDescription);
        Assert.DoesNotContain('\u2014', MeetingStorageCopy.AboutYouDisabledNote);
        Assert.DoesNotContain('\u2013', MeetingStorageCopy.AboutYouDisabledNote);

        var doc = XDocument.Load(xamlPath);
        var named = doc.Descendants()
            .Where(e => e.Attribute(XamlNamespace + "Name") is not null)
            .ToDictionary(e => (string)e.Attribute(XamlNamespace + "Name")!, e => e, StringComparer.Ordinal);

        Assert.True(named.TryGetValue("MeetingMuteStatusBadge", out _));
        Assert.True(named.TryGetValue("MeetingMuteStatusText", out var muteText));
        Assert.Equal("Polite", (string?)muteText.Attribute("AutomationProperties.LiveSetting"));

        Assert.True(named.TryGetValue("FollowCallMuteRow", out var muteRow));
        Assert.Equal("SettingRow_Tapped", (string?)muteRow.Attribute("Tapped"));
        Assert.Equal("False", (string?)muteRow.Attribute("IsDoubleTapEnabled"));

        Assert.True(named.TryGetValue("FollowCallMuteLabel", out var muteLabel));
        Assert.Equal("Leave my voice out when I'm muted", MeetingMuteCopy.FollowSwitchTitle);
        Assert.Contains(muteLabel.Descendants(), e => (string?)e.Attribute("Text") == MeetingMuteCopy.FollowSwitchTitle);
        Assert.Equal("Raw", (string?)muteLabel.Attribute("AutomationProperties.AccessibilityView"));

        Assert.True(named.TryGetValue("FollowCallMuteSwitch", out var muteSwitch));
        Assert.Same(muteRow, muteSwitch.Parent);
        Assert.Equal("{x:Bind FollowCallMuteLabel, Mode=OneTime}", (string?)muteSwitch.Attribute("AutomationProperties.LabeledBy"));
        Assert.Null(muteSwitch.Attribute("Header"));
        Assert.Null(muteSwitch.Attribute("AutomationProperties.Name"));

        Assert.True(named.TryGetValue("MeetingStorageSummaryText", out _));
        // Meetings are deleted in History, which "View recordings" opens; Recordings settings lists none.
        Assert.False(named.ContainsKey("ManageMeetingStorageButton"));

        Assert.True(named.TryGetValue("MeetingSummaryAboutYouDisabledNote", out var aboutDisabled));
        Assert.Equal("Collapsed", (string?)aboutDisabled.Attribute("Visibility"));
        Assert.True(named.TryGetValue("MeetingSummaryAboutYouFieldsPanel", out var aboutFields));
        var fieldNames = aboutFields.Descendants()
            .Select(e => (string?)e.Attribute(XamlNamespace + "Name"))
            .Where(n => n is not null)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("MeetingSummaryUserNameBox", fieldNames);
        Assert.Contains("MeetingSummaryUserContextBox", fieldNames);

        var meetingCallsUiPath = Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.MeetingCalls.cs");
        var meetingCallsUiText = File.ReadAllText(meetingCallsUiPath);
        Assert.Contains("SetLiveText(MeetingMuteStatusText", meetingCallsUiText, StringComparison.Ordinal);
        Assert.Contains("SetLiveVisibility(MeetingMuteStatusText", meetingCallsUiText, StringComparison.Ordinal);
        Assert.Contains("PolishProvider.None", meetingCallsUiText, StringComparison.Ordinal);
    }

    private static async Task WithTempDirAsync(Func<string, Task> action)
    {
        var dir = Path.Combine(Path.GetTempPath(), "EnviousWispr.Wave7B.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            await action(dir);
        }
        finally
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private sealed class FakeTrackCaptureFactory : IMeetingTrackCaptureFactory
    {
        public FakeTrackCapture? Mic { get; private set; }

        public FakeTrackCapture? System { get; private set; }

        public Task<IMeetingTrackCapture> CreateMicrophoneAsync(
            AudioDeviceId? preferredDeviceId,
            CancellationToken cancellationToken)
        {
            Mic = new FakeTrackCapture();
            return Task.FromResult<IMeetingTrackCapture>(Mic);
        }

        public Task<IMeetingTrackCapture> CreateLoopbackAsync(CancellationToken cancellationToken)
        {
            System = new FakeTrackCapture();
            return Task.FromResult<IMeetingTrackCapture>(System);
        }
    }

    private sealed class FakeTrackCapture : IMeetingTrackCapture
    {
        public event EventHandler<ReadOnlyMemory<float>>? SamplesAvailable;

        public event EventHandler<Exception?>? Stopped;

        public void Start()
        {
        }

        public void Stop() => Stopped?.Invoke(this, null);

        public void EmitTone(int sampleCount, float amplitude)
        {
            var data = new float[sampleCount];
            for (var i = 0; i < sampleCount; i++)
            {
                data[i] = MathF.Sin(i * 0.08f) * amplitude;
            }

            SamplesAvailable?.Invoke(this, data);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeCallSignalSource : ICallSignalSource
    {
        public DetectedCallSignal? NextSignal { get; set; }

        public Task<DetectedCallSignal?> ProbeActiveCallAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(NextSignal);
    }

    private sealed class FakeCallMuteReader : ICallMuteReader
    {
        public CallSelfMuteReading NextReading { get; set; } = CallSelfMuteReading.Unavailable();

        public bool ThrowOnRead { get; set; }

        public Task<CallSelfMuteReading> ReadSelfMuteAsync(
            DetectedCallSignal? activeCall,
            CancellationToken cancellationToken = default)
        {
            if (ThrowOnRead)
            {
                throw new InvalidOperationException("Simulated UIA failure.");
            }

            return Task.FromResult(NextReading with { AppName = activeCall?.AppName ?? NextReading.AppName });
        }
    }

    private sealed class BlockingCallMuteReader(Task<CallSelfMuteReading> completionTask) : ICallMuteReader
    {
        public TaskCompletionSource EnteredRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<CallSelfMuteReading> ReadSelfMuteAsync(
            DetectedCallSignal? activeCall,
            CancellationToken cancellationToken = default)
        {
            EnteredRead.TrySetResult();
            return completionTask;
        }
    }

    private sealed class MutableTestClock(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public void Advance(TimeSpan delta) => _utcNow += delta;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override long TimestampFrequency => 10_000_000L;

        public override long GetTimestamp() => _utcNow.UtcTicks;
    }
}
