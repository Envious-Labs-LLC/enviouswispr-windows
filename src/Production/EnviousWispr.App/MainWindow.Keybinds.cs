using System.ComponentModel;
using EnviousWispr.App.Controls;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Localization;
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
    private ShortcutField? _capturingField;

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
    /// Raised true while a keybind field is listening for keys, false the moment it is not.
    /// </summary>
    /// <remarks>
    /// Pressing the recording key inside its own capture field started a real recording, because
    /// the system-wide hook sees the key before this window does and marking the routed event
    /// handled has no bearing on it. So the fix cannot live in the field's key handler at all -
    /// the hook has to be told to stand down. A field that only has the focus listens to nothing,
    /// so the recording key still records there.
    ///
    /// Closing the window raises false as well. A field that was still listening when the
    /// window went away would otherwise leave the hook standing down with no field on screen to
    /// clear it, and dictation would stop working with nothing on screen to explain it.
    /// </remarks>
    public event Action<bool>? KeybindCaptureActiveChanged;

    public void SetHotkeyReady(string gesture, DictationRecordingMode recordingMode)
    {
        // One shortcut phrase, used on screen and in the tray, so the two cannot drift apart.
        var shortcut = recordingMode == DictationRecordingMode.PushToTalk
            ? Loc.Format("Hold {0}", HotkeyGestureText.Readable(gesture))
            : Loc.Format("Toggle with {0}", HotkeyGestureText.Readable(gesture));
        ObserveRecordingKeyForOnboarding(gesture, recordingMode);
        // A full stop rather than a middle dot. The tray tooltip is a SENTENCE - it has no
        // layout to separate, and a screen reader either announces a middle dot literally or
        // drops it. Text that is laid out on screen may still use one; this is not.
        SessionStatusChanged?.Invoke(DictationStatus.Quiet(Loc.Format("ready. {0}", shortcut)));
    }

    public void SetHotkeyUnavailable(string status)
    {
        ObserveRecordingKeyProblemForOnboarding(status);
        // AN ERROR FOR THE TRAY, WHICH IS THE ONLY PLACE IT SHOWS. The recording key not being
        // available means the app cannot be used at all, and unlike a pill the icon stays. It
        // raises no pill, because SetSessionStatus is not on this path.
        SessionStatusChanged?.Invoke(DictationStatus.Error(Loc.T("shortcut unavailable")));
    }

    /// <summary>Names each shortcut another program holds, under the shortcuts, until it is changed or comes free.</summary>
    public void SetTakenShortcuts(IReadOnlyDictionary<GeneralShortcutField, string> taken)
    {
        ArgumentNullException.ThrowIfNull(taken);
        _takenShortcuts = taken;
        RefreshKeybindConflicts();
    }

    /// <summary>The Mac's sentence for each, said only while its field still holds the refused key.</summary>
    private (ShortcutField Box, string Sentence)[] TakenShortcutSentences()
    {
        (GeneralShortcutField Field, ShortcutField Box, string Start, bool WhileRecording)[] rows =
        [
            (GeneralShortcutField.Recording, ChangeHotkeyButton, Loc.T("The recording keybind"), false),
            (GeneralShortcutField.Cancel, ChangeCancelHotkeyButton, Loc.T("The cancel keybind"), true),
            (GeneralShortcutField.QuickAdd, ChangeQuickAddHotkeyButton, Loc.T("Add selected word to Dictionary"), false),
            (GeneralShortcutField.PasteLast, ChangePasteLastHotkeyButton, Loc.T("Paste last dictation"), false),
            (GeneralShortcutField.CopyLast, ChangeCopyLastHotkeyButton, Loc.T("Copy last dictation"), false),
            (GeneralShortcutField.RecordUnpolished, ChangeRecordUnpolishedHotkeyButton, Loc.T("Record without AI Polish"), false),
            (GeneralShortcutField.RecordTranslate, ChangeRecordTranslateHotkeyButton, Loc.T("Record and translate"), false),
        ];
        return rows
            .Where(row => _takenShortcuts.TryGetValue(row.Field, out var keys) &&
                string.Equals(row.Box.Shortcut.Trim(), keys.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(row => (row.Box,
                row.WhileRecording
                    ? Loc.Format("{0} ({1}) isn't working while you're recording. Windows says this key combination is already taken. Choose another.", row.Start, HotkeyGestureText.Spoken(row.Box.Shortcut))
                    : Loc.Format("{0} ({1}) isn't working. Windows says this key combination is already taken. Choose another.", row.Start, HotkeyGestureText.Spoken(row.Box.Shortcut))))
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
        ChangeHotkeyButton.Shortcut = HandsFreeRecordBinding.Suggested;
        ChangeHotkeyButton.Focus(FocusState.Programmatic);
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

    internal void ShortcutField_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ShortcutField { Tag: string tag } field ||
            !Enum.TryParse<KeybindCaptureSlot>(tag, out var slot))
        {
            return;
        }

        if (slot == KeybindCaptureSlot.RecordTranslate && !EvaluateRecordTranslateAvailabilityForUi().IsAvailable)
        {
            if (!string.IsNullOrWhiteSpace(field.Shortcut))
            {
                CancelKeybindCapture();
                field.Shortcut = string.Empty;
                _ = TriggerAutoSaveAsync();
            }

            UpdateRecordTranslateAvailabilityUi();
            return;
        }

        if (_capturingSlot == slot)
        {
            CancelKeybindCaptureOnRequest();
            return;
        }

        StartKeybindCapture(slot, field);
    }

    private void StartKeybindCapture(KeybindCaptureSlot slot, ShortcutField field)
    {
        if (_currentOverlayState is DictationOverlayState.Recording or DictationOverlayState.Processing)
        {
            ShowKeybindCaptureHint(slot, Loc.T("Stop the current recording before changing shortcuts."));
            return;
        }

        CancelKeybindCapture();

        _capturingSlot = slot;
        _capturingField = field;
        KeybindCaptureActiveChanged?.Invoke(true);

        field.IsListening = true;
        ClearKeybindCaptureHints();
        field.Focus(FocusState.Programmatic);

        try
        {
            _keybindCaptureSession = new WindowsKeybindCaptureSession(
                allowModifierOnly: slot is KeybindCaptureSlot.Recording
                    or KeybindCaptureSlot.RecordUnpolished
                    or KeybindCaptureSlot.RecordTranslate,
                allowEscapeAsBinding: field.AcceptsEscape,
                allowClear: slot is KeybindCaptureSlot.PasteLast
                    or KeybindCaptureSlot.CopyLast
                    or KeybindCaptureSlot.RecordUnpolished
                    or KeybindCaptureSlot.RecordTranslate,
                onCommitted: gestureText => CompleteKeybindCapture(slot, gestureText),
                onCancelled: CancelKeybindCaptureOnRequest,
                onInvalidAttempt: hint => ShowKeybindCaptureHint(slot, hint),
                dispatchToUi: action => DispatcherQueue.TryEnqueue(() => action()));
            Speak(field, Loc.Format("Press keys. {0}.", field.ListeningHint));
        }
        catch (Win32Exception)
        {
            CancelKeybindCapture();
            ShowKeybindCaptureHint(slot, Loc.T("Could not start keyboard capture. Try again."));
        }
    }

    private void CompleteKeybindCapture(KeybindCaptureSlot slot, string gestureText)
    {
        if (_capturingSlot != slot || _capturingField is not { } field)
        {
            return;
        }

        StopKeybindCaptureSession();
        field.Shortcut = gestureText;
        RefreshKeybindConflicts();
        KeybindCaptureActiveChanged?.Invoke(false);
        Speak(field, gestureText.Length == 0 ? Loc.T("Shortcut cleared") : HotkeyGestureText.Readable(gestureText));
        _ = TriggerAutoSaveAsync();
    }

    /// <summary>The person asked to stop. The focus stays where it is, so a screen reader would say nothing by itself.</summary>
    private void CancelKeybindCaptureOnRequest()
    {
        var field = _capturingField;
        CancelKeybindCapture();
        if (field is not null)
        {
            Speak(field, Loc.T("Cancelled. Shortcut not changed."));
        }
    }

    private void CancelKeybindCapture()
    {
        StopKeybindCaptureSession();
        KeybindCaptureActiveChanged?.Invoke(false);
    }

    private void StopKeybindCaptureSession()
    {
        _keybindCaptureSession?.Dispose();
        _keybindCaptureSession = null;

        if (_capturingField is not { } field)
        {
            return;
        }

        field.IsListening = false;
        _capturingSlot = null;
        _capturingField = null;
        ClearKeybindCaptureHints();
    }

    /// <summary>Written in the card that holds the field, where the person is looking.</summary>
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
            Loc.Format("Seconds of silence before stopping, {0}", formatted));
    }

    /// <summary>The five shortcut fields with the roles the presenter's Save checks them under: the live warning and the refusal share one detector and one set of names.</summary>
    private (ShortcutField Box, string Role)[] KeybindFields()
    {
        var roles = SettingsPresenter.ShortcutRoles(
            ChangeHotkeyButton.Shortcut,
            ChangeCancelHotkeyButton.Shortcut,
            ChangeQuickAddHotkeyButton.Shortcut,
            ChangePasteLastHotkeyButton.Shortcut,
            ChangeCopyLastHotkeyButton.Shortcut,
            ChangeRecordUnpolishedHotkeyButton.Shortcut,
            ChangeRecordTranslateHotkeyButton.Shortcut);
        return
        [
            (ChangeHotkeyButton, roles[0].Role),
            (ChangeRecordUnpolishedHotkeyButton, roles[1].Role),
            (ChangeRecordTranslateHotkeyButton, roles[2].Role),
            (ChangeCancelHotkeyButton, roles[3].Role),
            (ChangeQuickAddHotkeyButton, roles[4].Role),
            (ChangePasteLastHotkeyButton, roles[5].Role),
            (ChangeCopyLastHotkeyButton, roles[6].Role),
        ];
    }

    /// <summary>Once the fields are all filled: loading the settings sets them one at a time.</summary>
    internal void ShortcutField_ShortcutChanged(object? sender, EventArgs e) =>
        DispatcherQueue?.TryEnqueue(RefreshKeybindConflicts);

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
        if (!IsSettingsPageLoaded
            || ChangeHotkeyButton is null
            || ChangeRecordUnpolishedHotkeyButton is null
            || ChangeRecordTranslateHotkeyButton is null
            || ChangeCancelHotkeyButton is null
            || ChangeQuickAddHotkeyButton is null
            || ChangePasteLastHotkeyButton is null
            || ChangeCopyLastHotkeyButton is null)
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
            field.Box.HasProblem = guilty.Contains(field.Role) || taken.Any(row => ReferenceEquals(row.Box, field.Box));
        }

        // A taken key of the recording card is named on that card; the others under the last card, beside their rows.
        ShortcutField[] recordingCard = [ChangeHotkeyButton, ChangeRecordUnpolishedHotkeyButton, ChangeRecordTranslateHotkeyButton, ChangeCancelHotkeyButton];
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
            ChangeHotkeyButton.Shortcut.Trim(),
            HandsFreeRecordBinding.Suggested,
            StringComparison.OrdinalIgnoreCase)
                ? Visibility.Collapsed
                : Visibility.Visible;
        UpdateRecordingShortcutSummary(guilty.Contains(fields[0].Role));
    }

    private void UpdateRecordingShortcutSummary(bool? hasRecordingConflictOverride = null)
    {
        if (!IsSettingsPageLoaded || RecordingShortcutSummaryText is null || ChangeHotkeyButton is null)
        {
            return;
        }

        var hasConflict = (hasRecordingConflictOverride ?? IsRecordingShortcutConflicted()) ||
            (_takenShortcuts.ContainsKey(GeneralShortcutField.Recording) &&
                TakenShortcutSentences().Any(row => ReferenceEquals(row.Box, ChangeHotkeyButton)));
        if (hasConflict)
        {
            RecordingShortcutSummaryText.Text = RecordingGuideCopy.ConflictShortcutPrompt;
            return;
        }

        var mode = _recordingModeIndex == 1
            ? DictationRecordingMode.Toggle
            : DictationRecordingMode.PushToTalk;
        RecordingShortcutSummaryText.Text = RecordingGuideCopy.DescribeRecordingShortcut(mode, ChangeHotkeyButton.Shortcut);
    }

    private bool IsRecordingShortcutConflicted()
    {
        if (ChangeRecordUnpolishedHotkeyButton is null
            || ChangeRecordTranslateHotkeyButton is null
            || ChangeCancelHotkeyButton is null
            || ChangeQuickAddHotkeyButton is null
            || ChangePasteLastHotkeyButton is null
            || ChangeCopyLastHotkeyButton is null)
        {
            return false;
        }

        var (fields, _, _, guilty) = EvaluateKeybindConflicts();
        return guilty.Contains(fields[0].Role);
    }

    private (
        (ShortcutField Box, string Role)[] Fields,
        IReadOnlyList<HotkeyConflictDetector.Clash> Clashes,
        IReadOnlyList<SystemConflict> SystemConflicts,
        HashSet<string> Guilty) EvaluateKeybindConflicts()
    {
        var fields = KeybindFields();
        var roleBindings = fields.Select(field => (field.Role, field.Box.Shortcut)).ToArray();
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
