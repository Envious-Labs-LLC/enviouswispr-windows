using System.Text.Json;
using EnviousWispr.Core.IO;
using EnviousWispr.Core.NoteApps;

namespace EnviousWispr.Pipeline.NoteApps;

/// <summary>
/// <c>note-clients.json</c> in the data folder: the saved clients and the rule for everyone else. Ref: #842.
/// </summary>
/// <remarks>
/// A file of its own, so a version that does not know clients never writes over them. Every change reads the file
/// first and is refused when it cannot be read, so a file that is busy for a moment loses no client.
/// </remarks>
public sealed class NoteClientStore
{
    private const string FileName = "note-clients.json";
    private const int FormatVersion = 1;

    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly object _sync = new();
    private bool _damaged;

    /// <param name="dataDirectory">Where the app keeps its files.</param>
    public NoteClientStore(string dataDirectory)
        : this(dataDirectory, TimeProvider.System)
    {
    }

    internal NoteClientStore(string dataDirectory, TimeProvider time)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentNullException.ThrowIfNull(time);
        _path = Path.Combine(dataDirectory, FileName);
        _time = time;
    }

    private sealed record SetupFile(int FormatVersion, IReadOnlyList<NoteClient>? Clients, NoteEveryoneElse? EveryoneElse);

    /// <summary>A change was saved. Raised on the thread that made it.</summary>
    public event Action? Changed;

    public NoteClientsRead Read()
    {
        lock (_sync)
        {
            string json;
            try
            {
                json = File.ReadAllText(_path);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // A damaged file that was set aside stays reported until something is saved again.
                return new(NoteClientsSetup.Empty, _damaged ? NoteAppsStoreState.Unreadable : NoteAppsStoreState.Ready);
            }
            catch (Exception exception) when (NoteResults.IsDiskError(exception))
            {
                return new(NoteClientsSetup.Empty, NoteAppsStoreState.Unreadable);
            }

            var version = NoteAppJson.VersionOf(json);
            var file = version is null ? null : NoteAppJson.TryParse<SetupFile>(json);
            var setup = file is not null && (file.Clients ?? []).All(IsUsable)
                ? new NoteClientsSetup(file.Clients ?? [], file.EveryoneElse)
                : null;
            if (version > FormatVersion)
            {
                return new(setup ?? NoteClientsSetup.Empty, NoteAppsStoreState.NewerVersion);
            }

            if (setup is not null)
            {
                return new(setup, NoteAppsStoreState.Ready);
            }

            _damaged = true;
            NoteAppJson.SetAside(_path);
            return new(NoteClientsSetup.Empty, NoteAppsStoreState.Unreadable);
        }
    }

    /// <summary>
    /// Saves a client recognised by this name and number, or gives the one already recognised by them this place.
    /// </summary>
    /// <param name="automatic">True turns sending by itself on from now. False leaves a saved client's switch alone.</param>
    /// <returns>The client as saved. Null: it was not saved.</returns>
    public NoteClient? Save(string name, string? number, NoteClientPlace place, bool automatic)
    {
        ArgumentNullException.ThrowIfNull(place);
        var plain = NoteClientMatch.Plain(name);
        var digits = NoteClientMatch.Digits(number);
        if (plain.Length == 0 || !place.IsWhole)
        {
            return null;
        }

        NoteClient? saved = null;
        return Change(setup =>
        {
            var known = NoteClientMatch.Of([new(plain, digits.Length > 0 ? digits : null)], setup.Clients).Client;
            var client = known ?? new NoteClient(Guid.NewGuid(), plain, [], [], place);
            saved = client with
            {
                Names = With(client.Names, plain, StringComparer.OrdinalIgnoreCase),
                Numbers = digits.Length > 0 ? With(client.Numbers, digits, StringComparer.Ordinal) : client.Numbers,
                Place = place,
                AutomaticSince = client.AutomaticSince ?? (automatic ? _time.GetUtcNow() : null),
            };
            return setup with
            {
                Clients = known is null
                    ? setup.Clients.Append(saved).ToArray()
                    : setup.Clients.Select(each => each.Id == known.Id ? saved : each).ToArray(),
            };
        })
            ? saved
            : null;

        static string[] With(IReadOnlyList<string> known, string value, StringComparer comparer) =>
            known.Contains(value, comparer) ? known.ToArray() : known.Append(value).ToArray();
    }

    /// <summary>Changes only the name that is shown. False when it was not saved.</summary>
    public bool Rename(Guid clientId, string name) =>
        NoteClientMatch.Plain(name) is { Length: > 0 } plain && ChangeClient(clientId, client => client with { Name = plain });

    /// <summary>False when it was not saved. A meeting already waiting still goes where it was first meant for.</summary>
    public bool MoveTo(Guid clientId, NoteClientPlace place)
    {
        ArgumentNullException.ThrowIfNull(place);
        return place.IsWhole && ChangeClient(clientId, client => client with { Place = place });
    }

    /// <summary>Only meetings that start after this are sent. Off cancels what waits. False when it was not saved.</summary>
    public bool SetAutomatic(Guid clientId, bool on) =>
        ChangeClient(clientId, client => client with
        {
            AutomaticSince = on ? client.AutomaticSince ?? _time.GetUtcNow() : null,
        });

    /// <summary>Their meetings then count as with nobody saved. False when it was not saved.</summary>
    public bool Remove(Guid clientId) =>
        Change(setup => setup with { Clients = setup.Clients.Where(client => client.Id != clientId).ToArray() });

    /// <summary>
    /// Sends the meetings that match no client to this app, from the time this was turned on: another app keeps that
    /// time. Null turns it off. False when it was not saved.
    /// </summary>
    public bool SetEveryoneElse(NoteApp? app) =>
        Change(setup => setup.EveryoneElse?.App == app
            ? setup
            : setup with
            {
                EveryoneElse = app is { } chosen
                    ? new(chosen, setup.EveryoneElse?.AutomaticSince ?? _time.GetUtcNow())
                    : null,
            });

    private bool ChangeClient(Guid clientId, Func<NoteClient, NoteClient> change) =>
        Change(setup => setup.Clients.Any(client => client.Id == clientId)
            ? setup with { Clients = setup.Clients.Select(client => client.Id == clientId ? change(client) : client).ToArray() }
            : null);

    private bool Change(Func<NoteClientsSetup, NoteClientsSetup?> change)
    {
        lock (_sync)
        {
            var read = Read();
            try
            {
                // A damaged file was set aside, so nothing is at its place. One that is still there was only busy.
                if (read.State == NoteAppsStoreState.NewerVersion ||
                    (read.State == NoteAppsStoreState.Unreadable && File.Exists(_path)) ||
                    change(read.Setup) is not { } setup)
                {
                    return false;
                }

                var file = new SetupFile(FormatVersion, setup.Clients, setup.EveryoneElse);
                if (!AtomicFileWriter.WriteText(_path, JsonSerializer.Serialize(file, NoteAppJson.Options), flushToDisk: true))
                {
                    return false;
                }

                _damaged = false;
            }
            catch (Exception exception) when (NoteResults.IsDiskError(exception))
            {
                return false;
            }
        }

        Changed?.Invoke();
        return true;
    }

    private static bool IsUsable(NoteClient? client) => client is
    {
        Name: not null, Names: not null, Numbers: not null, Place.IsWhole: true,
    } && client.Id != Guid.Empty;
}
