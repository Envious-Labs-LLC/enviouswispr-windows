using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using EnviousWispr.App.Controls;
using EnviousWispr.App.Pages;
using EnviousWispr.Audio;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Meetings;
using EnviousWispr.Services.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace EnviousWispr.App;

/// <summary>The Call Apps tab: a switch for each call app, and the apps a person added.</summary>
public sealed partial class MainWindow
{
    private const int CallAppPicturePixels = 64;

    // The rows on screen, so a refresh that changes nothing does not take the focus from a switch or a Remove button.
    private (MeetingsPageView View, string Rows, Dictionary<string, ToggleSwitch> Switches)? _shownCallApps;

    // Each picture is read once for as long as the app runs.
    private readonly Dictionary<string, Task<byte[]?>> _callAppPictures = new(StringComparer.OrdinalIgnoreCase);

    private void ShowCallApps(MeetingsPageView view, MeetingPreferences preferences)
    {
        var added = preferences.EffectiveAddedCallApps;
        var rows = string.Join('\n', added.Select(app => app.Identity));
        if (_shownCallApps is not { } shown || !ReferenceEquals(shown.View, view) || shown.Rows != rows)
        {
            var switches = new Dictionary<string, ToggleSwitch>(StringComparer.OrdinalIgnoreCase);
            view.CallAppSwitchList.Children.Clear();
            foreach (var (id, appName) in CallAppCatalog.Switches)
            {
                var isBrowser = id == CallAppCatalog.BrowserSwitch;
                var name = isBrowser ? Loc.T("Meetings in a browser") : appName;
                AddCallAppRow(
                    view, switches, id, name, CallAppLabel(name), isBrowser ? BrowserCallsHelp() : null,
                    isBrowser ? "\uE774" : "\uE714",
                    () => WindowsAppIcon.ForCallApp(id, CallAppPicturePixels),
                    (saved, isOn) => saved with
                    {
                        CallAppsOff = [.. saved.EffectiveCallAppsOff.Where(other => other != id), .. isOn ? [] : new[] { id }],
                    });
            }

            foreach (var app in added)
            {
                var remove = new Button
                {
                    Content = Loc.T("Remove"),
                    Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"],
                    VerticalAlignment = VerticalAlignment.Center,
                };
                AutomationProperties.SetName(remove, Loc.Format("Remove {0}", SpokenName(app, added)));
                remove.Click += (_, _) => _ = SaveAddedCallAppAsync(app, add: false);
                AddCallAppRow(
                    view, switches, app.Identity, SpokenName(app, added), CallAppName(app, added), remove, "\uE714",
                    () => WindowsAppIcon.ForAddedApp(app, CallAppPicturePixels),
                    (saved, isOn) => saved with
                    {
                        AddedCallApps =
                        [
                            .. saved.EffectiveAddedCallApps.Select(other =>
                                string.Equals(other.Identity, app.Identity, StringComparison.OrdinalIgnoreCase)
                                    ? other with { IsOff = !isOn }
                                    : other),
                        ],
                    });
            }

            _shownCallApps = shown = (view, rows, switches);
        }

        var isPaused = preferences.CallDetectionMode == MeetingCallDetectionMode.Off;
        view.CallAppsPausedPanel.Visibility = isPaused ? Visibility.Visible : Visibility.Collapsed;
        var off = preferences.EffectiveCallAppsOff.Concat(added.Where(app => app.IsOff).Select(app => app.Identity))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var previousUpdating = _isUpdatingMeetingControls;
        _isUpdatingMeetingControls = true;
        try
        {
            foreach (var (id, toggle) in shown.Switches)
            {
                toggle.IsOn = !off.Contains(id);
                toggle.IsEnabled = !isPaused;
            }
        }
        finally
        {
            _isUpdatingMeetingControls = previousUpdating;
        }
    }

    private void AddCallAppRow(
        MeetingsPageView view,
        Dictionary<string, ToggleSwitch> switches,
        string id,
        string spoken,
        FrameworkElement label,
        FrameworkElement? beside,
        string glyph,
        Func<byte[]?> readPicture,
        Func<MeetingPreferences, bool, MeetingPreferences> change)
    {
        var resources = Application.Current.Resources;
        var row = new SettingRow
        {
            Background = ThemeResourceLookup.Resolve<Brush>(view, "BrandHitTestBrush"),
            ColumnSpacing = 12,
            IsDoubleTapEnabled = false,
            MinHeight = 40,
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Tapped += SettingRow_Tapped;

        var picture = new ContentControl
        {
            ContentTemplate = (DataTemplate)view.Resources["CallAppGlyphTemplate"],
            Content = glyph,
            IsTabStop = false,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAccessibilityView(picture, AccessibilityView.Raw);
        row.Children.Add(picture);
        _ = ShowCallAppPictureAsync(picture, id, readPicture);

        var words = new Grid { ColumnSpacing = 4, VerticalAlignment = VerticalAlignment.Center };
        // A help button sits by the name; Remove sits at the far side, by the switch.
        words.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        words.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        words.Children.Add(label);
        if (beside is not null)
        {
            Grid.SetColumn(beside, 1);
            words.Children.Add(beside);
            if (beside is Button { Flyout: not null })
            {
                words.HorizontalAlignment = HorizontalAlignment.Left;
            }
        }

        Grid.SetColumn(words, 1);
        row.Children.Add(words);

        var toggle = new ToggleSwitch
        {
            Style = (Style)resources["BrandToggleSwitchStyle"],
            OnContent = string.Empty,
            OffContent = string.Empty,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(toggle, spoken);
        AutomationProperties.SetAutomationId(toggle, $"CallAppSwitch.{id}");
        toggle.Toggled += async (_, _) =>
        {
            if (_isUpdatingMeetingControls || _meetingHost is null || _shuttingDownProductWindows)
            {
                return;
            }

            var isOn = toggle.IsOn;
            await _meetingHost.SaveMeetingPreferencesAsync(saved => change(saved, isOn)).ConfigureAwait(true);
        };
        Grid.SetColumn(toggle, 2);
        row.Children.Add(toggle);
        switches[id] = toggle;

        if (view.CallAppSwitchList.Children.Count > 0)
        {
            view.CallAppSwitchList.Children.Add(new ContentControl
            {
                ContentTemplate = (DataTemplate)view.Resources["CallAppDividerTemplate"],
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                IsTabStop = false,
            });
        }

        view.CallAppSwitchList.Children.Add(row);
    }

    // The app's own picture takes the place of the drawn one when Windows has it.
    private async Task ShowCallAppPictureAsync(ContentControl place, string id, Func<byte[]?> read)
    {
        if (!_callAppPictures.TryGetValue(id, out var reading))
        {
            _callAppPictures[id] = reading = Task.Run(read);
        }

        byte[]? pixels;
        try
        {
            pixels = await reading.ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is COMException or InvalidCastException)
        {
            return;
        }

        if (pixels is null || _shuttingDownProductWindows)
        {
            return;
        }

        var bitmap = new WriteableBitmap(CallAppPicturePixels, CallAppPicturePixels);
        pixels.CopyTo(0, bitmap.PixelBuffer, 0, pixels.Length);
        place.ContentTemplate = null;
        place.Content = new Image { Source = bitmap, Width = 28, Height = 28 };
    }

    private static TextBlock CallAppLabel(string name)
    {
        var label = new TextBlock
        {
            Text = name,
            Style = (Style)Application.Current.Resources["BrandRowLabelStyle"],
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        // The switch carries the name for a screen reader.
        AutomationProperties.SetAccessibilityView(label, AccessibilityView.Raw);
        return label;
    }

    private static Button BrowserCallsHelp()
    {
        var resources = Application.Current.Resources;
        var help = new Button
        {
            Style = (Style)resources["BrandHelpButtonStyle"],
            Content = new FontIcon { Glyph = "\uE9CE", FontSize = (double)resources["BrandHelpGlyphSize"] },
            Flyout = new Flyout
            {
                FlyoutPresenterStyle = (Style)resources["BrandHelpFlyoutPresenterStyle"],
                Content = new TextBlock
                {
                    Text = Loc.T("Google Meet, Google Voice, Dialpad, HubSpot, Outreach, Aircall, and web calling tabs in Chrome, Edge, Brave, Firefox, Arc, and Vivaldi."),
                    Style = (Style)resources["BrandBodyStyle"],
                    MaxWidth = (double)resources["BrandHelpFlyoutMaxWidth"],
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        };
        AutomationProperties.SetName(help, Loc.T("About Meetings in a browser"));
        ToolTipService.SetToolTip(help, Loc.T("What is this?"));
        return help;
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
        AutomationProperties.SetLiveSetting(refusal, AutomationLiveSetting.Polite);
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
            ShowCallApps(view, _meetingHost.GetRuntimeSnapshot().Preferences);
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
