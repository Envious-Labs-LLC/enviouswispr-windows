using System.Globalization;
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
}

/// <summary>Which mark the note line leads with.</summary>
public enum NoteLineKind
{
    Sending,
    Saved,
    Warning,
}

public sealed record NoteLineButton(string Label, NoteLineAction Action);

/// <summary>One thing asked of the sender.</summary>
/// <param name="Send">The send; null asks for an update of the sent note.</param>
/// <param name="WithoutTranscript">For an update; a send carries it in <paramref name="Send"/>.</param>
public sealed record NoteAsk(NoteSendRequest? Send, bool ReplaceEdits = false, bool WithoutTranscript = false)
{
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
        NoteLineAction.CreateFolder => new NoteAsk(new NoteSendRequest(
            meetingId,
            failedFolder ?? last?.Send?.Folder ?? state?.Folder,
            CreateFolder: true,
            Again: IsSecondCopy(last, state))),
        NoteLineAction.SendAgain => new NoteAsk(new NoteSendRequest(meetingId, last?.Send?.Folder, Again: true)),
        NoteLineAction.TryAgain => last ?? (state?.FailedSecondCopy == true
            ? new NoteAsk(new NoteSendRequest(meetingId, state.Folder, Again: true))
            : new NoteAsk(state?.HasNote == true ? null : new NoteSendRequest(meetingId))),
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
    public const string SetUpItem = "Send to a notes app…";
    public const string OpenItem = "Open";
    public const string UpdateItem = "Update";
    public const string NewerVersionItem = "Update EnviousWispr";
    public const string NotesNotSaved = "Your latest notes could not be saved, so we did not send this.";
    public const string FoldersUnreadable = "We could not read your folders.";
    public const string VaultNotChosenHint = "Choose the vault for your notes.";
    public const string NoVaultChosen = "No vault chosen";
    public const string ChoiceNotSaved = "Your choice could not be saved. Try again.";
    public const string WhatToSend = "What to send";
    public const string ChooseOnePart = "Choose at least one.";

    public static string Name(NoteApp app) => app == NoteApp.Notion ? "Notion" : "Obsidian";

    public static string SendItem(NoteApp app) => $"Send to {Name(app)}…";

    public static string SendingItem(NoteApp app) => $"Sending to {Name(app)}…";

    public static string InItem(NoteApp app) => $"In {Name(app)}";

    public static string NoteNotFound(NoteApp app) => $"We cannot find this note in {Name(app)}.";

    public static string NotSent(NoteApp app) => $"Not sent to {Name(app)}.";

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
                app == NoteApp.Notion
                    ? "The note in Notion has changes too. Replacing it removes those changes."
                    : "The note in Obsidian has changes too. If you replace it, the old note goes to the Recycle Bin.",
                [new("Keep it", NoteLineAction.Keep), new("Replace it", NoteLineAction.Replace)]);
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
                string.IsNullOrEmpty(state.Folder) ? $"Saved to {Name(app)}" : $"Saved to {state.Folder} in {Name(app)}",
                state.FilePath is null ? [] : [new(OpenItem, NoteLineAction.Open)]),
            NotePageStatus.ChangedSinceSent => new NoteLine(
                NoteLineKind.Warning,
                "You changed this meeting after it was sent.",
                [new($"Update in {Name(app)}", NoteLineAction.UpdateNote)]),
            NotePageStatus.Failed =>
                Failed(app, state.Reason, state.HasNote && !state.FailedSecondCopy, state.Folder, vaultName),
            NotePageStatus.NewerVersion => new NoteLine(NoteLineKind.Warning, UpdateTheApp(app), []),
            _ => null,
        };
    }

    private static string UpdateTheApp(NoteApp app) => $"Update EnviousWispr to send to {Name(app)}.";

    private static NoteLine Failed(
        NoteApp app, NoteSendReason? reason, bool isUpdate, string? folder, string? vaultName)
    {
        var unconfirmed =
            $"We could not confirm that this note was saved. Look in {Name(app)} before you send it again. Sending again may make a second copy.";
        NoteLineButton tryAgain = new("Try again", NoteLineAction.TryAgain);
        NoteLineButton chooseFolder = new("Choose folder…", NoteLineAction.ChooseFolder);
        NoteLineButton sendAgain = new("Send again", NoteLineAction.SendAgain);

        // The note may have been written, so no first line saying it was not.
        if (reason is NoteSendReason.Unsure or NoteSendReason.RecordNotSaved)
        {
            // After an update in Notion, sending again writes to that page, so it cannot make a second one.
            return app == NoteApp.Notion && isUpdate
                ? new NoteLine(
                    NoteLineKind.Warning,
                    "We could not confirm that this note was updated. Look in Notion before you send it again.",
                    [sendAgain with { Action = NoteLineAction.UpdateNote }])
                : new NoteLine(NoteLineKind.Warning, unconfirmed, [sendAgain]);
        }

        var first = isUpdate ? $"Not updated in {Name(app)}." : NotSent(app);
        var why = app == NoteApp.Notion ? NotionWhy() : ObsidianWhy();
        return new NoteLine(NoteLineKind.Warning, $"{first} {why.Sentence}".TrimEnd(), why.Buttons);

        (string Sentence, NoteLineButton[] Buttons) NotionWhy()
        {
            NoteLineButton choosePage = new("Choose page…", NoteLineAction.ChoosePage);
            return reason switch
            {
                NoteSendReason.TimedOut => ("Notion could not be reached.", [tryAgain]),
                NoteSendReason.SignedOut => (Notion.SignInToSend, [new("Sign in", NoteLineAction.SignIn)]),
                NoteSendReason.SignInUnreadable => (Notion.SignInUnreadable, [tryAgain]),
                NoteSendReason.NotAllowed => (Notion.AdminMustAllow, []),
                // A note that is there already stays where it is, so another place would not help an update.
                NoteSendReason.PlaceReadOnly =>
                    ("You cannot add notes to this Notion page.", isUpdate ? [tryAgain] : [choosePage, tryAgain]),
                NoteSendReason.FolderMissing => ($"The page {Notion.PageTitle(folder)} is gone.", [choosePage]),
                // The folder of this reason is the workspace's name.
                NoteSendReason.OtherWorkspace when isUpdate =>
                    ($"This note is in the {Notion.Workspace(folder)} workspace. Sign in there to update it.", []),
                // Nothing was sent yet, so a page in the signed-in workspace will do.
                NoteSendReason.OtherWorkspace => (
                    $"Your Notion page is in the {Notion.Workspace(folder)} workspace. Choose a page in the one you are signed in to.",
                    [choosePage]),
                NoteSendReason.HasOtherPages =>
                    ("This note holds other pages. Move them out of it, then try again.", [tryAgain]),
                NoteSendReason.TooLong => (
                    "This note is too long for Notion with the transcript.",
                    [new("Send without transcript", NoteLineAction.SendWithoutTranscript)]),
                NoteSendReason.WriteFailed => ("We could not write the note.", [tryAgain]),
                NoteSendReason.NoteMissing => (NoteNotFound(app), [sendAgain]),
                NoteSendReason.NewerVersion => (UpdateTheApp(app), []),
                _ => (string.Empty, []),
            };
        }

        (string Sentence, NoteLineButton[] Buttons) ObsidianWhy() => reason switch
        {
            NoteSendReason.VaultMissing => (
                string.IsNullOrEmpty(vaultName) ? "We cannot find your vault." : $"We cannot find your {vaultName} vault.",
                [new("Choose vault…", NoteLineAction.ChooseVault), tryAgain]),
            NoteSendReason.FolderMissing => (
                string.IsNullOrEmpty(folder) ? "The folder is gone." : $"The folder {folder} is gone.",
                [new("Create it", NoteLineAction.CreateFolder), chooseFolder]),
            NoteSendReason.PlaceReadOnly =>
                ("You cannot add notes to this folder.", isUpdate ? [tryAgain] : [chooseFolder, tryAgain]),
            NoteSendReason.NoteLocked => ("This note is locked.", [tryAgain]),
            NoteSendReason.WriteFailed => ("We could not write the note.", [tryAgain]),
            NoteSendReason.NoteMissing => (NoteNotFound(app), [sendAgain]),
            NoteSendReason.TimedOut => ("Obsidian could not be reached.", [tryAgain]),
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

    public static string SetupDescription(ObsidianSetup setup)
    {
        ArgumentNullException.ThrowIfNull(setup);
        var folder = setup.Folder.Length == 0 ? string.Empty : $" {setup.Folder} folder.";
        return $"{setup.VaultName} vault.{folder} {Sends(setup.Parts)}";
    }

    private static string Sends(NoteParts parts) => (parts.Summary, parts.OwnNotes, parts.Transcript) switch
    {
        (true, true, true) => "Sends the summary, your notes and the full transcript.",
        (true, true, false) => "Sends the summary and your notes.",
        (true, false, true) => "Sends the summary and the full transcript.",
        (false, true, true) => "Sends your notes and the full transcript.",
        (true, false, false) => "Sends the summary.",
        (false, true, false) => "Sends your notes.",
        _ => "Sends the full transcript.",
    };

    public static string NotionDescription(NotionSetup setup)
    {
        ArgumentNullException.ThrowIfNull(setup);
        return $"{Notion.Workspace(setup.WorkspaceName)} workspace. {Notion.PageTitle(setup.PageName)}. {Sends(setup.Parts)}";
    }

    public static string? StoreProblem(NoteAppsStoreState state) => state switch
    {
        NoteAppsStoreState.Unreadable => "Your note app settings could not be read. Set up your apps again.",
        NoteAppsStoreState.NewerVersion =>
            "A newer version of EnviousWispr saved these settings, so you cannot change them here.",
        _ => null,
    };

    public static string NotAVault(string folderName) => $"“{folderName}” is not an Obsidian vault.";

    /// <summary>The words of the Notion card, its setup dialog, its page list and its send dialog.</summary>
    public static class Notion
    {
        public const string SignInHint = "Sign in with your Notion account.";

        /// <summary>The sign-in ended while Notion is on: the card says so, and so does a meeting's line.</summary>
        public const string SignInToSend = "Sign in to Notion again to send notes.";
        public const string Help = "A meeting note is a page in your Notion, under the page that you choose.";

        public const string SetUpTitle = "Set up Notion";
        public const string ChangeTitle = "Change Notion";
        public const string TurnOn = "Turn on Notion";
        public const string Save = "Save";
        public const string TurnOff = "Turn off";
        public const string Cancel = "Cancel";

        public const string Account = "Notion account";
        public const string SignIn = "Sign in";
        public const string SignedOut = "You are not signed in to Notion.";
        public const string Waiting = "Waiting for Notion in your browser";

        /// <summary>Notion's permission page preselects a workspace and waits for a tick before it goes on.</summary>
        public static string BrowserSteps => Loc.T(
            "In your browser, choose the workspace you want, then tick the box for 127.0.0.1. That address is this PC.");

        public const string OpenBrowserAgain = "Open browser again";
        public const string Finishing = "Finishing the sign-in…";
        public const string Denied = "You did not allow EnviousWispr in Notion.";
        public const string NotFinished = "The sign-in did not finish.";
        public const string AdminMustAllow = "Your Notion admin must allow EnviousWispr.";
        public const string TryAgain = "Try again";
        public const string YourWorkspace = "Your Notion workspace";
        public const string Ready = "Ready";
        public const string UseAnotherWorkspace = "Use a different workspace";
        public const string SignOut = "Sign out";
        public static string SignOutUnconfirmed => Loc.T(
            "Notion did not confirm that you signed out. You can remove EnviousWispr in the Notion settings, under Notion MCP.");

        public const string PutNotesIn = "Put meeting notes in";
        public const string NoPage = "No page yet";
        public const string ChooseAPage = "Choose a page…";
        public const string ChangePage = "Change page";
        public const string OnTheirServers = "Notion stores these notes on its servers.";

        public const string PickerTitle = "Choose a Notion page";
        public const string Search = "Search your pages";
        public const string ClearSearch = "Clear search";
        public const string Looking = "Looking for your pages…";
        public const string NothingFound = "No page was found.";
        public const string PagesUnreadable = "We could not read your pages.";
        public const string Unconfirmed = "We could not confirm the new page. Try again.";
        public const string ReadOnlyPage = "You cannot add notes to this page";
        public const string SignInUnreadable = "We cannot read your Notion sign-in right now.";

        /// <summary>Why the chosen page did not get our page under it; no reason counts as not confirmed.</summary>
        public static string PageProblem(NoteSendReason? reason, string? page) => reason switch
        {
            NoteSendReason.PlaceReadOnly => "Choose a page you can add notes to.",
            NoteSendReason.WriteFailed => "We could not make this page.",
            NoteSendReason.FolderMissing => $"The page {PageTitle(page)} is gone.",
            NoteSendReason.TimedOut => "Notion could not be reached.",
            NoteSendReason.NotAllowed => AdminMustAllow,
            NoteSendReason.SignedOut => SignInToSend,
            NoteSendReason.SignInUnreadable => SignInUnreadable,
            _ => Unconfirmed,
        };

        public const string SendTitle = "Send to Notion";
        public const string Send = "Send";

        /// <summary>A page's name, or a word for a page without one.</summary>
        public static string PageTitle(string? title) => string.IsNullOrEmpty(title) ? "Untitled" : title;

        /// <summary>Notion can leave a workspace's name out.</summary>
        public static string Workspace(string? name) => string.IsNullOrEmpty(name) ? "Notion" : name;

        public static string PageLine(NotionPage page)
        {
            ArgumentNullException.ThrowIfNull(page);
            return page.Under is null ? "A page in your Notion" : $"Under {PageTitle(page.Under)} in your Notion";
        }

        public static string GoUnder(string? workspace) =>
            $"Meeting notes go under this page in {Workspace(workspace)}.";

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
                : ($"You are signed in to {Workspace(account.WorkspaceName)}. Choose a page there to send notes.", false);
        }

        /// <summary>Null until the sign-in is near its end.</summary>
        public static string? SignInAgain(DateTimeOffset? endsAt, DateTimeOffset now) =>
            endsAt is { } end && end - now <= NotionAccount.AskAgainBefore
                ? $"Sign in again by {end.ToLocalTime().ToString("MMMM d", CultureInfo.CurrentCulture)}."
                : null;
    }
}
