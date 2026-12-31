using System.Numerics;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Core.Input;

public enum KeybindCaptureStatus
{
    Listening,
    Committed,
    Cancelled,
    InvalidAttempt,
}

public readonly record struct KeybindCaptureStepResult(
    KeybindCaptureStatus Status,
    string? GestureText = null,
    string? HintMessage = null);

/// <summary>
/// Pure, UI-free state machine that turns low-level key down/up events into a validated keybind gesture.
/// </summary>
public sealed class KeybindCaptureStateMachine
{
    private const uint VirtualKeyRightButton = 0x02;
    private const uint VirtualKeyMiddleButton = 0x04;
    private const uint VirtualKeyBackButton = 0x05;
    private const uint VirtualKeyForwardButton = 0x06;
    private const uint VirtualKeyBackspace = 0x08;
    private const uint VirtualKeyTab = 0x09;
    private const uint VirtualKeySpace = 0x20;
    private const uint VirtualKeyShift = 0x10;
    private const uint VirtualKeyControl = 0x11;
    private const uint VirtualKeyAlt = 0x12;
    private const uint VirtualKeyEscape = 0x1B;
    private const uint VirtualKeyLeftShift = 0xA0;
    private const uint VirtualKeyRightShift = 0xA1;
    private const uint VirtualKeyLeftControl = 0xA2;
    private const uint VirtualKeyRightControl = 0xA3;
    private const uint VirtualKeyLeftAlt = 0xA4;
    private const uint VirtualKeyRightAlt = 0xA5;
    private const uint VirtualKeyLeftWindows = 0x5B;
    private const uint VirtualKeyRightWindows = 0x5C;

    private readonly bool _allowModifierOnly;
    private readonly bool _allowEscapeAsBinding;
    private readonly bool _allowClear;
    private readonly Func<string, HotkeyGestureParseResult> _validator;

    private readonly HashSet<uint> _heldModifiers = [];
    private readonly HashSet<uint> _chordModifiers = [];
    private bool _ordinaryKeyPressedInChord;
    private (uint Button, HotkeyModifiers Modifiers)? _sideButtonDown;

    public KeybindCaptureStateMachine(
        bool allowModifierOnly,
        bool allowEscapeAsBinding,
        bool allowClear = false,
        Func<string, HotkeyGestureParseResult>? validator = null)
    {
        _allowModifierOnly = allowModifierOnly;
        _allowEscapeAsBinding = allowEscapeAsBinding;
        _allowClear = allowClear;
        _validator = validator ?? (allowModifierOnly
            ? HotkeyGestureParser.Parse
            : allowClear
                ? HotkeyGestureParser.ParseOneShot
                : HotkeyGestureParser.ParseKeyed);
    }

    public void Reset()
    {
        _heldModifiers.Clear();
        _chordModifiers.Clear();
        _ordinaryKeyPressedInChord = false;
        _sideButtonDown = null;
    }

    public KeybindCaptureStepResult Process(uint virtualKey, bool isKeyDown)
    {
        if (virtualKey is VirtualKeyRightButton or VirtualKeyMiddleButton)
        {
            return isKeyDown
                ? Invalid(Loc.T("Only the side buttons of a mouse can be used. Press a side button, or keys."))
                : new KeybindCaptureStepResult(KeybindCaptureStatus.Listening);
        }

        if (virtualKey is VirtualKeyBackButton or VirtualKeyForwardButton)
        {
            return ProcessSideButton(virtualKey, isKeyDown);
        }

        var canonical = CanonicalModifierKey(virtualKey);
        if (IsModifierKey(canonical))
        {
            return ProcessModifier(canonical, isKeyDown);
        }

        if (!isKeyDown)
        {
            return new KeybindCaptureStepResult(KeybindCaptureStatus.Listening);
        }

        // Tab is how a keyboard user leaves, so it never becomes the shortcut: it ends the recording as Escape does,
        // and in the Cancel slot, where Escape can be chosen, it is the only way out by keyboard. Ref: #660.
        if (virtualKey == VirtualKeyTab || (virtualKey == VirtualKeyEscape && !_allowEscapeAsBinding))
        {
            Reset();
            return new KeybindCaptureStepResult(KeybindCaptureStatus.Cancelled);
        }

        if (virtualKey == VirtualKeyBackspace && _allowClear && _heldModifiers.Count == 0)
        {
            Reset();
            return new KeybindCaptureStepResult(KeybindCaptureStatus.Committed, string.Empty);
        }

        if (_heldModifiers.Count > 0)
        {
            _ordinaryKeyPressedInChord = true;
        }

        if (!TryDescribeOrdinaryKey(virtualKey, out var keyName))
        {
            return new KeybindCaptureStepResult(
                KeybindCaptureStatus.InvalidAttempt,
                HintMessage: Loc.T("That key is not supported as a shortcut. Use a function key, or add Ctrl, Alt or Win to a letter or number."));
        }

        // A global shortcut on a typing key takes that key from every program. Refused here, where a new one is chosen,
        // and not by the parser, so a shortcut someone already saved keeps working. Ref: #660.
        var modifiers = CurrentModifiers();
        if (modifiers is HotkeyModifiers.None or HotkeyModifiers.Shift &&
            virtualKey is >= 'A' and <= 'Z' or >= '0' and <= '9' or VirtualKeySpace)
        {
            return new KeybindCaptureStepResult(
                KeybindCaptureStatus.InvalidAttempt,
                HintMessage: Loc.T("That key types text. Add Ctrl, Alt or Win, or use a function key."));
        }

        var candidate = new HotkeyGesture(modifiers, keyName).ToString();
        var parsed = _validator(candidate);
        if (parsed.Succeeded && parsed.Gesture is { } gesture)
        {
            Reset();
            return new KeybindCaptureStepResult(KeybindCaptureStatus.Committed, gesture.ToString());
        }

        return new KeybindCaptureStepResult(
            KeybindCaptureStatus.InvalidAttempt,
            HintMessage: Loc.T("Use supported keys such as F8, Escape, or Ctrl+Alt+W."));
    }

    private static KeybindCaptureStepResult Invalid(string hint) =>
        new(KeybindCaptureStatus.InvalidAttempt, HintMessage: hint);

    /// <summary>A side button is chosen when it comes up, with the keys that were held when it went down.</summary>
    private KeybindCaptureStepResult ProcessSideButton(uint button, bool isDown)
    {
        if (isDown)
        {
            if (!_allowModifierOnly)
            {
                return Invalid(Loc.T("A mouse button works only for the recording shortcuts. Press a key or combination such as Ctrl+Alt+W."));
            }

            // Held modifiers belong to this chord now: letting them go first must not read as a modifier shortcut.
            _ordinaryKeyPressedInChord |= _heldModifiers.Count > 0;
            _sideButtonDown = (button, CurrentModifiers());
            return new KeybindCaptureStepResult(KeybindCaptureStatus.Listening);
        }

        if (_sideButtonDown is not { } down || down.Button != button)
        {
            return new KeybindCaptureStepResult(KeybindCaptureStatus.Listening);
        }

        _sideButtonDown = null;
        var name = button == VirtualKeyBackButton ? "MouseBack" : "MouseForward";
        var parsed = _validator(new HotkeyGesture(down.Modifiers, name).ToString());
        if (parsed.Succeeded && parsed.Gesture is { } gesture)
        {
            Reset();
            return new KeybindCaptureStepResult(KeybindCaptureStatus.Committed, gesture.ToString());
        }

        return Invalid(Loc.T("Use supported keys such as F8, Escape, or Ctrl+Alt+W."));
    }

    private KeybindCaptureStepResult ProcessModifier(uint virtualKey, bool isKeyDown)
    {
        if (isKeyDown)
        {
            if (_heldModifiers.Add(virtualKey))
            {
                _chordModifiers.Add(virtualKey);
            }

            return new KeybindCaptureStepResult(KeybindCaptureStatus.Listening);
        }

        _heldModifiers.Remove(virtualKey);
        if (_heldModifiers.Count > 0 || _chordModifiers.Count == 0)
        {
            return new KeybindCaptureStepResult(KeybindCaptureStatus.Listening);
        }

        var chord = _chordModifiers.ToArray();
        var hadOrdinaryKey = _ordinaryKeyPressedInChord;
        _chordModifiers.Clear();
        _ordinaryKeyPressedInChord = false;

        if (hadOrdinaryKey)
        {
            return new KeybindCaptureStepResult(KeybindCaptureStatus.Listening);
        }

        if (!_allowModifierOnly)
        {
            return new KeybindCaptureStepResult(
                KeybindCaptureStatus.InvalidAttempt,
                HintMessage: Loc.T("Modifier-only shortcuts work only for the recording shortcuts. Press a key or combination such as F8 or Ctrl+Alt+W."));
        }

        if (chord.Length == 1 && TryDescribeSidedModifier(chord[0], out var singleModifierName))
        {
            var singleParsed = _validator(singleModifierName);
            if (singleParsed.Succeeded && singleParsed.Gesture is { } singleGesture)
            {
                return new KeybindCaptureStepResult(KeybindCaptureStatus.Committed, singleGesture.ToString());
            }

            return new KeybindCaptureStepResult(
                KeybindCaptureStatus.InvalidAttempt,
                HintMessage: Loc.T("That modifier cannot be used as a shortcut."));
        }

        var chordModifiers = CombineModifiers(chord);
        if (BitOperations.PopCount((uint)chordModifiers) < 2)
        {
            return new KeybindCaptureStepResult(
                KeybindCaptureStatus.InvalidAttempt,
                HintMessage: Loc.T("Press two different modifiers such as Ctrl+Win, or a single modifier key."));
        }

        var chordText = new HotkeyGesture(chordModifiers, string.Empty).ToString();
        var chordParsed = _validator(chordText);
        if (chordParsed.Succeeded && chordParsed.Gesture is { } chordGesture)
        {
            return new KeybindCaptureStepResult(KeybindCaptureStatus.Committed, chordGesture.ToString());
        }

        return new KeybindCaptureStepResult(
            KeybindCaptureStatus.InvalidAttempt,
            HintMessage: Loc.T("Windows uses Ctrl+Alt and Alt+Shift for typing and keyboard layouts, and on many keyboards Right Alt sends Ctrl+Alt. Try Ctrl+Win, Alt+Win or RightCtrl, or add a key such as Ctrl+Alt+W."));
    }

    private HotkeyModifiers CurrentModifiers() => CombineModifiers(_heldModifiers);

    private static HotkeyModifiers CombineModifiers(IEnumerable<uint> keys)
    {
        var modifiers = HotkeyModifiers.None;
        foreach (var key in keys)
        {
            modifiers |= ModifierFlagOf(key);
        }

        return modifiers;
    }

    private static uint CanonicalModifierKey(uint virtualKey) => virtualKey switch
    {
        VirtualKeyShift => VirtualKeyLeftShift,
        VirtualKeyControl => VirtualKeyLeftControl,
        VirtualKeyAlt => VirtualKeyLeftAlt,
        _ => virtualKey,
    };

    private static bool IsModifierKey(uint virtualKey) => virtualKey is
        VirtualKeyLeftShift or VirtualKeyRightShift or
        VirtualKeyLeftControl or VirtualKeyRightControl or
        VirtualKeyLeftAlt or VirtualKeyRightAlt or
        VirtualKeyLeftWindows or VirtualKeyRightWindows;

    private static HotkeyModifiers ModifierFlagOf(uint virtualKey) => virtualKey switch
    {
        VirtualKeyLeftShift or VirtualKeyRightShift => HotkeyModifiers.Shift,
        VirtualKeyLeftControl or VirtualKeyRightControl => HotkeyModifiers.Control,
        VirtualKeyLeftAlt or VirtualKeyRightAlt => HotkeyModifiers.Alt,
        VirtualKeyLeftWindows or VirtualKeyRightWindows => HotkeyModifiers.Windows,
        _ => HotkeyModifiers.None,
    };

    private static bool TryDescribeSidedModifier(uint virtualKey, out string name)
    {
        name = virtualKey switch
        {
            VirtualKeyLeftControl => "LeftCtrl",
            VirtualKeyRightControl => "RightCtrl",
            VirtualKeyLeftAlt => "LeftAlt",
            VirtualKeyRightAlt => "RightAlt",
            VirtualKeyLeftShift => "LeftShift",
            VirtualKeyRightShift => "RightShift",
            VirtualKeyLeftWindows => "LeftWin",
            VirtualKeyRightWindows => "RightWin",
            _ => string.Empty,
        };
        return name.Length > 0;
    }

    private static bool TryDescribeOrdinaryKey(uint virtualKey, out string key)
    {
        if (virtualKey is >= 'A' and <= 'Z' or >= '0' and <= '9')
        {
            key = ((char)virtualKey).ToString();
            return true;
        }

        if (virtualKey is >= 0x70 and <= 0x87)
        {
            key = $"F{virtualKey - 0x70 + 1}";
            return true;
        }

        key = virtualKey switch
        {
            0x20 => "Space",
            0x2D => "Insert",
            0x2E => "Delete",
            0x24 => "Home",
            0x23 => "End",
            0x21 => "PageUp",
            0x22 => "PageDown",
            0x13 => "Pause",
            0x91 => "ScrollLock",
            0x1B => "Escape",
            _ => string.Empty,
        };
        return key.Length > 0;
    }
}
