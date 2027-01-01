using EnviousWispr.Core.Input;
using System.Diagnostics;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Services.Input;

/// <param name="MaskMenuKey">
/// The press consumed a key while Alt or Win was held, so Windows must be told something happened between that
/// modifier's press and release: otherwise releasing Alt opens a menu, Win opens Start, and Alt+Shift switches the
/// keyboard layout. The hook answers it by sending one unassigned key (VK 0xE8). Ref: #206.
/// </param>
internal readonly record struct HotkeyEdgeDecision(
    bool Consume,
    PushToTalkSignal? Signal = null,
    bool MaskMenuKey = false,
    bool IsHandsFree = false,
    bool ArmPasteLastTarget = false,
    DictationRecordRole RecordRole = DictationRecordRole.Primary,
    TimeSpan HoldDurationOffset = default);

internal readonly record struct HotkeyBinding(uint VirtualKey, HotkeyModifiers Modifiers);

internal sealed class HotkeyEdgeTracker
{
    internal const uint EscapeVirtualKey = 0x1B;
    private const uint FirstInputMethodKey = 0xF0;
    private const uint LastInputMethodKey = 0xF6;
    internal const uint SpaceVirtualKey = 0x20;

    private readonly object _sync = new();
    private readonly HotkeyBinding _cancel;
    private readonly HotkeyBinding _quickAdd;
    private readonly Func<uint, HotkeyModifiers, bool>? _typesCharacter;
    private readonly OneShotBinding? _pasteLast;
    private readonly OneShotBinding? _copyLast;
    private readonly DictationRecordingMode _recordingMode;
    private readonly RecordTrack _primaryTrack;
    private readonly RecordTrack? _unpolishedTrack;
    private readonly RecordTrack? _translateTrack;
    private readonly List<RecordTrack> _recordTracks;
    private bool _recordTranslateEligible;
    private RecordTrack? _activeRecordTrack;
    private RecordTrack? _crossKeyStopTrack;
    private RecordTrack? _pendingChordTrack;
    private TimeSpan _pendingChordUntil;
    private bool _cancelHeld;
    private bool _quickAddHeld;
    private bool _recordingActive;
    private bool _cancelArmed;
    private bool _pasteWaitArmed;
    private bool _cancelledUntilRecordRelease;
    private bool _capturingKeybind;
    private bool _suppressedSpaceKey;
    /// <summary>Ordinary keys seen down and not yet up, each with when its latest key-down (a press or a repeat) came.</summary>
    private readonly Dictionary<uint, TimeSpan> _heldOrdinaryKeys = [];

    private readonly Func<TimeSpan> _now;

    public HotkeyEdgeTracker(uint triggerVirtualKey, HotkeyModifiers requiredModifiers)
        : this(
            new HotkeyBinding(triggerVirtualKey, requiredModifiers),
            new HotkeyBinding(EscapeVirtualKey, HotkeyModifiers.None),
            new HotkeyBinding('W', HotkeyModifiers.Control | HotkeyModifiers.Alt),
            DictationRecordingMode.PushToTalk)
    {
    }

    /// <param name="typesCharacter">
    /// Whether a key with the modifiers held types a character in the layout the person is typing in; a
    /// Ctrl+Alt binding then stands aside (see <see cref="IsTypingChord"/>). Null answers never, which is
    /// what a test that is not about layouts wants; the hook always passes the real question.
    /// </param>
    public HotkeyEdgeTracker(
        HotkeyBinding record,
        HotkeyBinding cancel,
        HotkeyBinding quickAdd,
        DictationRecordingMode recordingMode,
        Func<uint, HotkeyModifiers, bool>? typesCharacter = null,
        HotkeyBinding? pasteLast = null,
        HotkeyBinding? copyLast = null,
        HotkeyBinding? recordUnpolished = null,
        HotkeyBinding? recordTranslate = null,
        bool recordTranslateEligible = false,
        Func<TimeSpan>? clock = null)
    {
        var stopwatch = Stopwatch.StartNew();
        _now = clock ?? (() => stopwatch.Elapsed);
        _typesCharacter = typesCharacter;
        _pasteLast = pasteLast is { } paste ? new OneShotBinding(paste, PushToTalkSignal.PasteLast) : null;
        _copyLast = copyLast is { } copy ? new OneShotBinding(copy, PushToTalkSignal.CopyLast) : null;
        _cancel = cancel;
        _quickAdd = quickAdd;
        _recordingMode = recordingMode;
        _recordTranslateEligible = recordTranslateEligible;

        _primaryTrack = new RecordTrack(DictationRecordRole.Primary, record, recordingMode);
        _unpolishedTrack = recordUnpolished is { } unpolished && IsConfigured(unpolished)
            ? new RecordTrack(DictationRecordRole.RecordUnpolished, unpolished, recordingMode)
            : null;
        _translateTrack = recordTranslate is { } translate && IsConfigured(translate)
            ? new RecordTrack(DictationRecordRole.RecordTranslate, translate, recordingMode)
            : null;

        var tracks = new List<RecordTrack>(3) { _primaryTrack };
        if (_unpolishedTrack is not null)
        {
            tracks.Add(_unpolishedTrack);
        }

        if (_translateTrack is not null)
        {
            tracks.Add(_translateTrack);
        }

        _recordTracks = tracks;
    }

    private static bool IsConfigured(HotkeyBinding binding) =>
        binding.VirtualKey != 0 || binding.Modifiers != HotkeyModifiers.None;

    private bool IsTrackArmed(RecordTrack track) =>
        track.Role != DictationRecordRole.RecordTranslate ||
        _recordTranslateEligible ||
        ReferenceEquals(track, _activeRecordTrack);

    private bool IsHandsFreeActive() =>
        _recordingMode == DictationRecordingMode.Toggle ||
        (_activeRecordTrack?.Gesture?.IsRecordingHandsFree ?? false) ||
        (_recordingActive && _activeRecordTrack is null);

    /// <summary>
    /// Stands in for "the whole bound modifier set" so one policy handles both shapes.
    /// </summary>
    /// <remarks>
    /// Zero is never a real virtual key, and a modifier SET has no single key to name. Translating
    /// "the set became complete" into a press of this sentinel means the gesture policy does not
    /// need to know the difference, and there is one implementation of hold-versus-tap rather than
    /// two that can drift apart.
    /// </remarks>
    private const uint ModifierSetSentinel = 0;

    /// <summary>The two side buttons of a mouse, which a recording shortcut may use. Ref: #835.</summary>
    internal static bool IsSideButton(uint virtualKey) =>
        virtualKey is WindowsSideButtonHook.BackButton or WindowsSideButtonHook.ForwardButton;

    /// <summary>Whether a recording shortcut uses this side button.</summary>
    public bool BindsSideButton(uint virtualKey) =>
        IsSideButton(virtualKey) && _recordTracks.Any(track => track.Binding.VirtualKey == virtualKey);

    /// <summary>One edge of a side button that a recording shortcut uses.</summary>
    /// <remarks>
    /// A BUTTON IS TAKEN, WHERE A SIDED MODIFIER IS NOT. The program under the pointer would act on it and go Back, so a
    /// press the shortcut asks for is kept even when all it does is open a gesture, and so is one that stops a
    /// recording. A press with other keys held that nothing asks for goes on to the program.
    ///
    /// A SECOND PRESS WITHOUT A RELEASE MEANS THE RELEASE WAS LOST, to a permission prompt or a locked screen, because
    /// a mouse button does not repeat. It ends the recording the first press began and starts nothing.
    /// </remarks>
    public HotkeyEdgeDecision ProcessSideButton(
        uint virtualKey,
        bool isKeyDown,
        HotkeyModifiers activeModifiers,
        HotkeyModifiers? gestureModifiers = null)
    {
        lock (_sync)
        {
            if (!isKeyDown)
            {
                return Process(virtualKey, isKeyDown: false, activeModifiers, gestureModifiers) with { Consume = true };
            }

            if (!BindsSideButton(virtualKey) || (_capturingKeybind && !IsAnythingInFlight()))
            {
                return new HotkeyEdgeDecision(Consume: false);
            }

            var asks = _recordTracks.Any(track =>
                track.Binding.VirtualKey == virtualKey &&
                track.Binding.Modifiers == activeModifiers &&
                IsTrackArmed(track));

            if (_recordTracks.Any(track =>
                    track.Binding.VirtualKey == virtualKey && (track.Gesture?.IsBoundKeyDown ?? track.KeyHeld)))
            {
                var released = Process(virtualKey, isKeyDown: false, activeModifiers, gestureModifiers);
                if (released.Signal == PushToTalkSignal.Released && _recordingActive)
                {
                    return released with { Consume = true };
                }
            }

            if (!asks && !IsAnythingInFlight())
            {
                return new HotkeyEdgeDecision(Consume: false);
            }

            var decision = Process(virtualKey, isKeyDown: true, activeModifiers, gestureModifiers);
            return decision with { Consume = asks || decision.Consume || decision.Signal is not null };
        }
    }

    /// <summary>The virtual keys that are modifiers, either side.</summary>
    internal static bool IsModifierKey(uint virtualKey) => virtualKey is
        0xA0 or 0xA1 or   // left and right Shift
        0xA2 or 0xA3 or   // left and right Control
        0xA4 or 0xA5 or   // left and right Alt
        0x5B or 0x5C;     // left and right Windows

    /// <summary>Which modifier flag Windows raises while one sided modifier key is held.</summary>
    private static HotkeyModifiers ModifierSuppliedBy(uint virtualKey) => virtualKey switch
    {
        0xA0 or 0xA1 => HotkeyModifiers.Shift,
        0xA2 or 0xA3 => HotkeyModifiers.Control,
        0xA4 or 0xA5 => HotkeyModifiers.Alt,
        0x5B or 0x5C => HotkeyModifiers.Windows,
        _ => HotkeyModifiers.None,
    };

    /// <summary>
    /// Whether the keys held right now are the ones a binding asks for, ignoring the record shortcut.
    /// </summary>
    /// <remarks>
    /// THE RECORD KEY'S OWN MODIFIER IS NOT PART OF THE QUESTION WHILE IT IS RECORDING. Escape is
    /// bound with no modifiers, and holding right Control to talk makes Windows report Control on
    /// every key that follows - so an exact match refuses the one key that must always work.
    /// EVERY KIND OF RECORD SHORTCUT DOES THIS: Alt+Space makes Escape arrive as Alt+Escape, which
    /// pasted the words and switched windows. Ref: #796.
    ///
    /// ONLY WHILE THE KEY IS PHYSICALLY HELD, which is not the same as "while a recording is
    /// running". A hands-free recording runs with the key long since released, so masking for the
    /// whole recording turned a deliberate Ctrl+Escape into a bare Escape and cancelled on a
    /// keystroke nobody bound.
    ///
    /// AND ONLY MODIFIERS THE BINDING DOES NOT ASK FOR. Removing Control from what is held breaks a
    /// cancel binding of Ctrl+Escape, which then can never match while right Control is down -
    /// taking the key away from the one person who deliberately chose it.
    /// </remarks>
    private bool ModifiersMatch(HotkeyModifiers active, HotkeyModifiers required)
    {
        var suppliedNow = _recordTracks.Aggregate(
            HotkeyModifiers.None,
            (supplied, track) => track.IsPhysicallyHeld ? supplied | track.SuppliedModifiers : supplied);
        var ignored = suppliedNow & ~required;
        return (active & ~ignored) == required;
    }

    /// <summary>While a paste waits other keys are down by definition, so extra ones do not count; the cancel key's own still must.</summary>
    private bool CancelModifiersMatch(HotkeyModifiers active) =>
        _pasteWaitArmed
            ? (active & _cancel.Modifiers) == _cancel.Modifiers
            : ModifiersMatch(active, _cancel.Modifiers);

    /// <summary>
    /// True on the release of a Ctrl key that records on its own, when nothing else was pressed while it was down: a
    /// shortcut such as Ctrl+C is not one. Called once for every key event, before <see cref="Process"/>.
    /// </summary>
    public bool EndsLoneControlPress(uint virtualKey, bool isKeyDown)
    {
        if (virtualKey == _loneControlKey)
        {
            var ends = !isKeyDown && _loneControlAlone;
            _loneControlKey = isKeyDown ? virtualKey : NoKey;
            return ends;
        }

        if (isKeyDown)
        {
            _loneControlAlone = ModifierSuppliedBy(virtualKey) == HotkeyModifiers.Control &&
                _recordTracks.Any(track => track.Binding == new HotkeyBinding(virtualKey, HotkeyModifiers.None));
            _loneControlKey = _loneControlAlone ? virtualKey : _loneControlKey;
        }

        return false;
    }

    private uint _loneControlKey = NoKey;
    private bool _loneControlAlone;

    public bool UsesAnyGestureTimer =>
        _recordTracks.Any(track => track.UsesGesture);

    public void SetRecordTranslateEligible(bool eligible)
    {
        lock (_sync)
        {
            _recordTranslateEligible = eligible;
            if (!eligible &&
                _crossKeyStopTrack is { Role: DictationRecordRole.RecordTranslate } stopTrack)
            {
                stopTrack.ModifierSetEngaged = false;
                stopTrack.AltMaskSentForPress = false;
                stopTrack.Gesture?.Abandon();
                _crossKeyStopTrack = null;
            }
        }
    }

    public void SetRecordingActive(bool active)
    {
        lock (_sync)
        {
            var wasActive = _recordingActive;
            _recordingActive = active;
            if (!active)
            {
                _activeRecordTrack = null;
                _crossKeyStopTrack?.Gesture?.EndHandsFree();
                _crossKeyStopTrack = null;
                foreach (var track in _recordTracks)
                {
                    track.OwnsActiveRecording = false;
                    if (wasActive)
                    {
                        track.Gesture?.EndHandsFree();
                    }
                }
            }
        }
    }

    public void SetCancelArmed(bool armed)
    {
        lock (_sync)
        {
            _cancelArmed = armed;
        }
    }

    /// <summary>A paste is waiting for held keys (#499): the cancel key is taken whatever is held besides its own modifiers.</summary>
    public void SetPasteWaitArmed(bool armed)
    {
        lock (_sync)
        {
            _pasteWaitArmed = armed;
        }
    }

    /// <summary>
    /// While true, a keybind field on the Keybinds page is waiting for a keystroke.
    /// </summary>
    /// <remarks>
    /// The recording key is a system-wide hook, so pressing it to rebind it STARTS A RECORDING:
    /// measured on the running app, pressing the recording key inside its own capture field ran
    /// a live recording for 64 seconds. The field marks the keystroke handled, but that is a
    /// different path - the hook sees the key before any window does, so being handled in the
    /// window changes nothing.
    ///
    /// The exception below is the important half. A recording ALREADY IN FLIGHT must always be
    /// able to stop, so capture never suppresses a key while something is held or while a
    /// toggle-mode recording is running. Suppressing there would swallow the release edge and
    /// leave a recording nothing could end, which is a worse defect than the one being fixed.
    /// The consequence, deliberately: press the recording key mid-recording and it stops the
    /// recording rather than being captured.
    /// </remarks>
    public void SetCapturingKeybind(bool capturing)
    {
        lock (_sync)
        {
            _capturingKeybind = capturing;
        }
    }

    /// <summary>
    /// One decision per physical press for a key a last-dictation shortcut uses: its first key-down decides, and its
    /// repeats and release follow that decision whatever changes in between. Ref: #206 review.
    /// </summary>
    /// <remarks>
    /// WITHOUT THIS A PRESS COULD CHANGE HANDS HALF WAY. Release Alt and Shift while Z is still held and the repeats
    /// no longer match the shortcut, so they went to the application while the release was still swallowed; press
    /// the shortcut during a recording and end the recording while it is held, and a repeat fired the paste. Every
    /// other key is untouched by this wrapper.
    /// </remarks>
    /// <param name="gestureModifiers">
    /// The modifiers from the hook's own events (<c>HeldModifierKeys</c>), used ONLY to decide whether a modifier-set
    /// binding such as Ctrl+Win is complete. Every keyed binding keeps <paramref name="activeModifiers"/>, the keyboard
    /// state, which lags only for the key moving now and so is right for them - and which still counts a modifier held
    /// since before the hook was installed. Null means the same reading for both. Ref: #66.
    /// </param>
    public HotkeyEdgeDecision Process(
        uint virtualKey,
        bool isKeyDown,
        HotkeyModifiers activeModifiers,
        HotkeyModifiers? gestureModifiers = null)
    {
        lock (_sync)
        {
            if (!OneShots().Any(oneShot => oneShot.Binding.VirtualKey == virtualKey))
            {
                return ProcessCore(virtualKey, isKeyDown, activeModifiers, gestureModifiers);
            }

            if (isKeyDown && _oneShotKeyPresses.TryGetValue(virtualKey, out var consumedDown))
            {
                // THE REPEAT KEEPS ITS OWNER, AND A PENDING MODIFIER GESTURE STILL SEES IT: an ordinary key repeating
                // while Right Ctrl or Ctrl+Win is held is what disqualifies that gesture, so it is still offered to
                // it. Ref: #206 review round 2.
                var gestureDecision =
                    (!_capturingKeybind || IsAnythingInFlight())
                        ? ProcessRecordGestures(virtualKey, isKeyDown, gestureModifiers ?? activeModifiers)
                        : null;
                return new HotkeyEdgeDecision(
                    Consume: consumedDown,
                    Signal: gestureDecision?.Signal,
                    MaskMenuKey: gestureDecision?.MaskMenuKey == true,
                    IsHandsFree: gestureDecision?.IsHandsFree == true,
                    RecordRole: gestureDecision?.RecordRole ?? DictationRecordRole.Primary);
            }

            var decision = ProcessCore(virtualKey, isKeyDown, activeModifiers, gestureModifiers);
            if (isKeyDown)
            {
                _oneShotKeyPresses[virtualKey] = decision.Consume;
                return decision;
            }

            if (_oneShotKeyPresses.Remove(virtualKey, out var consumed))
            {
                decision = decision with { Consume = consumed };
            }

            foreach (var oneShot in OneShots())
            {
                if (oneShot.Binding.VirtualKey == virtualKey)
                {
                    oneShot.Held = false;
                }
            }

            return decision;
        }
    }

    /// <summary>What each key a one-shot uses did on its first key-down: true if the app consumed it.</summary>
    private readonly Dictionary<uint, bool> _oneShotKeyPresses = new();

    private HotkeyEdgeDecision ProcessCore(
        uint virtualKey,
        bool isKeyDown,
        HotkeyModifiers activeModifiers,
        HotkeyModifiers? gestureModifiers)
    {
        // INPUT-METHOD SWITCHES ARE NOT HELD KEYS. A Japanese keyboard sends them as unmatched halves (0xF4 up, then
        // 0xF3 down) and Windows goes on reporting one as down, which blocked every modifier shortcut from then on.
        // No shortcut can be bound to one.
        if (virtualKey is >= FirstInputMethodKey and <= LastInputMethodKey)
        {
            return new HotkeyEdgeDecision(Consume: false);
        }

        lock (_sync)
        {
            if (!isKeyDown)
            {
                LiftReleasedModifiers(virtualKey, gestureModifiers ?? activeModifiers);
            }

            if (virtualKey == SpaceVirtualKey && _suppressedSpaceKey)
            {
                if (!isKeyDown)
                {
                    _suppressedSpaceKey = false;
                }

                return new HotkeyEdgeDecision(Consume: true);
            }

            var isOrdinaryKey = virtualKey != MenuKeyMask.VirtualKeyUnassigned && !IsModifierKey(virtualKey) &&
                !IsSideButton(virtualKey);
            var wasOrdinaryKeyAlreadyHeld = isOrdinaryKey && isKeyDown && _heldOrdinaryKeys.ContainsKey(virtualKey);

            if (_capturingKeybind && !IsAnythingInFlight())
            {
                UpdateHeldOrdinaryKeys(virtualKey, isKeyDown);
                if (!isKeyDown)
                {
                    ObserveInactiveGestureTracksOnRelease(virtualKey, gestureModifiers ?? activeModifiers, handledTrack: null, crossKeyStopTrack: null);
                }

                return new HotkeyEdgeDecision(Consume: false);
            }

            if (isKeyDown &&
                virtualKey == _cancel.VirtualKey &&
                (_recordingActive || _cancelArmed || _cancelHeld) &&
                !IsHeldRecordKey(virtualKey) &&
                ModifiersMatch(activeModifiers, _cancel.Modifiers) &&
                !StandsAsideForTyping(virtualKey, activeModifiers, _cancelHeld))
            {
                UpdateHeldOrdinaryKeys(virtualKey, isKeyDown: true);
                return ProcessCancel(isKeyDown: true, activeModifiers: activeModifiers);
            }

            if (virtualKey == SpaceVirtualKey &&
                isKeyDown &&
                TryLockActiveHoldWithSpace(gestureModifiers ?? activeModifiers) is { } lockDecision)
            {
                return lockDecision;
            }

            UpdateHeldOrdinaryKeys(virtualKey, isKeyDown);

            if (ProcessRecordGestures(virtualKey, isKeyDown, gestureModifiers ?? activeModifiers) is { } gestureDecision)
            {
                return gestureDecision;
            }

            if (!isKeyDown)
            {
                if (virtualKey == _typingKey)
                {
                    _typingKey = NoKey;
                    return new HotkeyEdgeDecision(Consume: false);
                }

                foreach (var track in _recordTracks)
                {
                    if (!track.UsesGesture && track.KeyHeld && virtualKey == track.Binding.VirtualKey)
                    {
                        return ProcessOrdinaryRecord(track, isKeyDown: false, activeModifiers: activeModifiers);
                    }
                }

                if (_cancelHeld && virtualKey == _cancel.VirtualKey)
                {
                    return ProcessCancel(isKeyDown: false, activeModifiers: activeModifiers);
                }

                if (_quickAddHeld && virtualKey == _quickAdd.VirtualKey)
                {
                    return ProcessQuickAdd(isKeyDown: false, activeModifiers: activeModifiers);
                }

                foreach (var oneShot in OneShots())
                {
                    if (oneShot.Held && virtualKey == oneShot.Binding.VirtualKey)
                    {
                        oneShot.Held = false;
                        return oneShot.Signal == PushToTalkSignal.PasteLast
                            ? new HotkeyEdgeDecision(
                                Consume: true,
                                PushToTalkSignal.PasteLast,
                                MaskMenuKey: (oneShot.Binding.Modifiers & (HotkeyModifiers.Alt | HotkeyModifiers.Windows)) != 0)
                            : new HotkeyEdgeDecision(Consume: true);
                    }
                }

                return new HotkeyEdgeDecision(Consume: false);
            }

            // A HELD KEY REPEATING IS STILL THE SAME PRESS. It went to the application on the way down, so
            // every repeat and its release go there too, whatever the layout or modifiers say by then.
            if (virtualKey == _typingKey)
            {
                return new HotkeyEdgeDecision(Consume: false);
            }

            // Pin already-held ordinary record keys to their owning track even if modifier keys change mid-hold,
            // and never hijack unconsumed ordinary key auto-repeats into starting a shortcut track.
            if (wasOrdinaryKeyAlreadyHeld)
            {
                foreach (var track in _recordTracks)
                {
                    if (!track.UsesGesture && track.KeyHeld && virtualKey == track.Binding.VirtualKey)
                    {
                        return ProcessOrdinaryRecord(track, isKeyDown: true, activeModifiers: activeModifiers);
                    }
                }

                if (_cancelHeld && virtualKey == _cancel.VirtualKey)
                {
                    return ProcessCancel(isKeyDown: true, activeModifiers: activeModifiers);
                }

                if (_quickAddHeld && virtualKey == _quickAdd.VirtualKey)
                {
                    return ProcessQuickAdd(isKeyDown: true, activeModifiers: activeModifiers);
                }

                return new HotkeyEdgeDecision(Consume: false);
            }

            // A GESTURE BINDING NEVER TAKES THIS ROUTE. A lone modifier or a modifier set is decided by the gesture
            // policy above. Ref: #207.
            foreach (var track in _recordTracks)
            {
                if (!track.UsesGesture &&
                    (track.KeyHeld || IsTrackArmed(track)) &&
                    virtualKey == track.Binding.VirtualKey &&
                    activeModifiers == track.Binding.Modifiers &&
                    !StandsAsideForTyping(virtualKey, activeModifiers, track.KeyHeld))
                {
                    return ProcessOrdinaryRecord(track, isKeyDown: true, activeModifiers: activeModifiers);
                }
            }

            if (virtualKey == _cancel.VirtualKey &&
                CancelModifiersMatch(activeModifiers) &&
                !StandsAsideForTyping(virtualKey, activeModifiers, _cancelHeld))
            {
                return ProcessCancel(isKeyDown: true, activeModifiers: activeModifiers);
            }

            if (virtualKey == _quickAdd.VirtualKey && activeModifiers == _quickAdd.Modifiers &&
                !StandsAsideForTyping(virtualKey, activeModifiers, _quickAddHeld))
            {
                return ProcessQuickAdd(isKeyDown: true, activeModifiers: activeModifiers);
            }

            foreach (var oneShot in OneShots())
            {
                if (virtualKey == oneShot.Binding.VirtualKey && activeModifiers == oneShot.Binding.Modifiers &&
                    !StandsAsideForTyping(virtualKey, activeModifiers, oneShot.Held))
                {
                    return ProcessOneShot(oneShot);
                }
            }

            return new HotkeyEdgeDecision(Consume: false);
        }
    }

    /// <summary>A shortcut with a modifier let go is no longer held, even if its key's own release never arrives.</summary>
    /// <remarks>
    /// The hook takes the key of a chord, so Windows' key state cannot say whether it is still down. A lock screen
    /// that eats its release leaves the modifiers, and their releases are found by the reconcile. Ref: #796.
    /// </remarks>
    private void LiftReleasedModifiers(uint virtualKey, HotkeyModifiers stillHeld)
    {
        var released = ModifierSuppliedBy(virtualKey) & ~stillHeld;
        foreach (var track in _recordTracks)
        {
            if ((track.SuppliedModifiers & released) != HotkeyModifiers.None)
            {
                track.ModifiersLifted = true;
            }
        }
    }

    /// <summary>A record key still down repeats as itself: with Ctrl+F8 recording and F8 cancelling, it is no cancel.</summary>
    private bool IsHeldRecordKey(uint virtualKey) =>
        _recordTracks.Any(track => !track.UsesGesture && track.IsPhysicallyHeld && track.Binding.VirtualKey == virtualKey);

    private HotkeyEdgeDecision? TryLockActiveHoldWithSpace(HotkeyModifiers effectiveModifiers)
    {
        if (_recordingMode != DictationRecordingMode.PushToTalk ||
            _cancelledUntilRecordRelease ||
            _activeRecordTrack is not { UsesGesture: true, Gesture: { } gesture } track ||
            AnyOrdinaryKeyHeld() ||
            (effectiveModifiers & ~track.SuppliedModifiers) != HotkeyModifiers.None)
        {
            return null;
        }

        if (gesture.IsSecondTapLockHeld)
        {
            // Already hands-free: Space asks for what this press did, so it is taken and changes nothing.
            _suppressedSpaceKey = true;
            return new HotkeyEdgeDecision(Consume: true);
        }

        if (!gesture.TryLockWhileHeld(_now()))
        {
            return null;
        }

        _suppressedSpaceKey = true;
        var maskMenu = track.RequiresAltMenuMask;
        if (maskMenu)
        {
            track.AltMaskSentForPress = true;
        }

        return new HotkeyEdgeDecision(
            Consume: true,
            PushToTalkSignal.Pressed,
            MaskMenuKey: maskMenu,
            IsHandsFree: true,
            RecordRole: track.Role);
    }

    /// <summary>
    /// Whether a key-down that would match a binding is AltGr typing instead, decided ONCE for the press.
    /// </summary>
    /// <remarks>
    /// A press the binding already owns is never re-asked: its repeats stay the binding's. A press that
    /// goes to the application is remembered in <see cref="_typingKey"/>, so its repeats and its release go
    /// there too even if the layout or the modifiers change while it is held - otherwise the application
    /// could receive a key-down without its key-up. Ref: #206.
    /// </remarks>
    private bool StandsAsideForTyping(uint virtualKey, HotkeyModifiers activeModifiers, bool alreadyHeld)
    {
        if (alreadyHeld || !IsTypingChord(virtualKey, activeModifiers))
        {
            return false;
        }

        _typingKey = virtualKey;
        return true;
    }

    /// <summary>A Ctrl+Alt press that the person's keyboard layout turns into a character: AltGr typing.</summary>
    /// <remarks>
    /// ASKED ONLY ON A KEY-DOWN THAT WOULD OTHERWISE MATCH, so the layout is read once per candidate press
    /// and never for ordinary typing. Windows chords are left alone - no layout puts characters on Win.
    ///
    /// AN ANSWER THAT CANNOT BE HAD IS TYPING. This runs inside the low-level hook; an exception escaping
    /// it would take the hook down, and a shortcut that does not fire is visible and retryable where a
    /// swallowed character is neither.
    /// </remarks>
    private bool IsTypingChord(uint virtualKey, HotkeyModifiers activeModifiers)
    {
        if (_typesCharacter is null ||
            IsSideButton(virtualKey) ||
            (activeModifiers & CtrlAlt) != CtrlAlt ||
            activeModifiers.HasFlag(HotkeyModifiers.Windows))
        {
            return false;
        }

        try
        {
            return _typesCharacter(virtualKey, activeModifiers);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return true;
        }
    }

    private const HotkeyModifiers CtrlAlt = HotkeyModifiers.Control | HotkeyModifiers.Alt;
    private const uint NoKey = 0;

    /// <summary>The key whose current press went to the application as typing, or <see cref="NoKey"/>.</summary>
    private uint _typingKey = NoKey;

    /// <summary>
    /// True while a gesture is part-way through, or a toggle-mode recording is running - the
    /// states in which a key must still reach the tracker so the recording can be ended.
    /// </summary>
    private bool IsAnythingInFlight() =>
        _cancelHeld || _quickAddHeld || _recordingActive || _cancelArmed || _pasteWaitArmed ||
        _suppressedSpaceKey ||
        _recordTracks.Any(track => track.HasAnyFlightState) ||
        _pasteLast?.Held == true || _copyLast?.Held == true;

    /// <summary>Whether another key is held for a new start: one whose latest key-down is recent. Ref: #758.</summary>
    private bool AnyOrdinaryKeyHeld()
    {
        var now = _now();
        return _heldOrdinaryKeys.Values.Any(lastDown => now - lastDown <= HotkeyGesturePolicy.HeldKeyWindow);
    }

    private void UpdateHeldOrdinaryKeys(uint virtualKey, bool isKeyDown)
    {
        if (virtualKey == MenuKeyMask.VirtualKeyUnassigned || IsModifierKey(virtualKey) || IsSideButton(virtualKey))
        {
            return;
        }

        if (isKeyDown)
        {
            _pendingChordTrack = null;
            _heldOrdinaryKeys[virtualKey] = _now();
        }
        else
        {
            _heldOrdinaryKeys.Remove(virtualKey);
        }
    }

    /// <summary>
    /// The modifier-binding route: every key is offered, and the modifier is never swallowed.
    /// </summary>
    /// <remarks>
    /// EVERY KEY GOES IN, NOT JUST THE BOUND ONE, because an instant modifier start must abandon
    /// the moment any other chord key arrives, and refuse to start while an ordinary key or
    /// unrelated modifier is already held.
    ///
    /// IT NEVER CONSUMES. A modifier that does not reach Windows breaks copy, paste and every other
    /// shortcut on the machine. Returning null hands other keys back to the ordinary path, which
    /// still owns cancel and Quick Add.
    /// </remarks>
    private HotkeyEdgeDecision? ProcessRecordGestures(
        uint virtualKey,
        bool isKeyDown,
        HotkeyModifiers activeModifiers)
    {
        var releasedSyncDone = false;
        if (_activeRecordTrack is { UsesGesture: true } activeTrack)
        {
            var decision = ProcessRecordGesture(activeTrack, virtualKey, isKeyDown, activeModifiers, isCrossKeyStop: false);
            if (!isKeyDown)
            {
                ObserveInactiveGestureTracksOnRelease(virtualKey, activeModifiers, activeTrack, _crossKeyStopTrack);
                releasedSyncDone = true;
            }

            if (decision is { } activeDecision)
            {
                if (activeDecision.Signal == PushToTalkSignal.Discarded &&
                    isKeyDown &&
                    IsModifierKey(virtualKey))
                {
                    TryArmPendingCompletedChord(activeTrack, virtualKey, activeModifiers);
                }

                return activeDecision;
            }
        }

        if (_crossKeyStopTrack is { UsesGesture: true } stopTrack)
        {
            if (!_recordingActive)
            {
                stopTrack.Gesture?.EndHandsFree();
                stopTrack.ModifierSetEngaged = false;
                stopTrack.AltMaskSentForPress = false;
                _crossKeyStopTrack = null;
            }
            else
            {
                var stopDecision = ProcessRecordGesture(stopTrack, virtualKey, isKeyDown, activeModifiers, isCrossKeyStop: true);
                if (!isKeyDown && !releasedSyncDone)
                {
                    ObserveInactiveGestureTracksOnRelease(virtualKey, activeModifiers, _activeRecordTrack, stopTrack);
                    releasedSyncDone = true;
                }

                if (stopDecision is not null)
                {
                    return stopDecision;
                }

                if (stopTrack.ModifierSetEngaged ||
                    (stopTrack.Gesture?.IsHolding ?? false) ||
                    (stopTrack.Gesture?.NextDeadline is not null))
                {
                    return null;
                }

                stopTrack.Gesture?.EndHandsFree();
                _crossKeyStopTrack = null;
            }
        }

        if (_activeRecordTrack is null && !_recordingActive)
        {
            HotkeyEdgeDecision? pendingDecision = null;
            RecordTrack? ownerTrack = null;
            foreach (var track in _recordTracks)
            {
                if (!track.UsesGesture || !IsTrackArmed(track))
                {
                    continue;
                }

                var decision = ProcessRecordGesture(track, virtualKey, isKeyDown, activeModifiers, isCrossKeyStop: false);
                if (decision is not null)
                {
                    pendingDecision = decision;
                    ownerTrack = track;
                    break;
                }

                if (track.OwnsActiveRecording || track.ModifierSetEngaged || (track.Gesture?.HasTentativeRecording ?? false))
                {
                    ownerTrack = track;
                    break;
                }
            }

            if (!isKeyDown && !releasedSyncDone)
            {
                ObserveInactiveGestureTracksOnRelease(virtualKey, activeModifiers, ownerTrack, _crossKeyStopTrack);
            }

            return pendingDecision;
        }

        if (!isKeyDown && !releasedSyncDone)
        {
            ObserveInactiveGestureTracksOnRelease(virtualKey, activeModifiers, _activeRecordTrack, _crossKeyStopTrack);
        }

        // Toggle cross-key stop from a different gesture track while a Toggle or hands-free take runs.
        if (_recordingActive && IsHandsFreeActive())
        {
            foreach (var track in _recordTracks)
            {
                if (!track.UsesGesture ||
                    !IsTrackArmed(track) ||
                    ReferenceEquals(track, _activeRecordTrack) ||
                    !DoesGestureStartApply(track, virtualKey, isKeyDown, activeModifiers))
                {
                    continue;
                }

                track.Gesture!.BeginExternalHandsFree();
                _crossKeyStopTrack = track;
                return ProcessRecordGesture(track, virtualKey, isKeyDown, activeModifiers, isCrossKeyStop: true);
            }
        }

        return null;
    }

    private void ObserveInactiveGestureTracksOnRelease(
        uint virtualKey,
        HotkeyModifiers activeModifiers,
        RecordTrack? handledTrack,
        RecordTrack? crossKeyStopTrack)
    {
        var now = _now();
        if (_pendingChordTrack is { } pending &&
            (activeModifiers & pending.ModifierSet) != pending.ModifierSet)
        {
            _pendingChordTrack = null;
        }

        var otherTakeRunning = _activeRecordTrack is not null || _recordingActive;
        foreach (var track in _recordTracks)
        {
            if (!track.UsesGesture ||
                ReferenceEquals(track, handledTrack) ||
                ReferenceEquals(track, crossKeyStopTrack))
            {
                continue;
            }

            var gesture = track.Gesture!;
            if (track.ModifierSet != HotkeyModifiers.None)
            {
                var complete = (activeModifiers & track.ModifierSet) == track.ModifierSet;
                if (track.ModifierSetEngaged && !complete)
                {
                    track.ModifierSetEngaged = false;
                    track.AltMaskSentForPress = false;
                    if (otherTakeRunning && !track.OwnsActiveRecording)
                    {
                        gesture.Abandon();
                    }
                    else
                    {
                        _ = gesture.Process(ModifierSetSentinel, isKeyDown: false, now);
                    }
                }

                if (!IsModifierKey(virtualKey) || (ModifierSuppliedBy(virtualKey) & track.ModifierSet) == 0)
                {
                    _ = gesture.Process(virtualKey, isKeyDown: false, now);
                }
            }
            else if (virtualKey == track.Binding.VirtualKey)
            {
                if (track.RequiresAltMenuMask)
                {
                    track.AltMaskSentForPress = false;
                }

                if (otherTakeRunning && !track.OwnsActiveRecording)
                {
                    gesture.Abandon();
                }
                else
                {
                    _ = gesture.Process(virtualKey, isKeyDown: false, now);
                }
            }
            else
            {
                _ = gesture.Process(virtualKey, isKeyDown: false, now);
            }
        }
    }

    private bool DoesGestureStartApply(
        RecordTrack track,
        uint virtualKey,
        bool isKeyDown,
        HotkeyModifiers activeModifiers)
    {
        if (!isKeyDown || AnyOrdinaryKeyHeld() || (activeModifiers & ~track.SuppliedModifiers) != HotkeyModifiers.None)
        {
            return false;
        }

        if (track.ModifierSet != HotkeyModifiers.None)
        {
            var complete = (activeModifiers & track.ModifierSet) == track.ModifierSet;
            return complete &&
                   !track.ModifierSetEngaged &&
                   IsModifierKey(virtualKey) &&
                   (ModifierSuppliedBy(virtualKey) & track.ModifierSet) != 0;
        }

        return virtualKey == track.Binding.VirtualKey;
    }

    private HotkeyEdgeDecision? ProcessRecordGesture(
        RecordTrack track,
        uint virtualKey,
        bool isKeyDown,
        HotkeyModifiers activeModifiers,
        bool isCrossKeyStop)
    {
        var gesture = track.Gesture!;
        HotkeyGestureOutcome outcome;
        var nonBoundKeyEvent = false;

        if (track.ModifierSet != HotkeyModifiers.None)
        {
            var complete = (activeModifiers & track.ModifierSet) == track.ModifierSet;

            if (complete != track.ModifierSetEngaged)
            {
                if (complete &&
                    (!isKeyDown ||
                     !IsModifierKey(virtualKey) ||
                     (ModifierSuppliedBy(virtualKey) & track.ModifierSet) == 0 ||
                     AnyOrdinaryKeyHeld() ||
                     (activeModifiers & ~track.SuppliedModifiers) != HotkeyModifiers.None) &&
                    !gesture.IsRecordingHandsFree &&
                    !gesture.HasTentativeRecording)
                {
                    return null;
                }

                track.ModifierSetEngaged = complete;
                if (!complete)
                {
                    track.AltMaskSentForPress = false;
                }
                outcome = gesture.Process(ModifierSetSentinel, complete, _now());
            }
            else if (!IsModifierKey(virtualKey) || (ModifierSuppliedBy(virtualKey) & track.ModifierSet) == 0)
            {
                nonBoundKeyEvent = true;
                outcome = gesture.Process(virtualKey, isKeyDown, _now());
            }
            else
            {
                return null;
            }
        }
        else
        {
            if (track.RequiresAltMenuMask && virtualKey == track.Binding.VirtualKey && !isKeyDown)
            {
                track.AltMaskSentForPress = false;
            }

            if (virtualKey == track.Binding.VirtualKey && isKeyDown &&
                (AnyOrdinaryKeyHeld() || (activeModifiers & ~track.SuppliedModifiers) != HotkeyModifiers.None) &&
                !gesture.IsRecordingHandsFree &&
                !gesture.HasTentativeRecording)
            {
                return null;
            }

            nonBoundKeyEvent = virtualKey != track.Binding.VirtualKey;
            outcome = gesture.Process(virtualKey, isKeyDown, _now());
        }

        var isBoundPressEdge = track.ModifierSet != HotkeyModifiers.None
            ? track.ModifierSetEngaged && isKeyDown && (ModifierSuppliedBy(virtualKey) & track.ModifierSet) != 0
            : virtualKey == track.Binding.VirtualKey && isKeyDown;

        if ((isCrossKeyStop ? CrossKeyStopDecisionFor(track, outcome) : DecisionFor(track, outcome, nonBoundKeyEvent)) is { } decision)
        {
            if (track.RequiresAltMenuMask && isBoundPressEdge && decision.MaskMenuKey)
            {
                track.AltMaskSentForPress = true;
            }

            return decision;
        }

        if (track.RequiresAltMenuMask && isBoundPressEdge && !track.AltMaskSentForPress)
        {
            track.AltMaskSentForPress = true;
            return new HotkeyEdgeDecision(Consume: false, MaskMenuKey: true);
        }

        return null;
    }

    private HotkeyEdgeDecision? CrossKeyStopDecisionFor(RecordTrack stopTrack, HotkeyGestureOutcome outcome)
    {
        if (outcome is HotkeyGestureOutcome.ToggleStopped or HotkeyGestureOutcome.HoldEnded or HotkeyGestureOutcome.Cancelled)
        {
            var stoppedRole = _activeRecordTrack?.Role ?? DictationRecordRole.Primary;
            if (_activeRecordTrack is not null)
            {
                _activeRecordTrack.OwnsActiveRecording = false;
                _activeRecordTrack.Gesture?.EndHandsFree();
                _activeRecordTrack = null;
            }

            stopTrack.Gesture?.EndHandsFree();
            _crossKeyStopTrack = null;
            return new HotkeyEdgeDecision(
                Consume: false,
                PushToTalkSignal.Released,
                MaskMenuKey: stopTrack.RequiresAltMenuMask,
                RecordRole: stoppedRole);
        }

        return null;
    }

    /// <summary>Lets a pending hold or tap window complete without a key event.</summary>
    /// <remarks>
    /// A HOLD AND A TAP WINDOW BOTH FINISH ON TIME RATHER THAN ON A KEYSTROKE, so something has to
    /// look. Without this call the threshold never elapses and a modifier binding can never start a
    /// recording at all - a whole feature that builds, tests green at the policy level, and does
    /// nothing.
    /// </remarks>
    public PushToTalkSignal? Tick() => TickDecision()?.Signal;

    internal HotkeyEdgeDecision? TickDecision()
    {
        lock (_sync)
        {
            var now = _now();
            if (_pendingChordTrack is { } pendingChord)
            {
                if (now > _pendingChordUntil ||
                    AnyOrdinaryKeyHeld() ||
                    _cancelHeld ||
                    (_activeRecordTrack is not null && !ReferenceEquals(_activeRecordTrack, pendingChord)) ||
                    !IsTrackArmed(pendingChord))
                {
                    _pendingChordTrack = null;
                }
                else if (!_recordingActive && _activeRecordTrack is null)
                {
                    _pendingChordTrack = null;
                    pendingChord.ModifierSetEngaged = true;
                    var chordOutcome = pendingChord.Gesture!.Process(ModifierSetSentinel, isKeyDown: true, now);
                    return DecisionFor(pendingChord, chordOutcome);
                }
            }

            if (_crossKeyStopTrack is { Gesture: { } stopGesture } stopTrack)
            {
                if (CrossKeyStopDecisionFor(stopTrack, stopGesture.Elapsed(now)) is { } stopDecision)
                {
                    return stopDecision;
                }

                if (stopGesture.NextDeadline is null && !stopGesture.IsRecordingHandsFree && !stopTrack.ModifierSetEngaged)
                {
                    _crossKeyStopTrack = null;
                }
            }

            if (_activeRecordTrack is { Gesture: { } activeGesture } activeTrack)
            {
                return DecisionFor(activeTrack, activeGesture.Elapsed(now));
            }

            if (_activeRecordTrack is not null || _recordingActive)
            {
                return null;
            }

            foreach (var track in _recordTracks)
            {
                if (track.Gesture is not { } gesture || gesture.NextDeadline is null)
                {
                    continue;
                }

                if (DecisionFor(track, gesture.Elapsed(now)) is { } decision)
                {
                    return decision;
                }
            }

            return null;
        }
    }

    /// <summary>When the caller should next call <see cref="Tick"/>, or null if never.</summary>
    public TimeSpan? NextDeadline
    {
        get
        {
            lock (_sync)
            {
                TimeSpan? earliest = _crossKeyStopTrack?.Gesture?.NextDeadline;
                if (_pendingChordTrack is not null)
                {
                    var now = _now();
                    var chordDeadline = !_recordingActive && _activeRecordTrack is null
                        ? now
                        : now + TimeSpan.FromMilliseconds(15);
                    if (earliest is null || chordDeadline < earliest.Value)
                    {
                        earliest = chordDeadline;
                    }
                }

                foreach (var track in _recordTracks)
                {
                    if (track.Gesture?.NextDeadline is { } deadline &&
                        (earliest is null || deadline < earliest.Value))
                    {
                        earliest = deadline;
                    }
                }

                return earliest;
            }
        }
    }

    private HotkeyEdgeDecision? DecisionFor(
        RecordTrack track,
        HotkeyGestureOutcome outcome,
        bool fromOtherKey = false)
    {
        switch (outcome)
        {
            case HotkeyGestureOutcome.HoldStarted:
                _cancelledUntilRecordRelease = false;
                track.OwnsActiveRecording = true;
                Claim(track);
                return new HotkeyEdgeDecision(
                    Consume: false,
                    PushToTalkSignal.Pressed,
                    MaskMenuKey: track.RequiresAltMenuMask && !track.AltMaskSentForPress,
                    IsHandsFree: _recordingMode == DictationRecordingMode.Toggle,
                    RecordRole: track.Role,
                    HoldDurationOffset: track.Gesture?.ConsumeDeferredHoldElapsed() ?? TimeSpan.Zero);

            case HotkeyGestureOutcome.ToggleStarted:
                if (_recordingMode == DictationRecordingMode.Toggle && track.OwnsActiveRecording)
                {
                    return null;
                }

                _cancelledUntilRecordRelease = false;
                track.OwnsActiveRecording = true;
                Claim(track);
                return new HotkeyEdgeDecision(
                    Consume: false,
                    PushToTalkSignal.Pressed,
                    MaskMenuKey: track.RequiresAltMenuMask && (fromOtherKey || !track.AltMaskSentForPress),
                    IsHandsFree: true,
                    RecordRole: track.Role);

            case HotkeyGestureOutcome.HoldEnded:
            case HotkeyGestureOutcome.ToggleStopped:
                track.OwnsActiveRecording = false;
                if (ReferenceEquals(_activeRecordTrack, track))
                {
                    _activeRecordTrack = null;
                }

                if (_crossKeyStopTrack is not null)
                {
                    _crossKeyStopTrack.Gesture?.EndHandsFree();
                    _crossKeyStopTrack.ModifierSetEngaged = false;
                    _crossKeyStopTrack.AltMaskSentForPress = false;
                    _crossKeyStopTrack = null;
                }

                return new HotkeyEdgeDecision(
                    Consume: false,
                    PushToTalkSignal.Released,
                    MaskMenuKey: track.RequiresAltMenuMask,
                    RecordRole: track.Role);

            case HotkeyGestureOutcome.Cancelled:
                track.OwnsActiveRecording = false;
                if (ReferenceEquals(_activeRecordTrack, track))
                {
                    _activeRecordTrack = null;
                }

                if (_crossKeyStopTrack is not null)
                {
                    _crossKeyStopTrack.Gesture?.EndHandsFree();
                    _crossKeyStopTrack.ModifierSetEngaged = false;
                    _crossKeyStopTrack.AltMaskSentForPress = false;
                    _crossKeyStopTrack = null;
                }

                return new HotkeyEdgeDecision(
                    Consume: false,
                    PushToTalkSignal.Cancelled,
                    MaskMenuKey: track.RequiresAltMenuMask,
                    RecordRole: track.Role);

            case HotkeyGestureOutcome.Discarded:
                if (!track.OwnsActiveRecording)
                {
                    return null;
                }

                track.OwnsActiveRecording = false;
                if (ReferenceEquals(_activeRecordTrack, track))
                {
                    _activeRecordTrack = null;
                }

                if (_crossKeyStopTrack is not null)
                {
                    _crossKeyStopTrack.Gesture?.EndHandsFree();
                    _crossKeyStopTrack.ModifierSetEngaged = false;
                    _crossKeyStopTrack.AltMaskSentForPress = false;
                    _crossKeyStopTrack = null;
                }

                return new HotkeyEdgeDecision(
                    Consume: false,
                    PushToTalkSignal.Discarded,
                    MaskMenuKey: !fromOtherKey && track.RequiresAltMenuMask && !track.AltMaskSentForPress,
                    RecordRole: track.Role);

            default:
                return null;
        }
    }

    private void TryArmPendingCompletedChord(RecordTrack discardedTrack, uint virtualKey, HotkeyModifiers activeModifiers)
    {
        if (discardedTrack.ModifierSet != HotkeyModifiers.None || AnyOrdinaryKeyHeld())
        {
            return;
        }

        foreach (var candidate in _recordTracks)
        {
            if (!candidate.UsesGesture ||
                candidate.ModifierSet == HotkeyModifiers.None ||
                ReferenceEquals(candidate, discardedTrack) ||
                !IsTrackArmed(candidate) ||
                candidate.ModifierSetEngaged ||
                (activeModifiers & candidate.ModifierSet) != candidate.ModifierSet ||
                (activeModifiers & ~candidate.SuppliedModifiers) != HotkeyModifiers.None ||
                (ModifierSuppliedBy(virtualKey) & candidate.ModifierSet) == 0)
            {
                continue;
            }

            _pendingChordTrack = candidate;
            _pendingChordUntil = _now() + TimeSpan.FromMilliseconds(500);
            return;
        }
    }

    /// <summary>True when any unconsumed key, modifier, or pending gesture is currently marked held.</summary>
    public bool HasHeldState
    {
        get
        {
            lock (_sync)
            {
                return _heldOrdinaryKeys.Count > 0 ||
                    _typingKey != NoKey ||
                    _recordTracks.Any(track => track.HasUnconsumedHeldState);
            }
        }
    }

    /// <summary>
    /// Reconciles unconsumed ordinary keys against <paramref name="isKeyDown"/> so keys whose release
    /// was swallowed (e.g. UAC, UIPI, Win+L) cannot poison future modifier gestures.
    /// </summary>
    internal void ReconcileHeldKeys(Func<uint, bool> isKeyDown)
    {
        ArgumentNullException.ThrowIfNull(isKeyDown);

        lock (_sync)
        {
            if (_typingKey != NoKey && _typingKey != MenuKeyMask.VirtualKeyUnassigned && !isKeyDown(_typingKey))
            {
                _typingKey = NoKey;
            }

            if (_heldOrdinaryKeys.Count > 0)
            {
                foreach (var vk in _heldOrdinaryKeys.Keys)
                {
                    if (vk != MenuKeyMask.VirtualKeyUnassigned && !isKeyDown(vk))
                    {
                        _heldOrdinaryKeys.Remove(vk);
                    }
                }
            }

            // Each gesture keeps its own list of other keys down, and it decides whether a press counts. Windows never
            // records a button this app took, so its state says "up" for one that is held: never ask it about them.
            foreach (var track in _recordTracks)
            {
                track.Gesture?.ForgetReleasedKeys(key => IsSideButton(key) || isKeyDown(key));
            }
        }
    }

    private int _pressNumber;

    /// <summary>Which press the key is on, for a refusal to name.</summary>
    public int PressNumber
    {
        get
        {
            lock (_sync)
            {
                return _pressNumber;
            }
        }
    }

    private void Claim(RecordTrack track)
    {
        // A second signal of the same press (a tap that locks hands-free) is not a new one.
        if (!ReferenceEquals(_activeRecordTrack, track))
        {
            _pressNumber++;
        }

        _activeRecordTrack = track;
    }

    /// <summary>
    /// The app refused press <paramref name="press"/>. The shortcut behaves as if it had not happened: the next press
    /// starts, and a key still down sends nothing when it is let go. Nothing while a recording is under way, or once a
    /// newer press has arrived: the key is holding that one, and its release must still end it.
    /// </summary>
    public void RefusePress(int press)
    {
        lock (_sync)
        {
            if (press != _pressNumber || _recordingActive || _activeRecordTrack is not { } track)
            {
                return;
            }

            _activeRecordTrack = null;
            track.OwnsActiveRecording = false;
            track.Gesture?.RefusePress();
        }
    }

    /// <summary>Forgets held key, modifier, and gesture presses in progress.</summary>
    public void ResetHeldKeys(bool preserveActiveRecording = false)
    {
        lock (_sync)
        {
            _suppressedSpaceKey = false;
            _pendingChordTrack = null;
            _crossKeyStopTrack?.Gesture?.EndHandsFree();
            if (_crossKeyStopTrack is not null)
            {
                _crossKeyStopTrack.ModifierSetEngaged = false;
                _crossKeyStopTrack.AltMaskSentForPress = false;
                _crossKeyStopTrack.Gesture?.Reset();
                _crossKeyStopTrack = null;
            }

            var anyPreserved = false;
            foreach (var track in _recordTracks)
            {
                var keepTrack = preserveActiveRecording &&
                    ReferenceEquals(track, _activeRecordTrack) &&
                    (track.KeyHeld || track.OwnsActiveRecording || (track.Gesture?.IsRecordingHandsFree ?? false));
                if (keepTrack)
                {
                    anyPreserved = true;
                    continue;
                }

                track.KeyHeld = false;
                track.AltMaskSentForPress = false;
                track.ModifierSetEngaged = false;
                track.OwnsActiveRecording = false;
                track.Gesture?.Reset();
            }

            if (!anyPreserved)
            {
                _activeRecordTrack = null;
                _cancelledUntilRecordRelease = false;
            }

            _cancelHeld = false;
            _quickAddHeld = false;
            _typingKey = NoKey;
            _oneShotKeyPresses.Clear();
            if (_pasteLast is not null)
            {
                _pasteLast.Held = false;
            }

            if (_copyLast is not null)
            {
                _copyLast.Held = false;
            }

            _heldOrdinaryKeys.Clear();
        }
    }

    private HotkeyEdgeDecision ProcessOrdinaryRecord(RecordTrack track, bool isKeyDown, HotkeyModifiers activeModifiers)
    {
        if (isKeyDown)
        {
            if (track.KeyHeld)
            {
                return new HotkeyEdgeDecision(Consume: true);
            }

            if (activeModifiers != track.Binding.Modifiers)
            {
                return new HotkeyEdgeDecision(Consume: false);
            }

            var isActiveSession = _recordingActive || _activeRecordTrack is not null;
            if (isActiveSession && !ReferenceEquals(_activeRecordTrack, track))
            {
                if (!IsHandsFreeActive())
                {
                    return new HotkeyEdgeDecision(Consume: false);
                }

                track.KeyHeld = true;
                var stoppedRole = _activeRecordTrack?.Role ?? DictationRecordRole.Primary;
                if (_activeRecordTrack is not null)
                {
                    _activeRecordTrack.OwnsActiveRecording = false;
                    _activeRecordTrack.Gesture?.EndHandsFree();
                    _activeRecordTrack = null;
                }

                _crossKeyStopTrack?.Gesture?.EndHandsFree();
                _crossKeyStopTrack = null;
                return new HotkeyEdgeDecision(
                    Consume: true,
                    PushToTalkSignal.Released,
                    MaskMenuKey: (track.Binding.Modifiers & (HotkeyModifiers.Alt | HotkeyModifiers.Windows)) != 0,
                    RecordRole: stoppedRole);
            }

            track.KeyHeld = true;
            _cancelledUntilRecordRelease = false;
            if (_recordingMode == DictationRecordingMode.Toggle && _recordingActive)
            {
                var stoppedRole = _activeRecordTrack?.Role ?? track.Role;
                _activeRecordTrack = null;
                return new HotkeyEdgeDecision(
                    Consume: true,
                    PushToTalkSignal.Released,
                    MaskMenuKey: (track.Binding.Modifiers & (HotkeyModifiers.Alt | HotkeyModifiers.Windows)) != 0,
                    RecordRole: stoppedRole);
            }

            Claim(track);
            return new HotkeyEdgeDecision(
                Consume: true,
                PushToTalkSignal.Pressed,
                MaskMenuKey: (track.Binding.Modifiers & (HotkeyModifiers.Alt | HotkeyModifiers.Windows)) != 0,
                RecordRole: track.Role);
        }

        if (!track.KeyHeld)
        {
            return new HotkeyEdgeDecision(Consume: false);
        }

        track.KeyHeld = false;
        if (_recordingMode == DictationRecordingMode.Toggle || _cancelledUntilRecordRelease || !ReferenceEquals(_activeRecordTrack, track))
        {
            _cancelledUntilRecordRelease = false;
            return new HotkeyEdgeDecision(Consume: true);
        }

        _activeRecordTrack = null;
        return new HotkeyEdgeDecision(Consume: true, PushToTalkSignal.Released, RecordRole: track.Role);
    }

    private HotkeyEdgeDecision ProcessCancel(bool isKeyDown, HotkeyModifiers activeModifiers)
    {
        if (isKeyDown)
        {
            if (_cancelHeld)
            {
                return new HotkeyEdgeDecision(Consume: true);
            }

            if ((!_recordingActive && !_cancelArmed && !_pasteWaitArmed) || !CancelModifiersMatch(activeModifiers))
            {
                return new HotkeyEdgeDecision(Consume: false);
            }

            _cancelHeld = true;
            _cancelledUntilRecordRelease = _recordTracks.Any(track => track.KeyHeld);
            _activeRecordTrack = null;
            _pendingChordTrack = null;
            _crossKeyStopTrack?.Gesture?.Abandon();
            _crossKeyStopTrack = null;

            // THE GESTURE FORGETS EVERYTHING, INCLUDING A HANDS-FREE RECORDING. Without this,
            // letting go of the record key after a cancel ends a hold that is no longer running and
            // delivers text the person threw away, and a hands-free recording stays believed-in so
            // the next single tap "stops" something that ended a minute ago.
            foreach (var track in _recordTracks)
            {
                track.OwnsActiveRecording = false;
                track.Gesture?.Abandon();
            }
            return new HotkeyEdgeDecision(
                Consume: true,
                PushToTalkSignal.Cancelled,
                MaskMenuKey: ((_cancel.Modifiers | activeModifiers) & (HotkeyModifiers.Alt | HotkeyModifiers.Windows)) != 0);
        }

        if (!_cancelHeld)
        {
            return new HotkeyEdgeDecision(Consume: false);
        }

        _cancelHeld = false;
        return new HotkeyEdgeDecision(Consume: true);
    }

    private HotkeyEdgeDecision ProcessQuickAdd(bool isKeyDown, HotkeyModifiers activeModifiers)
    {
        if (isKeyDown)
        {
            if (_quickAddHeld)
            {
                return new HotkeyEdgeDecision(Consume: true);
            }

            if (_recordingActive || activeModifiers != _quickAdd.Modifiers)
            {
                return new HotkeyEdgeDecision(Consume: false);
            }

            _quickAddHeld = true;
            return new HotkeyEdgeDecision(
                Consume: true,
                PushToTalkSignal.QuickAdd,
                MaskMenuKey: (_quickAdd.Modifiers & (HotkeyModifiers.Alt | HotkeyModifiers.Windows)) != 0);
        }

        if (!_quickAddHeld)
        {
            return new HotkeyEdgeDecision(Consume: false);
        }

        _quickAddHeld = false;
        return new HotkeyEdgeDecision(Consume: true);
    }

    /// <summary>The last-dictation shortcuts that are bound, in a fixed order.</summary>
    private IEnumerable<OneShotBinding> OneShots()
    {
        if (_pasteLast is not null)
        {
            yield return _pasteLast;
        }

        if (_copyLast is not null)
        {
            yield return _copyLast;
        }
    }

    /// <summary>A last-dictation shortcut went down: one signal per press, never while a take records. Ref: #206.</summary>
    /// <remarks>
    /// SHAPED LIKE QUICK ADD'S: the first press signals and is consumed, its repeats are consumed silently, its release
    /// is consumed. While a recording runs the key passes through untouched - the app would refuse the reuse anyway,
    /// and a key swallowed then is a key the person's application never got. A chord holding Alt or Win asks the
    /// hook to mask it, so the modifier's release does not open a menu, Start, or switch the keyboard layout.
    /// </remarks>
    private HotkeyEdgeDecision ProcessOneShot(OneShotBinding oneShot)
    {
        if (oneShot.Held)
        {
            return new HotkeyEdgeDecision(Consume: true);
        }

        if (_recordingActive)
        {
            return new HotkeyEdgeDecision(Consume: false);
        }

        oneShot.Held = true;
        return new HotkeyEdgeDecision(
            Consume: true,
            oneShot.Signal == PushToTalkSignal.PasteLast ? null : oneShot.Signal,
            MaskMenuKey: (oneShot.Binding.Modifiers & (HotkeyModifiers.Alt | HotkeyModifiers.Windows)) != 0,
            ArmPasteLastTarget: oneShot.Signal == PushToTalkSignal.PasteLast);
    }

    private sealed class OneShotBinding(HotkeyBinding binding, PushToTalkSignal signal)
    {
        public HotkeyBinding Binding { get; } = binding;

        public PushToTalkSignal Signal { get; } = signal;

        public bool Held { get; set; }
    }

    private sealed class RecordTrack
    {
        public RecordTrack(
            DictationRecordRole role,
            HotkeyBinding binding,
            DictationRecordingMode recordingMode)
        {
            Role = role;
            Binding = binding;
            var isModifierSet = binding.VirtualKey == ModifierSetSentinel && binding.Modifiers != HotkeyModifiers.None;
            // A side button on its own learns the four gestures as a sided modifier does. With a modifier it is a chord.
            var isSingleKeyGesture = (IsModifierKey(binding.VirtualKey) || IsSideButton(binding.VirtualKey)) &&
                binding.Modifiers == HotkeyModifiers.None;
            ModifierSet = isModifierSet ? binding.Modifiers : HotkeyModifiers.None;
            SuppliedModifiers = binding.Modifiers | ModifierSuppliedBy(binding.VirtualKey);
            Gesture = isModifierSet || isSingleKeyGesture
                ? new HotkeyGesturePolicy(
                    isModifierSet ? ModifierSetSentinel : binding.VirtualKey,
                    needsHoldThreshold: true,
                    toggleMode: recordingMode == DictationRecordingMode.Toggle)
                : null;
        }

        public DictationRecordRole Role { get; }

        public HotkeyBinding Binding { get; }

        public HotkeyGesturePolicy? Gesture { get; }

        public HotkeyModifiers ModifierSet { get; }

        public HotkeyModifiers SuppliedModifiers { get; }

        public bool UsesGesture => Gesture is not null;

        public bool RequiresAltMenuMask =>
            (SuppliedModifiers & (HotkeyModifiers.Alt | HotkeyModifiers.Windows)) != HotkeyModifiers.None;

        public bool KeyHeld
        {
            get => _keyHeld;
            set
            {
                _keyHeld = value;
                ModifiersLifted = false;
            }
        }

        private bool _keyHeld;

        public bool ModifiersLifted { get; set; }

        /// <summary>Whether the person has this shortcut down right now, whichever kind it is.</summary>
        public bool IsPhysicallyHeld => Gesture?.IsBoundKeyDown ?? (KeyHeld && !ModifiersLifted);

        public bool ModifierSetEngaged { get; set; }

        public bool AltMaskSentForPress { get; set; }

        public bool OwnsActiveRecording { get; set; }

        public bool HasUnconsumedHeldState =>
            ModifierSetEngaged ||
            (Gesture?.IsHolding ?? false) ||
            (Gesture?.HasTentativeRecording ?? false);

        public bool HasAnyFlightState =>
            KeyHeld ||
            HasUnconsumedHeldState ||
            (Gesture?.IsRecordingHandsFree ?? false);
    }
}
