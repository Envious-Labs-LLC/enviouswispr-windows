using System.Text.Json;
using System.Xml.Linq;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Audio;
using EnviousWispr.Storage.Audio;

namespace EnviousWispr.Architecture.Tests;

public sealed class OtherAudioAndInputChannelTests
{
    private const int SelfPid = 4242;
    private static readonly XNamespace PresentationNamespace = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void OtherAudioCopyMatchesMacOsWordingWithoutDashes()
    {
        Assert.Equal("Media during dictation", OtherAudioCopy.Title);
        Assert.Equal("What music and video do while you dictate.", OtherAudioCopy.Subtitle);
        Assert.Equal("Continue", OtherAudioCopy.Label(OtherAudioBehavior.Off));
        Assert.Equal("Lower", OtherAudioCopy.Label(OtherAudioBehavior.TurnDown));
        Assert.Equal("Mute", OtherAudioCopy.Label(OtherAudioBehavior.Mute));
        Assert.Equal("Pause", OtherAudioCopy.Label(OtherAudioBehavior.Pause));

        foreach (var behavior in Enum.GetValues<OtherAudioBehavior>())
        {
            var footnote = OtherAudioCopy.Footnote(behavior);
            Assert.False(string.IsNullOrWhiteSpace(footnote));
            Assert.DoesNotContain("-", footnote, StringComparison.Ordinal);
            Assert.DoesNotContain("\u2014", footnote, StringComparison.Ordinal);
            Assert.DoesNotContain("\u2013", footnote, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task BeginHoldWhenBehaviorIsOffIsCompleteNoOp()
    {
        var audio = new FakeOutputAudioSessionController(
        [
            new OutputAudioSessionSnapshot("spk-1", "sess-spotify", 1001, IsActive: true, 0.8f, IsMuted: false),
        ]);
        var media = new FakeMediaPlaybackController(
        [
            new FakeMediaEntry("Spotify.exe", isPlaying: true, "Song A", "Artist A"),
        ]);
        var journal = new RecordingJournalStore();
        var logger = new RecordingAppLogger();

        await using var coordinator = new OtherAudioHoldCoordinator(
            audio,
            media,
            journal,
            logger,
            excludedProcessId: SelfPid);

        await coordinator.BeginHoldAsync(OtherAudioBehavior.Off);
        await coordinator.EndHoldAsync();

        Assert.Empty(audio.Operations);
        Assert.Empty(media.Operations);
        Assert.Empty(journal.Operations);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task TurnDownPersistsJournalBeforeMutatingExcludesSelfPidSkipsMutedAndZeroAndRestoresExactOriginal()
    {
        var audio = new FakeOutputAudioSessionController(
        [
            new OutputAudioSessionSnapshot("spk-1", "sess-self", SelfPid, IsActive: true, 1.0f, IsMuted: false),
            new OutputAudioSessionSnapshot("spk-1", "sess-muted", 2001, IsActive: true, 0.7f, IsMuted: true),
            new OutputAudioSessionSnapshot("spk-1", "sess-silent", 2002, IsActive: true, 0.005f, IsMuted: false),
            new OutputAudioSessionSnapshot("spk-1", "sess-inactive", 2003, IsActive: false, 0.9f, IsMuted: false),
            new OutputAudioSessionSnapshot("spk-1", "sess-spotify", 3001, IsActive: true, 0.8f, IsMuted: false),
            new OutputAudioSessionSnapshot("spk-2", "sess-browser", 3002, IsActive: true, 0.6f, IsMuted: false),
        ]);
        var media = new FakeMediaPlaybackController([]);
        var journal = new RecordingJournalStore();
        var logger = new RecordingAppLogger();

        await using var coordinator = new OtherAudioHoldCoordinator(
            audio,
            media,
            journal,
            logger,
            excludedProcessId: SelfPid);

        var timeline = new List<string>();
        audio.OnOperation += op => timeline.Add(op);
        journal.OnOperation += op => timeline.Add(op);

        await coordinator.BeginHoldAsync(OtherAudioBehavior.TurnDown);

        var writeIndex = timeline.IndexOf("journal.write");
        var firstSetIndex = timeline.FindIndex(op => op.StartsWith("audio.setVolume:", StringComparison.Ordinal));
        Assert.True(writeIndex >= 0, "Expected journal write before audio mutation.");
        Assert.True(firstSetIndex > writeIndex, "Journal write must occur strictly before audio volume change.");

        Assert.Equal(1.0, (double)audio.CurrentVolume("spk-1", "sess-self"), 3);
        Assert.Equal(0.7, (double)audio.CurrentVolume("spk-1", "sess-muted"), 3);
        Assert.Equal(0.005, (double)audio.CurrentVolume("spk-1", "sess-silent"), 3);
        Assert.Equal(0.9, (double)audio.CurrentVolume("spk-1", "sess-inactive"), 3);
        Assert.Equal(0.4, (double)audio.CurrentVolume("spk-1", "sess-spotify"), 3);
        Assert.Equal(0.3, (double)audio.CurrentVolume("spk-2", "sess-browser"), 3);
        Assert.Single(journal.Entries);

        await coordinator.EndHoldAsync();

        Assert.Equal(0.8, (double)audio.CurrentVolume("spk-1", "sess-spotify"), 3);
        Assert.Equal(0.6, (double)audio.CurrentVolume("spk-2", "sess-browser"), 3);
        Assert.Empty(journal.Entries);
        Assert.Contains(logger.Entries, e => e.Event == AppEventCode.OtherAudioHoldApplied);
        Assert.Contains(logger.Entries, e => e.Event == AppEventCode.OtherAudioHoldRestored);
    }

    [Fact]
    public async Task TurnDownWhenJournalWriteFailsAbortsWithoutMutatingAudio()
    {
        var audio = new FakeOutputAudioSessionController(
        [
            new OutputAudioSessionSnapshot("spk-1", "sess-spotify", 3001, IsActive: true, 0.8f, IsMuted: false),
        ]);
        var media = new FakeMediaPlaybackController([]);
        var journal = new RecordingJournalStore { ThrowOnWrite = new IOException("disk full") };
        var logger = new RecordingAppLogger();

        await using var coordinator = new OtherAudioHoldCoordinator(
            audio,
            media,
            journal,
            logger,
            excludedProcessId: SelfPid);

        await coordinator.BeginHoldAsync(OtherAudioBehavior.TurnDown);

        Assert.Equal(0.8, (double)audio.CurrentVolume("spk-1", "sess-spotify"), 3);
        Assert.DoesNotContain(audio.Operations, op => op.StartsWith("audio.set", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, e => e.Event == AppEventCode.OtherAudioHoldFailed);
    }

    [Fact]
    public async Task TurnDownRespectsUserMidTakeVolumeOrMuteChange()
    {
        var audio = new FakeOutputAudioSessionController(
        [
            new OutputAudioSessionSnapshot("spk-1", "sess-adjusted", 3001, IsActive: true, 0.8f, IsMuted: false),
            new OutputAudioSessionSnapshot("spk-1", "sess-muted-by-user", 3002, IsActive: true, 0.6f, IsMuted: false),
            new OutputAudioSessionSnapshot("spk-1", "sess-untouched", 3003, IsActive: true, 0.5f, IsMuted: false),
        ]);
        var media = new FakeMediaPlaybackController([]);
        var journal = new RecordingJournalStore();

        await using var coordinator = new OtherAudioHoldCoordinator(
            audio,
            media,
            journal,
            excludedProcessId: SelfPid);

        await coordinator.BeginHoldAsync(OtherAudioBehavior.TurnDown);

        // User drags one slider mid-take and mutes another mid-take.
        audio.SetDirectState("spk-1", "sess-adjusted", 0.92f, isMuted: false);
        audio.SetDirectState("spk-1", "sess-muted-by-user", 0.30f, isMuted: true);

        await coordinator.EndHoldAsync();

        Assert.Equal(0.92, (double)audio.CurrentVolume("spk-1", "sess-adjusted"), 3);
        Assert.Equal(0.30, (double)audio.CurrentVolume("spk-1", "sess-muted-by-user"), 3);
        Assert.True(audio.CurrentMute("spk-1", "sess-muted-by-user"));
        Assert.Equal(0.5, (double)audio.CurrentVolume("spk-1", "sess-untouched"), 3);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public async Task MuteSkipsAlreadyMutedAndSelfMutesActiveAndRespectsMidTakeUserUnmute()
    {
        var audio = new FakeOutputAudioSessionController(
        [
            new OutputAudioSessionSnapshot("spk-1", "sess-self", SelfPid, IsActive: true, 1.0f, IsMuted: false),
            new OutputAudioSessionSnapshot("spk-1", "sess-already-muted", 2001, IsActive: true, 0.7f, IsMuted: true),
            new OutputAudioSessionSnapshot("spk-1", "sess-unmuted-by-user", 3001, IsActive: true, 0.8f, IsMuted: false),
            new OutputAudioSessionSnapshot("spk-1", "sess-normal", 3002, IsActive: true, 0.4f, IsMuted: false),
        ]);
        var media = new FakeMediaPlaybackController([]);
        var journal = new RecordingJournalStore();

        await using var coordinator = new OtherAudioHoldCoordinator(
            audio,
            media,
            journal,
            excludedProcessId: SelfPid);

        await coordinator.BeginHoldAsync(OtherAudioBehavior.Mute);

        Assert.False(audio.CurrentMute("spk-1", "sess-self"));
        Assert.True(audio.CurrentMute("spk-1", "sess-already-muted"));
        Assert.True(audio.CurrentMute("spk-1", "sess-unmuted-by-user"));
        Assert.True(audio.CurrentMute("spk-1", "sess-normal"));

        // User unmutes sess-unmuted-by-user mid-take; we should not re-mute or override it.
        audio.SetDirectState("spk-1", "sess-unmuted-by-user", 0.8f, isMuted: false);

        await coordinator.EndHoldAsync();

        Assert.True(audio.CurrentMute("spk-1", "sess-already-muted"));
        Assert.False(audio.CurrentMute("spk-1", "sess-unmuted-by-user"));
        Assert.False(audio.CurrentMute("spk-1", "sess-normal"));
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public async Task PausePausesPlayingNonSelfAndResumesOnlyMatchingTrackAndApp()
    {
        var audio = new FakeOutputAudioSessionController([]);
        var media = new FakeMediaPlaybackController(
        [
            new FakeMediaEntry("EnviousWispr.exe", isPlaying: true, "Chime", "Envious Labs"),
            new FakeMediaEntry("Spotify.exe", isPlaying: true, "Track One", "Band A"),
            new FakeMediaEntry("Chrome.exe", isPlaying: true, "Lecture Video", "Channel X"),
            new FakeMediaEntry("Vlc.exe", isPlaying: false, "Paused Film", "Studio Y"),
        ]);
        var journal = new RecordingJournalStore();

        await using var coordinator = new OtherAudioHoldCoordinator(
            audio,
            media,
            journal,
            excludedProcessId: SelfPid);

        await coordinator.BeginHoldAsync(OtherAudioBehavior.Pause);

        Assert.True(media.Get("EnviousWispr.exe").IsPlaying);
        Assert.False(media.Get("Spotify.exe").IsPlaying);
        Assert.False(media.Get("Chrome.exe").IsPlaying);
        Assert.False(media.Get("Vlc.exe").IsPlaying);

        // User switches Chrome to another video mid-take while Spotify stays paused on Track One.
        media.ReplaceMetadata("Chrome.exe", "Different Video", "Channel Z", isPlaying: false);

        await coordinator.EndHoldAsync();

        Assert.True(media.Get("Spotify.exe").IsPlaying);
        Assert.False(media.Get("Chrome.exe").IsPlaying);
        Assert.False(media.Get("Vlc.exe").IsPlaying);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public async Task QuickTapCancelWhileMediaPauseIsInFlightImmediatelyResumesPausedSession()
    {
        var audio = new FakeOutputAudioSessionController([]);
        var firstPausedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePauseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var media = new FakeMediaPlaybackController(
        [
            new FakeMediaEntry("Spotify.exe", isPlaying: true, "Track One", "Band A"),
            new FakeMediaEntry("Chrome.exe", isPlaying: true, "Video Two", "Creator B"),
        ])
        {
            AfterFirstPauseHook = async () =>
            {
                firstPausedGate.TrySetResult();
                await releasePauseGate.Task.ConfigureAwait(false);
            },
        };
        var journal = new RecordingJournalStore();

        await using var coordinator = new OtherAudioHoldCoordinator(
            audio,
            media,
            journal,
            excludedProcessId: SelfPid);

        var beginTask = coordinator.BeginHoldAsync(OtherAudioBehavior.Pause);
        await firstPausedGate.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var endTask = coordinator.EndHoldAsync();
        releasePauseGate.TrySetResult();

        await Task.WhenAll(beginTask, endTask).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(media.Get("Spotify.exe").IsPlaying);
        Assert.True(media.Get("Chrome.exe").IsPlaying);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public async Task QuickTapCancelWhileSnapshotIsInFlightAbortsWithoutMutatingAudio()
    {
        var snapshotStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var audio = new FakeOutputAudioSessionController(
        [
            new OutputAudioSessionSnapshot("spk-1", "sess-spotify", 3001, IsActive: true, 0.8f, IsMuted: false),
        ])
        {
            SnapshotHook = async () =>
            {
                snapshotStarted.TrySetResult();
                await releaseSnapshot.Task.ConfigureAwait(false);
            },
        };
        var media = new FakeMediaPlaybackController([]);
        var journal = new RecordingJournalStore();

        await using var coordinator = new OtherAudioHoldCoordinator(
            audio,
            media,
            journal,
            excludedProcessId: SelfPid);

        var beginTask = coordinator.BeginHoldAsync(OtherAudioBehavior.TurnDown);
        await snapshotStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var endTask = coordinator.EndHoldAsync();
        releaseSnapshot.TrySetResult();

        await Task.WhenAll(beginTask, endTask).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0.8, (double)audio.CurrentVolume("spk-1", "sess-spotify"), 3);
        Assert.Empty(journal.Entries);
    }

    /// <summary>A program that closes mid-dictation gets its volume back once it is running again. Ref: #649.</summary>
    [Fact]
    public void ASessionIdentifierTwoCopiesShareIsNotKept()
    {
        var kept = EnviousWispr.Audio.WindowsCoreAudioSessionController.KeepingOnlyUnsharedIdentifiers(
            [
                new("spk-1", "player-1", 10, true, 0.5f, false, "player"),
                new("spk-1", "game-1", 20, true, 0.5f, false, "game"),
            ],
            [("spk-1", "player"), ("spk-1", "player"), ("spk-1", "game"), ("spk-2", "game")]);

        Assert.Equal([null, "game"], kept.Select(session => session.SessionIdentifier));
    }

    [Theory]
    [InlineData(0.4f, 0.8f)] // still at the level the hold gave it
    [InlineData(0.9f, 0.9f)] // changed by the person since, so left alone
    public async Task AProgramThatClosedDuringTheHoldIsPutRightWhenItReturns(float onReturn, float expected)
    {
        var audio = new FakeOutputAudioSessionController(
            [new OutputAudioSessionSnapshot("spk-1", "run-1", 3001, IsActive: true, 0.8f, IsMuted: false, "player")]);
        var journal = new RecordingJournalStore();
        await using var coordinator = new OtherAudioHoldCoordinator(
            audio, new FakeMediaPlaybackController([]), journal, excludedProcessId: SelfPid);

        await coordinator.BeginHoldAsync(OtherAudioBehavior.TurnDown);
        audio.Close("spk-1", "run-1");
        await coordinator.EndHoldAsync();
        Assert.Single(journal.Entries);

        audio.Open(new OutputAudioSessionSnapshot("spk-1", "run-2", 3002, IsActive: true, onReturn, IsMuted: false, "player"));
        await coordinator.ReplayOrphanHoldsAsync(CancellationToken.None);

        Assert.Equal((double)expected, audio.CurrentVolume("spk-1", "run-2"), 3);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public async Task ReplayOrphanHoldsAsyncRestoresPreAppliedAndAppliedCrashJournalsAndDeletesFiles()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var journalDir = Path.Combine(directory, JsonOtherAudioHoldJournalStore.DefaultDirectoryName);
            var store = new JsonOtherAudioHoldJournalStore(journalDir);

            // Simulate a process kill right after persisting TurnDown (before AppliedVolume readback landed)
            // and a Mute hold with AppliedMuted landed.
            await store.WriteAsync(
                new OtherAudioHoldJournalEntry(
                    OtherAudioHoldJournalEntry.CurrentSchemaVersion,
                    "crash-turndown",
                    OtherAudioBehavior.TurnDown,
                    DateTimeOffset.UtcNow,
                    [
                        new HeldAudioSessionRecord(
                            "spk-1",
                            "sess-spotify",
                            3001,
                            OriginalVolume: 0.8f,
                            OriginalMuted: false,
                            IntendedVolume: 0.4f,
                            AppliedVolume: null),
                        new HeldAudioSessionRecord(
                            "spk-1",
                            "sess-user-changed",
                            3002,
                            OriginalVolume: 0.6f,
                            OriginalMuted: false,
                            IntendedVolume: 0.3f,
                            AppliedVolume: 0.3f),
                        new HeldAudioSessionRecord(
                            "spk-1",
                            "sess-exited",
                            3099,
                            OriginalVolume: 0.5f,
                            OriginalMuted: false,
                            IntendedVolume: 0.25f,
                            AppliedVolume: 0.25f),
                    ],
                    []),
                CancellationToken.None);

            await store.WriteAsync(
                new OtherAudioHoldJournalEntry(
                    OtherAudioHoldJournalEntry.CurrentSchemaVersion,
                    "crash-mute",
                    OtherAudioBehavior.Mute,
                    DateTimeOffset.UtcNow,
                    [
                        new HeldAudioSessionRecord(
                            "spk-2",
                            "sess-browser",
                            3003,
                            OriginalVolume: 0.7f,
                            OriginalMuted: false,
                            IntendedMuted: true,
                            AppliedMuted: true),
                    ],
                    []),
                CancellationToken.None);

            var audio = new FakeOutputAudioSessionController(
            [
                new OutputAudioSessionSnapshot("spk-1", "sess-spotify", 3001, IsActive: true, 0.4f, IsMuted: false),
                new OutputAudioSessionSnapshot("spk-1", "sess-user-changed", 3002, IsActive: true, 0.95f, IsMuted: false),
                new OutputAudioSessionSnapshot("spk-2", "sess-browser", 3003, IsActive: true, 0.7f, IsMuted: true),
            ]);
            var media = new FakeMediaPlaybackController([]);
            var logger = new RecordingAppLogger();

            await using var recoveredCoordinator = new OtherAudioHoldCoordinator(
                audio,
                media,
                store,
                logger,
                excludedProcessId: SelfPid);

            await recoveredCoordinator.ReplayOrphanHoldsAsync(CancellationToken.None);

            Assert.Equal(0.8, (double)audio.CurrentVolume("spk-1", "sess-spotify"), 3);
            Assert.Equal(0.95, (double)audio.CurrentVolume("spk-1", "sess-user-changed"), 3);
            Assert.False(audio.CurrentMute("spk-2", "sess-browser"));
            Assert.Empty(await store.ListAsync(CancellationToken.None));
            Assert.Empty(Directory.GetFiles(journalDir, "*.json"));
            Assert.Contains(logger.Entries, e => e.Event == AppEventCode.OtherAudioHoldReplayRecovered);
        });
    }

    [Fact]
    public async Task JsonOtherAudioHoldJournalStoreHandlesCorruptUnknownVersionAndPathTraversal()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var journalDir = Path.Combine(directory, JsonOtherAudioHoldJournalStore.DefaultDirectoryName);
            Directory.CreateDirectory(journalDir);
            var store = new JsonOtherAudioHoldJournalStore(journalDir);

            await File.WriteAllTextAsync(Path.Combine(journalDir, "corrupt.json"), "{not-valid-json");
            await File.WriteAllTextAsync(
                Path.Combine(journalDir, "future-schema.json"),
                JsonSerializer.Serialize(
                    new
                    {
                        schemaVersion = 99,
                        holdId = "future-schema",
                        behavior = "TurnDown",
                        startedAtUtc = DateTimeOffset.UtcNow,
                        audioSessions = Array.Empty<object>(),
                        mediaSessions = Array.Empty<object>(),
                    }));

            var entries = await store.ListAsync(CancellationToken.None);
            Assert.Empty(entries);

            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.WriteAsync(
                    new OtherAudioHoldJournalEntry(
                        OtherAudioHoldJournalEntry.CurrentSchemaVersion,
                        "../escape",
                        OtherAudioBehavior.Mute,
                        DateTimeOffset.UtcNow,
                        [],
                        []),
                    CancellationToken.None));
        });
    }

    [Fact]
    public void InputChannelSelectionPolicyEnforcesVisibilitySegmentedPillsClampingAndRememberedMap()
    {
        Assert.False(InputChannelSelectionPolicy.ShouldOfferChannelSelection(null, 4));
        Assert.False(InputChannelSelectionPolicy.ShouldOfferChannelSelection("   ", 4));
        Assert.False(InputChannelSelectionPolicy.ShouldOfferChannelSelection("mono-usb", 1));
        Assert.True(InputChannelSelectionPolicy.ShouldOfferChannelSelection("stereo-mic", 2));

        Assert.True(InputChannelSelectionPolicy.UsesSegmentedPills(2));
        Assert.True(InputChannelSelectionPolicy.UsesSegmentedPills(6));
        Assert.False(InputChannelSelectionPolicy.UsesSegmentedPills(7));

        Assert.Equal(0, InputChannelSelectionPolicy.ClampChannelIndex(-3, 4));
        Assert.Equal(3, InputChannelSelectionPolicy.ClampChannelIndex(9, 4));
        Assert.Equal(31, InputChannelSelectionPolicy.ClampChannelIndex(40, 64));

        var map = InputChannelSelectionPolicy.WithUpdatedChannel(
            new Dictionary<string, int> { ["other-mic"] = 1 },
            "Focusrite-4i4",
            channelIndex: 3,
            channelCount: 4);

        Assert.Equal(3, InputChannelSelectionPolicy.ResolveSelectedChannel(map, "focusrite-4i4", 4));
        Assert.Equal(1, InputChannelSelectionPolicy.ResolveSelectedChannel(map, "other-mic", 2));
        Assert.Equal(0, InputChannelSelectionPolicy.ResolveSelectedChannel(map, "unseen-mic", 2));

        Assert.Equal("Input 1", InputChannelSelectionPolicy.FormatChannelLabel(0));
        Assert.Equal("Input 4", InputChannelSelectionPolicy.FormatChannelLabel(3));
        Assert.Equal("4 channels", InputChannelSelectionPolicy.FormatChannelCountSummary(4));
        Assert.Equal("Remembered for Scarlett 4i4.", InputChannelSelectionPolicy.FormatRememberedHelper("Scarlett 4i4"));
    }

    [Fact]
    public void WindowsMediaTransportControllerSelfExclusionAndPausedMatchRules()
    {
        Assert.True(WindowsMediaTransportController.IsSelfMediaSession("EnviousWispr.exe"));
        Assert.True(WindowsMediaTransportController.IsSelfMediaSession("EnviousLabs.EnviousWispr_abc!App"));
        Assert.False(WindowsMediaTransportController.IsSelfMediaSession("Spotify.exe", "EnviousWispr.exe"));

        var held = new HeldMediaSessionRecord("Spotify.exe", "Track One", "Artist A");
        Assert.True(WindowsMediaTransportController.DoesPausedMediaSessionMatch(
            held,
            "spotify.exe",
            isLivePausedAndPlayable: true,
            "track one",
            "artist a"));
        Assert.False(WindowsMediaTransportController.DoesPausedMediaSessionMatch(
            held,
            "spotify.exe",
            isLivePausedAndPlayable: false,
            "Track One",
            "Artist A"));
        Assert.False(WindowsMediaTransportController.DoesPausedMediaSessionMatch(
            held,
            "spotify.exe",
            isLivePausedAndPlayable: true,
            "Track Two",
            "Artist A"));
        Assert.False(WindowsMediaTransportController.DoesPausedMediaSessionMatch(
            held,
            "chrome.exe",
            isLivePausedAndPlayable: true,
            "Track One",
            "Artist A"));
    }

    [Fact]
    public void SettingsUiSearchAndLifecycleWireOtherAudioAndInputChannel()
    {
        var root = FindRepositoryRoot();
        var xamlPath = Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "SettingsPageView.xaml");
        var xamlText = AppXamlSources.ReadMainWindowAndPagesText(root);
        var document = AppXamlSources.LoadMainWindowAndPagesDocument(root);

        var otherAudioRow = document.Descendants()
            .FirstOrDefault(e => (string?)e.Attribute(XamlNamespace + "Name") == "OtherAudioRow");
        var micReadinessOff = document.Descendants()
            .FirstOrDefault(e => (string?)e.Attribute(XamlNamespace + "Name") == "MicReadinessOffSegmentButton");
        Assert.NotNull(otherAudioRow);
        Assert.NotNull(micReadinessOff);

        // OtherAudio must appear above Microphone readiness inside MicrophoneSection.
        var otherAudioPos = xamlText.IndexOf("x:Name=\"OtherAudioRow\"", StringComparison.Ordinal);
        var micReadinessPos = xamlText.IndexOf("Microphone readiness", StringComparison.Ordinal);
        Assert.True(otherAudioPos > 0 && micReadinessPos > otherAudioPos);

        var inputChannelRow = document.Descendants()
            .FirstOrDefault(e => (string?)e.Attribute(XamlNamespace + "Name") == "MicrophoneInputChannelRow");
        Assert.NotNull(inputChannelRow);
        Assert.Equal("Collapsed", (string?)inputChannelRow!.Attribute("Visibility"));

        var inputLabel = document.Descendants()
            .FirstOrDefault(e => (string?)e.Attribute(XamlNamespace + "Name") == "MicrophoneInputChannelLabel");
        Assert.Equal("{l:T Text='Mic is on'}", (string?)inputLabel?.Attribute("Text"));

        var settingsSearchCatalogCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.Core", "Presentation", "SettingsSearchCatalog.cs"));
        var pageControlsCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.PageControls.cs"));
        var settingsCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.Settings.cs"));
        var audioAndChimesCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.AudioAndChimes.cs"));
        var appCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "App.xaml.cs"));
        var runtimeCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "App.DictationRuntime.cs"));
        var lifecycleCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "App.TrayAndLifecycle.cs"));

        Assert.Contains("\"dictation.mic.other-audio\"", settingsSearchCatalogCs, StringComparison.Ordinal);
        Assert.Contains("\"Other audio during dictation\"", settingsSearchCatalogCs, StringComparison.Ordinal);
        Assert.Contains("media during dictation", settingsSearchCatalogCs, StringComparison.Ordinal);
        Assert.Contains("\"dictation.mic.channel\"", settingsSearchCatalogCs, StringComparison.Ordinal);
        Assert.Contains("OtherAudioContinueSegmentButton => _settingsPageView?.MicrophoneSectionView?.OtherAudioContinueSegmentButton;", pageControlsCs, StringComparison.Ordinal);
        Assert.Contains("MicrophoneInputChannelComboBox => _settingsPageView?.MicrophoneSectionView?.MicrophoneInputChannelComboBox;", pageControlsCs, StringComparison.Ordinal);
        Assert.Contains("OtherAudioBehaviorIndex", settingsCs, StringComparison.Ordinal);
        Assert.Contains("AudioInputChannelRegistry.Configure(updatedMap);", audioAndChimesCs, StringComparison.Ordinal);
        Assert.Contains("SaveInputChannelAsync(", audioAndChimesCs, StringComparison.Ordinal);
        Assert.Contains("ReplayOrphanHoldsAsync", appCs, StringComparison.Ordinal);
        Assert.Contains("OnOtherAudioRecordingChanged", runtimeCs, StringComparison.Ordinal);
        Assert.Contains("_otherAudioHoldCoordinator.EndHoldAsync()", lifecycleCs, StringComparison.Ordinal);
        Assert.Contains("_otherAudioHoldCoordinator.DisposeAsync()", lifecycleCs, StringComparison.Ordinal);
        Assert.Equal(PresentationNamespace, document.Root!.Name.Namespace);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory!.FullName;
    }

    private sealed class FakeOutputAudioSessionController : IOutputAudioSessionController
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, SessionState> _sessions = new(StringComparer.OrdinalIgnoreCase);

        public FakeOutputAudioSessionController(IEnumerable<OutputAudioSessionSnapshot> initialSessions)
        {
            foreach (var session in initialSessions)
            {
                Open(session);
            }
        }

        public void Open(OutputAudioSessionSnapshot session)
        {
            lock (_gate)
            {
                _sessions[Key(session.DeviceId, session.SessionInstanceIdentifier)] = new SessionState(
                    session.DeviceId,
                    session.SessionInstanceIdentifier,
                    session.ProcessId,
                    session.IsActive,
                    session.MasterVolume,
                    session.IsMuted,
                    session.SessionIdentifier);
            }
        }

        public List<string> Operations { get; } = [];

        public Func<Task>? SnapshotHook { get; set; }

        public event Action<string>? OnOperation;

        public float CurrentVolume(string deviceId, string instanceId)
        {
            lock (_gate)
            {
                return _sessions[Key(deviceId, instanceId)].Volume;
            }
        }

        public bool CurrentMute(string deviceId, string instanceId)
        {
            lock (_gate)
            {
                return _sessions[Key(deviceId, instanceId)].Muted;
            }
        }

        public void SetDirectState(string deviceId, string instanceId, float volume, bool isMuted)
        {
            lock (_gate)
            {
                var current = _sessions[Key(deviceId, instanceId)];
                _sessions[Key(deviceId, instanceId)] = current with { Volume = volume, Muted = isMuted };
            }
        }

        public void Close(string deviceId, string instanceId)
        {
            lock (_gate)
            {
                _sessions.Remove(Key(deviceId, instanceId));
            }
        }

        public async Task<IReadOnlyList<OutputAudioSessionSnapshot>> SnapshotActiveSessionsAsync(
            int excludedProcessId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (SnapshotHook is not null)
            {
                await SnapshotHook().ConfigureAwait(false);
            }

            Record("audio.snapshot");
            lock (_gate)
            {
                return _sessions.Values
                    .Where(s => s.ProcessId != excludedProcessId && s.IsActive)
                    .Select(s => new OutputAudioSessionSnapshot(
                        s.DeviceId,
                        s.InstanceId,
                        s.ProcessId,
                        s.IsActive,
                        s.Volume,
                        s.Muted,
                        s.SessionIdentifier))
                    .ToArray();
            }
        }

        public Task<OutputAudioSessionState> ReadSessionStateAsync(
            string deviceId,
            string sessionInstanceIdentifier,
            int processId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_sessions.TryGetValue(Find(deviceId, sessionInstanceIdentifier), out var state))
                {
                    return Task.FromResult(new OutputAudioSessionState(Exists: true, state.Volume, state.Muted));
                }

                return Task.FromResult(new OutputAudioSessionState(Exists: false, 0.0f, false));
            }
        }

        public Task<bool> TrySetSessionVolumeAsync(
            string deviceId,
            string sessionInstanceIdentifier,
            int processId,
            float volume,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Record($"audio.setVolume:{sessionInstanceIdentifier}");
            lock (_gate)
            {
                if (!_sessions.TryGetValue(Find(deviceId, sessionInstanceIdentifier), out var current))
                {
                    return Task.FromResult(false);
                }

                _sessions[Find(deviceId, sessionInstanceIdentifier)] = current with { Volume = volume };
                return Task.FromResult(true);
            }
        }

        public Task<bool> TrySetSessionMuteAsync(
            string deviceId,
            string sessionInstanceIdentifier,
            int processId,
            bool muted,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Record($"audio.setMute:{sessionInstanceIdentifier}");
            lock (_gate)
            {
                if (!_sessions.TryGetValue(Key(deviceId, sessionInstanceIdentifier), out var current))
                {
                    return Task.FromResult(false);
                }

                _sessions[Key(deviceId, sessionInstanceIdentifier)] = current with { Muted = muted };
                return Task.FromResult(true);
            }
        }

        private void Record(string op)
        {
            lock (_gate)
            {
                Operations.Add(op);
            }

            OnOperation?.Invoke(op);
        }

        private static string Key(string deviceId, string instanceId) => $"{deviceId}|{instanceId}";

        // As Windows is asked: by the run's identifier, or by the program's for a later run.
        private string Find(string deviceId, string session) =>
            _sessions.ContainsKey(Key(deviceId, session))
                ? Key(deviceId, session)
                : _sessions.FirstOrDefault(pair => pair.Value.DeviceId == deviceId && pair.Value.SessionIdentifier == session).Key
                    ?? Key(deviceId, session);

        private sealed record SessionState(
            string DeviceId,
            string InstanceId,
            int ProcessId,
            bool IsActive,
            float Volume,
            bool Muted,
            string? SessionIdentifier);
    }

    private sealed class FakeMediaEntry(string appId, bool isPlaying, string? title, string? artist)
    {
        public string AppId { get; } = appId;
        public bool IsPlaying { get; set; } = isPlaying;
        public string? Title { get; set; } = title;
        public string? Artist { get; set; } = artist;
    }

    private sealed class FakeMediaPlaybackController : IMediaPlaybackController
    {
        private readonly object _gate = new();
        private readonly List<FakeMediaEntry> _entries;

        public FakeMediaPlaybackController(IEnumerable<FakeMediaEntry> entries)
        {
            _entries = [.. entries];
        }

        public List<string> Operations { get; } = [];

        public Func<Task>? AfterFirstPauseHook { get; set; }

        public FakeMediaEntry Get(string appId)
        {
            lock (_gate)
            {
                return _entries.First(e => string.Equals(e.AppId, appId, StringComparison.OrdinalIgnoreCase));
            }
        }

        public void ReplaceMetadata(string appId, string? title, string? artist, bool isPlaying)
        {
            lock (_gate)
            {
                var entry = _entries.First(e => string.Equals(e.AppId, appId, StringComparison.OrdinalIgnoreCase));
                entry.Title = title;
                entry.Artist = artist;
                entry.IsPlaying = isPlaying;
            }
        }

        public async Task<IReadOnlyList<HeldMediaSessionRecord>> PausePlayingSessionsAsync(
            int excludedProcessId,
            CancellationToken cancellationToken)
        {
            List<FakeMediaEntry> snapshot;
            lock (_gate)
            {
                Operations.Add("media.pause");
                snapshot = [.. _entries];
            }

            var paused = new List<HeldMediaSessionRecord>();
            var firstPaused = false;
            foreach (var entry in snapshot)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (WindowsMediaTransportController.IsSelfMediaSession(entry.AppId))
                {
                    continue;
                }

                bool didPause;
                string? title;
                string? artist;
                lock (_gate)
                {
                    if (!entry.IsPlaying)
                    {
                        continue;
                    }

                    entry.IsPlaying = false;
                    didPause = true;
                    title = entry.Title;
                    artist = entry.Artist;
                }

                if (didPause)
                {
                    paused.Add(new HeldMediaSessionRecord(entry.AppId, title, artist));
                    if (!firstPaused && AfterFirstPauseHook is not null)
                    {
                        firstPaused = true;
                        await AfterFirstPauseHook().ConfigureAwait(false);
                    }
                }
            }

            return paused;
        }

        public Task<int> ResumePausedSessionsAsync(
            IReadOnlyList<HeldMediaSessionRecord> sessions,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                Operations.Add("media.resume");
                var resumed = 0;
                foreach (var held in sessions)
                {
                    var match = _entries.FirstOrDefault(e =>
                        WindowsMediaTransportController.DoesPausedMediaSessionMatch(
                            held,
                            e.AppId,
                            isLivePausedAndPlayable: !e.IsPlaying,
                            e.Title,
                            e.Artist));
                    if (match is not null)
                    {
                        match.IsPlaying = true;
                        resumed++;
                    }
                }

                return Task.FromResult(resumed);
            }
        }
    }

    private sealed class RecordingJournalStore : IOtherAudioHoldJournalStore
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, OtherAudioHoldJournalEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

        public Exception? ThrowOnWrite { get; set; }

        public List<string> Operations { get; } = [];

        public OtherAudioHoldJournalEntry[] Entries
        {
            get
            {
                lock (_gate)
                {
                    return [.. _entries.Values];
                }
            }
        }

        public event Action<string>? OnOperation;

        public Task WriteAsync(OtherAudioHoldJournalEntry entry, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ThrowOnWrite is not null)
            {
                throw ThrowOnWrite;
            }

            lock (_gate)
            {
                _entries[entry.HoldId] = entry;
                Operations.Add("journal.write");
            }

            OnOperation?.Invoke("journal.write");
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<OtherAudioHoldJournalEntry>> ListAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                return Task.FromResult<IReadOnlyList<OtherAudioHoldJournalEntry>>([.. _entries.Values]);
            }
        }

        public Task DeleteAsync(string holdId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _entries.Remove(holdId);
                Operations.Add("journal.delete");
            }

            OnOperation?.Invoke("journal.delete");
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingAppLogger : IAppLogger
    {
        private readonly object _gate = new();
        private readonly List<AppLogEntry> _entries = [];

        public AppLogEntry[] Entries
        {
            get
            {
                lock (_gate)
                {
                    return [.. _entries];
                }
            }
        }

        public void Write(AppLogEntry entry)
        {
            lock (_gate)
            {
                _entries.Add(entry);
            }
        }
    }
}
