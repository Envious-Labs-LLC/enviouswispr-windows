using System.Security.Cryptography;
using System.Text;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.NoteApps;

namespace EnviousWispr.Pipeline.NoteApps;

/// <param name="Services">The one service of each notes app. They do the sending.</param>
/// <param name="NotesAreSaved">False while the person's typing in this meeting's notes is not on disk yet.</param>
/// <param name="OwnNames">What the user is called, so the call page showing them is not taken for somebody else.</param>
public sealed record NoteAutoSendEnvironment(
    IMeetingStore Meetings,
    IReadOnlyList<NoteSendService> Services,
    NoteClientStore Clients,
    Func<Guid, bool> NotesAreSaved,
    Func<IReadOnlyList<string>> OwnNames);

/// <summary>
/// Sends finished meetings to the saved clients' places by itself, one at a time. Nothing is read or sent while every
/// switch is off. Ref: #842.
/// </summary>
/// <remarks>
/// Where a meeting goes is saved in its folder before the first write and every later try uses that, so a restart or
/// a changed setup never makes a second note somewhere else. <see cref="NoteAutoSendDecision"/> decides,
/// <see cref="NoteSendService"/> writes and looks for an interrupted write first. Nothing is logged.
/// </remarks>
public sealed class NoteAutoSender : IDisposable
{
    private static readonly TimeSpan[] RetryAfter =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30)];

    // The name MeetingStore gives it; this project does not see that one.
    private const string CallNamesFile = "call-speakers.json";

    private readonly NoteAutoSendEnvironment _environment;
    private readonly TimeProvider _time;
    private readonly NoteAutoStore _records = new();

    // All of these are guarded by _gate.
    private readonly object _gate = new();
    private readonly HashSet<Guid> _changed = [];
    private readonly HashSet<Guid> _stopped = [];
    private readonly Dictionary<Guid, Wait> _waits = [];
    private readonly Dictionary<Guid, (NoteAutoWait Wait, NoteSendReason? Reason)> _told = [];
    private Task _sweep = Task.CompletedTask;
    private bool _sweeping;
    private bool _lookAtAll;
    private bool _disposed;
    private ITimer? _timer;

    public NoteAutoSender(NoteAutoSendEnvironment environment)
        : this(environment, TimeProvider.System)
    {
    }

    internal NoteAutoSender(NoteAutoSendEnvironment environment, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(time);
        _environment = environment;
        _time = time;
        environment.Clients.Changed += SetupChanged;
    }

    /// <param name="Tries">How many tries in a row did not work in this run of the app.</param>
    /// <param name="Next">Null: not before the next start or change of the setup.</param>
    private sealed record Wait(int Tries, DateTimeOffset? Next, NoteSendReason Reason);

    /// <summary>One meeting as it is now, and what follows from it.</summary>
    private sealed record Look(
        MeetingRecord Meeting,
        string Directory,
        NoteAutoRecord Saved,
        NoteAutoRecord Record,
        NoteAutoSendDecision Decision);

    /// <summary>
    /// What a meeting's page shows changed: every new reason is told once. Raised on a background thread.
    /// </summary>
    public event Action<Guid>? StateChanged;

    /// <summary>Ends when nothing is being looked at or sent.</summary>
    internal Task Idle
    {
        get
        {
            lock (_gate)
            {
                return _sweep;
            }
        }
    }

    /// <summary>
    /// For the start of the app, and after a notes app was set up, turned on or off, or signed in to: every meeting of
    /// the last days is looked at, and one that waits for its next try is tried now.
    /// </summary>
    public Task WakeAsync() => Wake(null);

    /// <summary>One meeting changed, such as its transcript, summary, notes or a name: only it is looked at.</summary>
    public Task WakeAsync(Guid meetingId) => Wake(meetingId);

    /// <summary>What a meeting's page says about sending it by itself. Nothing is sent or written.</summary>
    public Task<NoteAutoState> GetStateAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
        Task.Run(
            async () =>
            {
                Look? look;
                try
                {
                    look = await LookAsync(meetingId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (NoteResults.IsDiskError(exception))
                {
                    return new NoteAutoState(NoteAutoWait.RecordUnreadable);
                }

                if (look is null)
                {
                    return new NoteAutoState(NoteAutoWait.NoRoute);
                }

                var decision = look.Decision;
                Wait? wait;
                lock (_gate)
                {
                    wait = _waits.GetValueOrDefault(meetingId);
                }

                var place = (decision.Route ?? look.Record.Route)?.Place;
                return decision.Wait is { } reason
                    ? new NoteAutoState(
                        reason,
                        ReasonOf(look, reason),
                        place,
                        decision.Client,
                        reason == NoteAutoWait.AppNotReady ? wait?.Next : null)
                    : wait is null ? new NoteAutoState(null, null, place, decision.Client)
                    : new NoteAutoState(NoteAutoWait.Failed, wait.Reason, place, decision.Client, wait.Next);
            },
            cancellationToken);

    /// <summary>
    /// Which saved client the meeting was with, for the folder the Send dialog starts with, or the one name it can
    /// offer to save. It works with every switch off.
    /// </summary>
    public Task<NoteClientMatch> FindClientAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
        Task.Run(
            async () =>
            {
                try
                {
                    if (await _environment.Meetings.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false) is not { } meeting)
                    {
                        return new(NoteClientMatchKind.NoClient);
                    }

                    var (names, isUnreadable) = await CallNamesAsync(meetingId, cancellationToken).ConfigureAwait(false);
                    var match = MatchOf(meeting, names, _environment.Clients.Read().Setup);
                    // Somebody who cannot be read may have been there, so nobody is the only other person.
                    return isUnreadable ? match with { OfferName = null, OfferNumber = null } : match;
                }
                catch (Exception exception) when (NoteResults.IsDiskError(exception))
                {
                    return new(NoteClientMatchKind.NoClient);
                }
            },
            cancellationToken);

    /// <summary>
    /// The person does not want this meeting sent by itself. A note that is being written is finished. False when it
    /// was not saved: then it holds until the app closes.
    /// </summary>
    public Task<bool> StopAsync(Guid meetingId)
    {
        lock (_gate)
        {
            _ = _stopped.Add(meetingId);
            _ = _waits.Remove(meetingId);
        }

        return Task.Run(async () =>
        {
            var directory = _environment.Meetings.GetMeetingDirectory(meetingId);
            var saved = await InLaneAsync(
                meetingId,
                () => _records.TryRead(directory, out var record) &&
                    _records.TryWrite(directory, record with { StoppedFor = NoteAutoWait.Stopped, Reason = null }))
                .ConfigureAwait(false);
            TellReason(meetingId, NoteAutoWait.Stopped, null);
            return saved;
        });
    }

    public void Dispose()
    {
        _environment.Clients.Changed -= SetupChanged;
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void SetupChanged() => _ = Wake(null);

    private Task Wake(Guid? meetingId)
    {
        lock (_gate)
        {
            if (meetingId is { } id)
            {
                _ = _changed.Add(id);
            }
            else
            {
                _lookAtAll = true;
            }

            return StartSweep();
        }
    }

    // Called inside _gate.
    private Task StartSweep()
    {
        if (!_sweeping && !_disposed)
        {
            _sweeping = true;
            _sweep = Task.Run(SweepAsync);
        }

        return _sweep;
    }

    private async Task SweepAsync()
    {
        while (true)
        {
            bool all;
            var ids = new HashSet<Guid>();
            lock (_gate)
            {
                all = _lookAtAll;
                _lookAtAll = false;
                if (all)
                {
                    _waits.Clear();
                }

                ids.UnionWith(_changed);
                _changed.Clear();
                var now = _time.GetUtcNow();
                ids.UnionWith(_waits.Where(wait => wait.Value.Next <= now).Select(wait => wait.Key));
                if (_disposed || (!all && ids.Count == 0))
                {
                    _sweeping = false;
                    SetTimer(now);
                    return;
                }
            }

            try
            {
                if (_environment.Clients.Read() is { State: not NoteAppsStoreState.Unreadable, Setup.IsAnythingAutomatic: false })
                {
                    Guid[] shown;
                    lock (_gate)
                    {
                        shown = _waits.Keys.Union(_told.Keys).ToArray();
                        _waits.Clear();
                        _told.Clear();
                    }

                    Array.ForEach(shown, Tell);
                    continue;
                }

                if (all)
                {
                    var oldest = _time.GetUtcNow() - NoteAutoSendDecision.LongestAgo;
                    ids.UnionWith((await _environment.Meetings.LoadAllAsync().ConfigureAwait(false))
                        .Where(meeting => meeting.CreatedAtUtc > oldest)
                        .OrderBy(meeting => meeting.CreatedAtUtc).Select(meeting => meeting.Id));
                }
            }
            catch (Exception exception) when (NoteResults.IsDiskError(exception))
            {
                // The list could not be read: the meetings that are known are still looked at.
            }

            foreach (var id in ids)
            {
                try
                {
                    await ConsiderAsync(id).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // One meeting that cannot be read or sent holds up no other.
                    TryLater(id, NoteSendReason.WriteFailed);
                }
            }
        }
    }

    // Called inside _gate.
    private void SetTimer(DateTimeOffset now)
    {
        _timer?.Dispose();
        _timer = null;
        if (!_disposed && _waits.Values.Min(wait => wait.Next) is { } next)
        {
            _timer = _time.CreateTimer(
                _ =>
                {
                    lock (_gate)
                    {
                        _ = StartSweep();
                    }
                },
                null,
                next > now ? next - now : TimeSpan.Zero,
                Timeout.InfiniteTimeSpan);
        }
    }

    private async Task ConsiderAsync(Guid id)
    {
        if (await LookAsync(id, CancellationToken.None).ConfigureAwait(false) is not { } look)
        {
            Forget(id);
            _ = ForgetTold(id);
            return;
        }

        if (look.Decision.Wait is { } wait)
        {
            await HoldAsync(id, look, wait).ConfigureAwait(false);
            return;
        }

        var wasHeld = ForgetTold(id);
        bool isNotDue;
        lock (_gate)
        {
            // Another change of a meeting whose next try is not due yet.
            isNotDue = _waits.TryGetValue(id, out var waiting) && !(waiting.Next <= _time.GetUtcNow());
        }

        if (isNotDue)
        {
            if (wasHeld)
            {
                Tell(id);
            }

            return;
        }

        var route = look.Decision.Route!;
        if (ServiceOf(route.Place.App) is not { } service)
        {
            return;
        }

        // Written down before anything leaves, so that no later try can go to another app or folder.
        var record = look.Record with { Route = route };
        if (record != look.Saved && !await WriteAsync(id, look.Directory, record).ConfigureAwait(false))
        {
            TryLater(id, NoteSendReason.WriteFailed);
            Tell(id);
            return;
        }

        var request = new NoteSendRequest(id, KeepAsDefault: false, Place: route.Place, Parts: route.Parts);
        var result = await service.SendByItselfAsync(
            request, () => IsStillAllowed(look, route)).ConfigureAwait(false);
        if (result is null)
        {
            bool hasChanged;
            lock (_gate)
            {
                hasChanged = _changed.Contains(id);
            }

            if (hasChanged)
            {
                // The meeting changed on the way, and this sweep looks at it again at once. Nothing was written, so a
                // route that this try saved does not hold it to whom it was with before.
                if (look.Saved.Route is null)
                {
                    _ = await InLaneAsync(
                        id,
                        () => _records.TryRead(look.Directory, out var now) &&
                            _records.TryWrite(look.Directory, now with { Route = null })).ConfigureAwait(false);
                }

                return;
            }

            // A switch went off on the way. If it is not that, the next try finds out.
            var now = await LookAsync(id, CancellationToken.None).ConfigureAwait(false);
            if (now?.Decision.Wait is { } since)
            {
                await HoldAsync(id, now, since).ConfigureAwait(false);
            }
            else if (now is not null)
            {
                TryLater(id, NoteSendReason.WriteFailed);
            }

            return;
        }

        if (result.Succeeded)
        {
            Forget(id);
            TellReason(id, NoteAutoWait.AlreadySent, null);
        }
        else if (CanPass(result.Reason))
        {
            TryLater(id, result.Reason!.Value);
            Tell(id);
        }
        else
        {
            Forget(id);
            // The send has already looked for a note whose answer was lost.
            var stopped = result.Outcome == NoteSendOutcome.Unsure ? NoteAutoWait.Unsure : NoteAutoWait.Failed;
            await StopForAsync(id, look.Directory, record, stopped, result.Reason).ConfigureAwait(false);
            TellReason(id, stopped, result.Reason);
        }
    }

    private async Task HoldAsync(Guid id, Look look, NoteAutoWait wait)
    {
        if (wait == NoteAutoWait.AppNotReady)
        {
            bool isWaiting;
            lock (_gate)
            {
                isWaiting = _waits.TryGetValue(id, out var waiting) && !(waiting.Next <= _time.GetUtcNow());
            }

            if (!isWaiting)
            {
                TryLater(id, look.Decision.Reason ?? NoteSendReason.NotSetUp);
            }
        }
        else
        {
            Forget(id);
        }

        if (look.Saved.Route is not null && look.Decision.EndsWhatWaits)
        {
            // Turning the switch on again later does not bring it back.
            await StopForAsync(id, look.Directory, look.Record, wait, null).ConfigureAwait(false);
        }
        else if (look.Record != look.Saved)
        {
            _ = await WriteAsync(id, look.Directory, look.Record).ConfigureAwait(false);
        }

        TellReason(id, wait, ReasonOf(look, wait));
    }

    private static NoteSendReason? ReasonOf(Look look, NoteAutoWait wait) =>
        look.Decision.Reason ?? (wait == look.Record.StoppedFor ? look.Record.Reason : null);

    // Asked right before a write, on whichever thread writes: the switch and the app are read again. A meeting that
    // changed since it was looked at can be with somebody else now, and one the person sends to another app is theirs.
    private bool IsStillAllowed(Look look, NoteAutoRoute route)
    {
        var meeting = look.Meeting;
        lock (_gate)
        {
            if (_disposed || _stopped.Contains(meeting.Id) || _changed.Contains(meeting.Id))
            {
                return false;
            }
        }

        if (!_environment.NotesAreSaved(meeting.Id) || _environment.Services.Any(service =>
            service.App != route.Place.App && (service.IsBusy(meeting.Id) ||
                !service.TryReadSent(look.Directory, out var sent) ||
                sent.HasNote || sent.Removed || sent.Pending is { Absent: false })))
        {
            return false;
        }

        var clients = _environment.Clients.Read();
        var since = route.ClientId is { } clientId
            ? clients.Setup.Clients.FirstOrDefault(client => client.Id == clientId)?.AutomaticSince
            : clients.Setup.EveryoneElse?.AutomaticSince;
        return clients.State != NoteAppsStoreState.Unreadable && meeting.CreatedAtUtc > since &&
            _time.GetUtcNow() - meeting.CreatedAtUtc < NoteAutoSendDecision.LongestAgo &&
            ServiceOf(route.Place.App)?.Target() is { IsOn: true } app &&
            !NoteAppFacts.IsTooEarly(EndOf(meeting), app.OnSince);
    }

    // Null while it is still being recorded: an app turned on meanwhile was on before it ended.
    private static DateTimeOffset? EndOf(MeetingRecord meeting) => meeting.EndedAtUtc ??
        (meeting.State is MeetingLifecycleState.Recording or MeetingLifecycleState.Stopping ? null : meeting.CreatedAtUtc);

    private async Task<Look?> LookAsync(Guid id, CancellationToken cancellationToken)
    {
        var store = _environment.Meetings;
        if (await store.TryGetAsync(id, cancellationToken).ConfigureAwait(false) is not { DeletionRequested: false } meeting)
        {
            return null;
        }

        var directory = store.GetMeetingDirectory(id);
        var isReadable = _records.TryRead(directory, out var saved) && saved.IsWhole;
        var summary = await store.TryLoadSummaryAsync(id, cancellationToken).ConfigureAwait(false);
        string? notes = null;
        try
        {
            notes = await store.LoadNotesAsync(id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (NoteResults.IsDiskError(exception))
        {
            // Left null: notes that cannot be read are not the same as none.
        }

        var isFinal = meeting.State == MeetingLifecycleState.Ready && meeting.SpeakerState != MeetingSpeakerState.Pending;
        var notesAreSaved = notes is not null && _environment.NotesAreSaved(id);
        var record = saved;
        NoteSummaryState summaryState;
        if (meeting.SummaryPending || string.IsNullOrWhiteSpace(summary))
        {
            summaryState = NoteSummaryState.NotWritten;
        }
        else if (await store.LoadSummaryCandidateAsync(id, cancellationToken).ConfigureAwait(false) is not null)
        {
            summaryState = NoteSummaryState.ChoiceWaiting;
        }
        else
        {
            // With what it was written from: a summary written again can have the same words.
            var seen = new NoteSeenSummary(
                Hash($"{meeting.SummaryNotesRevision}/{meeting.SummarySpeakerRevision}\0{MeetingActionItems.WithoutMarks(summary)}"),
                Hash(meeting.TranscriptText + "\0" + notes));
            if (isReadable && isFinal && notesAreSaved && saved.Seen?.Summary != seen.Summary)
            {
                record = saved with { Seen = seen };
            }

            summaryState = meeting.SpeakerRevision == meeting.SummarySpeakerRevision &&
                (meeting.SummaryNotesRevision ?? meeting.NotesRevision) == meeting.NotesRevision && record.Seen == seen
                ? NoteSummaryState.Current
                : NoteSummaryState.OutOfDate;
        }

        var clients = _environment.Clients.Read();
        var (callNames, isUnreadable) = await CallNamesAsync(id, cancellationToken).ConfigureAwait(false);
        // The names on the call page go with the audio. Who it was with was settled when the route was saved.
        var namesAreMissing = isUnreadable || (callNames is null && !meeting.AudioKept);
        var match = namesAreMissing && saved.Route is { } begun
            ? clients.Setup.Clients.FirstOrDefault(client => client.Id == begun.ClientId) is { } known
                ? new(NoteClientMatchKind.OneClient, known)
                : new(NoteClientMatchKind.NoClient)
            : MatchOf(meeting, callNames, clients.Setup);
        var decision = NoteAutoSendDecision.For(new(
            _time.GetUtcNow(),
            meeting.CreatedAtUtc,
            EndOf(meeting),
            meeting.Title,
            clients,
            match,
            PeopleMayBeMissing: namesAreMissing && saved.Route is null,
            FactsOf,
            isFinal,
            notesAreSaved,
            summaryState,
            parts => MeetingNoteSource.From(meeting, notes, summary ?? string.Empty, parts).HasContent,
            saved.Route,
            isReadable ? Ended(id, directory, saved) : NoteAutoWait.RecordUnreadable));
        return new(meeting, directory, saved, record, decision);
    }

    // What already happened to this meeting, in any of the apps, by a click or by itself.
    private NoteAutoWait? Ended(Guid id, string directory, NoteAutoRecord record)
    {
        var sent = new List<(NoteApp App, SentNote Note)>();
        foreach (var service in _environment.Services)
        {
            if (!service.TryReadSent(directory, out var note))
            {
                return NoteAutoWait.RecordUnreadable;
            }

            sent.Add((service.App, note));
        }

        if (sent.Any(each => each.Note.HasNote))
        {
            return NoteAutoWait.AlreadySent;
        }

        lock (_gate)
        {
            if (_stopped.Contains(id))
            {
                return NoteAutoWait.Stopped;
            }
        }

        // A write of our own that was cut short is looked for by the send. One the person began is theirs to answer.
        return sent.Any(each => each.Note.Removed) ? NoteAutoWait.Stopped
            : record.StoppedFor is { } stopped ? stopped
            : sent.Any(each => each.Note.Pending is { Absent: false } && each.App != record.Route?.Place.App)
                ? NoteAutoWait.Unsure
            : null;
    }

    private NoteAppFacts? FactsOf(NoteApp app) =>
        ServiceOf(app) is { } service && service.Target() is { } target
            ? new(target.IsOn, target.Parts, target.Place, target.OnSince, service.Unavailable)
            : null;

    private NoteSendService? ServiceOf(NoteApp app) =>
        _environment.Services.FirstOrDefault(service => service.App == app);

    private NoteClientMatch MatchOf(MeetingRecord meeting, IReadOnlyList<string>? callNames, NoteClientsSetup setup) =>
        NoteClientMatch.Of(NoteClientMatch.People(meeting, callNames, _environment.OwnNames()), setup.Clients);

    // The store answers null both for no names and for names it cannot read. Only the second leaves a file.
    private async Task<(IReadOnlyList<string>? Names, bool IsUnreadable)> CallNamesAsync(
        Guid id, CancellationToken cancellationToken)
    {
        var store = _environment.Meetings;
        var names = (await store.LoadCallSpeakersAsync(id, cancellationToken).ConfigureAwait(false))?.Names;
        return (names, names is null && File.Exists(Path.Combine(store.GetMeetingDirectory(id), CallNamesFile)));
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // The write can go through later with nothing changed on the meeting: offline, signed out, a file in use.
    private static bool CanPass(NoteSendReason? reason) => reason is NoteSendReason.TimedOut or NoteSendReason.WriteFailed
        or NoteSendReason.NoteLocked or NoteSendReason.VaultMissing or NoteSendReason.FolderMissing
        or NoteSendReason.SignedOut or NoteSendReason.SignInUnreadable or NoteSendReason.OtherWorkspace
        or NoteSendReason.AppMissing;

    private void TryLater(Guid id, NoteSendReason reason)
    {
        lock (_gate)
        {
            var tries = (_waits.GetValueOrDefault(id)?.Tries ?? 0) + 1;
            _waits[id] = new(
                tries, tries <= RetryAfter.Length ? _time.GetUtcNow() + RetryAfter[tries - 1] : null, reason);
        }
    }

    private void Forget(Guid id)
    {
        lock (_gate)
        {
            _ = _waits.Remove(id);
        }
    }

    // False: it was not held for a reason the page was told.
    private bool ForgetTold(Guid id)
    {
        lock (_gate)
        {
            return _told.Remove(id);
        }
    }

    private async Task StopForAsync(
        Guid id, string directory, NoteAutoRecord record, NoteAutoWait wait, NoteSendReason? reason)
    {
        if (!await WriteAsync(id, directory, record with { StoppedFor = wait, Reason = reason }).ConfigureAwait(false))
        {
            // It could not be written down, so at least this run of the app does not try again.
            lock (_gate)
            {
                _ = _stopped.Add(id);
            }
        }
    }

    private Task<bool> WriteAsync(Guid id, string directory, NoteAutoRecord record) =>
        InLaneAsync(id, () =>
        {
            lock (_gate)
            {
                // The person stopped it after this was looked at.
                record = _stopped.Contains(id) ? record with { StoppedFor = NoteAutoWait.Stopped, Reason = null } : record;
            }

            return _records.TryWrite(directory, record);
        });

    // In the lane of a send service, which a meeting being deleted holds: nothing is written into its folder then.
    private async Task<bool> InLaneAsync(Guid id, Func<bool> work) =>
        _environment.Services is [var first, ..] &&
        first.InLaneAsync(id, () => Task.FromResult(work()), CancellationToken.None) is { } lane &&
        await lane.ConfigureAwait(false);

    // Says nothing when the page was last told the same.
    private void TellReason(Guid id, NoteAutoWait wait, NoteSendReason? reason)
    {
        lock (_gate)
        {
            if (_told.TryGetValue(id, out var told) && told == (wait, reason))
            {
                return;
            }

            _told[id] = (wait, reason);
        }

        Tell(id);
    }

    private void Tell(Guid id)
    {
        try
        {
            StateChanged?.Invoke(id);
        }
        catch (Exception)
        {
            // A page that fails to show it must not stop the sending.
        }
    }
}
