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
