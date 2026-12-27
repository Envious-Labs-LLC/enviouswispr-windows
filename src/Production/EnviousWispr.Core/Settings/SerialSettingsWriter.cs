namespace EnviousWispr.Core.Settings;

/// <summary>Applies settings changes one at a time, each built on what is actually stored.</summary>
/// <remarks>
/// TWO WRITERS EACH SAVING A COMPLETE RECORD IS HOW A CHANGE DISAPPEARS. Every writer in the window
/// built a whole AppSettings and then saved it, so two overlapping saves produced two complete
/// snapshots and whichever finished last silently discarded the other. Saving atomically never
/// helped: each save was atomic AND complete, so it replaced everything the other had just written.
///
/// THE RULE IS TO DERIVE INSIDE THE GATE, WHICH IS WHY THIS TAKES A FUNCTION. A record built before
/// the wait is stale by the time the wait ends, and writing it back is exactly the loss being
/// prevented - so the change is expressed as "what to do to whatever is current" and evaluated once
/// the gate is held.
///
/// IT LIVES HERE RATHER THAN IN THE WINDOW SO THE PROPERTY CAN BE PROVEN. The defect only appears
/// when two saves overlap, which never happens in a test that drives a window one call at a time.
/// </remarks>
/// <summary>What a settings change produced, and what stopped it if anything did.</summary>
/// <param name="Failure">The exception that prevented the save, or null.</param>
/// <param name="Value">What the change worked out while it held the gate.</param>
public readonly record struct SettingsUpdateOutcome<T>(Exception? Failure, T Value);

public sealed class SerialSettingsWriter : IDisposable
{
    private readonly ISettingsStore _store;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Guards admission and the count of operations already inside.</summary>
    /// <remarks>
    /// ADMISSION IS A SEPARATE QUESTION FROM ORDER, WHICH IS WHY THERE ARE TWO LOCKS. The gate makes
    /// saves happen one at a time. This decides whether a save is allowed to join the queue at all -
    /// and without it, a save queued behind the drain woke up to a disposed semaphore, which is a
    /// crash on the way out rather than the tidy finish the drain was added for.
    /// </remarks>
    private readonly object _admission = new();

    private AppSettings _current;
    private int _active;
    private bool _closed;
    private bool _disposed;
    private bool _disposeWhenQuiet;
    private TaskCompletionSource? _quiet;

    public SerialSettingsWriter(ISettingsStore store, AppSettings current)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(current);
        _store = store;
        _current = current;
    }

    /// <summary>The settings as last successfully written.</summary>
    public AppSettings Current => _current;

    /// <summary>Applies a change and saves it, or reports the failure and leaves everything alone.</summary>
    /// <returns>Null when it worked, or the exception that stopped it.</returns>
    public async Task<Exception?> UpdateAsync(
        Func<AppSettings, AppSettings> change,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        var outcome = await UpdateAsync<object?>(
            current => (change(current), null), cancellationToken).ConfigureAwait(false);
        return outcome.Failure;
    }

    /// <summary>Applies a change that also has something to say about what it did.</summary>
    /// <remarks>
    /// THE DECISION AND THE ANSWER BOTH BELONG INSIDE THE GATE. An import works out what it will add
    /// and what it conflicts with, and both of those are questions about the CURRENT words - so
    /// computing them outside means the plan describes a list that may already have changed, and
    /// saving that plan's result then overwrites whatever changed it. Returning the value lets the
    /// caller report what actually happened rather than what it expected to happen.
    /// </remarks>
    public async Task<SettingsUpdateOutcome<T>> UpdateAsync<T>(
        Func<AppSettings, (AppSettings Settings, T Value)> change,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);

        // REGISTERED BEFORE WAITING, so the drain can see it coming. Registering after the wait
        // means the drain can decide nothing is running while somebody is queued behind it.
        lock (_admission)
        {
            if (_closed)
            {
                return new SettingsUpdateOutcome<T>(
                    new ObjectDisposedException(nameof(SerialSettingsWriter)), default!);
            }

            _active++;
        }

        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // CANCELLATION IS NOT A STORAGE FAILURE, and returning it as one made the same
            // cancellation mean different things depending on whether it arrived while waiting or
            // while saving - the first showed "storage is unavailable", the second propagated.
            LeaveAdmission();
            throw;
        }
        catch (ObjectDisposedException exception)
        {
            LeaveAdmission();
            return new SettingsUpdateOutcome<T>(exception, default!);
        }

        try
        {
            var value = await Task.Run(async () =>
            {
                var (next, computed) = change(_current);

                // THE VERY VALUE IT ALREADY HOLDS IS NOT WRITTEN. A change that decided to change nothing - a refused
                // snippet, an import whose list moved under its review - returns the settings it was handed, and
                // saving them would rewrite the file for nothing and could fail a refusal with a storage error.
                if (!ReferenceEquals(next, _current))
                {
                    // NOTED HERE, WHERE EVERY CHANGE PASSES, so no page, sign-in or import can forget it (#665).
                    next = next with
                    {
                        Preferences = next.Preferences with
                        {
                            Polish = next.Preferences.Polish.Remembering(_current.Preferences.Polish),
                            Meetings = next.Preferences.Meetings?.Remembering(_current.Preferences.EffectiveMeetings),
                        },
                    };
                    await _store.SaveAsync(next, cancellationToken).ConfigureAwait(false);
                    _current = next;
                }

                return computed;
            }, cancellationToken).ConfigureAwait(false);

            return new SettingsUpdateOutcome<T>(null, value);
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or UnauthorizedAccessException
                or System.Security.SecurityException)
        {
            // THE STORED VALUE IS NOT ADVANCED ON A FAILURE, so the next change still derives from
            // what is really on disk rather than from something that was never written.
            return new SettingsUpdateOutcome<T>(exception, default!);
        }
        finally
        {
            _gate.Release();
            LeaveAdmission();
        }
    }

    /// <summary>Records that one operation has left, and wakes a waiting drain when none remain.</summary>
    private void LeaveAdmission()
    {
        var disposeNow = false;
        lock (_admission)
        {
            _active--;
            if (_active == 0)
            {
                _quiet?.TrySetResult();

                // THE LAST ONE OUT TURNS THE LIGHTS OFF. Disposing while a write still held the gate
                // made that write's release throw before it could leave - so the count never reached
                // zero and a drain waiting on it never finished. Deferring the disposal to whoever
                // leaves last is what makes those two safe in either order.
                if (_disposeWhenQuiet && !_disposed)
                {
                    _disposed = true;
                    disposeNow = true;
                }
            }
        }

        if (disposeNow)
        {
            _gate.Dispose();
        }
    }

    /// <summary>Waits for any save in progress, then stops accepting new ones.</summary>
    /// <remarks>
    /// AWAITED AT EXIT, NOT DISPOSED DURING TEARDOWN. Synchronous shutdown that disposes the gate
    /// makes an in-flight save release a disposed semaphore; abandoning it instead lets the process
    /// end mid-write. Taking the gate one last time is what proves nothing is still inside it.
    /// </remarks>
    public async Task DrainAsync(CancellationToken cancellationToken = default)
    {
        // ALWAYS MAKE THE THING TO WAIT ON, WHETHER OR NOT SOMEBODY ELSE CLOSED FIRST. The earlier
        // version only created it on the branch that did the closing, so Dispose closing while a
        // save was still running left this with nothing to await - and it returned at once, which is
        // the opposite of draining. The test only covered drain-then-dispose, so it passed.
        TaskCompletionSource waitFor;
        lock (_admission)
        {
            _closed = true;
            _quiet ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_active == 0)
            {
                _quiet.TrySetResult();
            }

            waitFor = _quiet;
        }

        await waitFor.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

        // DISPOSED ONLY ONCE NOTHING IS INSIDE AND NOTHING CAN JOIN. Releasing a waiter into a
        // semaphore that is about to be disposed is the crash this whole arrangement removes.
        lock (_admission)
        {
            if (_disposed)
            {
                return;
            }

            if (_active > 0)
            {
                // Somebody is still inside; the last one out disposes.
                _disposeWhenQuiet = true;
                return;
            }

            _disposed = true;
        }

        _gate.Dispose();
    }

    /// <summary>Closes the writer without waiting. Prefer <see cref="DrainAsync"/>.</summary>
    public void Dispose()
    {
        lock (_admission)
        {
            if (_disposed)
            {
                return;
            }

            _closed = true;
            if (_active > 0)
            {
                // DEFERRED, NOT IMMEDIATE. Disposing the gate under a write in progress makes that
                // write's release throw before it can leave, which strands any drain waiting for it.
                _disposeWhenQuiet = true;
                return;
            }

            _disposed = true;
        }

        _gate.Dispose();
    }
}
