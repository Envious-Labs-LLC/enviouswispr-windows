using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.LLM.EgM;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Services.Meetings;

namespace EnviousWispr.Architecture.Tests;

public sealed class EgMPipelineWiringTests
{
    [Theory]
    [InlineData(EgMModelCatalog.ModelId)]
    [InlineData("EG-M")]
    [InlineData(null)]
    public void DestinationForEgMIsAlwaysLocalWithKeyEgM(string? modelId)
    {
        var destination = MeetingSummaryProviderFactory.Destination(
            new MeetingPreferences(PolishProvider.EgM, modelId),
            AppSettings.Default.Preferences.Polish);

        Assert.NotNull(destination);
        Assert.Equal("eg-m", destination!.Key);
        Assert.True(destination.OnThisPc);
        Assert.True(MeetingSummaryProviderFactory.IsSupportedSummaryProvider(PolishProvider.EgM, modelId));
        Assert.False(MeetingSummaryProviderFactory.IsSupportedSummaryProvider(PolishProvider.EgOne, "eg-1"));
        Assert.False(MeetingSummaryProviderFactory.IsSupportedSummaryProvider(PolishProvider.S1Mini, "s1-mini"));
    }

    [Fact]
    public void FactoryCreateEnforcesRamGateReadinessChecksAndBackwardsCompatibility()
    {
        using var fixture = new EgMFileFixture();
        var prefs = new MeetingPreferences(PolishProvider.EgM, EgMModelCatalog.ModelId);
        var keys = new EmptyApiKeyStore();

        // Backwards-compatible 7-argument signature compiles and fails cleanly when EG-M paths are absent.
        Assert.Null(MeetingSummaryProviderFactory.Create(prefs, OpenAiAuthMode.ApiKey, keys));

        // 1. RAM < 16 GB -> EgMMemoryTooLow even when server and model files exist.
        var lowRamProvider = MeetingSummaryProviderFactory.Create(
            prefs,
            OpenAiAuthMode.ApiKey,
            keys,
            out var lowRamReason,
            installedRamGb: 15.9,
            resolveEgMServerExecutable: () => fixture.ServerExe,
            resolveEgMModelFiles: () => new EgMModelFiles(fixture.ModelEntry, fixture.LoraFile));
        Assert.Null(lowRamProvider);
        Assert.Equal(MeetingSummaryFailureReason.EgMMemoryTooLow, lowRamReason);

        // 2. RAM >= 16 GB + missing server executable -> EgMNotInstalled.
        var missingServerProvider = MeetingSummaryProviderFactory.Create(
            prefs,
            OpenAiAuthMode.ApiKey,
            keys,
            out var missingServerReason,
            installedRamGb: 16.0,
            resolveEgMServerExecutable: () => Path.Combine(fixture.Root, "missing-llama-server.exe"),
            resolveEgMModelFiles: () => new EgMModelFiles(fixture.ModelEntry, fixture.LoraFile));
        Assert.Null(missingServerProvider);
        Assert.Equal(MeetingSummaryFailureReason.EgMNotInstalled, missingServerReason);

        // 3. RAM >= 16 GB + missing/null model files -> EgMNotInstalled.
        var missingFilesProvider = MeetingSummaryProviderFactory.Create(
            prefs,
            OpenAiAuthMode.ApiKey,
            keys,
            out var missingFilesReason,
            installedRamGb: 32.0,
            resolveEgMServerExecutable: () => fixture.ServerExe,
            resolveEgMModelFiles: () => null);
        Assert.Null(missingFilesProvider);
        Assert.Equal(MeetingSummaryFailureReason.EgMNotInstalled, missingFilesReason);

        // 3b. RAM >= 16 GB + missing LoRA file -> EgMNotInstalled.
        var missingLoraProvider = MeetingSummaryProviderFactory.Create(
            prefs,
            OpenAiAuthMode.ApiKey,
            keys,
            out var missingLoraReason,
            installedRamGb: 32.0,
            resolveEgMServerExecutable: () => fixture.ServerExe,
            resolveEgMModelFiles: () => new EgMModelFiles(fixture.ModelEntry, Path.Combine(fixture.Root, "missing-lora.gguf")));
        Assert.Null(missingLoraProvider);
        Assert.Equal(MeetingSummaryFailureReason.EgMNotInstalled, missingLoraReason);

        // 4. RAM >= 16 GB + ready files -> returns configured IEgMSummaryProvider.
        var readyProvider = MeetingSummaryProviderFactory.Create(
            prefs,
            OpenAiAuthMode.ApiKey,
            keys,
            out var readyReason,
            installedRamGb: 16.0,
            resolveEgMServerExecutable: () => fixture.ServerExe,
            resolveEgMModelFiles: () => new EgMModelFiles(fixture.ModelEntry, fixture.LoraFile));
        Assert.Equal(MeetingSummaryFailureReason.None, readyReason);
        var egmProvider = Assert.IsAssignableFrom<IEgMSummaryProvider>(readyProvider);
        Assert.Equal(EgMModelCatalog.ModelId, egmProvider.ProviderId);
    }

    [Fact]
    public async Task FactoryCreateWithSharedRuntimeDoesNotDisposeRuntimeWhenProviderDisposes()
    {
        using var fixture = new EgMFileFixture();
        var prefs = new MeetingPreferences(PolishProvider.EgM, EgMModelCatalog.ModelId);
        var keys = new EmptyApiKeyStore();
        var runtime = new FakeServerRuntime(EgMStartFailure.ModelMissing);

        var provider = MeetingSummaryProviderFactory.Create(
            prefs,
            OpenAiAuthMode.ApiKey,
            keys,
            out var failureReason,
            installedRamGb: 32.0,
            resolveEgMServerExecutable: () => fixture.ServerExe,
            resolveEgMModelFiles: () => new EgMModelFiles(fixture.ModelEntry, fixture.LoraFile),
            egMServerRuntime: runtime);

        Assert.Equal(MeetingSummaryFailureReason.None, failureReason);
        var egm = Assert.IsAssignableFrom<IEgMSummaryProvider>(provider);

        await egm.DisposeAsync();
        Assert.False(runtime.Disposed);

        await runtime.DisposeAsync();
        Assert.True(runtime.Disposed);
    }

    [Fact]
    public async Task EgMSummaryProviderMapsRequestExecutesRecipePreservesTitleLockAndMapsRuntimeFailures()
    {
        using var fixture = new EgMFileFixture();
        var options = new EgMServerOptions(fixture.ServerExe, fixture.ModelEntry, fixture.LoraFile);
        var runtime = new FakeServerRuntime(EgMStartFailure.ModelMissing);
        await using var provider = new EgMSummaryProvider(runtime, options);

        var transport = new StubTransport((_, userMessage, _) =>
        {
            Assert.Contains("Call with (the other party on this phone call): Priya Nair", userMessage, StringComparison.Ordinal);
            Assert.Contains("Jordan Lee", userMessage, StringComparison.Ordinal);
            Assert.Contains("EnviousWispr", userMessage, StringComparison.Ordinal);
            Assert.Contains("Confirm staging budget", userMessage, StringComparison.Ordinal);
            Assert.Contains("German", userMessage, StringComparison.Ordinal);
            return Task.FromResult(new PromptCompletionResult(
                PromptCompletionStatus.Succeeded,
                "Title: Budget Sync\nSubtitle: Budget confirmed for staging.\n\n## Overview\nConfirmed staging budget."));
        });

        var unlockedRequest = new EgMSummaryRequest(
            Transcript: "[00:00] You: Confirm staging budget with Priya.\n[00:05] Speaker 2: Agreed.",
            Notes: "Check EnviousWispr budget",
            CreatedAtUtc: new DateTimeOffset(2027, 1, 2, 10, 30, 0, TimeSpan.Zero),
            CallWithLine: "Call with: Priya Nair",
            UserName: "Jordan Lee",
            UserContext: "Staff Engineer",
            SpeakerNames: new Dictionary<int, string> { [-1] = "Jordan Lee", [2] = "Priya Nair" },
            CustomVocabularyHint: "EnviousWispr",
            LanguageCode: "de",
            HasUserTypedTitle: false);

        var unlocked = await ((IEgMSummaryProvider)provider).SummarizeAsync(unlockedRequest, transport);
        Assert.True(unlocked.Succeeded);
        var parsedUnlocked = MeetingSummaryAnswer.Parse(unlocked.Content!);
        Assert.Equal("Budget Sync", parsedUnlocked.Title);
        Assert.Equal("Budget confirmed for staging.", parsedUnlocked.Subtitle);
        Assert.Equal("## Overview\nConfirmed staging budget.", parsedUnlocked.Summary);

        var locked = await ((IEgMSummaryProvider)provider).SummarizeAsync(
            unlockedRequest with { HasUserTypedTitle = true },
            transport);
        Assert.True(locked.Succeeded);
        var parsedLocked = MeetingSummaryAnswer.Parse(locked.Content!);
        Assert.Null(parsedLocked.Title);
        Assert.Equal("Budget confirmed for staging.", parsedLocked.Subtitle);

        // Cancellation returns Cancelled accurately.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = await ((IEgMSummaryProvider)provider).SummarizeAsync(unlockedRequest, transport, cts.Token);
        Assert.Equal(PromptCompletionStatus.Cancelled, cancelled.Status);
        Assert.Equal(AppErrorCode.Cancelled, cancelled.Error?.Code);

        // Missing model at borrow time maps cleanly to ModelPackUnavailable.
        var unavailable = await ((IEgMSummaryProvider)provider).SummarizeAsync(unlockedRequest, callTransport: null);
        Assert.Equal(PromptCompletionStatus.Unavailable, unavailable.Status);
        Assert.Equal(AppErrorCode.ModelPackUnavailable, unavailable.Error?.Code);
    }

    [Fact]
    public async Task MeetingSummaryServiceWiresEgMRequestFieldsSerializesTurnsAndProtectsTitleAndSummary()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new MeetingStore(directory);
            var createdAt = new DateTimeOffset(2027, 1, 1, 15, 0, 0, TimeSpan.Zero);
            var titledId = Guid.NewGuid();
            var detectedId = Guid.NewGuid();

            var titledRecord = MeetingRecord.CreateNew(
                titledId,
                Guid.NewGuid(),
                createdAt,
                FinalAsrEngine.Parakeet,
                title: "Founder Named Meeting",
                hasCustomTitle: true) with
            {
                State = MeetingLifecycleState.Ready,
                TranscriptText = "[00:00] You: Wir treffen uns morgen früh im Büro und besprechen das Projekt.",
                CallParties = [new MeetingCallParty("Priya Nair", null)],
                SpeakerNames = new Dictionary<int, string> { [-1] = "Saurabh", [1] = "Priya Nair" },
            };
            var detectedRecord = MeetingRecord.CreateNew(
                detectedId,
                Guid.NewGuid(),
                createdAt.AddMinutes(1),
                FinalAsrEngine.Parakeet) with
            {
                State = MeetingLifecycleState.Ready,
                Title = "Zoom call",
                HasCustomTitle = false,
                TranscriptText = "[00:00] You: Let us ship the release build on Tuesday afternoon.",
            };
            await store.SaveRecordAsync(titledRecord);
            await store.SaveRecordAsync(detectedRecord);
            await store.SaveNotesAsync(titledId, "Follow up on EG-M.");
            await store.SaveSummaryAsync(titledId, "Existing saved summary");

            var stub = new RecordingEgMSummaryProvider();
            var holdFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var enteredFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stub.OnSummarize = async (req, ct) =>
            {
                if (req.HasUserTypedTitle)
                {
                    enteredFirst.TrySetResult();
                    await holdFirst.Task.WaitAsync(ct);
                }

                return new PromptCompletionResult(
                    PromptCompletionStatus.Succeeded,
                    "Title: Model Proposed Title\nSubtitle: Key items covered.\n\n## Overview\nSummary text.");
            };

            var prefs = new MeetingPreferences(
                PolishProvider.EgM,
                EgMModelCatalog.ModelId,
                SummaryUserName: "Saurabh",
                SummaryUserContext: "Founder");
            var service = new MeetingSummaryService(
                store,
                () => prefs,
                _ => stub,
                async (id, suggestedTitle, _, _, ct) =>
                {
                    if (!string.IsNullOrWhiteSpace(suggestedTitle))
                    {
                        await store.UpdateAsync(id, r => r with { Title = suggestedTitle }, ct);
                    }
                },
                getCustomWords: () =>
                [
                    new CustomWordEntry(["envious wispr"], "EnviousWispr", category: WordCategory.Brand),
                    new CustomWordEntry(["plain"], "plain", category: WordCategory.General, origin: CustomWordOrigin.Builtin),
                ]);

            var secondWaitReports = new ProgressCollector();
            var firstTask = service.GenerateSummaryAsync(titledId);
            await enteredFirst.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var secondTask = service.GenerateSummaryAsync(detectedId, secondWaitReports);
            Assert.Equal([true], secondWaitReports.Values);

            holdFirst.SetResult();
            var firstOutcome = await firstTask.WaitAsync(TimeSpan.FromSeconds(10));
            var secondOutcome = await secondTask.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal([true, false], secondWaitReports.Values);
            Assert.Equal(1, stub.MaxConcurrent);
            Assert.True(firstOutcome.Succeeded);
            Assert.True(firstOutcome.RequiresCompareConfirmation);
            Assert.Null(firstOutcome.SuggestedTitle);
            Assert.Equal("Founder Named Meeting", (await store.TryGetAsync(titledId))!.Title);
            Assert.Equal("Existing saved summary", await store.LoadSummaryAsync(titledId));

            var capturedTitled = stub.Requests[0];
            Assert.Equal(createdAt, capturedTitled.CreatedAtUtc);
            Assert.Equal("Follow up on EG-M.", capturedTitled.Notes);
            Assert.Equal("Call with: Priya Nair", capturedTitled.CallWithLine);
            Assert.Equal("Saurabh", capturedTitled.UserName);
            Assert.Equal("Founder", capturedTitled.UserContext);
            Assert.Equal("EnviousWispr", capturedTitled.CustomVocabularyHint);
            Assert.Equal("de", capturedTitled.LanguageCode);
            Assert.True(capturedTitled.HasUserTypedTitle);
            Assert.Equal("Priya Nair", capturedTitled.SpeakerNames![1]);

            Assert.True(secondOutcome.Succeeded);
            Assert.Equal("Model Proposed Title", secondOutcome.SuggestedTitle);
            Assert.Equal("Model Proposed Title", (await store.TryGetAsync(detectedId))!.Title);
            Assert.False(stub.Requests[1].HasUserTypedTitle);
            Assert.Equal("en", stub.Requests[1].LanguageCode);
        });
    }

    [Theory]
    [InlineData(MeetingSummaryFailureReason.EgMMemoryTooLow)]
    [InlineData(MeetingSummaryFailureReason.EgMNotInstalled)]
    [InlineData(MeetingSummaryFailureReason.Cancelled)]
    public async Task MeetingSummaryServicePropagatesEgMFailuresAndCancellationWithoutCorruptingExistingState(
        MeetingSummaryFailureReason expectedReason)
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new MeetingStore(directory);
            var id = Guid.NewGuid();
            var record = MeetingRecord.CreateNew(
                id,
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                FinalAsrEngine.Parakeet,
                title: "User Kept Title",
                hasCustomTitle: true) with
            {
                State = MeetingLifecycleState.Ready,
                TranscriptText = "[00:00] You: Let us verify error handling.",
                SummaryPending = true,
                SummaryPendingFor = EgMModelCatalog.ModelId,
            };
            await store.SaveRecordAsync(record);
            await store.SaveSummaryAsync(id, "Existing summary stays");

            var stub = new RecordingEgMSummaryProvider
            {
                OnSummarize = (_, _) => Task.FromResult(new PromptCompletionResult(
                    PromptCompletionStatus.Cancelled,
                    Error: new AppError(AppErrorCode.Cancelled, AppErrorStage.MeetingSummary, CanRetry: false))),
            };

            var prefs = new MeetingPreferences(PolishProvider.EgM, EgMModelCatalog.ModelId);
            var service = new MeetingSummaryService(
                store,
                () => prefs,
                _ => throw new InvalidOperationException("resolveProvider should be preferred"),
                (_, _, _, _, _) => Task.CompletedTask,
                resolveProvider: (_, _) => expectedReason == MeetingSummaryFailureReason.Cancelled
                    ? (stub, MeetingSummaryFailureReason.None)
                    : (null, expectedReason));

            var outcome = await service.GenerateSummaryAsync(id);
            Assert.False(outcome.Succeeded);
            Assert.Equal(expectedReason, outcome.FailureReason);
            Assert.Equal("Existing summary stays", await store.LoadSummaryAsync(id));

            var after = (await store.TryGetAsync(id))!;
            Assert.Equal("User Kept Title", after.Title);
            if (expectedReason == MeetingSummaryFailureReason.Cancelled)
            {
                Assert.True(after.SummaryPending);
                Assert.Null(after.SummaryFailure);
            }
            else
            {
                Assert.False(after.SummaryPending);
                Assert.Equal(expectedReason, after.SummaryFailure);
            }
        });
    }

    [Fact]
    public async Task MeetingSummaryServiceMapsRuntimeMissingModelAndLowMemoryFromProviderResult()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new MeetingStore(directory);
            var id = Guid.NewGuid();
            await store.SaveRecordAsync(MeetingRecord.CreateNew(
                id,
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                FinalAsrEngine.Parakeet) with
            {
                State = MeetingLifecycleState.Ready,
                TranscriptText = "[00:00] You: Runtime failure check.",
            });
            await store.SaveSummaryAsync(id, "Preserved summary");

            var stub = new RecordingEgMSummaryProvider
            {
                OnSummarize = (_, _) => Task.FromResult(new PromptCompletionResult(
                    PromptCompletionStatus.Unavailable,
                    Error: new AppError(AppErrorCode.ModelPackUnavailable, AppErrorStage.MeetingSummary, CanRetry: true))),
            };
            var prefs = new MeetingPreferences(PolishProvider.EgM, EgMModelCatalog.ModelId);
            var service = new MeetingSummaryService(store, () => prefs, _ => stub, (_, _, _, _, _) => Task.CompletedTask);

            var missingModel = await service.GenerateSummaryAsync(id);
            Assert.Equal(MeetingSummaryFailureReason.EgMNotInstalled, missingModel.FailureReason);
            Assert.Equal("Preserved summary", await store.LoadSummaryAsync(id));

            stub.OnSummarize = (_, _) => Task.FromResult(new PromptCompletionResult(
                PromptCompletionStatus.Unavailable,
                Error: new AppError(AppErrorCode.LowMemory, AppErrorStage.MeetingSummary, CanRetry: false)));
            var lowMemory = await service.GenerateSummaryAsync(id);
            Assert.Equal(MeetingSummaryFailureReason.EgMMemoryTooLow, lowMemory.FailureReason);
        });
    }

    [Fact]
    public async Task MeetingSummaryServiceSerializesEgMAndOllamaUnderSharedLocalTurnLock()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new MeetingStore(directory);
            var egmId = Guid.NewGuid();
            var ollamaId = Guid.NewGuid();
            await store.SaveRecordAsync(MeetingRecord.CreateNew(egmId, Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet)
                with { State = MeetingLifecycleState.Ready, TranscriptText = "[00:00] You: First local call." });
            await store.SaveRecordAsync(MeetingRecord.CreateNew(ollamaId, Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet)
                with { State = MeetingLifecycleState.Ready, TranscriptText = "[00:00] You: Second local call." });

            var active = 0;
            var maxConcurrent = 0;
            var enteredFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var currentPrefs = new MeetingPreferences(PolishProvider.EgM, EgMModelCatalog.ModelId);

            var egmStub = new RecordingEgMSummaryProvider
            {
                OnSummarize = async (_, ct) =>
                {
                    var now = Interlocked.Increment(ref active);
                    maxConcurrent = Math.Max(maxConcurrent, now);
                    enteredFirst.TrySetResult();
                    await releaseFirst.Task.WaitAsync(ct);
                    Interlocked.Decrement(ref active);
                    return new PromptCompletionResult(PromptCompletionStatus.Succeeded, "## Overview\nFirst.");
                },
            };
            var ollamaStub = new StubTransport(async (_, _, ct) =>
            {
                var now = Interlocked.Increment(ref active);
                maxConcurrent = Math.Max(maxConcurrent, now);
                await Task.Yield();
                Interlocked.Decrement(ref active);
                return new PromptCompletionResult(PromptCompletionStatus.Succeeded, "## Overview\nSecond.");
            });

            var service = new MeetingSummaryService(
                store,
                () => currentPrefs,
                prefs => prefs.SummaryProvider == PolishProvider.EgM ? egmStub : ollamaStub,
                (_, _, _, _, _) => Task.CompletedTask);

            var waitReports = new ProgressCollector();
            var firstTask = service.GenerateSummaryAsync(egmId);
            await enteredFirst.Task.WaitAsync(TimeSpan.FromSeconds(5));

            currentPrefs = new MeetingPreferences(PolishProvider.Ollama, "qwen3:4b");
            var secondTask = service.GenerateSummaryAsync(ollamaId, waitReports);
            Assert.Equal([true], waitReports.Values);

            releaseFirst.SetResult();
            await Task.WhenAll(firstTask, secondTask).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(1, maxConcurrent);
            Assert.Equal([true, false], waitReports.Values);
        });
    }

    [Fact]
    public async Task AutoSummaryPreemptsEgMForDictationAndRetriesThroughGuardedEgMProvider()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new MeetingStore(directory);
            var prefs = new MeetingPreferences(PolishProvider.EgM, EgMModelCatalog.ModelId, WriteSummaryWhenMeetingEnds: true);
            var key = MeetingSummaryProviderFactory.Destination(prefs, AppSettings.Default.Preferences.Polish)!.Key;
            var meetingId = Guid.NewGuid();
            await store.SaveRecordAsync(MeetingRecord.CreateNew(
                meetingId,
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                FinalAsrEngine.Parakeet) with
            {
                State = MeetingLifecycleState.Ready,
                TranscriptText = "[00:00] You: Discussed quarterly priorities with the team.",
                SummaryPending = true,
                SummaryPendingFor = key,
            });

            var dictating = false;
            var callCount = 0;
            var firstCallStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstCallPreempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stub = new RecordingEgMSummaryProvider
            {
                OnSummarize = async (_, ct) =>
                {
                    if (Interlocked.Increment(ref callCount) == 1)
                    {
                        firstCallStarted.TrySetResult();
                        try
                        {
                            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                        }
                        catch (OperationCanceledException)
                        {
                            firstCallPreempted.TrySetResult();
                            return new PromptCompletionResult(
                                PromptCompletionStatus.Cancelled,
                                Error: new AppError(AppErrorCode.Cancelled, AppErrorStage.MeetingSummary, CanRetry: false));
                        }
                    }

                    return new PromptCompletionResult(
                        PromptCompletionStatus.Succeeded,
                        "Title: Quarterly Sync\nSubtitle: Prioritized core milestones.\n\n## Overview\nDiscussed quarterly priorities.");
                },
            };

            var service = new MeetingSummaryService(
                store,
                () => prefs,
                _ => stub,
                (_, _, _, _, _) => Task.CompletedTask);

            var writer = new MeetingAutoSummaryWriter(
                new MeetingAutoSummaryEnvironment(
                    store,
                    () => prefs,
                    m => MeetingSummaryProviderFactory.Destination(m, AppSettings.Default.Preferences.Polish),
                    () => dictating,
                    () => false,
                    () => CancellationToken.None,
                    TimeSpan.FromMilliseconds(5)),
                async run =>
                {
                    await service.GenerateSummaryAsync(run.MeetingId, null, run);
                    return MeetingAutoSummaryResult.Ran;
                });

            var wakeTask = writer.WakeAsync();
            await firstCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            dictating = true;
            await firstCallPreempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            dictating = false;

            await wakeTask.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(2, stub.Requests.Count);
            Assert.Equal("## Overview\nDiscussed quarterly priorities.", await store.LoadSummaryAsync(meetingId));
            var settled = (await store.TryGetAsync(meetingId))!;
            Assert.False(settled.SummaryPending);
            Assert.Null(settled.SummaryFailure);
        });
    }

    [Theory]
    [InlineData(MeetingSummaryFailureReason.EgMNotInstalled)]
    [InlineData(MeetingSummaryFailureReason.EgMMemoryTooLow)]
    public async Task AutoSummaryStopsRetryingOnPermanentEgMFailuresAcrossRuns(MeetingSummaryFailureReason failureReason)
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new MeetingStore(directory);
            var prefs = new MeetingPreferences(PolishProvider.EgM, EgMModelCatalog.ModelId, WriteSummaryWhenMeetingEnds: true);
            var key = MeetingSummaryProviderFactory.Destination(prefs, AppSettings.Default.Preferences.Polish)!.Key;
            var meetingId = Guid.NewGuid();
            await store.SaveRecordAsync(MeetingRecord.CreateNew(
                meetingId,
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                FinalAsrEngine.Parakeet) with
            {
                State = MeetingLifecycleState.Ready,
                TranscriptText = "[00:00] You: Permanent failure check.",
                SummaryPending = true,
                SummaryPendingFor = key,
            });

            var resolveCalls = 0;
            var service = new MeetingSummaryService(
                store,
                () => prefs,
                _ => null,
                (_, _, _, _, _) => Task.CompletedTask,
                resolveProvider: (_, _) =>
                {
                    resolveCalls++;
                    return (null, failureReason);
                });

            MeetingAutoSummaryWriter CreateWriter() => new(
                new MeetingAutoSummaryEnvironment(
                    store,
                    () => prefs,
                    m => MeetingSummaryProviderFactory.Destination(m, AppSettings.Default.Preferences.Polish),
                    () => false,
                    () => false,
                    () => CancellationToken.None,
                    TimeSpan.FromMilliseconds(5)),
                async run =>
                {
                    await service.GenerateSummaryAsync(run.MeetingId, null, run);
                    return MeetingAutoSummaryResult.Ran;
                });

            await CreateWriter().WakeAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await CreateWriter().WakeAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, resolveCalls);
            Assert.True(MeetingAutoSummaryWriter.IsPermanentFailure(failureReason));
            var record = (await store.TryGetAsync(meetingId))!;
            Assert.False(record.SummaryPending);
            Assert.Equal(failureReason, record.SummaryFailure);

            // Even if SummaryPending remained true beside a permanent failure on the same provider, NextAsync skips it.
            await store.SaveRecordAsync(record with { SummaryPending = true, SummaryPendingFor = key });
            await CreateWriter().WakeAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, resolveCalls);
        });
    }

    private sealed class ProgressCollector : IProgress<bool>
    {
        public List<bool> Values { get; } = [];

        public void Report(bool value) => Values.Add(value);
    }

    private sealed class EmptyApiKeyStore : IApiKeyStore
    {
        public ApiKeyReadResult Read(PolishProvider provider) => ApiKeyReadResult.Missing;

        public void Store(PolishProvider provider, string value)
        {
        }

        public void Delete(PolishProvider provider)
        {
        }
    }

    private sealed class EgMFileFixture : IDisposable
    {
        public EgMFileFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), $"ew-egm-wiring-{Guid.NewGuid():N}");
            var modelDir = Path.Combine(Root, "models", "eg-m");
            Directory.CreateDirectory(modelDir);
            ServerExe = Path.Combine(Root, "llama-server.exe");
            ModelEntry = Path.Combine(modelDir, EgMRuntimeDefaults.ModelEntrypointFilename);
            LoraFile = Path.Combine(modelDir, EgMRuntimeDefaults.LoraFilename);
            File.WriteAllBytes(ServerExe, []);
            File.WriteAllBytes(ModelEntry, []);
            File.WriteAllBytes(LoraFile, []);
        }

        public string Root { get; }
        public string ServerExe { get; }
        public string ModelEntry { get; }
        public string LoraFile { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    private sealed class FakeServerRuntime(EgMStartFailure failure) : IEgMServerRuntime
    {
        public int? OwnedProcessId => null;
        public EgMRuntimeMode ActiveMode => EgMRuntimeMode.None;
        public EgMStartFailure LastStartFailure => failure;
        public bool Disposed { get; private set; }

        public EgMRuntimeDiagnostics GetDiagnostics() =>
            new(EgMRuntimeMode.None, null, null, EgMRuntimeDefaults.DefaultContextTokens, [], failure, 1, false);

        public Task<EgMServerEndpoint?> EnsureReadyAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<EgMServerEndpoint?>(null);

        public Task<EgMServerLease?> BorrowAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<EgMServerLease?>(null);

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void TerminateImmediately()
        {
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StubTransport(
        Func<string, string, CancellationToken, Task<PromptCompletionResult>> handler) : IPromptCompletionProvider
    {
        public string ProviderId => "stub";

        public Task<PromptCompletionResult> CompletePromptAsync(
            string systemPrompt,
            string userMessage,
            CancellationToken cancellationToken = default) =>
            handler(systemPrompt, userMessage, cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingEgMSummaryProvider : IEgMSummaryProvider
    {
        private int _active;

        public List<EgMSummaryRequest> Requests { get; } = [];
        public int MaxConcurrent { get; private set; }
        public Func<EgMSummaryRequest, CancellationToken, Task<PromptCompletionResult>>? OnSummarize { get; set; }

        public string ProviderId => EgMModelCatalog.ModelId;

        public Task<PromptCompletionResult> CompletePromptAsync(
            string systemPrompt,
            string userMessage,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("EG-M should use SummarizeAsync.");

        public async Task<PromptCompletionResult> SummarizeAsync(
            EgMSummaryRequest request,
            IPromptCompletionProvider? callTransport,
            CancellationToken cancellationToken = default)
        {
            Assert.Null(callTransport);
            var concurrent = Interlocked.Increment(ref _active);
            MaxConcurrent = Math.Max(MaxConcurrent, concurrent);
            try
            {
                lock (Requests)
                {
                    Requests.Add(request);
                }

                if (OnSummarize is not null)
                {
                    return await OnSummarize(request, cancellationToken);
                }

                return new PromptCompletionResult(
                    PromptCompletionStatus.Succeeded,
                    "Title: Generated Sync\nSubtitle: Covered topics.\n\n## Overview\nDone.");
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task AutomaticSummaryStaysPendingWhileEgMIsActivelyDownloading()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new MeetingStore(directory);
            var meeting = MeetingRecord.CreateNew(
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                FinalAsrEngine.Parakeet,
                "Downloading EG-M Call") with
            {
                State = MeetingLifecycleState.Ready,
                RawTranscriptText = "Alice: Wait for the local summary model download to complete.",
                TranscriptText = "Alice: Wait for the local summary model download to complete.",
                SummaryPending = true,
                SummaryPendingFor = EgMModelCatalog.ModelId,
            };
            await store.SaveRecordAsync(meeting);

            var appliedHeaders = 0;
            var prefs = new MeetingPreferences(SummaryProvider: PolishProvider.EgM, WriteSummaryWhenMeetingEnds: true);
            var service = new MeetingSummaryService(
                store,
                () => prefs,
                _ => null,
                (_, _, _, _, _) =>
                {
                    appliedHeaders++;
                    return Task.CompletedTask;
                },
                TimeProvider.System,
                resolveProvider: (_, _) => (null, MeetingSummaryFailureReason.EgMNotInstalled),
                isEgMDownloadingOrActivating: () => true);

            var autoRun = new MeetingAutoSummaryRun(
                new MeetingAutoSummaryEnvironment(
                    store,
                    () => prefs,
                    m => MeetingSummaryProviderFactory.Destination(m, AppSettings.Default.Preferences.Polish),
                    () => false,
                    () => false,
                    () => CancellationToken.None),
                meeting.Id,
                EgMModelCatalog.ModelId);

            var outcome = await service.GenerateSummaryAsync(
                meeting.Id,
                automatic: autoRun);

            Assert.False(outcome.Succeeded);
            Assert.Equal(MeetingSummaryFailureReason.Cancelled, outcome.FailureReason);
            Assert.Equal(0, appliedHeaders);

            var settled = await store.TryGetAsync(meeting.Id);
            Assert.NotNull(settled);
            Assert.True(settled!.SummaryPending);
            Assert.Equal(EgMModelCatalog.ModelId, settled.SummaryPendingFor);
            Assert.Null(settled.SummaryFailure);
        });
    }
}
