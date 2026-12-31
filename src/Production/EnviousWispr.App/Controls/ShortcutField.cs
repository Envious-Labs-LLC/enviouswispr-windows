using EnviousWispr.Core.Input;
using EnviousWispr.Core.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.UI.ViewManagement;

namespace EnviousWispr.App.Controls;

/// <summary>
/// One shortcut as one button: its keys drawn as keys, and inside the same button the sign for what a press does.
/// </summary>
/// <remarks>
/// The sign is paint only, so there is one target and one stop for Tab. What the field shows
/// while it listens is never its <see cref="Shortcut"/>, so a save in the middle of a change still reads the keys.
/// </remarks>
public sealed class ShortcutField : Button
{
    private static readonly UISettings SystemSettings = new();

    private Panel? _keysPanel;
    private TextBlock? _promptText;
    private TextBlock? _escapeHintText;
    private FontIcon? _actionIcon;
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
            DrawKeys();
            Refresh();
            ShortcutChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool IsListening
    {
        get => _isListening;
        set
        {
            // Never narrower than the keys were, so a second click in the same place still lands here and cancels.
            if (value && !_isListening)
            {
                MinWidth = ActualWidth;
            }
            else if (!value)
            {
                ClearValue(MinWidthProperty);
            }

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

    public string ListeningHint => AcceptsEscape ? Loc.T("Tab to cancel") : Loc.T("Esc to cancel");

    /// <summary>The room a row keeps for this button, so that it does not move when it starts to listen.</summary>
    public static double ListeningWidth =>
        (double)Application.Current.Resources["BrandShortcutListeningWidth"] * SystemSettings.TextScaleFactor;

    private string SpokenKeys => _isListening ? Loc.T("Press keys...") : HasKeys ? HotkeyGestureText.Spoken(_shortcut) : Loc.T("None", "shortcut");

    private string ActionWord => _offersClear ? Loc.T("Clear") : HasKeys ? Loc.T("Change") : Loc.T("Set", "shortcut action");

    private bool HasKeys => !string.IsNullOrWhiteSpace(_shortcut);

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _keysPanel = GetTemplateChild("KeysPanel") as Panel;
        _promptText = GetTemplateChild("PromptText") as TextBlock;
        _escapeHintText = GetTemplateChild("EscapeHintText") as TextBlock;
        _actionIcon = GetTemplateChild("ActionIcon") as FontIcon;
        DrawKeys();
        Refresh();
    }

    private void DrawKeys()
    {
        if (_keysPanel is null)
        {
            return;
        }

        _keysPanel.Children.Clear();
        foreach (var key in HotkeyGestureText.Keys(_shortcut))
        {
            _keysPanel.Children.Add(new Border
            {
                Style = (Style)Application.Current.Resources["BrandKeycapStyle"],
                Child = new TextBlock
                {
                    Style = (Style)Application.Current.Resources["BrandKeycapTextStyle"],
                    Text = key,
                },
            });
        }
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
        if (_promptText is not null)
        {
            _promptText.Text = _isListening ? SpokenKeys : Loc.T("Set shortcut");
        }

        if (_escapeHintText is not null)
        {
            _escapeHintText.Text = ListeningHint;
        }

        if (_actionIcon is not null)
        {
            _actionIcon.Glyph = _offersClear ? "\uE711" : "\uE70F";
        }

        AutomationProperties.SetName(this, $"{RowName}, {SpokenKeys}, {(_isListening ? ListeningHint : ActionWord)}");
        ToolTipService.SetToolTip(this, _isListening ? null : ActionWord);
        VisualStateManager.GoToState(
            this,
            _isListening ? "Listening" : _hasProblem ? "Problem" : HasKeys ? "Assigned" : "Unassigned",
            useTransitions: false);
    }
}
