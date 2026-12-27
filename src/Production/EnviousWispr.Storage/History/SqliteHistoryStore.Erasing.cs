using System.Globalization;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace EnviousWispr.Services.History;

/// <summary>
/// Deleted means gone from the file. Every connection erases what it frees and the search index takes a deleted
/// row's words out; a file written before that is cleaned once. Ref: #653.
/// </summary>
public sealed partial class SqliteHistoryStore
{
    private const string DeletedTextRemovedKey = "deleted_text_removed";

    private readonly object _cleaningLock = new();
    private CancellationTokenSource? _cleaning;
    private int _waitingForGate;

    // The write-ahead file may still hold pages as they were before a delete: another program was reading as it was to
    // be emptied, or the app stopped between the two. True at start, so it is emptied once. Read under the gate.
    private bool _writeAheadMayHoldDeletedText = true;

    /// <summary>
    /// Takes out of the file the words that were deleted before History erased as it went: the search index is
    /// built again and the file is rewritten. Once per file, and again after a large delete. Anything else that
    /// wants History stops it, and it
    /// never waits for another program, so it does not hold up a save; a stop, a full disk or a locked file
    /// leaves History as it was and it can run again. It also empties a write-ahead file that could not be emptied
    /// after a delete. True when nothing is left to do.
    /// </summary>
    public async Task<bool> RemoveDeletedTextAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            ThrowIfDisposed();
            lock (_cleaningLock)
            {
                _cleaning = stop;
                if (Volatile.Read(ref _waitingForGate) > 0)
                {
                    stop.Cancel();
                }
            }

            return await Task.Run(() => RemoveDeletedTextCore(stop.Token), CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (_cleaningLock)
            {
                _cleaning = null;
            }

            _gate.Release();
        }
    }

    /// <summary>Takes the gate for work a person asked for, stopping the cleaning if it is running.</summary>
    private async Task EnterAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _waitingForGate);
        try
        {
            StopCleaning();
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _waitingForGate);
        }
    }

    private void StopCleaning()
    {
        lock (_cleaningLock)
        {
            _cleaning?.Cancel();
        }
    }

    private bool RemoveDeletedTextCore(CancellationToken stop)
    {
        try
        {
            if (!File.Exists(_databasePath))
            {
                return true;
            }

            var connection = EnsureOpenedForMutationCore(out _, stop);
            if (connection is null)
            {
                return false;
            }

            // Do not wait on another program while holding History: it is tried again another time. SQLite's own wait
            // is off, and the provider's retries, which a new transaction gets too, are cut to a second.
            var usualTimeout = connection.DefaultTimeout;
            connection.DefaultTimeout = 1;
            SetBusyTimeout(connection, 0);
            try
            {
                using (var read = connection.CreateCommand())
                {
                    read.CommandText = "SELECT value FROM history_meta WHERE key = $key;";
                    read.Parameters.AddWithValue("$key", DeletedTextRemovedKey);
                    if (read.ExecuteScalar() is not null)
                    {
                        return !_writeAheadMayHoldDeletedText || TryEmptyWriteAheadFile(connection);
                    }
                }

                // Stops a statement that is already running; the check before each one covers the time between them.
                using var interrupt = stop.Register(() => raw.sqlite3_interrupt(connection.Handle));
                Run("INSERT INTO history_fts (history_fts) VALUES ('rebuild');");
                Run("VACUUM;");
                stop.ThrowIfCancellationRequested();
                if (!TryEmptyWriteAheadFile(connection))
                {
                    return false;
                }

                using var tx = connection.BeginTransaction();
                WriteMeta(connection, tx, DeletedTextRemovedKey, "1");
                tx.Commit();
                return true;
            }
            finally
            {
                connection.DefaultTimeout = usualTimeout;
                SetBusyTimeout(connection, BusyTimeoutMilliseconds);
            }

            void Run(string statement)
            {
                stop.ThrowIfCancellationRequested();
                using var command = connection.CreateCommand();
                command.CommandText = statement;
                command.ExecuteNonQuery();
            }
        }
        catch (Exception exception) when (exception is SqliteException or OperationCanceledException)
        {
            NoteDamage(exception);
            return false;
        }
    }

    /// <summary>
    /// Empties the write-ahead file, which still holds the pages as they were before a delete. False when another
    /// program is reading it: it is tried again while the app is idle.
    /// </summary>
    private bool TryEmptyWriteAheadFile(SqliteConnection connection)
    {
        var emptied = false;
        try
        {
            using var checkpoint = connection.CreateCommand();
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";

            // The first column is 0 when it was emptied; a reader makes it 1, not an error.
            emptied = checkpoint.ExecuteScalar() is 0L;
        }
        catch (SqliteException)
        {
        }

        _writeAheadMayHoldDeletedText = !emptied;
        return emptied;
    }

    private static void SetBusyTimeout(SqliteConnection connection, int milliseconds)
    {
        using var command = connection.CreateCommand();
        command.CommandText = string.Create(CultureInfo.InvariantCulture, $"PRAGMA busy_timeout={milliseconds};");
        command.ExecuteNonQuery();
    }
}
