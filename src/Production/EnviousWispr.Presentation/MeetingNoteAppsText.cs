using EnviousWispr.Core.Localization;
using EnviousWispr.Core.NoteApps;

namespace EnviousWispr.Presentation;

/// <summary>What a button on the meeting page's note line does.</summary>
public enum NoteLineAction
{
    Open,
    UpdateNote,
    Keep,
    Replace,
    ChooseVault,
    TryAgain,
    CreateFolder,
    ChooseFolder,
    SendAgain,
    ChoosePage,
    SignIn,
    SendWithoutTranscript,
    ChooseSection,

    // What the line about sending by itself offers.
    SendNotes,
    TryAgainThere,
    SendAgainThere,
    CreateFolderThere,
    SendThereWithoutTranscript,
    WriteSummary,
    DoNotSend,
    TurnOnApp,
    EditClients,
}

/// <summary>Which mark the note line leads with.</summary>
public enum NoteLineKind
{
    Sending,
    Saved,
    Warning,

    /// <summary>No mark: nothing is wrong and nothing is running.</summary>
    Waiting,
}

public sealed record NoteLineButton(string Label, NoteLineAction Action);

/// <summary>The person a send was ticked to remember, and where their future meetings go.</summary>
public sealed record NoteClientToSave(string Name, string? Number, NoteClientPlace Place);

/// <summary>One thing asked of the sender.</summary>
/// <param name="Send">The send; null asks for an update of the sent note.</param>
/// <param name="WithoutTranscript">For an update; a send carries it in <paramref name="Send"/>.</param>
/// <param name="Client">Saved with its switch on once the note is there. Null: it was not ticked.</param>
public sealed record NoteAsk(
    NoteSendRequest? Send, bool ReplaceEdits = false, bool WithoutTranscript = false, NoteClientToSave? Client = null)
{
    /// <summary>A send the person chose the place for. The app's own place stays as it is.</summary>
    /// <param name="place">Null: the app's own.</param>
    public static NoteAsk To(Guid meetingId, NoteClientPlace? place, NoteClientMatch match, bool remember, bool again = false)
    {
        ArgumentNullException.ThrowIfNull(match);
        return new(
            new NoteSendRequest(meetingId, Again: again, KeepAsDefault: false, Place: place),
            Client: remember && place is not null && match.OfferName is { } name ? new(name, match.OfferNumber, place) : null);
    }

    /// <summary>What a button of the line about sending by itself sends, to the place the meeting was meant for.</summary>
    public static NoteAsk? There(NoteLineAction action, Guid meetingId, NoteClientPlace? place)
    {
        var send = new NoteSendRequest(meetingId, KeepAsDefault: false, Place: place);
        return action switch
        {
            NoteLineAction.TryAgainThere => new(send),
            NoteLineAction.SendAgainThere => new(send with { Again = true }),
            NoteLineAction.CreateFolderThere => new(send with { CreateFolder = true }),
            NoteLineAction.SendThereWithoutTranscript => new(send with { WithoutTranscript = true }),
            _ => null,
        };
    }

    /// <summary>The same send to the place a send starts at. Null: that may not be where it was meant to go.</summary>
    public static NoteAsk? At(NoteAsk ask, NoteApp app, NoteClientPlace? start)
    {
        ArgumentNullException.ThrowIfNull(ask);
        return ask.Send is { } send && (app != NoteApp.Obsidian || (send.CreateFolder && send.Folder == start?.Folder))
            ? ask with { Send = send with { Folder = null, Place = start } }
            : null;
    }

    /// <summary>Whether a send from here makes a second copy, also after the window has forgotten what it asked.</summary>
    public static bool IsSecondCopy(NoteAsk? last, NotePageState? state) =>
        last?.Send?.Again == true || state?.FailedSecondCopy == true;

    /// <summary>A "could not confirm" that the record has answered since: the note turned out to be there.</summary>
    /// <param name="pathBefore">Where the sent note was when this was asked; null when there was none.</param>
    public bool IsAnswered(NoteSendResult result, string? pathBefore, NotePageState now)
    {
        // Obsidian: an update settled as not arrived shows as changed, and Update is then the right offer. Notion never
        // reports one as not arrived, so it stays unconfirmed. A send whose record could not be saved is answered
        // only by a note that holds what was sent.
        var known = result.Reason switch
        {
            NoteSendReason.Unsure => now.Status is NotePageStatus.Sent or NotePageStatus.ChangedSinceSent,
            NoteSendReason.RecordNotSaved => now.Status is NotePageStatus.Sent,
            _ => false,
        };
        return known && (Send is null || now.FilePath != pathBefore);
    }

    /// <summary>What a button on the line asks for; null for a button that sends nothing.</summary>
    public static NoteAsk? For(
        NoteLineAction action, Guid meetingId, NoteAsk? last, NotePageState? state, string? failedFolder) => action switch
    {
        NoteLineAction.UpdateNote => new NoteAsk((NoteSendRequest?)null),
        NoteLineAction.Replace => new NoteAsk(null, ReplaceEdits: true),
        // What failed is asked again as it was, with its place and its tick.
        NoteLineAction.CreateFolder => last?.Send is { } asked
            ? last with { Send = asked with { CreateFolder = true, Again = IsSecondCopy(last, state) } }
            : new NoteAsk(new NoteSendRequest(
                meetingId,
                failedFolder ?? state?.Folder,
                CreateFolder: true,
                Again: IsSecondCopy(last, state),
                KeepAsDefault: false)),
        NoteLineAction.SendAgain => last?.Send is { } sent
            ? last with { Send = sent with { Again = true } }
            : new NoteAsk(new NoteSendRequest(meetingId, Again: true, KeepAsDefault: false)),
        NoteLineAction.TryAgain => last ?? (state is { HasNote: true, FailedSecondCopy: false }
            ? new NoteAsk((NoteSendRequest?)null)
            : new NoteAsk(new NoteSendRequest(
                meetingId, state?.Folder, Again: state?.FailedSecondCopy == true, KeepAsDefault: false))),
        // What "Try again" would ask, this once without the transcript.
        NoteLineAction.SendWithoutTranscript =>
            Without(For(NoteLineAction.TryAgain, meetingId, last, state, failedFolder)!),
        _ => null,
    };

    private static NoteAsk Without(NoteAsk ask) => ask.Send is { } send
        ? ask with { Send = send with { WithoutTranscript = true } }
        : ask with { WithoutTranscript = true };
}

/// <summary>The line under a meeting's title about its note in a notes app.</summary>
public sealed record NoteLine(NoteLineKind Kind, string Text, IReadOnlyList<NoteLineButton> Buttons);

/// <summary>What the meeting page's "Send notes" menu offers.</summary>
public enum NoteMenu
{
    SetUp,
    Send,
    Sending,
    InApp,
    NewerVersion,
}

/// <summary>Every sentence about sending a meeting note, and which one a meeting is due. Ref: #842.</summary>
public static class MeetingNoteAppsText
{
    public static string SetUpItem => Loc.T("Send to a notes app…");
    public static string OpenItem => Loc.T("Open");
    public static string UpdateItem => Loc.T("Update");
    public static string NewerVersionItem => Loc.T("Update EnviousWispr");
    public static string NotesNotSaved => Loc.T("Your latest notes could not be saved, so we did not send this.");
    public static string FoldersUnreadable => Loc.T("We could not read your folders.");
    public static string ChooseVaultFirst => Loc.T("Choose the vault for your notes.");
    public static string NoVaultChosen => Loc.T("No vault chosen");
    public static string ChoiceNotSaved => Loc.T("Your choice could not be saved. Try again.");
    public static string WhatToSend => Loc.T("What to send");
    public static string ChooseOnePart => Loc.T("Choose at least one.");

    public static string Name(NoteApp app) => app switch
    {
        NoteApp.Notion => "Notion",
        NoteApp.OneNote => "OneNote",
        _ => "Obsidian",
    };

    // No dots for OneNote: one click sends, with no dialog after it.
    public static string SendItem(NoteApp app) =>
        app == NoteApp.OneNote ? Loc.Format("Send to {0}", Name(app)) : Loc.Format("Send to {0}…", Name(app));

    public static string SendingItem(NoteApp app) => Loc.Format("Sending to {0}…", Name(app));

    public static string InItem(NoteApp app) => Loc.Format("In {0}", Name(app));

    public static string RemoveItem(NoteApp app) => Loc.Format("Remove from {0}…", Name(app));

    /// <summary>What is asked before a sent note goes: where it goes and that it does not come back by itself.</summary>
    public static (string Title, string Body) RemoveQuestion(NoteApp app) => (
        Loc.Format("Remove from {0}?", Name(app)),
        app == NoteApp.Obsidian
            ? Loc.T("The note goes to the Recycle Bin. The meeting stays here and is not sent by itself again.")
            : Loc.Format("The note goes to the trash in {0}. The meeting stays here and is not sent by itself again.", Name(app)));

    /// <summary>How taking a sent note out of its app ended.</summary>
    public static string RemoveResult(NoteApp app, NoteSendResult result, string? vaultName)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result switch
        {
            { Succeeded: true } => Loc.Format("Removed from {0}", Name(app)),
            { Outcome: NoteSendOutcome.Conflict } => Loc.Format("This note was changed in {0}, so it stays there.", Name(app)),
            { Outcome: NoteSendOutcome.Unsure } or { Reason: NoteSendReason.Unsure or NoteSendReason.RecordNotSaved } =>
                Loc.Format("We could not confirm that this note was removed. Look in {0}.", Name(app)),
            _ => Failed(
                app, result.Reason, isUpdate: true, result.Folder, vaultName,
                Loc.Format("Not removed from {0}.", Name(app))).Text,
        };
    }

    public static string NoteNotFound(NoteApp app) => Loc.Format("We cannot find this note in {0}.", Name(app));

    public static string NotSent(NoteApp app) => Loc.Format("Not sent to {0}.", Name(app));

    /// <summary>
    /// The menu's entries, in the order given: one for each app that is on or has the note, and one "set up" only
    /// when there is none. An app whose state is not known yet is left out.
    /// </summary>
    public static IReadOnlyList<(NoteApp App, NoteMenu Menu)> MenuEntries(
        params (NoteApp App, NotePageState? State, bool Sending)[] apps)
    {
        ArgumentNullException.ThrowIfNull(apps);
        var known = apps.Where(app => app.State is not null)
            .Select(app => (app.App, Menu: Menu(app.State!, app.Sending)))
            .ToArray();
        // One "Update EnviousWispr" speaks for both.
        var entries = known.Where(entry => entry.Menu != NoteMenu.SetUp)
            .DistinctBy(entry => entry.Menu == NoteMenu.NewerVersion ? (NoteApp?)null : entry.App)
            .ToArray();
        return entries.Length > 0 || known.Length == 0 ? entries : [known[0]];
    }

    public static NoteMenu Menu(NotePageState state, bool sending)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Status == NotePageStatus.NewerVersion)
        {
            return NoteMenu.NewerVersion;
        }

        if (sending || state.Status == NotePageStatus.Sending)
        {
            return NoteMenu.Sending;
        }

        return state.HasNote ? NoteMenu.InApp : state.IsOn ? NoteMenu.Send : NoteMenu.SetUp;
    }

    /// <summary>Null hides the line.</summary>
    /// <param name="state">What the service says of this meeting; null while it has not answered.</param>
    /// <param name="last">How the last send or update from this page ended, when it did not succeed.</param>
    /// <param name="lastWasUpdate">Whether that attempt was an update.</param>
    /// <param name="sending">A send or update from this page is still running.</param>
    /// <param name="vaultName">The vault of the Obsidian setup, when known.</param>
    /// <param name="app">The app all of this is about.</param>
    public static NoteLine? Line(
        NotePageState? state,
        NoteSendResult? last,
        bool lastWasUpdate,
        bool sending,
        string? vaultName,
        NoteApp app = NoteApp.Obsidian)
    {
        if (sending || state?.Status == NotePageStatus.Sending)
        {
            return new NoteLine(NoteLineKind.Sending, SendingItem(app), []);
        }

        if (state is null)
        {
            return null;
        }

        if (last is { Outcome: NoteSendOutcome.Conflict })
        {
            return new NoteLine(
                NoteLineKind.Warning,
                app switch
                {
                    NoteApp.Notion => Loc.T("The note in Notion has changes too. Replacing it removes those changes."),
                    NoteApp.OneNote => Loc.T("The note in OneNote has changes too. Replacing it removes those changes."),
                    _ => Loc.T("The note in Obsidian has changes too. If you replace it, the old note goes to the Recycle Bin."),
                },
                [new(Loc.T("Keep it"), NoteLineAction.Keep), new(Loc.T("Replace it"), NoteLineAction.Replace)]);
        }

        if (last is { Outcome: NoteSendOutcome.Failed or NoteSendOutcome.Unsure, Reason: not NoteSendReason.NotSetUp })
        {
            var reason = last.Outcome == NoteSendOutcome.Unsure ? NoteSendReason.Unsure : last.Reason;
            return Failed(app, reason, lastWasUpdate, last.Folder ?? state.Folder, vaultName);
        }

        return state.Status switch
        {
            NotePageStatus.Sent => new NoteLine(
                NoteLineKind.Saved,
                string.IsNullOrEmpty(state.Folder)
                    ? Loc.Format("Saved to {0}", Name(app))
                    : Loc.Format("Saved to {0} in {1}", state.Folder, Name(app)),
                state.FilePath is null ? [] : [new(OpenItem, NoteLineAction.Open)]),
            NotePageStatus.ChangedSinceSent => new NoteLine(
                NoteLineKind.Warning,
                Loc.T("You changed this meeting after it was sent."),
                [new(Loc.Format("Update in {0}", Name(app)), NoteLineAction.UpdateNote)]),
            NotePageStatus.Failed =>
                Failed(app, state.Reason, state.HasNote && !state.FailedSecondCopy, state.Folder, vaultName),
            NotePageStatus.NewerVersion => new NoteLine(NoteLineKind.Warning, UpdateTheApp(app), []),
            _ => null,
        };
    }

    private static string UpdateTheApp(NoteApp app) => Loc.Format("Update EnviousWispr to send to {0}.", Name(app));

    /// <param name="first">What did not happen, in place of "Not sent" or "Not updated".</param>
    internal static NoteLine Failed(
        NoteApp app, NoteSendReason? reason, bool isUpdate, string? folder, string? vaultName, string? first = null)
    {
        var unconfirmed = Loc.Format(
            "We could not confirm that this note was saved. Look in {0} before you send it again. Sending again may make a second copy.",
            Name(app));
        NoteLineButton tryAgain = new(Loc.T("Try again"), NoteLineAction.TryAgain);
        NoteLineButton chooseFolder = new(Loc.T("Choose folder…"), NoteLineAction.ChooseFolder);
        NoteLineButton sendAgain = new(Loc.T("Send again"), NoteLineAction.SendAgain);

        // The note may have been written, so no first line saying it was not.
        if (reason is NoteSendReason.Unsure or NoteSendReason.RecordNotSaved)
        {
            // After an update in Notion or OneNote, sending again writes to that page, so it cannot make a second one.
            return app is NoteApp.Notion or NoteApp.OneNote && isUpdate
                ? new NoteLine(
                    NoteLineKind.Warning,
                    Loc.Format("We could not confirm that this note was updated. Look in {0} before you send it again.", Name(app)),
                    [sendAgain with { Action = NoteLineAction.UpdateNote }])
                : new NoteLine(NoteLineKind.Warning, unconfirmed, [sendAgain]);
        }

        first ??= isUpdate ? Loc.Format("Not updated in {0}.", Name(app)) : NotSent(app);
        var why = app switch
        {
            NoteApp.Notion => NotionWhy(),
            NoteApp.OneNote => OneNoteWhy(),
            _ => ObsidianWhy(),
        };
        return new NoteLine(NoteLineKind.Warning, $"{first} {why.Sentence}".TrimEnd(), why.Buttons);

        (string Sentence, NoteLineButton[] Buttons) NotionWhy()
        {
            NoteLineButton choosePage = new(Loc.T("Choose page…"), NoteLineAction.ChoosePage);
            return reason switch
            {
                NoteSendReason.TimedOut => (Loc.Format("{0} could not be reached.", Name(app)), [tryAgain]),
                NoteSendReason.SignedOut => (Notion.SignInToSend, [new(Loc.T("Sign in"), NoteLineAction.SignIn)]),
                NoteSendReason.SignInUnreadable => (Notion.SignInUnreadable, [tryAgain]),
                NoteSendReason.NotAllowed => (Notion.AdminMustAllow, []),
                // A note that is there already stays where it is, so another place would not help an update.
                NoteSendReason.PlaceReadOnly =>
                    (Loc.T("You cannot add notes to this Notion page."), isUpdate ? [tryAgain] : [choosePage, tryAgain]),
                NoteSendReason.FolderMissing => (Loc.Format("The page {0} is gone.", Notion.PageTitle(folder)), [choosePage]),
                // The folder of this reason is the workspace's name.
                NoteSendReason.OtherWorkspace when isUpdate =>
                    (Loc.Format("This note is in the {0} workspace. Sign in there to update it.", Notion.Workspace(folder)), []),
                // Nothing was sent yet, so a page in the signed-in workspace will do.
                NoteSendReason.OtherWorkspace => (
                    Loc.Format("Your Notion page is in the {0} workspace. Choose a page in the one you are signed in to.", Notion.Workspace(folder)),
                    [choosePage]),
                NoteSendReason.HasOtherPages =>
                    (Loc.T("This note holds other pages. Move them out of it, then try again."), [tryAgain]),
                NoteSendReason.TooLong => (
                    Loc.T("This note is too long for Notion with the transcript."),
                    [new(Loc.T("Send without transcript"), NoteLineAction.SendWithoutTranscript)]),
                NoteSendReason.WriteFailed => (Loc.T("We could not write the note."), [tryAgain]),
                NoteSendReason.NoteMissing => (NoteNotFound(app), [sendAgain]),
                NoteSendReason.NewerVersion => (UpdateTheApp(app), []),
                _ => (string.Empty, []),
            };
        }

        (string Sentence, NoteLineButton[] Buttons) OneNoteWhy()
        {
            NoteLineButton chooseSection = new(Loc.T("Choose section…"), NoteLineAction.ChooseSection);
            // A page that is there already stays where it is, so another section would not help an update.
            return reason switch
            {
                NoteSendReason.FolderMissing =>
                    (OneNote.SectionNotFound(folder), isUpdate ? [tryAgain] : [chooseSection, tryAgain]),
                NoteSendReason.PlaceReadOnly =>
                    (Loc.T("You cannot add notes to this section."), isUpdate ? [tryAgain] : [chooseSection, tryAgain]),
                NoteSendReason.NoteLocked => (Loc.T("This section is locked. Unlock it in OneNote."), [tryAgain]),
                NoteSendReason.TimedOut => (OneNote.NoAnswer, [tryAgain]),
                NoteSendReason.AppMissing => (OneNote.NotInstalled, []),
                NoteSendReason.WriteFailed => (Loc.T("We could not write the note."), [tryAgain]),
                NoteSendReason.NoteMissing => (NoteNotFound(app), [sendAgain]),
                NoteSendReason.NewerVersion => (UpdateTheApp(app), []),
                _ => (string.Empty, []),
            };
        }

        (string Sentence, NoteLineButton[] Buttons) ObsidianWhy() => reason switch
        {
            NoteSendReason.VaultMissing => (
                string.IsNullOrEmpty(vaultName) ? Loc.T("We cannot find your vault.") : Loc.Format("We cannot find your {0} vault.", vaultName),
                [new(Loc.T("Choose vault…"), NoteLineAction.ChooseVault), tryAgain]),
            NoteSendReason.FolderMissing => (
                string.IsNullOrEmpty(folder) ? Loc.T("The folder is gone.") : Loc.Format("The folder {0} is gone.", folder),
                [new(Loc.T("Create it"), NoteLineAction.CreateFolder), chooseFolder]),
            NoteSendReason.PlaceReadOnly =>
                (Loc.T("You cannot add notes to this folder."), isUpdate ? [tryAgain] : [chooseFolder, tryAgain]),
            NoteSendReason.NoteLocked => (Loc.T("This note is locked."), [tryAgain]),
            NoteSendReason.WriteFailed => (Loc.T("We could not write the note."), [tryAgain]),
            NoteSendReason.NoteMissing => (NoteNotFound(app), [sendAgain]),
            NoteSendReason.TimedOut => (Loc.Format("{0} could not be reached.", Name(app)), [tryAgain]),
            NoteSendReason.NewerVersion => (UpdateTheApp(app), []),
            _ => (string.Empty, []),
        };
    }

    /// <summary>Obsidian's own link to a note, by the file's full path.</summary>
    public static string ObsidianOpenAddress(string filePath) =>
        "obsidian://open?path=" + Uri.EscapeDataString(filePath);

    /// <summary>The send dialog's folders: the saved one first, listed even when it is not made yet.</summary>
    public static IReadOnlyList<string> FolderChoices(string savedFolder, IReadOnlyList<string>? folders) =>
        [savedFolder, .. (folders ?? []).Where(folder => !string.Equals(folder, savedFolder, StringComparison.OrdinalIgnoreCase))];

    /// <summary>The send dialog's places: the one to start with first, then the others of the vault that is set up.</summary>
    /// <param name="start">Null: there is none. A client's can be in another vault, and then its label names the vault.</param>
    /// <param name="inVault">The places in the vault that is set up, its own first.</param>
    public static IReadOnlyList<(NoteClientPlace Place, string Label)> PlaceChoices(
        NoteClientPlace? start, IReadOnlyList<NoteClientPlace> inVault)
    {
        ArgumentNullException.ThrowIfNull(inVault);
        static bool Same(string one, string other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);
        var choices = inVault.Select(place => (place, NoteClientsText.PlaceName(place)));
        if (start is null)
        {
            return [.. choices];
        }

        var name = NoteClientsText.PlaceName(start);
        var isElsewhere = start.Folder.Length > 0 && inVault.Any(place => !Same(place.Home, start.Home));
        return
        [
            (start, isElsewhere ? $"{name} ({start.HomeName})" : name),
            .. choices.Where(choice => !Same(choice.place.Home, start.Home) || !Same(choice.place.Folder, start.Folder)),
        ];
    }

    public static string SetupDescription(ObsidianSetup setup)
    {
        ArgumentNullException.ThrowIfNull(setup);
        var folder = setup.Folder.Length == 0 ? string.Empty : $" {Loc.Format("{0} folder.", setup.Folder)}";
        return $"{Loc.Format("{0} vault.", setup.VaultName)}{folder} {Sends(setup.Parts)}";
    }

    private static string Sends(NoteParts parts) => (parts.Summary, parts.OwnNotes, parts.Transcript) switch
    {
        (true, true, true) => Loc.T("Sends the summary, your notes and the full transcript."),
        (true, true, false) => Loc.T("Sends the summary and your notes."),
        (true, false, true) => Loc.T("Sends the summary and the full transcript."),
        (false, true, true) => Loc.T("Sends your notes and the full transcript."),
        (true, false, false) => Loc.T("Sends the summary."),
        (false, true, false) => Loc.T("Sends your notes."),
        _ => Loc.T("Sends the full transcript."),
    };

    public static string NotionDescription(NotionSetup setup)
    {
        ArgumentNullException.ThrowIfNull(setup);
        return $"{Loc.Format("{0} workspace.", Notion.Workspace(setup.WorkspaceName))} {Notion.PageTitle(setup.PageName)}. {Sends(setup.Parts)}";
    }

    public static string OneNoteDescription(OneNoteSetup setup)
    {
        ArgumentNullException.ThrowIfNull(setup);
        return $"{Loc.Format("{0} notebook.", setup.NotebookName)} {Loc.Format("{0} section.", setup.SectionName)} {Sends(setup.Parts)}";
    }

    public static string? StoreProblem(NoteAppsStoreState state) => state switch
    {
        NoteAppsStoreState.Unreadable => Loc.T("Your note app settings could not be read. Set up your apps again."),
        NoteAppsStoreState.NewerVersion =>
            Loc.T("A newer version of EnviousWispr saved these settings, so you cannot change them here."),
        _ => null,
    };

    public static string NotAVault(string folderName) => Loc.Format("“{0}” is not an Obsidian vault.", folderName);

    /// <summary>The words of the OneNote card and its setup dialog.</summary>
    public static class OneNote
    {
        public static string ChooseSectionFirst => Loc.T("Choose the section for your notes.");
        public static string Help => Loc.T("A meeting note is a page in your OneNote, in the section you choose.");
        public static string NotInstalled => Loc.T("The OneNote desktop app is not on this PC.");
        public static string NoAnswer => Loc.T("OneNote did not answer. Open OneNote, close any message it shows, then try again.");
        public static string SetUpTitle => Loc.T("Set up OneNote");
        public static string ChangeTitle => Loc.T("Change OneNote");
        public static string TurnOn => Loc.T("Turn on OneNote");
        public static string Notebook => Loc.T("Notebook");
        public static string Section => Loc.T("Section");
        public static string Looking => Loc.T("Looking for your notebooks…");
        public static string NoNotebooks => Loc.T("Open a notebook in OneNote, then try again.");
        public static string Unreadable => Loc.T("We could not read your notebooks.");
        public static string SyncNote => Loc.T("A notebook that syncs also keeps these notes with Microsoft.");

        public static string SectionNotFound(string? section) =>
            Loc.Format("We cannot find the section {0}. Open its notebook in OneNote.", section ?? string.Empty);

        /// <summary>Why the notebooks could not be listed.</summary>
        public static string ListProblem(NoteSendReason reason) => reason switch
        {
            NoteSendReason.AppMissing => NotInstalled,
            NoteSendReason.TimedOut => NoAnswer,
            _ => Unreadable,
        };

        /// <summary>Why the sent note could not be shown.</summary>
        public static string OpenProblem(NoteSendResult result)
        {
            ArgumentNullException.ThrowIfNull(result);
            return result.Reason switch
            {
                NoteSendReason.FolderMissing => SectionNotFound(result.Folder),
                NoteSendReason.TimedOut => NoAnswer,
                NoteSendReason.AppMissing => NotInstalled,
                _ => NoteNotFound(NoteApp.OneNote),
            };
        }
    }

    /// <summary>The words of the Notion card, its setup dialog, its page list and its send dialog.</summary>
    public static class Notion
    {
        /// <summary>The sign-in ended while Notion is on: the card says so, and so does a meeting's line.</summary>
        public static string SignInToSend => Loc.T("Sign in to Notion again to send notes.");
        public static string SignInFirst => Loc.T("Sign in with your Notion account.");
        public static string Help => Loc.T("A meeting note is a page in your Notion, under the page that you choose.");

        public static string SetUpTitle => Loc.T("Set up Notion");
        public static string ChangeTitle => Loc.T("Change Notion");
        public static string TurnOn => Loc.T("Turn on Notion");
        public static string Save => Loc.T("Save");
        public static string TurnOff => Loc.T("Turn off");
        public static string Cancel => Loc.T("Cancel");

        public static string Account => Loc.T("Notion account");
        public static string SignIn => Loc.T("Sign in");
        public static string SignedOut => Loc.T("You are not signed in to Notion.");
        public static string Waiting => Loc.T("Waiting for Notion in your browser");

        /// <summary>Notion's permission page preselects a workspace and waits for a tick before it goes on.</summary>
        public static string BrowserSteps => Loc.T(
            "In your browser, choose the workspace you want, then tick the box for 127.0.0.1. That address is this PC.");

        public static string OpenBrowserAgain => Loc.T("Open browser again");
        public static string Finishing => Loc.T("Finishing the sign-in…");
        public static string Denied => Loc.T("You did not allow EnviousWispr in Notion.");
        public static string NotFinished => Loc.T("The sign-in did not finish.");
        public static string AdminMustAllow => Loc.T("Your Notion admin must allow EnviousWispr.");
        public static string TryAgain => Loc.T("Try again");
        public static string YourWorkspace => Loc.T("Your Notion workspace");
        public static string Ready => Loc.T("Ready");
        public static string UseAnotherWorkspace => Loc.T("Use a different workspace");
        public static string SignOut => Loc.T("Sign out");
        public static string SignOutUnconfirmed => Loc.T(
            "Notion did not confirm that you signed out. You can remove EnviousWispr in the Notion settings, under Notion MCP.");

        public static string PutNotesIn => Loc.T("Put meeting notes in");
        public static string NoPage => Loc.T("No page yet");
        public static string ChooseAPage => Loc.T("Choose a page…");
        public static string ChangePage => Loc.T("Change page");
        public static string OnTheirServers => Loc.T("Notion stores these notes on its servers.");

        public static string PickerTitle => Loc.T("Choose a Notion page");
        public static string Search => Loc.T("Search your pages");
        public static string ClearSearch => Loc.T("Clear search");
        public static string Looking => Loc.T("Looking for your pages…");
        public static string NothingFound => Loc.T("No page was found.");
        public static string PagesUnreadable => Loc.T("We could not read your pages.");
        public static string Unconfirmed => Loc.T("We could not confirm the new page. Try again.");
        public static string ReadOnlyPage => Loc.T("You cannot add notes to this page");
        public static string SignInUnreadable => Loc.T("We cannot read your Notion sign-in right now.");

        /// <summary>Why the chosen page did not get our page under it; no reason counts as not confirmed.</summary>
        public static string PageProblem(NoteSendReason? reason, string? page) => reason switch
        {
            NoteSendReason.PlaceReadOnly => Loc.T("Choose a page you can add notes to."),
            NoteSendReason.WriteFailed => Loc.T("We could not make this page."),
            NoteSendReason.FolderMissing => Loc.Format("The page {0} is gone.", PageTitle(page)),
            NoteSendReason.TimedOut => Loc.Format("{0} could not be reached.", "Notion"),
            NoteSendReason.NotAllowed => AdminMustAllow,
            NoteSendReason.SignedOut => SignInToSend,
            NoteSendReason.SignInUnreadable => SignInUnreadable,
            _ => Unconfirmed,
        };

        public static string SendTitle => Loc.T("Send to Notion");
        public static string Send => Loc.T("Send");

        /// <summary>A page's name, or a word for a page without one.</summary>
        public static string PageTitle(string? title) => string.IsNullOrEmpty(title) ? Loc.T("Untitled") : title;

        /// <summary>Notion can leave a workspace's name out.</summary>
        public static string Workspace(string? name) => string.IsNullOrEmpty(name) ? "Notion" : name;

        public static string PageLine(NotionPage page)
        {
            ArgumentNullException.ThrowIfNull(page);
            return page.Under is null
                ? Loc.T("A page in your Notion")
                : Loc.Format("Under {0} in your Notion", PageTitle(page.Under));
        }

        public static string GoUnder(string? workspace) =>
            Loc.Format("Meeting notes go under this page in {0}.", Workspace(workspace));

        /// <summary>What the sign-in says on a card that is on. Null: notes can be sent.</summary>
        /// <returns>The words, and whether the card keeps its "On" mark.</returns>
        public static (string Words, bool IsOn)? CardProblem(NotionAccount account, string savedWorkspaceId)
        {
            ArgumentNullException.ThrowIfNull(account);
            // A sign-in that only cannot be read now is kept, so the card stays on.
            if (account.Unreadable)
            {
                return (SignInUnreadable, true);
            }

            if (!account.SignedIn)
            {
                return (SignInToSend, false);
            }

            return account.WorkspaceId == savedWorkspaceId
                ? null
                : (Loc.Format("You are signed in to {0}. Choose a page there to send notes.", Workspace(account.WorkspaceName)), false);
        }

        /// <summary>Null until the sign-in is near its end.</summary>
        public static string? SignInAgain(DateTimeOffset? endsAt, DateTimeOffset now) =>
            endsAt is { } end && end - now <= NotionAccount.AskAgainBefore
                ? Loc.Format("Sign in again by {0}.", end.ToLocalTime().ToString("M", Loc.Dates))
                : null;
    }
}
