using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Pipeline;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The head start from the first commit to the join at the release: deterministic audio built from
/// stretches of speech and silence, an engine that records exactly which samples it was handed, a
/// clock the test moves, and a log that keeps its lines. The sample boundaries are the subject: a
/// tail that starts one sample early repeats a word, one sample late loses one.
/// </summary>
public sealed class StreamingTranscriptionControllerTests
{
    private const int SampleRate = 16_000;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(500);

    [Fact]
    public async Task ACommittedPrefixIsJoinedToTheTailAndOnlyTheTailIsTranscribedAtTheRelease()
    {
        var world = World.Build();
        // A finished sentence, a pause long enough to end it, and a word still being said.
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 500));
        world.Engine.NextText = "the first sentence";

        world.Controller.Start(world.Session);
        Assert.True(world.Controller.IsRunning);
        world.Clock.Advance(Poll);
        // A COMMIT IS COMPLETE WHEN THE NEXT POLL IS REGISTERED: the engine's answer has been
        // appended and logged by then. The engine's own milestone says only that it was entered.
        await world.Clock.WhenRegistered(2).WaitAsync(Patience);

        var commit = world.Engine.Requests[0];
        Assert.Equal(0, commit.From);
        Assert.True(commit.Length > SampleRate * 3, "the commit covers the sentence");
        Assert.True(commit.Length < world.Audio.Samples.Length, "the commit stops short of the word in progress");
        Assert.Equal([AppEventCode.StreamingSegmentCommitted], world.Log.Codes);

        await world.Controller.StopAsync();
        // The take grew after the last poll: the release transcribes from the committed sample on.
        var whole = Build((false, 200), (true, 3000), (false, 1200), (true, 2000), (false, 600));
        world.Engine.NextText = "and the tail";
        var transcript = await world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine, new CapturedAudio(world.Session, whole, SampleRate, 1), CancellationToken.None);

        var tail = world.Engine.Requests[1];
        Assert.Equal(commit.Length, tail.From);
        Assert.Equal(whole.Length - commit.Length, tail.Length);
        Assert.Equal("the first sentence and the tail", transcript.Text);
        Assert.Equal([AppEventCode.StreamingSegmentCommitted, AppEventCode.StreamingHeadStartUsed], world.Log.Codes);
        Assert.All(world.Log.Dictations, dictation => Assert.Equal(world.Session.Value, dictation));
    }

    [Fact]
    public async Task AnEmptySegmentLogsStreamingSegmentEmptyAndDoesNotCommitHeadStart()
    {
        var world = World.Build();
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 500));
        world.Engine.NextText = "   ";

        world.Controller.Start(world.Session);
        Assert.True(world.Controller.IsRunning);
        world.Clock.Advance(Poll);
        await world.Clock.WhenRegistered(2).WaitAsync(Patience);

        Assert.Equal([AppEventCode.StreamingSegmentEmpty], world.Log.Codes);

        await world.Controller.StopAsync();
        var whole = Build((false, 200), (true, 3000), (false, 1200), (true, 2000), (false, 600));
        world.Engine.NextText = "whole recording words";
        var transcript = await world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine, new CapturedAudio(world.Session, whole, SampleRate, 1), CancellationToken.None);

        Assert.Equal("whole recording words", transcript.Text);
        Assert.Equal(0, world.Engine.Requests[1].From);
        Assert.Equal(whole.Length, world.Engine.Requests[1].Length);
        Assert.Equal([AppEventCode.StreamingSegmentEmpty], world.Log.Codes);
    }

    // A STRETCH THE SPEECH CHECK HEARD NOBODY IN IS NOT A MISSED STRETCH: what was committed stays, and the
    // release reads only the rest. An engine that answers nothing on its own is still doubted (above). #552.
    [Fact]
    public async Task APieceTheSpeechCheckHeardNobodyInKeepsTheHeadStartAndAddsNothing()
    {
        var world = await TwoPiecesThenNobody();
        var whole = Build((false, 200), (true, 3000), (false, 1200), (true, 3000), (false, 1200), (true, 2000));
        world.Engine.NextNobodySpoke = false;
        world.Engine.NextText = "and the tail";

        var transcript = await world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine, new CapturedAudio(world.Session, whole, SampleRate, 1), CancellationToken.None);

        Assert.Equal("the first sentence and the tail", transcript.Text);
        Assert.False(transcript.NobodySpoke);
        var tail = world.Engine.Requests[2];
        Assert.Equal(world.Engine.Requests[1].From + world.Engine.Requests[1].Length, tail.From);
    }

    [Fact]
    public async Task ATailTheSpeechCheckHeardNobodyInEndsOnTheCommittedWords()
    {
        var world = await TwoPiecesThenNobody();
        var whole = Build((false, 200), (true, 3000), (false, 1200), (true, 3000), (false, 1200), (true, 2000));

        var transcript = await world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine, new CapturedAudio(world.Session, whole, SampleRate, 1), CancellationToken.None);

        Assert.Equal("the first sentence", transcript.Text);
        Assert.False(transcript.NobodySpoke);
        Assert.Equal(3, world.Engine.Requests.Length);
        Assert.NotEqual(0, world.Engine.Requests[2].From);
    }

    [Fact]
    public async Task ATakeWithNobodyInAnyPieceEndsEmptyAsNoSpeech()
    {
        var world = World.Build();
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 500));
        world.Engine.NextText = "";
        world.Engine.NextNobodySpoke = true;
        world.Controller.Start(world.Session);
        world.Clock.Advance(Poll);
        await world.Clock.WhenRegistered(2).WaitAsync(Patience);
        await world.Controller.StopAsync();
        var whole = world.Audio.Samples;

        var transcript = await world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine, new CapturedAudio(world.Session, whole, SampleRate, 1), CancellationToken.None);

        Assert.Empty(transcript.Text);
        Assert.True(transcript.NobodySpoke);
    }

    // The retry that trims a quiet start exists for an engine that missed words. Where the check heard
    // nobody no engine ran, and a trimmed copy could slip past the check and be typed. #552.
    [Theory]
    [InlineData(5_000)]
    [InlineData(70_000)]
    public async Task ATakeWithNobodyInItIsNotReadAgainWithItsQuietStartTrimmed(int noiseMilliseconds)
    {
        var world = World.Build();
        var samples = Build((false, 1_000), (true, noiseMilliseconds));
        Assert.NotEmpty(AudioQuietCut.FindDegradedLeadTrimCandidates(samples, SampleRate));
        world.Engine.NextNobodySpoke = true;

        var transcript = await world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine, new CapturedAudio(world.Session, samples, SampleRate, 1), CancellationToken.None);

        Assert.Empty(transcript.Text);
        Assert.True(transcript.NobodySpoke);
        Assert.Equal(samples.Length, world.Engine.Requests.Sum(request => request.Length));
    }

    /// <summary>One piece committed as words, then one the speech check heard nobody in.</summary>
    private static async Task<World> TwoPiecesThenNobody()
    {
        var world = World.Build();
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 500));
        world.Engine.NextText = "the first sentence";
        world.Controller.Start(world.Session);
        world.Clock.Advance(Poll);
        await world.Clock.WhenRegistered(2).WaitAsync(Patience);

        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 3000), (false, 1200), (true, 500));
        world.Engine.NextText = "";
        world.Engine.NextNobodySpoke = true;
        world.Clock.Advance(Poll);
        await world.Clock.WhenRegistered(3).WaitAsync(Patience);
        await world.Controller.StopAsync();
        Assert.Equal([AppEventCode.StreamingSegmentCommitted, AppEventCode.StreamingSegmentEmpty], world.Log.Codes);
        return world;
    }

    [Fact]
    public async Task AFailedSegmentAbandonsTheHeadStartAndTheReleaseTranscribesEverything()
    {
        var world = World.Build();
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 500));
        world.Engine.ThrowOnTranscribe = new TranscriptionEngineException(
            new AppError(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: true));

        world.Controller.Start(world.Session);
        world.Clock.Advance(Poll);
        await world.Controller.Loop!.WaitAsync(Patience);

        var abandoned = Assert.Single(world.Log.Entries);
        Assert.Equal(AppEventCode.StreamingAbandoned, abandoned.Event);
        Assert.Equal(AppFailureCategory.RuntimeWorker, abandoned.Failure);
        Assert.Equal(AppErrorCode.RuntimeWorkerFailed, abandoned.ErrorCode);

        await world.Controller.StopAsync();
        world.Engine.ThrowOnTranscribe = null;
        world.Engine.NextText = "everything";
        var whole = world.Audio.Samples;
        var transcript = await world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine, new CapturedAudio(world.Session, whole, SampleRate, 1), CancellationToken.None);

        var request = world.Engine.Requests.Last();
        Assert.Equal(0, request.From);
        Assert.Equal(whole.Length, request.Length);
        Assert.Equal("everything", transcript.Text);
        Assert.DoesNotContain(AppEventCode.StreamingHeadStartUsed, world.Log.Codes);
    }

    [Fact]
    public async Task AFailureAfterACommitAbandonsTheWholeHeadStartNotJustTheFailedSegment()
    {
        // Half a dictation is worse than a slow one: one good commit followed by a failed one must
        // not become "the good commit plus a tail", because the failed stretch would be missing
        // from the middle. Everything is transcribed again.
        var world = World.Build();
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 500));
        world.Engine.NextText = "the first sentence";
        world.Controller.Start(world.Session);
        world.Clock.Advance(Poll);
        await world.Clock.WhenRegistered(2).WaitAsync(Patience);

        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 3000), (false, 1200), (true, 500));
        world.Engine.ThrowOnTranscribe = new TranscriptionEngineException(
            new AppError(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: true));
        world.Clock.Advance(Poll);
        await world.Controller.Loop!.WaitAsync(Patience);
        await world.Controller.StopAsync();

        Assert.Equal([AppEventCode.StreamingSegmentCommitted, AppEventCode.StreamingAbandoned], world.Log.Codes);
        world.Engine.ThrowOnTranscribe = null;
        world.Engine.NextText = "everything";
        var whole = world.Audio.Samples;
        var transcript = await world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine, new CapturedAudio(world.Session, whole, SampleRate, 1), CancellationToken.None);

        var request = world.Engine.Requests.Last();
        Assert.Equal(0, request.From);
        Assert.Equal(whole.Length, request.Length);
        Assert.Equal("everything", transcript.Text);
    }

    [Fact]
    public async Task AnUntypedFailureIsAbandonedAsUnknownAndStillFallsBack()
    {
        var world = World.Build();
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 500));
        world.Engine.ThrowOnTranscribe = new InvalidOperationException("worker gone");

        world.Controller.Start(world.Session);
        world.Clock.Advance(Poll);
        await world.Controller.Loop!.WaitAsync(Patience);

        var abandoned = Assert.Single(world.Log.Entries);
        Assert.Equal(AppEventCode.StreamingAbandoned, abandoned.Event);
        Assert.Equal(AppFailureCategory.Unknown, abandoned.Failure);
        Assert.Null(abandoned.ErrorCode);
    }

    [Fact]
    public async Task AStopDuringASegmentCancelsItAndKeepsWhatWasCommittedBefore()
    {
        var world = World.Build();
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 500));
        world.Engine.NextText = "the first sentence";

        world.Controller.Start(world.Session);
        world.Clock.Advance(Poll);
        await world.Clock.WhenRegistered(2).WaitAsync(Patience);
        var committed = world.Engine.Requests[0].Length;

        // More finished speech arrives; the next segment is held inside the engine when the stop lands.
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 3000), (false, 1200), (true, 500));
        world.Engine.HoldTranscriptions = true;
        world.Clock.Advance(Poll);
        await world.Engine.WhenTranscribed(2).WaitAsync(Patience);

        var stop = world.Controller.StopAsync();
        await world.Engine.CancellationObserved.Task.WaitAsync(Patience);
        Assert.False(stop.IsCompleted);
        world.Engine.AllowExit.SetResult();
        await stop.WaitAsync(Patience);

        Assert.False(world.Controller.IsRunning);
        Assert.Equal([AppEventCode.StreamingSegmentCommitted], world.Log.Codes);

        // The release uses the first commit only: the cancelled segment was never appended.
        world.Engine.HoldTranscriptions = false;
        world.Engine.NextText = "and the rest";
        var whole = world.Audio.Samples;
        var transcript = await world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine, new CapturedAudio(world.Session, whole, SampleRate, 1), CancellationToken.None);

        var tail = world.Engine.Requests.Last();
        Assert.Equal(committed, tail.From);
        Assert.Equal("the first sentence and the rest", transcript.Text);
    }

    [Fact]
    public async Task WithLivePreviewOnStreamingCoordinatesInsteadOfStandingDown()
    {
        var world = World.Build();
        world.Effects.LivePreviewEnabled = true;
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 500));

        world.Controller.Start(world.Session);

        Assert.True(world.Controller.IsRunning);
        await world.Clock.WhenRegistered(1).WaitAsync(Patience);
        world.Engine.NextText = "first";
        world.Clock.Advance(Poll);
        await world.Clock.WhenRegistered(2).WaitAsync(Patience);
        await world.Controller.StopAsync();
        world.Engine.NextText = "rest";
        var whole = world.Audio.Samples;
        var transcript = await world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine, new CapturedAudio(world.Session, whole, SampleRate, 1), CancellationToken.None);

        Assert.Equal(2, world.Engine.Requests.Length);
        Assert.Equal("first rest", transcript.Text);
        Assert.Contains(AppEventCode.StreamingSegmentCommitted, world.Log.Codes);
        Assert.Contains(AppEventCode.StreamingHeadStartUsed, world.Log.Codes);
    }

    [Fact]
    public void WithoutAnEngineOrASampleableCaptureNothingStarts()
    {
        var noEngine = World.Build();
        noEngine.Effects.Engine = null;
        noEngine.Controller.Start(noEngine.Session);
        Assert.False(noEngine.Controller.IsRunning);

        var noAudio = World.Build();
        noAudio.Effects.Audio = null;
        noAudio.Controller.Start(noAudio.Session);
        Assert.False(noAudio.Controller.IsRunning);
    }

    [Fact]
    public async Task ASnapshotOfAnotherDictationIsIgnored()
    {
        var world = World.Build();
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 500));
        world.Audio.Session = DictationSessionId.Create();

        world.Controller.Start(world.Session);
        world.Clock.Advance(Poll);
        await world.Audio.WhenSampled(1).WaitAsync(Patience);
        await world.Clock.WhenRegistered(2).WaitAsync(Patience);

        Assert.Empty(world.Engine.Requests);
        Assert.Equal(Poll, world.Clock.NextDue);
        await world.Controller.StopAsync();
    }

    [Fact]
    public async Task SpeechStillInProgressIsNotCommittedAndTheLoopKeepsPolling()
    {
        var world = World.Build();
        world.Audio.Samples = Build((false, 200), (true, 4000));

        world.Controller.Start(world.Session);
        world.Clock.Advance(Poll);
        await world.Audio.WhenSampled(1).WaitAsync(Patience);
        await world.Clock.WhenRegistered(2).WaitAsync(Patience);

        Assert.Empty(world.Engine.Requests);
        Assert.Equal(Poll, world.Clock.NextDue);
        Assert.Equal(TimeSpan.MaxValue, world.Audio.LastWindow);
        await world.Controller.StopAsync();
    }

    [Fact]
    public async Task AHeadStartThatReachesTheEndOfTheAudioIsNotUsed()
    {
        // The last place to refuse: a commit that covers everything leaves no tail, and the join is
        // not attempted on a tail of nothing. Everything is transcribed again instead.
        var world = World.Build();
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 500));
        world.Engine.NextText = "the first sentence";
        world.Controller.Start(world.Session);
        world.Clock.Advance(Poll);
        await world.Clock.WhenRegistered(2).WaitAsync(Patience);
        var committed = world.Engine.Requests[0].Length;
        await world.Controller.StopAsync();

        world.Engine.NextText = "everything";
        var shorter = world.Audio.Samples[..committed];
        var transcript = await world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine, new CapturedAudio(world.Session, shorter, SampleRate, 1), CancellationToken.None);

        Assert.Equal(0, world.Engine.Requests.Last().From);
        Assert.Equal("everything", transcript.Text);
        Assert.DoesNotContain(AppEventCode.StreamingHeadStartUsed, world.Log.Codes);
    }

    [Fact]
    public async Task ACommitThatCoversTheEntireCaptureSkipsRedundantFinalTranscription()
    {
        var world = World.Build();
        var snapshotAudio = Build((false, 200), (true, 3000), (false, 1200));
        world.Audio.Samples = snapshotAudio;
        world.Engine.NextText = "complete sentence without tail";
        world.Controller.Start(world.Session);
        world.Clock.Advance(Poll);
        await world.Clock.WhenRegistered(2).WaitAsync(Patience);
        await world.Controller.StopAsync();

        world.Engine.NextText = "should never be called";
        var transcript = await world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine,
            new CapturedAudio(world.Session, snapshotAudio, SampleRate, 1),
            CancellationToken.None);

        Assert.Single(world.Engine.Requests);
        Assert.Equal("complete sentence without tail", transcript.Text);
        Assert.Equal([AppEventCode.StreamingSegmentCommitted, AppEventCode.StreamingHeadStartUsed], world.Log.Codes);
        Assert.Equal(0, world.Log.Entries.Last().ElapsedMilliseconds);
    }

    // A LOUD PIECE THAT CAME BACK WITH NO WORDS IS READ ONCE MORE, WITH THE SPEECH AFTER IT (#578), so one
    // noisy stretch no longer makes the release read the whole take again.
    [Fact]
    public async Task AnEmptyPieceIsSentAgainOnlyWithTheSpeechAfterIt()
    {
        var world = await OnePieceThenAnEmptyOne();

        // Ten more looks at the same audio: the empty piece alone is not read again.
        for (var look = 0; look < 10; look++)
        {
            await PollOnce(world, Pieces(3000, 3000));
        }

        Assert.Equal(2, world.Engine.Requests.Length);

        world.Engine.NextText = "two three";
        await PollOnce(world, Pieces(3000, 3000, 3000));
        var empty = world.Engine.Requests[1];
        var pair = world.Engine.Requests[2];
        Assert.Equal(empty.From, pair.From);
        Assert.True(pair.Length > empty.Length + (SampleRate * 3), "the pair holds the empty piece and the speech after it");

        await world.Controller.StopAsync();
        world.Engine.NextText = "four";
        var transcript = await Release(world, Pieces(3000, 3000, 3000));

        Assert.Equal("one two three four", transcript.Text);
        Assert.Equal(pair.From + pair.Length, world.Engine.Requests[3].From);
    }

    [Fact]
    public async Task APairThatAlsoComesBackEmptyKeepsOnlyTheNewerPieceWaiting()
    {
        var world = await OnePieceThenAnEmptyOne();
        await PollOnce(world, Pieces(3000, 3000, 3000));
        world.Engine.NextText = "three four";

        await PollOnce(world, Pieces(3000, 3000, 3000, 3000));

        var older = world.Engine.Requests[1];
        Assert.Equal(older.From + older.Length, world.Engine.Requests[3].From);
        await world.Controller.StopAsync();
        world.Engine.NextText = "five";
        Assert.Equal("one three four five", (await Release(world, Pieces(3000, 3000, 3000, 3000))).Text);
    }

    /// <summary>
    /// A pause found late, while an earlier piece was still being read, can make the next piece, or a held
    /// stretch and what follows it, longer than a minute. What is sent is what the release read would send
    /// from the same start, and the rest is read after it: nothing twice, nothing skipped (#591).
    /// </summary>
    [Theory]
    [InlineData(true)] // a stretch is held for its second try
    [InlineData(false)] // nothing is held
    public async Task APieceLongerThanAMinuteIsCutWhereTheReleaseReadWouldCut(bool held)
    {
        var world = held ? await OnePieceThenAnEmptyOne(emptyMilliseconds: 40_000) : await OnePiece();
        var take = held ? Pieces(3000, 40_000, 25_000) : Pieces(3000, 65_000);
        var from = world.Engine.Requests[0].Length;
        var cut = AudioQuietCut.NextPieceLength(take.AsSpan(from), atEnd: false);
        world.Engine.NextText = "two";

        await PollOnce(world, take);
        await world.Controller.StopAsync();
        world.Engine.NextText = "three";
        var transcript = await Release(world, take);

        var sent = world.Engine.Requests[^2];
        var tail = world.Engine.Requests[^1];
        Assert.Equal((from, cut), (sent.From, sent.Length));
        Assert.Equal((from + cut, take.Length - from - cut), (tail.From, tail.Length));
        Assert.Equal("one two three", transcript.Text);
        Assert.Contains(AppEventCode.StreamingHeadStartUsed, world.Log.Codes);
    }

    /// <summary>
    /// A held stretch is still unread. With no pause after it, the minute is counted from where it starts (#591).
    /// </summary>
    [Fact]
    public async Task TheMinuteIsCountedFromTheStartOfAHeldStretch()
    {
        var world = await OnePieceThenAnEmptyOne(emptyMilliseconds: 40_000);
        var take = Build((false, 200), (true, 3000), (false, 1200), (true, 40_000), (false, 1200), (true, 25_000));
        var from = world.Engine.Requests[0].Length;
        var cut = AudioQuietCut.NextPieceLength(take.AsSpan(from), atEnd: false);
        world.Engine.NextText = "two";

        await PollOnce(world, take);
        // Sent while still speaking, not left for the release read.
        Assert.Equal(3, world.Engine.Requests.Length);
        await world.Controller.StopAsync();
        world.Engine.NextText = "three";
        var transcript = await Release(world, take);

        var sent = world.Engine.Requests[2];
        var tail = world.Engine.Requests[^1];
        Assert.Equal((from, cut), (sent.From, sent.Length));
        Assert.Equal((from + cut, take.Length - from - cut), (tail.From, tail.Length));
        Assert.Equal("one two three", transcript.Text);
    }

    /// <summary>
    /// The minute can fall inside the held stretch. What the cut leaves of it goes with the next piece (#591).
    /// </summary>
    [Fact]
    public async Task ACutInsideTheHeldStretchLeavesItsEndForTheNextPiece()
    {
        var world = await OnePiece();
        // A short dip 52 s into a sentence of 57 s: no pause, but the quietest spot near the minute.
        (bool, int)[] held = [(false, 200), (true, 3000), (false, 1200), (true, 52_000), (false, 200), (true, 5000), (false, 1200)];
        float[] WithDip((bool, int)[] after)
        {
            var samples = Build([.. held, .. after]);
            // Just under the room's own level, so it is the quietest spot and the pauses still read as pauses.
            for (var i = SampleRate * 564 / 10; i < SampleRate * 566 / 10; i++)
            {
                samples[i] = (i % 2 == 0) ? 0.0008f : -0.0008f;
            }

            return samples;
        }

        world.Engine.NextText = "";
        await PollOnce(world, WithDip([(true, 500)]));
        var take = WithDip([(true, 8000), (false, 1200), (true, 500)]);
        world.Engine.NextText = "two";

        await PollOnce(world, take);
        world.Engine.NextText = "three";
        await PollOnce(world, take);
        await world.Controller.StopAsync();
        world.Engine.NextText = "four";
        var transcript = await Release(world, take);

        var first = world.Engine.Requests[0];
        var empty = world.Engine.Requests[1];
        var pair = world.Engine.Requests[2];
        var rest = world.Engine.Requests[3];
        var tail = world.Engine.Requests[4];
        Assert.Equal((first.Length, AudioQuietCut.NextPieceLength(take.AsSpan(first.Length), atEnd: false)), (pair.From, pair.Length));
        Assert.True(pair.From + pair.Length < empty.From + empty.Length, "the cut falls inside the held stretch");
        Assert.Equal(pair.From + pair.Length, rest.From);
        Assert.Equal(rest.From + rest.Length, tail.From);
        Assert.Equal(take.Length, tail.From + tail.Length);
        Assert.Equal("one two three four", transcript.Text);
    }

    /// <summary>
    /// A minute of noise with nobody in it reads as nothing on an engine with no speech check. It is not held
    /// for a second try, so what was already read is kept, unless the engine says it failed (#591).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMinuteOfNoiseThatReadsAsNothingKeepsTheHeadStart(bool degraded)
    {
        var world = await OnePiece();
        var take = Build((false, 200), (true, 3000), (false, 1200))
            .Concat(Build(0.05f, 0.05f, (true, 70_000))).ToArray();
        world.Engine.NextText = "";
        world.Engine.NextDegradedError = degraded
            ? new AppError(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: true)
            : null;

        await PollOnce(world, take);
        // Sent while still speaking, not left for the release read.
        Assert.Equal(2, world.Engine.Requests.Length);
        await world.Controller.StopAsync();
        world.Engine.NextDegradedError = null;
        world.Engine.NextText = "two";
        var transcript = await Release(world, take);

        var noise = world.Engine.Requests[1];
        var last = world.Engine.Requests[^1];
        Assert.Equal((world.Engine.Requests[0].Length, AudioQuietCut.NextPieceLength(take.AsSpan(world.Engine.Requests[0].Length), atEnd: false)), (noise.From, noise.Length));
        Assert.Equal(degraded ? 0 : noise.From + noise.Length, degraded ? world.Engine.Requests[2].From : last.From);
        Assert.Equal(!degraded, world.Log.Codes.Contains(AppEventCode.StreamingHeadStartUsed));
        Assert.StartsWith(degraded ? "two" : "one two", transcript.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APairAnsweredDegradedOrFailedReadsTheWholeTake(bool fails)
    {
        var world = await OnePieceThenAnEmptyOne();
        var error = new AppError(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: true);
        world.Engine.NextDegradedError = fails ? null : error;
        world.Engine.ThrowOnTranscribe = fails ? new TranscriptionEngineException(error) : null;
        if (fails)
        {
            // A failed request ends the loop, so there is no next look to wait for.
            world.Audio.Samples = Pieces(3000, 3000, 3000);
            world.Clock.Advance(Poll);
            await world.Controller.Loop!.WaitAsync(Patience);
        }
        else
        {
            await PollOnce(world, Pieces(3000, 3000, 3000));
        }

        await world.Controller.StopAsync();

        world.Engine.NextDegradedError = null;
        world.Engine.ThrowOnTranscribe = null;
        world.Engine.NextText = "everything";
        var transcript = await Release(world, Pieces(3000, 3000, 3000));

        Assert.Equal("everything", transcript.Text);
        Assert.Equal((0, Pieces(3000, 3000, 3000).Length), world.Engine.Requests.Last());
    }

    [Fact]
    public async Task AnEmptyPieceAtTheEndOfCaptureIsReadWithTheTail()
    {
        var world = World.Build();
        world.Controller.Start(world.Session);
        world.Engine.NextText = "one";
        await PollOnce(world, Pieces(3000));
        var whole = Build((false, 200), (true, 3000), (false, 1200), (true, 3000), (false, 1200));
        world.Engine.NextText = "";
        await PollOnce(world, whole);
        await world.Controller.StopAsync();
        world.Engine.NextText = "two";

        var transcript = await Release(world, whole);

        Assert.Equal("one two", transcript.Text);
        Assert.Equal(world.Engine.Requests[1], world.Engine.Requests[2]);
        Assert.Contains(AppEventCode.StreamingHeadStartUsed, world.Log.Codes);
    }

    // The tail is that audio again, so an empty answer for it is no second reading: the whole take is read.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATakeEndingOnAnEmptyPieceWhoseTailIsEmptyTooIsReadWhole(bool moreAfterThePiece)
    {
        var world = World.Build();
        world.Controller.Start(world.Session);
        world.Engine.NextText = "one";
        await PollOnce(world, Pieces(3000));
        var polled = Build((false, 200), (true, 3000), (false, 1200), (true, 3000), (false, 1200));
        world.Engine.NextText = "";
        await PollOnce(world, polled);
        await world.Controller.StopAsync();
        var whole = moreAfterThePiece ? Pieces(3000, 3000) : polled;
        var from = world.Engine.Requests[1].From;
        world.Engine.EmptySlice = (from, whole.Length - from);
        world.Engine.NextText = "everything";

        var transcript = await Release(world, whole);

        Assert.Equal("everything", transcript.Text);
        Assert.Equal((0, whole.Length), world.Engine.Requests.Last());
        Assert.DoesNotContain(AppEventCode.StreamingHeadStartUsed, world.Log.Codes);
    }

    // A long noise is many empty pieces in a row. Only the newest waits, so none is sent a third time and the
    // words read before the noise are kept.
    [Fact]
    public async Task FiveEmptyPiecesInARowKeepTheHeadStartAndNoneIsSentMoreThanTwice()
    {
        var world = await OnePieceThenAnEmptyOne();
        for (var pieces = 3; pieces <= 6; pieces++)
        {
            await PollOnce(world, Pieces([.. Enumerable.Repeat(3000, pieces)]));
        }

        world.Engine.NextText = "seven";
        var whole = Pieces([.. Enumerable.Repeat(3000, 7)]);
        await PollOnce(world, whole);
        await world.Controller.StopAsync();
        world.Engine.NextText = "tail";
        var sent = world.Engine.Requests.Length;

        var transcript = await Release(world, whole);

        Assert.Equal("one seven tail", transcript.Text);
        Assert.Equal(sent + 1, world.Engine.Requests.Length);
        for (var at = 0; at < whole.Length; at += SampleRate / 2)
        {
            Assert.True(
                world.Engine.Requests.Count(request => request.From <= at && at < request.From + request.Length) <= 2,
                $"sample {at} was sent more than twice");
        }
    }

    [Fact]
    public async Task ATakeWhoseEveryPieceCameBackEmptyIsReadWhole()
    {
        var world = World.Build();
        world.Controller.Start(world.Session);
        await PollOnce(world, Pieces(3000));
        await PollOnce(world, Pieces(3000, 3000));
        await world.Controller.StopAsync();
        world.Engine.NextText = "everything";

        var transcript = await Release(world, Pieces(3000, 3000));

        Assert.Equal("everything", transcript.Text);
        Assert.Equal((0, Pieces(3000, 3000).Length), world.Engine.Requests.Last());
    }

    // The reading position stays put while a piece waits; the audio kept for a worker death must not.
    [Fact]
    public async Task TheSalvageBufferStillHoldsEverySampleWhileAPieceWaits()
    {
        var session = DictationSessionId.Create();
        var engine = new FakeEngine { NextText = "one" };
        var audio = new FakeIncrementalAudio { Session = session };
        var clock = new Deterministic.ManualClock();
        var buffer = new InSessionAudioSalvageBuffer();
        var controller = new StreamingTranscriptionController(
            new FakeEffects { Engine = engine, Audio = audio }, new FakeLogger(), clock, salvageBuffer: buffer);
        controller.Start(session);
        foreach (var samples in new[] { Pieces(3000), Pieces(3000, 3000), Pieces(3000, 3000, 3000) })
        {
            audio.Samples = samples;
            var registered = clock.Registered;
            clock.Advance(Poll);
            await clock.WhenRegistered(registered + 1).WaitAsync(Patience);
            engine.NextText = "";
        }

        await controller.StopAsync();

        Assert.Equal(engine.Requests[1].From, audio.RequestedStarts[2]);
        Assert.Equal(Pieces(3000, 3000, 3000), buffer.Freeze(session, 1, "test")!.Samples.ToArray());
    }

    /// <summary>A take of speech pieces, each ended by a pause, with a word still being said.</summary>
    private static float[] Pieces(params int[] speechMilliseconds) => Build(
    [
        (false, 200),
        .. speechMilliseconds.SelectMany(speech => new[] { (true, speech), (false, 1200) }),
        (true, 500),
    ]);

    /// <summary>Grows the take and lets the loop look at it once.</summary>
    private static async Task PollOnce(World world, float[] samples)
    {
        world.Audio.Samples = samples;
        var registered = world.Clock.Registered;
        world.Clock.Advance(Poll);
        await world.Clock.WhenRegistered(registered + 1).WaitAsync(Patience);
    }

    /// <summary>One piece committed as words.</summary>
    private static async Task<World> OnePiece()
    {
        var world = World.Build();
        world.Controller.Start(world.Session);
        world.Engine.NextText = "one";
        await PollOnce(world, Pieces(3000));
        return world;
    }

    /// <summary>One piece committed as words, then a loud one the engine answered with nothing.</summary>
    private static async Task<World> OnePieceThenAnEmptyOne(int emptyMilliseconds = 3000)
    {
        var world = World.Build();
        world.Controller.Start(world.Session);
        world.Engine.NextText = "one";
        await PollOnce(world, Pieces(3000));
        world.Engine.NextText = "";
        await PollOnce(world, Pieces(3000, emptyMilliseconds));
        Assert.Equal([AppEventCode.StreamingSegmentCommitted, AppEventCode.StreamingSegmentEmpty], world.Log.Codes);
        return world;
    }

    private static Task<Transcript> Release(World world, float[] whole) =>
        world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine, new CapturedAudio(world.Session, whole, SampleRate, 1), CancellationToken.None);

    /// <summary>A steady noise fills every pause: the long take is still read while it is spoken (#591).</summary>
    [Fact]
    public async Task ALongTakeWhosePausesANoiseFillsIsReadBeforeTheRelease()
    {
        var world = World.Build();
        var take = Build(0.2f, 0.05f, [.. Enumerable.Repeat<(bool, int)[]>([(true, 3000), (false, 1000)], 16).SelectMany(part => part)]);
        world.Controller.Start(world.Session);
        world.Engine.NextText = "the first minute";
        await PollOnce(world, take);
        var piece = Assert.Single(world.Engine.Requests);

        await world.Controller.StopAsync();
        world.Engine.NextText = "and the rest";
        var transcript = await Release(world, take);

        Assert.Equal((0, AudioQuietCut.NextPieceLength(take, atEnd: false)), (piece.From, piece.Length));
        var tail = world.Engine.Requests[^1];
        Assert.Equal((piece.Length, take.Length - piece.Length), (tail.From, tail.Length));
        Assert.Equal(2, world.Engine.Requests.Length);
        Assert.Equal("the first minute and the rest", transcript.Text);
    }

    [Fact]
    public async Task CloseAdmissionPreventsNewPollFromIssuingWhilePreservingAlreadyCommittedHeadStart()
    {
        var world = World.Build();
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 500));
        world.Engine.NextText = "first segment";
        world.Controller.Start(world.Session);
        world.Clock.Advance(Poll);
        await world.Clock.WhenRegistered(2).WaitAsync(Patience);
        Assert.Single(world.Engine.Requests);

        // More speech and pause arrive right as release begins and closes admission.
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 3000), (false, 1200));
        world.Controller.CloseAdmission();
        world.Clock.Advance(Poll);
        Assert.Equal(StopOutcome.Completed, await world.Controller.CompleteOrdinaryAsync(CleanupAllowance(world.Clock), CancellationToken.None));
        Assert.Single(world.Engine.Requests);

        world.Engine.NextText = "second segment at release";
        var transcript = await world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine,
            new CapturedAudio(world.Session, world.Audio.Samples, SampleRate, 1),
            CancellationToken.None);

        Assert.Equal(2, world.Engine.Requests.Length);
        Assert.Equal("first segment second segment at release", transcript.Text);
    }

    [Fact]
    public async Task ANewTakeForgetsTheLastOne()
    {
        var world = World.Build();
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 500));
        world.Engine.NextText = "old words";
        world.Controller.Start(world.Session);
        world.Clock.Advance(Poll);
        await world.Clock.WhenRegistered(2).WaitAsync(Patience);
        await world.Controller.StopAsync();

        var next = DictationSessionId.Create();
        world.Effects.Engine = null;
        world.Controller.Start(next);
        world.Effects.Engine = world.Engine;
        world.Engine.NextText = "new words";
        var whole = world.Audio.Samples;
        var transcript = await world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine, new CapturedAudio(next, whole, SampleRate, 1), CancellationToken.None);

        Assert.Equal(0, world.Engine.Requests.Last().From);
        Assert.Equal("new words", transcript.Text);
    }

    [Fact]
    public async Task OrdinaryReleaseDrainsIssuedRequestWithoutCancellingAndUsesExactTail()
    {
        var world = await HeldWorld();
        var stop = world.Controller.CompleteOrdinaryAsync(CleanupAllowance(world.Clock), CancellationToken.None);
        world.Clock.Advance(TimeSpan.FromSeconds(6));
        Assert.False(stop.IsCompleted);
        Assert.False(world.Engine.Token.IsCancellationRequested);
        world.Engine.NextText = "finished prefix";
        world.Engine.AllowExit.SetResult();
        Assert.Equal(StopOutcome.Completed, await stop.WaitAsync(Patience));
        Assert.Single(world.Engine.Requests);
        Assert.False(world.Engine.Token.IsCancellationRequested);
        world.Engine.HoldTranscriptions = false;
        world.Engine.NextText = "tail";
        var result = await world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine,
            new CapturedAudio(world.Session, world.Audio.Samples, SampleRate, 1),
            CancellationToken.None);
        Assert.Equal("finished prefix tail", result.Text);
        Assert.Equal(world.Engine.Requests[0].Length, world.Engine.Requests[1].From);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessingExpiryOrExplicitCancellationRetainsStubbornWork(bool cancelProcessing)
    {
        var world = await HeldWorld();
        using var processing = new CancellationTokenSource(TimeSpan.FromSeconds(10), world.Clock);
        var registered = world.Clock.Registered;
        var stop = world.Controller.CompleteOrdinaryAsync(CleanupAllowance(world.Clock), processing.Token);
        if (cancelProcessing)
        {
            processing.Cancel();
        }
        else
        {
            await Task.Run(() => world.Clock.Advance(TimeSpan.FromSeconds(10))).WaitAsync(Patience);
        }

        await world.Engine.CancellationObserved.Task.WaitAsync(Patience);
        await world.Clock.WhenRegistered(registered + 1).WaitAsync(Patience);
        world.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(StopOutcome.StillRunning, await stop.WaitAsync(Patience));
        Assert.True(world.Controller.IsRunning);
        _ = world.Engine.Token.WaitHandle;
        await Assert.ThrowsAsync<TranscriptionEngineException>(() => world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine,
            new CapturedAudio(world.Session, world.Audio.Samples, SampleRate, 1),
            CancellationToken.None));
        world.Controller.Start(DictationSessionId.Create());
        Assert.Single(world.Engine.Requests);
        world.Engine.AllowExit.SetResult();
        Assert.Equal(StopOutcome.Completed, await world.Controller.StopAsync().WaitAsync(Patience));
        Assert.False(world.Controller.IsRunning);
    }

    [Fact]
    public async Task RepeatedDrainAndAbortShareOwnershipAndEscalateOnce()
    {
        var world = await HeldWorld();
        var drain = world.Controller.CompleteOrdinaryAsync(CleanupAllowance(world.Clock), CancellationToken.None);
        var repeated = world.Controller.CompleteOrdinaryAsync(CleanupAllowance(world.Clock), CancellationToken.None);
        var abort = world.Controller.StopAsync();
        var duplicate = world.Controller.StopAsync();
        await world.Engine.CancellationObserved.Task.WaitAsync(Patience);
        Assert.All(new[] { drain, repeated, abort, duplicate }, task => Assert.False(task.IsCompleted));
        world.Engine.AllowExit.SetResult();
        Assert.All(
            await Task.WhenAll(drain, repeated, abort, duplicate).WaitAsync(Patience),
            outcome => Assert.Equal(StopOutcome.Completed, outcome));
        Assert.False(world.Controller.IsRunning);
        Assert.Single(world.Engine.Requests);
    }

    [Fact]
    public async Task CompletedLoopCannotReleaseAnUnfinishedCancellationCallback()
    {
        var world = await HeldWorld();
        world.Engine.HoldCancellationCallback = true;
        var registered = world.Clock.Registered;
        var stop = world.Controller.StopAsync(TimeSpan.FromSeconds(1));
        await world.Engine.CallbackEntered.Task.WaitAsync(Patience);
        world.Engine.AllowExit.SetResult();
        await world.Controller.Loop!.WaitAsync(Patience);
        await world.Clock.WhenRegistered(registered + 1).WaitAsync(Patience);
        world.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(StopOutcome.StillRunning, await stop.WaitAsync(Patience));
        Assert.True(world.Controller.IsRunning);
        world.Controller.Start(DictationSessionId.Create());
        await Assert.ThrowsAsync<TranscriptionEngineException>(() => world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine,
            new CapturedAudio(world.Session, world.Audio.Samples, SampleRate, 1),
            CancellationToken.None));
        world.Engine.ReleaseCallback.SetResult();
        Assert.Equal(StopOutcome.Completed, await world.Controller.StopAsync().WaitAsync(Patience));
        Assert.False(world.Controller.IsRunning);
    }

    [Fact]
    public async Task StopBetweenSnapshotAndIssueClosesAdmission()
    {
        var world = World.Build();
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 500));
        Task<StopOutcome>? stop = null;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Audio.BeforeReturn = () =>
        {
            stop = world.Controller.CompleteOrdinaryAsync(CleanupAllowance(world.Clock), CancellationToken.None);
            closed.SetResult();
        };
        world.Controller.Start(world.Session);
        world.Clock.Advance(Poll);
        await closed.Task.WaitAsync(Patience);
        Assert.Equal(StopOutcome.Completed, await stop!.WaitAsync(Patience));
        Assert.Empty(world.Engine.Requests);
    }

    [Fact]
    public async Task DrainOnIdlePreviewOrCompletedLoopIsSafe()
    {
        var world = World.Build();
        Assert.Equal(StopOutcome.Completed, await world.Controller.CompleteOrdinaryAsync(() => TimeSpan.Zero, CancellationToken.None));
        world.Effects.LivePreviewEnabled = true;
        world.Controller.Start(world.Session);
        Assert.Equal(StopOutcome.Completed, await world.Controller.CompleteOrdinaryAsync(() => TimeSpan.Zero, CancellationToken.None));
        world.Effects.LivePreviewEnabled = false;
        world.Audio.Samples = Build((true, 3000), (false, 1200), (true, 500));
        world.Engine.ThrowOnTranscribe = new InvalidOperationException("failed segment");
        world.Controller.Start(world.Session);
        world.Clock.Advance(Poll);
        await world.Controller.Loop!.WaitAsync(Patience);
        Assert.Equal(StopOutcome.Completed, await world.Controller.CompleteOrdinaryAsync(() => TimeSpan.Zero, CancellationToken.None));
        Assert.False(world.Controller.IsRunning);
    }

    [Fact]
    public async Task FailedDrainAfterAnEarlierCommitFallsBackToWholeAudio()
    {
        var world = World.Build();
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 500));
        world.Engine.NextText = "prefix";
        world.Controller.Start(world.Session);
        world.Clock.Advance(Poll);
        await world.Clock.WhenRegistered(2).WaitAsync(Patience);
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 3000), (false, 1200), (true, 500));
        world.Engine.HoldTranscriptions = true;
        world.Engine.ThrowOnTranscribe = new InvalidOperationException("late failure");
        world.Clock.Advance(Poll);
        await world.Engine.WhenTranscribed(2).WaitAsync(Patience);
        var drain = world.Controller.CompleteOrdinaryAsync(CleanupAllowance(world.Clock), CancellationToken.None);
        world.Engine.AllowExit.SetResult();
        Assert.Equal(StopOutcome.Completed, await drain.WaitAsync(Patience));
        world.Engine.HoldTranscriptions = false;
        world.Engine.ThrowOnTranscribe = null;
        world.Engine.NextText = "whole take";
        var result = await world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine,
            new CapturedAudio(world.Session, world.Audio.Samples, SampleRate, 1),
            CancellationToken.None);
        Assert.Equal("whole take", result.Text);
        Assert.Equal(0, world.Engine.Requests.Last().From);
        Assert.Contains(AppEventCode.StreamingAbandoned, world.Log.Codes);
    }

    [Fact]
    public async Task LateFaultIsObservedBeforeOwnershipCanReleaseAndAnotherTakeReset()
    {
        var world = await HeldWorld();
        world.Engine.IgnoreCancellation = true;
        world.Engine.ThrowOnTranscribe = new InvalidOperationException("late failure");
        Assert.Equal(StopOutcome.StillRunning, await world.Controller.StopAsync(TimeSpan.Zero));
        world.Controller.Start(DictationSessionId.Create());
        Assert.True(world.Controller.IsRunning);
        world.Engine.AllowExit.SetResult();
        Assert.Equal(StopOutcome.Completed, await world.Controller.StopAsync().WaitAsync(Patience));
        Assert.Contains(AppEventCode.StreamingAbandoned, world.Log.Codes);
        world.Effects.Engine = null;
        world.Controller.Start(DictationSessionId.Create());
        Assert.False(world.Controller.IsRunning);
    }

    [Fact]
    public async Task FaultedCancellationCallbackRemainsOwnedUntilObserved()
    {
        var world = await HeldWorld();
        world.Engine.HoldCancellationCallback = true;
        world.Engine.ThrowInCallback = true;
        var abort = world.Controller.StopAsync();
        await world.Engine.CallbackEntered.Task.WaitAsync(Patience);
        world.Engine.AllowExit.SetResult();
        await world.Controller.Loop!.WaitAsync(Patience);
        Assert.True(world.Controller.IsRunning);
        world.Engine.ReleaseCallback.SetResult();
        await Assert.ThrowsAsync<AggregateException>(() => abort.WaitAsync(Patience));
        Assert.False(world.Controller.IsRunning);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EscapingLoopFaultJoinsHeldCallbackBeforeRelease(bool callbackCompletesBeforeDeadline)
    {
        var world = await HeldWorld();
        world.Engine.HoldCancellationCallback = true;
        world.Engine.IgnoreCancellation = true;
        world.Engine.ThrowOnTranscribe = new InvalidOperationException("engine fault");
        world.Log.ThrowOnceOnAbandonment = true;
        var registered = world.Clock.Registered;
        var stop = world.Controller.StopAsync(TimeSpan.FromSeconds(1));
        await world.Engine.CallbackEntered.Task.WaitAsync(Patience);
        world.Engine.AllowExit.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => world.Controller.Loop!.WaitAsync(Patience));
        Assert.True(world.Controller.IsRunning);
        _ = world.Engine.Token.WaitHandle;
        world.Controller.Start(DictationSessionId.Create());
        await Assert.ThrowsAsync<TranscriptionEngineException>(() => world.Controller.TranscribeUsingAnyHeadStartAsync(
            world.Engine,
            new CapturedAudio(world.Session, world.Audio.Samples, SampleRate, 1),
            CancellationToken.None));
        if (callbackCompletesBeforeDeadline)
        {
            world.Engine.ReleaseCallback.SetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(() => stop.WaitAsync(Patience));
        }
        else
        {
            await world.Clock.WhenRegistered(registered + 1).WaitAsync(Patience);
            world.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(StopOutcome.StillRunning, await stop.WaitAsync(Patience));
            Assert.True(world.Controller.IsRunning);
            world.Engine.ReleaseCallback.SetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(() => world.Controller.StopAsync().WaitAsync(Patience));
        }

        Assert.False(world.Controller.IsRunning);
    }

    [Fact]
    public async Task RepeatedOrdinaryCannotReplaceTheFirstTokenOrCleanupPhase()
    {
        var world = await HeldWorld();
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        second.Cancel();
        var stop = world.Controller.CompleteOrdinaryAsync(CleanupAllowance(world.Clock), first.Token);
        var repeated = world.Controller.CompleteOrdinaryAsync(
            () => throw new InvalidOperationException("replacement phase used"),
            second.Token);
        try
        {
            world.Clock.Advance(TimeSpan.FromSeconds(6));
            Assert.False(stop.IsCompleted);
            Assert.False(repeated.IsCompleted);
            Assert.False(world.Engine.Token.IsCancellationRequested);
            world.Engine.AllowExit.TrySetResult();
            Assert.All(await Task.WhenAll(stop, repeated).WaitAsync(Patience), x => Assert.Equal(StopOutcome.Completed, x));
        }
        finally
        {
            world.Engine.AllowExit.TrySetResult();
            await world.Controller.StopAsync().WaitAsync(Patience);
        }
    }

    [Fact]
    public async Task AbortFirstCannotBeRevivedByOrdinaryCompletion()
    {
        var world = await HeldWorld();
        var abort = world.Controller.StopAsync();
        var ordinary = world.Controller.CompleteOrdinaryAsync(CleanupAllowance(world.Clock), CancellationToken.None);
        try
        {
            await world.Engine.CancellationObserved.Task.WaitAsync(Patience);
            Assert.True(world.Engine.Token.IsCancellationRequested);
            Assert.False(ordinary.IsCompleted);
            world.Engine.AllowExit.TrySetResult();
            Assert.All(await Task.WhenAll(abort, ordinary).WaitAsync(Patience), x => Assert.Equal(StopOutcome.Completed, x));
            Assert.Single(world.Engine.Requests);
        }
        finally
        {
            world.Engine.AllowExit.TrySetResult();
            await world.Controller.StopAsync().WaitAsync(Patience);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdinaryCancellationOwnsDispatchAndCallbackUntilActualQuiescence(bool alreadyCancelled)
    {
        var world = await HeldWorld();
        world.Engine.HoldCancellationCallback = true;
        using var processing = new CancellationTokenSource();
        if (alreadyCancelled)
        {
            processing.Cancel();
        }

        var registered = world.Clock.Registered;
        var stop = world.Controller.CompleteOrdinaryAsync(CleanupAllowance(world.Clock), processing.Token);
        Task cancel = Task.Run(() => processing.Cancel());
        try
        {
            await cancel.WaitAsync(Patience);
            await world.Engine.CallbackEntered.Task.WaitAsync(Patience);
            world.Engine.AllowExit.TrySetResult();
            await world.Controller.Loop!.WaitAsync(Patience);
            await world.Clock.WhenRegistered(registered + 1).WaitAsync(Patience);
            await Task.Run(() => world.Clock.Advance(TimeSpan.FromSeconds(5))).WaitAsync(Patience);
            Assert.Equal(StopOutcome.StillRunning, await stop.WaitAsync(Patience));
            Assert.True(world.Controller.IsRunning);
            _ = world.Engine.Token.WaitHandle;
            await Assert.ThrowsAsync<TranscriptionEngineException>(() => world.Controller.TranscribeUsingAnyHeadStartAsync(
                world.Engine,
                new CapturedAudio(world.Session, world.Audio.Samples, SampleRate, 1),
                CancellationToken.None));
        }
        finally
        {
            world.Engine.AllowExit.TrySetResult();
            world.Engine.ReleaseCallback.TrySetResult();
            await cancel.WaitAsync(Patience);
            await world.Controller.StopAsync().WaitAsync(Patience);
        }

        Assert.False(world.Controller.IsRunning);
    }

    private static Func<TimeSpan> CleanupAllowance(TimeProvider clock)
    {
        var budget = new Lazy<StopBudget>(() => new StopBudget(TimeSpan.FromSeconds(5), clock));
        return () => budget.Value.Left;
    }

    private static async Task<World> HeldWorld()
    {
        var world = World.Build();
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 500));
        world.Engine.HoldTranscriptions = true;
        world.Controller.Start(world.Session);
        world.Clock.Advance(Poll);
        await world.Engine.WhenTranscribed(1).WaitAsync(Patience);
        return world;
    }

    [Fact]
    public async Task IncrementalSnapshotSourceReadsOnlyTailAndMapsRangesCleanly()
    {
        var session = DictationSessionId.Create();
        var engine = new FakeEngine { NextText = "first sentence" };
        var audio = new FakeIncrementalAudio { Session = session };
        var effects = new FakeEffects { Engine = engine, Audio = audio };
        var log = new FakeLogger();
        var clock = new Deterministic.ManualClock();
        var controller = new StreamingTranscriptionController(effects, log, clock);

        audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 500));
        controller.Start(session);
        clock.Advance(Poll);
        await clock.WhenRegistered(2).WaitAsync(Patience);

        Assert.Equal([0], audio.RequestedStarts);
        var firstCommit = engine.Requests[0];

        audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 2500), (false, 1000), (true, 400));
        engine.NextText = "second sentence";
        clock.Advance(Poll);
        await clock.WhenRegistered(3).WaitAsync(Patience);

        Assert.Equal([0, firstCommit.Length], audio.RequestedStarts);
        await controller.StopAsync();

        engine.NextText = "and final words";
        var whole = Build((false, 200), (true, 3000), (false, 1200), (true, 2500), (false, 1000), (true, 1800));
        var transcript = await controller.TranscribeUsingAnyHeadStartAsync(
            engine,
            new CapturedAudio(session, whole, SampleRate, 1),
            CancellationToken.None);

        Assert.Equal("first sentence second sentence and final words", transcript.Text);
    }

    [Fact]
    public async Task WholeAudioOverSixtySecondsIsChunkedAndSilentPiecesAreSkipped()
    {
        var world = World.Build();
        // 65s silent first piece + 65s quiet speech (peak 0.003, >= Parakeet 0.002 voiced floor) + 10s tail speech.
        var silent = Build((false, 65_000));
        var quietSpeech = new float[SampleRate * 75];
        for (var i = 0; i < quietSpeech.Length; i++)
        {
            quietSpeech[i] = (i % 2 == 0) ? 0.003f : -0.003f;
        }

        var samples = new float[silent.Length + quietSpeech.Length];
        silent.CopyTo(samples, 0);
        quietSpeech.CopyTo(samples, silent.Length);
        var scriptedEngine = new ScriptedChunkEngine(
            (_ => new Transcript(world.Session, "minute two words", "scripted")),
            (_ => new Transcript(world.Session, "final tail words", "scripted")));

        var transcript = await world.Controller.TranscribeUsingAnyHeadStartAsync(
            scriptedEngine,
            new CapturedAudio(world.Session, samples, SampleRate, 1),
            CancellationToken.None);

        Assert.Equal("minute two words final tail words", transcript.Text);
        Assert.Equal(2, scriptedEngine.Calls);
        Assert.All(scriptedEngine.Lengths, length => Assert.True(length <= AudioPieceCutter.MaximumPieceSamples));
    }

    [Fact]
    public async Task LongAudioFinalTranscriptionSalvagesEarlierPiecesWhenALaterPieceFails()
    {
        var world = World.Build();
        var samples = Build((true, 80_000));
        var call = 0;
        var scriptedEngine = new ScriptedChunkEngine(_ =>
        {
            call++;
            if (call == 1)
            {
                return new Transcript(world.Session, "first minute preserved", "scripted");
            }

            throw new TranscriptionEngineException(
                new AppError(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: true));
        });

        var transcript = await world.Controller.TranscribeUsingAnyHeadStartAsync(
            scriptedEngine,
            new CapturedAudio(world.Session, samples, SampleRate, 1),
            CancellationToken.None);

        Assert.Equal("first minute preserved", transcript.Text);
        Assert.True(transcript.UsedFallback);
        Assert.Equal(AppErrorCode.RuntimeWorkerFailed, transcript.DegradedError?.Code);
    }

    [Fact]
    public async Task TheTailIsHeldToTheLanguageOfThePiecesBeforeIt()
    {
        var world = World.Build();
        var asked = new List<string?>();
        Transcript Reading(CapturedAudio audio, string text, string heard, double? certainty)
        {
            asked.Add(audio.Language);
            return new Transcript(
                audio.SessionId, text, "whisper", DetectedLanguage: heard, RecognitionLanguage: audio.Language ?? "auto",
                DetectedLanguageConfidence: certainty);
        }

        var engine = new ScriptedChunkEngine(
            audio => Reading(audio, "erster Satz", "de", 0.99),
            audio => Reading(audio, "the second", "en", 0.6),
            audio => Reading(audio, "der zweite", "de", null));
        world.Effects.Engine = engine;
        world.Audio.Samples = Build((false, 200), (true, 3000), (false, 1200), (true, 500));
        world.Controller.Start(world.Session);
        world.Clock.Advance(Poll);
        await world.Clock.WhenRegistered(2).WaitAsync(Patience);
        await world.Controller.StopAsync();

        var whole = Build((false, 200), (true, 3000), (false, 1200), (true, 2000), (false, 600));
        var transcript = await world.Controller.TranscribeUsingAnyHeadStartAsync(
            engine, new CapturedAudio(world.Session, whole, SampleRate, 1), CancellationToken.None);

        Assert.Equal([null, null, "de"], asked);
        Assert.Equal("erster Satz der zweite", transcript.Text);
        Assert.Equal(("de", "auto"), (transcript.DetectedLanguage, transcript.RecognitionLanguage));
    }

    private static float[] Build(params (bool IsSpeech, int Milliseconds)[] parts) => Build(0.2f, 0.001f, parts);

    private static float[] Build(float speech, float between, params (bool IsSpeech, int Milliseconds)[] parts)
    {
        var samples = new float[parts.Sum(part => SampleRate * part.Milliseconds / 1000)];
        var cursor = 0;
        foreach (var (isSpeech, milliseconds) in parts)
        {
            var length = SampleRate * milliseconds / 1000;
            for (var i = 0; i < length; i++)
            {
                var amplitude = isSpeech ? speech : between;
                samples[cursor + i] = (i % 2 == 0) ? amplitude : -amplitude;
            }

            cursor += length;
        }

        return samples;
    }

    private sealed class World
    {
        public required StreamingTranscriptionController Controller { get; init; }
        public required FakeEffects Effects { get; init; }
        public required FakeEngine Engine { get; init; }
        public required FakeAudio Audio { get; init; }
        public required FakeLogger Log { get; init; }
        public required Deterministic.ManualClock Clock { get; init; }
        public required DictationSessionId Session { get; init; }

        public static World Build()
        {
            var session = DictationSessionId.Create();
            var engine = new FakeEngine();
            var audio = new FakeAudio { Session = session };
            var effects = new FakeEffects { Engine = engine, Audio = audio };
            var log = new FakeLogger();
            var clock = new Deterministic.ManualClock();
            return new World
            {
                Controller = new StreamingTranscriptionController(effects, log, clock),
                Effects = effects,
                Engine = engine,
                Audio = audio,
                Log = log,
                Clock = clock,
                Session = session,
            };
        }
    }

    private sealed class FakeEffects : IStreamingTranscriptionEffects
    {
        public bool LivePreviewEnabled { get; set; }
        public ITranscriptionEngine? Engine { get; set; }
        public IAudioSnapshotSource? Audio { get; set; }
    }

    private sealed class FakeAudio : IAudioSnapshotSource
    {
        private readonly Deterministic.Milestone _sampled = new();

        public DictationSessionId Session { get; set; }
        public float[] Samples { get; set; } = [];
        public TimeSpan LastWindow { get; private set; }
        public Action? BeforeReturn { get; set; }

        public Task WhenSampled(int count) => _sampled.WhenAtLeast(count);

        public AudioSnapshot? GetSnapshot(TimeSpan maximumDuration)
        {
            LastWindow = maximumDuration;
            var snapshot = new AudioSnapshot(Session, Samples, SampleRate, 1);
            _sampled.Increment();
            BeforeReturn?.Invoke();
            return snapshot;
        }
    }

    private sealed class FakeIncrementalAudio : IAudioIncrementalSnapshotSource
    {
        private readonly List<int> _requestedStarts = [];
        private readonly object _lock = new();

        public DictationSessionId Session { get; set; }
        public float[] Samples { get; set; } = [];

        public int[] RequestedStarts
        {
            get
            {
                lock (_lock)
                {
                    return _requestedStarts.ToArray();
                }
            }
        }

        public AudioSnapshot? GetSnapshot(TimeSpan maximumDuration) =>
            new(Session, Samples, SampleRate, 1);

        public IncrementalAudioSnapshot? GetSnapshotFrom(int startSample)
        {
            lock (_lock)
            {
                _requestedStarts.Add(startSample);
            }

            var clamped = Math.Min(startSample, Samples.Length);
            return new IncrementalAudioSnapshot(
                Session,
                SampleRate,
                clamped,
                Samples.Length,
                Samples.AsMemory(clamped));
        }
    }

    private sealed class ScriptedChunkEngine(params Func<CapturedAudio, Transcript>[] handlers) : ITranscriptionEngine
    {
        private int _index;
        public List<int> Lengths { get; } = [];
        public int Calls => _index;
        public string EngineId => "scripted";

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            Lengths.Add(audio.Samples.Length);
            var handler = handlers[Math.Min(_index, handlers.Length - 1)];
            _index++;
            return Task.FromResult(handler(audio));
        }
    }

    /// <summary>The engine records where each request's samples sit in the take: the slice's offset into the array it was cut from.</summary>
    private sealed class FakeEngine : ITranscriptionEngine
    {
        private readonly object _lock = new();
        private readonly Deterministic.Milestone _transcribed = new();
        private readonly List<(int From, int Length)> _requests = [];

        public string EngineId => "fake";
        public string NextText { get; set; } = "";
        public bool NextNobodySpoke { get; set; }
        public AppError? NextDegradedError { get; set; }

        /// <summary>One stretch of the take this engine has no words for, however often it is asked.</summary>
        public (int From, int Length)? EmptySlice { get; set; }
        public Exception? ThrowOnTranscribe { get; set; }
        public bool HoldTranscriptions { get; set; }
        public CancellationToken Token { get; private set; }
        public bool HoldCancellationCallback { get; set; }
        public bool IgnoreCancellation { get; set; }
        public bool ThrowInCallback { get; set; }
        public TaskCompletionSource CallbackEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseCallback { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowExit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public (int From, int Length)[] Requests
        {
            get
            {
                lock (_lock)
                {
                    return _requests.ToArray();
                }
            }
        }

        /// <summary>Completes once the engine has been ENTERED that many times - not once it has answered.</summary>
        public Task WhenTranscribed(int count) => _transcribed.WhenAtLeast(count);

        public async Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                _requests.Add((Offset(audio.Samples), audio.Samples.Length));
            }

            Token = cancellationToken;
            _transcribed.Increment();
            if (HoldTranscriptions)
            {
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var registration = cancellationToken.Register(() =>
                {
                    cancelled.TrySetResult();
                    CancellationObserved.TrySetResult();
                    if (HoldCancellationCallback)
                    {
                        CallbackEntered.TrySetResult();
                        ReleaseCallback.Task.WaitAsync(Patience).GetAwaiter().GetResult();
                    }

                    if (ThrowInCallback)
                    {
                        throw new InvalidOperationException("callback failure");
                    }
                });
                await Task.WhenAny(AllowExit.Task, cancelled.Task);
                if (IgnoreCancellation)
                {
                    await AllowExit.Task;
                }

                if (cancellationToken.IsCancellationRequested && !IgnoreCancellation)
                {
                    CancellationObserved.TrySetResult();
                    await AllowExit.Task;
                    registration.Unregister();
                    throw new OperationCanceledException(cancellationToken);
                }
            }

            if (ThrowOnTranscribe is not null)
            {
                throw ThrowOnTranscribe;
            }

            var text = EmptySlice == (Offset(audio.Samples), audio.Samples.Length) ? "" : NextText;
            return new Transcript(
                audio.SessionId, text, EngineId, [], DegradedError: NextDegradedError, DetectedLanguage: "en", NobodySpoke: NextNobodySpoke);
        }

        /// <summary>Where a slice begins in the array it was sliced from; a slice of nothing is at zero.</summary>
        private static int Offset(ReadOnlyMemory<float> slice)
        {
            if (!System.Runtime.InteropServices.MemoryMarshal.TryGetArray(slice, out var segment))
            {
                throw new InvalidOperationException("the engine was handed samples that are not a slice of the take");
            }

            return segment.Offset;
        }
    }

    private sealed class FakeLogger : IAppLogger
    {
        private readonly object _lock = new();
        private readonly List<(AppLogEntry Entry, Guid? Dictation)> _lines = [];

        public bool ThrowOnceOnAbandonment { get; set; }

        public AppLogEntry[] Entries
        {
            get
            {
                lock (_lock)
                {
                    return _lines.Select(line => line.Entry).ToArray();
                }
            }
        }

        public IEnumerable<AppEventCode> Codes => Entries.Select(entry => entry.Event);

        public Guid?[] Dictations
        {
            get
            {
                lock (_lock)
                {
                    return _lines.Select(line => line.Dictation).ToArray();
                }
            }
        }

        public void Write(AppLogEntry entry)
        {
            lock (_lock)
            {
                _lines.Add((entry, DictationScope.Current));
                if (ThrowOnceOnAbandonment && entry.Event == AppEventCode.StreamingAbandoned)
                {
                    ThrowOnceOnAbandonment = false;
                    throw new InvalidOperationException("failure reporter fault");
                }
            }
        }
    }
}
