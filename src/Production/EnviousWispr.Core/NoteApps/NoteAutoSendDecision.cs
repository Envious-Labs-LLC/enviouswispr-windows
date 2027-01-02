namespace EnviousWispr.Core.NoteApps;

/// <summary>Why a meeting is not sent by itself. A closed list: the meeting's page says each in its own words.</summary>
public enum NoteAutoWait
{
    /// <summary>Nothing that is on takes this meeting.</summary>
    NoRoute,

    /// <summary>The saved clients cannot be read now.</summary>
    SetupUnreadable,

    /// <summary>It is with a client whose own switch is off. It never goes to Everyone else.</summary>
    ClientSwitchedOff,
    SeveralClients,

    /// <summary>Somebody is in it who is not known to belong to the client.</summary>
    OthersPresent,

    /// <summary>The names the call page showed went with the audio or cannot be read, so who was there cannot be told.</summary>
    PeopleNotKnown,
    InterviewTitle,

    /// <summary>It started before the switch was turned on, or ended before its app was.</summary>
    BeforeSwitch,
    TooOld,

    /// <summary>The app to send to is turned off.</summary>
    AppOff,

    /// <summary>The app is on and cannot take a note now; the reason says why.</summary>
    AppNotReady,
    TranscriptNotFinal,
    NotesNotSaved,
    SummaryNotWritten,

    /// <summary>A second summary waits for the person to choose between the two.</summary>
    SummaryChoiceWaiting,

    /// <summary>The transcript, the notes or a speaker's name changed after the summary was written.</summary>
    SummaryOutOfDate,
    NothingToSend,

    /// <summary>A note of this meeting is, or was, in one of the apps.</summary>
    AlreadySent,

    /// <summary>The person stopped it or removed the note.</summary>
    Stopped,

    /// <summary>A write was interrupted and nothing says whether the note arrived.</summary>
    Unsure,

    /// <summary>It was tried and did not work; the reason says why.</summary>
    Failed,

    /// <summary>The place it was first meant for is no longer the one for this meeting.</summary>
    RouteChanged,

    /// <summary>A newer version wrote this meeting's record, or it cannot be read.</summary>
    RecordUnreadable,
}

public enum NoteSummaryState
{
    Current,
    NotWritten,
    ChoiceWaiting,
    OutOfDate,
}

/// <summary>Where one meeting goes by itself. Saved before the first write, and every later try uses it.</summary>
/// <param name="ClientId">Null: by the rule for Everyone else.</param>
public sealed record NoteAutoRoute(NoteClientPlace Place, NoteParts Parts, Guid? ClientId);

/// <summary>One notes app, as it stands now.</summary>
/// <param name="Place">The place saved as the app's own.</param>
/// <param name="OnSince">When the app was last turned on. Null: that is not known.</param>
/// <param name="Unavailable">Why the app could not take a note for a place now. Null: nothing is known to be in the way.</param>
public sealed record NoteAppFacts(
    bool IsOn,
    NoteParts Parts,
    NoteClientPlace Place,
    DateTimeOffset? OnSince,
    Func<NoteClientPlace, NoteSendReason?> Unavailable)
{
    /// <summary>A meeting that had ended when the app was turned on is not sent by itself, as one that waited was cancelled.</summary>
    public static bool IsTooEarly(DateTimeOffset? endedAt, DateTimeOffset? onSince) => endedAt <= onSince;
}

/// <summary>Everything the decision is made from.</summary>
/// <param name="EndedAt">When it ended; its start when that is not known. Null: it is still being recorded.</param>
/// <param name="PeopleMayBeMissing">Names that were known are gone with the audio, or cannot be read.</param>
/// <param name="AppOf">Null for an app that was never set up or whose setup cannot be read.</param>
/// <param name="Begun">The route saved by an earlier try.</param>
/// <param name="Earlier">What already happened to this meeting that ends it.</param>
public sealed record NoteAutoFacts(
    DateTimeOffset Now,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string? Title,
    NoteClientsRead Clients,
    NoteClientMatch Match,
    bool PeopleMayBeMissing,
    Func<NoteApp, NoteAppFacts?> AppOf,
    bool TranscriptIsFinal,
    bool NotesAreSaved,
    NoteSummaryState Summary,
    Func<NoteParts, bool> HasContent,
    NoteAutoRoute? Begun = null,
    NoteAutoWait? Earlier = null);

/// <summary>Whether a meeting is sent by itself, and where, or why not. Ref: #842.</summary>
/// <param name="Route">Where it goes. With a <paramref name="Wait"/>: where it would have gone, as far as that is known.</param>
/// <param name="Reason">What is in the way at the app, for <see cref="NoteAutoWait.AppNotReady"/>.</param>
public sealed record NoteAutoSendDecision(
    NoteAutoWait? Wait, NoteAutoRoute? Route = null, NoteClient? Client = null, NoteSendReason? Reason = null)
{
    public static TimeSpan LongestAgo { get; } = TimeSpan.FromDays(7);

    /// <summary>The reasons that end a send that is waiting, because what allowed it is gone.</summary>
    public bool EndsWhatWaits => Wait is NoteAutoWait.NoRoute or NoteAutoWait.ClientSwitchedOff or NoteAutoWait.BeforeSwitch
        or NoteAutoWait.TooOld or NoteAutoWait.AppOff or NoteAutoWait.RouteChanged;

    public static NoteAutoSendDecision For(NoteAutoFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var client = facts.Match.Client;
        NoteAutoRoute? route = null;
        NoteAutoSendDecision Waits(NoteAutoWait wait, NoteSendReason? reason = null) => new(wait, route, client, reason);

        var setup = facts.Clients.Setup;
        if (facts.Clients.State == NoteAppsStoreState.Unreadable)
        {
            return Waits(NoteAutoWait.SetupUnreadable);
        }

        if (!setup.IsAnythingAutomatic)
        {
            return Waits(NoteAutoWait.NoRoute);
        }

        if (facts.Earlier is { } earlier)
        {
            return Waits(earlier);
        }

        // Who it was with settles the route first: a client's meeting never falls through to Everyone else.
        if (facts.Match.Kind == NoteClientMatchKind.SeveralClients)
        {
            return Waits(NoteAutoWait.SeveralClients);
        }

        if (facts.PeopleMayBeMissing)
        {
            return Waits(NoteAutoWait.PeopleNotKnown);
        }

        if ((client is null ? setup.EveryoneElse?.AutomaticSince : client.AutomaticSince) is not { } since)
        {
            return Waits(client is null ? NoteAutoWait.NoRoute : NoteAutoWait.ClientSwitchedOff);
        }

        if (facts.Match.Kind == NoteClientMatchKind.ClientAndOthers)
        {
            return Waits(NoteAutoWait.OthersPresent);
        }

        if (facts.Begun is { } begun && begun.ClientId != client?.Id)
        {
            return Waits(NoteAutoWait.RouteChanged);
        }

        if (NoteClientMatch.IsInterview(facts.Title))
        {
            return Waits(NoteAutoWait.InterviewTitle);
        }

        if (facts.StartedAt <= since)
        {
            return Waits(NoteAutoWait.BeforeSwitch);
        }

        if (facts.Now - facts.StartedAt >= LongestAgo)
        {
            return Waits(NoteAutoWait.TooOld);
        }

        if (facts.AppOf(facts.Begun?.Place.App ?? client?.Place.App ?? setup.EveryoneElse!.App) is not { } app)
        {
            return Waits(NoteAutoWait.AppNotReady, NoteSendReason.NotSetUp);
        }

        route = facts.Begun ?? new(client?.Place ?? app.Place, app.Parts, client?.Id);
        if (!app.IsOn)
        {
            return Waits(NoteAutoWait.AppOff);
        }

        if (NoteAppFacts.IsTooEarly(facts.EndedAt, app.OnSince))
        {
            return Waits(NoteAutoWait.BeforeSwitch);
        }

        if (!facts.TranscriptIsFinal)
        {
            return Waits(NoteAutoWait.TranscriptNotFinal);
        }

        if (!facts.NotesAreSaved)
        {
            return Waits(NoteAutoWait.NotesNotSaved);
        }

        if (route.Parts.Summary && facts.Summary != NoteSummaryState.Current)
        {
            return Waits(facts.Summary switch
            {
                NoteSummaryState.ChoiceWaiting => NoteAutoWait.SummaryChoiceWaiting,
                NoteSummaryState.OutOfDate => NoteAutoWait.SummaryOutOfDate,
                _ => NoteAutoWait.SummaryNotWritten,
            });
        }

        if (!facts.HasContent(route.Parts))
        {
            return Waits(NoteAutoWait.NothingToSend);
        }

        return app.Unavailable(route.Place) is { } reason
            ? Waits(NoteAutoWait.AppNotReady, reason)
            : new(null, route, client);
    }
}

/// <summary>What a meeting's page shows about sending by itself.</summary>
/// <param name="Wait">Null: it is being sent, or is about to be.</param>
/// <param name="Reason">What was in the way at the app.</param>
/// <param name="Place">Where it goes or was to go; "Try again" sends there.</param>
/// <param name="NextTryAt">When it is tried again in this run of the app. Null: not before the next start.</param>
public sealed record NoteAutoState(
    NoteAutoWait? Wait,
    NoteSendReason? Reason = null,
    NoteClientPlace? Place = null,
    NoteClient? Client = null,
    DateTimeOffset? NextTryAt = null);
