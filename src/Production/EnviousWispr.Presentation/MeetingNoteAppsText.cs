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
    public const string SetUpItem = "Send to a notes app…";
    public const string SendItem = "Send to Obsidian…";
    public const string SendingItem = "Sending to Obsidian…";
    public const string InObsidianItem = "In Obsidian";
    public const string OpenItem = "Open";
    public const string UpdateItem = "Update";
    public const string NewerVersionItem = "Update EnviousWispr";
    public const string NotesNotSaved = "Your latest notes could not be saved, so we did not send this.";
    public const string NoteNotFound = "We cannot find this note in Obsidian.";
    public const string FoldersUnreadable = "We could not read your folders.";
    public const string VaultNotChosenHint = "Choose the vault for your notes.";
    public const string NoVaultChosen = "No vault chosen";
    public const string ChoiceNotSaved = "Your choice could not be saved. Try again.";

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
                "The note in Obsidian has changes too. If you replace it, the old note goes to the Recycle Bin.",
                [new("Keep it", NoteLineAction.Keep), new("Replace it", NoteLineAction.Replace)]);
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
                string.IsNullOrEmpty(state.Folder) ? "Saved to Obsidian" : $"Saved to {state.Folder} in Obsidian",
                state.FilePath is null ? [] : [new(OpenItem, NoteLineAction.Open)]),
            NotePageStatus.ChangedSinceSent => new NoteLine(
                NoteLineKind.Warning,
                "You changed this meeting after it was sent.",
                [new("Update in Obsidian", NoteLineAction.UpdateNote)]),
            NotePageStatus.Failed => Failed(state.Reason, state.HasNote && !state.FailedSecondCopy, state.Folder, vaultName),
            NotePageStatus.NewerVersion => new NoteLine(NoteLineKind.Warning, "Update EnviousWispr to send to Obsidian.", []),
            _ => null,
        };
    }

    private static NoteLine Failed(NoteSendReason? reason, bool isUpdate, string? folder, string? vaultName)
    {
        const string Unconfirmed =
            "We could not confirm that this note was saved. Look in Obsidian before you send it again. Sending again may make a second copy.";
        NoteLineButton tryAgain = new("Try again", NoteLineAction.TryAgain);
        NoteLineButton chooseFolder = new("Choose folder…", NoteLineAction.ChooseFolder);
        NoteLineButton sendAgain = new("Send again", NoteLineAction.SendAgain);

        // The note may have been written, so no first line saying it was not.
        if (reason is NoteSendReason.Unsure or NoteSendReason.RecordNotSaved)
        {
            return new NoteLine(NoteLineKind.Warning, Unconfirmed, [sendAgain]);
        }

        (string Sentence, NoteLineButton[] Buttons) why = reason switch
        {
            NoteSendReason.VaultMissing => (
                string.IsNullOrEmpty(vaultName) ? "We cannot find your vault." : $"We cannot find your {vaultName} vault.",
                [new("Choose vault…", NoteLineAction.ChooseVault), tryAgain]),
            NoteSendReason.FolderMissing => (
                string.IsNullOrEmpty(folder) ? "The folder is gone." : $"The folder {folder} is gone.",
                [new("Create it", NoteLineAction.CreateFolder), chooseFolder]),
            NoteSendReason.PlaceReadOnly => ("You cannot add notes to this folder.", [chooseFolder, tryAgain]),
            NoteSendReason.NoteLocked => ("This note is locked.", [tryAgain]),
            NoteSendReason.WriteFailed => ("We could not write the note.", [tryAgain]),
            NoteSendReason.NoteMissing => (NoteNotFound, [sendAgain]),
            NoteSendReason.TimedOut => ("Obsidian could not be reached.", [tryAgain]),
            NoteSendReason.NewerVersion => ("Update EnviousWispr to send to Obsidian.", []),
            _ => (string.Empty, []),
        };
        var first = isUpdate ? "Not updated in Obsidian." : "Not sent to Obsidian.";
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

    public static string? StoreProblem(NoteAppsStoreState state) => state switch
    {
        NoteAppsStoreState.Unreadable => "Your note app settings could not be read. Set up your apps again.",
        NoteAppsStoreState.NewerVersion =>
            "A newer version of EnviousWispr saved these settings, so you cannot change them here.",
        _ => null,
    };

    public static string NotAVault(string folderName) => $"“{folderName}” is not an Obsidian vault.";
}
