using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Audio;

/// <summary>
/// Coordinates temporary attenuation, mute, or pause of other playing desktop audio
/// while dictation is active, persisting a crash-safe hold journal before volume/mute
/// mutations so an unexpected termination never leaves user apps muted or quieted.
/// </summary>
public sealed class OtherAudioHoldCoordinator : IAsyncDisposable
{
    public const float TurnDownFactor = 0.5f;
    public const float VolumeTolerance = 0.01f;
    private static readonly TimeSpan OrphanJournalExpiration = TimeSpan.FromDays(7);

    private readonly IOutputAudioSessionController _audioController;
    private readonly IMediaPlaybackController _mediaController;
    private readonly IOtherAudioHoldJournalStore _journalStore;
    private readonly IAppLogger? _logger;
    private readonly TimeProvider _timeProvider;
    private readonly int _excludedProcessId;
    private readonly object _stateLock = new();

    private ActiveHoldState? _activeHold;
    private Task _queueTail = Task.CompletedTask;
    private bool _disposed;

    public OtherAudioHoldCoordinator(
        IOutputAudioSessionController audioController,
        IMediaPlaybackController mediaController,
        IOtherAudioHoldJournalStore journalStore,
        IAppLogger? logger = null,
        TimeProvider? timeProvider = null,
        int? excludedProcessId = null)
    {
        _audioController = audioController ?? throw new ArgumentNullException(nameof(audioController));
        _mediaController = mediaController ?? throw new ArgumentNullException(nameof(mediaController));
        _journalStore = journalStore ?? throw new ArgumentNullException(nameof(journalStore));
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _excludedProcessId = excludedProcessId ?? Environment.ProcessId;
    }

    public Task BeginHoldAsync(OtherAudioBehavior behavior)
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            if (_activeHold is { } staleHold && !staleHold.IsEnding)
            {
                staleHold.MarkEnding();
                _activeHold = null;
                _queueTail = EnqueueWork(_queueTail, () => ExecuteEndHoldAsync(staleHold));
            }

            if (behavior == OtherAudioBehavior.Off)
            {
                return _queueTail;
            }

            var hold = new ActiveHoldState(Guid.NewGuid().ToString("N"), behavior);
            _activeHold = hold;
            _queueTail = EnqueueWork(_queueTail, () => ExecuteBeginHoldAsync(hold));
            return _queueTail;
        }
    }

    public Task EndHoldAsync()
    {
        lock (_stateLock)
        {
            if (_activeHold is not { } hold)
            {
                return _queueTail;
            }

            hold.MarkEnding();
            _activeHold = null;
            _queueTail = EnqueueWork(_queueTail, () => ExecuteEndHoldAsync(hold));
            return _queueTail;
        }
    }

    public Task ReplayOrphanHoldsAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            if (_disposed || cancellationToken.IsCancellationRequested)
            {
                return Task.CompletedTask;
            }

            // Nothing is put back under a hold; the next hold looks for itself before it reads volumes.
            if (_activeHold is not null)
            {
                return _queueTail;
            }

            _queueTail = EnqueueWork(_queueTail, () => ExecuteReplayOrphanHoldsAsync(cancellationToken));
            return _queueTail;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task pending;
        lock (_stateLock)
        {
            if (_disposed)
            {
                pending = _queueTail;
            }
            else
            {
                _disposed = true;
                if (_activeHold is { } hold)
                {
                    hold.MarkEnding();
                    _activeHold = null;
                    _queueTail = EnqueueWork(_queueTail, () => ExecuteEndHoldAsync(hold));
                }

                pending = _queueTail;
            }
        }

        try
        {
            await pending.ConfigureAwait(false);
        }
        catch
        {
            // Shutdown cleanup must never surface background audio errors.
        }
    }

    public static bool ShouldRestoreTurnDownSession(
        HeldAudioSessionRecord record,
        OutputAudioSessionState current)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(current);

        if (!current.Exists)
        {
            return false;
        }

        var expectedVolume = record.AppliedVolume ?? record.IntendedVolume;
        if (!expectedVolume.HasValue)
        {
            return false;
        }

        return MathF.Abs(current.MasterVolume - expectedVolume.Value) <= VolumeTolerance &&
               current.IsMuted == record.OriginalMuted;
    }

    public static bool ShouldRestoreMuteSession(
        HeldAudioSessionRecord record,
        OutputAudioSessionState current)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(current);

        if (!current.Exists)
        {
            return false;
        }

        var expectedMuted = record.AppliedMuted ?? record.IntendedMuted ?? true;
        return current.IsMuted == expectedMuted;
    }

    private static Task EnqueueWork(Task prior, Func<Task> next) =>
        Task.Run(async () =>
        {
            try
            {
                await prior.ConfigureAwait(false);
            }
            catch
            {
                // Preserve strict FIFO progression even if an earlier transition faulted.
            }

            await next().ConfigureAwait(false);
        });

    private async Task ExecuteBeginHoldAsync(ActiveHoldState hold)
    {
        if (hold.IsEnding)
        {
            return;
        }

        if (hold.Behavior == OtherAudioBehavior.Pause)
        {
            await ExecuteBeginPauseHoldAsync(hold).ConfigureAwait(false);
            return;
        }

        await ExecuteBeginAudioSessionHoldAsync(hold).ConfigureAwait(false);
    }

    private async Task ExecuteBeginAudioSessionHoldAsync(ActiveHoldState hold)
    {
        // A program that is back since an earlier hold is still at the level that hold gave it. Putting
        // it right first keeps this hold from remembering that level as the person's own (#649).
        await ExecuteReplayOrphanHoldsAsync(hold.CancellationToken).ConfigureAwait(false);

        IReadOnlyList<OutputAudioSessionSnapshot> snapshots;
        try
        {
            snapshots = await _audioController
                .SnapshotActiveSessionsAsync(_excludedProcessId, hold.CancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (hold.IsEnding)
        {
            return;
        }
        catch
        {
            Log(AppEventCode.OtherAudioHoldFailed);
            return;
        }

        if (hold.IsEnding)
        {
            return;
        }

        var planned = BuildPlannedAudioSessions(hold.Behavior, snapshots);
        if (planned.Count == 0)
        {
            return;
        }

        var initialEntry = new OtherAudioHoldJournalEntry(
            OtherAudioHoldJournalEntry.CurrentSchemaVersion,
            hold.HoldId,
            hold.Behavior,
            _timeProvider.GetUtcNow(),
            planned,
            []);

        // Record-first invariant: persist recovery state before changing any session volume/mute.
        try
        {
            await _journalStore.WriteAsync(initialEntry, hold.CancellationToken).ConfigureAwait(false);
            hold.MarkJournalWritten();
        }
        catch (OperationCanceledException) when (hold.IsEnding)
        {
            await TryDeleteJournalSafeAsync(hold.HoldId).ConfigureAwait(false);
            return;
        }
        catch
        {
            Log(AppEventCode.OtherAudioHoldFailed);
            return;
        }

        if (hold.IsEnding)
        {
            await TryDeleteJournalSafeAsync(hold.HoldId).ConfigureAwait(false);
            return;
        }

        var appliedRecords = new List<HeldAudioSessionRecord>(planned.Count);
        foreach (var record in planned)
        {
            if (hold.IsEnding)
            {
                break;
            }

            var applied = await TryApplySingleAudioRecordAsync(hold.Behavior, record).ConfigureAwait(false);
            if (applied is not null)
            {
                appliedRecords.Add(applied);
            }
        }

        if (appliedRecords.Count == 0)
        {
            await TryDeleteJournalSafeAsync(hold.HoldId).ConfigureAwait(false);
            if (!hold.IsEnding)
            {
                Log(AppEventCode.OtherAudioHoldFailed);
            }

            return;
        }

        var updatedEntry = initialEntry with { AudioSessions = appliedRecords };
        hold.AppliedEntry = updatedEntry;

        if (!hold.IsEnding)
        {
            try
            {
                await _journalStore.WriteAsync(updatedEntry, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Initial planned journal remains valid on disk for crash recovery.
            }

            Log(AppEventCode.OtherAudioHoldApplied);
        }
    }

    private async Task ExecuteBeginPauseHoldAsync(ActiveHoldState hold)
    {
        IReadOnlyList<HeldMediaSessionRecord> pausedSessions;
        try
        {
            pausedSessions = await _mediaController
                .PausePlayingSessionsAsync(_excludedProcessId, hold.CancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (hold.IsEnding)
        {
            return;
        }
        catch
        {
            Log(AppEventCode.OtherAudioHoldFailed);
            return;
        }

        if (pausedSessions.Count == 0)
        {
            return;
        }

        var entry = new OtherAudioHoldJournalEntry(
            OtherAudioHoldJournalEntry.CurrentSchemaVersion,
            hold.HoldId,
            OtherAudioBehavior.Pause,
            _timeProvider.GetUtcNow(),
            [],
            pausedSessions);

        hold.AppliedEntry = entry;

        if (hold.IsEnding)
        {
            return;
        }

        try
        {
            await _journalStore.WriteAsync(entry, CancellationToken.None).ConfigureAwait(false);
            hold.MarkJournalWritten();
        }
        catch
        {
            // Keep in-memory entry so normal EndHoldAsync still resumes paused sessions.
        }

        Log(AppEventCode.OtherAudioHoldApplied);
    }

    private async Task ExecuteEndHoldAsync(ActiveHoldState hold)
    {
        try
        {
            var entry = hold.AppliedEntry;
            if (entry is null)
            {
                if (hold.JournalWritten)
                {
                    await TryDeleteJournalSafeAsync(hold.HoldId).ConfigureAwait(false);
                }

                return;
            }

            var (owed, failed) = await RestoreEntryAsync(entry, CancellationToken.None).ConfigureAwait(false);
            await SettleJournalAsync(entry, owed).ConfigureAwait(false);
            Log(failed ? AppEventCode.OtherAudioHoldFailed : AppEventCode.OtherAudioHoldRestored);
        }
        finally
        {
            hold.Dispose();
        }
    }

    private async Task ExecuteReplayOrphanHoldsAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<OtherAudioHoldJournalEntry> entries;
        try
        {
            entries = await _journalStore.ListAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch
        {
            Log(AppEventCode.OtherAudioHoldFailed);
            return;
        }

        if (entries.Count == 0)
        {
            return;
        }

        string? activeHoldId;
        lock (_stateLock)
        {
            activeHoldId = _activeHold?.HoldId;
        }

        var recoveredAny = false;
        foreach (var entry in entries)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (string.Equals(entry.HoldId, activeHoldId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ShouldExpireOrphan(entry))
            {
                await TryDeleteJournalSafeAsync(entry.HoldId).ConfigureAwait(false);
                continue;
            }

            var (owed, failed) = await RestoreEntryAsync(entry, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            await SettleJournalAsync(entry, owed).ConfigureAwait(false);
            if (failed)
            {
                Log(AppEventCode.OtherAudioHoldFailed);
            }
            else if (owed is null || owed.AudioSessions.Count < entry.AudioSessions.Count)
            {
                recoveredAny = true;
            }
        }

        if (recoveredAny)
        {
            Log(AppEventCode.OtherAudioHoldReplayRecovered);
        }
    }

    private List<HeldAudioSessionRecord> BuildPlannedAudioSessions(
        OtherAudioBehavior behavior,
        IReadOnlyList<OutputAudioSessionSnapshot> snapshots)
    {
        var planned = new List<HeldAudioSessionRecord>(snapshots.Count);
        foreach (var session in snapshots)
        {
            if (!session.IsActive ||
                session.ProcessId == _excludedProcessId ||
                session.ProcessId <= 0 ||
                string.IsNullOrWhiteSpace(session.DeviceId) ||
                string.IsNullOrWhiteSpace(session.SessionInstanceIdentifier))
            {
                continue;
            }

            if (behavior == OtherAudioBehavior.TurnDown)
            {
                if (session.IsMuted || session.MasterVolume <= VolumeTolerance)
                {
                    continue;
                }

                var intendedVolume = Math.Clamp(session.MasterVolume * TurnDownFactor, 0.0f, 1.0f);
                planned.Add(new HeldAudioSessionRecord(
                    session.DeviceId,
                    session.SessionInstanceIdentifier,
                    session.ProcessId,
                    Math.Clamp(session.MasterVolume, 0.0f, 1.0f),
                    session.IsMuted,
                    IntendedVolume: intendedVolume,
                    SessionIdentifier: session.SessionIdentifier));
            }
            else if (behavior == OtherAudioBehavior.Mute)
            {
                if (session.IsMuted)
                {
                    continue;
                }

                planned.Add(new HeldAudioSessionRecord(
                    session.DeviceId,
                    session.SessionInstanceIdentifier,
                    session.ProcessId,
                    Math.Clamp(session.MasterVolume, 0.0f, 1.0f),
                    session.IsMuted,
                    IntendedMuted: true,
                    SessionIdentifier: session.SessionIdentifier));
            }
        }

        return planned;
    }

    private async Task<HeldAudioSessionRecord?> TryApplySingleAudioRecordAsync(
        OtherAudioBehavior behavior,
        HeldAudioSessionRecord record)
    {
        try
        {
            if (behavior == OtherAudioBehavior.TurnDown && record.IntendedVolume.HasValue)
            {
                var ok = await _audioController
                    .TrySetSessionVolumeAsync(
                        record.DeviceId,
                        record.SessionInstanceIdentifier,
                        record.ProcessId,
                        record.IntendedVolume.Value,
                        CancellationToken.None)
                    .ConfigureAwait(false);
                if (!ok)
                {
                    return null;
                }

                var readBack = await _audioController
                    .ReadSessionStateAsync(
                        record.DeviceId,
                        record.SessionInstanceIdentifier,
                        record.ProcessId,
                        CancellationToken.None)
                    .ConfigureAwait(false);
                return record with
                {
                    AppliedVolume = readBack.Exists ? readBack.MasterVolume : record.IntendedVolume.Value,
                };
            }

            if (behavior == OtherAudioBehavior.Mute && record.IntendedMuted.HasValue)
            {
                var ok = await _audioController
                    .TrySetSessionMuteAsync(
                        record.DeviceId,
                        record.SessionInstanceIdentifier,
                        record.ProcessId,
                        record.IntendedMuted.Value,
                        CancellationToken.None)
                    .ConfigureAwait(false);
                if (!ok)
                {
                    return null;
                }

                var readBack = await _audioController
                    .ReadSessionStateAsync(
                        record.DeviceId,
                        record.SessionInstanceIdentifier,
                        record.ProcessId,
                        CancellationToken.None)
                    .ConfigureAwait(false);
                return record with
                {
                    AppliedMuted = readBack.Exists ? readBack.IsMuted : record.IntendedMuted.Value,
                };
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    /// <summary>Puts back what a hold changed, and says what is still owed and whether anything failed.</summary>
    /// <remarks>
    /// A PROGRAM THAT CLOSED WHILE WE HELD ITS VOLUME IS STILL OWED (#649): Windows keeps that volume
    /// for its next run. The note waits, and the same checks apply to that run - a level somebody has
    /// changed since is left alone.
    /// </remarks>
    private async Task<(OtherAudioHoldJournalEntry? Owed, bool Failed)> RestoreEntryAsync(
        OtherAudioHoldJournalEntry entry,
        CancellationToken cancellationToken)
    {
        var failed = false;
        var owed = new List<HeldAudioSessionRecord>();

        foreach (var record in entry.AudioSessions)
        {
            if (record.ProcessId == _excludedProcessId)
            {
                continue;
            }

            try
            {
                var session = record.SessionInstanceIdentifier;
                var current = await _audioController
                    .ReadSessionStateAsync(record.DeviceId, session, record.ProcessId, cancellationToken)
                    .ConfigureAwait(false);
                if (!current.Exists && !string.IsNullOrWhiteSpace(record.SessionIdentifier))
                {
                    session = record.SessionIdentifier;
                    current = await _audioController
                        .ReadSessionStateAsync(record.DeviceId, session, record.ProcessId, cancellationToken)
                        .ConfigureAwait(false);
                    if (!current.Exists)
                    {
                        owed.Add(record);
                        continue;
                    }
                }

                if (entry.Behavior == OtherAudioBehavior.TurnDown)
                {
                    if (!ShouldRestoreTurnDownSession(record, current))
                    {
                        continue;
                    }

                    var restored = await _audioController
                        .TrySetSessionVolumeAsync(
                            record.DeviceId,
                            session,
                            record.ProcessId,
                            Math.Clamp(record.OriginalVolume, 0.0f, 1.0f),
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (!restored)
                    {
                        failed = true;
                        owed.Add(record);
                    }
                }
                else if (entry.Behavior == OtherAudioBehavior.Mute)
                {
                    if (!ShouldRestoreMuteSession(record, current))
                    {
                        continue;
                    }

                    var restored = await _audioController
                        .TrySetSessionMuteAsync(
                            record.DeviceId,
                            session,
                            record.ProcessId,
                            record.OriginalMuted,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (!restored)
                    {
                        failed = true;
                        owed.Add(record);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return (entry, true);
            }
            catch
            {
                failed = true;
                owed.Add(record);
            }
        }

        var mediaOwed = false;
        if (entry.MediaSessions.Count > 0)
        {
            try
            {
                await _mediaController
                    .ResumePausedSessionsAsync(entry.MediaSessions, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return (entry, true);
            }
            catch
            {
                failed = true;
                mediaOwed = true;
            }
        }

        return owed.Count == 0 && !mediaOwed
            ? (null, failed)
            : (entry with { AudioSessions = owed, MediaSessions = mediaOwed ? entry.MediaSessions : [] }, failed);
    }

    /// <summary>Removes a note that owes nothing or is too old, and otherwise keeps only what it owes.</summary>
    private async Task SettleJournalAsync(OtherAudioHoldJournalEntry entry, OtherAudioHoldJournalEntry? owed)
    {
        if (owed is null || ShouldExpireOrphan(entry))
        {
            await TryDeleteJournalSafeAsync(entry.HoldId).ConfigureAwait(false);
            return;
        }

        if (owed.AudioSessions.Count == entry.AudioSessions.Count)
        {
            return;
        }

        try
        {
            await _journalStore.WriteAsync(owed, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // The fuller note stays; every restore checks the level before it writes.
        }
    }

    private bool ShouldExpireOrphan(OtherAudioHoldJournalEntry entry) =>
        _timeProvider.GetUtcNow() - entry.StartedAtUtc > OrphanJournalExpiration;

    private async Task TryDeleteJournalSafeAsync(string holdId)
    {
        try
        {
            await _journalStore.DeleteAsync(holdId, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Ignore cleanup failure; startup sweep retries if orphan persists.
        }
    }

    private void Log(AppEventCode eventCode)
    {
        _logger?.Write(new AppLogEntry(
            _timeProvider.GetUtcNow(),
            eventCode));
    }

    private sealed class ActiveHoldState : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private int _ending;
        private int _journalWritten;

        public ActiveHoldState(string holdId, OtherAudioBehavior behavior)
        {
            HoldId = holdId;
            Behavior = behavior;
        }

        public string HoldId { get; }

        public OtherAudioBehavior Behavior { get; }

        public OtherAudioHoldJournalEntry? AppliedEntry { get; set; }

        public bool IsEnding => Volatile.Read(ref _ending) != 0;

        public bool JournalWritten => Volatile.Read(ref _journalWritten) != 0;

        public CancellationToken CancellationToken => _cts.Token;

        public void MarkEnding()
        {
            if (Interlocked.Exchange(ref _ending, 1) == 0)
            {
                try
                {
                    _cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        public void MarkJournalWritten() => Volatile.Write(ref _journalWritten, 1);

        public void Dispose() => _cts.Dispose();
    }
}
