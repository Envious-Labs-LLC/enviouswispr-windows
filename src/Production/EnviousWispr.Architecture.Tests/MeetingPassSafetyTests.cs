using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Services.History;
using EnviousWispr.Services.Meetings;
using EnviousWispr.Services.Runtime;

namespace EnviousWispr.Architecture.Tests;

/// <summary>What a meeting's words survive while they are being written out. Ref: #643.</summary>
[Collection("AppLanguage")]
public sealed class MeetingPassSafetyTests : IDisposable
{
    private static readonly float[] Speech =
        [.. Enumerable.Range(0, 16_000).Select(i => MathF.Sin(i * 0.08f) * 0.3f)];

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ew-meet-643-");
    private readonly MeetingStore _store;
    private readonly SqliteHistoryStore _history;
    private readonly RuntimeResourceArbiter _arbiter = new();

    public MeetingPassSafetyTests()
    {
        _store = new MeetingStore(Path.Combine(_root.FullName, "Meetings"));
        _history = new SqliteHistoryStore(Path.Combine(_root.FullName, "history.db"));
    }

    public void Dispose()
    {
        _arbiter.Dispose();
        _history.Dispose();
        _store.Dispose();
        _root.Delete(recursive: true);
    }

    [Fact]
    public async Task DeleteAudioIsRefusedWhileTheMeetingIsBeingOrWaitingToBeWrittenOut()
    {
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var engine = new Engine(Parakeet, async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        });
        await using var coordinator = Coordinator(() => engine);
        var running = await SeedAsync(1);
        var waiting = await SeedAsync(1);
        await coordinator.TranscribeAgainAsync(running.Id);
        await coordinator.TranscribeAgainAsync(waiting.Id);
        await entered.Task;

        var deletedRunning = await coordinator.DeleteAudioAsync(running.Id);
        var deletedWaiting = await coordinator.DeleteAudioAsync(waiting.Id);
        release.SetResult();
        await coordinator.WaitForIdleAsync();

        Assert.False(deletedRunning);
        Assert.False(deletedWaiting);
        Assert.True((await _store.TryGetAsync(waiting.Id))!.AudioKept);
    }

    [Fact]
    public async Task APassThatCanReadNoneOfItsAudioEndsFailedAndNeverFinished()
    {
        await using var coordinator = Coordinator(() => new Engine(Parakeet), read: _ => null);
        var meeting = await SeedAsync(2);

        await coordinator.TranscribeAgainAsync(meeting.Id);
        await coordinator.WaitForIdleAsync();

        Assert.Equal(MeetingLifecycleState.Failed, (await _store.TryGetAsync(meeting.Id))!.State);
    }

    [Fact]
    public async Task AMeetingStillWaitingAtStartUpWithItsAudioGoneEndsFailedAndNeverFinished()
    {
        var meeting = await SeedAsync(1);
        await _store.SaveRecordAsync(meeting with { State = MeetingLifecycleState.Processing });
        File.Delete(Path.Combine(_store.GetMeetingDirectory(meeting.Id), meeting.MicSegments[0].FileName));
        await using var coordinator = Coordinator(() => new Engine(Parakeet));

        await coordinator.RecoverInterruptedMeetingsAsync();
        await coordinator.WaitForIdleAsync();

        Assert.Equal(MeetingLifecycleState.Failed, (await _store.TryGetAsync(meeting.Id))!.State);
        Assert.Equal(
            "No audio could be read from this recording.",
            (await _history.GetAsync(meeting.HistoryEntryId))!.Text);
    }

    [Fact]
    public async Task AMeetingWhoseEngineWasRemovedSaysItFailedAndTheNextTryStartsClean()
    {
        var other = new Engine($"{WhisperModelIds.Final}:cpu");
        ITranscriptionEngine? shared = null;
        shared = new Engine(Parakeet, (call, _) =>
        {
            shared = call == 2 ? other : shared;
            return Task.CompletedTask;
        });
        // Only the other engine is left to offer, as when the meeting's model has been removed.
        await using var coordinator = Coordinator(() => shared);
        var meeting = await SeedAsync(3);

        await coordinator.TranscribeAgainAsync(meeting.Id);
        await coordinator.WaitForIdleAsync();

        Assert.Equal(MeetingLifecycleState.Failed, (await _store.TryGetAsync(meeting.Id))!.State);
        Assert.Equal(
            "The transcript could not be made. Transcribe again to try once more.",
            (await _history.GetAsync(meeting.HistoryEntryId))!.Text);
        Assert.Equal(2, (await _store.LoadProgressAsync(meeting.Id))!.Pieces.Count);

        await coordinator.TranscribeAgainAsync(meeting.Id);
        await coordinator.WaitForIdleAsync();

        Assert.Equal(3, other.Calls);
        Assert.Equal(MeetingLifecycleState.Ready, (await _store.TryGetAsync(meeting.Id))!.State);
    }

    [Fact]
    public async Task ASpeechEngineChangedMidPassDoesNotFailTheMeeting()
    {
        var other = new Engine($"{WhisperModelIds.Final}:cpu");
        var own = new Engine(Parakeet);
        ITranscriptionEngine? shared = null;
        // The change takes the engine away while it holds the second piece.
        shared = new Engine(Parakeet, (call, _) =>
        {
            if (call < 2)
            {
                return Task.CompletedTask;
            }

            shared = other;
            throw new ObjectDisposedException("engine");
        });
        // As the app resolves: the shared engine when it is the wanted one, otherwise one of the meeting's own.
        await using var coordinator = Coordinator(() => shared, resolve: (record, _) =>
        {
            var wanted = MeetingTranscriptEngineCatalog.TryParseEngine(record.RequestedEngineId, out var asked)
                ? asked
                : FinalAsrEngine.Parakeet;
            var useShared = MeetingTranscriptEngineCatalog.TryParseEngine(shared!.EngineId, out var running) && running == wanted;
            var engine = useShared ? shared : own;
            return Task.FromResult(new MeetingEnginePassResolution(
                true, engine, wanted, engine.EngineId, record.RequestedEngineId, DisposeEngineAfterPass: !useShared));
        });
        var meeting = await SeedAsync(3);

        await coordinator.TranscribeAgainAsync(meeting.Id);
        await coordinator.WaitForIdleAsync();

        var done = await _store.TryGetAsync(meeting.Id);
        Assert.Equal(MeetingLifecycleState.Ready, done!.State);
        Assert.Equal(3, done.Turns.Count);
        Assert.Equal(2, own.Calls);
        Assert.Equal(0, other.Calls);
    }

    [Fact]
    public async Task AClosedAppGoesOnFromTheLastFinishedPiece()
    {
        var fourth = new TaskCompletionSource();
        var first = new Engine(Parakeet, async (call, token) =>
        {
            if (call == 4)
            {
                fourth.SetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
        });
        var meeting = await SeedAsync(5);
        await using (var closing = Coordinator(() => first))
        {
            await closing.TranscribeAgainAsync(meeting.Id);
            await fourth.Task;
        }

        var next = new Engine(Parakeet);
        await using var reopened = Coordinator(() => next);
        await reopened.RecoverInterruptedMeetingsAsync();
        await reopened.WaitForIdleAsync();

        Assert.Equal(2, next.Calls);
        var done = await _store.TryGetAsync(meeting.Id);
        Assert.Equal(MeetingLifecycleState.Ready, done!.State);
        Assert.Equal(5, done.Turns.Count);
    }

    [Theory]
    [InlineData(null, "1 of 3 minutes", "2 of 3 minutes")]
    [InlineData(119_000L, "0 of 1 minutes", "1 of 1 minutes")] // Ends partway through a minute.
    public async Task ThePagesCountMovesThroughTheMeetingsMinutesAndGoesAwayAfterwards(long? lengthMs, string second, string third)
    {
        MeetingCoordinator? coordinator = null;
        var seen = new List<string?>();
        var engine = new Engine(Parakeet, (_, _) =>
        {
            seen.Add(coordinator!.TranscriptionCount);
            return Task.CompletedTask;
        });
        var meeting = await SeedAsync(3);
        await _store.SaveRecordAsync(meeting with { TotalDurationMs = lengthMs });
        await using var running = coordinator = Coordinator(() => engine);
        await running.TranscribeAgainAsync(meeting.Id);
        await running.WaitForIdleAsync();

        Assert.Equal([null, second, third], seen);
        Assert.Null(running.TranscriptionCount);
    }

    [Fact]
    public async Task AskingAgainForAFinishedMeetingHearsEveryPieceAgain()
    {
        var engine = new Engine(Parakeet);
        await using var coordinator = Coordinator(() => engine);
        var meeting = await SeedAsync(1);
        await _store.SaveRecordAsync(meeting with { State = MeetingLifecycleState.Ready });
        // Left behind by a close between saving the words and removing the pieces.
        var key = $"{meeting.MicSegments[0].FileName}:0:{Speech.Length}";
        await _store.SaveProgressAsync(meeting.Id, new MeetingTranscriptProgress(
            FinalAsrEngine.Parakeet,
            meeting.TranscriptLanguageCode,
            new Dictionary<string, IReadOnlyList<MeetingTranscriptTurn>> { [key] = [] }));

        await coordinator.TranscribeAgainAsync(meeting.Id);
        await coordinator.WaitForIdleAsync();

        Assert.Equal(1, engine.Calls);
    }

    [Theory]
    [InlineData(false, "The transcript could not be made. Transcribe again to try once more.")]
    [InlineData(true, "No speech engine was downloaded. Download one in Settings, then use Transcribe again.")]
    public async Task OnlyAMeetingWithNoEngineDownloadedIsToldToDownloadOne(bool noneInstalled, string said)
    {
        await using var coordinator = Coordinator(() => null, resolve: (_, _) => Task.FromResult(
            new MeetingEnginePassResolution(false, null, FinalAsrEngine.Parakeet, Parakeet, NoModelInstalled: noneInstalled)));
        var meeting = await SeedAsync(1);

        await coordinator.TranscribeAgainAsync(meeting.Id);
        await coordinator.WaitForIdleAsync();

        Assert.Equal(said, (await _history.GetAsync(meeting.HistoryEntryId))!.Text);
    }

    // What is stored, and what a summary is written from, stays English while the screen is in another language.
    [Fact]
    public async Task ATranscriptWrittenAgainWhileTheAppIsGermanIsStoredInEnglish()
    {
        await using var coordinator = Coordinator(() => new Engine(Parakeet));
        var meeting = await SeedAsync(1);
        Loc.Use("de");
        try
        {
            await coordinator.TranscribeAgainAsync(meeting.Id);
            await coordinator.WaitForIdleAsync();

            var written = (await _store.TryGetAsync(meeting.Id))!;
            Assert.Contains("You: Piece 1.", written.TranscriptText, StringComparison.Ordinal);
            Assert.Equal(written.TranscriptText, (await _history.GetAsync(meeting.HistoryEntryId))!.Text);
            Assert.Contains(
                "Du: Piece 1.",
                MeetingTextUtilities.ShownTranscript(written, written.TranscriptText),
                StringComparison.Ordinal);
        }
        finally
        {
            Loc.Use("en");
        }
    }

    private static string Parakeet => $"{ParakeetModelIds.Final}:cpu";

    private MeetingCoordinator Coordinator(
        Func<ITranscriptionEngine?> engine,
        Func<string, float[]?>? read = null,
        Func<MeetingRecord, CancellationToken, Task<MeetingEnginePassResolution>>? resolve = null) =>
        new(new MeetingCoordinatorEnvironment(
            new NoRecorder(),
            _store,
            _history,
            _arbiter,
            engine,
            () => FinalAsrEngine.Parakeet,
            _ => Task.FromResult<AudioDeviceId?>(null),
            () => [],
            read ?? (_ => Speech),
            () => false,
            () => _arbiter.CurrentBackgroundToken,
            () => 30,
            ResolvePassEngineAsync: resolve))
        {
            DictationYieldPollDelayMs = 10,
        };

    /// <summary>A meeting with one minute file per piece, and the History row of one still waiting for its words.</summary>
    private async Task<MeetingRecord> SeedAsync(int pieces)
    {
        var meeting = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet) with
        {
            State = MeetingLifecycleState.Failed,
            MicSegments =
            [
                .. Enumerable.Range(1, pieces).Select(index => new MeetingSegmentInfo(
                    index,
                    MeetingAudioFormat.FormatSegmentFileName(MeetingTrackKind.Microphone, index, index * 60_000),
                    index * 60_000,
                    Speech.Length)),
            ],
        };
        await _store.SaveRecordAsync(meeting);
        foreach (var segment in meeting.MicSegments)
        {
            await File.WriteAllBytesAsync(
                Path.Combine(_store.GetMeetingDirectory(meeting.Id), segment.FileName),
                new byte[MeetingAudioFormat.WavHeaderBytes + 2]);
        }

        await _history.AddAsync(
            MeetingCoordinator.BuildHistoryEntry(meeting with { State = MeetingLifecycleState.Queued }),
            30,
            DateTimeOffset.UtcNow);
        return meeting;
    }

    private sealed class Engine(string id, Func<int, CancellationToken, Task>? during = null) : ITranscriptionEngine
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public string EngineId => id;

        public async Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            if (during is not null)
            {
                await during(call, cancellationToken);
            }

            return new Transcript(audio.SessionId, $"Piece {call}.", id);
        }
    }

    private sealed class NoRecorder : IMeetingRecorder
    {
        public Task<IMeetingRecordingSession> StartAsync(MeetingStartOptions options, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> TryMixAudioToWavAsync(
            string meetingDirectory,
            IReadOnlyList<MeetingSegmentInfo> micSegments,
            IReadOnlyList<MeetingSegmentInfo> systemSegments,
            string outputWavPath,
            CancellationToken cancellationToken = default) => Task.FromResult(false);
    }
}
