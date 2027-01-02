using EnviousWispr.App.Pages;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.NoteApps;
using EnviousWispr.Pipeline.NoteApps;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Words = EnviousWispr.Presentation.MeetingNoteAppsText.Notion;

namespace EnviousWispr.App;

/// <summary>Notion's card on the Note Apps tab, its setup dialog with the page list, and its send dialog. Ref: #842.</summary>
public sealed partial class MainWindow
{
    private int _notionCardVersion;

    /// <summary>Where the setup dialog starts.</summary>
    private enum NotionSetupStart
    {
        Setup,
        SignIn,
        ChoosePage,
    }

    internal void NoteAppsNotionButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunNoteClickAsync(() => ShowNotionSetupAsync(NotionSetupStart.Setup), MeetingNoteAppsText.ChoiceNotSaved);

    // Notion is a limb: one that cannot answer must not take the Obsidian card or a click with it.
    private NotionSetupRead NotionSetupNow()
    {
        try
        {
            return Notion?.ReadSetup() ?? new(null, NoteAppsStoreState.Ready);
        }
        catch (Exception)
        {
            return new(null, NoteAppsStoreState.Ready);
        }
    }

    private NoteAppsStoreState RefreshNotionCard(NoteAppsView view)
    {
        var read = NotionSetupNow();
        var on = read.Setup is { IsOn: true } setup ? setup : null;
        view.NoteAppsNotionOnText.Visibility = on is null ? Visibility.Collapsed : Visibility.Visible;
        view.NoteAppsNotionStatusText.Text =
            on is null ? Words.SignInFirst : MeetingNoteAppsText.NotionDescription(on);
        view.NoteAppsNotionHelpText.Text = Words.Help;
        view.NoteAppsNotionButton.Content = on is null ? Loc.T("Set up") : Loc.T("Change");
        view.NoteAppsNotionButton.IsEnabled = Notion is not null && read.State != NoteAppsStoreState.NewerVersion;
        AutomationProperties.SetName(view.NoteAppsNotionButton, on is null ? Words.SetUpTitle : Words.ChangeTitle);
        _ = ShowNotionSignInAsync(view, on);
        return read.State;
    }

    // What the sign-in adds to a card that is on: why nothing can be sent, or that it ends soon.
    private async Task ShowNotionSignInAsync(NoteAppsView view, NotionSetup? on)
    {
        var version = ++_notionCardVersion;
        NotionAccount? account = null;
        try
        {
            if (on is not null && Notion is { } notion)
            {
                account = await notion.GetAccountAsync().ConfigureAwait(true);
            }
        }
        catch (Exception)
        {
            // A sign-in that cannot be read is reported when a note is sent.
        }

        if (version != _notionCardVersion || _shuttingDownProductWindows)
        {
            return;
        }

        if (on is not null && account is not null && Words.CardProblem(account, on.WorkspaceId) is { } problem)
        {
            view.NoteAppsNotionOnText.Visibility = problem.IsOn ? Visibility.Visible : Visibility.Collapsed;
            view.NoteAppsNotionStatusText.Text = problem.Words;
        }

        var ending = account is { SignedIn: true }
            ? Words.SignInAgain(account.SignInEndsAt, DateTimeOffset.UtcNow)
            : null;
        SetLiveRegion(
            view.NoteAppsNotionEndingText,
            ending ?? string.Empty,
            ending is null ? Visibility.Collapsed : Visibility.Visible);
    }

    private async Task SendToNotionPageAsync(Guid id)
    {
        if (Notion is not { } notion || IsNoteSending(id, NoteApp.Notion))
        {
            return;
        }

        if (notion.ReadSetup().Setup is not { IsOn: true } setup)
        {
            OpenPage("meetings", "note-apps");
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot,
            Title = Words.SendTitle,
            Content = NotePanel(
                NoteText(Words.GoUnder(setup.WorkspaceName), "BrandHelperStyle"),
                NoteText(Words.PageTitle(setup.PageName), "BrandRowLabelStyle")),
            PrimaryButtonText = Words.Send,
            CloseButtonText = Words.Cancel,
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) == ContentDialogResult.Primary &&
            !_shuttingDownProductWindows)
        {
            await AttemptNoteAsync(id, NoteApp.Notion, new NoteAsk(new NoteSendRequest(id))).ConfigureAwait(true);
        }
    }

    private async Task ShowNotionSetupAsync(NotionSetupStart start)
    {
        if (Notion is not { } notion)
        {
            return;
        }

        var read = notion.ReadSetup();
        if (read.State == NoteAppsStoreState.NewerVersion)
        {
            return;
        }

        // Read before the dialog shows, so it never shows a wrong sign-in.
        var account = await notion.GetAccountAsync().ConfigureAwait(true);
        if (_shuttingDownProductWindows)
        {
            return;
        }

        using var setup = new NotionSetupDialog(this, notion, read.Setup, account);
        if (await setup.AskAsync(start).ConfigureAwait(true) is not { } answer || _shuttingDownProductWindows)
        {
            return;
        }

        var saved = answer switch
        {
            ContentDialogResult.Primary => notion.SaveNotion(setup.Page!, setup.Parts),
            ContentDialogResult.Secondary => notion.TurnOffNotion(),
            _ => true,
        };

        // Closed with nothing done: a failure on the meeting page still says what it said.
        if (setup.Changed || answer != ContentDialogResult.None)
        {
            await NoteSetupChangedAsync(NoteApp.Notion, saved).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The setup dialog. The page list takes the place of the setup in the same dialog, as only one dialog can
    /// be open.
    /// </summary>
    private sealed class NotionSetupDialog : IDisposable
    {
        // Typing is let settle before Notion is asked.
        private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(400);

        // The dialog's own Cancel, by the name it has in the control's template.
        private const string CloseButtonName = "CloseButton";

        private readonly MainWindow _window;
        private readonly NotionDestination _notion;
        private readonly NotionSetup? _saved;
        private readonly bool _pageOnly;
        private readonly ContentDialog _dialog;

        private readonly TextBlock _workspaceName = NoteText(string.Empty, "BrandDayTitleStyle");
        private readonly TextBlock _accountText = NoteText(string.Empty, "BrandHelperStyle");
        private readonly TextBlock _ready = NoteText("✓ " + Words.Ready, "BrandHelperStyle");
        private readonly TextBlock _browserSteps = NoteText(Words.BrowserSteps, "BrandHelperStyle");
        private readonly ProgressRing _accountRing = Ring();
        private readonly Button _signInButton = QuietButton(Words.SignIn);
        private readonly Button _tryAgain = QuietButton(Words.TryAgain);
        private readonly Button _openAgain = QuietButton(Words.OpenBrowserAgain);
        private readonly Button _cancelSignIn = QuietButton(Words.Cancel);
        private readonly Button _anotherWorkspace = QuietButton(Words.UseAnotherWorkspace);
        private readonly Button _signOut = QuietButton(Words.SignOut);
        private readonly TextBlock _signOutLine = NoteText(Words.SignOutUnconfirmed, "BrandHelperStyle");
        private readonly TextBlock _pageName = NoteText(string.Empty, "BrandRowLabelStyle");
        private readonly TextBlock _pageLine = NoteText(string.Empty, "BrandHelperStyle");
        private readonly Button _choosePage = QuietButton(Words.ChooseAPage);
        private readonly CheckBox _summary;
        private readonly CheckBox _ownNotes;
        private readonly CheckBox _transcript;
        private readonly TextBlock _noPart = NoteProblemText();
        private readonly TextBlock _problem = NoteProblemText();
        private readonly StackPanel _setupPanel;

        private readonly TextBlock _goUnder = NoteText(string.Empty, "BrandHelperStyle");
        private readonly TextBox _search = new() { PlaceholderText = Words.Search, Padding = new Thickness(10, 6, 36, 6) };
        private readonly Button _clearSearch = new()
        {
            Content = new FontIcon { Glyph = "\uE711", FontSize = 12 },
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            Padding = new Thickness(6, 4, 6, 4),
            Style = (Style)Application.Current.Resources["BrandHelpButtonStyle"],
        };

        private readonly TextBlock _pageProblem = NoteProblemText();
        private readonly StackPanel _rows;
        private readonly ScrollViewer _list;
        private readonly ProgressRing _listRing = Ring();
        private readonly TextBlock _listText = NoteText(string.Empty, "BrandHelperStyle");
        private readonly Button _readAgain = QuietButton(Words.TryAgain);
        private readonly StackPanel _pickerPanel;

        private NotionAccountRow _account;
        private bool _signedIn;
        private string? _workspace;
        private string? _workspaceId;
        private string? _pageWorkspaceId;
        private bool _isOn;
        private bool _signingOut;
        private bool _signOutUnconfirmed;
        private bool _closed;
        private CancellationTokenSource? _signIn;
        private Uri? _signInAddress;

        private bool _picking;
        private int _question;
        private bool _reading;
        private bool _making;
        private string _query = string.Empty;
        private NotionPage[]? _found;
        private readonly HashSet<string> _readOnly = [];

        // The keyboard was on a page row that is gone, or was put on Cancel to wait for the next step.
        private bool _rowGone;
        private bool _parked;

        /// <param name="pageOnly">Only the page list, for one client: the setup is neither shown nor changed.</param>
        public NotionSetupDialog(
            MainWindow window, NotionDestination notion, NotionSetup? saved, NotionAccount account, bool pageOnly = false)
        {
            _pageOnly = _picking = _reading = pageOnly;
            _window = window;
            _notion = notion;
            _saved = saved;
            _isOn = saved is { IsOn: true };
            if (saved is not null)
            {
                Page = new NotionPage(saved.PageId, saved.PageName, Under: null);
                _pageWorkspaceId = saved.WorkspaceId;
            }

            var parts = saved?.Parts ?? NoteParts.Default;
            (_summary, _ownNotes, _transcript) = NotePartBoxes(parts);
            _noPart.Text = MeetingNoteAppsText.ChooseOnePart;
            _ready.Foreground = window.ResolveWindowThemeBrush("BrandSuccessBrush");
            _signOutLine.Visibility = Visibility.Collapsed;
            _browserSteps.Visibility = Visibility.Collapsed;
            AutomationProperties.SetLiveSetting(_browserSteps, AutomationLiveSetting.Polite);
            AutomationProperties.SetLiveSetting(_accountText, AutomationLiveSetting.Polite);
            AutomationProperties.SetLiveSetting(_listText, AutomationLiveSetting.Polite);
            AutomationProperties.SetName(_search, Words.Search);
            AutomationProperties.SetName(_clearSearch, Words.ClearSearch);
            ToolTipService.SetToolTip(_clearSearch, Words.ClearSearch);

            var accountButtons = new WrapRow { Spacing = (double)Application.Current.Resources["BrandSpacingXs"] };
            foreach (var button in new[] { _signInButton, _tryAgain, _openAgain, _cancelSignIn, _anotherWorkspace, _signOut })
            {
                accountButtons.Children.Add(button);
            }

            _setupPanel = NotePanel(
                NoteText(Words.Account, "BrandRowTitleStyle"),
                _workspaceName, _accountRing, _accountText, _browserSteps, _ready, accountButtons, _signOutLine,
                NoteText(Words.PutNotesIn, "BrandRowTitleStyle"),
                _pageName, _pageLine, _choosePage,
                NoteText(Words.OnTheirServers, "BrandHelperStyle"),
                NoteText(MeetingNoteAppsText.WhatToSend, "BrandRowTitleStyle"),
                _summary, _ownNotes, _transcript, _noPart, _problem);

            var search = new Grid();
            search.Children.Add(_search);
            search.Children.Add(_clearSearch);
            _rows = NotePanel();
            _list = new ScrollViewer { Content = _rows, MaxHeight = 320 };
            _pickerPanel = NotePanel(_goUnder, search, _pageProblem, _list, _listRing, _listText, _readAgain);

            _dialog = new ContentDialog
            {
                XamlRoot = window.WindowRoot.XamlRoot,
                Content = NotePanel(_setupPanel, _pickerPanel),
                CloseButtonText = Words.Cancel,
            };

            _signInButton.Click += (_, _) => Run(SignInAsync);
            _tryAgain.Click += (_, _) => Run(TryAgainAsync);
            _openAgain.Click += (_, _) => Run(OpenBrowserAgainAsync);
            _cancelSignIn.Click += (_, _) => Run(CancelSignInAsync);
            _anotherWorkspace.Click += (_, _) => Run(UseAnotherWorkspaceAsync);
            _signOut.Click += (_, _) => Run(SignOutAsync);
            _choosePage.Click += (_, _) => ShowPicker();
            _readAgain.Click += (_, _) => Run(() => ReadPagesAsync(afterTyping: false));
            _clearSearch.Click += (_, _) =>
            {
                _search.Text = string.Empty;
                _search.Focus(FocusState.Programmatic);
            };
            _search.TextChanged += (_, _) =>
            {
                _clearSearch.Visibility = Shown(_search.Text.Length > 0);
                var words = _search.Text.Trim();
                if (_picking && !_making && words != _query)
                {
                    _query = words;
                    // What was said about the last pick is not about this search.
                    _pageProblem.Visibility = Visibility.Collapsed;
                    Run(() => ReadPagesAsync(afterTyping: true));
                }
            };
            foreach (var box in new[] { _summary, _ownNotes, _transcript })
            {
                box.Checked += (_, _) => Draw();
                box.Unchecked += (_, _) => Draw();
            }

            // Cancel and Escape on the page list go back to the setup.
            _dialog.Closing += (_, args) =>
            {
                if (_picking && args.Result == ContentDialogResult.None && !_window._shuttingDownProductWindows &&
                    !(_pageOnly && !_making))
                {
                    args.Cancel = true;
                    if (!_making)
                    {
                        ClosePicker();
                    }
                }
            };

            Take(account);
        }

        public NotionPage? Page { get; private set; }

        /// <summary>The page chosen in this dialog. Null: none was.</summary>
        public NotionPage? Picked { get; private set; }

        public bool IsSignedIn => _signedIn;

        public NoteParts Parts =>
            new(_summary.IsChecked == true, _ownNotes.IsChecked == true, _transcript.IsChecked == true);

        /// <summary>Something was signed in, signed out or turned off while the dialog was open.</summary>
        public bool Changed { get; private set; }

        public async Task<ContentDialogResult?> AskAsync(NotionSetupStart start)
        {
            Draw();
            // Only once the dialog is up: a browser must not open for a dialog that could not show.
            _dialog.Opened += (_, _) =>
            {
                // For a first setup the browser opens at once, but not over a sign-in that only cannot be read now.
                if (start == NotionSetupStart.SignIn || (_account == NotionAccountRow.SignedOut && !_isOn))
                {
                    Run(SignInAsync);
                }
                else if (start == NotionSetupStart.ChoosePage && _signedIn)
                {
                    ShowPicker();
                }
            };
            var answer = await _window.TryShowContentDialogAsync(_dialog).ConfigureAwait(true);

            // A wait for the browser ends with the dialog.
            _closed = true;
            _question++;
            _signIn?.Cancel();
            return answer;
        }

        public void Dispose() => _signIn?.Cancel();

        private void Run(Func<Task> press) =>
            _ = _window.RunNoteClickAsync(press, MeetingNoteAppsText.ChoiceNotSaved);

        private void Take(NotionAccount account)
        {
            _signedIn = account.SignedIn;
            _workspace = account.WorkspaceName;
            _workspaceId = account.WorkspaceId;
            _account = account.SignedIn ? NotionAccountRow.Ready
                : account.Unreadable ? NotionAccountRow.Unreadable
                : NotionAccountRow.SignedOut;
            if (!_signedIn)
            {
                return;
            }

            // A page is in one workspace only.
            if (Page is not null && _pageWorkspaceId != _workspaceId)
            {
                Page = null;
            }

            if (Page is null && _isOn && _saved is not null && _saved.WorkspaceId == _workspaceId)
            {
                Page = new NotionPage(_saved.PageId, _saved.PageName, Under: null);
                _pageWorkspaceId = _workspaceId;
            }
        }

        private async Task ReadAccountAsync()
        {
            var account = await _notion.GetAccountAsync().ConfigureAwait(true);
            // A sign-in that started meanwhile is what counts now.
            if (_signIn is null && !_closed)
            {
                Take(account);
                Draw();
            }
        }

        // A sign-in that could not be read is read again first, and the browser opens only when there is none.
        private async Task TryAgainAsync()
        {
            if (_account == NotionAccountRow.Unreadable)
            {
                await ReadAccountAsync().ConfigureAwait(true);
                if (_closed || _account != NotionAccountRow.SignedOut)
                {
                    return;
                }
            }

            await SignInAsync().ConfigureAwait(true);
        }

        private async Task SignInAsync()
        {
            if (_signIn is not null)
            {
                return;
            }

            using var signIn = new CancellationTokenSource();
            _signIn = signIn;
            _signInAddress = null;
            _signOutUnconfirmed = false;
            _account = NotionAccountRow.Waiting;
            Draw();

            // The browser has come back. Notion calls this on a background thread.
            void Answered() => _window.DispatcherQueue.TryEnqueue(() =>
            {
                if (_signIn == signIn && !_closed)
                {
                    _account = NotionAccountRow.Finishing;
                    Draw();
                }
            });

            NotionSignInOutcome outcome;
            try
            {
                outcome = await _notion.SignInAsync(OpenBrowserAsync, Answered, signIn.Token).ConfigureAwait(true);
            }
            catch (Exception)
            {
                outcome = NotionSignInOutcome.NotFinished;
            }

            // Given up with the button: the dialog has moved on.
            if (_signIn != signIn)
            {
                return;
            }

            _signIn = null;
            if (_closed)
            {
                return;
            }

            if (outcome != NotionSignInOutcome.Done)
            {
                _account = outcome switch
                {
                    NotionSignInOutcome.Denied => NotionAccountRow.Denied,
                    NotionSignInOutcome.NotAllowed => NotionAccountRow.NotAllowed,
                    _ => NotionAccountRow.NotFinished,
                };
                Draw();
                return;
            }

            Changed = true;
            _account = NotionAccountRow.Finishing;
            Draw();
            await ReadAccountAsync().ConfigureAwait(true);
            if (!_closed && Page is null && _signedIn)
            {
                ShowPicker();
            }
        }

        // The address is kept to open it again, and never written down.
        private Task OpenBrowserAsync(Uri address)
        {
            _signInAddress = address;
            return DesktopWebLink.OpenAsync(address);
        }

        private Task OpenBrowserAgainAsync() =>
            _signInAddress is { } address ? DesktopWebLink.OpenAsync(address) : Task.CompletedTask;

        private async Task CancelSignInAsync()
        {
            if (_signIn is not { } signIn)
            {
                return;
            }

            _signIn = null;
            await signIn.CancelAsync().ConfigureAwait(true);
            await ReadAccountAsync().ConfigureAwait(true);
        }

        private async Task SignOutAsync()
        {
            if (_signIn is not null || _signingOut)
            {
                return;
            }

            // Turned off first, so that nothing waits for a sign-in that the person ended.
            if (_isOn)
            {
                if (!_notion.TurnOffNotion())
                {
                    SetLiveRegion(_problem, MeetingNoteAppsText.ChoiceNotSaved, Visibility.Visible);
                    return;
                }

                _isOn = false;
                Changed = true;
            }

            await EndSignInAsync().ConfigureAwait(true);
            await ReadAccountAsync().ConfigureAwait(true);
        }

        private async Task UseAnotherWorkspaceAsync()
        {
            if (_signIn is not null || _signingOut)
            {
                return;
            }

            // The page belongs to the old workspace, so another one must be chosen.
            Page = null;
            await EndSignInAsync().ConfigureAwait(true);
            if (!_closed)
            {
                await SignInAsync().ConfigureAwait(true);
            }
        }

        private async Task EndSignInAsync()
        {
            _signingOut = true;
            Changed = true;
            Draw();
            try
            {
                _signOutUnconfirmed = !await _notion.SignOutAsync().ConfigureAwait(true);
            }
            finally
            {
                _signingOut = false;
                Draw();
            }
        }

        private void ShowPicker()
        {
            _picking = true;
            _found = null;
            _query = string.Empty;
            _search.Text = string.Empty;
            _clearSearch.Visibility = Visibility.Collapsed;
            _pageProblem.Visibility = Visibility.Collapsed;
            FillList();
            Run(() => ReadPagesAsync(afterTyping: false));
            _window.DispatcherQueue.TryEnqueue(() => _search.Focus(FocusState.Programmatic));
        }

        private void ClosePicker()
        {
            _picking = false;
            _question++;
            if (_pageOnly)
            {
                _dialog.Hide();
                return;
            }

            Draw();
            _window.DispatcherQueue.TryEnqueue(() => _choosePage.Focus(FocusState.Programmatic));
        }

        // The answer to an older question is dropped.
        private async Task ReadPagesAsync(bool afterTyping)
        {
            var question = ++_question;
            _reading = true;
            Draw();
            if (afterTyping)
            {
                await Task.Delay(TypingPause).ConfigureAwait(true);
            }

            if (question != _question)
            {
                return;
            }

            IReadOnlyList<NotionPage>? pages;
            try
            {
                pages = (await _notion.ListPagesAsync(_query.Length == 0 ? null : _query).ConfigureAwait(true)).Pages;
            }
            catch (Exception)
            {
                pages = null;
            }

            if (question != _question || !_picking)
            {
                return;
            }

            _reading = false;
            // The page that gets the notes now is no place for another one.
            _found = pages?.Where(page => page.Id != Page?.Id && page.Id != _saved?.PageId).ToArray();
            FillList();
            Draw();

            // The sign-in may be over, and then there is no list to try again.
            if (pages is null)
            {
                await ReadAccountAsync().ConfigureAwait(true);
                if (!_signedIn && _picking)
                {
                    ClosePicker();
                }
            }
        }

        private void FillList()
        {
            _rowGone |= Focused() is Button onRow && _rows.Children.Contains(onRow);
            _rows.Children.Clear();
            foreach (var page in _found ?? [])
            {
                var title = Words.PageTitle(page.Title);
                var line = _readOnly.Contains(page.Id) ? Words.ReadOnlyPage : Words.PageLine(page);
                var row = new Button
                {
                    Content = NotePanel(
                        NoteText(title, "BrandRowLabelStyle"), NoteText(line, "BrandHelperStyle")),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"],
                    Tag = page.Id,
                    IsEnabled = !_readOnly.Contains(page.Id),
                };
                AutomationProperties.SetName(row, $"{title}. {line}");
                row.Click += (_, _) => Run(() => ChooseAsync(page));
                _rows.Children.Add(row);
            }
        }

        // Our page is made under the chosen one. Only then Notion tells whether the person may write there.
        private async Task ChooseAsync(NotionPage under)
        {
            if (!_picking || _making)
            {
                return;
            }

            var wasReading = _reading;
            _question++;
            _reading = false;
            _making = true;
            _pageProblem.Visibility = Visibility.Collapsed;
            Draw();
            NotionPageMade made;
            try
            {
                made = await _notion.UsePageAsync(under).ConfigureAwait(true);
            }
            catch (Exception)
            {
                made = new(null, NoteSendReason.Unsure);
            }

            _making = false;
            if (_closed)
            {
                return;
            }

            if (made.Page is { } page)
            {
                Page = Picked = page with { Under = page.Under ?? under.Title };
                _pageWorkspaceId = _workspaceId;
                ClosePicker();
                return;
            }

            if (made.Reason == NoteSendReason.PlaceReadOnly)
            {
                _readOnly.Add(under.Id);
                FillList();
            }

            SetLiveRegion(_pageProblem, Words.PageProblem(made.Reason, under.Title), Visibility.Visible);
            Draw();

            // The sign-in may be over or in another workspace.
            if (made.Reason is NoteSendReason.SignedOut or NoteSendReason.SignInUnreadable or NoteSendReason.OtherWorkspace)
            {
                await ReadAccountAsync().ConfigureAwait(true);
            }

            // A page that is gone leaves the list.
            if (_picking && (wasReading || made.Reason == NoteSendReason.FolderMissing))
            {
                await ReadPagesAsync(afterTyping: false).ConfigureAwait(true);
            }
        }

        private void Draw()
        {
            var held = Focused();
            var parts = Parts;
            _dialog.Title = _picking ? Words.PickerTitle : _isOn ? Words.ChangeTitle : Words.SetUpTitle;
            _dialog.PrimaryButtonText = _picking ? string.Empty : _isOn ? Words.Save : Words.TurnOn;
            _dialog.SecondaryButtonText = !_picking && _isOn ? Words.TurnOff : string.Empty;
            _dialog.DefaultButton = _picking ? ContentDialogButton.None : ContentDialogButton.Primary;
            // Only Turn on needs a sign-in. When the app is on, the parts can be changed without one.
            _dialog.IsPrimaryButtonEnabled = Page is not null && parts.Any && (_isOn || _signedIn);
            _setupPanel.Visibility = Shown(!_picking);
            _pickerPanel.Visibility = Shown(_picking);

            _workspaceName.Text = Words.Workspace(_workspace);
            _workspaceName.Visibility = _ready.Visibility = Shown(_account == NotionAccountRow.Ready);
            _accountRing.IsActive = _account is NotionAccountRow.Waiting or NotionAccountRow.Finishing;
            _accountRing.Visibility = Shown(_accountRing.IsActive);
            var accountText = _account switch
            {
                NotionAccountRow.Waiting => Words.Waiting,
                NotionAccountRow.Finishing => Words.Finishing,
                NotionAccountRow.Denied => Words.Denied,
                NotionAccountRow.NotFinished => Words.NotFinished,
                NotionAccountRow.NotAllowed => Words.AdminMustAllow,
                NotionAccountRow.Unreadable => Words.SignInUnreadable,
                NotionAccountRow.Ready => Words.YourWorkspace,
                _ => Words.SignedOut,
            };
            if (_accountText.Text != accountText)
            {
                SetLiveRegion(_accountText, accountText, Visibility.Visible);
            }

            SetLiveRegion(_browserSteps, Words.BrowserSteps, Shown(_account == NotionAccountRow.Waiting));
            _signInButton.Visibility = Shown(_account == NotionAccountRow.SignedOut);
            _tryAgain.Visibility = Shown(
                _account is NotionAccountRow.Denied or NotionAccountRow.NotFinished or NotionAccountRow.NotAllowed or NotionAccountRow.Unreadable);
            _openAgain.Visibility = _cancelSignIn.Visibility = Shown(_account == NotionAccountRow.Waiting);
            _anotherWorkspace.Visibility = _signOut.Visibility = Shown(_account == NotionAccountRow.Ready);
            _anotherWorkspace.IsEnabled = _signOut.IsEnabled = !_signingOut;
            _signOutLine.Visibility = Shown(_signOutUnconfirmed);

            _pageName.Text = Page is null ? Words.NoPage : Words.PageTitle(Page.Title);
            _pageLine.Text = Page is null ? string.Empty : Words.PageLine(Page);
            _pageLine.Visibility = Shown(Page is not null);
            _choosePage.Content = Page is null ? Words.ChooseAPage : Words.ChangePage;
            _choosePage.IsEnabled = _signedIn && _account == NotionAccountRow.Ready && !_signingOut;
            _noPart.Visibility = Shown(!parts.Any);

            _goUnder.Text = Words.GoUnder(_workspace);
            _search.IsEnabled = _clearSearch.IsEnabled = !_making;
            _rows.IsHitTestVisible = !_making;
            foreach (var row in _rows.Children.OfType<Button>())
            {
                row.IsEnabled = !_making && !_readOnly.Contains((string)row.Tag);
            }

            _list.Visibility = Shown(_found is { Length: > 0 });
            _listRing.IsActive = _reading || _making;
            _listRing.Visibility = Shown(_listRing.IsActive);
            var listText = _reading ? Words.Looking
                : _making ? string.Empty
                : _found is null ? Words.PagesUnreadable
                : _found.Length == 0 ? Words.NothingFound
                : string.Empty;
            if (_listText.Text != listText)
            {
                SetLiveRegion(_listText, listText, Shown(listText.Length > 0));
            }

            _readAgain.Visibility = Shown(!_reading && !_making && _found is null);
            KeepKeyboard(held);
        }

        // One place for every state: what the keyboard was on may be hidden or switched off by the change.
        // What the person moved to and is still there is left alone.
        private void KeepKeyboard(DependencyObject? held)
        {
            var lost = _rowGone || held is not null &&
                (!CanHold(held) || (_parked && held is Button { Name: CloseButtonName }));
            _rowGone = false;
            if (!lost)
            {
                _parked &= held is Button { Name: CloseButtonName };
                return;
            }

            // After the layout, as a control that was just shown cannot take the keyboard yet.
            _window.DispatcherQueue.TryEnqueue(() =>
            {
                if (_closed)
                {
                    return;
                }

                var step = NotionSetupFocus.Next(_account, _picking, _signingOut, _making);
                Control? next = step switch
                {
                    NotionSetupStep.SignIn => _signInButton,
                    NotionSetupStep.TryAgain => _tryAgain,
                    NotionSetupStep.OpenBrowserAgain => _openAgain,
                    NotionSetupStep.ChoosePage => _choosePage,
                    NotionSetupStep.SearchPages => _search,
                    _ => Find(_dialog, CloseButtonName),
                };
                _parked = step == NotionSetupStep.Close;
                next?.Focus(FocusState.Programmatic);
                // In a small window, lines above can go (after a sign-out) and leave this control scrolled out of sight.
                next?.StartBringIntoView();
            });
        }

        private DependencyObject? Focused() =>
            _dialog.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as DependencyObject : null;

        // Outside the dialog counts as fine: it is not ours to move.
        private bool CanHold(DependencyObject element)
        {
            var usable = element is not Control { IsEnabled: false };
            for (var at = element; at is not null; at = VisualTreeHelper.GetParent(at))
            {
                if (at == _dialog)
                {
                    return usable;
                }

                usable &= at is not UIElement { Visibility: Visibility.Collapsed };
            }

            return true;
        }

        private static Control? Find(DependencyObject parent, string name)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is Control control && control.Name == name)
                {
                    return control;
                }

                if (Find(child, name) is { } found)
                {
                    return found;
                }
            }

            return null;
        }

        private static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

        private static Button QuietButton(string label) => new()
        {
            Content = label,
            Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"],
        };

        private static ProgressRing Ring() => new()
        {
            Width = 16,
            Height = 16,
            IsActive = false,
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
    }
}
