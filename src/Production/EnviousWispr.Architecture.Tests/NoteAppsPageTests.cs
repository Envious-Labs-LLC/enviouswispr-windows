using System.Xml.Linq;
using EnviousWispr.Core.NoteApps;
using EnviousWispr.Pipeline.NoteApps;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The Note Apps tab: the Clients card's words and states over the real store, and how the page is wired. Ref: #842.</summary>
/// <remarks>ITS LIMIT: no test starts the app, so that a press reaches the handlers is seen only on the running page.</remarks>
public sealed class NoteAppsPageTests : IDisposable
{
    private const string Newer = "A newer version of EnviousWispr saved these settings, so you cannot change them here.";
    private const string Unreadable =
        "Your clients could not be read, so no note goes by itself now. If this stays, choose your clients again.";

    private static readonly NoteAppNow[] ObsidianOn =
        [new(NoteApp.Obsidian, true, "Meetings"), new(NoteApp.Notion, false, "Work"), new(NoteApp.OneNote, false, "")];

    private static readonly NoteAppNow[] BothOn = [ObsidianOn[0], new(NoteApp.Notion, true, "Work"), ObsidianOn[2]];
    private static readonly NoteAppNow[] NoneOn = [ObsidianOn[0] with { IsOn = false }, ObsidianOn[1], ObsidianOn[2]];

    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private readonly string _root = Directory.CreateTempSubdirectory("ew-note-page-").FullName;
    private readonly NoteClientStore _store;

    public NoteAppsPageTests() => _store = new(_root);

    private string FilePath => Path.Combine(_root, "note-clients.json");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private NoteClientsCard Card(NoteAppNow[] apps, bool notSaved = false) => NoteClientsText.Card(_store.Read(), apps, notSaved);

    private static NoteClientPlace Place(NoteApp app, string folder) => new(app, "home", "Home", folder, folder);

    // The user is told that there is no client, and where one comes from.
    [Fact]
    public void WithNoClientTheCardSaysSoAndKeepsEveryoneElse()
    {
        var card = Card(ObsidianOn);

        Assert.True(card.IsEmpty);
        Assert.Empty(card.Clients);
        Assert.Null(card.Problem);
        Assert.Equal(new("These notes wait for your click.", IsAutomatic: false, CanSwitch: true, CanEdit: true), card.EveryoneElse);
    }

    // The user finds a client by name and sees where the notes go, or why they do not.
    [Fact]
    public void ClientsAreSortedByNameAndEachSaysWhereItsNotesGo()
    {
        _store.Save("Zoe Park", null, Place(NoteApp.Obsidian, "Clients/Zoe"), automatic: true);
        _store.Save("émile Roy", null, Place(NoteApp.Notion, "Work"), automatic: true);
        _store.Save("Adam Lee", null, Place(NoteApp.Obsidian, ""), automatic: false);

        var card = Card(ObsidianOn);

        Assert.Equal(
            [
                ("Adam Lee", "Obsidian, Home", false),
                ("émile Roy", "Notion is off, so these notes are not sent.", true),
                ("Zoe Park", "Obsidian, Clients/Zoe", true),
            ],
            card.Clients.Select(client => (client.Name, client.Line, client.IsAutomatic)));
        Assert.False(card.IsEmpty);
        Assert.Equal("Notion, Work", Card(BothOn).Clients[1].Line);
    }

    // A file that cannot be read must never look like a list with nobody in it.
    [Fact]
    public void AFileThatCannotBeReadSaysSoAndIsNeverAnEmptyList()
    {
        File.WriteAllText(FilePath, "{ broken");

        var damaged = Card(ObsidianOn);

        Assert.Equal((false, Unreadable), (damaged.IsEmpty, damaged.Problem));
        Assert.Null(damaged.EveryoneElse.Line);

        // The damaged file was set aside, so a new choice is saved and the problem goes.
        Assert.True(_store.SetEveryoneElse(NoteApp.Obsidian));
        Assert.Null(Card(ObsidianOn).Problem);
    }

    [Fact]
    public void AFileOfANewerVersionShowsItsClientsAndCannotBeChanged()
    {
        _store.Save("Zoe Park", null, Place(NoteApp.Obsidian, "Zoe"), automatic: true);
        var json = File.ReadAllText(FilePath);
        var newer = json.Replace("\"formatVersion\": 1", "\"formatVersion\": 2", StringComparison.OrdinalIgnoreCase)
            .Replace("\"formatVersion\":1", "\"formatVersion\":2", StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(json, newer);
        File.WriteAllText(FilePath, newer);

        var card = Card(ObsidianOn);

        Assert.Equal((false, false, Newer), (card.CanChange, card.IsEmpty, card.Problem));
        Assert.Equal("Zoe Park", Assert.Single(card.Clients).Name);
        Assert.Equal((false, false), (card.EveryoneElse.CanSwitch, card.EveryoneElse.CanEdit));
        Assert.False(_store.SetAutomatic(card.Clients[0].Id, false));
    }

    // The card is drawn from what is saved, so the switch the person pressed goes back when that was refused.
    [Fact]
    public void ARefusedSaveLeavesTheSwitchAsItWasAndSaysSo()
    {
        var zoe = _store.Save("Zoe Park", null, Place(NoteApp.Obsidian, "Zoe"), automatic: false)!;
        bool saved;
        NoteClientsCard card;
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            saved = _store.SetAutomatic(zoe.Id, on: true);
            card = Card(ObsidianOn, notSaved: !saved);
        }

        Assert.False(saved);
        Assert.False(Assert.Single(card.Clients).IsAutomatic);
        Assert.Equal("Your choice could not be saved. Try again.", card.Problem);

        Assert.True(_store.SetAutomatic(zoe.Id, on: true));
        Assert.True(Assert.Single(Card(ObsidianOn).Clients).IsAutomatic);
    }

    [Fact]
    public void AnEditChangesTheClientAndNothingElse()
    {
        var zoe = _store.Save("Zoe Park", null, Place(NoteApp.Obsidian, "Zoe"), automatic: true)!;

        Assert.True(_store.Rename(zoe.Id, "Zoe") && _store.MoveTo(zoe.Id, Place(NoteApp.Notion, "Calls")));

        Assert.Equal(new NoteClientRow(zoe.Id, "Zoe", "Notion, Calls", true), Assert.Single(Card(BothOn).Clients));
        Assert.True(_store.Remove(zoe.Id));
        Assert.True(Card(BothOn).IsEmpty);
    }

    // Everyone else can be turned on only when an app could take the notes, and off always.
    [Fact]
    public void EveryoneElseNeedsAnAppThatIsOn()
    {
        Assert.Equal(
            new("Set up an app above first.", IsAutomatic: false, CanSwitch: false, CanEdit: false), Card(NoneOn).EveryoneElse);

        _store.SetEveryoneElse(NoteApp.Obsidian);

        Assert.Equal("These notes go to Meetings in Obsidian by themselves.", Card(ObsidianOn).EveryoneElse.Line);
        Assert.Equal(
            new("Obsidian is off, so these notes are not sent.", IsAutomatic: true, CanSwitch: true, CanEdit: true),
            Card(NoneOn).EveryoneElse);
    }

    [Fact]
    public void OnlyAppsThatAreOnAreOfferedAndTheOneInUse()
    {
        Assert.Equal([NoteApp.Obsidian], NoteClientsText.Choices(ObsidianOn, null));
        Assert.Equal([NoteApp.Obsidian, NoteApp.OneNote], NoteClientsText.Choices(ObsidianOn, NoteApp.OneNote));
        Assert.Empty(NoteClientsText.Choices(NoneOn, null));
    }

    [Fact]
    public void TheAppsAreReadFromTheirOwnSetups()
    {
        var parts = NoteParts.Default;
        var apps = NoteClientsText.Apps(
            new ObsidianSetup(true, parts, @"C:\Notes\Work", ""),
            new NotionSetup(false, parts, "w", "Acme", "p", ""),
            new OneNoteSetup(true, parts, "n", "Book", "s", "Calls"),
            oneNoteInstalled: false);

        Assert.Equal(
            [
                new(NoteApp.Obsidian, true, "Work"),
                new(NoteApp.Notion, false, "Untitled"),
                // As its own card: OneNote that is not on this PC is not on.
                new(NoteApp.OneNote, false, "Calls"),
            ],
            apps);
    }

    [Fact]
    public void RemovingAClientSaysWhatHappensToSentNotesAndToFutureMeetings()
    {
        var waits = NoteClientsText.RemoveQuestion("Zoe", null, ObsidianOn);
        var goes = NoteClientsText.RemoveQuestion("Zoe", new(NoteApp.Obsidian, DateTimeOffset.UnixEpoch), ObsidianOn);
        var off = NoteClientsText.RemoveQuestion("Zoe", new(NoteApp.Obsidian, DateTimeOffset.UnixEpoch), NoneOn);

        Assert.Equal(
            ("Remove Zoe?",
                "Notes that you already sent stay where they are. Notes of future meetings with Zoe wait for your click."),
            waits);
        Assert.Equal(
            "Notes that you already sent stay where they are. Notes of future meetings with Zoe go to Meetings in Obsidian by themselves, as for everyone else.",
            goes.Body);
        Assert.Equal(waits, off);
    }

    // Without these a switch has no name for a screen reader, or a press of one does nothing.
    [Fact]
    public void TheTabIsAViewOfItsOwnWithEveryoneElseLastAndItsSwitchesNamed()
    {
        var app = Path.Combine(RepositoryRoot(), "src", "Production", "EnviousWispr.App");
        var page = XDocument.Load(Path.Combine(app, "Pages", "MeetingsPageView.xaml"));
        var view = XDocument.Load(Path.Combine(app, "Pages", "NoteAppsView.xaml"));
        XElement Named(XDocument document, string name) =>
            document.Descendants().Single(element => (string?)element.Attribute(X + "Name") == name);

        Assert.Empty(Named(page, "MeetingsPanelNoteApps").Elements());
        Assert.Equal(
            ["NoteClientList", "NoteClientsEmptyPanel", "NoteClientsDivider", "NoteEveryoneElseRow"],
            Named(view, "NoteClientsCard").Elements().Single().Elements().Select(element => (string?)element.Attribute(X + "Name")));

        var toggle = Named(view, "NoteEveryoneElseToggle");
        Assert.Equal("Send all other notes automatically", NoteClientsText.EveryoneElseSwitchName);
        Assert.Contains(
            "AutomationProperties.SetName(NoteEveryoneElseToggle, NoteClientsText.EveryoneElseSwitchName)",
            File.ReadAllText(Path.Combine(app, "Pages", "NoteAppsView.xaml.cs")),
            StringComparison.Ordinal);
        // Toggled, and not Click or Tapped: a screen reader raises only this one.
        Assert.Equal("NoteEveryoneElseToggle_Toggled", (string?)toggle.Attribute("Toggled"));
        Assert.Equal(
            "{l:T Text='Edit everyone else'}",
            (string?)Named(view, "NoteEveryoneElseEditButton").Attribute("AutomationProperties.Name"));
        Assert.Equal(("Send Zoe notes automatically", "Edit Zoe"), (NoteClientsText.SwitchName("Zoe"), NoteClientsText.EditName("Zoe")));

        var code = File.ReadAllText(Path.Combine(app, "MainWindow.NoteClients.cs"));
        Assert.Contains("toggle.Toggled +=", code, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.SetName(toggle, Words.SwitchName(client.Name))", code, StringComparison.Ordinal);
        // A client's place never becomes an app's own.
        Assert.DoesNotContain("SaveObsidian", code, StringComparison.Ordinal);
        Assert.DoesNotContain("SaveNotion", code, StringComparison.Ordinal);
        Assert.DoesNotContain("SaveOneNote", code, StringComparison.Ordinal);
    }

    // Without these a press of a switch, Save or Remove does nothing, or a switch shows a choice that was not saved.
    [Theory]
    [InlineData("NoteClientsChanged(store.SetAutomatic(client.Id, toggle.IsOn));")]
    [InlineData("NoteClientsChanged(store.SetEveryoneElse(null));")]
    [InlineData("NoteClientsChanged(store.SetEveryoneElse(choices[0]));")]
    [InlineData("_noteClientNotSaved = !store.SetEveryoneElse(choices[list.SelectedIndex]);")]
    [InlineData("NoteClientsChanged(store.Remove(id));")]
    [InlineData("(name == client.Name || store.Rename(id, name)) &&")]
    [InlineData("(place == client.Place || store.MoveTo(id, place)));")]
    [InlineData("row.Switch.IsOn = client.IsAutomatic;")]
    [InlineData("view.NoteEveryoneElseToggle.IsOn = card.EveryoneElse.IsAutomatic;")]
    [InlineData("view.NoteEveryoneElseToggle.IsEnabled = card.EveryoneElse.CanSwitch;")]
    [InlineData("_noteClientNotSaved = !saved;")]
    [InlineData("RefreshNoteClients(page.NoteApps);")]
    [InlineData("edit.Places[NoteApp.Notion] = place with { FolderName = page.Under ?? place.FolderName };")]
    public void TheTabSavesEachChoiceAndDrawsItsSwitchesFromWhatIsSaved(string line)
    {
        // Whole lines, so one that is commented out does not count.
        var lines = File.ReadAllLines(
            Path.Combine(RepositoryRoot(), "src", "Production", "EnviousWispr.App", "MainWindow.NoteClients.cs"));

        Assert.Single(lines, each => each.Trim() == line);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "scripts", "validate.ps1")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("The repository root was not found.");
    }
}
