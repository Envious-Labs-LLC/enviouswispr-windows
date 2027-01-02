using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App.Controls;

/// <summary>Ollama's state on this PC and the models it has or can get. The page that shows it does the work.</summary>
public sealed partial class OllamaModelsPanel : UserControl
{
    public OllamaModelsPanel()
    {
        InitializeComponent();
        RowVisibility.Follow(this, OllamaModelsRow);
    }

    public event RoutedEventHandler? ActionRequested;

    public event RoutedEventHandler? SetupActionRequested;

    public event RoutedEventHandler? CheckAgainRequested;

    public event TextChangedEventHandler? SearchChanged;

    /// <summary>Says how Ollama stands, aloud only when the words change.</summary>
    internal void SaySetup(string words) => MainWindow.SetLiveRegion(OllamaSetupText, words, Visibility.Visible);

    internal void SayNotice(string words) =>
        MainWindow.SetLiveRegion(OllamaNoticeText, words, words.Length == 0 ? Visibility.Collapsed : Visibility.Visible);

    private void OllamaModelAction_Click(object sender, RoutedEventArgs e) => ActionRequested?.Invoke(sender, e);

    private void OllamaSetupActionButton_Click(object sender, RoutedEventArgs e) => SetupActionRequested?.Invoke(sender, e);

    private void OllamaCheckAgainButton_Click(object sender, RoutedEventArgs e) => CheckAgainRequested?.Invoke(sender, e);

    private void OllamaModelSearchBox_TextChanged(object sender, TextChangedEventArgs e) => SearchChanged?.Invoke(sender, e);
}
