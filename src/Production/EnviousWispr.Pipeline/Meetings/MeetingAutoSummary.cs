using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Pipeline.Meetings;

/// <param name="DestinationOf">Where a summary written with these choices would go; null when none can be.</param>
/// <param name="IsDictationActive">A model on this PC stops for a dictation and starts again after it.</param>
/// <param name="HasMeetingWork">A model on this PC does not start while a meeting is being transcribed.</param>
/// <param name="GetPreemptionToken">Cancelled when dictation needs the graphics card.</param>
public sealed record MeetingAutoSummaryEnvironment(
    IMeetingStore Store,
    Func<MeetingPreferences> GetPreferences,
    Func<MeetingPreferences, MeetingSummaryDestination?> DestinationOf,
    Func<bool> IsDictationActive,
    Func<bool> HasMeetingWork,
    Func<CancellationToken> GetPreemptionToken,
    TimeSpan? Poll = null);

/// <summary>What became of asking for one owed summary to be written.</summary>
public enum MeetingAutoSummaryResult
{
    /// <summary>The try ran and ended.</summary>
    Ran,

    /// <summary>The meeting's summary is already being written, by a press of the button.</summary>
    AlreadyBeingWritten,

    /// <summary>The app cannot write now (closing, or its window is not ready). Nothing more is asked of it.</summary>
    CannotWrite,
}

/// <summary>
/// One automatic summary: what may be sent, and when. A meeting is sent only where it was going when it ended,
/// only while the switch is on when the first request goes, and a model on this PC gives way to dictation. Ref: #904.
/// </summary>
public sealed class MeetingAutoSummaryRun(MeetingAutoSummaryEnvironment environment, Guid meetingId, string owedFor)
{
    private volatile bool _started;
    private volatile bool _dropped;

    public Guid MeetingId => meetingId;

    /// <summary>A request has gone out. Turning the switch off no longer stops this one, a cancelled part included.</summary>
    public bool Started => _started;

    /// <summary>It was no longer wanted: nothing more was sent, and nothing is said about it.</summary>
    public bool Dropped => _dropped;

    /// <summary>The provider, asked for each part only when this run may send it.</summary>
    public IPromptCompletionProvider Guard(IPromptCompletionProvider provider, MeetingPreferences builtWith)
    {
        var destination = environment.DestinationOf(builtWith);
        return provider is IEgMSummaryProvider egmProvider
            ? new GuardedEgMProvider(this, egmProvider, destination)
            : new GuardedProvider(this, provider, destination);
    }

    /// <summary>
    /// A model on this PC waits out a dictation or a meeting transcription before the meeting is taken up, so the
    /// wait holds neither this meeting's button nor another meeting's turn. False once it is no longer wanted.
    /// </summary>
    internal async Task<bool> WaitUntilIdleAsync()
    {
        if (environment.DestinationOf(environment.GetPreferences()) is not { OnThisPc: true })
        {
            return true;
        }

        while (environment.IsDictationActive() || environment.HasMeetingWork())
        {
            if (!await IsStillWantedAsync(CancellationToken.None).ConfigureAwait(false))
            {
                _dropped = true;
                return false;
            }

            await Task.Delay(Poll).ConfigureAwait(false);
        }

        return true;
    }

    private async Task<bool> IsStillWantedAsync(CancellationToken cancellationToken)
    {
        var record = await environment.Store.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false);
        var preferences = environment.GetPreferences();
        return record is { DeletionRequested: false, SummaryPending: true } &&
            record.SummaryPendingFor == owedFor &&
            environment.DestinationOf(preferences)?.Key == owedFor &&
            (_started || preferences.WriteSummaryWhenMeetingEnds);
    }

    private sealed class GuardedEgMProvider(
        MeetingAutoSummaryRun run,
        IEgMSummaryProvider inner,
        MeetingSummaryDestination? destination)
        : GuardedProvider(run, inner, destination), IEgMSummaryProvider
    {
        public Task<PromptCompletionResult> SummarizeAsync(
            EgMSummaryRequest request,
            IPromptCompletionProvider? callTransport,
            CancellationToken cancellationToken = default) =>
            ExecuteGuardedAsync(
                ct => inner.SummarizeAsync(request, callTransport, ct),
                cancellationToken);
    }

    private class GuardedProvider(
        MeetingAutoSummaryRun run,
        IPromptCompletionProvider inner,
        MeetingSummaryDestination? destination) : IPromptCompletionProvider
    {
        public string ProviderId => inner.ProviderId;

        public ValueTask DisposeAsync() => inner.DisposeAsync();

        public Task<PromptCompletionResult> CompletePromptAsync(
            string systemPrompt,
            string userMessage,
            CancellationToken cancellationToken = default) =>
            ExecuteGuardedAsync(
                ct => inner.CompletePromptAsync(systemPrompt, userMessage, ct),
                cancellationToken);

        protected async Task<PromptCompletionResult> ExecuteGuardedAsync(
            Func<CancellationToken, Task<PromptCompletionResult>> call,
            CancellationToken cancellationToken)
        {
            var environment = run.Environment;
            var poll = run.Poll;
            var local = destination is { OnThisPc: true };
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Asked on every turn of the wait, so one that is no longer wanted lets go of the meeting at once.
                if (destination is null || destination.Key != run.OwedFor ||
                    !await run.IsStillWantedAsync(cancellationToken).ConfigureAwait(false))
                {
                    run._dropped = true;
                    return new PromptCompletionResult(
                        PromptCompletionStatus.Cancelled,
                        Error: new AppError(AppErrorCode.Cancelled, AppErrorStage.MeetingSummary, CanRetry: false));
                }

                // The token is taken before the check, so a dictation that starts between them still cancels.
                var preempted = local ? environment.GetPreemptionToken() : CancellationToken.None;
                if (local && (preempted.IsCancellationRequested || environment.IsDictationActive() || environment.HasMeetingWork()))
                {
                    await Task.Delay(poll, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                run._started = true;
                if (!local)
                {
                    return await call(cancellationToken).ConfigureAwait(false);
                }

                using var giveWay = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, preempted);
                using var finished = new CancellationTokenSource();
                var watch = WatchForDictationAsync(environment, poll, giveWay, finished.Token);
                try
                {
                    var result = await call(giveWay.Token).ConfigureAwait(false);
                    if (result.Succeeded ||
                        !giveWay.IsCancellationRequested ||
                        cancellationToken.IsCancellationRequested ||
                        IsPermanentFailureResult(result))
                    {
                        return result;
                    }
                }
                catch (OperationCanceledException) when (giveWay.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                }
                finally
                {
                    await finished.CancelAsync().ConfigureAwait(false);
                    await watch.ConfigureAwait(false);
                }
            }
        }

        private static bool IsPermanentFailureResult(PromptCompletionResult result) =>
            result.Status is PromptCompletionStatus.CredentialMissing or PromptCompletionStatus.Rejected ||
            (result.Status == PromptCompletionStatus.Unavailable &&
             result.Error?.Code is AppErrorCode.ModelPackUnavailable
                 or AppErrorCode.PolishServerMissing
                 or AppErrorCode.LowMemory
                 or AppErrorCode.PolishServerOutdated);

        private static async Task WatchForDictationAsync(
            MeetingAutoSummaryEnvironment environment,
            TimeSpan poll,
            CancellationTokenSource giveWay,
            CancellationToken finished)
        {
            try
            {
                while (!environment.IsDictationActive())
                {
                    await Task.Delay(poll, finished).ConfigureAwait(false);
                }

                await giveWay.CancelAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private MeetingAutoSummaryEnvironment Environment => environment;

    private string OwedFor => owedFor;

    private TimeSpan Poll => environment.Poll ?? TimeSpan.FromMilliseconds(200);
}

/// <summary>
/// Writes the summaries meetings are owed, one at a time, oldest first. The mark lives on the meeting, so a quit or
/// a crash loses none: the next start writes it. Ref: #904.
/// </summary>
public sealed class MeetingAutoSummaryWriter(
    MeetingAutoSummaryEnvironment environment,
    Func<MeetingAutoSummaryRun, Task<MeetingAutoSummaryResult>> write)
{
    private readonly object _gate = new();
    private readonly HashSet<Guid> _changed = [];

    // Read and written by the one sweep at a time.
    private readonly HashSet<Guid> _owed = [];

    // One automatic try per meeting for each run of the app, whatever could not be saved about it.
    private readonly HashSet<Guid> _tried = [];
    private Task _sweep = Task.CompletedTask;
    private bool _sweeping;
    private bool _lookAtAll;
    private MeetingAutoSummaryRun? _current;

    /// <summary>True when a failure cannot succeed on retry without user action or a hardware/model change.</summary>
    public static bool IsPermanentFailure(MeetingSummaryFailureReason reason) => reason switch
    {
        MeetingSummaryFailureReason.EmptyTranscript
            or MeetingSummaryFailureReason.ProviderNotConfigured
            or MeetingSummaryFailureReason.UnsupportedModel
            or MeetingSummaryFailureReason.InputTooLarge
            or MeetingSummaryFailureReason.CredentialMissing
            or MeetingSummaryFailureReason.Rejected
            or MeetingSummaryFailureReason.NotesUnreadable
            or MeetingSummaryFailureReason.OllamaTooOld
            or MeetingSummaryFailureReason.EgMNotInstalled
            or MeetingSummaryFailureReason.EgMMemoryTooLow => true,
        _ => false,
    };

    /// <summary>Look at every meeting for an owed summary. Returns when none can be written.</summary>
    public Task WakeAsync() => Wake(null);

    /// <summary>One meeting changed: only it is read again, whatever the size of the history.</summary>
    public Task WakeAsync(Guid meetingId) => Wake(meetingId);

    /// <summary>The switch went off: every summary still waiting is dropped. One already started is finished.</summary>
    public async Task SwitchedOffAsync()
    {
        foreach (var record in await environment.Store.LoadAllAsync().ConfigureAwait(false))
        {
            var current = _current;
            if (record.SummaryPending && !(current is { Started: true } && current.MeetingId == record.Id))
            {
                await DropAsync(record.Id).ConfigureAwait(false);
            }
        }
    }

    private Task Wake(Guid? meetingId)
    {
        lock (_gate)
        {
            if (meetingId is { } id)
            {
                _changed.Add(id);
            }
            else
            {
                _lookAtAll = true;
            }

            if (!_sweeping)
            {
                _sweeping = true;
                _sweep = Task.Run(SweepAsync);
            }

            return _sweep;
        }
    }

    private async Task SweepAsync()
    {
        var released = false;
        try
        {
            // Being written by the button: looked at again on a later change.
            var passedOver = new HashSet<Guid>();
            while (true)
            {
                bool all;
                lock (_gate)
                {
                    all = _lookAtAll;
                    _lookAtAll = false;
                    _owed.UnionWith(_changed);
                    _changed.Clear();
                }

                if (all)
                {
                    var records = await environment.Store.LoadAllAsync().ConfigureAwait(false);
                    _owed.UnionWith(records.Where(item => item.SummaryPending).Select(item => item.Id));
                }

                if (await NextAsync(passedOver).ConfigureAwait(false) is not { } record)
                {
                    lock (_gate)
                    {
                        if (!_lookAtAll && _changed.Count == 0)
                        {
                            _sweeping = false;
                            released = true;
                            return;
                        }
                    }

                    continue;
                }

                var preferences = environment.GetPreferences();
                if (!preferences.WriteSummaryWhenMeetingEnds ||
                    record.SummaryPendingFor is not { } owedFor ||
                    environment.DestinationOf(preferences)?.Key != owedFor ||
                    string.IsNullOrWhiteSpace(record.TranscriptText) ||
                    !string.IsNullOrWhiteSpace(await environment.Store.LoadSummaryAsync(record.Id).ConfigureAwait(false)))
                {
                    await DropAsync(record.Id).ConfigureAwait(false);
                    continue;
                }

                var run = new MeetingAutoSummaryRun(environment, record.Id, owedFor);
                _current = run;

                // Counted before the try: one whose end cannot be written to disk is still not asked for twice.
                _tried.Add(record.Id);
                var result = await run.WaitUntilIdleAsync().ConfigureAwait(false)
                    ? await write(run).ConfigureAwait(false)
                    : MeetingAutoSummaryResult.Ran;
                _current = null;
                if (result == MeetingAutoSummaryResult.CannotWrite)
                {
                    break;
                }

                if (result == MeetingAutoSummaryResult.AlreadyBeingWritten)
                {
                    _tried.Remove(record.Id);
                    passedOver.Add(record.Id);
                    continue;
                }

                if (run.Dropped)
                {
                    await DropAsync(record.Id).ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // The meetings could not be read or written; the marks stay for the next look.
        }
        finally
        {
            if (!released)
            {
                lock (_gate)
                {
                    _sweeping = false;
                }
            }
        }
    }

    /// <summary>The oldest owed meeting that can be written now. One that is no longer owed is forgotten.</summary>
    private async Task<MeetingRecord?> NextAsync(HashSet<Guid> passedOver)
    {
        var currentProvider = environment.GetPreferences().SummaryProvider;
        MeetingRecord? next = null;
        foreach (var id in _owed.ToArray())
        {
            var record = await environment.Store.TryGetAsync(id).ConfigureAwait(false);
            if (record is not { SummaryPending: true, DeletionRequested: false } ||
                (record.SummaryFailure is { } priorFailure &&
                 IsPermanentFailure(priorFailure) &&
                 (record.SummaryFailureProvider is null || record.SummaryFailureProvider == currentProvider)))
            {
                _owed.Remove(id);
            }
            else if (record.State == MeetingLifecycleState.Ready && record.SpeakerState != MeetingSpeakerState.Pending &&
                !passedOver.Contains(id) && !_tried.Contains(id) &&
                (next is null || record.CreatedAtUtc < next.CreatedAtUtc))
            {
                next = record;
            }
        }

        return next;
    }

    private Task<MeetingRecord?> DropAsync(Guid meetingId) =>
        environment.Store.UpdateAsync(
            meetingId,
            record => record.SummaryPending ? record with { SummaryPending = false, SummaryPendingFor = null } : null);
}
