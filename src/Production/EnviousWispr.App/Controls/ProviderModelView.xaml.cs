using EnviousWispr.Core.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App.Controls;

/// <summary>The list of models one service offers, with its refresh button and the lines shown while there is no list.</summary>
public sealed partial class ProviderModelView : UserControl
{
    public ProviderModelView()
    {
        InitializeComponent();
        RowVisibility.Follow(
            this,
            PolishModelPickerRow,
            CloudModelsKeyRequiredRow,
            CloudModelsNotLoadedRow,
            RefreshPolishModelsButtonRow);
    }

    public event SelectionChangedEventHandler? SelectionChanged;

    public event EventHandler<object>? DropDownOpened;

    public event RoutedEventHandler? RefreshRequested;

    /// <summary>Says what the chosen model is for, where that is not a dictation.</summary>
    public void Describe(string label, string helpName, string help)
    {
        PolishModelPickerLabel.Text = KeyRequiredLabel.Text = NotLoadedLabel.Text = label;
        AutomationProperties.SetName(ModelHelpButton, helpName);
        ModelHelpText.Text = help;
        AutomationProperties.SetHelpText(PolishModelPicker, help);
        AutomationProperties.SetHelpText(RefreshPolishModelsButton, Loc.T("Asks the service again which models you can use. No transcript is sent."));
    }

    private void PolishModelPicker_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        SelectionChanged?.Invoke(sender, e);

    private void PolishModelPicker_DropDownOpened(object? sender, object e) => DropDownOpened?.Invoke(sender, e);

    private void RefreshPolishModelsButton_Click(object sender, RoutedEventArgs e) => RefreshRequested?.Invoke(sender, e);
}
