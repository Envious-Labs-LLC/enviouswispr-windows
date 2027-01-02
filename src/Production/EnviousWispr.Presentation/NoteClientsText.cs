using System.Globalization;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.NoteApps;

namespace EnviousWispr.Presentation;

/// <summary>One notes app as the clients need it.</summary>
/// <param name="Folder">What a person calls the place saved as the app's own.</param>
public sealed record NoteAppNow(NoteApp App, bool IsOn, string Folder);

/// <summary>One client as the card shows them.</summary>
public sealed record NoteClientRow(Guid Id, string Name, string Line, bool IsAutomatic);

/// <summary>The last row: every meeting that matches no client.</summary>
/// <param name="Line">Null: nothing true can be said, because the file could not be read.</param>
public sealed record NoteEveryoneElseRow(string? Line, bool IsAutomatic, bool CanSwitch, bool CanEdit);

/// <param name="IsEmpty">Known to hold no client. A file that could not be read is not that.</param>
/// <param name="CanChange">False: a newer version wrote the file.</param>
public sealed record NoteClientsCard(
    IReadOnlyList<NoteClientRow> Clients,
    bool IsEmpty,
    NoteEveryoneElseRow EveryoneElse,
    bool CanChange,
    string? Problem);

/// <summary>What the Clients card on the Note Apps tab shows, and its words. Ref: #842.</summary>
public static class NoteClientsText
{
    public static string Edit => Loc.T("Edit");
    public static string EditTitle => Loc.T("Edit client");
    public static string NameLabel => Loc.T("Name");
    public static string AppLabel => Loc.T("App");
    public static string PageLabel => Loc.T("Page");
    public static string RemoveClient => Loc.T("Remove client");
    public static string EveryoneElse => Loc.T("Everyone else");
    public static string WhichApp => Loc.T("Which app gets these notes?");
    public static string EveryoneElseSwitchName => Loc.T("Send all other notes automatically");
    public static string TurnOn => Loc.T("Turn on");

    public static string SendFuture(string client) => Loc.Format("Send future meetings with {0} here", client);

    public static string SentButNotSaved(string client) =>
        Loc.Format("The note was sent, but {0} could not be saved. Notes of future meetings still wait for your click.", client);

    public static string SwitchName(string client) => Loc.Format("Send {0} notes automatically", client);

    public static string EditName(string client) => Loc.Format("Edit {0}", client);

    public static string AppIsOff(NoteApp app) =>
        Loc.Format("{0} is off, so these notes are not sent.", MeetingNoteAppsText.Name(app));

    /// <summary>The apps in the order the page shows them.</summary>
    /// <param name="oneNoteInstalled">OneNote that is not on this PC can take no note, as its own card says.</param>
    public static IReadOnlyList<NoteAppNow> Apps(
        ObsidianSetup? obsidian, NotionSetup? notion, OneNoteSetup? oneNote, bool oneNoteInstalled) =>
    [
        new(NoteApp.Obsidian, obsidian is { IsOn: true }, obsidian is null ? string.Empty : VaultFolder(obsidian.Folder, obsidian.VaultName)),
        new(NoteApp.Notion, notion is { IsOn: true }, notion is null ? string.Empty : MeetingNoteAppsText.Notion.PageTitle(notion.PageName)),
        new(NoteApp.OneNote, oneNoteInstalled && oneNote is { IsOn: true }, oneNote?.SectionName ?? string.Empty),
    ];

    public static NoteClientsCard Card(NoteClientsRead read, IReadOnlyList<NoteAppNow> apps, bool notSaved)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(apps);
        var canChange = read.State != NoteAppsStoreState.NewerVersion;
        var clients = read.Setup.Clients
            .OrderBy(client => client.Name, StringComparer.Create(CultureInfo.GetCultureInfo(Loc.Language), ignoreCase: true))
            .Select(client => new NoteClientRow(
                client.Id,
                client.Name,
                IsOn(apps, client.Place.App)
                    ? $"{MeetingNoteAppsText.Name(client.Place.App)}, {PlaceName(client.Place)}"
                    : AppIsOff(client.Place.App),
                client.AutomaticSince is not null))
            .ToArray();
        var everyone = read.Setup.EveryoneElse;
        var anyOn = apps.Any(app => app.IsOn);
        return new(
            clients,
            IsEmpty: clients.Length == 0 && read.State == NoteAppsStoreState.Ready,
            new(
                everyone is null && read.State != NoteAppsStoreState.Ready ? null : EveryoneElseLine(everyone, apps),
                IsAutomatic: everyone is not null,
                // One that is on can always be turned off, also when its app was turned off after it.
                CanSwitch: canChange && (anyOn || everyone is not null),
                CanEdit: canChange && (anyOn || everyone is not null)),
            canChange,
            Problem(read.State, notSaved));
    }

    /// <summary>The apps to choose from: those that are on, and the one in use now.</summary>
    public static IReadOnlyList<NoteApp> Choices(IReadOnlyList<NoteAppNow> apps, NoteApp? current) =>
        apps.Where(app => app.IsOn || app.App == current).Select(app => app.App).ToArray();

    /// <summary>What a person calls a client's place.</summary>
    public static string PlaceName(NoteClientPlace place)
    {
        ArgumentNullException.ThrowIfNull(place);
        return place.App switch
        {
            NoteApp.Notion => MeetingNoteAppsText.Notion.PageTitle(place.FolderName),
            NoteApp.Obsidian => VaultFolder(place.FolderName, place.HomeName),
            _ => place.FolderName,
        };
    }

    /// <summary>What is asked before a client goes: what happens to the sent notes and to future meetings.</summary>
    public static (string Title, string Body) RemoveQuestion(
        string client, NoteEveryoneElse? everyoneElse, IReadOnlyList<NoteAppNow> apps)
    {
        ArgumentNullException.ThrowIfNull(apps);
        var sent = Loc.T("Notes that you already sent stay where they are.");
        var future = apps.FirstOrDefault(app => app.IsOn && app.App == everyoneElse?.App) is { } next
            ? Loc.Format(
                "Notes of future meetings with {0} go to {1} in {2} by themselves, as for everyone else.",
                client, next.Folder, MeetingNoteAppsText.Name(next.App))
            : Loc.Format("Notes of future meetings with {0} wait for your click.", client);
        return (Loc.Format("Remove {0}?", client), $"{sent} {future}");
    }

    // The vault itself has no folder name of its own, so it goes by the vault's.
    private static string VaultFolder(string folder, string vault) => folder.Length == 0 ? vault : folder;

    private static bool IsOn(IReadOnlyList<NoteAppNow> apps, NoteApp app) => apps.Any(each => each.App == app && each.IsOn);

    private static string EveryoneElseLine(NoteEveryoneElse? everyone, IReadOnlyList<NoteAppNow> apps)
    {
        if (everyone is null)
        {
            return apps.Any(app => app.IsOn)
                ? Loc.T("These notes wait for your click.")
                : Loc.T("Set up an app above first.");
        }

        return apps.FirstOrDefault(app => app.IsOn && app.App == everyone.App) is { } to
            ? Loc.Format("These notes go to {0} in {1} by themselves.", to.Folder, MeetingNoteAppsText.Name(to.App))
            : AppIsOff(everyone.App);
    }

    private static string? Problem(NoteAppsStoreState state, bool notSaved)
    {
        var store = state switch
        {
            NoteAppsStoreState.Unreadable => Loc.T(
                "Your clients could not be read, so no note goes by itself now. If this stays, choose your clients again."),
            NoteAppsStoreState.NewerVersion => MeetingNoteAppsText.StoreProblem(state),
            _ => null,
        };
        return notSaved
            ? store is null ? MeetingNoteAppsText.ChoiceNotSaved : $"{MeetingNoteAppsText.ChoiceNotSaved} {store}"
            : store;
    }
}

/// <summary>What a meeting's page says about sending it by itself, and the one thing to do about it. Ref: #842.</summary>
public static class NoteAutoText
{
    public static string StopNotSaved =>
        Loc.T("We could not save this. These notes are not sent until you close EnviousWispr.");

    /// <summary>The app the line is about. Null: it is not settled.</summary>
    public static NoteApp? AppOf(NoteAutoState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return (state.Place ?? state.Client?.Place)?.App;
    }

    /// <summary>
    /// The line, and the app whose own line gives way to it because both are about the same try. A try the person
    /// made speaks for itself.
    /// </summary>
    /// <param name="stateOf">What each app's service says of this meeting.</param>
    /// <param name="triedByHand">Whether this page's own send to an app is running or failed.</param>
    public static (NoteLine? Line, NoteApp? InPlaceOf) Shown(
        NoteAutoState state,
        bool isAnythingAutomatic,
        DateTimeOffset now,
        Func<NoteApp, NotePageState?> stateOf,
        Func<NoteApp, bool> triedByHand)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(stateOf);
        ArgumentNullException.ThrowIfNull(triedByHand);
        // What turned it off is on again or the client is gone, and the meeting still stays stopped.
        if ((state.Wait == NoteAutoWait.AppOff && AppOf(state) is { } off && stateOf(off)?.IsOn == true) ||
            (state.Wait == NoteAutoWait.ClientSwitchedOff && state.Client is null or { AutomaticSince: not null }))
        {
            state = state with { Wait = NoteAutoWait.Stopped, Reason = null };
        }

        var app = state.Place?.App;
        var status = app is { } to ? stateOf(to)?.Status : null;
        // Without a reason it is not our own write that was left open, and the app it was for says so.
        var appSaysIt = state.Wait == NoteAutoWait.Unsure &&
            (state.Reason is null || status is not (NotePageStatus.Failed or NotePageStatus.NotSent));
        if ((app is { } tried && triedByHand(tried)) || status == NotePageStatus.Sending || appSaysIt)
        {
            return (null, null);
        }

        // Any other reason says nothing about a try that failed, so that one keeps its line.
        var isSameTry = status == NotePageStatus.Failed &&
            state.Wait is null or NoteAutoWait.AppNotReady or NoteAutoWait.Failed or NoteAutoWait.Unsure or NoteAutoWait.Stopped;
        return (Line(state, isAnythingAutomatic, now), isSameTry ? app : null);
    }

    /// <summary>Null: there is nothing to say, or the app's own line says it.</summary>
    public static NoteLine? Line(NoteAutoState state, bool isAnythingAutomatic, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(state);
        var app = AppOf(state) is { } known ? MeetingNoteAppsText.Name(known) : string.Empty;
        var client = state.Client?.Name ?? string.Empty;
        NoteLineButton stop = new(Loc.T("Don't send this one"), NoteLineAction.DoNotSend);
        NoteLineButton sendNotes = new(Loc.T("Send notes"), NoteLineAction.SendNotes);
        return state.Wait switch
        {
            null => Goes(Loc.Format("These notes go to {0} by themselves now.", app)),
            NoteAutoWait.NoRoute => isAnythingAutomatic
                ? Click(Loc.T("These notes wait for your click: this meeting was with no saved client."))
                : null,
            NoteAutoWait.SetupUnreadable =>
                Click(Loc.T("These notes wait for your click: your clients could not be read.")),
            NoteAutoWait.ClientSwitchedOff =>
                Click(Loc.Format("These notes wait for your click: automatic sending is off for {0}.", client)),
            NoteAutoWait.SeveralClients =>
                Click(Loc.T("These notes wait for your click: more than one of your clients was there.")),
            NoteAutoWait.OthersPresent =>
                Click(Loc.Format("These notes wait for your click: we cannot tell if everybody there belongs to {0}.", client)),
            NoteAutoWait.PeopleNotKnown =>
                Click(Loc.T("These notes wait for your click: we can no longer check who was there.")),
            NoteAutoWait.InterviewTitle =>
                Click(Loc.T("These notes wait for your click: the title says this was an interview.")),
            NoteAutoWait.BeforeSwitch =>
                Click(Loc.T("These notes wait for your click: this meeting was before you turned on automatic sending.")),
            NoteAutoWait.TooOld => Click(Loc.Format(
                "These notes wait for your click: this meeting is more than {0} days old.",
                NoteAutoSendDecision.LongestAgo.Days)),
            NoteAutoWait.AppOff => new(
                NoteLineKind.Waiting,
                Loc.Format("These notes wait for your click: {0} is off.", app),
                [new(Loc.Format("Turn on {0}…", app), NoteLineAction.TurnOnApp)]),
            NoteAutoWait.AppNotReady or NoteAutoWait.Failed => NotSent(),
            NoteAutoWait.TranscriptNotFinal =>
                Goes(Loc.Format("These notes go to {0} when the transcript is ready.", app)),
            NoteAutoWait.NotesNotSaved =>
                Goes(Loc.Format("These notes go to {0} when what you typed is saved.", app)),
            NoteAutoWait.SummaryNotWritten => Goes(
                Loc.Format("These notes go to {0} when the summary is written.", app),
                new NoteLineButton(Loc.T("Write summary"), NoteLineAction.WriteSummary)),
            NoteAutoWait.SummaryChoiceWaiting =>
                Goes(Loc.Format("These notes go to {0} when you choose which summary to keep.", app)),
            NoteAutoWait.SummaryOutOfDate => Goes(
                Loc.Format("These notes wait to go to {0}: the summary is out of date.", app),
                new NoteLineButton(Loc.T("Write summary again"), NoteLineAction.WriteSummary)),
            NoteAutoWait.NothingToSend =>
                Goes(Loc.Format("These notes go to {0} when there is something to send.", app)),
            NoteAutoWait.AlreadySent => null,
            NoteAutoWait.Stopped => Click(Loc.T("This meeting is no longer sent by itself.")),
            NoteAutoWait.Unsure => MeetingNoteAppsText.Failed(
                AppOf(state) ?? NoteApp.Obsidian, NoteSendReason.Unsure, isUpdate: false, folder: null, vaultName: null) with
            {
                Buttons = [new(Loc.T("Send again"), NoteLineAction.SendAgainThere)],
            },
            NoteAutoWait.RouteChanged =>
                Click(Loc.T("These notes wait for your click: who this meeting was with has changed.")),
            NoteAutoWait.RecordUnreadable =>
                Click(Loc.T("These notes wait for your click: we could not read if they were sent.")),
            _ => throw new ArgumentOutOfRangeException(nameof(state), state.Wait, "This reason has no words."),
        };

        NoteLine Click(string text) => new(NoteLineKind.Waiting, text, [sendNotes]);

        NoteLine Goes(string text, params NoteLineButton[] first) => new(NoteLineKind.Waiting, text, [.. first, stop]);

        NoteLine NotSent()
        {
            if (AppOf(state) is not { } to || state.Reason == NoteSendReason.NotSetUp)
            {
                return Click(Loc.T("These notes wait for your click: their app is not set up."));
            }

            var place = state.Place ?? state.Client?.Place;
            var text = state.Reason == NoteSendReason.OtherWorkspace
                ? Loc.Format(
                    "These notes go to the {0} workspace in Notion. Sign in there to send them.",
                    MeetingNoteAppsText.Notion.Workspace(place?.HomeName))
                : MeetingNoteAppsText.Failed(to, state.Reason, isUpdate: false, place?.FolderName, place?.HomeName).Text;
            if (state.NextTryAt > now)
            {
                text = $"{text} {Loc.Format("We try again at {0}.", state.NextTryAt!.Value.ToLocalTime().ToString("t", Loc.Dates))}";
            }

            NoteLineButton[] acts = state.Reason is NoteSendReason.PlaceReadOnly or NoteSendReason.VaultMissing ||
                (state.Reason == NoteSendReason.FolderMissing && to != NoteApp.Obsidian)
                ? AnotherPlace(to)
                : Act(to) is { } act ? [act] : [];
            // Also with no time to name: the next start or a changed setup tries again.
            return new(NoteLineKind.Warning, text, [.. acts, stop]);
        }

        NoteLineButton? Act(NoteApp to) => state.Reason switch
        {
            NoteSendReason.SignedOut or NoteSendReason.OtherWorkspace => new(Loc.T("Sign in"), NoteLineAction.SignIn),
            NoteSendReason.FolderMissing => new(Loc.T("Create it"), NoteLineAction.CreateFolderThere),
            NoteSendReason.TooLong => new(Loc.T("Send without transcript"), NoteLineAction.SendThereWithoutTranscript),
            NoteSendReason.Unsure or NoteSendReason.RecordNotSaved => new(Loc.T("Send again"), NoteLineAction.SendAgainThere),
            NoteSendReason.AppMissing => sendNotes,
            NoteSendReason.NotAllowed or NoteSendReason.NewerVersion => null,
            _ => new(Loc.T("Try again"), NoteLineAction.TryAgainThere),
        };

        // A client's place is changed at the client, anybody else's at the app. This meeting keeps the place it was
        // meant for, so only a send by hand brings it to the new one.
        NoteLineButton[] AnotherPlace(NoteApp to) => state.Client is not null
            ? [new(NoteClientsText.EditTitle, NoteLineAction.EditClients), sendNotes]
            : to switch
            {
                NoteApp.Notion => [new(Loc.T("Choose page…"), NoteLineAction.ChoosePage), sendNotes],
                NoteApp.OneNote => [new(Loc.T("Choose section…"), NoteLineAction.ChooseSection), sendNotes],
                _ when state.Reason == NoteSendReason.VaultMissing =>
                    [new(Loc.T("Choose vault…"), NoteLineAction.ChooseVault), sendNotes],
                // This one sends by hand itself.
                _ => [new(Loc.T("Choose folder…"), NoteLineAction.ChooseFolder)],
            };
    }
}
