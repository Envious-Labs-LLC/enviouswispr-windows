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

    /// <summary>
    /// Takes out of the file the words that were deleted before History erased as it went: the search index is
    /// built again and the file is rewritten. Once per file. Anything else that wants History stops it, so it
    /// never holds up a save; a stop, a full disk or a locked file leaves History as it was and it can run
    /// again. True when the file has no more cleaning to do.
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

            using (var read = connection.CreateCommand())
            {
                read.CommandText = "SELECT value FROM history_meta WHERE key = $key;";
                read.Parameters.AddWithValue("$key", DeletedTextRemovedKey);
                if (read.ExecuteScalar() is not null)
                {
                    return true;
                }
            }

            // Stops a statement that is already running; the check before each one covers the time between them.
            using var interrupt = stop.Register(() => raw.sqlite3_interrupt(connection.Handle));
            Run("INSERT INTO history_fts (history_fts) VALUES ('rebuild');");
            Run("VACUUM;");

            // Anything but 0 first: another program is reading, and the pages as they were are still there.
            if (Run("PRAGMA wal_checkpoint(TRUNCATE);") is not 0L)
            {
                return false;
            }

            using var tx = connection.BeginTransaction();
            WriteMeta(connection, tx, DeletedTextRemovedKey, "1");
            tx.Commit();
            return true;

            object? Run(string statement)
            {
                stop.ThrowIfCancellationRequested();
                using var command = connection.CreateCommand();
                command.CommandText = statement;

                // Not the usual half minute of retries against a locked file: it is tried again another time.
                command.CommandTimeout = 1;
                return command.ExecuteScalar();
            }
        }
        catch (Exception exception) when (exception is SqliteException or OperationCanceledException)
        {
            NoteDamage(exception);
            return false;
        }
    }

    private static void TruncateWalQuietly(SqliteConnection connection)
    {
        try
        {
            // The write-ahead file still holds the pages as they were before the delete.
            using var checkpoint = connection.CreateCommand();
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            checkpoint.ExecuteNonQuery();
        }
        catch (SqliteException)
        {
        }
    }
}
