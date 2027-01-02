using System.Text.Json.Serialization;

namespace EnviousWispr.Core.NoteApps;

/// <summary>One place in one notes app, apart from the place saved as that app's own.</summary>
/// <param name="Home">The vault's path, the workspace's id or the notebook's path.</param>
/// <param name="HomeName">What a person calls it.</param>
/// <param name="Folder">The folder in the vault, the page's id or the section's path.</param>
/// <param name="FolderName">What a person calls it.</param>
public sealed record NoteClientPlace(NoteApp App, string Home, string HomeName, string Folder, string FolderName)
{
    /// <summary>A file can leave any of them out.</summary>
    [JsonIgnore]
    public bool IsWhole => Home is { Length: > 0 } && HomeName is not null && Folder is not null && FolderName is not null;
}

/// <summary>A person or company whose meetings go to one place. Ref: #842.</summary>
/// <param name="Name">What the person calls them. Changing it changes nobody who is recognised.</param>
/// <param name="Names">The full names they are recognised by.</param>
/// <param name="Numbers">The phone numbers they are recognised by, as digits.</param>
/// <param name="AutomaticSince">When sending by itself was turned on. Null: it is off.</param>
public sealed record NoteClient(
    Guid Id,
    string Name,
    IReadOnlyList<string> Names,
    IReadOnlyList<string> Numbers,
    NoteClientPlace Place,
    DateTimeOffset? AutomaticSince = null);

/// <summary>Meetings that match no client go to this app, to the place saved as its own.</summary>
public sealed record NoteEveryoneElse(NoteApp App, DateTimeOffset AutomaticSince);

/// <param name="EveryoneElse">Null: off, as it starts.</param>
public sealed record NoteClientsSetup(IReadOnlyList<NoteClient> Clients, NoteEveryoneElse? EveryoneElse = null)
{
    public static NoteClientsSetup Empty { get; } = new([]);

    [JsonIgnore]
    public bool IsAnythingAutomatic => EveryoneElse is not null || Clients.Any(client => client.AutomaticSince is not null);
}

public sealed record NoteClientsRead(NoteClientsSetup Setup, NoteAppsStoreState State);
