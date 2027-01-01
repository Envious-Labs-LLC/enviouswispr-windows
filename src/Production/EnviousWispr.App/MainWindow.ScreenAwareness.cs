using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace EnviousWispr.App;

/// <summary>"Use what’s on screen": its row in Settings, and the apps it must leave alone.</summary>
public sealed partial class MainWindow
{
    private void UpdateScreenAwarenessRow(bool pasteEnabled)
    {
        if (ScreenAwarenessToggle is null)
        {
            return;
        }

        var polishOn = _settings.Preferences.Polish.Provider != PolishProvider.None;
        var usable = pasteEnabled && polishOn;
        ScreenAwarenessToggle.IsEnabled = usable;
        ScreenAwarenessDescriptionText.Visibility = usable ? Visibility.Visible : Visibility.Collapsed;
        ScreenAwarenessPausedText.Visibility = pasteEnabled ? Visibility.Collapsed : Visibility.Visible;
        ScreenAwarenessNeedsPolishText.Visibility =
            pasteEnabled && !polishOn ? Visibility.Visible : Visibility.Collapsed;
        ScreenSkippedAppsPanel.Visibility =
            usable && ScreenAwarenessToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowScreenSkippedApps(IReadOnlyList<string> apps)
    {
        if (ScreenSkippedAppsList is null)
        {
            return;
        }

        ScreenSkippedAppsList.Children.Clear();
        foreach (var app in apps)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock
            {
                Text = app,
                Style = (Style)Application.Current.Resources["BrandBodyStyle"],
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var remove = new Button
            {
                Content = Loc.T("Remove"),
                Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"],
            };
            AutomationProperties.SetName(remove, Loc.Format("Remove {0} from Apps to skip", app));
            remove.Click += (_, _) => _ = SaveScreenSkippedAppAsync(app, skip: false);
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);
            ScreenSkippedAppsList.Children.Add(row);
        }
    }

    private async Task AddScreenSkippedAppAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".exe");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        if (await picker.PickSingleFileAsync() is { } file)
        {
            await SaveScreenSkippedAppAsync(Path.GetFileNameWithoutExtension(file.Name), skip: true)
                .ConfigureAwait(true);
        }
    }

    private async Task SaveScreenSkippedAppAsync(string processName, bool skip)
    {
        var result = await _session.Settings.SaveScreenSkippedAppAsync(processName, skip).ConfigureAwait(true);
        if (!result.Saved)
        {
            ShowSettingsRefusal(result.Refusal!.Value);
            return;
        }

        PublishSettings();
        ShowScreenSkippedApps(_settings.Preferences.ScreenSkippedApps ?? []);
    }
}
