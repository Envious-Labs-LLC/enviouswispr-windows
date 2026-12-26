using EnviousWispr.Core.Settings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// Two changes made at the same time both survive.
/// </summary>
/// <remarks>
/// THE DEFECT ONLY EXISTS WHILE TWO SAVES OVERLAP, which is why it lived so long: every test drove
/// one call at a time and every one of them passed. The store here can be held open in the middle of
/// a save, which is the only way to put two writers in the same moment on purpose.
/// </remarks>
public sealed class SerialSettingsWriterTests
{
    [Fact]
    public async Task TwoOverlappingChangesBothSurvive()
    {
        var store = new BlockingStore();
        using var writer = new SerialSettingsWriter(store, AppSettings.Default);

        // The first change is caught mid-save and held there.
        var first = writer.UpdateAsync(current => current with { LaunchCount = 7 });
        await store.SaveStarted.Task.ConfigureAwait(true);

        // The second arrives while the first is still inside the store.
        var second = writer.UpdateAsync(current => current with { HasCompletedOnboarding = true });

        store.LetSavesFinish();
        Assert.Null(await first.ConfigureAwait(true));
        Assert.Null(await second.ConfigureAwait(true));

        // BOTH, WHICH IS THE WHOLE POINT. Before the gate, the second wrote a record built from
        // settings that did not have LaunchCount 7 in them, and the count vanished.
        Assert.Equal(7, writer.Current.LaunchCount);
        Assert.True(writer.Current.HasCompletedOnboarding);
        Assert.Equal(7, store.LastSaved!.LaunchCount);
        Assert.True(store.LastSaved.HasCompletedOnboarding);
    }

    [Fact]
    public async Task AChangeOfProviderIsSavedWithTheModelLeftBehind()
    {
        var store = new BlockingStore();
        store.LetSavesFinish();
        var before = AppSettings.Default with
        {
            Preferences = AppSettings.Default.Preferences with { Polish = new(PolishProvider.OpenAI, "gpt-6-luna") },
        };
        using var writer = new SerialSettingsWriter(store, before);

        Assert.Null(await writer.UpdateAsync(current => current with
        {
            Preferences = current.Preferences with { Polish = new(PolishProvider.Gemini, "gemini-3.6-flash") },
        }).ConfigureAwait(true));

        var saved = store.LastSaved!.Preferences.Polish;
        Assert.Equal(("gpt-6-luna", "gemini-3.6-flash"), (saved.OpenAiModelId, saved.GeminiModelId));
    }

    [Fact]
    public async Task TwoOverlappingWordChangesBothSurvive()
    {
        // THE SHAPE THAT ACTUALLY HAPPENS. Two edits to the same list, each deriving its new list
        // from what is stored - which is the whole reason the list is built inside the gate rather
        // than handed to it. Built outside, the second would replace a list that never had the
        // first word in it.
        var store = new BlockingStore();
        using var writer = new SerialSettingsWriter(store, AppSettings.Default);

        var first = writer.UpdateAsync(current => current with
        {
            UserData = new ReusableUserData(
                [.. current.UserData.CustomWords, new CustomWordEntry("envy wisper", "EnviousWispr")],
                current.UserData.Snippets),
        });
        await store.SaveStarted.Task.ConfigureAwait(true);

        var second = writer.UpdateAsync(current => current with
        {
            UserData = new ReusableUserData(
                [.. current.UserData.CustomWords, new CustomWordEntry("git hub", "GitHub")],
                current.UserData.Snippets),
        });

        store.LetSavesFinish();
        Assert.Null(await first.ConfigureAwait(true));
        Assert.Null(await second.ConfigureAwait(true));

        var words = writer.Current.UserData.CustomWords.Select(word => word.SpokenForm).ToArray();
        Assert.Contains("envy wisper", words);
        Assert.Contains("git hub", words);
    }

    [Fact]
    public async Task AWordChangeAndASnippetChangeDoNotEraseEachOther()
    {
        // THE HALF EACH ONE WAS NOT TOUCHING WAS THE HALF THAT DISAPPEARED. A word save read the
        // snippets from a snapshot taken before it waited, and put the old ones back.
        var store = new BlockingStore();
        using var writer = new SerialSettingsWriter(store, AppSettings.Default);

        var word = writer.UpdateAsync(current => current with
        {
            UserData = new ReusableUserData(
                [.. current.UserData.CustomWords, new CustomWordEntry("one", "1")],
                current.UserData.Snippets),
        });
        await store.SaveStarted.Task.ConfigureAwait(true);

        var snippet = writer.UpdateAsync(current => current with
        {
            UserData = new ReusableUserData(
                current.UserData.CustomWords,
                [.. current.UserData.Snippets, new SnippetEntry("sign off", "Thanks, Saurabh")]),
        });

        store.LetSavesFinish();
        Assert.Null(await word.ConfigureAwait(true));
        Assert.Null(await snippet.ConfigureAwait(true));

        Assert.Single(writer.Current.UserData.CustomWords);
        Assert.Single(writer.Current.UserData.Snippets);
    }

    [Fact]
    public async Task AnImportThatOverlapsAWordEditKeepsBothAndCountsWhatItReallyAdded()
    {
        // THE CASE THAT LOST DATA. An import decided what to add by reading the words, then saved a
        // list built from that reading - so a word added while it waited was written back out of
        // existence, and the count described a list nobody ever had.
        var store = new BlockingStore();
        using var writer = new SerialSettingsWriter(store, AppSettings.Default);

        var edit = writer.UpdateAsync(current => current with
        {
            UserData = new ReusableUserData(
                [.. current.UserData.CustomWords, new CustomWordEntry("typed by hand", "Typed")],
                current.UserData.Snippets),
        });
        await store.SaveStarted.Task.ConfigureAwait(true);

        var import = writer.UpdateAsync<int>(current =>
        {
            var plan = CustomWordImport.Read("imported\tImported", current.UserData.CustomWords);
            return (
                current with
                {
                    UserData = new ReusableUserData(
                        [.. current.UserData.CustomWords, .. plan.Additions],
                        current.UserData.Snippets),
                },
                plan.Additions.Count);
        });

        store.LetSavesFinish();
        Assert.Null(await edit.ConfigureAwait(true));
        var outcome = await import.ConfigureAwait(true);
        Assert.Null(outcome.Failure);

        var words = writer.Current.UserData.CustomWords.Select(word => word.SpokenForm).ToArray();
        Assert.Contains("typed by hand", words);
        Assert.Contains("imported", words);
        Assert.Equal(1, outcome.Value);
    }

    [Fact]
    public async Task DrainWaitsForASaveThatIsStillRunning()
    {
        // ABANDONING THE WRITER LETS THE PROCESS END MID-WRITE, which is how a choice somebody just
        // made disappears on the way out.
        var store = new BlockingStore();
        var writer = new SerialSettingsWriter(store, AppSettings.Default);

        var save = writer.UpdateAsync(current => current with { LaunchCount = 4 });
        await store.SaveStarted.Task.ConfigureAwait(true);

        var drain = writer.DrainAsync();
        Assert.False(drain.IsCompleted);

        store.LetSavesFinish();
        Assert.Null(await save.ConfigureAwait(true));
        await drain.ConfigureAwait(true);
        Assert.Equal(4, writer.Current.LaunchCount);
    }

    [Fact]
    public async Task AWriteQueuedBeforeTheDrainStillFinishes()
    {
        // THE RACE THIS ARRANGEMENT EXISTS FOR. A save already queued behind another one must not
        // wake up to a disposed semaphore just because exit began while it waited.
        var store = new BlockingStore();
        var writer = new SerialSettingsWriter(store, AppSettings.Default);

        var first = writer.UpdateAsync(current => current with { LaunchCount = 1 });
        await store.SaveStarted.Task.ConfigureAwait(true);
        var queued = writer.UpdateAsync(current => current with { HasCompletedOnboarding = true });

        var drain = writer.DrainAsync();
        store.LetSavesFinish();

        Assert.Null(await first.ConfigureAwait(true));
        Assert.Null(await queued.ConfigureAwait(true));
        await drain.ConfigureAwait(true);
        Assert.Equal(1, writer.Current.LaunchCount);
        Assert.True(writer.Current.HasCompletedOnboarding);
    }

    [Fact]
    public async Task AWriteAttemptedAfterTheDrainIsRefusedRatherThanCrashing()
    {
        var store = new BlockingStore();
        var writer = new SerialSettingsWriter(store, AppSettings.Default);
        store.LetSavesFinish();
        await writer.DrainAsync().ConfigureAwait(true);

        var outcome = await writer.UpdateAsync(current => current with { LaunchCount = 9 })
            .ConfigureAwait(true);

        // REFUSED, NOT THROWN. A click that lands as the app is closing should do nothing, not take
        // the app down on its way out.
        Assert.IsType<ObjectDisposedException>(outcome);
        Assert.Equal(AppSettings.Default.LaunchCount, writer.Current.LaunchCount);
    }

    [Fact]
    public async Task TwoDrainsAreSafe()
    {
        // EXIT CAN REACH THE DRAIN MORE THAN ONCE, and a second one must not dispose a semaphore the
        // first is still using.
        var store = new BlockingStore();
        var writer = new SerialSettingsWriter(store, AppSettings.Default);
        store.LetSavesFinish();

        await Task.WhenAll(writer.DrainAsync(), writer.DrainAsync()).ConfigureAwait(true);
        writer.Dispose();
    }

    [Fact]
    public async Task DisposingUnderAWriteDoesNotStrandADrain()
    {
        // THE DEADLOCK. Disposing while a write held the gate made that write's release throw before
        // it could leave, so the active count never reached zero and a drain waiting on it waited
        // for ever - an app that will not close.
        var store = new BlockingStore();
        var writer = new SerialSettingsWriter(store, AppSettings.Default);

        var save = writer.UpdateAsync(current => current with { LaunchCount = 2 });
        await store.SaveStarted.Task.ConfigureAwait(true);

        var drain = writer.DrainAsync();
        writer.Dispose();
        store.LetSavesFinish();

        Assert.Null(await save.ConfigureAwait(true));
        await drain.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
    }

    [Fact]
    public async Task DisposingFirstDoesNotLetTheDrainReturnEarly()
    {
        // THE ORDER MY OTHER TEST DID NOT COVER, AND IT IS THE ONE THAT WAS BROKEN. Dispose closing
        // the writer first meant the drain had nothing to wait on and returned at once - which reads
        // as a clean shutdown while a save is still running, and is exactly the outcome the drain
        // exists to prevent.
        var store = new BlockingStore();
        var writer = new SerialSettingsWriter(store, AppSettings.Default);

        var save = writer.UpdateAsync(current => current with { LaunchCount = 5 });
        await store.SaveStarted.Task.ConfigureAwait(true);

        writer.Dispose();
        var drain = writer.DrainAsync();
        Assert.False(drain.IsCompleted, "The drain returned while a save was still running.");

        store.LetSavesFinish();
        Assert.Null(await save.ConfigureAwait(true));
        await drain.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Assert.Equal(5, writer.Current.LaunchCount);
    }

    [Fact]
    public async Task CancellationWhileWaitingIsCancellationNotAStorageFailure()
    {
        // THE SAME CANCELLATION MEANT TWO THINGS depending on when it arrived: thrown if it landed
        // during the save, reported as "storage is unavailable" if it landed while queueing.
        var store = new BlockingStore();
        using var writer = new SerialSettingsWriter(store, AppSettings.Default);
        using var cancellation = new CancellationTokenSource();

        var blocking = writer.UpdateAsync(current => current with { LaunchCount = 1 });
        await store.SaveStarted.Task.ConfigureAwait(true);

        var queued = writer.UpdateAsync(
            current => current with { LaunchCount = 2 }, cancellation.Token);
        await cancellation.CancelAsync().ConfigureAwait(true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued).ConfigureAwait(true);

        store.LetSavesFinish();
        Assert.Null(await blocking.ConfigureAwait(true));

        // AND THE CANCELLED ONE STILL LEFT, or the next drain would wait for a writer that is gone.
        await writer.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
    }

    [Fact]
    public async Task AFailedSaveLeavesTheStoredValueAlone()
    {
        var store = new BlockingStore { FailNext = new IOException("the disk said no") };
        using var writer = new SerialSettingsWriter(store, AppSettings.Default);
        store.LetSavesFinish();

        var failure = await writer.UpdateAsync(current => current with { LaunchCount = 3 })
            .ConfigureAwait(true);

        Assert.IsType<IOException>(failure);
        // NOT ADVANCED, so the next change still derives from what is really on disk rather than
        // from something that was never written.
        Assert.Equal(AppSettings.Default.LaunchCount, writer.Current.LaunchCount);
    }

    [Fact]
    public async Task AnUnexpectedFailureIsNotSwallowed()
    {
        var store = new BlockingStore { FailNext = new InvalidOperationException("something else") };
        using var writer = new SerialSettingsWriter(store, AppSettings.Default);
        store.LetSavesFinish();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => writer.UpdateAsync(current => current with { LaunchCount = 3 })).ConfigureAwait(true);
    }

    private sealed class BlockingStore : ISettingsStore
    {
        private readonly TaskCompletionSource _release = new();

        public TaskCompletionSource SaveStarted { get; } = new();

        public AppSettings? LastSaved { get; private set; }

        public Exception? FailNext { get; set; }

        public void LetSavesFinish() => _release.TrySetResult();

        public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            SaveStarted.TrySetResult();
            await _release.Task.ConfigureAwait(false);
            if (FailNext is { } failure)
            {
                FailNext = null;
                throw failure;
            }

            LastSaved = settings;
        }

        public Task<SettingsLoadResult> LoadAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<SettingsResetResult> ResetAsync(
            AppSettings replacement,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
