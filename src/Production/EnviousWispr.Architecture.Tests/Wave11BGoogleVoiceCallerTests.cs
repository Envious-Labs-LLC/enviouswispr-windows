using System.Text.Json;
using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.History;
using EnviousWispr.Services.Meetings;
using EnviousWispr.Services.Runtime;
using Microsoft.Data.Sqlite;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave11BGoogleVoiceCallerTests
{
    [Fact]
    public void FormatterHandlesOneToOneNameAndNumberBidiMarksAndMergedNonTitling()
    {
        var withNameAndNumber = MeetingCallerFormatter.NormalizeParty(
            "\u202AAlex Rivera\u202C",
            "\u2066+1 (555) 010-9988\u2069");
        Assert.NotNull(withNameAndNumber);
        Assert.Equal("Alex Rivera", withNameAndNumber!.Name);
        Assert.Equal("+1 (555) 010-9988", withNameAndNumber.Number);

        var numberOnly = MeetingCallerFormatter.NormalizeParty("\u202A+1 (555) 010-9988\u202C");
        Assert.NotNull(numberOnly);
        Assert.Null(numberOnly!.Name);
        Assert.Equal("+1 (555) 010-9988", numberOnly.Number);

        // Single named party prefers name over number for the meeting auto-title.
        Assert.Equal("Call with Alex Rivera", MeetingCallerFormatter.FormatAutoTitle([withNameAndNumber!]));
        Assert.Equal("Call with +1 (555) 010-9988", MeetingCallerFormatter.FormatAutoTitle([numberOnly!]));

        // Merged multi-party calls MUST NEVER set a party title.
        var second = MeetingCallerFormatter.NormalizeParty("Dana Lee", "+1 (555) 010-4455");
        Assert.NotNull(second);
        Assert.Null(MeetingCallerFormatter.FormatAutoTitle([withNameAndNumber!, second!], isMergedCall: false));
        Assert.Null(MeetingCallerFormatter.FormatAutoTitle([withNameAndNumber!], isMergedCall: true));

        // History keywords include name, formatted number as shown, and bare digits.
        var keywords = MeetingCallerFormatter.BuildHistorySearchKeywords([withNameAndNumber!]);
        Assert.NotNull(keywords);
        Assert.Contains("Alex Rivera", keywords!, StringComparison.Ordinal);
        Assert.Contains("+1 (555) 010-9988", keywords!, StringComparison.Ordinal);
        Assert.Contains("5550109988", keywords!, StringComparison.Ordinal);
        Assert.Contains("15550109988", keywords!, StringComparison.Ordinal);

        // Summary line contains display names ONLY and never phone numbers.
        Assert.Equal("Call with: Alex Rivera", MeetingCallerFormatter.FormatSummaryCallWithLine([withNameAndNumber!]));
        Assert.Null(MeetingCallerFormatter.FormatSummaryCallWithLine([numberOnly!]));
        Assert.Equal(
            "Call with: Alex Rivera, Dana Lee",
            MeetingCallerFormatter.FormatSummaryCallWithLine([withNameAndNumber!, second!]));
    }

    [Fact]
    public async Task LegacyMeetingJsonWithoutCallPartiesOrCustomTitleFlagDeserializesAndPreservesCustomTitle()
    {
        await WithTempDirAsync(async dir =>
        {
            using var store = new MeetingStore(Path.Combine(dir, "Meetings"));
            var meetingId = Guid.NewGuid();
            var historyId = Guid.NewGuid();
            var meetingDir = store.GetMeetingDirectory(meetingId);
            Directory.CreateDirectory(meetingDir);

            // Legacy meeting.json predating Wave 11B: lacks callParties and hasCustomTitle.
            var legacyJson = JsonSerializer.Serialize(new
            {
                formatVersion = 1,
                id = meetingId,
                historyEntryId = historyId,
                title = "Legacy Weekly Standup",
                createdAtUtc = new DateTimeOffset(2026, 9, 10, 14, 0, 0, TimeSpan.Zero),
                endedAtUtc = new DateTimeOffset(2026, 9, 10, 14, 25, 0, TimeSpan.Zero),
                state = "ready",
                engine = "parakeet",
                micStatus = "captured",
                systemStatus = "captured",
                micSegments = Array.Empty<object>(),
                systemSegments = Array.Empty<object>(),
                turns = Array.Empty<object>(),
                transcriptText = "Hello team.",
            });
            await File.WriteAllTextAsync(Path.Combine(meetingDir, MeetingStore.RecordFileName), legacyJson);

            var loaded = await store.TryGetAsync(meetingId);
            Assert.NotNull(loaded);
            Assert.Equal("Legacy Weekly Standup", loaded!.Title);
            Assert.Null(loaded.CallParties);
            Assert.False(loaded.HasCustomTitle);

            // Non-empty non-default title without Wave 11B auto-title match MUST NOT be overwritten.
            Assert.False(MeetingCallerFormatter.CanApplyAutoCallerTitle(loaded));

            // Default Google Voice title created with hasCustomTitle: false allows auto-title.
            var gvDefault = MeetingRecord.CreateNew(
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                FinalAsrEngine.Parakeet,
                "Google Voice call",
                hasCustomTitle: false);
            Assert.True(MeetingCallerFormatter.CanApplyAutoCallerTitle(gvDefault));
        });
    }

    [Fact]
    public void PanelParserHandlesClassDomStructuralUiaMergedCallsAndMultiPageAmbiguity()
    {
        // 1. Class-based DOM matching macOS active-call + cdk-visually-hidden + remote-display-subtitle.
        var classDoc = new GoogleVoiceUiNode(
            "Document",
            Name: "Calls - Google Voice",
            Children:
            [
                new GoogleVoiceUiNode(
                    "Group",
                    ClassTokens: "call-shell active-call",
                    Children:
                    [
                        new GoogleVoiceUiNode(
                            "Group",
                            ClassTokens: "status",
                            Children: [new GoogleVoiceUiNode("Text", Name: "00:42")]),
                        new GoogleVoiceUiNode("Heading", Name: "Ongoing call", ClassTokens: "cdk-visually-hidden"),
                        new GoogleVoiceUiNode("Heading", Name: "\u202AAlex Rivera\u202C", ClassTokens: "cdk-visually-hidden"),
                        new GoogleVoiceUiNode("Text", Name: "+1 (555) 010-9988", ClassTokens: "remote-display-subtitle"),
                        new GoogleVoiceUiNode("Button", Name: "Hang up"),
                    ]),
            ]);

        var classReading = WindowsGoogleVoiceCallerReader.ParsePanelSnapshot(classDoc);
        Assert.Equal(GoogleVoiceCallerReadStatus.Ok, classReading.Status);
        Assert.False(classReading.IsMergedCall);
        var single = Assert.Single(classReading.Parties);
        Assert.Equal("Alex Rivera", single.Name);
        Assert.Equal("+1 (555) 010-9988", single.Number);

        // 2. Structural UIA fallback (without HTML class tokens) ignores timers/buttons and pairs Name + Number.
        var structuralDoc = new GoogleVoiceUiNode(
            "Document",
            Name: "Google Voice",
            Children:
            [
                new GoogleVoiceUiNode(
                    "Group",
                    Children:
                    [
                        new GoogleVoiceUiNode("Text", Name: "Ongoing call"),
                        new GoogleVoiceUiNode("Heading", Name: "Maya Lin"),
                        new GoogleVoiceUiNode("Text", Name: "(555) 234-5678"),
                        new GoogleVoiceUiNode("Text", Name: "01:15"),
                        new GoogleVoiceUiNode("Button", Name: "Mute"),
                        new GoogleVoiceUiNode("Button", Name: "Hang up"),
                    ]),
            ]);

        var structuralReading = WindowsGoogleVoiceCallerReader.ParsePanelSnapshot(structuralDoc);
        Assert.Equal(GoogleVoiceCallerReadStatus.Ok, structuralReading.Status);
        Assert.False(structuralReading.IsMergedCall);
        var maya = Assert.Single(structuralReading.Parties);
        Assert.Equal("Maya Lin", maya.Name);
        Assert.Equal("(555) 234-5678", maya.Number);

        // 2b. Structural UIA container with "Hang up" nested inside a toolbar must NOT collapse onto
        // the button or pick sibling recent-call sidebar items.
        var toolbarDoc = new GoogleVoiceUiNode(
            "Document",
            Name: "Google Voice",
            Children:
            [
                new GoogleVoiceUiNode(
                    "Group",
                    Children:
                    [
                        new GoogleVoiceUiNode("Text", Name: "Recent caller sidebar noise"),
                    ]),
                new GoogleVoiceUiNode(
                    "Group",
                    Children:
                    [
                        new GoogleVoiceUiNode("Heading", Name: "Alex Rivera"),
                        new GoogleVoiceUiNode("Text", Name: "+1 (555) 010-9988"),
                        new GoogleVoiceUiNode(
                            "Group",
                            Children:
                            [
                                new GoogleVoiceUiNode("Button", Name: "Mute"),
                                new GoogleVoiceUiNode("Button", Name: "Hang up"),
                            ]),
                    ]),
            ]);

        var toolbarReading = WindowsGoogleVoiceCallerReader.ParsePanelSnapshot(toolbarDoc);
        Assert.Equal(GoogleVoiceCallerReadStatus.Ok, toolbarReading.Status);
        Assert.False(toolbarReading.IsMergedCall);
        var toolbarParty = Assert.Single(toolbarReading.Parties);
        Assert.Equal("Alex Rivera", toolbarParty.Name);
        Assert.Equal("+1 (555) 010-9988", toolbarParty.Number);

        // 3. Merged call with multiple active-call containers returns IsMergedCall == true and refuses auto-title.
        var mergedDoc = new GoogleVoiceUiNode(
            "Document",
            Name: "Google Voice",
            Children:
            [
                new GoogleVoiceUiNode(
                    "Group",
                    ClassTokens: "active-call",
                    Children: [new GoogleVoiceUiNode("Heading", Name: "Alex Rivera")]),
                new GoogleVoiceUiNode(
                    "Group",
                    ClassTokens: "active-call",
                    Children: [new GoogleVoiceUiNode("Heading", Name: "Dana Lee")]),
            ]);

        var mergedReading = WindowsGoogleVoiceCallerReader.ParsePanelSnapshot(mergedDoc);
        Assert.Equal(GoogleVoiceCallerReadStatus.Ok, mergedReading.Status);
        Assert.True(mergedReading.IsMergedCall);
        Assert.Equal(2, mergedReading.Parties.Count);
        Assert.Null(MeetingCallerFormatter.FormatAutoTitle(mergedReading.Parties, mergedReading.IsMergedCall));

        // 4. Multiple visible Google Voice pages must fail closed with AmbiguousMultiplePages.
        var ambiguous = WindowsGoogleVoiceCallerReader.ParseWindowSnapshots([classDoc, structuralDoc]);
        Assert.Equal(GoogleVoiceCallerReadStatus.AmbiguousMultiplePages, ambiguous.Status);
        Assert.Empty(ambiguous.Parties);
    }

    [Fact]
    public async Task ReaderEnforcesDictationYieldConcurrencyGuardTimeoutAndComFailOpen()
    {
        // UAT override must stay strictly inactive when env var is unset; test pure parser modes cleanly.
        Assert.False(WindowsGoogleVoiceCallerReader.TryParseUatOverride(null, out _));
        Assert.True(WindowsGoogleVoiceCallerReader.TryParseUatOverride("Alex Rivera|+1 (555) 010-9988", out var uatOneToOne));
        Assert.Equal("Alex Rivera", Assert.Single(uatOneToOne.Parties).Name);
        Assert.Equal("+1 (555) 010-9988", uatOneToOne.Parties[0].Number);
        Assert.False(uatOneToOne.IsMergedCall);

        Assert.True(WindowsGoogleVoiceCallerReader.TryParseUatOverride("merged:Alex Rivera|+1 (555) 010-9988;Dana Lee", out var uatMerged));
        Assert.True(uatMerged.IsMergedCall);
        Assert.Equal(2, uatMerged.Parties.Count);

        Assert.True(WindowsGoogleVoiceCallerReader.TryParseUatOverride("clear", out var uatClear));
        Assert.Equal(GoogleVoiceCallerReadStatus.NoActiveCall, uatClear.Status);

        // 1. Live dictation preemption increments SkippedDictationTicks without invoking UIA probe.
        var envPrior = Environment.GetEnvironmentVariable(WindowsGoogleVoiceCallerReader.UatEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(WindowsGoogleVoiceCallerReader.UatEnvironmentVariable, null);

            // The deadlines run on a clock that moves only when this test moves it, so a busy machine cannot
            // time a read out; production measures them on the system clock.
            Assert.Same(TimeProvider.System, new WindowsGoogleVoiceCallerReader().Clock);
            var clock = new Deterministic.ManualClock();
            var patience = TimeSpan.FromSeconds(10);

            var probeCalls = 0;
            var dictationReader = new WindowsGoogleVoiceCallerReader(_ =>
            {
                Interlocked.Increment(ref probeCalls);
                return Task.FromResult(GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.NoActiveCall));
            }, timeProvider: clock);

            var skipped = await dictationReader.ReadActiveCallerAsync(isDictationActive: true);
            Assert.Equal(GoogleVoiceCallerReadStatus.SkippedDictation, skipped.Status);
            Assert.Equal(1, dictationReader.SkippedDictationTicks);
            Assert.Equal(0, probeCalls);

            // 2. Single in-flight concurrency guard (<= 1).
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<GoogleVoiceCallerReading>(TaskCreationOptions.RunContinuationsAsynchronously);
            var concurrentReader = new WindowsGoogleVoiceCallerReader(async _ =>
            {
                started.TrySetResult();
                return await release.Task.ConfigureAwait(false);
            }, timeProvider: clock);

            var firstRead = concurrentReader.ReadActiveCallerAsync(isDictationActive: false);
            await started.Task.WaitAsync(patience);

            var secondRead = await concurrentReader.ReadActiveCallerAsync(isDictationActive: false).WaitAsync(patience);
            Assert.Equal(GoogleVoiceCallerReadStatus.SkippedInFlight, secondRead.Status);

            release.TrySetResult(new GoogleVoiceCallerReading(
                GoogleVoiceCallerReadStatus.Ok,
                [new MeetingCallParty("Alex Rivera", "+1 (555) 010-9988")]));
            var firstResult = await firstRead.WaitAsync(patience);
            Assert.Equal(GoogleVoiceCallerReadStatus.Ok, firstResult.Status);

            // 3. A slow probe is cut off at the internal budget, which it honors.
            var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var timeoutReader = new WindowsGoogleVoiceCallerReader(
                async ct =>
                {
                    slowStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                    return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.NoActiveCall);
                },
                internalBudget: TimeSpan.FromMilliseconds(80),
                externalTimeout: TimeSpan.FromMilliseconds(120),
                timeProvider: clock);

            Assert.True(timeoutReader.ExternalTimeout <= TimeSpan.FromMilliseconds(250));
            var slowRead = timeoutReader.ReadActiveCallerAsync(isDictationActive: false);
            await slowStarted.Task.WaitAsync(patience);
            clock.Advance(TimeSpan.FromMilliseconds(80));
            Assert.Equal(GoogleVoiceCallerReadStatus.TimedOut, (await slowRead.WaitAsync(patience)).Status);

            // A probe that ignores the budget is abandoned at the external timeout, and not before it.
            var stuckRelease = new TaskCompletionSource<GoogleVoiceCallerReading>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stuckReader = new WindowsGoogleVoiceCallerReader(
                _ => stuckRelease.Task,
                internalBudget: TimeSpan.FromMilliseconds(80),
                externalTimeout: TimeSpan.FromMilliseconds(120),
                timeProvider: clock);
            var stuckRead = stuckReader.ReadActiveCallerAsync(isDictationActive: false);
            clock.Advance(TimeSpan.FromMilliseconds(119));
            Assert.Equal(TimeSpan.FromMilliseconds(1), clock.NextDue);
            Assert.False(stuckRead.IsCompleted);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            Assert.Equal(GoogleVoiceCallerReadStatus.TimedOut, (await stuckRead.WaitAsync(patience)).Status);
            stuckRelease.TrySetResult(GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.NoActiveCall));

            // 4. UIA/COM failure fails open with Unreadable.
            var throwingReader = new WindowsGoogleVoiceCallerReader(
                _ => throw new InvalidOperationException("Simulated UIA failure"),
                timeProvider: clock);
            var unreadable = await throwingReader.ReadActiveCallerAsync(isDictationActive: false).WaitAsync(patience);
            Assert.Equal(GoogleVoiceCallerReadStatus.Unreadable, unreadable.Status);
        }
        finally
        {
            Environment.SetEnvironmentVariable(WindowsGoogleVoiceCallerReader.UatEnvironmentVariable, envPrior);
        }
    }

    [Fact]
    public async Task CoordinatorAutoTitlesPreservesCustomTitlesSkipsMergedTitlesAndRefreshesSqliteAndJsonHistorySearch()
    {
        await WithTempDirAsync(async dir =>
        {
            using var store = new MeetingStore(Path.Combine(dir, "Meetings"));
            using var historyStore = new SqliteHistoryStore(Path.Combine(dir, "history.db"));
            using var arbiter = new RuntimeResourceArbiter();
            var recorderFactory = new FakeTrackCaptureFactory();
            var recorder = new WasapiMeetingRecorder(recorderFactory, TimeProvider.System);

            await using var coordinator = new MeetingCoordinator(new MeetingCoordinatorEnvironment(
                recorder,
                store,
                historyStore,
                arbiter,
                () => new FakeMeetingTranscriptionEngine(),
                () => FinalAsrEngine.Parakeet,
                _ => Task.FromResult<AudioDeviceId?>(null),
                () => [],
                MeetingWaveMixer.ReadMono16KhzWav,
                () => false,
                () => arbiter.CurrentBackgroundToken,
                () => 30));

            // 1. Start call-detected Google Voice recording (default title allowed to update).
            var started = await coordinator.StartMeetingAsync(
                captureSystemAudio: true,
                initialTitle: "Google Voice call",
                isDefaultCallTitle: true);
            Assert.True(started.Succeeded);
            var meetingId = started.Record!.Id;

            recorderFactory.Mic?.EmitTone(4_000, 0.25f);

            var readingQueue = new Queue<GoogleVoiceCallerReading>();
            // First poll reveals number only; second poll reveals Name + Number; third simulation checks custom rename preservation.
            readingQueue.Enqueue(new GoogleVoiceCallerReading(
                GoogleVoiceCallerReadStatus.Ok,
                [new MeetingCallParty(null, "+1 (555) 010-9988")]));
            readingQueue.Enqueue(new GoogleVoiceCallerReading(
                GoogleVoiceCallerReadStatus.Ok,
                [new MeetingCallParty("Alex Rivera", "+1 (555) 010-9988")]));
            readingQueue.Enqueue(new GoogleVoiceCallerReading(
                GoogleVoiceCallerReadStatus.Ok,
                [new MeetingCallParty("Alex Rivera", "+1 (555) 010-9988"), new MeetingCallParty("Dana Lee", "+1 (555) 010-9999")],
                IsMergedCall: true));

            var reader = new ScriptedCallerReader(readingQueue);
            bool? observedCallerRead = null;
            bool? observedSpeakerNames = null;
            await using var callerCoordinator = new MeetingCallerCoordinator(
                reader,
                () => coordinator.ActiveMeetingId,
                () => true,
                () => false,
                coordinator.ApplyCallPartiesReadingAsync,
                (read, hasNames) =>
                {
                    observedCallerRead = read;
                    observedSpeakerNames = hasNames;
                },
                initialDelay: TimeSpan.FromHours(1),
                pollInterval: TimeSpan.FromHours(1));

            // First poll: number only -> "Call with +1 (555) 010-9988"
            await callerCoordinator.PollOnceAsync();
            var afterNumberOnly = await store.TryGetAsync(meetingId);
            Assert.Equal("Call with +1 (555) 010-9988", afterNumberOnly?.Title);

            // Second poll: contact name resolves -> upgrades to "Call with Alex Rivera"
            await callerCoordinator.PollOnceAsync();
            var afterNamed = await store.TryGetAsync(meetingId);
            Assert.Equal("Call with Alex Rivera", afterNamed?.Title);
            Assert.Equal("Alex Rivera", Assert.Single(afterNamed!.CallParties!).Name);

            // Stop meeting, wait for transcription pass to complete & verify title + CallParties + History search tokens.
            var stopResult = await coordinator.StopMeetingAsync();
            Assert.True(stopResult.Succeeded);
            await callerCoordinator.StopSessionAsync();
            Assert.True(observedCallerRead);
            Assert.True(observedSpeakerNames);

            await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var readyRecord = await store.TryGetAsync(meetingId);
            Assert.NotNull(readyRecord);
            Assert.Equal("Call with Alex Rivera", readyRecord!.Title);
            Assert.Equal("Alex Rivera", Assert.Single(readyRecord.CallParties!).Name);

            // History search works by name, formatted phone number, AND bare digits.
            var byName = await historyStore.QueryPageAsync(new HistoryPageQuery(30, DateTimeOffset.UtcNow, 20, "Alex Rivera"));
            Assert.Equal(meetingId, Assert.Single(byName.Entries).MeetingId);

            var byFormattedNumber = await historyStore.QueryPageAsync(new HistoryPageQuery(30, DateTimeOffset.UtcNow, 20, "(555) 010-9988"));
            Assert.Equal(meetingId, Assert.Single(byFormattedNumber.Entries).MeetingId);

            var byDigits = await historyStore.QueryPageAsync(new HistoryPageQuery(30, DateTimeOffset.UtcNow, 20, "5550109988"));
            Assert.Equal(meetingId, Assert.Single(byDigits.Entries).MeetingId);

            // Custom user rename marks HasCustomTitle = true and refuses future caller auto-title overwrite.
            Assert.True(await coordinator.RenameMeetingAsync(meetingId, "Q4 Planning Call"));
            await coordinator.ApplyCallPartiesReadingAsync(
                meetingId,
                new GoogleVoiceCallerReading(
                    GoogleVoiceCallerReadStatus.Ok,
                    [new MeetingCallParty("Other Caller", "+1 (555) 999-0000")]));
            var afterCustom = await store.TryGetAsync(meetingId);
            Assert.Equal("Q4 Planning Call", afterCustom?.Title);
            Assert.True(afterCustom?.HasCustomTitle);

            // Merged multi-party call on a new untitled meeting NEVER sets a party title.
            var mergedStart = await coordinator.StartMeetingAsync(
                captureSystemAudio: true,
                initialTitle: "Google Voice call",
                isDefaultCallTitle: true);
            Assert.True(mergedStart.Succeeded);
            var mergedId = mergedStart.Record!.Id;
            await callerCoordinator.PollOnceAsync();
            var mergedRecord = await store.TryGetAsync(mergedId);
            Assert.Equal("Google Voice call", mergedRecord?.Title);
            Assert.Equal(2, mergedRecord?.CallParties?.Count);
            await coordinator.StopMeetingAsync();

            // Same-recording 1:1 auto-title reverts to "Google Voice call" if the live call later merges.
            var transitionStart = await coordinator.StartMeetingAsync(
                captureSystemAudio: true,
                initialTitle: "Google Voice call",
                isDefaultCallTitle: true);
            Assert.True(transitionStart.Succeeded);
            var transitionId = transitionStart.Record!.Id;
            await coordinator.ApplyCallPartiesReadingAsync(
                transitionId,
                new GoogleVoiceCallerReading(
                    GoogleVoiceCallerReadStatus.Ok,
                    [new MeetingCallParty("Alex Rivera", "+1 (555) 010-9988")]));
            Assert.Equal("Call with Alex Rivera", (await store.TryGetAsync(transitionId))?.Title);

            await coordinator.ApplyCallPartiesReadingAsync(
                transitionId,
                new GoogleVoiceCallerReading(
                    GoogleVoiceCallerReadStatus.Ok,
                    [new MeetingCallParty("Alex Rivera", "+1 (555) 010-9988"), new MeetingCallParty("Dana Lee", "+1 (555) 010-9999")],
                    IsMergedCall: true));
            var transitionedRecord = await store.TryGetAsync(transitionId);
            Assert.Equal("Google Voice call", transitionedRecord?.Title);
            Assert.Equal(2, transitionedRecord?.CallParties?.Count);
            Assert.False(transitionedRecord?.HasCustomTitle);
            await coordinator.StopMeetingAsync();

            // JsonHistoryStore + HistoryDiaryPresentation.MatchesSearch also searches caller tokens.
            var jsonHistory = new JsonHistoryStore(Path.Combine(dir, "history.json"));
            var entry = Assert.Single(byDigits.Entries);
            Assert.True((await jsonHistory.AddAsync(entry, 30, DateTimeOffset.UtcNow)).Succeeded);
            var loadedJson = await jsonHistory.LoadAsync(30, DateTimeOffset.UtcNow);
            var storedJsonEntry = Assert.Single(loadedJson.Entries);
            Assert.True(HistoryDiaryPresentation.MatchesSearch(storedJsonEntry, "Alex Rivera"));
            Assert.True(HistoryDiaryPresentation.MatchesSearch(storedJsonEntry, "(555) 010-9988"));
            Assert.True(HistoryDiaryPresentation.MatchesSearch(storedJsonEntry, "5550109988"));
        });
    }

    [Fact]
    public async Task SqliteV3DatabaseMigratesCleanlyToV4WithSearchKeywordsColumn()
    {
        await WithTempDirAsync(async dir =>
        {
            var dbPath = Path.Combine(dir, "legacy-v3.db");
            var legacyId = Guid.NewGuid().ToString("D");
            var now = new DateTimeOffset(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);

            // Build an exact v3 database before opening SqliteHistoryStore.
            var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ConnectionString;
            await using (var conn = new SqliteConnection(cs))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    $"""
                    CREATE TABLE history_meta (key TEXT PRIMARY KEY NOT NULL, value TEXT NOT NULL);
                    INSERT INTO history_meta (key, value) VALUES ('legacy_json_migrated', '1');
                    CREATE TABLE history_entries (
                        id TEXT PRIMARY KEY NOT NULL,
                        created_at_utc_ticks INTEGER NOT NULL,
                        created_at_iso TEXT NOT NULL,
                        text TEXT NOT NULL,
                        engine_id TEXT NOT NULL,
                        was_polished INTEGER NOT NULL,
                        was_delivered INTEGER NOT NULL,
                        expires_at_utc_ticks INTEGER NULL,
                        expires_at_iso TEXT NULL,
                        original_text TEXT NULL,
                        language_code TEXT NULL,
                        polish_provider_id TEXT NULL,
                        polish_model_id TEXT NULL,
                        audio_file_name TEXT NULL,
                        audio_duration_ms INTEGER NULL,
                        is_file_transcription INTEGER NOT NULL,
                        search_labels TEXT NOT NULL,
                        target_app_name TEXT NULL,
                        source_file_path TEXT NULL,
                        meeting_id TEXT NULL
                    );
                    CREATE VIRTUAL TABLE history_fts USING fts5(
                        entry_id UNINDEXED, text, original_text, engine_id,
                        polish_model_id, polish_provider_id, search_labels, tokenize='trigram'
                    );
                    INSERT INTO history_entries (
                        id, created_at_utc_ticks, created_at_iso, text, engine_id,
                        was_polished, was_delivered, is_file_transcription, search_labels
                    ) VALUES (
                        '{legacyId}', {now.UtcTicks}, '{now:O}', 'Legacy v3 note', 'legacy-engine-id',
                        0, 1, 0, 'Legacy'
                    );
                    INSERT INTO history_fts (entry_id, text, original_text, engine_id, polish_model_id, polish_provider_id, search_labels)
                    VALUES ('{legacyId}', 'Legacy v3 note', '', 'legacy-engine-id', '', '', 'Legacy');
                    PRAGMA user_version = 3;
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            using var store = new SqliteHistoryStore(dbPath);
            var migratedEntry = DictationHistoryEntry.Create(
                now.AddMinutes(5),
                "Call audio discussion about budget.",
                FinalAsrEngineChoices.ToPersistedValue(FinalAsrEngine.Parakeet),
                wasPolished: false,
                wasDelivered: false,
                targetAppName: "Call with Alex Rivera",
                meetingId: Guid.NewGuid(),
                searchKeywords: MeetingCallerFormatter.BuildHistorySearchKeywords([new MeetingCallParty("Alex Rivera", "+1 (555) 010-9988")]));
            Assert.True((await store.AddAsync(migratedEntry, 30, now.AddMinutes(5))).Succeeded);

            var loaded = await store.LoadAsync(30, now.AddMinutes(5));
            Assert.Equal(2, loaded.Entries.Count);

            var hits = await store.QueryPageAsync(new HistoryPageQuery(30, now.AddMinutes(5), 20, "5550109988"));
            Assert.Equal(migratedEntry.Id, Assert.Single(hits.Entries).Id);
        });
    }

    [Fact]
    public async Task SummaryServiceInjectsCallWithNameAndOmitsNumbersAcrossSingleAndChunkedPasses()
    {
        await WithTempDirAsync(async dir =>
        {
            using var store = new MeetingStore(Path.Combine(dir, "Meetings"));
            var provider = new FakePromptCompletionProvider
            {
                NextResult = new PromptCompletionResult(
                    PromptCompletionStatus.Succeeded,
                    "Title: Budget Check-in\n\n## Overview\nDiscussed roadmap with Alex Rivera."),
            };
            var service = new MeetingSummaryService(
                store,
                () => new MeetingPreferences(PolishProvider.OpenAI, "gpt-4o", SummaryUserName: "Saurabh"),
                _ => provider,
                (_, _, _, _, _) => Task.CompletedTask);

            // 1. Named one-to-one caller -> "Call with: Alex Rivera" injected (number NOT injected).
            var namedId = Guid.NewGuid();
            await store.SaveRecordAsync(new MeetingRecord(
                MeetingRecord.CurrentFormatVersion,
                namedId,
                Guid.NewGuid(),
                "Call with Alex Rivera",
                DateTimeOffset.UtcNow.AddMinutes(-10),
                DateTimeOffset.UtcNow,
                MeetingLifecycleState.Ready,
                FinalAsrEngine.Parakeet,
                MeetingTrackStatus.Captured,
                MeetingTrackStatus.Captured,
                [],
                [],
                [],
                "You: Let's ship Friday.\nCall audio: Agreed.",
                CallParties: [new MeetingCallParty("Alex Rivera", "+1 (555) 010-9988")]));

            var singleOutcome = await service.GenerateSummaryAsync(namedId);
            Assert.True(singleOutcome.Succeeded);
            var singleCall = Assert.Single(provider.Calls);
            Assert.Contains("Call with: Alex Rivera", singleCall.UserMessage, StringComparison.Ordinal);
            Assert.DoesNotContain("555", singleCall.UserMessage, StringComparison.Ordinal);

            // Existing "Call with Alex Rivera" title must not be overwritten even if LLM proposed a title.
            var afterNamed = await store.TryGetAsync(namedId);
            Assert.Equal("Call with Alex Rivera", afterNamed?.Title);

            // 2. Number-only caller -> NO "Call with:" line and NO phone number injected.
            provider.Calls.Clear();
            var numberOnlyId = Guid.NewGuid();
            await store.SaveRecordAsync(new MeetingRecord(
                MeetingRecord.CurrentFormatVersion,
                numberOnlyId,
                Guid.NewGuid(),
                "Call with +1 (555) 010-9988",
                DateTimeOffset.UtcNow.AddMinutes(-5),
                DateTimeOffset.UtcNow,
                MeetingLifecycleState.Ready,
                FinalAsrEngine.Parakeet,
                MeetingTrackStatus.Captured,
                MeetingTrackStatus.Captured,
                [],
                [],
                [],
                "You: Following up.\nCall audio: Sounds good.",
                CallParties: [new MeetingCallParty(null, "+1 (555) 010-9988")]));

            var numberOnlyOutcome = await service.GenerateSummaryAsync(numberOnlyId);
            Assert.True(numberOnlyOutcome.Succeeded);
            var numberOnlyCall = Assert.Single(provider.Calls);
            Assert.DoesNotContain("Call with:", numberOnlyCall.UserMessage, StringComparison.Ordinal);
            Assert.DoesNotContain("555", numberOnlyCall.UserMessage, StringComparison.Ordinal);

            // 3. Long transcript map-reduce carries "Call with: Alex Rivera" on both map parts and reduce pass.
            provider.Calls.Clear();
            var chunkedId = Guid.NewGuid();
            var longLine = "You: Checking milestone progress in detail for every release item today. ";
            var longTranscript = string.Concat(Enumerable.Repeat(longLine, 320));
            Assert.True(longTranscript.Length > MeetingSummaryService.DefaultChunkCharacters);
            await store.SaveRecordAsync(new MeetingRecord(
                MeetingRecord.CurrentFormatVersion,
                chunkedId,
                Guid.NewGuid(),
                "Call with Alex Rivera",
                DateTimeOffset.UtcNow.AddMinutes(-30),
                DateTimeOffset.UtcNow,
                MeetingLifecycleState.Ready,
                FinalAsrEngine.Parakeet,
                MeetingTrackStatus.Captured,
                MeetingTrackStatus.Captured,
                [],
                [],
                [],
                longTranscript,
                CallParties: [new MeetingCallParty("Alex Rivera", "+1 (555) 010-9988")]));

            var chunkedOutcome = await service.GenerateSummaryAsync(chunkedId);
            Assert.True(chunkedOutcome.Succeeded);
            Assert.True(provider.Calls.Count >= 3);
            foreach (var call in provider.Calls)
            {
                Assert.Contains("Call with: Alex Rivera", call.UserMessage, StringComparison.Ordinal);
                Assert.DoesNotContain("555", call.UserMessage, StringComparison.Ordinal);
            }
        });
    }

    [Fact]
    public async Task CallerObservabilityIsStrictlyZeroPiiAcrossLogsAndTelemetry()
    {
        await WithTempDirAsync(async dir =>
        {
            var logPath = Path.Combine(dir, "app.jsonl");
            var exportPath = Path.Combine(dir, "export.jsonl");
            var logger = new JsonLineFileLogger(logPath);
            logger.Write(new AppLogEntry(
                new DateTimeOffset(2026, 9, 20, 12, 0, 0, TimeSpan.Zero),
                AppEventCode.MeetingCallerObserved,
                Changed: true));

            var rawLog = await File.ReadAllTextAsync(logPath);
            Assert.Contains("\"event\":\"MeetingCallerObserved\"", rawLog, StringComparison.Ordinal);
            Assert.Contains("\"changed\":true", rawLog, StringComparison.Ordinal);
            Assert.DoesNotContain("Alex Rivera", rawLog, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("5550109988", rawLog, StringComparison.Ordinal);
            Assert.DoesNotContain("Call with", rawLog, StringComparison.OrdinalIgnoreCase);

            var exporter = new JsonDiagnosticExportService(logPath);
            var exportResult = await exporter.ExportAsync(
                exportPath,
                retentionDays: 14,
                now: new DateTimeOffset(2026, 9, 20, 12, 5, 0, TimeSpan.Zero));
            Assert.True(exportResult.Succeeded);
            var exported = await File.ReadAllTextAsync(exportPath);
            var parsed = JsonSerializer.Deserialize<LocalDiagnosticLine>(
                exported.Trim(),
                JsonLineFileLogger.SerializerOptions);
            Assert.NotNull(parsed);
            Assert.Equal(AppEventCode.MeetingCallerObserved, parsed!.Event);
            Assert.True(parsed.Changed);

            var rawProps = WindowsObservabilityService.BuildMeetingCallerObservedProperties(callerRead: true, hasSpeakerNames: true);
            Assert.Equal(2, rawProps.Count);
            Assert.Equal(true, rawProps["caller_read"]);
            Assert.Equal("google_voice", rawProps["speaker_names_surface"]);

            var identity = WindowsObservabilityIdentity.CreateDefault(appVersion: "0.20.0", environment: "test");
            var sanitized = PostHogTelemetryClient.ProcessBeforeSend("meeting.caller_observed", rawProps, Guid.NewGuid(), identity);
            Assert.NotNull(sanitized);
            Assert.Equal(true, sanitized!["caller_read"]);
            Assert.Equal("google_voice", sanitized["speaker_names_surface"]);

            var serializedTelemetry = JsonSerializer.Serialize(sanitized);
            Assert.DoesNotContain("Alex Rivera", serializedTelemetry, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("5550109988", serializedTelemetry, StringComparison.Ordinal);

            var falseProps = WindowsObservabilityService.BuildMeetingCallerObservedProperties(callerRead: false, hasSpeakerNames: false);
            Assert.Equal(false, falseProps["caller_read"]);
            Assert.False(falseProps.ContainsKey("speaker_names_surface"));
        });
    }

    private sealed class ScriptedCallerReader(Queue<GoogleVoiceCallerReading> readings) : IGoogleVoiceCallerReader
    {
        public int SkippedDictationTicks => 0;

        public Task<GoogleVoiceCallerReading> ReadActiveCallerAsync(
            bool isDictationActive,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(readings.Count > 0
                ? readings.Dequeue()
                : GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.NoActiveCall));
    }

    private sealed class FakeTrackCaptureFactory : IMeetingTrackCaptureFactory
    {
        public FakeTrackCapture? Mic { get; private set; }

        public FakeTrackCapture? System { get; private set; }

        public Task<IMeetingTrackCapture> CreateMicrophoneAsync(AudioDeviceId? preferredDeviceId, CancellationToken cancellationToken)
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

    private sealed class FakeMeetingTranscriptionEngine : ITranscriptionEngine
    {
        public string EngineId => FinalAsrEngineChoices.ToPersistedValue(FinalAsrEngine.Parakeet);

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Transcript(audio.SessionId, "Let's finalize the budget items.", EngineId));
    }

    private sealed class FakePromptCompletionProvider : IPromptCompletionProvider
    {
        public string ProviderId => "fake";

        public List<(string SystemPrompt, string UserMessage)> Calls { get; } = [];

        public PromptCompletionResult NextResult { get; set; } = new(PromptCompletionStatus.Empty);

        public Task<PromptCompletionResult> CompletePromptAsync(
            string systemPrompt,
            string userMessage,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((systemPrompt, userMessage));
            return Task.FromResult(NextResult);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task WithTempDirAsync(Func<string, Task> action)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ew-wave11b-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            await action(dir).ConfigureAwait(false);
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
}
