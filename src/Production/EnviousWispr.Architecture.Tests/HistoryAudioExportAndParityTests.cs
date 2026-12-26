using System.Text;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;
using EnviousWispr.Services.History;
using Microsoft.Data.Sqlite;

namespace EnviousWispr.Architecture.Tests;

public sealed class HistoryAudioExportAndParityTests
{
    private static readonly DateTimeOffset SampleTime = new(2026, 12, 19, 14, 35, 0, TimeSpan.Zero);
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void RecordToolbarButtonPresentationUsesDictateAndStopLabels()
    {
        Assert.Equal("Dictate", RecordToolbarButtonPresentation.LabelFor(DictationOverlayState.Hidden));
        Assert.Equal("Dictate", RecordToolbarButtonPresentation.LabelFor(DictationOverlayState.Processing));
        Assert.Equal("Dictate", RecordToolbarButtonPresentation.LabelFor(DictationOverlayState.Success));
        Assert.Equal("Stop", RecordToolbarButtonPresentation.LabelFor(DictationOverlayState.Recording));

        Assert.Equal("Dictate", RecordToolbarButtonPresentation.AutomationNameFor(DictationOverlayState.Hidden));
        Assert.Equal("Stop dictation", RecordToolbarButtonPresentation.AutomationNameFor(DictationOverlayState.Recording));

        Assert.Equal("Start dictation recording", RecordToolbarButtonPresentation.TooltipFor(DictationOverlayState.Hidden));
        Assert.Equal("Stop dictation recording", RecordToolbarButtonPresentation.TooltipFor(DictationOverlayState.Recording));
    }

    [Fact]
    public void HistoryExportNamingPairsAudioAndTextWithSanitizedAppAndTimestamp()
    {
        var withApp = DictationHistoryEntry.Create(
            SampleTime,
            "Sample text",
            "parakeet",
            wasPolished: false,
            wasDelivered: true,
            targetAppName: "Visual Studio Code");

        Assert.Equal("Visual Studio Code 2026-12-19 14-35", HistoryExportNaming.SuggestBaseFileName(withApp, TimeZoneInfo.Utc));
        Assert.Equal("Visual Studio Code 2026-12-19 14-35.wav", HistoryExportNaming.SuggestAudioFileName(withApp, TimeZoneInfo.Utc));
        Assert.Equal("Visual Studio Code 2026-12-19 14-35.txt", HistoryExportNaming.SuggestTextFileName(withApp, TimeZoneInfo.Utc));

        var invalidApp = withApp with { TargetAppName = "Notes: Work / Q4*? <Draft>" };
        Assert.Equal("Notes Work Q4 Draft 2026-12-19 14-35.wav", HistoryExportNaming.SuggestAudioFileName(invalidApp, TimeZoneInfo.Utc));

        var fallbackDictation = withApp with { TargetAppName = null };
        Assert.Equal("Dictation 2026-12-19 14-35.wav", HistoryExportNaming.SuggestAudioFileName(fallbackDictation, TimeZoneInfo.Utc));
        Assert.Equal("Dictation 2026-12-19 14-35.txt", HistoryExportNaming.SuggestTextFileName(fallbackDictation, TimeZoneInfo.Utc));

        var transcribedFile = DictationHistoryEntry.Create(
            SampleTime,
            "Meeting transcript",
            "whisper",
            wasPolished: false,
            wasDelivered: true,
            sourceFilePath: Path.Combine(Path.GetTempPath(), "board-meeting:part1.m4a"));
        Assert.Equal("board-meeting part1 2026-12-19 14-35.txt", HistoryExportNaming.SuggestTextFileName(transcribedFile, TimeZoneInfo.Utc));
    }

    [Fact]
    public void LocalDictationAudioArchiveBeginExportProtectionPreventsRetentionDeletionUntilDisposed()
    {
        using var temp = new TempFolder();
        var recordingsDir = Path.Combine(temp.Path, "recordings");
        var archive = new LocalDictationAudioArchive(recordingsDir, maxRecordings: 1, maxTotalBytes: 256 * 1024);

        var entryA = Guid.NewGuid();
        var entryB = Guid.NewGuid();
        var audio = new CapturedAudio(DictationSessionId.Create(), new float[1600], 16_000, 1);

        var savedA = archive.SaveForEntry(entryA, audio);
        Assert.NotNull(savedA);

        using (archive.BeginExportProtection(savedA!.FileName))
        {
            var savedB = archive.SaveForEntry(entryB, audio);
            Assert.NotNull(savedB);

            archive.PruneRetention(keepFileName: savedB!.FileName);
            Assert.NotNull(archive.ResolveExistingPath(savedA.FileName));
            Assert.NotNull(archive.ResolveExistingPath(savedB.FileName));
        }

        // After the export protection lease is disposed, retention prunes the older recording on the next pass.
        archive.PruneRetention(keepFileName: LocalDictationAudioArchive.BuildFileName(entryB));
        Assert.Null(archive.ResolveExistingPath(savedA.FileName));
        Assert.NotNull(archive.ResolveExistingPath(LocalDictationAudioArchive.BuildFileName(entryB)));
    }

    [Fact]
    public async Task HistoryAudioExportWorkflowStagesBesideDestinationCommitsAndPinsRetentionDuringExport()
    {
        using var temp = new TempFolder();
        var recordingsDir = Path.Combine(temp.Path, "recordings");
        var exportDir = Path.Combine(temp.Path, "exports");
        Directory.CreateDirectory(exportDir);

        var archive = new LocalDictationAudioArchive(recordingsDir, maxRecordings: 1, maxTotalBytes: 256 * 1024);
        var speech = new float[3200];
        Array.Fill(speech, 0.25f);
        var audio = new CapturedAudio(DictationSessionId.Create(), speech, 16_000, 1);

        var entryA = DictationHistoryEntry.Create(SampleTime, "Saved audio", "parakeet", false, true);
        var savedA = archive.SaveForEntry(entryA.Id, audio)!;
        entryA = entryA with { AudioFileName = savedA.FileName, AudioDurationMs = savedA.DurationMs };

        var store = new InMemoryLookupHistoryStore([entryA]);
        var destinationPath = Path.Combine(exportDir, "Visual Studio Code 2026-12-19 14-35.wav");
        // Simulate FileSavePicker's empty placeholder file immediately after picker confirmation.
        await File.WriteAllBytesAsync(destinationPath, []);
        var approvedStamp = ExportFileStamp.Capture(destinationPath);

        var pruneRanDuringExport = false;
        var result = await HistoryAudioExportWorkflow.ExportAdmittedAudioAsync(
            entryA.Id,
            destinationPath,
            approvedStamp,
            archive,
            store.GetAsync,
            cleanupEmptyPlaceholderOnFailure: true,
            hooks: new HistoryAudioExportHooks(
                BeforePublishAsync: () =>
                {
                    var second = archive.SaveForEntry(Guid.NewGuid(), audio)!;
                    archive.PruneRetention(keepFileName: second.FileName);
                    pruneRanDuringExport = true;
                    return Task.CompletedTask;
                })).WaitAsync(TestTimeout);

        Assert.True(pruneRanDuringExport);
        Assert.Equal(HistoryAudioExportOutcome.Succeeded, result.Outcome);
        Assert.Equal(Path.GetFullPath(destinationPath), result.DestinationPath);
        Assert.NotNull(archive.ResolveExistingPath(savedA.FileName));

        var sourceBytes = await File.ReadAllBytesAsync(archive.ResolveExistingPath(savedA.FileName)!);
        var exportedBytes = await File.ReadAllBytesAsync(destinationPath);
        Assert.Equal(sourceBytes, exportedBytes);
        Assert.Empty(Directory.EnumerateFiles(exportDir, "*.tmp"));
    }

    [Fact]
    public async Task HistoryAudioExportWorkflowAbortsSafelyWhenSourceDisappearsOrChangesWithoutTouchingDestination()
    {
        using var temp = new TempFolder();
        var recordingsDir = Path.Combine(temp.Path, "recordings");
        var exportDir = Path.Combine(temp.Path, "exports");
        Directory.CreateDirectory(exportDir);

        var archive = new LocalDictationAudioArchive(recordingsDir);
        var audio = new CapturedAudio(DictationSessionId.Create(), new float[1600], 16_000, 1);
        var entry = DictationHistoryEntry.Create(SampleTime, "Export target", "parakeet", false, true);
        var saved = archive.SaveForEntry(entry.Id, audio)!;
        entry = entry with { AudioFileName = saved.FileName, AudioDurationMs = saved.DurationMs };

        var existingDest = Path.Combine(exportDir, "existing.wav");
        var originalBytes = "original-file-content"u8.ToArray();
        await File.WriteAllBytesAsync(existingDest, originalBytes);

        // Case 1: Source WAV deleted before publish.
        var store = new InMemoryLookupHistoryStore([entry]);
        var deletedResult = await HistoryAudioExportWorkflow.ExportAdmittedAudioAsync(
            entry.Id,
            existingDest,
            ExportFileStamp.Capture(existingDest),
            archive,
            store.GetAsync,
            hooks: new HistoryAudioExportHooks(
                BeforePublishAsync: () =>
                {
                    archive.DeleteFile(saved.FileName);
                    return Task.CompletedTask;
                })).WaitAsync(TestTimeout);

        Assert.Equal(HistoryAudioExportOutcome.SourceChangedDuringExport, deletedResult.Outcome);
        Assert.True(deletedResult.SourceMissingFromArchive);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(existingDest));
        Assert.Empty(Directory.EnumerateFiles(exportDir, "*.tmp"));

        // Case 2: Source WAV recreated/modified mid-export.
        var savedAgain = archive.SaveForEntry(entry.Id, audio)!;
        var sourcePath = archive.ResolveExistingPath(savedAgain.FileName)!;
        var placeholderDest = Path.Combine(exportDir, "picker-placeholder.wav");
        await File.WriteAllBytesAsync(placeholderDest, []);

        var modifiedResult = await HistoryAudioExportWorkflow.ExportAdmittedAudioAsync(
            entry.Id,
            placeholderDest,
            ExportFileStamp.Capture(placeholderDest),
            archive,
            store.GetAsync,
            cleanupEmptyPlaceholderOnFailure: true,
            hooks: new HistoryAudioExportHooks(
                BeforePublishAsync: () =>
                {
                    using (var fs = new FileStream(sourcePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                    {
                        fs.Write("extra"u8);
                    }
                    File.SetLastWriteTimeUtc(sourcePath, DateTime.UtcNow.AddSeconds(5));
                    return Task.CompletedTask;
                })).WaitAsync(TestTimeout);

        Assert.Equal(HistoryAudioExportOutcome.SourceChangedDuringExport, modifiedResult.Outcome);
        Assert.False(modifiedResult.SourceMissingFromArchive);
        Assert.False(File.Exists(placeholderDest));
        Assert.Empty(Directory.EnumerateFiles(exportDir, "*.tmp"));
    }

    [Fact]
    public async Task HistoryAudioExportWorkflowDetectsDestinationMutationBeforePublishAndPreservesExternalFile()
    {
        using var temp = new TempFolder();
        var recordingsDir = Path.Combine(temp.Path, "recordings");
        var exportDir = Path.Combine(temp.Path, "exports");
        Directory.CreateDirectory(exportDir);

        var archive = new LocalDictationAudioArchive(recordingsDir);
        var audio = new CapturedAudio(DictationSessionId.Create(), new float[1600], 16_000, 1);
        var entry = DictationHistoryEntry.Create(SampleTime, "Export race", "parakeet", false, true);
        var saved = archive.SaveForEntry(entry.Id, audio)!;
        entry = entry with { AudioFileName = saved.FileName, AudioDurationMs = saved.DurationMs };

        var destPath = Path.Combine(exportDir, "raced.wav");
        var approvedStamp = ExportFileStamp.Capture(destPath); // Non-existent when approved
        var externalBytes = "written-by-another-app"u8.ToArray();

        var store = new InMemoryLookupHistoryStore([entry]);
        var result = await HistoryAudioExportWorkflow.ExportAdmittedAudioAsync(
            entry.Id,
            destPath,
            approvedStamp,
            archive,
            store.GetAsync,
            hooks: new HistoryAudioExportHooks(
                BeforePublishAsync: () => File.WriteAllBytesAsync(destPath, externalBytes))).WaitAsync(TestTimeout);

        Assert.Equal(HistoryAudioExportOutcome.DestinationChangedDuringExport, result.Outcome);
        Assert.Equal(externalBytes, await File.ReadAllBytesAsync(destPath));
        Assert.Empty(Directory.EnumerateFiles(exportDir, "*.tmp"));
    }

    [Fact]
    public async Task HistoryAudioExportWorkflowRestoresDisplacedOriginalOrPreservesSiblingWhenReplaceFails()
    {
        using var temp = new TempFolder();
        var recordingsDir = Path.Combine(temp.Path, "recordings");
        var exportDir = Path.Combine(temp.Path, "exports");
        Directory.CreateDirectory(exportDir);

        var archive = new LocalDictationAudioArchive(recordingsDir);
        var audio = new CapturedAudio(DictationSessionId.Create(), new float[1600], 16_000, 1);
        var entry = DictationHistoryEntry.Create(SampleTime, "Rollback test", "parakeet", false, true);
        var saved = archive.SaveForEntry(entry.Id, audio)!;
        entry = entry with { AudioFileName = saved.FileName, AudioDurationMs = saved.DurationMs };

        var destPath = Path.Combine(exportDir, "replace-me.wav");
        var originalBytes = "previous-existing-wav"u8.ToArray();
        await File.WriteAllBytesAsync(destPath, originalBytes);

        var store = new InMemoryLookupHistoryStore([entry]);

        // 1. Original displaced to backupPath before IOException -> workflow restores original back to destPath.
        var restoredResult = await HistoryAudioExportWorkflow.ExportAdmittedAudioAsync(
            entry.Id,
            destPath,
            ExportFileStamp.Capture(destPath),
            archive,
            store.GetAsync,
            hooks: new HistoryAudioExportHooks(
                PublishOverrideAsync: (_, destination, backup) =>
                {
                    File.Move(destination, backup!, overwrite: false);
                    throw new IOException("Simulated publish failure after displace.");
                })).WaitAsync(TestTimeout);

        Assert.Equal(HistoryAudioExportOutcome.WriteFailed, restoredResult.Outcome);
        Assert.Null(restoredResult.PreservedOriginalBackupPath);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(destPath));
        Assert.Empty(Directory.EnumerateFiles(exportDir, "*.tmp"));

        // 2. Destination path remains occupied on rollback -> original preserved beside it as "replace-me (original).wav".
        var preservedResult = await HistoryAudioExportWorkflow.ExportAdmittedAudioAsync(
            entry.Id,
            destPath,
            ExportFileStamp.Capture(destPath),
            archive,
            store.GetAsync,
            hooks: new HistoryAudioExportHooks(
                PublishOverrideAsync: async (_, destination, backup) =>
                {
                    File.Move(destination, backup!, overwrite: false);
                    await File.WriteAllBytesAsync(destination, "partial-blocker"u8.ToArray());
                    throw new IOException("Simulated failure leaving blocker at destination.");
                })).WaitAsync(TestTimeout);

        Assert.Equal(HistoryAudioExportOutcome.WriteFailed, preservedResult.Outcome);
        Assert.NotNull(preservedResult.PreservedOriginalBackupPath);
        Assert.True(File.Exists(preservedResult.PreservedOriginalBackupPath!));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(preservedResult.PreservedOriginalBackupPath!));
        Assert.Empty(Directory.EnumerateFiles(exportDir, "*.tmp"));

        // 3. All 99 "(original)" sibling names already exist and destination stays occupied -> backupPath itself
        //    is preserved on disk (never deleted in finally) and surfaced in PreservedOriginalBackupPath.
        var exhaustedDir = Path.Combine(temp.Path, "exports-exhausted");
        Directory.CreateDirectory(exhaustedDir);
        var exhaustedDest = Path.Combine(exhaustedDir, "replace-me.wav");
        await File.WriteAllBytesAsync(exhaustedDest, originalBytes);
        for (var index = 1; index <= 99; index++)
        {
            var suffix = index == 1 ? "original" : $"original {index}";
            await File.WriteAllBytesAsync(Path.Combine(exhaustedDir, $"replace-me ({suffix}).wav"), []);
        }

        var backupPreservedResult = await HistoryAudioExportWorkflow.ExportAdmittedAudioAsync(
            entry.Id,
            exhaustedDest,
            ExportFileStamp.Capture(exhaustedDest),
            archive,
            store.GetAsync,
            hooks: new HistoryAudioExportHooks(
                PublishOverrideAsync: async (_, destination, backup) =>
                {
                    File.Move(destination, backup!, overwrite: false);
                    await File.WriteAllBytesAsync(destination, "partial-blocker"u8.ToArray());
                    throw new IOException("Simulated failure with exhausted fallback names.");
                })).WaitAsync(TestTimeout);

        Assert.Equal(HistoryAudioExportOutcome.WriteFailed, backupPreservedResult.Outcome);
        Assert.NotNull(backupPreservedResult.PreservedOriginalBackupPath);
        Assert.True(File.Exists(backupPreservedResult.PreservedOriginalBackupPath!));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(backupPreservedResult.PreservedOriginalBackupPath!));
        Assert.NotNull(backupPreservedResult.ErrorMessage);
        Assert.Contains(Path.GetFileName(backupPreservedResult.PreservedOriginalBackupPath!), backupPreservedResult.ErrorMessage!, StringComparison.Ordinal);

        // 4. Reject saving inside the internal recordings archive directory (even under a different file name or subfolder).
        var archiveDestSameDir = Path.Combine(recordingsDir, "other-entry.wav");
        var archiveDestSubDir = Path.Combine(recordingsDir, "sub", "exported.wav");
        var sameDirResult = await HistoryAudioExportWorkflow.ExportAdmittedAudioAsync(
            entry.Id,
            archiveDestSameDir,
            default,
            archive,
            store.GetAsync).WaitAsync(TestTimeout);
        var subDirResult = await HistoryAudioExportWorkflow.ExportAdmittedAudioAsync(
            entry.Id,
            archiveDestSubDir,
            default,
            archive,
            store.GetAsync).WaitAsync(TestTimeout);
        Assert.Equal(HistoryAudioExportOutcome.DestinationMatchesSource, sameDirResult.Outcome);
        Assert.Equal(HistoryAudioExportOutcome.DestinationMatchesSource, subDirResult.Outcome);
    }

    [Fact]
    public async Task HistoryAudioExportWorkflowBlocksDuplicateConcurrentExportAndCancelsOnShutdown()
    {
        using var temp = new TempFolder();
        var recordingsDir = Path.Combine(temp.Path, "recordings");
        var exportDir = Path.Combine(temp.Path, "exports");
        Directory.CreateDirectory(exportDir);

        var archive = new LocalDictationAudioArchive(recordingsDir);
        var audio = new CapturedAudio(DictationSessionId.Create(), new float[1600], 16_000, 1);
        var entry = DictationHistoryEntry.Create(SampleTime, "Concurrency test", "parakeet", false, true);
        var saved = archive.SaveForEntry(entry.Id, audio)!;
        entry = entry with { AudioFileName = saved.FileName, AudioDurationMs = saved.DurationMs };

        var workflow = new HistoryAudioExportWorkflow();
        Assert.True(workflow.TryBeginExport(entry.Id, out var firstClaim));
        Assert.NotNull(firstClaim);
        Assert.True(workflow.IsExporting(entry.Id));
        Assert.False(workflow.TryBeginExport(entry.Id, out var duplicateClaim));
        Assert.Null(duplicateClaim);

        var enteredStage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new InMemoryLookupHistoryStore([entry]);
        var destPath = Path.Combine(exportDir, "cancelled.wav");
        await File.WriteAllBytesAsync(destPath, []);

        var exportTask = HistoryAudioExportWorkflow.ExportAdmittedAudioAsync(
            entry.Id,
            destPath,
            ExportFileStamp.Capture(destPath),
            archive,
            store.GetAsync,
            cleanupEmptyPlaceholderOnFailure: true,
            hooks: new HistoryAudioExportHooks(
                BeforeStageCopyAsync: () =>
                {
                    enteredStage.TrySetResult();
                    return Task.Delay(Timeout.Infinite, firstClaim!.Token);
                }),
            cancellationToken: firstClaim!.Token);

        await enteredStage.Task.WaitAsync(TestTimeout);
        workflow.CancelAll();

        var outcome = await exportTask.WaitAsync(TestTimeout);
        Assert.Equal(HistoryAudioExportOutcome.Cancelled, outcome.Outcome);
        Assert.False(File.Exists(destPath));

        firstClaim.Dispose();
        Assert.False(workflow.IsExporting(entry.Id));
        Assert.True(workflow.TryBeginExport(entry.Id, out var nextClaim));
        nextClaim?.Dispose();
    }

    [Fact]
    public void HistorySourceRevealHelperVerifiesOriginalFileAndFormatsMissingErrorClearly()
    {
        using var temp = new TempFolder();
        var existing = Path.Combine(temp.Path, "interview.wav");
        File.WriteAllBytes(existing, [1, 2, 3]);

        var found = HistorySourceRevealHelper.VerifyOriginalFile(existing);
        Assert.True(found.Succeeded);
        Assert.Equal(Path.GetFullPath(existing), found.ResolvedPath);

        File.Delete(existing);
        var missing = HistorySourceRevealHelper.VerifyOriginalFile(existing);
        Assert.False(missing.Succeeded);
        Assert.Null(missing.ResolvedPath);
        Assert.Equal("Original file unavailable", missing.ErrorTitle);
        Assert.Contains("interview.wav", missing.ErrorMessage, StringComparison.Ordinal);

        var relative = HistorySourceRevealHelper.VerifyOriginalFile("relative-only.wav");
        Assert.False(relative.Succeeded);
    }

    [Fact]
    public async Task SqliteHistoryStoreMigratesV1SchemaToV2AndPersistsTargetAppAndSourceFilePath()
    {
        using var temp = new TempFolder();
        var dbPath = Path.Combine(temp.Path, "history.db");
        var recordingsDir = Path.Combine(temp.Path, "recordings");
        var legacyId = Guid.NewGuid();

        try
        {
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
            }.ToString()))
            {
                connection.Open();
                using var cmd = connection.CreateCommand();
                cmd.CommandText =
                    """
                    CREATE TABLE history_meta (key TEXT PRIMARY KEY NOT NULL, value TEXT NOT NULL);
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
                        search_labels TEXT NOT NULL
                    );
                    CREATE INDEX ix_history_created ON history_entries (created_at_utc_ticks DESC);
                    CREATE INDEX ix_history_kind_created ON history_entries (is_file_transcription, created_at_utc_ticks DESC);
                    CREATE INDEX ix_history_expires ON history_entries (expires_at_utc_ticks) WHERE expires_at_utc_ticks IS NOT NULL;
                    CREATE VIRTUAL TABLE history_fts USING fts5(
                        entry_id UNINDEXED,
                        text,
                        original_text,
                        engine_id,
                        polish_model_id,
                        polish_provider_id,
                        search_labels,
                        tokenize='trigram'
                    );
                    PRAGMA user_version = 1;
                    """;
                cmd.ExecuteNonQuery();

                using var insert = connection.CreateCommand();
                insert.CommandText =
                    """
                    INSERT INTO history_entries (
                        id, created_at_utc_ticks, created_at_iso, text, engine_id,
                        was_polished, was_delivered, is_file_transcription, search_labels
                    ) VALUES (
                        $id, $ticks, $iso, 'Legacy v1 entry', 'parakeet', 0, 1, 0, 'Parakeet'
                    );
                    INSERT INTO history_fts (entry_id, text, original_text, engine_id, polish_model_id, polish_provider_id, search_labels)
                    VALUES ($id, 'Legacy v1 entry', '', 'parakeet', '', '', 'Parakeet');
                    """;
                insert.Parameters.AddWithValue("$id", legacyId.ToString("D"));
                insert.Parameters.AddWithValue("$ticks", SampleTime.AddMinutes(-30).UtcTicks);
                insert.Parameters.AddWithValue("$iso", SampleTime.AddMinutes(-30).ToString("O"));
                insert.ExecuteNonQuery();
            }

            SqliteConnection.ClearAllPools();

            using (var store = new SqliteHistoryStore(dbPath, null, recordingsDir))
            {
                var migrated = await store.LoadAsync(30, SampleTime);
                Assert.Equal(HistoryLoadStatus.Loaded, migrated.Status);
                var legacyLoaded = Assert.Single(migrated.Entries);
                Assert.Equal(legacyId, legacyLoaded.Id);
                Assert.Null(legacyLoaded.TargetAppName);
                Assert.Null(legacyLoaded.SourceFilePath);

                var dictation = DictationHistoryEntry.Create(
                    SampleTime,
                    "Draft memo",
                    "parakeet",
                    wasPolished: false,
                    wasDelivered: true,
                    targetAppName: "Notepad");
                var fileEntry = DictationHistoryEntry.Create(
                    SampleTime.AddMinutes(1),
                    "Audio transcript",
                    "whisper:base",
                    wasPolished: false,
                    wasDelivered: true,
                    sourceFilePath: Path.Combine(temp.Path, "board-audio.m4a"));

                Assert.True((await store.AddAsync(dictation, 30, SampleTime.AddMinutes(2))).Succeeded);
                Assert.True((await store.AddAsync(fileEntry, 30, SampleTime.AddMinutes(2))).Succeeded);

                var loadedDictation = await store.GetAsync(dictation.Id);
                var loadedFile = await store.GetAsync(fileEntry.Id);
                Assert.Equal("Notepad", loadedDictation?.TargetAppName);
                Assert.Equal(fileEntry.SourceFilePath, loadedFile?.SourceFilePath);
                Assert.True(HistoryPresenter.IsFileTranscription(loadedFile!));

                var filePage = await store.QueryPageAsync(new HistoryPageQuery(
                    30,
                    SampleTime.AddMinutes(5),
                    Limit: 10,
                    KindFilter: HistoryEntryKindFilter.TranscribeFile));
                Assert.Equal(fileEntry.Id, Assert.Single(filePage.Entries).Id);

                var appSearch = await store.QueryPageAsync(new HistoryPageQuery(
                    30,
                    SampleTime.AddMinutes(5),
                    Limit: 10,
                    SearchQuery: "Notepad"));
                Assert.Equal(dictation.Id, Assert.Single(appSearch.Entries).Id);

                var sourceSearch = await store.QueryPageAsync(new HistoryPageQuery(
                    30,
                    SampleTime.AddMinutes(5),
                    Limit: 10,
                    SearchQuery: "board-audio"));
                Assert.Equal(fileEntry.Id, Assert.Single(sourceSearch.Entries).Id);
            }

            using (var checkVersion = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
            }.ToString()))
            {
                checkVersion.Open();
                using var pragma = checkVersion.CreateCommand();
                pragma.CommandText = "PRAGMA user_version;";
                Assert.Equal(6L, (long)pragma.ExecuteScalar()!);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task SqliteHistoryStoreMigratesSchemaV2ToV3PreservingEntriesAndAddingMeetingIdColumn()
    {
        using var temp = new TempFolder();
        var dbPath = Path.Combine(temp.Path, "history-v2.db");
        try
        {
            var entryId = Guid.NewGuid();
            var createdAt = SampleTime;
            using (var seed = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
            }.ToString()))
            {
                seed.Open();
                using var cmd = seed.CreateCommand();
                cmd.CommandText =
                    """
                    CREATE TABLE history_meta (
                        key TEXT PRIMARY KEY NOT NULL,
                        value TEXT NOT NULL
                    );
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
                        source_file_path TEXT NULL
                    );
                    CREATE VIRTUAL TABLE history_fts USING fts5(
                        entry_id UNINDEXED,
                        text,
                        original_text,
                        engine_id,
                        polish_model_id,
                        polish_provider_id,
                        search_labels,
                        tokenize='trigram'
                    );
                    INSERT INTO history_entries (
                        id, created_at_utc_ticks, created_at_iso, text, engine_id,
                        was_polished, was_delivered, is_file_transcription, search_labels, target_app_name
                    ) VALUES (
                        $id, $ticks, $iso, 'Legacy v2 note', 'parakeet',
                        0, 1, 0, 'legacy', 'Notepad'
                    );
                    INSERT INTO history_fts (entry_id, text, original_text, engine_id, polish_model_id, polish_provider_id, search_labels)
                    VALUES ($id, 'Legacy v2 note', '', 'parakeet', '', '', 'legacy');
                    PRAGMA user_version = 2;
                    """;
                cmd.Parameters.AddWithValue("$id", entryId.ToString("D"));
                cmd.Parameters.AddWithValue("$ticks", createdAt.UtcTicks);
                cmd.Parameters.AddWithValue("$iso", createdAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                cmd.ExecuteNonQuery();
            }

            SqliteConnection.ClearAllPools();

            using (var store = new SqliteHistoryStore(dbPath))
            {
                var loaded = await store.LoadAsync(30, createdAt.AddMinutes(1));
                Assert.Equal(HistoryLoadStatus.Loaded, loaded.Status);
                var legacy = Assert.Single(loaded.Entries);
                Assert.Equal(entryId, legacy.Id);
                Assert.Null(legacy.MeetingId);

                var meetingId = Guid.NewGuid();
                var meetingEntry = DictationHistoryEntry.Create(
                    createdAt.AddMinutes(2),
                    "Migrated v3 meeting",
                    "parakeet",
                    false,
                    false,
                    targetAppName: "Standup",
                    meetingId: meetingId);
                var addResult = await store.AddAsync(meetingEntry, 30, createdAt.AddMinutes(2));
                Assert.True(addResult.Succeeded);

                var meetingPage = await store.QueryPageAsync(new HistoryPageQuery(
                    30,
                    createdAt.AddMinutes(3),
                    10,
                    KindFilter: HistoryEntryKindFilter.Meeting));
                Assert.Equal(meetingEntry.Id, Assert.Single(meetingPage.Entries).Id);
            }

            using (var checkVersion = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
            }.ToString()))
            {
                checkVersion.Open();
                using var pragma = checkVersion.CreateCommand();
                pragma.CommandText = "PRAGMA user_version;";
                Assert.Equal(6L, (long)pragma.ExecuteScalar()!);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task JsonHistoryStoreRoundTripsTargetAppAndSourceFilePathPreservingSchemaVersion3()
    {
        using var temp = new TempFolder();
        var historyPath = Path.Combine(temp.Path, "history.json");
        var recordingsDir = Path.Combine(temp.Path, "recordings");
        using var store = new JsonHistoryStore(historyPath, recordingsDir);

        var entry = DictationHistoryEntry.Create(
            SampleTime,
            "Written inside Slack",
            "parakeet",
            wasPolished: false,
            wasDelivered: true,
            targetAppName: "Slack",
            sourceFilePath: Path.Combine(temp.Path, "voice.wav"));

        Assert.True((await store.AddAsync(entry, 30, SampleTime)).Succeeded);
        var fetched = await store.GetAsync(entry.Id);
        Assert.NotNull(fetched);
        Assert.Equal("Slack", fetched!.TargetAppName);
        Assert.Equal(entry.SourceFilePath, fetched.SourceFilePath);

        var json = await File.ReadAllTextAsync(historyPath, Encoding.UTF8);
        Assert.Contains("\"schemaVersion\": 3", json, StringComparison.Ordinal);
        Assert.Contains("\"targetAppName\": \"Slack\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SessionPersistenceSavesTargetAppNameAndSourceFilePathFromArguments()
    {
        using var temp = new TempFolder();
        var historyPath = Path.Combine(temp.Path, "history.json");
        var recordingsDir = Path.Combine(temp.Path, "recordings");
        using var store = new JsonHistoryStore(historyPath, recordingsDir);

        var persistence = new SessionPersistence(
            new NullRecoveryStore(),
            store,
            new NullLogger(),
            TimeProvider.System,
            () => HistoryPreferences.Default,
            new NullPersistenceEffects());

        var transcript = new Transcript(DictationSessionId.Create(), "Typed in Outlook", "whisper:base", [], DetectedLanguage: "en");
        var sourcePath = Path.Combine(temp.Path, "call.mp3");
        var id = await persistence.SaveHistoryAsync(
            transcript,
            "Typed in Outlook",
            HistoryWriteIntent.FileTranscription(),
            HistorySnippetMask.None,
            targetAppName: "Outlook",
            sourceFilePath: sourcePath);

        Assert.NotNull(id);
        var saved = await store.GetAsync(id!.Value);
        Assert.NotNull(saved);
        Assert.Equal("Outlook", saved!.TargetAppName);
        Assert.Equal(sourcePath, saved.SourceFilePath);
        Assert.True(HistoryPresenter.IsFileTranscription(saved));
    }

    [Fact]
    public async Task FileTranscriptionJobPreservesEngineIdAndDetectedLanguageForHistory()
    {
        var samples = new float[16_000];
        Array.Fill(samples, 0.2f);
        var source = new ArrayAudioSampleSource(samples);

        var env = new FileTranscriptionEnvironment(
            Transcribe: (audio, _) => Task.FromResult(new Transcript(
                audio.SessionId,
                "hello from file",
                "whisper:base",
                [],
                DetectedLanguage: "fr")),
            Finish: (transcript, _) => Task.FromResult(transcript.Text));

        var result = await FileTranscriptionJob.RunAsync(source, env, progress: null, CancellationToken.None);
        Assert.Equal(FileTranscriptionOutcome.Completed, result.Outcome);
        Assert.Equal("whisper:base", result.EngineId);
        Assert.Equal("fr", result.DetectedLanguage);
    }

    private sealed class ArrayAudioSampleSource(float[] samples) : IAudioSampleSource
    {
        private int _position;

        public TimeSpan? Duration { get; } = TimeSpan.FromSeconds(samples.Length / 16_000.0);

        public int Read(Span<float> buffer)
        {
            var count = Math.Min(buffer.Length, samples.Length - _position);
            samples.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
    }

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "EnviousWispr.ExportParityTests",
            Guid.NewGuid().ToString("N"));

        public TempFolder() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }

    private sealed class InMemoryLookupHistoryStore(IEnumerable<DictationHistoryEntry> initial) : IHistoryStore
    {
        private readonly Dictionary<Guid, DictationHistoryEntry> _entries = initial.ToDictionary(e => e.Id);

        public Task<HistoryLoadResult> LoadAsync(int retentionDays, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HistoryLoadResult(_entries.Values.ToArray(), HistoryLoadStatus.Loaded));

        public Task<DictationHistoryEntry?> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_entries.GetValueOrDefault(id));

        public Task<HistoryOperationResult> AddAsync(DictationHistoryEntry entry, int retentionDays, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            _entries[entry.Id] = entry;
            return Task.FromResult(new HistoryOperationResult(true));
        }

        public Task<HistoryOperationResult> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        {
            _entries.Remove(id);
            return Task.FromResult(new HistoryOperationResult(true));
        }

        public Task<HistoryOperationResult> KeepAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HistoryOperationResult(true));

        public Task<HistoryOperationResult> ClearAsync(CancellationToken cancellationToken = default)
        {
            _entries.Clear();
            return Task.FromResult(new HistoryOperationResult(true));
        }
    }

    private sealed class NullRecoveryStore : IRecoveryTextStore
    {
        public Task<RecoveryTextLoadResult> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new RecoveryTextLoadResult(RecoveryTextLoadStatus.Missing));

        public Task<bool> SaveAsync(RecoveryTextRecord record, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<bool> ClearAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class NullPersistenceEffects : ISessionPersistenceEffects
    {
        public void ShowPendingRecovery(RecoveryTextRecord record, bool undoOffered) { }
        public void ClearRecoveredText() { }
        public void NotifyHistoryChanged() { }
    }

    private sealed class NullLogger : IAppLogger
    {
        public void Write(AppLogEntry entry) { }
    }
}
