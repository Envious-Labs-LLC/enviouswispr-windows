using EnviousWispr.App.Controls;
using System.Globalization;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Settings;
using EnviousWispr.Services.UserData;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;

namespace EnviousWispr.App;

/// <summary>The Backup page's "Your data" card: export everything the person owns, or delete all of it. Ref: #42.</summary>
/// <remarks>
/// THE WINDOW ASKS; THE APP DOES. Export reads the stores and deletion takes the session, stops the app and empties
/// its folder, and all of that is the app's. The window chooses the file, confirms, and draws the answer.
///
/// CROSS-PLATFORM BACKUP PARITY DECISION (#360):
/// Verified against macOS (Settings > App Settings): macOS has no Backup tab and instead provides per-tab export
/// (Dictionary words, Snippets, and Diagnostics). Windows intentionally retains Settings > App Settings > Backup
/// (PortableProfileSection JSON export/import plus YourDataSection .zip archive export and Delete all EnviousWispr
/// data) because Microsoft Store MSIX virtualization preserves local app data across uninstall with no uninstall hook,
/// and Windows users rely on portable profile backup across PCs.
/// </remarks>
public sealed partial class MainWindow
{
    /// <summary>Writes the export to the chosen path from the profile and history retention the window holds; null until the app supplies it.</summary>
    public Func<PortableProfile, int, string, Task<UserDataExportResult>>? ExportUserData { get; set; }

    /// <summary>Starts "Delete all EnviousWispr data": null when it began and the app is leaving, or the refusal when the session was in use.</summary>
    public Func<SessionHoldAttempt?>? DeleteAllData { get; set; }

    /// <summary>Reads current local dictation audio storage count and byte usage.</summary>
    public Func<DictationAudioStorageSnapshot>? QueryDictationAudioStorage { get; set; }

    /// <summary>Reads current local dictation audio storage count and byte usage off the UI thread.</summary>
    public Func<CancellationToken, Task<DictationAudioStorageSnapshot>>? QueryDictationAudioStorageAsync { get; set; }

    private int _recordingsStorageRefreshVersion;

    /// <summary>Deletes all saved local dictation WAV files while preserving text history.</summary>
    public Func<Task<(bool Succeeded, bool DeletionRan, SessionHoldAttempt? Refusal, string? Error)>>? DeleteAllDictationAudio { get; set; }

    /// <summary>What the confirmation lists, exactly: every kind of thing the deletion removes.</summary>
    /// <remarks>A new file or folder in the data directory needs a name here; DeleteAllDataNamingTests asks for it (#604).</remarks>
    internal static string DeleteAllDataConfirmation => Loc.T(
        "This permanently removes, from this PC:\n\n"
        + "• Your dictation history, saved dictation recordings, and any recovered text\n"
        + "• Your saved meetings: audio, transcripts, notes, and summaries\n"
        + "• Your settings, note app settings, words, snippets, the copies kept before an import, and what was learned from your corrections\n"
        + "• Downloaded speech and polish models (models kept by Ollama stay in Ollama)\n"
        + "• Diagnostic logs, and feedback you have not sent\n"
        + "• API keys stored for AI Polish, and your ChatGPT and Notion sign-ins\n"
        + "• The start of EnviousWispr when you sign in to Windows\n\n"
        + "EnviousWispr then closes, and starts fresh the next time you open it. Export your data first if you want a copy of the text. That file has no audio and no meeting notes or summaries. To keep all of a meeting, export its text and its audio from its own page first.");

    internal async void ExportMyDataButton_Click(object sender, RoutedEventArgs e)
    {
        if (ExportUserData is not { } export)
        {
            ShowMessage(Loc.T("Not ready yet"), Loc.T("EnviousWispr is still starting. Try again in a moment."), InfoBarSeverity.Informational);
            return;
        }

        var picker = new FileSavePicker
        {
            SuggestedFileName = "EnviousWispr-my-data",
            DefaultFileExtension = ".zip",
        };
        picker.FileTypeChoices.Add(Loc.T("EnviousWispr data"), [".zip"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        if (file is null)
        {
            return;
        }

        var result = await export(
            BuildExportablePortableProfile(),
            _settings.Preferences.History.RetentionDays,
            file.Path).ConfigureAwait(true);
        if (_session.Closing)
        {
            return;
        }

        // ENTRIES, NOT DICTATIONS: the number also counts file transcripts and meetings.
        var entries = Loc.Plural(result.HistoryEntries, "{0} history entry", "{0} history entries");
        ShowMessage(
            result.Succeeded ? Loc.T("Your data was exported") : Loc.T("Your data could not be exported"),
            result.Succeeded
                ? Loc.Format("Settings, words, snippets, and {0} were saved. A meeting is saved as its transcript only. No audio, meeting notes or summaries, API keys, models, or diagnostic logs are in the file.", entries)
                : Loc.T("The export failed. Any file already at the place you chose was left unchanged. Check there is space and that you can save there, then try again."),
            result.Succeeded ? InfoBarSeverity.Success : InfoBarSeverity.Error);
    }

    internal async void DeleteAllDataButton_Click(object sender, RoutedEventArgs e)
    {
        if (DeleteAllData is not { } delete)
        {
            ShowMessage(Loc.T("Not ready yet"), Loc.T("EnviousWispr is still starting. Try again in a moment."), InfoBarSeverity.Informational);
            return;
        }

        // CANCEL IS THE DEFAULT, as on every other dialog here that removes something for good: Enter
        // or Escape keeps the data. The primary action also carries the destructive button treatment
        // alongside an explicit label naming what it does.
        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot,
            Title = Loc.T("Delete all EnviousWispr data?"),
            Content = new TextBlock { Text = DeleteAllDataConfirmation, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = Loc.T("Delete everything and close"),
            PrimaryButtonStyle = Application.Current.Resources["BrandDestructiveButtonStyle"] as Style,
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) != ContentDialogResult.Primary || _session.Closing)
        {
            return;
        }

        // A note on its way to a notes app is let finish, and no new one starts.
        var notes = await HoldNoteSendsAsync(null).ConfigureAwait(true);

        // ASKED ONLY AFTER THE CONFIRMATION, so a dictation that started while the dialog was open is
        // what the answer is about.
        if (delete() is { } refusal)
        {
            notes?.Dispose();
            ShowMessage(Loc.T("Nothing was deleted"), DeletionRefusalSentence(refusal), InfoBarSeverity.Warning);
            return;
        }

        // THE BUTTONS STAY LIVE. The app is on its way out, and a second press is answered by the hold
        // it already has - "already deleting", or "closing" - rather than by a control nothing re-enables.
        DeletionLeftoverInfoBar.IsOpen = false;
        // A closed bar still takes its margin, which cut off the bottom of full pages.
        DeletionLeftoverInfoBar.Visibility = Visibility.Collapsed;
        ShowMessage(Loc.T("Deleting your data"), Loc.T("EnviousWispr is closing to remove everything it keeps."), InfoBarSeverity.Informational);
    }

    /// <summary>Why the deletion could not start, in the words the other refusals use.</summary>
    private static string DeletionRefusalSentence(SessionHoldAttempt refusal) => refusal switch
    {
        { Refusal: SessionHoldRefusal.Dictation } => Loc.T("A dictation is running. Try again when it finishes."),
        { HeldBy: SessionHolder.UpdateApply } => Loc.T("EnviousWispr is updating. Try again when it finishes."),
        { HeldBy: SessionHolder.LastDictationReuse } => Loc.T("EnviousWispr is pasting your last dictation. Try again in a moment."),
        { HeldBy: SessionHolder.FileTranscription } => Loc.T("A file is being transcribed. Stop it or let it finish, then try again."),
        { HeldBy: SessionHolder.DataDeletion } => Loc.T("EnviousWispr is already deleting your data."),
        { HeldBy: SessionHolder.SpeechEngineSwitch } => Loc.T("EnviousWispr is updating its speech engine. Try again in a moment."),
        { HeldBy: SessionHolder.SavedDictationPaste } => Loc.T("EnviousWispr is pasting your dictation. Try again in a moment."),
        { HeldBy: SessionHolder.AppRelaunch } => Loc.T("EnviousWispr is relaunching. Try again when it is back."),
        _ => Loc.T("EnviousWispr is closing."),
    };

    /// <summary>Says, once, that the last deletion could not remove everything, and what to do about it.</summary>
    /// <remarks>
    /// NOT A SUCCESS THAT WAS NOT. A file still in use when the app left stays where it was, and the person
    /// asked for it gone. The count is all that is known and all that is said: never which file, never where.
    /// Shown where a person lands after a deletion, which is the first-run screen, and on Home.
    /// </remarks>
    public void SetDataDeletionLeftoverNotice(DataDeletionLeftover leftover)
    {
        ArgumentNullException.ThrowIfNull(leftover);
        var title = Loc.T("Some EnviousWispr data was not removed");
        // Each case is one whole sentence: joined halves cannot be translated.
        var what = (leftover.Remaining > 0, leftover.CredentialsRemaining) switch
        {
            (true, true) => Loc.Plural(
                leftover.Remaining,
                "{0} item was still in use, and your saved API keys could not be removed, when EnviousWispr last deleted your data.",
                "{0} items were still in use, and your saved API keys could not be removed, when EnviousWispr last deleted your data."),
            (true, false) => Loc.Plural(
                leftover.Remaining,
                "{0} item was still in use when EnviousWispr last deleted your data.",
                "{0} items were still in use when EnviousWispr last deleted your data."),
            (false, true) => Loc.T("Your saved API keys could not be removed when EnviousWispr last deleted your data."),
            _ => Loc.T("Something could not be removed when EnviousWispr last deleted your data."),
        };
        var message = what + " " + Loc.T("To finish, open Backup and choose Delete all EnviousWispr data again.");
        DeletionLeftoverInfoBar.Title = title;
        DeletionLeftoverInfoBar.Message = message;
        DeletionLeftoverInfoBar.IsOpen = true;
        DeletionLeftoverInfoBar.Visibility = Visibility.Visible;
        SetOnboardingReliabilityNotice(title, message);
    }

    internal void RefreshRecordingsStorageUi() => _ = RefreshRecordingsStorageUiAsync();

    private async Task RefreshRecordingsStorageUiAsync()
    {
        if (_session.Closing || RecordingsStorageSummaryText is null || RecordingsStorageProgressBar is null || FreeUpRecordingsSpaceButton is null)
        {
            return;
        }

        var version = Interlocked.Increment(ref _recordingsStorageRefreshVersion);
        var snapshot = await ReadRecordingsStorageSnapshotAsync().ConfigureAwait(true);
        if (_session.Closing || version != Volatile.Read(ref _recordingsStorageRefreshVersion))
        {
            return;
        }

        if (RecordingsStorageSummaryText is null || RecordingsStorageProgressBar is null || FreeUpRecordingsSpaceButton is null)
        {
            return;
        }

        var presentation = AudioStoragePresentation.Present(snapshot, CultureInfo.CurrentCulture);
        RecordingsStorageSummaryText.Text = presentation.SummaryText;
        RecordingsStorageProgressBar.Value = presentation.UsagePercent;
        FreeUpRecordingsSpaceButton.IsEnabled = presentation.HasRecordings && DeleteAllDictationAudio is not null;
    }

    private async Task<DictationAudioStorageSnapshot> ReadRecordingsStorageSnapshotAsync()
    {
        if (QueryDictationAudioStorageAsync is { } asyncQuery)
        {
            return await asyncQuery(CancellationToken.None).ConfigureAwait(true);
        }

        if (QueryDictationAudioStorage is { } syncQuery)
        {
            return await Task.Run(syncQuery).ConfigureAwait(true);
        }

        return new DictationAudioStorageSnapshot(0, 0);
    }

    internal async void FreeUpRecordingsSpaceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Closing || DeleteAllDictationAudio is not { } deleteAudio)
        {
            return;
        }

        var snapshot = await ReadRecordingsStorageSnapshotAsync().ConfigureAwait(true);
        if (_session.Closing)
        {
            return;
        }

        var presentation = AudioStoragePresentation.Present(snapshot, CultureInfo.CurrentCulture);
        if (!presentation.HasRecordings)
        {
            RefreshRecordingsStorageUi();
            return;
        }

        if (Content?.XamlRoot is not { } xamlRoot)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            RequestedTheme = WindowRoot.ActualTheme,
            Title = presentation.DeleteDialogTitle,
            Content = new TextBlock
            {
                Text = presentation.DeleteDialogMessage,
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = presentation.DeleteConfirmButtonText,
            PrimaryButtonStyle = Application.Current.Resources["BrandDestructiveButtonStyle"] as Style,
            CloseButtonText = presentation.DeleteCancelButtonText,
            DefaultButton = ContentDialogButton.Close,
        };

        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) != ContentDialogResult.Primary || _session.Closing)
        {
            return;
        }

        _audioPlayback.Stop();
        var (succeeded, deletionRan, refusal, error) = await deleteAudio().ConfigureAwait(true);
        if (_session.Closing)
        {
            return;
        }

        RefreshRecordingsStorageUi();
        if (RecordingsStorageNoticeText is not null)
        {
            var noticeText = succeeded
                ? Loc.T("Saved dictation recordings deleted. Your transcript text stays in History.")
                : refusal is { } holdRefusal
                    ? DeletionRefusalSentence(holdRefusal)
                    : error ?? Loc.T("Could not delete all dictation recordings.");
            SetLiveRegion(RecordingsStorageNoticeText, noticeText, Visibility.Visible);
        }

        if (deletionRan)
        {
            await ReloadHistoryAsync().ConfigureAwait(true);
        }
    }

    internal async void ViewGplLicenseButton_Click(object sender, RoutedEventArgs e) =>
        await ShowOpenSourceLicenseDocumentAsync(OpenSourceLicenseDocumentKind.Gpl3).ConfigureAwait(true);

    internal async void ViewThirdPartyNoticesButton_Click(object sender, RoutedEventArgs e) =>
        await ShowOpenSourceLicenseDocumentAsync(OpenSourceLicenseDocumentKind.ThirdPartyNotices).ConfigureAwait(true);

    private async Task ShowOpenSourceLicenseDocumentAsync(OpenSourceLicenseDocumentKind kind)
    {
        if (Content?.XamlRoot is not { } xamlRoot || _session.Closing || _shuttingDownProductWindows)
        {
            return;
        }

        var doc = OpenSourceLicensesCatalog.Load(kind, AppContext.BaseDirectory);
        var textBlock = new TextBlock
        {
            Text = doc.BodyText,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
            FontSize = 14,
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.Wrap,
        };
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            RequestedTheme = (Content as FrameworkElement)?.RequestedTheme ?? ElementTheme.Default,
            Title = doc.Title,
            Content = textBlock,
            CloseButtonText = Loc.T("Close"),
            DefaultButton = ContentDialogButton.Close,
        };
        // A licence is a long document, not a short question.
        BrandDialog.UseDocumentWidth(dialog);

        await TryShowContentDialogAsync(dialog).ConfigureAwait(true);
    }

    internal async void ImportProfileButton_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".json");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            return;
        }

        await ImportProfileAsync(file.Path).ConfigureAwait(true);
    }

    /// <summary>Asks, keeps a copy of what is about to be replaced, then applies the profile. Ref: #651.</summary>
    private async Task ImportProfileAsync(string path)
    {
        var imported = await _session.Profiles.ImportAsync(path).ConfigureAwait(true);
        if (imported.Status != PortableProfileImportStatus.Imported || imported.Profile is not { } profile)
        {
            ShowMessage(Loc.T("Profile not imported"), ImportFailureMessage(imported.Status), InfoBarSeverity.Error);
            return;
        }

        var question = ProfileImportCopy.Question(profile.UserData, _settings.UserData);
        if (!await ConfirmAsync(ProfileImportCopy.QuestionTitle, question, Loc.T("Replace"), Loc.T("Cancel")).ConfigureAwait(true))
        {
            return;
        }

        var incomingDays = profile.Preferences.History.RetentionDays;
        var shorter = RetentionDays.Shortens(_settings.Preferences.History.RetentionDays, incomingDays);
        var accepted = shorter && await ConfirmShorterKeepTimeAsync(incomingDays).ConfigureAwait(true);

        // The copy is made inside the turn that replaces, so nothing saved meanwhile can fall between them.
        var learned = BuildExportablePortableProfile().LearnMemory;
        var saved = await _session.Settings.SaveAsync(ProfileImportBackups.ReplaceKeepingACopy(_session.Profiles, profile, accepted, learned, _dataDirectory, DateTimeOffset.UtcNow)).ConfigureAwait(true);
        if (saved.Refusal is { } refusal)
        {
            ShowSettingsRefusal(refusal);
            return;
        }

        if (saved.Value is null)
        {
            ShowMessage(Loc.T("Profile not imported"), ProfileImportCopy.NoCopy, InfoBarSeverity.Error);
            return;
        }

        PublishSettings();
        if (profile.LearnMemory is { Count: > 0 } memoryEntries)
        {
            ImportLearnMemory?.Invoke(memoryEntries);
        }

        ApplySettingsToControls();
        ShowMessage(Loc.T("Profile imported"), ProfileImportCopy.Done(ProfileImportBackups.DirectoryIn(_dataDirectory), keepTimeHeld: shorter && !accepted), InfoBarSeverity.Success);
        if (accepted)
        {
            await NotifyHistoryChangedAsync().ConfigureAwait(true);
        }
    }

    private void DeletionLeftoverInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args) =>
        DeletionLeftoverInfoBar.Visibility = Visibility.Collapsed;
}
