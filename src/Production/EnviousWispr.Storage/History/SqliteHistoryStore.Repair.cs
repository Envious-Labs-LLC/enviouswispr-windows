using System.Globalization;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using EnviousWispr.Core.History;
using Microsoft.Data.Sqlite;

namespace EnviousWispr.Services.History;

/// <summary>
/// What happens when SQLite itself says the history file is damaged: a new file is built from everything
/// that still reads, and the damaged one is set aside under a dated name. Nothing is taken for damage but
/// SQLite's "corrupt" and "not a database" codes, seen twice.
/// </summary>
public sealed partial class SqliteHistoryStore
{
    /// <summary>The longest a set-aside file is kept. A shorter History keep time removes it sooner.</summary>
    public const int KeptDamagedFileDays = 30;

    private const int KeptDamagedFileCount = 3;
    private const string StampFormat = "yyyyMMdd-HHmmssfff";
    private const string RepairNoticeKey = "repair_notice";

    // ReadEntry's columns in its order, then the four it derives.
    private static readonly string[] CopiedColumns =
    [
        "id", "created_at_iso", "text", "engine_id", "was_polished", "was_delivered", "expires_at_iso",
        "original_text", "language_code", "polish_provider_id", "polish_model_id", "audio_file_name",
        "audio_duration_ms", "target_app_name", "source_file_path", "meeting_id", "search_keywords",
        "snippet_mask", "microphone_removed", "spoken_language", "speaker_labels", "created_at_utc_ticks", "expires_at_utc_ticks",
        "is_file_transcription", "search_labels",
    ];

    private static readonly string[] DateIndexes =
        ["ix_history_created", "ix_history_kind_created", "ix_history_meeting_id"];

    private const string IdIndex = "sqlite_autoindex_history_entries_1";

    // What SQLite keeps beside a database file. A journal left next to another file would be played into it.
    private static readonly string[] Companions = ["-wal", "-shm", "-journal"];

    private bool _damageSeen;
    private bool _repairTried;
    private bool _keptFilesMayExist = true;

    private string RebuildingPath => _databasePath + ".rebuilding";

    private string DatabaseDirectory => Path.GetDirectoryName(_databasePath) ?? AppContext.BaseDirectory;

    /// <summary>The person closed the repair notice; it is not shown again.</summary>
    public async Task DismissRepairNoticeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await Task.Run(() => DismissRepairNoticeCore(cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void DismissRepairNoticeCore(CancellationToken cancellationToken)
    {
        if (EnsureInitializedForReadCore(out var connection, out _, cancellationToken) is not null || connection is null)
        {
            return;
        }

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM history_meta WHERE key = $key;";
            command.Parameters.AddWithValue("$key", RepairNoticeKey);
            command.ExecuteNonQuery();
        }
        catch (SqliteException)
        {
            // The notice comes back next time; nothing else depends on it.
        }
    }

    private static HistoryRepairNotice ReadRepairNotice(SqliteConnection connection)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM history_meta WHERE key = $key;";
            command.Parameters.AddWithValue("$key", RepairNoticeKey);
            return command.ExecuteScalar() switch
            {
                "repaired" => HistoryRepairNotice.Repaired,
                "restarted" => HistoryRepairNotice.StartedAgain,
                _ => HistoryRepairNotice.None,
            };
        }
        catch (SqliteException)
        {
            // A notice is not worth failing the page over.
            return HistoryRepairNotice.None;
        }
    }

    // A busy, locked, read-only or full file is not a damaged one.
    private void NoteDamage(Exception exception)
    {
        if (exception is SqliteException { SqliteErrorCode: SqliteErrorCorrupt or SqliteErrorNotADb })
        {
            _damageSeen = true;
        }
    }

    /// <summary>
    /// Runs one store operation and repairs the file when SQLite calls it damaged twice in a row. Only an
    /// operation that ends the same when run twice comes through here.
    /// </summary>
    private T Repairing<T>(Func<T> operation)
    {
        _damageSeen = false;
        var result = operation();
        if (!_damageSeen || _repairTried)
        {
            return result;
        }

        // One bad read is not proof: a fresh connection has to say the same.
        CloseConnection();
        _damageSeen = false;
        result = operation();
        if (!_damageSeen)
        {
            return result;
        }

        _repairTried = true;
        return TryRepair() ? operation() : result;
    }

    private bool TryRepair()
    {
        CloseConnection();
        using var oneAtATime = new Mutex(initiallyOwned: false, RepairMutexName());
        var held = false;
        try
        {
            try
            {
                held = oneAtATime.WaitOne(TimeSpan.FromSeconds(5));
            }
            catch (AbandonedMutexException)
            {
                held = true;
            }

            // A read-only file was made so by someone: it is left alone, damaged or not.
            if (!held || !File.Exists(_databasePath) || File.GetAttributes(_databasePath).HasFlag(FileAttributes.ReadOnly))
            {
                return false;
            }

            DeleteUnfinishedBuild();
            BuildReplacement(RebuildingPath);
            File.Move(
                RebuildingPath,
                $"{_databasePath}.rebuilt-{DateTime.UtcNow.ToString(StampFormat, CultureInfo.InvariantCulture)}");
            return FinishPendingSwap();
        }
        catch (Exception)
        {
            // Whatever went wrong, the damaged file is as it was. History stays unavailable and the next
            // start tries again. A half-built file would only take up the space a retry needs.
            TryDeleteUnfinishedBuild();
            return false;
        }
        finally
        {
            if (held)
            {
                oneAtATime.ReleaseMutex();
            }
        }
    }

    private string RepairMutexName() =>
        @"Local\EnviousWispr.HistoryRepair." +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_databasePath.ToUpperInvariant())), 0, 8);

    /// <summary>
    /// A finished replacement says by its name what still has to happen, so every open starts here, before
    /// anything reads or creates history. Nothing is ever moved over an existing file.
    /// </summary>
    private bool FinishPendingSwap()
    {
        try
        {
            if (!Directory.Exists(DatabaseDirectory))
            {
                return true;
            }

            DeleteUnfinishedBuild();
            var prefix = Path.GetFileName(_databasePath) + ".rebuilt-";
            var finished = Directory.EnumerateFiles(DatabaseDirectory, prefix + "*")
                .Order(StringComparer.Ordinal)
                .LastOrDefault();
            if (finished is null)
            {
                return true;
            }

            var kept = KeptPath(Path.GetFileName(finished)[prefix.Length..]);
            foreach (var suffix in Companions.Prepend(string.Empty))
            {
                var live = _databasePath + suffix;
                if (!File.Exists(live))
                {
                    continue;
                }

                if (File.Exists(kept + suffix))
                {
                    return false;
                }

                File.Move(live, kept + suffix);
            }

            File.Move(finished, _databasePath);
            RemoveKeptFiles(KeptFiles().Skip(KeptDamagedFileCount));
            _keptFilesMayExist = true;
            return true;
        }
        catch (Exception exception) when (IsFileError(exception))
        {
            return false;
        }
    }

    private string KeptPath(string stamp) => Path.Combine(
        DatabaseDirectory,
        $"{Path.GetFileNameWithoutExtension(_databasePath)}-damaged-{stamp}{Path.GetExtension(_databasePath)}");

    // Newest first. A file whose name we did not write, such as one a person renamed, is not one of ours.
    private List<(string Path, DateTimeOffset SetAside)> KeptFiles()
    {
        var found = new List<(string Path, DateTimeOffset SetAside)>();
        if (Directory.Exists(DatabaseDirectory))
        {
            var prefix = Path.GetFileNameWithoutExtension(_databasePath) + "-damaged-";
            var extension = Path.GetExtension(_databasePath);
            foreach (var path in Directory.EnumerateFiles(DatabaseDirectory, prefix + "*"))
            {
                var name = Path.GetFileName(path);
                if (name.Length == prefix.Length + StampFormat.Length + extension.Length &&
                    name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) &&
                    DateTimeOffset.TryParseExact(
                        name.AsSpan(prefix.Length, StampFormat.Length),
                        StampFormat,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal,
                        out var setAside))
                {
                    found.Add((path, setAside));
                }
            }
        }

        found.Sort(static (a, b) => b.SetAside.CompareTo(a.SetAside));
        _keptFilesMayExist = found.Count > 0;
        return found;
    }

    /// <summary>Removes set-aside files with their companions. False when one could not be removed.</summary>
    private static bool RemoveKeptFiles(IEnumerable<(string Path, DateTimeOffset SetAside)> files)
    {
        var all = true;
        foreach (var (path, _) in files.ToList())
        {
            try
            {
                // The companions first: while the main file is there, the set is still found.
                foreach (var suffix in Companions)
                {
                    File.Delete(path + suffix);
                }

                File.Delete(path);
            }
            catch (Exception exception) when (IsFileError(exception))
            {
                all = false;
            }
        }

        return all;
    }

    private void RemoveKeptFilesPastTheirTime(int retentionDays, DateTimeOffset now)
    {
        if (!_keptFilesMayExist)
        {
            return;
        }

        var days = retentionDays > 0 ? Math.Min(retentionDays, KeptDamagedFileDays) : KeptDamagedFileDays;
        try
        {
            RemoveKeptFiles(KeptFiles().Where(file => now - file.SetAside >= TimeSpan.FromDays(days)));
        }
        catch (Exception exception) when (IsFileError(exception))
        {
            // Tried again at the next read or save.
        }
    }

    // A set-aside file made after an entry was dictated may still hold it, so deleting the entry removes it.
    private bool TryRemoveKeptFilesHolding(SqliteConnection connection, IReadOnlyList<string> ids)
    {
        if (!_keptFilesMayExist)
        {
            return true;
        }

        var oldest = long.MaxValue;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT created_at_utc_ticks FROM history_entries WHERE id = $id;";
            var id = command.Parameters.Add("$id", SqliteType.Text);
            foreach (var value in ids)
            {
                id.Value = value;
                if (command.ExecuteScalar() is long ticks)
                {
                    oldest = Math.Min(oldest, ticks);
                }
            }
        }

        return RemoveKeptFiles(KeptFiles().Where(file => file.SetAside.UtcTicks > oldest));
    }

    private void TryDeleteUnfinishedBuild()
    {
        try
        {
            DeleteUnfinishedBuild();
        }
        catch (Exception exception) when (IsFileError(exception))
        {
            // Removed before the next build.
        }
    }

    private bool HasKeptFiles()
    {
        try
        {
            return _keptFilesMayExist && KeptFiles().Count > 0;
        }
        catch (Exception exception) when (IsFileError(exception))
        {
            return false;
        }
    }

    // Our own temporary file, left when a build was interrupted.
    private void DeleteUnfinishedBuild()
    {
        foreach (var suffix in Companions.Prepend(string.Empty))
        {
            File.Delete(RebuildingPath + suffix);
        }
    }

    private static bool IsFileError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException;

    // Reads the damaged file and writes everything that still reads into a new, self-contained one.
    private void BuildReplacement(string target)
    {
        using var from = OpenForCopy(_databasePath, SqliteOpenMode.ReadWrite);
        // Without this SQLite refuses a file that was cut short, although most of it still reads.
        Read(from, "PRAGMA writable_schema=ON;", _ => { });
        using var to = OpenForCopy(target, SqliteOpenMode.ReadWriteCreate);
        using var tx = to.BeginTransaction();
        CreateSchema(to, tx);

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var meetings = new HashSet<Guid>();
        CopyEntries(from, to, tx, ids, meetings);
        CopySearchOnlyEntries(from, to, tx, ids, DateTimeOffset.UtcNow);
        var fromDamagedFile = ids.Count;
        AddMeetingEntries(to, tx, meetings);

        Read(from, "SELECT key, value FROM history_meta;", row => WriteMeta(to, tx, row.GetString(0), row.GetString(1)));
        WriteMeta(to, tx, RepairNoticeKey, fromDamagedFile > 0 ? "repaired" : "restarted");
        tx.Commit();
    }

    private static void CopyEntries(
        SqliteConnection from,
        SqliteConnection to,
        SqliteTransaction tx,
        HashSet<string> ids,
        HashSet<Guid> meetings)
    {
        // Row numbers from the table read both ways and from every index: each gets past a bad page the
        // others cannot.
        var rowids = new SortedSet<long>();
        string[] sources =
        [
            "history_entries NOT INDEXED",
            "history_entries NOT INDEXED ORDER BY rowid DESC",
            .. DateIndexes.Append(IdIndex).Select(index => $"history_entries INDEXED BY {index}"),
        ];
        foreach (var source in sources)
        {
            Read(from, $"SELECT rowid FROM {source};", row => rowids.Add(row.GetInt64(0)));
        }

        // A file from an older version lacks the newer columns.
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Read(from, "PRAGMA table_info(history_entries);", row => present.Add(row.GetString(1)));
        var select = string.Join(", ", CopiedColumns.Select(name => present.Count == 0 || present.Contains(name) ? name : "NULL"));

        using var read = from.CreateCommand();
        read.CommandText = $"SELECT {select} FROM history_entries NOT INDEXED WHERE rowid = $rowid;";
        var rowid = read.Parameters.Add("$rowid", SqliteType.Integer);
        using var insert = to.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText =
            $"INSERT INTO history_entries ({string.Join(", ", CopiedColumns)}) " +
            $"VALUES ({string.Join(", ", CopiedColumns.Select(name => "$" + name))});";
        var parameters = CopiedColumns.Select(name => insert.Parameters.AddWithValue("$" + name, DBNull.Value)).ToArray();
        var values = new object[CopiedColumns.Length];
        var createdTicks = Array.IndexOf(CopiedColumns, "created_at_utc_ticks");
        var expiresTicks = Array.IndexOf(CopiedColumns, "expires_at_utc_ticks");
        var isFile = Array.IndexOf(CopiedColumns, "is_file_transcription");
        var searchLabels = Array.IndexOf(CopiedColumns, "search_labels");

        foreach (var number in rowids)
        {
            rowid.Value = number;
            DictationHistoryEntry entry;
            try
            {
                using var reader = read.ExecuteReader();
                if (!reader.Read())
                {
                    continue;
                }

                entry = ReadEntry(reader);
                reader.GetValues(values);
            }
            catch (Exception exception) when (IsUnreadableRow(exception))
            {
                continue;
            }

            if (entry.Text.Length == 0 || !ids.Add(entry.Id.ToString("D")))
            {
                continue;
            }

            // The numbers follow the written dates, so a damaged number does not travel to the new file.
            values[createdTicks] = entry.CreatedAt.UtcTicks;
            if (entry.ExpiresAt is { } expires)
            {
                values[expiresTicks] = expires.UtcTicks;
            }

            if (values[isFile] is DBNull)
            {
                values[isFile] = HistoryEntryKinds.IsFileTranscription(entry) ? 1 : 0;
            }

            var labels = values[searchLabels] as string ?? BuildSearchLabels(entry);
            values[searchLabels] = labels;

            for (var i = 0; i < values.Length; i++)
            {
                parameters[i].Value = values[i];
            }

            insert.ExecuteNonQuery();
            InsertFtsCore(to, tx, entry, labels);
            if (entry.MeetingId is { } meeting)
            {
                meetings.Add(meeting);
            }
        }
    }

    // Rows that only the search copy still holds. One comes back only with its date and its expiry both
    // known, so a cancelled dictation kept for a day can never come back as a permanent one.
    private void CopySearchOnlyEntries(
        SqliteConnection from,
        SqliteConnection to,
        SqliteTransaction tx,
        HashSet<string> ids,
        DateTimeOffset now)
    {
        var rowidOfId = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        Read(from, $"SELECT rowid, id FROM history_entries INDEXED BY {IdIndex};", row => rowidOfId[row.GetString(1)] = row.GetInt64(0));
        var createdOfRowid = new Dictionary<long, long>();
        foreach (var index in DateIndexes)
        {
            Read(from, $"SELECT rowid, created_at_utc_ticks FROM history_entries INDEXED BY {index};", row => createdOfRowid[row.GetInt64(0)] = row.GetInt64(1));
        }

        var expiryOfRowid = new Dictionary<long, long>();
        if (!Read(
                from,
                "SELECT rowid, expires_at_utc_ticks FROM history_entries INDEXED BY ix_history_expires WHERE expires_at_utc_ticks IS NOT NULL;",
                row => expiryOfRowid[row.GetInt64(0)] = row.GetInt64(1)))
        {
            return;
        }

        var copies = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        const string searchCopy = "SELECT c0, c1, c2, c3, c4, c5, c6 FROM history_fts_content";
        void Keep(SqliteDataReader row) => copies[row.GetString(0)] =
            [.. Enumerable.Range(0, 7).Select(i => row.IsDBNull(i) ? string.Empty : row.GetString(i))];
        Read(from, searchCopy + ";", Keep);
        Read(from, searchCopy + " ORDER BY rowid DESC;", Keep);

        foreach (var (key, copy) in copies)
        {
            if (ids.Contains(key) || copy[1].Length == 0 || !Guid.TryParse(key, out var id) ||
                !rowidOfId.TryGetValue(key, out var number) || !createdOfRowid.TryGetValue(number, out var created) ||
                !IsDate(created))
            {
                continue;
            }

            DateTimeOffset? expires = null;
            if (expiryOfRowid.TryGetValue(number, out var ticks))
            {
                // A damaged expiry never becomes "no expiry".
                if (!IsDate(ticks) || ticks <= now.UtcTicks)
                {
                    continue;
                }

                expires = new DateTimeOffset(ticks, TimeSpan.Zero);
            }

            var recording = $"{id:D}.wav";
            var provider = copy[5].Length > 0 ? copy[5] : null;
            InsertEntryCore(
                to,
                tx,
                new DictationHistoryEntry(
                    id,
                    new DateTimeOffset(created, TimeSpan.Zero),
                    copy[1],
                    copy[3],
                    WasPolished: provider is not null,
                    WasDelivered: expires is null,
                    ExpiresAt: expires,
                    OriginalText: copy[2].Length > 0 ? copy[2] : null,
                    PolishProviderId: provider,
                    PolishModelId: copy[4].Length > 0 ? copy[4] : null,
                    AudioFileName: File.Exists(Path.Combine(_recordingsDirectory, recording)) ? recording : null,
                    // Which words came from a snippet is only in the table. Unknown means Polish again sends nothing.
                    SnippetMask: HistorySnippetMask.Unreadable),
                copy[6]);
            ids.Add(key);
        }
    }

    // A saved meeting whose row did not come back gets it from its own folder. A row that came back without
    // its meeting link is replaced, so one meeting never has two.
    private void AddMeetingEntries(SqliteConnection to, SqliteTransaction tx, HashSet<Guid> meetings)
    {
        IReadOnlyList<DictationHistoryEntry> saved;
        try
        {
            saved = _meetingEntries?.Invoke() ?? [];
        }
        catch (Exception)
        {
            // An unreadable meeting folder costs that row, never the repair.
            return;
        }

        foreach (var entry in saved)
        {
            if (entry.MeetingId is not { } meeting || !meetings.Add(meeting))
            {
                continue;
            }

            using (var replaced = to.CreateCommand())
            {
                replaced.Transaction = tx;
                replaced.CommandText =
                    """
                    DELETE FROM history_fts WHERE entry_id = $id;
                    DELETE FROM history_entries WHERE id = $id;
                    """;
                replaced.Parameters.AddWithValue("$id", entry.Id.ToString("D"));
                replaced.ExecuteNonQuery();
            }

            InsertEntryCore(to, tx, entry);
        }
    }

    private static void WriteMeta(SqliteConnection connection, SqliteTransaction tx, string key, string value)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "INSERT OR REPLACE INTO history_meta (key, value) VALUES ($key, $value);";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    private static SqliteConnection OpenForCopy(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
        }.ConnectionString);
        connection.Open();
        return connection;
    }

    private static bool IsDate(long ticks) => ticks >= 0 && ticks <= DateTimeOffset.MaxValue.UtcTicks;

    private static bool IsUnreadableRow(Exception exception) =>
        exception is SqliteException or FormatException or InvalidCastException or InvalidOperationException
            or OverflowException or ArgumentException;

    /// <summary>Hands over every row the query can still give. False when it stopped early.</summary>
    private static bool Read(SqliteConnection connection, string sql, Action<SqliteDataReader> take)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                try
                {
                    take(reader);
                }
                catch (Exception exception) when (exception is InvalidCastException or InvalidOperationException or FormatException)
                {
                }
            }

            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
    }
}
