using System.Globalization;
using System.Security;
using System.Text.Json;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using Microsoft.Data.Sqlite;

namespace EnviousWispr.Services.History;

public sealed partial class SqliteHistoryStore
{
    private HistoryOperationResult AddCore(
        DictationHistoryEntry entry,
        int retentionDays,
        DateTimeOffset now,
        TranscriptTimingSidecar? timingSidecar,
        CancellationToken cancellationToken)
    {
        try
        {
            var connection = EnsureOpenedForMutationCore(out var migrationError, cancellationToken);
            if (connection is null)
            {
                return new HistoryOperationResult(false, migrationError);
            }

            RecoverStagedDeletesIfNeeded(connection);
            var removedAudio = new List<string>();
            using var tx = connection.BeginTransaction();

            // Read any prior audio filename first (ExecuteReader only executes the first statement).
            using (var prevCmd = connection.CreateCommand())
            {
                prevCmd.Transaction = tx;
                prevCmd.CommandText = "SELECT audio_file_name FROM history_entries WHERE id = $id LIMIT 1;";
                prevCmd.Parameters.AddWithValue("$id", entry.Id.ToString("D"));
                if (prevCmd.ExecuteScalar() is string prevAudio
                    && !string.IsNullOrWhiteSpace(prevAudio)
                    && !string.Equals(prevAudio, entry.AudioFileName, StringComparison.OrdinalIgnoreCase))
                {
                    removedAudio.Add(prevAudio);
                }
            }

            using (var deleteOld = connection.CreateCommand())
            {
                deleteOld.Transaction = tx;
                deleteOld.CommandText =
                    """
                    DELETE FROM history_fts WHERE entry_id = $id;
                    DELETE FROM history_entries WHERE id = $id;
                    """;
                deleteOld.Parameters.AddWithValue("$id", entry.Id.ToString("D"));
                deleteOld.ExecuteNonQuery();
            }

            InsertEntryCore(connection, tx, entry);
            tx.Commit();
            InvalidatePruneWatermark();

            if (timingSidecar is not null)
            {
                _timingStore.SaveSynchronously(entry.Id, timingSidecar);
            }

            var (prunedAudio, prunedEntryIds) = EnsurePrunedAndRefreshWatermark(connection, retentionDays, now, forcePruneCheck: true);
            removedAudio.AddRange(prunedAudio);
            DrainPrunedCompanions((removedAudio, prunedEntryIds));
            return new HistoryOperationResult(true);
        }
        catch (Exception exception)
        {
            NoteDamage(exception);
            InvalidateQueryStagedRecovery();
            return MapSaveException(exception);
        }
    }

    private HistoryRepolishUpdateResult ReplaceCore(
        DictationHistoryEntry expected,
        DictationHistoryEntry replacement,
        CancellationToken cancellationToken)
    {
        try
        {
            if (replacement.Id != expected.Id || !replacement.IsValid)
            {
                return HistoryRepolishUpdateResult.Failed(
                    new AppError(AppErrorCode.InvalidData, AppErrorStage.HistorySave, CanRetry: false));
            }

            var openStatus = EnsureInitializedForReadCore(out var connection, out _, cancellationToken);
            if (openStatus is not null)
            {
                return HistoryRepolishUpdateResult.Failed(openStatus.Error);
            }

            var existing = connection is null ? null : GetCore(expected.Id, cancellationToken);
            if (connection is null || existing is null)
            {
                return HistoryRepolishUpdateResult.NotFound();
            }

            if (existing.ExpiresAt is { } expiresAt && expiresAt <= DateTimeOffset.UtcNow)
            {
                return HistoryRepolishUpdateResult.Expired();
            }

            if (existing != expected)
            {
                return HistoryRepolishUpdateResult.Stale();
            }

            using var tx = connection.BeginTransaction();
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText =
                    """
                    UPDATE history_entries
                    SET text = $text,
                        created_at_utc_ticks = $createdTicks,
                        created_at_iso = $createdIso,
                        was_delivered = $wasDelivered,
                        expires_at_utc_ticks = $expiresTicks,
                        expires_at_iso = $expiresIso,
                        audio_file_name = $audioFile,
                        audio_duration_ms = $audioMs,
                        target_app_name = $targetAppName,
                        source_file_path = $sourceFilePath,
                        meeting_id = $meetingId,
                        engine_id = $engineId,
                        was_polished = $wasPolished,
                        original_text = $originalText,
                        language_code = $languageCode,
                        polish_provider_id = $providerId,
                        polish_model_id = $modelId,
                        search_keywords = $searchKeywords,
                        is_file_transcription = $isFile,
                        search_labels = $searchLabels,
                        snippet_mask = $snippetMask,
                        microphone_removed = $microphoneRemoved,
                        spoken_language = $spokenLanguage,
                        speaker_labels = $speakerLabels
                    WHERE id = $id;
                    DELETE FROM history_fts WHERE entry_id = $id;
                    """;
                cmd.Parameters.AddWithValue("$spokenLanguage", (object?)replacement.SpokenLanguageCode ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$speakerLabels", SpeakerLabelsColumn(replacement.Speakers));
                cmd.Parameters.AddWithValue("$id", replacement.Id.ToString("D"));
                cmd.Parameters.AddWithValue("$snippetMask", SnippetMaskColumn(replacement.SnippetMask));
                cmd.Parameters.AddWithValue("$microphoneRemoved", replacement.MicrophoneRemoved ? 1 : 0);
                cmd.Parameters.AddWithValue("$text", replacement.Text);
                cmd.Parameters.AddWithValue("$engineId", replacement.EngineId);
                cmd.Parameters.AddWithValue("$wasPolished", replacement.WasPolished ? 1 : 0);
                cmd.Parameters.AddWithValue("$originalText", (object?)replacement.OriginalText ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$languageCode", (object?)replacement.LanguageCode ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$providerId", (object?)replacement.PolishProviderId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$modelId", (object?)replacement.PolishModelId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$searchKeywords", (object?)replacement.SearchKeywords ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$isFile", HistoryEntryKinds.IsFileTranscription(replacement) ? 1 : 0);
                cmd.Parameters.AddWithValue("$searchLabels", BuildSearchLabels(replacement));
                cmd.Parameters.AddWithValue("$createdTicks", replacement.CreatedAt.UtcTicks);
                cmd.Parameters.AddWithValue("$createdIso", replacement.CreatedAt.ToString("O", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$wasDelivered", replacement.WasDelivered ? 1 : 0);
                cmd.Parameters.AddWithValue("$expiresTicks", replacement.ExpiresAt is { } expiry ? expiry.UtcTicks : DBNull.Value);
                cmd.Parameters.AddWithValue("$expiresIso", replacement.ExpiresAt is { } iso ? iso.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
                cmd.Parameters.AddWithValue("$audioFile", (object?)replacement.AudioFileName ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$audioMs", replacement.AudioDurationMs is { } ms ? ms : DBNull.Value);
                cmd.Parameters.AddWithValue("$targetAppName", (object?)replacement.TargetAppName ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$sourceFilePath", (object?)replacement.SourceFilePath ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$meetingId", replacement.MeetingId is { } meeting ? meeting.ToString("D") : DBNull.Value);
                cmd.ExecuteNonQuery();
            }

            InsertFtsCore(connection, tx, replacement);
            tx.Commit();
            // The entry may now be older, or expire sooner, than any the watermark knows.
            InvalidatePruneWatermark();
            return HistoryRepolishUpdateResult.Updated(replacement);
        }
        catch (Exception exception)
        {
            return HistoryRepolishUpdateResult.Failed(MapSaveException(exception).Error);
        }
    }

    private HistoryRepolishUpdateResult UpdateRepolishedCore(
        Guid id,
        string expectedCurrentText,
        string newText,
        bool wasPolished,
        string? providerId,
        string? modelId,
        CancellationToken cancellationToken)
    {
        try
        {
            var openStatus = EnsureInitializedForReadCore(out var connection, out _, cancellationToken);
            if (openStatus is not null)
            {
                return HistoryRepolishUpdateResult.Failed(openStatus.Error);
            }

            if (connection is null)
            {
                return HistoryRepolishUpdateResult.NotFound();
            }

            var existing = GetCore(id, cancellationToken);
            if (existing is null)
            {
                return HistoryRepolishUpdateResult.NotFound();
            }

            if (existing.ExpiresAt is { } expiresAt && expiresAt <= DateTimeOffset.UtcNow)
            {
                return HistoryRepolishUpdateResult.Expired();
            }

            if (!string.Equals(existing.Text, expectedCurrentText, StringComparison.Ordinal))
            {
                return HistoryRepolishUpdateResult.Stale();
            }

            // A polish works from the words as they were spoken, so a translation goes with the old text.
            var translationGone = existing.SpokenLanguageCode is not null && existing.OriginalText is not null;
            var updated = existing with
            {
                Text = newText,
                WasPolished = wasPolished,
                OriginalText = existing.OriginalText ?? existing.Text,
                PolishProviderId = providerId,
                PolishModelId = modelId,
                LanguageCode = translationGone ? existing.SpokenWordsLanguageCode : existing.LanguageCode,
                SpokenLanguageCode = translationGone ? null : existing.SpokenLanguageCode,
                // Labels belong to the text they were cut from; kept turns would hold the old words.
                Speakers = null,
            };

            if (!updated.IsValid)
            {
                return HistoryRepolishUpdateResult.Failed(
                    new AppError(AppErrorCode.InvalidData, AppErrorStage.HistorySave, CanRetry: false));
            }

            using var tx = connection.BeginTransaction();
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText =
                    """
                    UPDATE history_entries
                    SET text = $text,
                        was_polished = $wasPolished,
                        original_text = $originalText,
                        polish_provider_id = $providerId,
                        polish_model_id = $modelId,
                        search_labels = $searchLabels,
                        language_code = $languageCode,
                        spoken_language = $spokenLanguage,
                        speaker_labels = NULL
                    WHERE id = $id;
                    DELETE FROM history_fts WHERE entry_id = $id;
                    """;
                cmd.Parameters.AddWithValue("$languageCode", (object?)updated.LanguageCode ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$spokenLanguage", (object?)updated.SpokenLanguageCode ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$id", updated.Id.ToString("D"));
                cmd.Parameters.AddWithValue("$text", updated.Text);
                cmd.Parameters.AddWithValue("$wasPolished", updated.WasPolished ? 1 : 0);
                cmd.Parameters.AddWithValue("$originalText", (object?)updated.OriginalText ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$providerId", (object?)updated.PolishProviderId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$modelId", (object?)updated.PolishModelId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$searchLabels", BuildSearchLabels(updated));
                cmd.ExecuteNonQuery();
            }

            InsertFtsCore(connection, tx, updated);
            tx.Commit();
            return HistoryRepolishUpdateResult.Updated(updated);
        }
        catch (Exception exception)
        {
            var err = MapSaveException(exception).Error;
            return HistoryRepolishUpdateResult.Failed(err);
        }
    }

    private (HistoryOperationResult Result, List<Guid> RemovedMeetingIds) DeleteManyCore(
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken)
    {
        try
        {
            var openStatus = EnsureInitializedForReadCore(out var connection, out _, cancellationToken);
            if (openStatus is not null)
            {
                return (new HistoryOperationResult(false, openStatus.Error), []);
            }

            if (connection is null)
            {
                LocalDictationAudioArchive.RecoverStagedDeletes(
                    _recordingsDirectory,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                _audioJournal.DrainPendingAudioDeletes([]);
                return (new HistoryOperationResult(true), []);
            }

            RecoverStagedDeletesIfNeeded(connection);
            var targetIdStrings = ids.Select(id => id.ToString("D")).Distinct(StringComparer.Ordinal).ToArray();
            var targetAudioFiles = CollectAudioFilesForIds(connection, targetIdStrings);
            // Only remove WAVs that will no longer be referenced by any surviving row.
            var remainingAudioFiles = CollectRemainingAudioFilesExcludingIds(connection, targetIdStrings);
            var targetMeetingIds = CollectMeetingIdsForIds(connection, targetIdStrings);
            var remainingMeetingIds = CollectRemainingMeetingIdsExcludingIds(connection, targetIdStrings);
            var removedMeetingIds = ParseUnreferencedMeetingIds(targetMeetingIds, remainingMeetingIds);
            // Before anything goes: a copy that cannot be removed leaves the entries where the person can retry.
            if (!TryRemoveKeptFilesHolding(connection, targetIdStrings))
            {
                return (Failure(AppErrorCode.StorageUnavailable), []);
            }

            var filesToStage = targetAudioFiles
                .Where(file => !remainingAudioFiles.Contains(file))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var deleteError = LocalDictationAudioArchive.TryStageDeletes(
                _recordingsDirectory,
                filesToStage,
                includeAllWaveFiles: false,
                out var stagedDeletes);
            if (deleteError is { } errorCode)
            {
                InvalidateQueryStagedRecovery();
                return (Failure(errorCode, canRetry: errorCode == AppErrorCode.StorageUnavailable), []);
            }

            try
            {
                using var tx = connection.BeginTransaction();
                DeleteEntriesCore(connection, tx, targetIdStrings);
                tx.Commit();
            }
            catch
            {
                LocalDictationAudioArchive.RollbackStagedDeletes(stagedDeletes);
                InvalidateQueryStagedRecovery();
                throw;
            }

            TryEmptyWriteAheadFile(connection);
            LocalDictationAudioArchive.CommitStagedDeletes(
                _recordingsDirectory,
                stagedDeletes,
                cleanRemainingTempFiles: false);
            _audioJournal.DrainPendingAudioDeletes([]);
            _timingStore.DeleteBatch(ids);
            InvalidatePruneWatermark();
            return (new HistoryOperationResult(true), removedMeetingIds);
        }
        catch (Exception exception)
        {
            NoteDamage(exception);
            InvalidateQueryStagedRecovery();
            return (MapSaveException(exception), []);
        }
    }

    private HistoryOperationResult KeepCore(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            var openStatus = EnsureInitializedForReadCore(out var connection, out _, cancellationToken);
            if (openStatus is not null)
            {
                return new HistoryOperationResult(false, openStatus.Error);
            }

            if (connection is null)
            {
                return new HistoryOperationResult(true);
            }

            RecoverStagedDeletesIfNeeded(connection);
            using var tx = connection.BeginTransaction();
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText =
                    """
                    UPDATE history_entries
                    SET expires_at_utc_ticks = NULL,
                        expires_at_iso = NULL
                    WHERE id = $id;
                    """;
                cmd.Parameters.AddWithValue("$id", id.ToString("D"));
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
            InvalidatePruneWatermark();
            return new HistoryOperationResult(true);
        }
        catch (Exception exception)
        {
            NoteDamage(exception);
            InvalidateQueryStagedRecovery();
            return MapSaveException(exception);
        }
    }

    private (HistoryOperationResult Result, List<Guid> RemovedMeetingIds) ClearCore(CancellationToken cancellationToken)
    {
        try
        {
            var openStatus = EnsureInitializedForReadCore(out var connection, out _, cancellationToken);
            if (openStatus is not null)
            {
                return (new HistoryOperationResult(false, openStatus.Error), []);
            }

            if (!RemoveKeptFiles(KeptFiles()))
            {
                return (Failure(AppErrorCode.StorageUnavailable), []);
            }

            if (connection is not null)
            {
                RecoverStagedDeletesIfNeeded(connection);
            }

            IEnumerable<string> targetFiles = connection is not null
                ? CollectAllAudioFiles(connection)
                : Array.Empty<string>();
            var removedMeetingIds = connection is not null
                ? ParseUnreferencedMeetingIds(CollectAllMeetingIds(connection), null)
                : [];
            var deleteError = LocalDictationAudioArchive.TryStageDeletes(
                _recordingsDirectory,
                targetFiles,
                includeAllWaveFiles: true,
                out var stagedDeletes);
            if (deleteError is { } errorCode)
            {
                InvalidateQueryStagedRecovery();
                return (Failure(errorCode, canRetry: errorCode == AppErrorCode.StorageUnavailable), []);
            }

            var timingStageError = _timingStore.TryStageDeleteAll(out var stagedTimings);
            if (timingStageError is { } timingErr)
            {
                LocalDictationAudioArchive.RollbackStagedDeletes(stagedDeletes);
                InvalidateQueryStagedRecovery();
                return (Failure(timingErr, canRetry: timingErr == AppErrorCode.StorageUnavailable), []);
            }

            if (connection is not null)
            {
                try
                {
                    using var tx = connection.BeginTransaction();
                    using (var cmd = connection.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        // The search index is thrown away, not emptied row by row: erasing each row's words is
                        // slow, and dropping the tables erases every page they held.
                        cmd.CommandText =
                            $"""
                            DROP TABLE IF EXISTS history_fts;
                            {SearchIndexSql}
                            DELETE FROM history_entries;
                            """;
                        cmd.ExecuteNonQuery();
                    }

                    tx.Commit();
                }
                catch
                {
                    LocalDictationAudioArchive.RollbackStagedDeletes(stagedDeletes);
                    TranscriptTimingStore.RollbackStagedDeletes(stagedTimings);
                    InvalidateQueryStagedRecovery();
                    throw;
                }
            }

            LocalDictationAudioArchive.CommitStagedDeletes(
                _recordingsDirectory,
                stagedDeletes,
                cleanRemainingTempFiles: true);
            var timingCommitError = _timingStore.CommitStagedDeletes(stagedTimings);
            _audioJournal.DeletePendingDeletesManifest();
            InvalidatePruneWatermark();
            if (_legacyJsonPath is not null)
            {
                TryDeleteFileQuietly(_legacyJsonPath);
            }

            if (connection is not null)
            {
                TryEmptyWriteAheadFile(connection);
            }

            if (timingCommitError is { } commitErr)
            {
                return (Failure(commitErr, canRetry: commitErr == AppErrorCode.StorageUnavailable), removedMeetingIds);
            }

            return (new HistoryOperationResult(true), removedMeetingIds);
        }
        catch (Exception exception)
        {
            NoteDamage(exception);
            InvalidateQueryStagedRecovery();
            return (MapSaveException(exception), []);
        }
    }

    private static bool EntryExistsCore(SqliteConnection connection, SqliteTransaction tx, Guid id)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM history_entries WHERE id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", id.ToString("D"));
        return cmd.ExecuteScalar() is not null;
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
    }

    /// <summary>
    /// Every removal History makes on its own: past the keep time or expired. A meeting's entry is never a
    /// candidate: a meeting goes only when the person deletes it.
    /// </summary>
    private (List<string> RemovedAudio, List<Guid> RemovedEntryIds) PruneExpiredAndOverflowCore(
        SqliteConnection connection,
        int retentionDays,
        DateTimeOffset now)
    {
        var nowTicks = now.UtcTicks;
        var hasCutoff = retentionDays > 0;
        var cutoffTicks = hasCutoff ? (now - TimeSpan.FromDays(retentionDays)).UtcTicks : long.MinValue;

        // The unary plus keeps SQLite on the date indexes. Without it the index on meeting_id wins and every
        // save walks the whole history.
        var expired = hasCutoff
            ? "(expires_at_utc_ticks IS NOT NULL AND expires_at_utc_ticks <= $nowTicks) OR created_at_utc_ticks < $cutoffTicks"
            : "expires_at_utc_ticks IS NOT NULL AND expires_at_utc_ticks <= $nowTicks";
        var removableExpired = $"+meeting_id IS NULL AND ({expired})";

        var needsPrune = false;
        using (var checkCmd = connection.CreateCommand())
        {
            checkCmd.CommandText = $"SELECT EXISTS(SELECT 1 FROM history_entries WHERE {removableExpired});";
            checkCmd.Parameters.AddWithValue("$nowTicks", nowTicks);
            if (hasCutoff)
            {
                checkCmd.Parameters.AddWithValue("$cutoffTicks", cutoffTicks);
            }

            needsPrune = Convert.ToInt64(checkCmd.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
        }

        if (!needsPrune)
        {
            return ([], []);
        }

        var doomedIds = new List<string>();
        var candidateAudio = new List<string>();
        using var tx = connection.BeginTransaction();

        using (var expiredCmd = connection.CreateCommand())
        {
            expiredCmd.Transaction = tx;
            expiredCmd.CommandText = $"SELECT id, audio_file_name FROM history_entries WHERE {removableExpired};";
            expiredCmd.Parameters.AddWithValue("$nowTicks", nowTicks);
            if (hasCutoff)
            {
                expiredCmd.Parameters.AddWithValue("$cutoffTicks", cutoffTicks);
            }

            using var reader = expiredCmd.ExecuteReader();
            while (reader.Read())
            {
                doomedIds.Add(reader.GetString(0));
                if (!reader.IsDBNull(1))
                {
                    candidateAudio.Add(reader.GetString(1));
                }
            }
        }

        DeleteEntriesCore(connection, tx, doomedIds);
        tx.Commit();
        TryEmptyWriteAheadFile(connection);

        var removedEntryIds = new List<Guid>(doomedIds.Count);
        foreach (var idText in doomedIds)
        {
            if (Guid.TryParse(idText, out var parsedId))
            {
                removedEntryIds.Add(parsedId);
            }
        }

        if (candidateAudio.Count == 0)
        {
            return ([], removedEntryIds);
        }

        var survivingAudio = CollectAllAudioFiles(connection);
        var removedAudioFiles = candidateAudio
            .Where(file => !survivingAudio.Contains(file))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return (removedAudioFiles, removedEntryIds);
    }

    // ONE STATEMENT FOR ALL OF THEM: the search index has no index on the entry id, so each statement reads all
    // of it. One per entry made deleting a few thousand take minutes. One value too, so no parameter limit.
    //
    // MANY AT ONCE BUILD THE INDEX AGAIN FROM WHAT IS LEFT (#807). Erasing costs a few milliseconds for each
    // entry that goes; building again costs by the text that stays. Measured, erasing against building again, in
    // seconds: 27,000 short entries, 200 gone 0.85 and 0.87, 1,000 gone 3.3 and 0.9, all gone 61 and 1.4; 5,000,
    // 50 gone 0.19 and 0.13, all gone 7.5 and 0.23. See CostsLessToRebuild. What the old index held is freed, and
    // freed pages are wiped. Saves can leave an older copy of a row in the unused part of a page, which a delete
    // does not reach: the idle cleaning is asked for again, and takes those out too.
    private static void DeleteEntriesCore(SqliteConnection connection, SqliteTransaction tx, IReadOnlyCollection<string> ids)
    {
        var json = JsonSerializer.Serialize(ids);
        var rebuild = CostsLessToRebuild(connection, tx, ids.Count, json);
        const string delete =
            """
            DELETE FROM history_fts WHERE entry_id IN (SELECT value FROM json_each($ids));
            DELETE FROM history_entries WHERE id IN (SELECT value FROM json_each($ids));
            """;
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        // The setting is kept in the file. It is off only inside this transaction: a failure or a closed app
        // undoes it with the rest.
        cmd.CommandText = rebuild
            ? $"""
              INSERT INTO history_fts (history_fts, rank) VALUES ('secure-delete', 0);
              {delete}
              INSERT INTO history_fts (history_fts) VALUES ('rebuild');
              INSERT INTO history_fts (history_fts, rank) VALUES ('secure-delete', 1);
              DELETE FROM history_meta WHERE key = '{DeletedTextRemovedKey}';
              """
            : delete;
        cmd.Parameters.AddWithValue("$ids", json);
        cmd.ExecuteNonQuery();
    }

    // One entry erased costs about what 75,000 bytes of kept text cost to index again, a row itself counting as
    // 300. Long transcripts that stay make building again the slower way, however many short ones go. Under 20
    // entries it is never worth looking.
    private static bool CostsLessToRebuild(SqliteConnection connection, SqliteTransaction tx, int going, string ids)
    {
        if (going < 20)
        {
            return false;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            SELECT IFNULL(SUM(octet_length(text) + IFNULL(octet_length(original_text), 0) + 300), 0)
            FROM history_entries WHERE id NOT IN (SELECT value FROM json_each($ids));
            """;
        cmd.Parameters.AddWithValue("$ids", ids);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) <= going * 75_000L;
    }

    private static void InsertEntryCore(
        SqliteConnection connection,
        SqliteTransaction tx,
        DictationHistoryEntry entry,
        string? keptSearchLabels = null)
    {
        var searchLabels = keptSearchLabels ?? BuildSearchLabels(entry);
        var isFile = HistoryEntryKinds.IsFileTranscription(entry) ? 1 : 0;

        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText =
                """
                INSERT INTO history_entries (
                    id, created_at_utc_ticks, created_at_iso, text, engine_id,
                    was_polished, was_delivered, expires_at_utc_ticks, expires_at_iso,
                    original_text, language_code, polish_provider_id, polish_model_id,
                    audio_file_name, audio_duration_ms, is_file_transcription, search_labels,
                    target_app_name, source_file_path, meeting_id, search_keywords, snippet_mask,
                    microphone_removed, spoken_language, speaker_labels
                ) VALUES (
                    $id, $createdTicks, $createdIso, $text, $engineId,
                    $wasPolished, $wasDelivered, $expiresTicks, $expiresIso,
                    $originalText, $languageCode, $providerId, $modelId,
                    $audioFile, $audioMs, $isFile, $searchLabels,
                    $targetAppName, $sourceFilePath, $meetingId, $searchKeywords, $snippetMask,
                    $microphoneRemoved, $spokenLanguage, $speakerLabels
                );
                """;
            cmd.Parameters.AddWithValue("$spokenLanguage", (object?)entry.SpokenLanguageCode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$speakerLabels", SpeakerLabelsColumn(entry.Speakers));
            cmd.Parameters.AddWithValue("$id", entry.Id.ToString("D"));
            cmd.Parameters.AddWithValue("$createdTicks", entry.CreatedAt.UtcTicks);
            cmd.Parameters.AddWithValue("$createdIso", entry.CreatedAt.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$text", entry.Text);
            cmd.Parameters.AddWithValue("$engineId", entry.EngineId);
            cmd.Parameters.AddWithValue("$wasPolished", entry.WasPolished ? 1 : 0);
            cmd.Parameters.AddWithValue("$wasDelivered", entry.WasDelivered ? 1 : 0);
            cmd.Parameters.AddWithValue("$expiresTicks", entry.ExpiresAt is { } exp ? exp.UtcTicks : DBNull.Value);
            cmd.Parameters.AddWithValue("$expiresIso", entry.ExpiresAt is { } expIso ? expIso.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
            cmd.Parameters.AddWithValue("$originalText", (object?)entry.OriginalText ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$languageCode", (object?)entry.LanguageCode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$providerId", (object?)entry.PolishProviderId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$modelId", (object?)entry.PolishModelId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$audioFile", (object?)entry.AudioFileName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$audioMs", entry.AudioDurationMs is { } ms ? ms : DBNull.Value);
            cmd.Parameters.AddWithValue("$isFile", isFile);
            cmd.Parameters.AddWithValue("$searchLabels", searchLabels);
            cmd.Parameters.AddWithValue("$targetAppName", (object?)entry.TargetAppName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sourceFilePath", (object?)entry.SourceFilePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$meetingId", entry.MeetingId is { } meetingId ? meetingId.ToString("D") : DBNull.Value);
            cmd.Parameters.AddWithValue("$searchKeywords", (object?)entry.SearchKeywords ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$snippetMask", SnippetMaskColumn(entry.SnippetMask));
            cmd.Parameters.AddWithValue("$microphoneRemoved", entry.MicrophoneRemoved ? 1 : 0);
            cmd.ExecuteNonQuery();
        }

        InsertFtsCore(connection, tx, entry, searchLabels);
    }

    private static void InsertFtsCore(
        SqliteConnection connection,
        SqliteTransaction tx,
        DictationHistoryEntry entry,
        string? precomputedSearchLabels = null)
    {
        var searchLabels = precomputedSearchLabels ?? BuildSearchLabels(entry);
        using var fts = connection.CreateCommand();
        fts.Transaction = tx;
        fts.CommandText =
            """
            INSERT INTO history_fts (
                entry_id, text, original_text, engine_id, polish_model_id, polish_provider_id, search_labels
            ) VALUES (
                $id, $text, $originalText, $engineId, $modelId, $providerId, $searchLabels
            );
            """;
        fts.Parameters.AddWithValue("$id", entry.Id.ToString("D"));
        fts.Parameters.AddWithValue("$text", entry.Text);
        fts.Parameters.AddWithValue("$originalText", entry.OriginalText ?? string.Empty);
        fts.Parameters.AddWithValue("$engineId", entry.EngineId);
        fts.Parameters.AddWithValue("$modelId", entry.PolishModelId ?? string.Empty);
        fts.Parameters.AddWithValue("$providerId", entry.PolishProviderId ?? string.Empty);
        fts.Parameters.AddWithValue("$searchLabels", searchLabels);
        fts.ExecuteNonQuery();
    }

    private static HashSet<string> CollectAllAudioFiles(SqliteConnection connection)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT audio_file_name FROM history_entries WHERE audio_file_name IS NOT NULL;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var file = reader.GetString(0);
            if (!string.IsNullOrWhiteSpace(file))
            {
                files.Add(file);
            }
        }

        return files;
    }

    private static List<string> CollectAudioFilesForIds(SqliteConnection connection, IReadOnlyList<string> ids)
    {
        var files = new List<string>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT audio_file_name FROM history_entries WHERE id = $id AND audio_file_name IS NOT NULL;";
        var idParam = cmd.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in ids)
        {
            idParam.Value = id;
            if (cmd.ExecuteScalar() is string file && !string.IsNullOrWhiteSpace(file))
            {
                files.Add(file);
            }
        }

        return files;
    }

    private static HashSet<string> CollectRemainingAudioFilesExcludingIds(
        SqliteConnection connection,
        IReadOnlyList<string> excludedIds)
    {
        var excludedSet = new HashSet<string>(excludedIds, StringComparer.Ordinal);
        var surviving = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT id, audio_file_name FROM history_entries WHERE audio_file_name IS NOT NULL;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (!excludedSet.Contains(reader.GetString(0)))
            {
                var file = reader.GetString(1);
                if (!string.IsNullOrWhiteSpace(file))
                {
                    surviving.Add(file);
                }
            }
        }

        return surviving;
    }

    private static HashSet<string> CollectAllMeetingIds(SqliteConnection connection)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT meeting_id FROM history_entries WHERE meeting_id IS NOT NULL;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var value = reader.GetString(0);
            if (!string.IsNullOrWhiteSpace(value))
            {
                ids.Add(value);
            }
        }

        return ids;
    }

    private static List<string> CollectMeetingIdsForIds(SqliteConnection connection, IReadOnlyList<string> ids)
    {
        var meetingIds = new List<string>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT meeting_id FROM history_entries WHERE id = $id AND meeting_id IS NOT NULL;";
        var idParam = cmd.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in ids)
        {
            idParam.Value = id;
            if (cmd.ExecuteScalar() is string meetingId && !string.IsNullOrWhiteSpace(meetingId))
            {
                meetingIds.Add(meetingId);
            }
        }

        return meetingIds;
    }

    private static HashSet<string> CollectRemainingMeetingIdsExcludingIds(
        SqliteConnection connection,
        IReadOnlyList<string> excludedIds)
    {
        var excludedSet = new HashSet<string>(excludedIds, StringComparer.Ordinal);
        var surviving = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT id, meeting_id FROM history_entries WHERE meeting_id IS NOT NULL;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (!excludedSet.Contains(reader.GetString(0)))
            {
                var value = reader.GetString(1);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    surviving.Add(value);
                }
            }
        }

        return surviving;
    }

    private static List<Guid> ParseUnreferencedMeetingIds(
        IEnumerable<string> candidateMeetingIds,
        HashSet<string>? survivingMeetingIds)
    {
        var result = new List<Guid>();
        var seen = new HashSet<Guid>();
        foreach (var value in candidateMeetingIds)
        {
            if (survivingMeetingIds is not null && survivingMeetingIds.Contains(value))
            {
                continue;
            }

            if (Guid.TryParse(value, out var parsed) && parsed != Guid.Empty && seen.Add(parsed))
            {
                result.Add(parsed);
            }
        }

        return result;
    }
}
