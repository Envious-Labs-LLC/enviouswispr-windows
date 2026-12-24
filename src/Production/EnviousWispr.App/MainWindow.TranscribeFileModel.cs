using EnviousWispr.App.Controls;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>Which speech model the next file uses, on the Transcribe a File page. Ref: #522.</summary>
/// <remarks>
/// THE CHOICE IS FOR ONE FILE AND IS WRITTEN NOWHERE. It is dropped when the run ends and when the person leaves the
/// page, and it never touches the dictation setting.
/// </remarks>
public sealed partial class MainWindow
{
    private FinalAsrEngine? _fileSpeechModel;
    private ContentDialog? _fileSpeechModelDialog;
    private bool _transcribeFileLoadingModel;
    private string _transcribeFileWorkingText = string.Empty;

    private FileSpeechModelPresentation CurrentFileSpeechModel() =>
        FileSpeechModelPresentation.Build(
            _speechModelStates.Where(pair => pair.Value.IsInstalled).Select(pair => pair.Key),
            // The one that will really run: another model can be standing in for the one dictation is set to.
            FileSpeechModelPresentation.RunningModel(
                SelectedFinalEngine(),
                _latestEngineReadiness == SpeechEngineReadiness.Ready ? _latestEngineReadinessEngine : null),
            _fileSpeechModel,
            _settings?.Preferences.Dictation.WhisperLanguage);

    private void UpdateTranscribeFileModelCard()
    {
        if (TranscribeFileModelCard is null || TranscribeFileModelDetailText is null)
        {
            return;
        }

        var model = CurrentFileSpeechModel();
        _fileSpeechModel = model.Chosen;
        TranscribeFileModelCard.Visibility = model.IsOffered && _transcribeFileRun is null
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (TranscribeFileModelDetailText.Text != model.CardDetail)
        {
            TranscribeFileModelDetailText.Text = model.CardDetail;
        }
    }

    internal async void TranscribeFileModelChangeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_fileSpeechModelDialog is not null || _transcribeFileRun is not null || WindowRoot.XamlRoot is not { } root)
        {
            return;
        }

        var model = CurrentFileSpeechModel();
        var accept = model.Rows.FirstOrDefault(row => row.IsSelected) ?? (model.Rows.Count > 0 ? model.Rows[0] : null);
        if (accept is null)
        {
            return;
        }

        var picked = accept.Engine;
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = FileSpeechModelPresentation.CardTitle,
            PrimaryButtonText = FileSpeechModelPresentation.ConfirmText(accept.Name),
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock { Text = model.ChooserLead, TextWrapping = TextWrapping.Wrap });
        foreach (var row in model.Rows)
        {
            var choice = FileSpeechModelChoiceRow(row);
            choice.Checked += (_, _) =>
            {
                picked = row.Engine;
                dialog.PrimaryButtonText = FileSpeechModelPresentation.ConfirmText(row.Name);
            };
            content.Children.Add(choice);
        }

        content.Children.Add(new TextBlock
        {
            Text = FileSpeechModelPresentation.ChooserFootnote,
            Style = (Style)Application.Current.Resources["BrandHelperStyle"],
            TextWrapping = TextWrapping.Wrap,
        });
        dialog.Content = content;
        BrandDialog.Apply(dialog, WindowRoot.ActualTheme);

        _fileSpeechModelDialog = dialog;
        try
        {
            // Leaving the page closes the chooser and drops it, so a late answer is not applied.
            if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) == ContentDialogResult.Primary &&
                ReferenceEquals(_fileSpeechModelDialog, dialog))
            {
                _fileSpeechModel = picked;
                UpdateTranscribeFileModelCard();
            }
        }
        finally
        {
            _fileSpeechModelDialog = null;
        }
    }

    private void ForgetFileSpeechModel()
    {
        _fileSpeechModel = null;
        var chooser = _fileSpeechModelDialog;
        _fileSpeechModelDialog = null;
        chooser?.Hide();
    }

    /// <summary>What the page says until the first piece is done; false once there is a piece to count.</summary>
    private bool ShowTranscribeFileBeforeFirstPiece(FileTranscriptionProgress progress)
    {
        // A Stop already pressed keeps its own words on the page.
        if (_transcribeFileRun?.IsCancellationRequested == true)
        {
            return true;
        }

        if (progress.LoadingModel is { } loading)
        {
            _transcribeFileLoadingModel = true;
            ShowTranscribeFileStatus(FileSpeechModelPresentation.LoadingText(loading));
            return true;
        }

        if (progress.PiecesDone > 0)
        {
            return false;
        }

        if (_transcribeFileLoadingModel)
        {
            _transcribeFileLoadingModel = false;
            ShowTranscribeFileStatus(_transcribeFileWorkingText);
        }

        return true;
    }

    /// <summary>In a small window the run's status line and Stop start below the edge.</summary>
    private void BringTranscribeFileStopIntoView()
    {
        TranscribeFileCancelButton.UpdateLayout();
        TranscribeFileCancelButton.StartBringIntoView();
    }

    private static RadioButton FileSpeechModelChoiceRow(FileSpeechModelRow row)
    {
        // Two rows, so the icon shares the name's line and the radio button's.
        var line = new Grid { ColumnSpacing = 12 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        line.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var name = new TextBlock
        {
            Text = row.Name,
            Style = (Style)Application.Current.Resources["BrandRowTitleStyle"],
            TextWrapping = TextWrapping.Wrap,
        };
        var about = new TextBlock
        {
            Text = row.Note is { } note ? $"{row.Tagline}. {note}" : row.Tagline,
            Style = (Style)Application.Current.Resources["BrandHelperStyle"],
            TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetColumn(name, 1);
        Grid.SetColumn(about, 1);
        Grid.SetRow(about, 1);
        line.Children.Add(new FontIcon { Glyph = row.IconGlyph, FontSize = 16, VerticalAlignment = VerticalAlignment.Center });
        line.Children.Add(name);
        line.Children.Add(about);

        var choice = new RadioButton
        {
            GroupName = "FileSpeechModel",
            Content = line,
            IsChecked = row.IsSelected,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(choice, row.Note is { } said ? $"{row.Name}, {row.Tagline}, {said}" : $"{row.Name}, {row.Tagline}");
        return choice;
    }
}
