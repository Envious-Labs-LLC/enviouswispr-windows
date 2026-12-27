using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation;
using EnviousWispr.Services.History;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Transcribe a History entry again: what is written, what never is, and Undo. Ref: #522.</summary>
public sealed class HistoryRetranscriptionTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ew-rerun-").FullName;
    private readonly List<IDisposable> _stores = [];

    public void Dispose()
    {
        foreach (var store in _stores)
        {
            store.Dispose();
        }

        Directory.Delete(_folder, recursive: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACompleteRunReplacesTheTextAndUndoPutsEveryFieldBack(bool sqlite)
    {
        var store = Store(sqlite);
        var before = await Added(store, FileEntry());

        var result = await Service(store).RunAsync(
            before.Id, FinalAsrEngine.Whisper, (_, _, _) => Task.FromResult(Completed("new words")), CancellationToken.None);

        Assert.Equal(HistoryRetranscriptionStatus.Replaced, result.Status);
        var after = await store.GetAsync(before.Id);
        Assert.Equal("new words", after!.Text);
        Assert.Equal(WhisperModelIds.Final + ":cpu", after.EngineId);
        Assert.False(after.WasPolished);
        Assert.Null(after.PolishProviderId);
        Assert.Equal(before.CreatedAt, after.CreatedAt);

        Assert.Equal(HistoryRetranscriptionStatus.Replaced, await Service(store).UndoAsync(result.Undo!));
        Assert.Equal(before, await store.GetAsync(before.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEntryThatChangedOrWentDuringTheRunIsLeftAlone(bool sqlite)
    {
        var store = Store(sqlite);
        var edited = await Added(store, FileEntry());
        var changed = await Service(store).RunAsync(
            edited.Id,
            FinalAsrEngine.Whisper,
            async (_, _, _) =>
            {
                await store.UpdateRepolishedAsync(edited.Id, edited.Text, "polished meanwhile", true, "egone", "eg-1", CancellationToken.None);
                return Completed("new words");
            },
            CancellationToken.None);

        Assert.Equal(HistoryRetranscriptionStatus.Changed, changed.Status);
        Assert.Equal("polished meanwhile", (await store.GetAsync(edited.Id))!.Text);

        var deleted = await Added(store, FileEntry());
        var gone = await Service(store).RunAsync(
            deleted.Id,
            FinalAsrEngine.Whisper,
            async (_, _, _) =>
            {
                await store.DeleteAsync(deleted.Id, CancellationToken.None);
                return Completed("new words");
            },
            CancellationToken.None);

        Assert.Equal(HistoryRetranscriptionStatus.Changed, gone.Status);
        Assert.Null(await store.GetAsync(deleted.Id));
    }

    [Fact]
    public async Task UndoPutsBackThePolishedFileEntrysSubtitleTiming()
    {
        var store = Store(sqlite: true);
        var entry = await Added(store, FileEntry());
        var timings = new TranscriptTimingStore(Path.Combine(_folder, "timings"));
        var timing = TranscriptTimingSidecarBuilder.BuildFromTokenTimings(
            "old words unpolished",
            [Token("old", 0), Token(" words", 100), Token(" unpolished", 200)]);
        Assert.NotNull(timing);
        await timings.SaveAsync(entry.Id, timing);
        var service = new HistoryRetranscriptionService(store, timings, audio: null);

        var result = await service.RunAsync(
            entry.Id, FinalAsrEngine.Whisper, (_, _, _) => Task.FromResult(Completed("new words")), CancellationToken.None);
        Assert.False(timings.HasSidecar(entry.Id));

        Assert.Equal(HistoryRetranscriptionStatus.Replaced, await service.UndoAsync(result.Undo!));
        Assert.NotNull(await timings.LoadAsync(entry.Id, "old words unpolished"));
    }

    [Fact]
    public async Task UndoRefusesAnEntryThatChangedSinceTheRun()
    {
        var store = Store(sqlite: true);
        var entry = await Added(store, FileEntry());
        var result = await Service(store).RunAsync(
            entry.Id, FinalAsrEngine.Whisper, (_, _, _) => Task.FromResult(Completed("new words")), CancellationToken.None);
        await store.UpdateRepolishedAsync(entry.Id, "new words", "polished later", true, "egone", "eg-1", CancellationToken.None);

        Assert.Equal(HistoryRetranscriptionStatus.Changed, await Service(store).UndoAsync(result.Undo!));
        Assert.Equal("polished later", (await store.GetAsync(entry.Id))!.Text);
    }

    [Fact]
    public async Task ARunThatStopsFailsOrCannotLoadWritesNothing()
    {
        var store = Store(sqlite: true);
        var entry = await Added(store, FileEntry());
        (FileTranscriptionResult Result, HistoryRetranscriptionStatus Status)[] ends =
        [
            (Completed("words so far") with { Outcome = FileTranscriptionOutcome.Cancelled }, HistoryRetranscriptionStatus.Stopped),
            (Completed("words so far") with { Outcome = FileTranscriptionOutcome.Failed }, HistoryRetranscriptionStatus.Failed),
            (Completed(string.Empty) with { Outcome = FileTranscriptionOutcome.Empty }, HistoryRetranscriptionStatus.Failed),
            (Completed(string.Empty) with { Outcome = FileTranscriptionOutcome.Failed, UnloadableModel = FinalAsrEngine.Whisper },
                HistoryRetranscriptionStatus.UnloadableModel),
        ];

        foreach (var (end, status) in ends)
        {
            var result = await Service(store).RunAsync(
                entry.Id, FinalAsrEngine.Whisper, (_, _, _) => Task.FromResult(end), CancellationToken.None);

            Assert.Equal(status, result.Status);
            Assert.Null(result.Undo);
            Assert.Equal(entry, await store.GetAsync(entry.Id));
        }

        using var stopped = new CancellationTokenSource();
        var late = await Service(store).RunAsync(
            entry.Id,
            FinalAsrEngine.Whisper,
            (_, _, _) =>
            {
                stopped.Cancel();
                return Task.FromResult(Completed("new words"));
            },
            stopped.Token);
        Assert.Equal(HistoryRetranscriptionStatus.Stopped, late.Status);
        Assert.Equal(entry, await store.GetAsync(entry.Id));
    }

    [Fact]
    public async Task AGoneFileIsSaidAndNothingRuns()
    {
        var store = Store(sqlite: true);
        var entry = await Added(store, FileEntry());
        File.Delete(entry.SourceFilePath!);
        var runs = 0;

        var result = await Service(store).RunAsync(
            entry.Id,
            FinalAsrEngine.Whisper,
            (_, _, _) =>
            {
                runs++;
                return Task.FromResult(Completed("new words"));
            },
            CancellationToken.None);

        Assert.Equal(HistoryRetranscriptionStatus.SourceUnreadable, result.Status);
        Assert.Equal(0, runs);
        Assert.Null(HistoryRetranscriptionService.SourceFor(entry, audio: null));
    }

    [Fact]
    public async Task AFileThatIsNotAudioIsSaidWithItsOwnReasonAndTheEntryStays()
    {
        var store = Store(sqlite: false);
        var entry = await Added(store, FileEntry());

        var result = await Service(store).RunAsync(
            entry.Id,
            FinalAsrEngine.Whisper,
            (_, _, _) => Task.FromResult(new FileTranscriptionResult(
                FileTranscriptionOutcome.Failed,
                string.Empty,
                Pieces: 0,
                TimeSpan.Zero,
                FailureCategory: AppFailureCategory.InvalidData)),
            CancellationToken.None);

        Assert.Equal(HistoryRetranscriptionStatus.SourceUnreadable, result.Status);
        Assert.Equal(AppFailureCategory.InvalidData, result.FailureCategory);
        Assert.Equal(entry, await store.GetAsync(entry.Id));
    }

    [Fact]
    public void MeetingsAndTemporaryCopiesAreNeverOffered()
    {
        var entry = FileEntry();
        Assert.NotNull(HistoryRetranscriptionService.SourceFor(entry, audio: null));
        Assert.Null(HistoryRetranscriptionService.SourceFor(entry with { MeetingId = Guid.NewGuid() }, audio: null));
        Assert.Null(HistoryRetranscriptionService.SourceFor(entry with { ExpiresAt = entry.CreatedAt.AddDays(1) }, audio: null));
    }

    [Theory]
    [InlineData(HistoryRetranscriptionStatus.Failed)]
    [InlineData(HistoryRetranscriptionStatus.Refused)]
    public async Task AnUndoThatCouldNotBeSavedCanBeRepeatedAndPutsEveryFieldBack(HistoryRetranscriptionStatus first)
    {
        var store = Store(sqlite: true);
        var before = await Added(store, FileEntry());
        var service = Service(store);
        var result = await service.RunAsync(
            before.Id, FinalAsrEngine.Whisper, (_, _, _) => Task.FromResult(Completed("new words")), CancellationToken.None);
        var offers = new HistoryUndoOffers();
        offers.Offer(before.Id, result.Undo!);

        var saving = new TaskCompletionSource<HistoryRetranscriptionStatus>();
        var running = offers.UndoAsync(before.Id, _ => saving.Task);
        Assert.Null(await offers.UndoAsync(before.Id, service.UndoAsync));
        saving.SetResult(first);

        Assert.Equal(first, await running);
        Assert.True(offers.Has(before.Id));
        Assert.Equal(HistoryRetranscriptionStatus.Replaced, await offers.UndoAsync(before.Id, service.UndoAsync));
        Assert.Equal(before, await store.GetAsync(before.Id));
        Assert.False(offers.Has(before.Id));
    }

    [Fact]
    public async Task AnUndoOfferGoesWhenTheEntryChangedOrThePersonLeftHistory()
    {
        var id = Guid.NewGuid();
        var undo = new HistoryRetranscriptionUndo(default!, default!, null);
        var offers = new HistoryUndoOffers();
        offers.Offer(id, undo);
        await offers.UndoAsync(id, _ => Task.FromResult(HistoryRetranscriptionStatus.Changed));
        Assert.False(offers.Has(id));

        offers.Offer(id, undo);
        await offers.UndoAsync(id, _ =>
        {
            offers.ForgetAll();
            return Task.FromResult(HistoryRetranscriptionStatus.Failed);
        });
        Assert.False(offers.Has(id));
    }

    [Fact]
    public void ANetworkFileIsOfferedWithoutBeingTouchedAndAMissingLocalOneIsNot()
    {
        // The share does not exist, so any check of the file would say no.
        var onNetwork = FileEntry() with { SourceFilePath = @"\\ew-no-such-host\share\talk.wav" };
        var missing = FileEntry() with { SourceFilePath = Path.Combine(_folder, "gone.wav") };

        Assert.True(HistoryRetranscriptionService.MayOffer(onNetwork, audio: null));
        Assert.False(HistoryRetranscriptionService.MayOffer(onNetwork with { MeetingId = Guid.NewGuid() }, audio: null));
        Assert.False(HistoryRetranscriptionService.MayOffer(missing, audio: null));
        Assert.True(HistoryRetranscriptionService.MayOffer(FileEntry(), audio: null));
    }

    [Fact]
    public void TheRunUsesTheEntrysLanguageOnlyWhenTheModelKnowsIt()
    {
        var hindi = FileEntry() with { LanguageCode = "hi" };

        Assert.Equal("hi", HistoryRetranscriptionService.LanguageFor(hindi, FinalAsrEngine.Whisper));
        Assert.Equal(LanguageCatalog.AutomaticCode, HistoryRetranscriptionService.LanguageFor(hindi, FinalAsrEngine.Parakeet));
        Assert.Equal(LanguageCatalog.AutomaticCode, HistoryRetranscriptionService.LanguageFor(FileEntry(), FinalAsrEngine.Whisper));
        Assert.Equal(
            "This entry is saved as Hindi, which Parakeet doesn't know. If that's right, the new text will be wrong.",
            HistoryRetranscriptionPresentation.LanguageWarning(hindi, FinalAsrEngine.Parakeet));
        Assert.Null(HistoryRetranscriptionPresentation.LanguageWarning(hindi, FinalAsrEngine.Whisper));
    }

    [Fact]
    public void ATranslatedEntryIsHeardAgainInTheLanguageThatWasSpoken()
    {
        var translated = FileEntry() with { LanguageCode = "fr", SpokenLanguageCode = "hi" };
        var spokenUnknown = FileEntry() with { LanguageCode = "fr", SpokenLanguageCode = LanguageCatalog.AutomaticCode };

        Assert.Equal("hi", HistoryRetranscriptionService.LanguageFor(translated, FinalAsrEngine.Whisper));
        Assert.Equal(LanguageCatalog.AutomaticCode, HistoryRetranscriptionService.LanguageFor(spokenUnknown, FinalAsrEngine.Whisper));
        Assert.Equal(
            "This was spoken in Hindi, which Parakeet doesn't know. If that's right, the new text will be wrong.",
            HistoryRetranscriptionPresentation.LanguageWarning(translated, FinalAsrEngine.Parakeet));
        Assert.Null(HistoryRetranscriptionPresentation.LanguageWarning(spokenUnknown, FinalAsrEngine.Parakeet));
    }

    [Fact]
    public void TheMenuListsInstalledModelsAndMarksTheOneThatMadeTheText()
    {
        var rows = HistoryRetranscriptionPresentation.Rows(
            [FinalAsrEngine.Whisper, FinalAsrEngine.Parakeet], ParakeetModelIds.Final + ":cpu:isolated");

        Assert.Equal(["Parakeet (current)", SpeechModels.Whisper.Name], rows.Select(row => row.Label));
        Assert.Equal(FinalAsrEngine.CohereSmall, HistoryRetranscriptionPresentation.EngineOf("cohere-transcribe-small:cuda"));
        Assert.Null(HistoryRetranscriptionPresentation.EngineOf("file-transcription"));
    }

    [Theory]
    [InlineData(true, null, "Transcribed again with Whisper.")]
    [InlineData(true, "Some sections could not be polished and keep their original wording.",
        "Transcribed again with Whisper. Some sections could not be polished and keep their original wording.")]
    [InlineData(false, "AI Polish could not run, so your original transcript was kept.",
        "Transcribed again with Whisper. AI Polish didn't run, so the new text is unpolished.")]
    public async Task TheDoneLineSaysHowMuchAiPolishDid(bool wasPolished, string? reason, string line)
    {
        var store = Store(sqlite: true);
        var entry = await Added(store, FileEntry());

        var result = await Service(store).RunAsync(
            entry.Id,
            FinalAsrEngine.Whisper,
            (_, _, _) => Task.FromResult(Completed("new words") with { WasPolished = wasPolished, PolishFallbackReason = reason }),
            CancellationToken.None);

        Assert.Equal(line, HistoryRetranscriptionPresentation.DoneLine("Whisper", result.WasPolished, result.PolishReason));
    }

    private IHistoryStore Store(bool sqlite)
    {
        IHistoryStore store = sqlite
            ? new SqliteHistoryStore(Path.Combine(_folder, "history.db"))
            : new JsonHistoryStore(Path.Combine(_folder, "history.json"));
        _stores.Add((IDisposable)store);
        return store;
    }

    private static HistoryRetranscriptionService Service(IHistoryStore store) => new(store, timings: null, audio: null);

    private DictationHistoryEntry FileEntry()
    {
        var file = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".wav");
        File.WriteAllBytes(file, [1, 2, 3]);
        return DictationHistoryEntry.Create(
            DateTimeOffset.UtcNow,
            "old words",
            ParakeetModelIds.Final + ":cpu",
            wasPolished: true,
            wasDelivered: true,
            originalText: "old words unpolished",
            polishProviderId: "egone",
            polishModelId: "eg-1",
            sourceFilePath: file);
    }

    private static async Task<DictationHistoryEntry> Added(IHistoryStore store, DictationHistoryEntry entry)
    {
        Assert.True((await store.AddAsync(entry, retentionDays: 30, DateTimeOffset.UtcNow)).Succeeded);
        return (await store.GetAsync(entry.Id))!;
    }

    private static TranscriptTokenTiming Token(string text, int startMs) =>
        new(text, TimeSpan.FromMilliseconds(startMs), TimeSpan.FromMilliseconds(startMs + 100));

    private static FileTranscriptionResult Completed(string text) =>
        new(FileTranscriptionOutcome.Completed, text, Pieces: 1, TimeSpan.FromSeconds(1), EngineId: WhisperModelIds.Final + ":cpu");
}
