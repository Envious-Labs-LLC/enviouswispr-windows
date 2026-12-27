using System.ComponentModel;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Input;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace EnviousWispr.App;

/// <summary>Keybind capture, conflict detection, recording mode toggles, and auto-stop settings.</summary>
public sealed partial class MainWindow
{
    private WindowsKeybindCaptureSession? _keybindCaptureSession;
    private KeybindCaptureSlot? _capturingSlot;
    private TextBox? _capturingBox;
    private Button? _capturingButton;
    private string _capturingPreviousValue = string.Empty;
    private bool _isUpdatingCaptureDisplay;
    private bool _suppressFocusKeybindCapture;

    private enum KeybindCaptureSlot
    {
        Recording,
        RecordUnpolished,
        RecordTranslate,
        Cancel,
        QuickAdd,
        PasteLast,
        CopyLast,
    }
    private int _recordingModeIndex;

    // The saved keys Windows refused to give us, by field, as they were saved.
    private IReadOnlyDictionary<GeneralShortcutField, string> _takenShortcuts =
        new Dictionary<GeneralShortcutField, string>();

    /// <summary>
    /// Raised true while a keybind field is waiting for a keystroke, false the moment it is not.
    /// </summary>
    /// <remarks>
    /// Pressing the recording key inside its own capture field started a real recording, because
    /// the system-wide hook sees the key before this window does and marking the routed event
    /// handled has no bearing on it. So the fix cannot live in the field's key handler at all -
    /// the hook has to be told to stand down, and the only thing this window knows is focus.
    ///
    /// Closing the window raises false as well. A capture field that still held focus when the
    /// window went away would otherwise leave the hook standing down with no field on screen to
    /// clear it, and dictation would stop working with nothing on screen to explain it.
    /// </remarks>
    public event Action<bool>? KeybindCaptureActiveChanged;

    public void SetHotkeyReady(string gesture, DictationRecordingMode recordingMode)
    {
        // One shortcut phrase, used on screen and in the tray, so the two cannot drift apart.
        var shortcut = recordingMode == DictationRecordingMode.PushToTalk
            ? $"Hold {gesture}"
            : $"Toggle with {gesture}";
        ObserveRecordingKeyForOnboarding(gesture, recordingMode);
        // A full stop rather than a middle dot. The tray tooltip is a SENTENCE - it has no
        // layout to separate, and a screen reader either announces a middle dot literally or
        // drops it. Text that is laid out on screen may still use one; this is not.
        SessionStatusChanged?.Invoke(DictationStatus.Quiet($"ready. {shortcut}"));
    }

    public void SetHotkeyUnavailable(string status)
    {
        ObserveRecordingKeyProblemForOnboarding(status);
        // AN ERROR FOR THE TRAY, WHICH IS THE ONLY PLACE IT SHOWS. The recording key not being
        // available means the app cannot be used at all, and unlike a pill the icon stays. It
        // raises no pill, because SetSessionStatus is not on this path.
        SessionStatusChanged?.Invoke(DictationStatus.Error("shortcut unavailable"));
    }

    /// <summary>Names each shortcut another program holds, under the shortcuts, until it is changed or comes free.</summary>
    public void SetTakenShortcuts(IReadOnlyDictionary<GeneralShortcutField, string> taken)
    {
        ArgumentNullException.ThrowIfNull(taken);
        _takenShortcuts = taken;
        RefreshKeybindConflicts();
    }

    /// <summary>The Mac's sentence for each, said only while its field still holds the refused key.</summary>
    private (TextBox Box, string Sentence)[] TakenShortcutSentences()
    {
        (GeneralShortcutField Field, TextBox Box, string Start, string While)[] rows =
        [
            (GeneralShortcutField.Recording, HotkeyTextBox, "The recording keybind", string.Empty),
            (GeneralShortcutField.Cancel, CancelHotkeyTextBox, "The cancel keybind", " while you're recording"),
            (GeneralShortcutField.QuickAdd, QuickAddHotkeyTextBox, "Add selected word to Dictionary", string.Empty),
            (GeneralShortcutField.PasteLast, PasteLastHotkeyTextBox, "Paste last dictation", string.Empty),
            (GeneralShortcutField.CopyLast, CopyLastHotkeyTextBox, "Copy last dictation", string.Empty),
            (GeneralShortcutField.RecordUnpolished, RecordUnpolishedHotkeyTextBox, "Record without AI Polish", string.Empty),
            (GeneralShortcutField.RecordTranslate, RecordTranslateHotkeyTextBox, "Record and translate", string.Empty),
        ];
        return rows
            .Where(row => _takenShortcuts.TryGetValue(row.Field, out var keys) &&
                string.Equals(row.Box.Text.Trim(), keys.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(row => (row.Box,
                $"{row.Start} ({row.Box.Text.Trim()}) isn't working{row.While}. Windows says this key combination is already taken. Choose another."))
            .ToArray();
    }

    /// <summary>Fills the recording keybind with the binding that unlocks the four gestures.</summary>
    /// <remarks>
    /// IT FILLS THE FIELD RATHER THAN SAVING. Everything a typed keybind goes through - the parse,
    /// the conflict check against the other two binds, the Save button - happens the same way, so
    /// this cannot be the one route into the setting that skips the checks. It also leaves the person
    /// looking at what they are about to agree to.
    /// </remarks>
    internal void HandsFreeGestureButton_Click(object sender, RoutedEventArgs e)
    {
        CancelKeybindCapture();
        HotkeyTextBox.Text = HandsFreeRecordBinding.Suggested;
        _suppressFocusKeybindCapture = true;
        DispatcherQueue?.TryEnqueue(() => _suppressFocusKeybindCapture = false);
        HotkeyTextBox.Focus(FocusState.Programmatic);
        _ = TriggerAutoSaveAsync();
    }

    internal void PushToTalkSegmentButton_Click(object sender, RoutedEventArgs e)
    {
        SetRecordingMode(0, triggerSave: true);
    }

    internal void ToggleSegmentButton_Click(object sender, RoutedEventArgs e)
    {
        SetRecordingMode(1, triggerSave: true);
    }

    private void SetRecordingMode(int modeIndex, bool triggerSave = true)
    {
        _recordingModeIndex = modeIndex;
        UpdateRecordingModeButtons();

        if (AutoStopToggle is not null)
        {
            UpdateAutoStopAvailability();
        }

        if (triggerSave && !_isApplyingSettings && _settings is not null)
        {
            _ = TriggerAutoSaveAsync();
        }
    }

    private void UpdateRecordingModeButtons()
    {
        var pttSelected = _recordingModeIndex == 0;
        ApplySegmentButtonState(PushToTalkSegmentButton, pttSelected);
        ApplySegmentButtonState(ToggleSegmentButton, !pttSelected);
        UpdateRecordingShortcutSummary();
    }

    internal void ChangeHotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } ||
            TryResolveCaptureSlot(tag, out var slot, out var box, out var button) is false)
        {
            return;
        }

        if (slot == KeybindCaptureSlot.RecordTranslate && !EvaluateRecordTranslateAvailabilityForUi().IsAvailable)
        {
            if (!string.IsNullOrWhiteSpace(RecordTranslateHotkeyTextBox.Text))
            {
                CancelKeybindCapture();
                RecordTranslateHotkeyTextBox.Text = string.Empty;
                _ = TriggerAutoSaveAsync();
            }

            UpdateRecordTranslateAvailabilityUi();
            return;
        }

        if (_capturingSlot == slot)
        {
            CancelKeybindCapture();
            return;
        }

        StartKeybindCapture(slot, box, button);
    }

    internal void HotkeyBoxTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not TextBox box ||
            TryResolveCaptureSlot(box, out var slot, out var button) is false)
        {
            return;
        }

        if (_capturingSlot == slot)
        {
            return;
        }

        StartKeybindCapture(slot, box, button);
    }

    private bool TryResolveCaptureSlot(string tag, out KeybindCaptureSlot slot, out TextBox box, out Button button)
    {
        switch (tag)
        {
            case "Hotkey":
                slot = KeybindCaptureSlot.Recording;
                box = HotkeyTextBox;
                button = ChangeHotkeyButton;
                return true;
            case "RecordUnpolished":
                slot = KeybindCaptureSlot.RecordUnpolished;
                box = RecordUnpolishedHotkeyTextBox;
                button = ChangeRecordUnpolishedHotkeyButton;
                return true;
            case "RecordTranslate":
                slot = KeybindCaptureSlot.RecordTranslate;
                box = RecordTranslateHotkeyTextBox;
                button = ChangeRecordTranslateHotkeyButton;
                return true;
            case "CancelHotkey":
                slot = KeybindCaptureSlot.Cancel;
                box = CancelHotkeyTextBox;
                button = ChangeCancelHotkeyButton;
                return true;
            case "QuickAdd":
                slot = KeybindCaptureSlot.QuickAdd;
                box = QuickAddHotkeyTextBox;
                button = ChangeQuickAddHotkeyButton;
                return true;
            case "PasteLast":
                slot = KeybindCaptureSlot.PasteLast;
                box = PasteLastHotkeyTextBox;
                button = ChangePasteLastHotkeyButton;
                return true;
            case "CopyLast":
                slot = KeybindCaptureSlot.CopyLast;
                box = CopyLastHotkeyTextBox;
                button = ChangeCopyLastHotkeyButton;
                return true;
            default:
                slot = default;
                box = null!;
                button = null!;
                return false;
        }
    }

    private bool TryResolveCaptureSlot(TextBox box, out KeybindCaptureSlot slot, out Button button)
    {
        if (ReferenceEquals(box, HotkeyTextBox))
        {
            slot = KeybindCaptureSlot.Recording;
            button = ChangeHotkeyButton;
            return true;
        }

        if (ReferenceEquals(box, RecordUnpolishedHotkeyTextBox))
        {
            slot = KeybindCaptureSlot.RecordUnpolished;
            button = ChangeRecordUnpolishedHotkeyButton;
            return true;
        }

        if (ReferenceEquals(box, RecordTranslateHotkeyTextBox))
        {
            slot = KeybindCaptureSlot.RecordTranslate;
            button = ChangeRecordTranslateHotkeyButton;
            return true;
        }

        if (ReferenceEquals(box, CancelHotkeyTextBox))
        {
            slot = KeybindCaptureSlot.Cancel;
            button = ChangeCancelHotkeyButton;
            return true;
        }

        if (ReferenceEquals(box, QuickAddHotkeyTextBox))
        {
            slot = KeybindCaptureSlot.QuickAdd;
            button = ChangeQuickAddHotkeyButton;
            return true;
        }

        if (ReferenceEquals(box, PasteLastHotkeyTextBox))
        {
            slot = KeybindCaptureSlot.PasteLast;
            button = ChangePasteLastHotkeyButton;
            return true;
        }

        if (ReferenceEquals(box, CopyLastHotkeyTextBox))
        {
            slot = KeybindCaptureSlot.CopyLast;
            button = ChangeCopyLastHotkeyButton;
            return true;
        }

        slot = default;
        button = null!;
        return false;
    }

    private void StartKeybindCapture(KeybindCaptureSlot slot, TextBox box, Button button)
    {
        if (!box.IsEnabled)
        {
            return;
        }

        if (slot == KeybindCaptureSlot.RecordTranslate && !EvaluateRecordTranslateAvailabilityForUi().IsAvailable)
        {
            ShowKeybindCaptureHint(slot, "Choose a cloud model in AI Polish first, or press Clear to remove this shortcut.");
            return;
        }

        if (_currentOverlayState is DictationOverlayState.Recording or DictationOverlayState.Processing)
        {
            ShowKeybindCaptureHint(slot, "Stop the current recording before changing shortcuts.");
            return;
        }

        CancelKeybindCapture();

        _capturingSlot = slot;
        _capturingBox = box;
        _capturingButton = button;
        _capturingPreviousValue = box.Text;
        KeybindCaptureActiveChanged?.Invoke(true);

        _isUpdatingCaptureDisplay = true;
        try
        {
            box.Text = "Listening...";
            box.SelectionStart = box.Text.Length;
        }
        finally
        {
            _isUpdatingCaptureDisplay = false;
        }

        box.BorderBrush = KeybindListeningProbe.Background;
        box.Background = KeybindListeningProbe.BorderBrush;
        SetShortcutButtonText(button, "Cancel");
        ClearKeybindCaptureHints();
        box.Focus(FocusState.Programmatic);

        try
        {
            _keybindCaptureSession = new WindowsKeybindCaptureSession(
                allowModifierOnly: slot is KeybindCaptureSlot.Recording
                    or KeybindCaptureSlot.RecordUnpolished
                    or KeybindCaptureSlot.RecordTranslate,
                allowEscapeAsBinding: slot == KeybindCaptureSlot.Cancel,
                allowClear: slot is KeybindCaptureSlot.PasteLast
                    or KeybindCaptureSlot.CopyLast
                    or KeybindCaptureSlot.RecordUnpolished
                    or KeybindCaptureSlot.RecordTranslate,
                onCommitted: gestureText => CompleteKeybindCapture(slot, gestureText),
                onCancelled: CancelKeybindCapture,
                onInvalidAttempt: hint => ShowKeybindCaptureHint(slot, hint),
                dispatchToUi: action => DispatcherQueue.TryEnqueue(() => action()));
        }
        catch (Win32Exception)
        {
            CancelKeybindCapture();
            ShowKeybindCaptureHint(slot, "Could not start keyboard capture. Try again.");
        }
    }

    private void CompleteKeybindCapture(KeybindCaptureSlot slot, string gestureText)
    {
        if (_capturingSlot != slot || _capturingBox is not { } box)
        {
            return;
        }

        var button = _capturingButton;
        StopKeybindCaptureSession();
        box.Text = gestureText;
        box.SelectionStart = box.Text.Length;
        RefreshKeybindConflicts();
        KeybindCaptureActiveChanged?.Invoke(false);
        HandFocusBack(box, button);
        _ = TriggerAutoSaveAsync();
    }

    private void CancelKeybindCapture()
    {
        var box = _capturingBox;
        var hasSession = _keybindCaptureSession is not null || box is not null;
        if (hasSession)
        {
            var previous = _capturingPreviousValue;
            var button = _capturingButton;
            StopKeybindCaptureSession();

            if (box is not null)
            {
                _isUpdatingCaptureDisplay = true;
                try
                {
                    box.Text = previous;
                    box.SelectionStart = box.Text.Length;
                }
                finally
                {
                    _isUpdatingCaptureDisplay = false;
                }
            }

            RefreshKeybindConflicts();
            HandFocusBack(box, button);
        }

        KeybindCaptureActiveChanged?.Invoke(false);
    }

    /// <summary>A recording puts the focus in the box. It goes back to the button, so Tab carries on from there.</summary>
    private static void HandFocusBack(TextBox? box, Button? button)
    {
        if (box is { FocusState: not FocusState.Unfocused })
        {
            button?.Focus(FocusState.Programmatic);
        }
    }

    private void StopKeybindCaptureSession()
    {
        _keybindCaptureSession?.Dispose();
        _keybindCaptureSession = null;

        if (_capturingBox is { } box)
        {
            box.ClearValue(Control.BorderBrushProperty);
            box.Background = KeybindDefaultBgProbe.Background;
        }

        if (_capturingButton is { } button)
        {
            SetShortcutButtonText(button, "Change");
        }

        _capturingSlot = null;
        _capturingBox = null;
        _capturingButton = null;
        _capturingPreviousValue = string.Empty;
        ClearKeybindCaptureHints();
    }

    /// <summary>The word on a shortcut button, and the same word before its row for a screen reader.</summary>
    /// <remarks>The markup names each button "Change: its row", so only the word changes here. Ref: #660.</remarks>
    private static void SetShortcutButtonText(Button button, string word)
    {
        var spoken = AutomationProperties.GetName(button);
        button.Content = word;
        AutomationProperties.SetName(button, word + spoken[spoken.IndexOf(':', StringComparison.Ordinal)..]);
    }

    /// <summary>Written in the card that holds the box, where the person is looking.</summary>
    private void ShowKeybindCaptureHint(KeybindCaptureSlot slot, string hint)
    {
        var (line, other) = slot is KeybindCaptureSlot.QuickAdd or KeybindCaptureSlot.PasteLast or KeybindCaptureSlot.CopyLast
            ? (KeybindCaptureHintText, RecordingCaptureHintText)
            : (RecordingCaptureHintText, KeybindCaptureHintText);
        SetLiveRegion(other, string.Empty, Visibility.Collapsed);
        SetLiveRegion(line, hint, Visibility.Visible);
    }

    private void ClearKeybindCaptureHints()
    {
        SetLiveRegion(KeybindCaptureHintText, string.Empty, Visibility.Collapsed);
        SetLiveRegion(RecordingCaptureHintText, string.Empty, Visibility.Collapsed);
    }

    /// <summary>
    /// The threshold field is only useful when the switch above it is on, and only in Toggle mode.
    /// </summary>
    /// <remarks>
    /// Disabled rather than hidden. A control that vanishes leaves the user wondering whether they
    /// imagined it; a disabled one with the switch beside it says what turns it back on.
    /// </remarks>
    internal void AutoStopToggle_Toggled(object sender, RoutedEventArgs e)
    {
        UpdateAutoStopAvailability();
        _ = TriggerAutoSaveAsync();
    }

    private void UpdateAutoStopAvailability()
    {
        if (AutoStopToggle is null)
        {
            return;
        }

        var visibility = AutoStopToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
        if (AutoStopSecondsDivider is not null)
        {
            AutoStopSecondsDivider.Visibility = visibility;
        }

        if (AutoStopSecondsRow is not null)
        {
            AutoStopSecondsRow.Visibility = visibility;
        }

        if (AutoStopSecondsBox is not null)
        {
            AutoStopSecondsBox.IsEnabled = AutoStopToggle.IsOn;
        }

        UpdateAutoStopDurationDisplay();
    }

    private void UpdateAutoStopDurationDisplay()
    {
        if (AutoStopSecondsBox is null)
        {
            return;
        }

        var formatted = AutoStopDurationFormatting.FormatSeconds(
            AutoStopSecondsBox.Value,
            System.Globalization.CultureInfo.CurrentCulture);
        if (AutoStopSecondsValueText is not null)
        {
            AutoStopSecondsValueText.Text = formatted;
        }

        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            AutoStopSecondsBox,
            $"Seconds of silence before stopping, {formatted}");
    }

    /// <summary>The five shortcut fields with the roles the presenter's Save checks them under: the live warning and the refusal share one detector and one set of names.</summary>
    private (TextBox Box, string Role)[] KeybindFields()
    {
        var roles = SettingsPresenter.ShortcutRoles(
            HotkeyTextBox.Text,
            CancelHotkeyTextBox.Text,
            QuickAddHotkeyTextBox.Text,
            PasteLastHotkeyTextBox.Text,
            CopyLastHotkeyTextBox.Text,
            RecordUnpolishedHotkeyTextBox.Text,
            RecordTranslateHotkeyTextBox.Text);
        return
        [
            (HotkeyTextBox, roles[0].Role),
            (RecordUnpolishedHotkeyTextBox, roles[1].Role),
            (RecordTranslateHotkeyTextBox, roles[2].Role),
            (CancelHotkeyTextBox, roles[3].Role),
            (QuickAddHotkeyTextBox, roles[4].Role),
            (PasteLastHotkeyTextBox, roles[5].Role),
            (CopyLastHotkeyTextBox, roles[6].Role),
        ];
    }

    internal void HotkeyBoxTextChanged(object sender, TextChangedEventArgs e) => RefreshKeybindConflicts();

    /// <summary>Names a clash while it is being made, not when Save refuses it.</summary>
    /// <remarks>
    /// SAVE ALREADY REFUSED A CLASH, so nothing broken could reach the settings file, and that is
    /// why this reads as polish rather than a fix. It is not: a rule enforced only at the last
    /// possible moment lets someone set a shortcut, watch two fields sit there agreeing with each
    /// other, and be told no after they commit. Both paths now ask the same detector, so the
    /// warning and the refusal cannot come to different conclusions.
    /// </remarks>
    private void RefreshKeybindConflicts()
    {
        if (_isUpdatingCaptureDisplay
            || !IsSettingsPageLoaded
            || HotkeyTextBox is null
            || RecordUnpolishedHotkeyTextBox is null
            || RecordTranslateHotkeyTextBox is null
            || CancelHotkeyTextBox is null
            || QuickAddHotkeyTextBox is null
            || PasteLastHotkeyTextBox is null
            || CopyLastHotkeyTextBox is null)
        {
            return;
        }

        // No existence guard: every field here is built by InitializeComponent, and the only two
        // callers are a change event and the Save button, both of which run after it. Settings
        // load fills the three fields one at a time, which is harmless - a field still holding
        // its empty starting value does not collide with anything.
        var (fields, clashes, systemConflicts, guilty) = EvaluateKeybindConflicts();
        var taken = TakenShortcutSentences();

        foreach (var field in fields)
        {
            if (ReferenceEquals(field.Box, _capturingBox))
            {
                field.Box.BorderBrush = KeybindListeningProbe.Background;
            }
            else if (guilty.Contains(field.Role) || taken.Any(row => ReferenceEquals(row.Box, field.Box)))
            {
                // Read off a probe element rather than Application.Current.Resources, because the
                // error brush lives in a theme dictionary: indexing the app resources for one
                // throws, and a brush captured once would keep the old theme's colour after a
                // switch. The probe carries a ThemeResource, so it follows the theme for free.
                field.Box.BorderBrush = KeybindErrorProbe.Background;
            }
            else
            {
                // ClearValue rather than null: a null brush is an invisible border, not the
                // theme's border, so the field would silently lose its outline once fixed.
                field.Box.ClearValue(Control.BorderBrushProperty);
            }
        }

        // A taken key of the recording card is named on that card; the others under the last card, beside their rows.
        TextBox[] recordingCard = [HotkeyTextBox, RecordUnpolishedHotkeyTextBox, RecordTranslateHotkeyTextBox, CancelHotkeyTextBox];
        var onCard = string.Join(" ", taken.Where(row => recordingCard.Contains(row.Box)).Select(row => row.Sentence));
        SetLiveRegion(RecordingCardTakenText, onCard, onCard.Length == 0 ? Visibility.Collapsed : Visibility.Visible);

        var clashMessage = HotkeyConflictDetector.Describe(clashes);
        var systemMessage = HotkeyConflictDetector.DescribeSystemConflicts(systemConflicts);
        var combinedMessage = string.Join(" ", new[] { clashMessage, systemMessage }
            .Concat(taken.Where(row => !recordingCard.Contains(row.Box)).Select(row => row.Sentence))
            .Where(s => !string.IsNullOrEmpty(s)));
        SetLiveRegion(
            KeybindConflictText,
            combinedMessage,
            string.IsNullOrEmpty(combinedMessage) ? Visibility.Collapsed : Visibility.Visible);
        HandsFreeGestureButton.Visibility = string.Equals(
            HotkeyTextBox.Text.Trim(),
            HandsFreeRecordBinding.Suggested,
            StringComparison.OrdinalIgnoreCase)
                ? Visibility.Collapsed
                : Visibility.Visible;
        UpdateRecordingShortcutSummary(guilty.Contains(fields[0].Role));
    }

    private void UpdateRecordingShortcutSummary(bool? hasRecordingConflictOverride = null)
    {
        if (!IsSettingsPageLoaded || RecordingShortcutSummaryText is null || HotkeyTextBox is null)
        {
            return;
        }

        // While its box says "Listening..." the row keeps the sentence it had.
        if (_capturingSlot == KeybindCaptureSlot.Recording)
        {
            return;
        }

        var hasConflict = (hasRecordingConflictOverride ?? IsRecordingShortcutConflicted()) ||
            (_takenShortcuts.ContainsKey(GeneralShortcutField.Recording) &&
                TakenShortcutSentences().Any(row => ReferenceEquals(row.Box, HotkeyTextBox)));
        if (hasConflict)
        {
            RecordingShortcutSummaryText.Text = RecordingGuideCopy.ConflictShortcutPrompt;
            return;
        }

        var mode = _recordingModeIndex == 1
            ? DictationRecordingMode.Toggle
            : DictationRecordingMode.PushToTalk;
        RecordingShortcutSummaryText.Text = RecordingGuideCopy.DescribeRecordingShortcut(mode, HotkeyTextBox.Text);
    }

    private bool IsRecordingShortcutConflicted()
    {
        if (RecordUnpolishedHotkeyTextBox is null
            || RecordTranslateHotkeyTextBox is null
            || CancelHotkeyTextBox is null
            || QuickAddHotkeyTextBox is null
            || PasteLastHotkeyTextBox is null
            || CopyLastHotkeyTextBox is null)
        {
            return false;
        }

        var (fields, _, _, guilty) = EvaluateKeybindConflicts();
        return guilty.Contains(fields[0].Role);
    }

    private (
        (TextBox Box, string Role)[] Fields,
        IReadOnlyList<HotkeyConflictDetector.Clash> Clashes,
        IReadOnlyList<SystemConflict> SystemConflicts,
        HashSet<string> Guilty) EvaluateKeybindConflicts()
    {
        var fields = KeybindFields();
        var roleBindings = fields.Select(field => (field.Role, field.Box.Text)).ToArray();
        var clashes = HotkeyConflictDetector.Find(roleBindings);
        var systemConflicts = HotkeyConflictDetector.FindSystemConflicts(roleBindings);
        var guilty = clashes
            .SelectMany(clash => new[] { clash.FirstRole, clash.SecondRole })
            .Concat(systemConflicts
                .Where(conflict => conflict.Severity == SystemShortcutConflictSeverity.Blocked)
                .Select(conflict => conflict.Role))
            .ToHashSet(StringComparer.Ordinal);
        return (fields, clashes, systemConflicts, guilty);
    }

    /// <summary>While a recording runs the hook has the keys, and the box only keeps them from itself.</summary>
    /// <remarks>
    /// OTHERWISE THEY PASS: a box that merely has the focus records nothing, so Tab moves on and the next key never
    /// becomes a global shortcut. A recording starts with Change, or a click on the box. Ref: #660.
    /// </remarks>
    internal void HotkeyBoxKeyDown(object sender, KeyRoutedEventArgs e) => e.Handled = _keybindCaptureSession is not null;

    /// <summary>The modifiers the keyboard state says are down right now, sides folded together.</summary>
    private static HotkeyModifiers HeldModifierSet()
    {
        var held = HotkeyModifiers.None;
        if (IsHeld(VirtualKey.Control))
        {
            held |= HotkeyModifiers.Control;
        }

        if (IsHeld(VirtualKey.Menu))
        {
            held |= HotkeyModifiers.Alt;
        }

        if (IsHeld(VirtualKey.Shift))
        {
            held |= HotkeyModifiers.Shift;
        }

        if (IsHeld(VirtualKey.LeftWindows) || IsHeld(VirtualKey.RightWindows))
        {
            held |= HotkeyModifiers.Windows;
        }

        return held;
    }

    /// <summary>The modifier a key is, for the key this event is about, whatever the state has caught up with.</summary>
    private static HotkeyModifiers ModifierFlagOf(VirtualKey key) => key switch
    {
        VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl => HotkeyModifiers.Control,
        VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu => HotkeyModifiers.Alt,
        VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift => HotkeyModifiers.Shift,
        VirtualKey.LeftWindows or VirtualKey.RightWindows => HotkeyModifiers.Windows,
        _ => HotkeyModifiers.None,
    };

    private static bool IsHeld(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
}
