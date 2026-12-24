using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A speech model for one file: which engine runs it, when it leaves memory, and what the page says. Ref: #522.</summary>
public sealed class FileSpeechModelTests
{
    [Fact]
    public async Task TheDictationModelBorrowsDictationsEngineAndNeverDisposesIt()
    {
        var everyday = new Engine("everyday");
        var starts = 0;

        foreach (FinalAsrEngine? chosen in new FinalAsrEngine?[] { null, FinalAsrEngine.Parakeet })
        {
            await using (var run = await Acquire(chosen, FinalAsrEngine.Parakeet, everyday, () => { starts++; return null; }))
            {
                Assert.Same(everyday, run!.Current);
                Assert.False(run.IsOneTime);
            }
        }

        Assert.Equal(0, starts);
        Assert.Equal(0, everyday.Disposals);
    }

    [Fact]
    public async Task AnotherModelRunsInItsOwnEngineWhichIsDisposedOnEveryWayOut()
    {
        foreach (var exit in new Exception?[] { null, new InvalidOperationException(), new OperationCanceledException() })
        {
            var everyday = new Engine("everyday");
            var second = new Engine("second");

            var thrown = await Record.ExceptionAsync(async () =>
            {
                await using var run = await Acquire(FinalAsrEngine.Whisper, FinalAsrEngine.Parakeet, everyday, () => second);
                Assert.Same(second, run!.Current);
                Assert.True(run.IsOneTime);
                if (exit is not null)
                {
                    throw exit;
                }
            });

            Assert.Same(exit, thrown);
            Assert.Equal(1, second.Disposals);
            Assert.Equal(0, everyday.Disposals);
        }
    }

    [Fact]
    public async Task ARunThatMayNotBorrowStartsItsOwnEvenForTheDictationModel()
    {
        var everyday = new Engine("everyday");
        var second = new Engine("second");

        await using (var run = await Acquire(FinalAsrEngine.Parakeet, borrowable: null, everyday, () => second))
        {
            Assert.Same(second, run!.Current);
        }

        Assert.Equal(1, second.Disposals);
    }

    [Fact]
    public async Task WithNothingToRunThereIsNoEngine()
    {
        Assert.Null(await Acquire(FinalAsrEngine.CohereLarge, FinalAsrEngine.Parakeet, new Engine("everyday"), () => null));
        Assert.Null(await Acquire(null, borrowable: null, everyday: null, () => null));
    }

    [Fact]
    public void OnlyInstalledModelsAreListedAndOneModelIsNoChoice()
    {
        var two = Build([FinalAsrEngine.Whisper, FinalAsrEngine.Parakeet]);

        Assert.True(two.IsOffered);
        Assert.Equal(
            SpeechModels.All.Select(model => model.Engine).Where(engine => engine is FinalAsrEngine.Parakeet or FinalAsrEngine.Whisper),
            two.Rows.Select(row => row.Engine));
        Assert.Equal("Same as dictation: Parakeet", two.CardDetail);
        Assert.False(Build([FinalAsrEngine.Parakeet]).IsOffered);
    }

    [Fact]
    public void AChoiceIsNamedAndOneThatLeftThisPcIsDropped()
    {
        var chosen = Build([FinalAsrEngine.Parakeet, FinalAsrEngine.Whisper], FinalAsrEngine.Whisper);
        var removed = Build([FinalAsrEngine.Parakeet, FinalAsrEngine.CohereSmall], FinalAsrEngine.Whisper);
        var dictations = Build([FinalAsrEngine.Parakeet, FinalAsrEngine.Whisper], FinalAsrEngine.Parakeet);

        Assert.Equal(FinalAsrEngine.Whisper, chosen.Chosen);
        Assert.Equal("Whisper. Only for this file. Dictation keeps Parakeet.", chosen.CardDetail);
        Assert.Equal(FinalAsrEngine.Whisper, Assert.Single(chosen.Rows, row => row.IsSelected).Engine);
        Assert.Null(removed.Chosen);
        Assert.Null(dictations.Chosen);
    }

    [Fact]
    public void AModelThatDoesNotKnowTheLanguageSaysSoAndCanStillBePicked()
    {
        var hindi = Build([FinalAsrEngine.Parakeet, FinalAsrEngine.Whisper], FinalAsrEngine.Parakeet, "hi", FinalAsrEngine.Whisper);

        Assert.Equal("Doesn't know Hindi. Uses Automatic.", hindi.Rows.Single(row => row.Engine == FinalAsrEngine.Parakeet).Note);
        Assert.Null(hindi.Rows.Single(row => row.Engine == FinalAsrEngine.Whisper).Note);
        Assert.Equal(FinalAsrEngine.Parakeet, hindi.Chosen);
    }

    [Fact]
    public async Task AnEngineThatFailsToCloseDoesNotTakeAFinishedRunAway()
    {
        var second = new Engine("second") { CloseThrows = true };
        Exception? told = null;
        string? words = null;

        await using (var run = await FileRunEngine.AcquireAsync(
            FinalAsrEngine.Whisper,
            FinalAsrEngine.Parakeet,
            () => null,
            (_, _) => Task.FromResult<Engine?>(second),
            CancellationToken.None,
            exception => told = exception))
        {
            words = run!.Current!.EngineId;
        }

        Assert.Equal("second", words);
        Assert.IsType<InvalidOperationException>(told);
    }

    [Fact]
    public void TheModelStandingInIsTheOneNamedAndSelected()
    {
        var running = FileSpeechModelPresentation.RunningModel(
            FinalAsrEngine.CohereSmall, setIsInstalled: false, FinalAsrEngine.Parakeet);
        var page = FileSpeechModelPresentation.Build(
            [FinalAsrEngine.Parakeet, FinalAsrEngine.Whisper], running, null, LanguageCatalog.AutomaticCode);

        Assert.Equal("Same as dictation: Parakeet", page.CardDetail);
        Assert.Equal(FinalAsrEngine.Parakeet, Assert.Single(page.Rows, row => row.IsSelected).Engine);
        Assert.Equal(
            FinalAsrEngine.Whisper,
            FileSpeechModelPresentation.RunningModel(FinalAsrEngine.Whisper, setIsInstalled: true, FinalAsrEngine.Parakeet));
        Assert.Equal(
            FinalAsrEngine.CohereSmall,
            FileSpeechModelPresentation.RunningModel(FinalAsrEngine.CohereSmall, setIsInstalled: false, ready: null));
    }

    private static FileSpeechModelPresentation Build(
        FinalAsrEngine[] installed,
        FinalAsrEngine? chosen = null,
        string language = LanguageCatalog.AutomaticCode,
        FinalAsrEngine dictation = FinalAsrEngine.Parakeet) =>
        FileSpeechModelPresentation.Build(installed, dictation, chosen, language);

    private static Task<FileRunEngine?> Acquire(
        FinalAsrEngine? chosen,
        FinalAsrEngine? borrowable,
        Engine? everyday,
        Func<Engine?> start) =>
        FileRunEngine.AcquireAsync(
            chosen,
            borrowable,
            () => everyday,
            (_, _) => Task.FromResult(start()),
            CancellationToken.None);

    private sealed class Engine(string id) : ITranscriptionEngine, IAsyncDisposable
    {
        public string EngineId => id;

        public int Disposals { get; private set; }

        public bool CloseThrows { get; init; }

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return CloseThrows ? throw new InvalidOperationException() : ValueTask.CompletedTask;
        }
    }
}
