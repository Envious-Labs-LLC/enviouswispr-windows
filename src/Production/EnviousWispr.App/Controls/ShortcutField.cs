using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace EnviousWispr.App.Controls;

/// <summary>
/// One shortcut as one button: its keys, and inside the same button the word for what a press does.
/// </summary>
/// <remarks>
/// The Mac's keybind field. The word is paint only, so there is one target and one stop for Tab. What the field shows
/// while it listens is never its <see cref="Shortcut"/>, so a save in the middle of a change still reads the keys.
/// </remarks>
public sealed class ShortcutField : Button
{
    private static readonly UISettings SystemSettings = new();

    private TextBlock? _keysText;
    private TextBlock? _escapeHintText;
    private TextBlock? _actionText;
    private string _shortcut = string.Empty;
    private bool _isListening;
    private bool _hasProblem;
    private bool _offersClear;

    /// <summary>Raised when the keys change, not when the field starts or stops listening.</summary>
    public event EventHandler? ShortcutChanged;

    /// <summary>The setting this shortcut belongs to, for a screen reader.</summary>
    public string RowName { get; set; } = string.Empty;

    /// <summary>Escape can be this shortcut, so only Tab leaves the field without a change.</summary>
    public bool AcceptsEscape { get; set; }

    /// <summary>The saved or chosen keys; empty when there are none.</summary>
    public string Shortcut
    {
        get => _shortcut;
        set
        {
            var keys = value ?? string.Empty;
            if (string.Equals(_shortcut, keys, StringComparison.Ordinal))
            {
                return;
            }

            _shortcut = keys;
            Refresh();
            ShortcutChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool IsListening
    {
        get => _isListening;
        set
        {
            _isListening = value;
            Refresh();
        }
    }

    /// <summary>The keys clash with another shortcut, or Windows refused them.</summary>
    public bool HasProblem
    {
        get => _hasProblem;
        set
        {
            _hasProblem = value;
            Refresh();
        }
    }

    /// <summary>A press takes the keys away, because the setting cannot be used now.</summary>
    public bool OffersClear
    {
        get => _offersClear;
        set
        {
            _offersClear = value;
            Refresh();
        }
    }

    public string ListeningHint => AcceptsEscape ? "Tab to cancel" : "Esc to cancel";

    private string ShownKeys => _isListening ? "Press keys..." : HasKeys ? _shortcut : "None";

    private string ActionWord => _offersClear ? "Clear" : HasKeys ? "Change" : "Set";

    private bool HasKeys => !string.IsNullOrWhiteSpace(_shortcut);

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _keysText = GetTemplateChild("KeysText") as TextBlock;
        _escapeHintText = GetTemplateChild("EscapeHintText") as TextBlock;
        _actionText = GetTemplateChild("ActionText") as TextBlock;
        Refresh();
    }

    /// <summary>
    /// One width for every field, wider with the text size chosen in Windows so the keys and the word still fit side
    /// by side, and never wider than the room there is.
    /// </summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        var width = Math.Min(
            availableSize.Width,
            (double)Application.Current.Resources["BrandShortcutFieldWidth"] * SystemSettings.TextScaleFactor);
        return new Size(width, base.MeasureOverride(new Size(width, availableSize.Height)).Height);
    }

    /// <summary>While the field listens a key is a shortcut, never a press of the button.</summary>
    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (_isListening)
        {
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }

    private void Refresh()
    {
        if (_keysText is not null)
        {
            _keysText.Text = ShownKeys;
        }

        if (_escapeHintText is not null)
        {
            _escapeHintText.Text = ListeningHint;
        }

        if (_actionText is not null)
        {
            _actionText.Text = ActionWord;
        }

        AutomationProperties.SetName(this, $"{RowName}, {ShownKeys}, {(_isListening ? ListeningHint : ActionWord)}");
        VisualStateManager.GoToState(
            this,
            _isListening ? "Listening" : _hasProblem ? "Problem" : HasKeys ? "Assigned" : "Unassigned",
            useTransitions: false);
    }
}
