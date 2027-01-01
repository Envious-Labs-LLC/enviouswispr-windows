using EnviousWispr.App.Controls;
using EnviousWispr.App.Services;
using EnviousWispr.Core.Localization;
using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App.Pages;

/// <summary>The pop-up for a run that did not end well (#924): what happened and what to do next.</summary>
internal static class TranscribeFileProblemDialog
{
    /// <param name="file">The file it is about, shown under the sentence, or null.</param>
    /// <param name="player">Given when listening to the file helps, as when no speech was found.</param>
    /// <param name="show">Shows the dialog; the window allows one at a time.</param>
    /// <returns>What the person picked, or null when they closed it.</returns>
    public static async Task<TranscribeFileProblemAction?> ShowAsync(
        XamlRoot root,
        ElementTheme theme,
        TranscribeFileProblem problem,
        TranscribeFileFacts? file,
        IFilePlayer? player,
        Func<ContentDialog, Task<ContentDialogResult>> show)
    {
        ArgumentNullException.ThrowIfNull(problem);
        ArgumentNullException.ThrowIfNull(show);

        var content = new StackPanel { Spacing = 12 };
        var icon = new FontIcon { Glyph = problem.IsWarning ? "\uE7BA" : "\uE946", FontSize = 20 };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        content.Children.Add(new Border
        {
            Style = (Style)Application.Current.Resources[problem.IsWarning ? "BrandWarningChipStyle" : "BrandAccentChipStyle"],
            Width = 48,
            Height = 48,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(12),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = icon,
        });
        content.Children.Add(Words(problem.Sentence, "BrandBodyStyle"));

        Button? play = null;
        if (file is not null)
        {
            var line = new Grid { ColumnSpacing = 12 };
            line.ColumnDefinitions.Add(new ColumnDefinition());
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var words = new StackPanel();
            words.Children.Add(Words(file.Name, "BrandRowLabelStyle"));
            words.Children.Add(Words(file.ShortDetail, "BrandHelperStyle"));
            line.Children.Add(words);
            if (player is not null)
            {
                play = new Button
                {
                    Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"],
                    VerticalAlignment = VerticalAlignment.Center,
                };
                play.Click += (_, _) =>
                {
                    if (player.Current.IsPlaying)
                    {
                        player.Pause();
                    }
                    else
                    {
                        player.Play();
                    }
                };
                Grid.SetColumn(play, 1);
                line.Children.Add(play);
            }

            content.Children.Add(new Border
            {
                Style = (Style)Application.Current.Resources["BrandSettingsCardStyle"],
                Padding = new Thickness(12),
                Child = line,
            });
        }

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = problem.Title,
            Content = content,
            PrimaryButtonText = ActionText(problem.Primary),
            SecondaryButtonText = problem.Secondary is { } other ? ActionText(other) : string.Empty,
            CloseButtonText = Loc.T("Close"),
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.Resources["ContentDialogMaxWidth"] = (double)Application.Current.Resources["BrandDialogCompactWidth"];
        BrandDialog.Apply(dialog, theme);

        // The second button here is another way forward, not a delete, so it is outlined.
        dialog.SecondaryButtonStyle = (Style)Application.Current.Resources["BrandQuietButtonStyle"];

        void ShowPlayer(FilePlayerSnapshot now)
        {
            if (play is not null)
            {
                play.Content = now.IsPlaying ? Loc.T("Pause") : Loc.T("Play");
                play.IsEnabled = now.IsReady || now.IsPlaying;
            }
        }

        if (player is not null)
        {
            player.StateChanged += ShowPlayer;
            ShowPlayer(player.Current);
        }

        try
        {
            return await show(dialog).ConfigureAwait(true) switch
            {
                ContentDialogResult.Primary => problem.Primary,
                ContentDialogResult.Secondary => problem.Secondary,
                _ => null,
            };
        }
        finally
        {
            if (player is not null)
            {
                player.StateChanged -= ShowPlayer;
                if (player.Current.IsPlaying)
                {
                    player.Pause();
                }
            }
        }
    }

    private static string ActionText(TranscribeFileProblemAction action) => action switch
    {
        TranscribeFileProblemAction.ChooseAnotherFile => Loc.T("Choose another file"),
        TranscribeFileProblemAction.TryAgain => Loc.T("Try again"),
        TranscribeFileProblemAction.ChangeModel => Loc.T("Change model"),
        TranscribeFileProblemAction.CleanAgain => Loc.T("Clean it again"),
        TranscribeFileProblemAction.ReadItNow => Loc.T("Read it now"),
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
    };

    private static TextBlock Words(string text, string style) => new()
    {
        Text = text,
        Style = (Style)Application.Current.Resources[style],
        TextWrapping = TextWrapping.Wrap,
    };
}
