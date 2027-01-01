using System.Reflection;
using System.Text.RegularExpressions;
using EnviousWispr.ASR;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Pipeline;

namespace EnviousWispr.Architecture.Tests;

// A pattern's limit is shared by every caller, so the tests that move it run with nothing beside them.
[CollectionDefinition("PatternTimeLimit", DisableParallelization = true)]
public sealed class PatternTimeLimitGroup;

/// <summary>
/// A PC THAT FREEZES A THREAD FOR LONGER THAN A PATTERN'S TIME LIMIT DOES NOT COST THE TAKE. The freeze
/// is forced by moving the pattern's own limit into the past, so its next check expires. Ref: #568.
/// </summary>
[Collection("PatternTimeLimit")]
public sealed class PatternTimeLimitTests
{
    [Theory]
    [InlineData(typeof(ParakeetTranscriptionEngine), "SpaceBeforeClosingPunctuationPattern")]
    [InlineData(typeof(ParakeetTranscriptionEngine), "HorizontalWhitespacePattern")]
    [InlineData(typeof(WhisperNonSpeechFilter), "NonSpeechMarkerPattern")]
    [InlineData(typeof(WhisperNonSpeechFilter), "HorizontalWhitespacePattern")]
    [InlineData(typeof(WhisperNonSpeechFilter), "StarredNotePattern")]
    public void TheEngineCleanupPatternsAllowFiveSeconds(Type owner, string method) =>
        Assert.Equal(TimeSpan.FromSeconds(5), PatternOf(owner, method).MatchTimeout);

    [Fact]
    public async Task AParakeetTakeKeepsTheDecodersWordsWhenItsCleanupRunsOutOfTime()
    {
        const string Decoded = " hello , world again";
        using var engine = new ParakeetTranscriptionEngine(
            new ParakeetEngineOptions("synthetic", RuntimeProviderKind.Cpu, ParakeetModelPack.Quantized, IntraOpThreads: 4),
            new ParakeetScriptPinningTests.FakeScriptBackend(),
            ParakeetVocabulary.FromTokens([Decoded, " привет", " γεια", "<unk>", "<blk>"], blankIndex: 4));
        var samples = new float[16_000];
        Array.Fill(samples, 0.05f, 1_000, 12_000);

        using var expired = ExpiredPattern.Of(typeof(ParakeetTranscriptionEngine), "SpaceBeforeClosingPunctuationPattern");
        Assert.Throws<RegexMatchTimeoutException>(() => expired.Pattern.Replace(Decoded, "$1"));

        var transcript = await engine.TranscribeAsync(
            new CapturedAudio(DictationSessionId.Create(), samples, 16_000, Channels: 1));

        Assert.Equal("hello , world again", transcript.Text);
    }

    [Fact]
    public void WhisperWordsSurviveAMarkerPatternThatRunsOutOfTime()
    {
        const string Heard = "  [MUSIC] see [1] now ";
        using var expired = ExpiredPattern.Of(typeof(WhisperNonSpeechFilter), "NonSpeechMarkerPattern");
        Assert.Throws<RegexMatchTimeoutException>(() => expired.Pattern.Count(Heard));

        // The marker stays: the words as the recognizer wrote them, rather than no words.
        Assert.Equal("[MUSIC] see [1] now", WhisperNonSpeechFilter.Clean(Heard));
    }

    [Fact]
    public async Task ATakeWhosePolishCheckRunsOutOfTimeDeliversTheWordsAsSaid()
    {
        var world = PolishedTake("we split it and / or keep it today", "We split it and / or keep it today.");
        using var expired = ExpiredPattern.Of(typeof(PolishOutputGuard), "SymbolTokenRegex");
        Assert.Throws<RegexMatchTimeoutException>(
            () => PolishOutputGuard.CountSymbolTokens("we split it and / or keep it today"));

        await world.SubmitAsync(PushToTalkSignal.Pressed);
        await world.SubmitAsync(PushToTalkSignal.Released);

        Assert.Equal("we split it and / or keep it today", Assert.Single(world.Delivery.Requests).Text.Text);
    }

    // The control: the check is made and passes, so the catch is not what answers for an ordinary slash.
    [Fact]
    public async Task ATakeWithASlashStillPassesThePolishCheck()
    {
        var world = PolishedTake("we split it and/or keep it today", "We split it and/or keep it today.");

        await world.SubmitAsync(PushToTalkSignal.Pressed);
        await world.SubmitAsync(PushToTalkSignal.Released);

        Assert.Equal("We split it and/or keep it today.", Assert.Single(world.Delivery.Requests).Text.Text);
    }

    [Fact]
    public void AWrapperLineStaysWhenItsCheckRunsOutOfTime()
    {
        const string Line = "Here is the cleaned version of your text:";
        using var expired = ExpiredPattern.Of(typeof(PolishOutputGuard), "AboutTheTextLineRegex");
        Assert.Throws<RegexMatchTimeoutException>(() => expired.Pattern.IsMatch(Line));

        Assert.Equal(Line + "\nShip it.", PolishOutputGuard.StripPreamble("ship it", Line + "\nShip it."));
    }

    // The answer and the words as said need opposite answers when their code check runs out of time. Ref: #908.
    [Theory]
    [InlineData("```\nconsole.log(1);\n```")]
    [InlineData("Please check the bug now.")]
    public void ACodeCheckThatRunsOutOfTimeRefusesTheAnswer(string answer)
    {
        const string Said = "Please check the bug.";
        var patterns = (Regex[])typeof(PolishOutputGuard)
            .GetField("CodeLineRegexes", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var first = patterns[0];

        // The real patterns' engine fixes its limit when built, so one that reads a moved limit stands in.
        var standIn = new Regex(@"(?:.|\s)*?\z", RegexOptions.None, TimeSpan.FromSeconds(5));
        patterns[0] = standIn;
        try
        {
            using var expired = new ExpiredPattern(standIn);
            Assert.Throws<RegexMatchTimeoutException>(() => standIn.IsMatch(Said));

            var review = PolishOutputGuard.Review(Said, answer);

            Assert.Equal(PolishOutputVerdict.RefusedCodeShape, review.Verdict);
            Assert.Equal(Said, review.Text);
        }
        finally
        {
            patterns[0] = first;
        }
    }

    private static ComposedSessionWorld PolishedTake(string spoken, string answer)
    {
        var world = ComposedSessionWorld.Create(spoken);
        world.Polish = new PolishSetup(new AnsweringPolish(answer), UsesLocalRuntime: false, RuntimeResourceKind.Cpu);
        return world;
    }

    private static Regex PatternOf(Type owner, string method) =>
        (Regex)owner.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;

    private sealed class ExpiredPattern : IDisposable
    {
        private static readonly FieldInfo Limit =
            typeof(Regex).GetField("internalMatchTimeout", BindingFlags.NonPublic | BindingFlags.Instance)!;

        private readonly object? _before;

        public ExpiredPattern(Regex pattern)
        {
            Pattern = pattern;
            _before = Limit.GetValue(pattern);
            Limit.SetValue(pattern, TimeSpan.FromSeconds(-10));
        }

        public Regex Pattern { get; }

        public static ExpiredPattern Of(Type owner, string method) => new(PatternOf(owner, method));

        public void Dispose() => Limit.SetValue(Pattern, _before);
    }

    private sealed class AnsweringPolish(string answer) : IPolishProvider
    {
        public string ProviderId => "answering";

        public Task<PolishResult> TryPolishAsync(PolishRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PolishResult(request.Input with { Text = answer }, PolishAttemptStatus.Polished));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
