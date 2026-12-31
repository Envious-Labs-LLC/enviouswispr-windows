using System.Globalization;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;
using EnviousWispr.PostProcessing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace EnviousWispr.App;

/// <summary>Your Words' "Names from contacts": pick a contacts file, see the names, add the ticked ones (#843).</summary>
/// <remarks>
/// THE FILE IS READ ONCE AND FORGOTTEN. The Mac reads the live address book; Windows has none an app can rely on,
/// so the person picks an export and nothing about it is kept: no path, no copy, no check at start. What stays is
/// the words they kept, each marked in its ID (<see cref="ContactWords"/>), which is also what removal reads.
/// </remarks>
public sealed partial class MainWindow
{
    private static string ContactsTitle => Loc.T("Import from Contacts");

    internal async void ContactNamesButton_Click(object sender, RoutedEventArgs e)
    {
        var path = await PickContactsFileAsync().ConfigureAwait(true);
        if (path is null)
        {
            return;
        }

        var chosen = _session.Settings.Current.Preferences.Dictation.WhisperLanguage;
        var language = chosen == LanguageCatalog.AutomaticCode ? CultureInfo.CurrentUICulture.TwoLetterISOLanguageName : chosen;
        ContactNameList found;
        try
        {
            // Off the window thread: a large export, and a word list that may still have to load.
            found = await Task.Run(() => ContactNameFilter.Shape(ContactFileReader.Read(ReadContactsFile(path)), language)).ConfigureAwait(true);
        }
        catch (ContactFileException exception)
        {
            ShowMessage(ContactsTitle, exception.Message, InfoBarSeverity.Error);
            return;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowMessage(ContactsTitle, ContactFileReader.UnreadableMessage, InfoBarSeverity.Error);
            return;
        }

        if (found.Names.Count + found.Everyday.Count == 0)
        {
            ShowMessage(ContactsTitle, Loc.T("No names were found in this file. Try exporting your contacts as a vCard (.vcf)."), InfoBarSeverity.Warning);
            return;
        }

        var words = _session.Settings.Current.UserData.EffectiveCustomWords();
        var names = ContactWords.Unlisted(found.Names, words);
        var everyday = ContactWords.Unlisted(found.Everyday, words);
        var listed = found.Names.Count + found.Everyday.Count - names.Count - everyday.Count;
        if (await ReviewContactNamesAsync(names, everyday, listed).ConfigureAwait(true) is not { Count: > 0 } ticked)
        {
            return;
        }

        var added = await CommitVocabularyAsync(_session.VocabularyImport.AddContactNamesAsync(ticked)).ConfigureAwait(true);
        if (!added.Saved)
        {
            return;
        }

        if (added.Value.WouldNotFit)
        {
            ShowMessage(Loc.T("Import didn't finish"), WordImportMessages.WouldExceedStore(AppSettingsValidator.MaximumCustomWords), InfoBarSeverity.Error);
            return;
        }

        ShowMessage(
            Loc.Plural(added.Value.Added, "Added {0} name", "Added {0} names"),
            Loc.T("They are in your word list."),
            InfoBarSeverity.Success);
    }

    internal async void RemoveContactNamesButton_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmAsync(
            Loc.T("Remove imported names?"),
            Loc.T("This removes the names added from Contacts that are still in Your Words. Your contacts file is not changed."),
            Loc.T("Remove names"),
            Loc.T("Cancel")).ConfigureAwait(true))
        {
            return;
        }

        var imported = ContactWords.In(_session.Settings.Current.UserData.EffectiveCustomWords());
        var removal = await CommitVocabularyAsync(_session.Vocabulary.RemoveWordsAndReportAsync(imported)).ConfigureAwait(true);
        if (!removal.Saved || removal.Value.Count == 0)
        {
            return;
        }

        WordsRemovedFromDictionary?.Invoke(removal.Value);
        RefreshLearnMemoryUi();
        ShowMessage(
            Loc.Plural(removal.Value.Count, "Removed {0} name", "Removed {0} names"),
            Loc.T("Your contacts file is not changed."),
            InfoBarSeverity.Success);
    }

    /// <summary>Whether the word list still holds a name that came from a contacts file.</summary>
    internal bool HasImportedContactNames() =>
        ContactWords.In(_session.Settings.Current.UserData.EffectiveCustomWords()).Count > 0;

    private async Task<string?> PickContactsFileAsync()
    {
        // A test copy is handed its file, because nothing may type into a Windows file window.
        if (Environment.GetEnvironmentVariable("ENVIOUSWISPR_UAT_CONTACTS_FILE") is { Length: > 0 } handed)
        {
            return handed;
        }

        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".vcf");
        picker.FileTypeFilter.Add(".csv");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        return (await picker.PickSingleFileAsync())?.Path;
    }

    private static byte[] ReadContactsFile(string path) =>
        new FileInfo(path).Length > ContactFileReader.MaximumBytes
            ? throw new ContactFileException(ContactFileFailure.TooLarge)
            : File.ReadAllBytes(path);

    /// <summary>Every name before any is added: all new ones ticked, everyday ones listed unticked. Null on Cancel.</summary>
    private async Task<IReadOnlyList<string>?> ReviewContactNamesAsync(
        IReadOnlyList<string> names, IReadOnlyList<string> everyday, int listed)
    {
        var already = listed == 0 ? string.Empty : Loc.Plural(listed, "{0} is already in your list.", "{0} are already in your list.");
        if (names.Count + everyday.Count == 0)
        {
            await TryShowContentDialogAsync(new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                RequestedTheme = WindowRoot.ActualTheme,
                Title = ContactsTitle,
                CloseButtonText = Loc.T("Done"),
                Content = Text(Loc.T("All your contacts are already in your word list."), "BrandBodyStyle"),
            }).ConfigureAwait(true);
            return null;
        }

        var summary = Text(string.Empty, "BrandBodyStyle");
        var overLimit = Text(
            Loc.Format(
                "One import adds up to {0} names. Import the same file again for the rest.",
                ContactWords.MaximumNamesPerImport.ToString("N0", CultureInfo.CurrentCulture)),
            "BrandHelperStyle");
        var newList = ContactList(names, Loc.T("Names to add"), 270);
        var everydayList = ContactList(everyday, Loc.T("Left out names"), 160);

        // All new names start ticked. SelectAll needs the list loaded, and Loaded can come more than once.
        var tickedOnce = false;
        newList.Loaded += (_, _) =>
        {
            if (!tickedOnce)
            {
                tickedOnce = true;
                newList.SelectAll();
            }
        };

        var content = Stack(summary, overLimit);
        if (names.Count > 0)
        {
            content.Children.Add(newList);
        }

        if (everyday.Count > 0)
        {
            content.Children.Add(Text(Loc.T("Left out: everyday words and names dictation already knows. Tick any you want:"), "BrandHelperStyle"));
            content.Children.Add(everydayList);
        }

        content.Children.Add(Text(
            Loc.T("EnviousWispr never uploads your address book. These names are added to your word list on this PC so dictation spells them right."),
            "BrandHelperStyle"));
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            RequestedTheme = WindowRoot.ActualTheme,
            Title = ContactsTitle,
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            Content = content,
        };

        int Ticked() => newList.SelectedItems.Count + everydayList.SelectedItems.Count;
        void Count()
        {
            var ticked = Ticked();
            var adding = Math.Min(ticked, ContactWords.MaximumNamesPerImport);
            var line = Loc.Plural(adding, "We'll add {0} name from your contacts file.", "We'll add {0} names from your contacts file.");
            summary.Text = already.Length == 0 ? line : $"{line} {already}";
            overLimit.Visibility = ticked > ContactWords.MaximumNamesPerImport ? Visibility.Visible : Visibility.Collapsed;
            dialog.PrimaryButtonText = Loc.Plural(adding, "Add {0} name", "Add {0} names");
            dialog.IsPrimaryButtonEnabled = adding > 0;
        }

        newList.SelectionChanged += (_, _) => Count();
        everydayList.SelectionChanged += (_, _) => Count();
        Count();
        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) != ContentDialogResult.Primary)
        {
            return null;
        }

        var chosen = newList.SelectedItems.Concat(everydayList.SelectedItems).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return names.Concat(everyday).Where(chosen.Contains).ToArray();
    }

    private static ListView ContactList(IReadOnlyList<string> names, string label, double maximumHeight)
    {
        var list = new ListView
        {
            ItemsSource = names,
            SelectionMode = ListViewSelectionMode.Multiple,
            MaxHeight = maximumHeight,
        };
        AutomationProperties.SetName(list, label);
        return list;
    }
}
