using EnviousWispr.Core.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App.Controls;

/// <summary>The row in which the key of a cloud service is typed, saved and removed. It holds no key after a save.</summary>
public sealed partial class ProviderKeyView : UserControl
{
    private bool _canReveal;

    public ProviderKeyView()
    {
        InitializeComponent();
        RowVisibility.Follow(this, ApiKeyPasswordBoxRow);
    }

    public event RoutedEventHandler? SaveRequested;

    public event RoutedEventHandler? RemoveRequested;

    public event RoutedEventHandler? GetKeyRequested;

    /// <summary>Offers a button that shows what is being typed. A stored key is never read back, so never shown.</summary>
    public bool CanReveal
    {
        get => _canReveal;
        set
        {
            _canReveal = value;
            ApiKeyRevealButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            SetRevealed(false);
        }
    }

    /// <summary>Empties the box and hides what the next person types.</summary>
    public void Clear()
    {
        ApiKeyPasswordBox.Password = string.Empty;
        if (_canReveal)
        {
            SetRevealed(false);
        }
    }

    /// <summary>Says how the key stands, aloud only when the words change.</summary>
    internal void SayStatus(string words) => MainWindow.SetLiveRegion(ApiKeyStatusText, words, Visibility.Visible);

    private void SetRevealed(bool revealed)
    {
        ApiKeyPasswordBox.PasswordRevealMode = revealed ? PasswordRevealMode.Visible : PasswordRevealMode.Hidden;
        var label = revealed ? Loc.T("Hide key") : Loc.T("Show key");
        ApiKeyRevealButton.Content = label;
        AutomationProperties.SetName(ApiKeyRevealButton, label);
    }

    private void ApiKeyRevealButton_Click(object sender, RoutedEventArgs e) =>
        SetRevealed(ApiKeyPasswordBox.PasswordRevealMode != PasswordRevealMode.Visible);

    private void SaveApiKeyButton_Click(object sender, RoutedEventArgs e) => SaveRequested?.Invoke(sender, e);

    private void RemoveApiKeyButton_Click(object sender, RoutedEventArgs e) => RemoveRequested?.Invoke(sender, e);

    private void GetApiKeyLink_Click(object sender, RoutedEventArgs e) => GetKeyRequested?.Invoke(sender, e);
}
