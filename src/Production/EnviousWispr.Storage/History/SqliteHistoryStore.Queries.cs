using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Core.Speakers;
using Microsoft.Data.Sqlite;

namespace EnviousWispr.Services.History;

public sealed partial class SqliteHistoryStore
{
    // In the order ReadEntry reads them.
    private const string EntryColumns =
        "id, created_at_iso, text, engine_id, was_polished, was_delivered, expires_at_iso, original_text, " +
        "language_code, polish_provider_id, polish_model_id, audio_file_name, audio_duration_ms, target_app_name, " +
        "source_file_path, meeting_id, search_keywords, snippet_mask, microphone_removed, spoken_language, speaker_labels";

    private HistoryPageResult QueryPageCore(
        HistoryPageQuery query,
        CancellationToken cancellationToken)
    {
        var openStatus = EnsureInitializedForReadCore(out var connection, out _, cancellationToken);
        if (openStatus is not null)
        {
            return new HistoryPageResult(
                [],
                openStatus.Status,
                0,
                0,
                EmptyDayCounts,
                openStatus.Error);
        }

        if (connection is null)
        {
            return new HistoryPageResult(
                [],
                HistoryLoadStatus.Missing,
                0,
                0,
                EmptyDayCounts);
        }

        try
        {
            EnsureQueryStagedRecoveryOnce(connection);
            var pruned = EnsurePrunedAndRefreshWatermark(connection, query.RetentionDays, query.Now);
            DrainPrunedCompanions(pruned);

            var limit = Math.Max(0, query.Limit);
            var matches = new List<(long Ticks, long Row)>();
            List<DictationHistoryEntry> entries;
            int totalStoredCount;

            // One read transaction, so the matches, the day counts and the page are of the same moment.
            using (var tx = connection.BeginTransaction(deferred: true))
            {
                var whereSql = BuildFilterWhereClause(connection, tx, query, out var parameters);
                using (var matchCmd = connection.CreateCommand())
                {
                    matchCmd.Transaction = tx;
                    matchCmd.CommandText = $"SELECT e.created_at_utc_ticks, e.rowid FROM history_entries e {whereSql};";
                    AddParameters(matchCmd, parameters);
                    using var reader = matchCmd.ExecuteReader();
                    while (reader.Read())
                    {
                        matches.Add((reader.GetInt64(0), reader.GetInt64(1)));
                    }
                }

                // Newest first, and of two from the same instant the one saved later. Sorted here: having SQLite number
                // every match and join the first ones back took longer.
                matches.Sort(static (a, b) => a.Ticks != b.Ticks ? b.Ticks.CompareTo(a.Ticks) : b.Row.CompareTo(a.Row));
                entries = ReadRowsCore(connection, tx, matches.Take(limit).Select(match => match.Row));
                totalStoredCount = string.IsNullOrEmpty(whereSql) ? matches.Count : EntryCount(connection, tx);
                tx.Commit();
            }

            var dayCounts = CountDaysFromUtcTicks(matches.Select(match => match.Ticks), query.LocalTimeZone ?? TimeZoneInfo.Local);

            return new HistoryPageResult(
                entries,
                HistoryLoadStatus.Loaded,
                totalStoredCount,
                matches.Count,
                dayCounts,
                RepairNotice: ReadRepairNotice(connection));
        }
        catch (Exception exception)
        {
            NoteDamage(exception);
            var mapped = MapLoadException(exception);
            return new HistoryPageResult([], mapped.Status, 0, 0, EmptyDayCounts, mapped.Error);
        }
    }

    /// <summary>The entries of these rows, newest first.</summary>
    private static List<DictationHistoryEntry> ReadRowsCore(
        SqliteConnection connection,
        SqliteTransaction tx,
        IEnumerable<long> rows)
    {
        var entries = new List<DictationHistoryEntry>();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        // The plus keeps SQLite from walking the date index to the end to find these few rows in it.
        cmd.CommandText =
            $"""
            SELECT {EntryColumns}
            FROM history_entries
            WHERE rowid IN (SELECT value FROM json_each($rows))
            ORDER BY +created_at_utc_ticks DESC, rowid DESC;
            """;
        cmd.Parameters.AddWithValue("$rows", "[" + string.Join(',', rows) + "]");
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    /// <summary>
    /// The first entry, newest first, that <paramref name="wanted"/> accepts; with <paramref name="id"/>, only
    /// that entry is looked at. Read only that far, so it does not grow with History. The caller has pruned.
    /// </summary>
    private static DictationHistoryEntry? FindEntryCore(
        SqliteConnection connection,
        Guid? id,
        Func<DictationHistoryEntry, bool> wanted)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            $"""
            SELECT {EntryColumns}
            FROM history_entries
            {(id is null ? string.Empty : "WHERE id = $id")}
            ORDER BY created_at_utc_ticks DESC, rowid DESC;
            """;
        if (id is { } only)
        {
            cmd.Parameters.AddWithValue("$id", only.ToString("D"));
        }

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var entry = ReadEntry(reader);
            if (wanted(entry))
            {
                return entry;
            }
        }

        return null;
    }

    private List<Guid> QueryMatchingIdsCore(
        HistoryPageQuery query,
        CancellationToken cancellationToken)
    {
        var openStatus = EnsureInitializedForReadCore(out var connection, out _, cancellationToken);
        if (openStatus is not null || connection is null)
        {
            return [];
        }

        try
        {
            EnsureQueryStagedRecoveryOnce(connection);
            var pruned = EnsurePrunedAndRefreshWatermark(connection, query.RetentionDays, query.Now);
            DrainPrunedCompanions(pruned);
            using var tx = connection.BeginTransaction(deferred: true);
            var whereSql = BuildFilterWhereClause(connection, tx, query, out var parameters);
            var ids = new List<Guid>();
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                $"""
                SELECT e.id
                FROM history_entries e
                {whereSql}
                ORDER BY e.created_at_utc_ticks DESC, e.rowid DESC;
                """;
            AddParameters(cmd, parameters);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (Guid.TryParseExact(reader.GetString(0), "D", out var id) || Guid.TryParse(reader.GetString(0), out id))
                {
                    ids.Add(id);
                }
            }

            return ids;
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException or SecurityException)
        {
            NoteDamage(exception);
            return [];
        }
    }

    private List<string> QueryDistinctTargetAppsCore(
        HistoryEntryKindFilter kindFilter,
        int retentionDays,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var openStatus = EnsureInitializedForReadCore(out var connection, out _, cancellationToken);
        if (openStatus is not null || connection is null)
        {
            return [];
        }

        try
        {
            EnsureQueryStagedRecoveryOnce(connection);
            var pruned = EnsurePrunedAndRefreshWatermark(connection, retentionDays, now);
            DrainPrunedCompanions(pruned);
            var kindClause = kindFilter switch
            {
                HistoryEntryKindFilter.Dictation => "AND is_file_transcription = 0 AND meeting_id IS NULL",
                HistoryEntryKindFilter.TranscribeFile => "AND is_file_transcription = 1 AND meeting_id IS NULL",
                HistoryEntryKindFilter.Meeting => "AND meeting_id IS NOT NULL",
                _ => string.Empty,
            };

            var apps = new List<string>();
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                $"""
                SELECT DISTINCT TRIM(target_app_name) AS app_name
                FROM history_entries
                WHERE target_app_name IS NOT NULL
                  AND LENGTH(TRIM(target_app_name)) > 0
                  {kindClause}
                ORDER BY app_name COLLATE NOCASE ASC;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0))
                {
                    var name = reader.GetString(0).Trim();
                    if (name.Length > 0)
                    {
                        apps.Add(name);
                    }
                }
            }

            return apps;
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException or SecurityException)
        {
            NoteDamage(exception);
            return [];
        }
    }

    private DictationHistoryEntry? GetCore(Guid id, CancellationToken cancellationToken)
    {
        var openStatus = EnsureInitializedForReadCore(out var connection, out _, cancellationToken);
        if (openStatus is not null || connection is null)
        {
            return null;
        }

        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                $"""
                SELECT {EntryColumns}
                FROM history_entries
                WHERE id = $id
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$id", id.ToString("D"));
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadEntry(reader) : null;
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException or SecurityException)
        {
            NoteDamage(exception);
            return null;
        }
    }

    private void EnsureQueryStagedRecoveryOnce(SqliteConnection connection)
    {
        if (Volatile.Read(ref _queryStagedRecoveryDone) != 0)
        {
            return;
        }

        RecoverStagedDeletesIfNeeded(connection);
        Volatile.Write(ref _queryStagedRecoveryDone, 1);
    }

    private static List<DictationHistoryEntry> ReadAllEntriesCore(SqliteConnection connection)
    {
        var entries = new List<DictationHistoryEntry>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            $"""
            SELECT {EntryColumns}
            FROM history_entries
            ORDER BY created_at_utc_ticks DESC, rowid DESC;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    private string BuildFilterWhereClause(
        SqliteConnection connection,
        SqliteTransaction tx,
        HistoryPageQuery query,
        out List<(string Name, object Value)> parameters)
    {
        parameters = [];
        var clauses = new List<string>();

        if (query.KindFilter == HistoryEntryKindFilter.Dictation)
        {
            clauses.Add("e.is_file_transcription = 0 AND e.meeting_id IS NULL");
        }
        else if (query.KindFilter == HistoryEntryKindFilter.TranscribeFile)
        {
            clauses.Add("e.is_file_transcription = 1 AND e.meeting_id IS NULL");
        }
        else if (query.KindFilter == HistoryEntryKindFilter.Meeting)
        {
            clauses.Add("e.meeting_id IS NOT NULL");
        }

        var trimmedApp = (query.AppName ?? string.Empty).Trim();
        if (trimmedApp.Length > 0)
        {
            clauses.Add("TRIM(COALESCE(e.target_app_name, '')) = $appName COLLATE NOCASE");
            parameters.Add(("$appName", trimmedApp));
        }

        if (query.CreatedFromUtc is { } fromUtc)
        {
            clauses.Add("e.created_at_utc_ticks >= $fromUtcTicks");
            parameters.Add(("$fromUtcTicks", fromUtc.UtcTicks));
        }

        if (query.CreatedToUtcExclusive is { } toUtc)
        {
            clauses.Add("e.created_at_utc_ticks < $toUtcTicks");
            parameters.Add(("$toUtcTicks", toUtc.UtcTicks));
        }

        var trimmed = (query.SearchQuery ?? string.Empty).Trim();
        if (trimmed.Length > 0)
        {
            // The index does not know that a Turkish PC's "i" is also "İ" and its "I" also "ı", so there it is asked
            // only for the longest stretch without one. ew_contains below still compares the whole query.
            var indexed = CultureInfo.CurrentCulture.TwoLetterISOLanguageName is "tr" or "az"
                ? trimmed.Split('i', 'I').MaxBy(part => part.Length)!
                : trimmed;
            // Nor does it hold a language's name in the app's language: words from such a name are not asked of it.
            var shownLanguage = LanguageScreenNames.AnyShownNameContains(trimmed);
            // A call's name is worded the same way only in English, so elsewhere meetings are read whatever the index says.
            var shownMeetings = Loc.Language != LocCatalog.English.Language;
            if (!shownLanguage && indexed.Length >= 3 && Ascii.IsValid(trimmed))
            {
                var escapedFtsPhrase = "\"" + indexed.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
                // SQLite fetches the index's hits one by one by their id. For words that are in many entries that
                // reads the table in random order, so the plus makes it walk the table once instead. Same rows.
                var walkTheTable = IndexHitsReach(connection, tx, escapedFtsPhrase, Math.Max(1, EntryCount(connection, tx) / 10));
                var inIndex = $"{(walkTheTable ? "+" : string.Empty)}e.id IN (SELECT entry_id FROM history_fts WHERE history_fts MATCH $ftsQuery)";
                clauses.Add(shownMeetings ? $"(e.meeting_id IS NOT NULL OR {inIndex})" : inIndex);
                parameters.Add(("$ftsQuery", escapedFtsPhrase));
            }

            clauses.Add(
                "(ew_contains(e.text, $q) OR ew_contains(e.original_text, $q) OR ew_contains(e.engine_id, $q) OR ew_contains(e.polish_model_id, $q) OR ew_contains(e.polish_provider_id, $q) OR ew_contains(e.search_labels, $q)"
                + (shownLanguage ? " OR ew_language_shown_contains(e.language_code, $q)" : string.Empty)
                + (shownMeetings ? " OR (e.meeting_id IS NOT NULL AND ew_meeting_shown_contains(e.target_app_name, $q)))" : ")"));
            parameters.Add(("$q", trimmed));
        }

        return clauses.Count == 0
            ? string.Empty
            : "WHERE " + string.Join(" AND ", clauses);
    }

    /// <summary>Whether the search index has at least <paramref name="count"/> hits; it stops counting there.</summary>
    private static bool IndexHitsReach(SqliteConnection connection, SqliteTransaction tx, string ftsQuery, int count)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM (SELECT 1 FROM history_fts WHERE history_fts MATCH $ftsQuery LIMIT $count);";
        cmd.Parameters.AddWithValue("$ftsQuery", ftsQuery);
        cmd.Parameters.AddWithValue("$count", count);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) >= count;
    }

    private int EntryCount(SqliteConnection connection, SqliteTransaction tx) =>
        _pruneWatermarkValid ? _knownEntryCount : ScalarInt(connection, "SELECT COUNT(*) FROM history_entries", tx);

    private static void AddParameters(
        SqliteCommand cmd,
        List<(string Name, object Value)> parameters)
    {
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }
    }

    private static Dictionary<DateOnly, int> CountDaysFromUtcTicks(
        IEnumerable<long> utcTicks,
        TimeZoneInfo zone)
    {
        var counts = new Dictionary<DateOnly, int>();
        foreach (var ticks in utcTicks)
        {
            var dto = new DateTimeOffset(ticks, TimeSpan.Zero);
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(dto, zone).DateTime);
            counts[day] = counts.TryGetValue(day, out var existing) ? existing + 1 : 1;
        }

        return counts;
    }

    private static DictationHistoryEntry ReadEntry(SqliteDataReader reader, int offset = 0)
    {
        var id = Guid.Parse(reader.GetString(offset + 0));
        var createdAt = DateTimeOffset.Parse(reader.GetString(offset + 1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var text = reader.GetString(offset + 2);
        var engineId = reader.GetString(offset + 3);
        var wasPolished = reader.GetInt64(offset + 4) != 0;
        var wasDelivered = reader.GetInt64(offset + 5) != 0;
        DateTimeOffset? expiresAt = reader.IsDBNull(offset + 6)
            ? null
            : DateTimeOffset.Parse(reader.GetString(offset + 6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var originalText = reader.IsDBNull(offset + 7) ? null : reader.GetString(offset + 7);
        var languageCode = reader.IsDBNull(offset + 8) ? null : reader.GetString(offset + 8);
        var providerId = reader.IsDBNull(offset + 9) ? null : reader.GetString(offset + 9);
        var modelId = reader.IsDBNull(offset + 10) ? null : reader.GetString(offset + 10);
        var audioFileName = reader.IsDBNull(offset + 11) ? null : reader.GetString(offset + 11);
        long? audioDurationMs = reader.IsDBNull(offset + 12) ? null : reader.GetInt64(offset + 12);
        var targetAppName = reader.IsDBNull(offset + 13) ? null : reader.GetString(offset + 13);
        var sourceFilePath = reader.IsDBNull(offset + 14) ? null : reader.GetString(offset + 14);
        Guid? meetingId = reader.IsDBNull(offset + 15)
            ? null
            : Guid.TryParse(reader.GetString(offset + 15), out var parsedMeetingId) && parsedMeetingId != Guid.Empty
                ? parsedMeetingId
                : null;
        var searchKeywords = reader.IsDBNull(offset + 16) ? null : reader.GetString(offset + 16);
        var snippetMask = reader.IsDBNull(offset + 17) ? null : ReadSnippetMask(reader.GetString(offset + 17));
        var microphoneRemoved = !reader.IsDBNull(offset + 18) && reader.GetInt64(offset + 18) != 0;
        var spokenLanguage = reader.IsDBNull(offset + 19) ? null : reader.GetString(offset + 19);
        var speakers = reader.IsDBNull(offset + 20)
            ? null
            : ReadSpeakerLabels(reader.GetString(offset + 20), originalText ?? text, text);

        return new DictationHistoryEntry(
            id,
            createdAt,
            text,
            engineId,
            wasPolished,
            wasDelivered,
            expiresAt,
            originalText,
            languageCode,
            providerId,
            modelId,
            audioFileName,
            audioDurationMs,
            targetAppName,
            sourceFilePath,
            meetingId,
            searchKeywords,
            snippetMask,
            microphoneRemoved,
            spokenLanguage,
            speakers);
    }

    /// <summary>Labels that cannot be read, or no longer match the words, are no labels: the words stand.</summary>
    private static SpeakerLabels? ReadSpeakerLabels(string json, string rawText, string shownText)
    {
        try
        {
            return JsonSerializer.Deserialize<SpeakerLabels>(json) is { TextSha256: not null, Turns: not null, Names: not null } labels &&
                labels.Turns.All(turn => turn?.Text is not null) &&
                labels.Describes(rawText, shownText)
                    ? labels
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static object SpeakerLabelsColumn(SpeakerLabels? labels) =>
        labels is null ? DBNull.Value : JsonSerializer.Serialize(labels);

    /// <summary>A column that cannot be read is not the same as no column: nothing may be sent for it.</summary>
    private static HistorySnippetMask ReadSnippetMask(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<HistorySnippetMask>(json) is { Text: not null, Slots: not null } mask &&
                mask.Slots.All(slot => slot is { Sentinel.Length: > 0, Expansion: not null })
                    ? mask
                    : HistorySnippetMask.Unreadable;
        }
        catch (JsonException)
        {
            return HistorySnippetMask.Unreadable;
        }
    }

    private static object SnippetMaskColumn(HistorySnippetMask? mask) =>
        mask is null ? DBNull.Value : JsonSerializer.Serialize(mask);

    internal static string BuildSearchLabels(DictationHistoryEntry entry)
    {
        var sb = new StringBuilder();
        void Append(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            if (sb.Length > 0)
            {
                sb.Append(' ');
            }

            sb.Append(value.Trim());
        }

        if (!string.IsNullOrWhiteSpace(entry.EngineId))
        {
            Append(TranscriptionEngineNames.DisplayName(entry.EngineId));
            if (entry.EngineId.Contains("parakeet", StringComparison.OrdinalIgnoreCase))
            {
                Append(TranscriptionEngineNames.Parakeet);
            }
            else if (entry.EngineId.Contains("whisper", StringComparison.OrdinalIgnoreCase))
            {
                Append(TranscriptionEngineNames.Whisper);
            }
        }

        if (!string.IsNullOrWhiteSpace(entry.PolishModelId))
        {
            var normalizedModel = entry.PolishModelId.Trim().ToLowerInvariant();
            Append(normalizedModel switch
            {
                "eg-1" or "eg1" => "EG-1",
                "eg-1-mini" or "eg1-mini" => "EG-1 Mini",
                "eg-1-micro" or "eg1-micro" => "EG-1 Micro",
                _ => entry.PolishModelId,
            });
        }

        if (!string.IsNullOrWhiteSpace(entry.PolishProviderId))
        {
            var normalizedProvider = entry.PolishProviderId.Trim().ToLowerInvariant();
            Append(normalizedProvider switch
            {
                "eg_one" or "egone" or "enviousegone" => "EG-1",
                "ollama" => "Ollama",
                "openai" => "OpenAI",
                "anthropic" => "Anthropic",
                "gemini" => "Gemini",
                _ => null,
            });
        }

        if (!string.IsNullOrWhiteSpace(entry.LanguageCode))
        {
            Append(LanguageCatalog.DisplayNameFor(entry.LanguageCode));
        }

        if (!string.IsNullOrWhiteSpace(entry.TargetAppName))
        {
            Append(entry.TargetAppName);
        }

        if (!string.IsNullOrWhiteSpace(entry.SearchKeywords))
        {
            Append(entry.SearchKeywords);
        }

        if (!string.IsNullOrWhiteSpace(entry.SourceFilePath))
        {
            Append(Path.GetFileName(entry.SourceFilePath));
        }

        if (entry.MeetingId is not null)
        {
            Append("meeting EnviousMeet");
        }

        // The names a person typed for the voices, so History's search finds them.
        foreach (var named in entry.Speakers?.Names.OrderBy(name => name.Key) ?? Enumerable.Empty<KeyValuePair<int, string>>())
        {
            Append(named.Value);
        }

        return sb.ToString();
    }

    private static int ScalarInt(SqliteConnection connection, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
