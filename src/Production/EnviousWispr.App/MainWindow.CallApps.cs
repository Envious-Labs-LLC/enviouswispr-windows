using EnviousWispr.App.Pages;
using EnviousWispr.Audio;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Services.Meetings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>The call apps a person added: their rows on the Call Apps tab and the list they are picked from.</summary>
public sealed partial class MainWindow
{
    // The rows on screen, so a refresh that changes nothing does not take the focus from a Remove button.
    private (MeetingsPageView View, string Rows)? _shownCallApps;

    private void ShowAddedCallApps(MeetingsPageView view, IReadOnlyList<AddedCallApp> apps)
    {
        var rows = string.Join('\n', apps.Select(app => app.Identity));
        if (_shownCallApps is { } shown && ReferenceEquals(shown.View, view) && shown.Rows == rows)
        {
            return;
        }

        _shownCallApps = (view, rows);
        view.AddedCallAppsEmptyText.Visibility = apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        view.AddedCallAppsList.Children.Clear();
        foreach (var app in apps)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(CallAppName(app, apps));
            var remove = new Button
            {
                Content = Loc.T("Remove"),
                Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"],
            };
            AutomationProperties.SetName(remove, Loc.Format("Remove {0}", SpokenName(app, apps)));
            remove.Click += (_, _) => _ = SaveAddedCallAppAsync(app, add: false);
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);
            view.AddedCallAppsList.Children.Add(row);
        }
    }

    // The window's own copy of the settings is not updated by a meeting setting; the meeting host's is.
    private IReadOnlyList<AddedCallApp> SavedCallApps() =>
        _meetingHost?.GetRuntimeSnapshot().Preferences.EffectiveAddedCallApps ?? [];

    // Two programs with one name are told apart by where they are, on screen and to a screen reader.
    private static string Where(AddedCallApp app) =>
        app.Folder is { } folder ? $"{folder}\\{app.FileName}" : app.FileName;

    private static bool SharesItsName(AddedCallApp app, IReadOnlyList<AddedCallApp> all) =>
        all.Count(other => string.Equals(other.Name, app.Name, StringComparison.OrdinalIgnoreCase)) > 1;

    private static string SpokenName(AddedCallApp app, IReadOnlyList<AddedCallApp> all) =>
        SharesItsName(app, all) ? $"{app.Name}, {Where(app)}" : app.Name;

    private static StackPanel CallAppName(AddedCallApp app, IReadOnlyList<AddedCallApp> all)
    {
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = app.Name,
            Style = (Style)Application.Current.Resources["BrandBodyStyle"],
            TextWrapping = TextWrapping.Wrap,
        });
        if (SharesItsName(app, all))
        {
            text.Children.Add(new TextBlock
            {
                Text = Where(app),
                Style = (Style)Application.Current.Resources["BrandHelperStyle"],
                TextWrapping = TextWrapping.Wrap,
            });
        }

        return text;
    }

    internal async void AddCallAppButton_Click(object sender, RoutedEventArgs e)
    {
        if (_meetingHost is null || _shuttingDownProductWindows)
        {
            return;
        }

        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, Height = 280 };
        AutomationProperties.SetName(list, Loc.T("Add a call app"));
        var refusal = new TextBlock
        {
            Style = (Style)Application.Current.Resources["BrandHelperStyle"],
            TextWrapping = TextWrapping.Wrap,
        };
        AutomationProperties.SetLiveSetting(refusal, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var lookAgain = new Button
        {
            Content = Loc.T("Look again"),
            Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"],
        };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock
        {
            Text = Loc.T("Open the app first. If you are not sure which one it is, start a call in it and choose the one using your microphone."),
            Style = (Style)Application.Current.Resources["BrandBodyStyle"],
            TextWrapping = TextWrapping.Wrap,
        });
        content.Children.Add(list);
        content.Children.Add(refusal);
        content.Children.Add(lookAgain);
        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot,
            Title = Loc.T("Add a call app"),
            Content = content,
            PrimaryButtonText = Loc.T("Add"),
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        CallAppCandidate? Chosen() => (list.SelectedItem as CallAppRow)?.Candidate;
        list.SelectionChanged += (_, _) =>
        {
            var chosen = Chosen();
            refusal.Text = chosen?.Refusal is { } reason ? RefusalText(reason) : string.Empty;
            dialog.IsPrimaryButtonEnabled = chosen is { Refusal: null };
        };
        async Task FillAsync()
        {
            lookAgain.IsEnabled = false;
            list.Items.Clear();
            refusal.Text = string.Empty;
            var filled = false;
            try
            {
                var candidates = await ListCallAppCandidatesAsync(SavedCallApps()).ConfigureAwait(true);
                var names = candidates.Select(candidate => candidate.App).ToList();
                foreach (var candidate in candidates)
                {
                    var row = new Grid { ColumnSpacing = 12 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.Children.Add(CallAppName(candidate.App, names));
                    var spoken = SpokenName(candidate.App, names);
                    if (candidate.UsesMicrophone)
                    {
                        var tag = new TextBlock
                        {
                            Text = Loc.T("Using your microphone"),
                            Style = (Style)Application.Current.Resources["BrandHelperStyle"],
                            VerticalAlignment = VerticalAlignment.Center,
                        };
                        Grid.SetColumn(tag, 1);
                        row.Children.Add(tag);
                        spoken = $"{spoken}, {tag.Text}";
                    }

                    var item = new CallAppRow(candidate, spoken)
                    {
                        Content = row,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    };
                    AutomationProperties.SetName(item, spoken);
                    list.Items.Add(item);
                }

                filled = true;
            }
            finally
            {
                // Whatever went wrong, the person can try again and is told so.
                lookAgain.IsEnabled = true;
                if (!filled)
                {
                    refusal.Text = Loc.T("EnviousWispr could not list your apps. Try Look again.");
                }
            }
        }

        lookAgain.Click += (_, _) => _ = FillAsync();
        _ = FillAsync();
        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) == ContentDialogResult.Primary &&
            !_shuttingDownProductWindows &&
            Chosen() is { Refusal: null } picked)
        {
            await SaveAddedCallAppAsync(picked.App, add: true).ConfigureAwait(true);
        }
    }

    private sealed partial class CallAppRow(CallAppCandidate candidate, string spoken) : ListViewItem
    {
        public CallAppCandidate Candidate { get; } = candidate;

        public override string ToString() => spoken;
    }

    // Reading every program with a window takes a moment, so it is done off the window's thread.
    private static Task<IReadOnlyList<CallAppCandidate>> ListCallAppCandidatesAsync(IReadOnlyList<AddedCallApp> added) =>
        Task.Run(async () =>
        {
            var onMicrophone = await new WindowsCaptureAudioSessionWatcher()
                .GetActiveCaptureProcessesAsync().ConfigureAwait(false);
            return AddedCallApp.Candidates(
                onMicrophone,
                WindowsProgramReader.ProgramsWithWindows(),
                new WindowsProgramReader(),
                added,
                WindowsProgramReader.RegisteredBrowsers(),
                WindowsProgramReader.WindowsFolder);
        });

    private async Task SaveAddedCallAppAsync(AddedCallApp app, bool add)
    {
        if (_meetingHost is null)
        {
            return;
        }

        await _meetingHost.SaveMeetingPreferencesAsync(preferences =>
        {
            var apps = preferences.EffectiveAddedCallApps
                .Where(other => !string.Equals(other.Identity, app.Identity, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (add && apps.Count < AddedCallApp.MaximumCount)
            {
                apps.Add(app);
            }

            return preferences with { AddedCallApps = apps };
        }).ConfigureAwait(true);
        if (_meetingsPageView is { } view && !_shuttingDownProductWindows)
        {
            ShowAddedCallApps(view, SavedCallApps());
        }
    }

    // The list never offers this app or a shared part of Windows, so those two need no sentence.
    private static string RefusalText(AddCallAppRefusal reason) => reason switch
    {
        AddCallAppRefusal.Browser => Loc.T("Calls in a browser are found by the website, so a browser is not added."),
        AddCallAppRefusal.AlreadyThere => Loc.T("That app is already in the list."),
        _ => Loc.T("Windows does not let EnviousWispr see which program this is."),
    };
}
