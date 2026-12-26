using System.Globalization;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;

namespace EnviousWispr.Architecture.Tests;

/// <summary>One language for a dictation read in pieces with the language on automatic. Ref: #598.</summary>
public sealed class DictationLanguageTests
{
    private readonly Deterministic.ManualClock _clock = new();
    private readonly DictationLanguage _language;
    private readonly List<string> _readAgainIn = [];

    public DictationLanguageTests() => _language = new DictationLanguage(_clock);

    [Theory]
    [InlineData("en:0.96", "again")] // another language, and doubtful
    [InlineData("en:0.97", "kept")] // sure enough to stand
    [InlineData("en:0.6 en:0.6", "again kept")] // the second in a row
    [InlineData("en:0.4 en:0.6", "again again")] // the one before was too faint to make a pair
    [InlineData("en:0.6 de:0.2 en:0.6", "again kept again")] // not in a row
    public async Task AnotherLanguageIsReadAgainUnlessTheEngineIsSureOrHeardItTwiceRunning(string pieces, string expected)
    {
        await PieceAsync("de", 0.99);
        var got = new List<string>();
        foreach (var piece in pieces.Split(' '))
        {
            var parts = piece.Split(':');
            var typed = await PieceAsync(parts[0], double.Parse(parts[1], CultureInfo.InvariantCulture));
            got.Add(typed.Text == "noch einmal" ? "again" : "kept");
        }

        Assert.Equal(expected, string.Join(' ', got));
        Assert.All(_readAgainIn, language => Assert.Equal("de", language));
    }

    [Fact]
    public async Task NothingIsReadAgainBeforeOnePieceIsSureNorWhereNoCertaintyIsGiven()
    {
        await PieceAsync("de", 0.94);
        await PieceAsync("en", 0.6);
        await PieceAsync("fr", 0.99, text: string.Empty); // no words, so no vote
        await PieceAsync("de", 0.99);
        await PieceAsync("en", null); // a locked language, or an engine that reports none
        Assert.Empty(_readAgainIn);

        var typed = await PieceAsync("fr", 0.6);

        Assert.Equal(["de"], _readAgainIn);
        Assert.Equal(("de", "auto"), (typed.DetectedLanguage, typed.RecognitionLanguage));
    }

    [Fact]
    public async Task TheDictationCarriesTheLanguageMostOfItsTypedSpeechIsInAndTwoAreNoSignToLockOne()
    {
        var english = await PieceAsync("en", 0.99, seconds: 20);
        var german = await PieceAsync("de", 0.99, seconds: 30);

        var whole = _language.Stamp(english);

        Assert.Equal(("words", "words"), (english.Text, german.Text));
        Assert.Equal("de", whole.DetectedLanguage);
        Assert.Equal(0d, whole.DetectedLanguageConfidence);
    }

    [Theory]
    [InlineData("Mm-hmm.", false, "Mm-hmm.")] // whatever the second reading typed, whole (#597)
    [InlineData("", false, "words")]
    [InlineData("half of", true, "words")] // the engine stopped early
    [InlineData(null, false, "words")] // the engine refuses the piece
    public async Task ASecondReadingTypesWhatItFindsAndOtherwiseTheFirstStands(string? second, bool cutShort, string expected)
    {
        await PieceAsync("de", 0.99);

        var typed = await PieceAsync(
            "en", 0.6, second: () => second ?? throw Failure(AppErrorCode.TranscriptionFailed), cutShort: cutShort);

        Assert.Equal(expected, typed.Text);
    }

    [Fact]
    public async Task ASpeechProcessThatDiesAndACancelledDictationArePassedOn()
    {
        await PieceAsync("de", 0.99);
        await Assert.ThrowsAsync<TranscriptionEngineException>(
            () => PieceAsync("en", 0.6, second: () => throw Failure(AppErrorCode.RuntimeWorkerFailed)));

        using var cancelled = new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(() => _language.ReadAsync(
            Audio(5),
            (audio, _) =>
            {
                Assert.Null(audio.Language);
                cancelled.Cancel();
                return Task.FromResult(Reading("words", "en", 0.6));
            },
            cancelled.Token));
    }

    [Fact]
    public async Task ASecondReadingThatRunsOutOfTimeTypesTheFirst()
    {
        await PieceAsync("de", 0.99);
        var typed = _language.ReadAsync(
            Audio(5),
            async (audio, token) =>
            {
                if (audio.Language is not null)
                {
                    await Task.Delay(Timeout.Infinite, token);
                }

                return Reading("words", "en", 0.6);
            },
            CancellationToken.None);

        await _clock.WhenRegistered(1).WaitAsync(TimeSpan.FromSeconds(10));
        _clock.Advance(TimeSpan.FromSeconds(10));

        Assert.Equal("words", (await typed.WaitAsync(TimeSpan.FromSeconds(10))).Text);
    }

    [Theory]
    [InlineData(20, 1)]
    [InlineData(21, 0)] // the machine is too slow for a second one
    public async Task ASlowFirstReadingIsNotFollowedByASecond(int firstSeconds, int secondReadings)
    {
        await PieceAsync("de", 0.99);

        await PieceAsync("en", 0.6, firstTakes: TimeSpan.FromSeconds(firstSeconds));

        Assert.Equal(secondReadings, _readAgainIn.Count);
    }

    [Fact]
    public async Task SecondReadingsStopOnceTheyHaveTakenAMinuteOfOneDictation()
    {
        await PieceAsync("de", 0.99);
        foreach (var other in new[] { "en", "fr", "en", "fr" })
        {
            await PieceAsync(other, 0.4, firstTakes: TimeSpan.FromSeconds(15), second: () =>
            {
                _clock.Advance(TimeSpan.FromSeconds(20));
                return "noch einmal";
            });
        }

        Assert.Equal(2, _readAgainIn.Count); // a third could run past the minute
    }

    private Task<Transcript> PieceAsync(
        string heard,
        double? certainty,
        int seconds = 5,
        string text = "words",
        Func<string>? second = null,
        TimeSpan firstTakes = default,
        bool cutShort = false) =>
        _language.ReadAsync(
            Audio(seconds),
            (audio, _) =>
            {
                if (audio.Language is { } forced)
                {
                    _readAgainIn.Add(forced);
                    var again = second is null ? "noch einmal" : second();
                    return Task.FromResult(Reading(again, forced, null, forced) with { CutShort = cutShort });
                }

                _clock.Advance(firstTakes);
                return Task.FromResult(Reading(text, heard, certainty));
            },
            CancellationToken.None);

    private static CapturedAudio Audio(int seconds) =>
        new(DictationSessionId.Create(), new float[seconds * 16_000], 16_000, 1);

    private static Transcript Reading(string text, string heard, double? certainty, string asked = "auto") =>
        new(
            DictationSessionId.Create(),
            text,
            "whisper",
            DetectedLanguage: heard,
            RecognitionLanguage: asked,
            DetectedLanguageConfidence: certainty);

    // The stage the worker engine gives every failure of its own, a dead process included.
    private static TranscriptionEngineException Failure(AppErrorCode code) =>
        new(new AppError(code, AppErrorStage.FinalAsr, CanRetry: true));
}
