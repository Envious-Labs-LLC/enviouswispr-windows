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
public sealed record NoteAsk(NoteSendRequest? Send, bool ReplaceEdits = false)
{
    /// <summary>Whether a send from here makes a second copy, also after the window has forgotten what it asked.</summary>
    public static bool IsSecondCopy(NoteAsk? last, NotePageState? state) =>
        last?.Send?.Again == true || state?.FailedSecondCopy == true;

    /// <summary>A "could not confirm" that the record has answered since: the note turned out to be there.</summary>
    /// <param name="pathBefore">Where the sent note was when this was asked; null when there was none.</param>
    public bool IsAnswered(NoteSendResult result, string? pathBefore, NotePageState now)
    {
        // An update settled as not arrived shows as changed, and Update is then the right offer. A send whose record
        // could not be saved is answered only by a note that holds what was sent.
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
        _ => null,
    };
}

/// <summary>The line under a meeting's title about its note in a notes app.</summary>
public sealed record NoteLine(NoteLineKind Kind, string Text, IReadOnlyList<NoteLineButton> Buttons);

/// <summary>What the meeting page's "Send notes" menu offers.</summary>
public enum NoteMenu
{
    SetUp,
    Send,
    Sending,
    InObsidian,
    NewerVersion,
}

/// <summary>Every sentence about sending a meeting note, and which one a meeting is due. Ref: #842.</summary>
public static class MeetingNoteAppsText
{
    public static string SetUpItem => Loc.T("Send to a notes app…");
    public static string SendItem => Loc.T("Send to Obsidian…");
    public static string SendingItem => Loc.T("Sending to Obsidian…");
    public static string InObsidianItem => Loc.T("In Obsidian");
    public static string OpenItem => Loc.T("Open");
    public static string UpdateItem => Loc.T("Update");
    public static string NewerVersionItem => Loc.T("Update EnviousWispr");
    public static string NotesNotSaved => Loc.T("Your latest notes could not be saved, so we did not send this.");
    public static string NoteNotFound => Loc.T("We cannot find this note in Obsidian.");
    public static string FoldersUnreadable => Loc.T("We could not read your folders.");
    public static string VaultNotChosenHint => Loc.T("Choose the vault for your notes.");
    public static string NoVaultChosen => Loc.T("No vault chosen");
    public static string ChoiceNotSaved => Loc.T("Your choice could not be saved. Try again.");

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

        return state.HasNote ? NoteMenu.InObsidian : state.IsOn ? NoteMenu.Send : NoteMenu.SetUp;
    }

    /// <summary>Null hides the line.</summary>
    /// <param name="state">What the service says of this meeting; null while it has not answered.</param>
    /// <param name="last">How the last send or update from this page ended, when it did not succeed.</param>
    /// <param name="lastWasUpdate">Whether that attempt was an update.</param>
    /// <param name="sending">A send or update from this page is still running.</param>
    /// <param name="vaultName">The vault of the setup, when known.</param>
    public static NoteLine? Line(
        NotePageState? state,
        NoteSendResult? last,
        bool lastWasUpdate,
        bool sending,
        string? vaultName)
    {
        if (sending || state?.Status == NotePageStatus.Sending)
        {
            return new NoteLine(NoteLineKind.Sending, SendingItem, []);
        }

        if (state is null)
        {
            return null;
        }

        if (last is { Outcome: NoteSendOutcome.Conflict })
        {
            return new NoteLine(
                NoteLineKind.Warning,
                Loc.T("The note in Obsidian has changes too. If you replace it, the old note goes to the Recycle Bin."),
                [new(Loc.T("Keep it"), NoteLineAction.Keep), new(Loc.T("Replace it"), NoteLineAction.Replace)]);
        }

        if (last is { Outcome: NoteSendOutcome.Failed or NoteSendOutcome.Unsure, Reason: not NoteSendReason.NotSetUp })
        {
            var reason = last.Outcome == NoteSendOutcome.Unsure ? NoteSendReason.Unsure : last.Reason;
            return Failed(reason, lastWasUpdate, last.Folder ?? state.Folder, vaultName);
        }

        return state.Status switch
        {
            NotePageStatus.Sent => new NoteLine(
                NoteLineKind.Saved,
                string.IsNullOrEmpty(state.Folder) ? Loc.T("Saved to Obsidian") : Loc.Format("Saved to {0} in Obsidian", state.Folder),
                state.FilePath is null ? [] : [new(OpenItem, NoteLineAction.Open)]),
            NotePageStatus.ChangedSinceSent => new NoteLine(
                NoteLineKind.Warning,
                Loc.T("You changed this meeting after it was sent."),
                [new(Loc.T("Update in Obsidian"), NoteLineAction.UpdateNote)]),
            NotePageStatus.Failed => Failed(state.Reason, state.HasNote && !state.FailedSecondCopy, state.Folder, vaultName),
            NotePageStatus.NewerVersion => new NoteLine(NoteLineKind.Warning, Loc.T("Update EnviousWispr to send to Obsidian."), []),
            _ => null,
        };
    }

    private static NoteLine Failed(NoteSendReason? reason, bool isUpdate, string? folder, string? vaultName)
    {
        var Unconfirmed = Loc.T(
            "We could not confirm that this note was saved. Look in Obsidian before you send it again. Sending again may make a second copy.");
        NoteLineButton tryAgain = new(Loc.T("Try again"), NoteLineAction.TryAgain);
        NoteLineButton chooseFolder = new(Loc.T("Choose folder…"), NoteLineAction.ChooseFolder);
        NoteLineButton sendAgain = new(Loc.T("Send again"), NoteLineAction.SendAgain);

        // The note may have been written, so no first line saying it was not.
        if (reason is NoteSendReason.Unsure or NoteSendReason.RecordNotSaved)
        {
            return new NoteLine(NoteLineKind.Warning, Unconfirmed, [sendAgain]);
        }

        (string Sentence, NoteLineButton[] Buttons) why = reason switch
        {
            NoteSendReason.VaultMissing => (
                string.IsNullOrEmpty(vaultName) ? Loc.T("We cannot find your vault.") : Loc.Format("We cannot find your {0} vault.", vaultName),
                [new(Loc.T("Choose vault…"), NoteLineAction.ChooseVault), tryAgain]),
            NoteSendReason.FolderMissing => (
                string.IsNullOrEmpty(folder) ? Loc.T("The folder is gone.") : Loc.Format("The folder {0} is gone.", folder),
                [new(Loc.T("Create it"), NoteLineAction.CreateFolder), chooseFolder]),
            NoteSendReason.PlaceReadOnly => (Loc.T("You cannot add notes to this folder."), [chooseFolder, tryAgain]),
            NoteSendReason.NoteLocked => (Loc.T("This note is locked."), [tryAgain]),
            NoteSendReason.WriteFailed => (Loc.T("We could not write the note."), [tryAgain]),
            NoteSendReason.NoteMissing => (NoteNotFound, [sendAgain]),
            NoteSendReason.TimedOut => (Loc.T("Obsidian could not be reached."), [tryAgain]),
            NoteSendReason.NewerVersion => (Loc.T("Update EnviousWispr to send to Obsidian."), []),
            _ => (string.Empty, []),
        };
        var first = isUpdate ? Loc.T("Not updated in Obsidian.") : Loc.T("Not sent to Obsidian.");
        return new NoteLine(NoteLineKind.Warning, $"{first} {why.Sentence}".TrimEnd(), why.Buttons);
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

    public static string? StoreProblem(NoteAppsStoreState state) => state switch
    {
        NoteAppsStoreState.Unreadable => Loc.T("Your note app settings could not be read. Set up your apps again."),
        NoteAppsStoreState.NewerVersion =>
            Loc.T("A newer version of EnviousWispr saved these settings, so you cannot change them here."),
        _ => null,
    };

    public static string NotAVault(string folderName) => Loc.Format("“{0}” is not an Obsidian vault.", folderName);
}
