using EnviousWispr.Core.Localization;

namespace EnviousWispr.Core.Input;

/// <summary>What the user's key gesture turned out to mean.</summary>
public enum HotkeyGestureOutcome
{
    /// <summary>Nothing yet. Either no gesture, or one still in progress.</summary>
    Nothing,

    /// <summary>Hold began. Start recording and keep going while the key is down.</summary>
    HoldStarted,

    /// <summary>Hold ended. Finish the recording and deliver it.</summary>
    HoldEnded,

    /// <summary>A second press right after a tap. Record hands-free, with no key held.</summary>
    ToggleStarted,

    /// <summary>One tap while hands-free. Finish the recording and deliver it.</summary>
    ToggleStopped,

    /// <summary>Three taps. Throw the recording away.</summary>
    Cancelled,

    /// <summary>Shortcut chord interference or lone brief tap expired: abort quietly without recovery.</summary>
    Discarded,
}

/// <summary>
/// Turns presses of one key into hold, double-tap and triple-tap gestures.
/// </summary>
/// <remarks>
/// ONE KEY, FOUR MEANINGS, matching the iOS and macOS apps: hold to talk, double-tap to record
/// hands-free, one tap to stop when hands-free, three taps to throw it away.
///
/// THE HOLD THRESHOLD IS WHAT MAKES A MODIFIER USABLE AS THE RECORD KEY, and it is the piece that
/// was missing. Firing on key-DOWN means binding Control starts a recording before the user reaches
/// the C in Control-C. Waiting a moment, and abandoning the moment any other key arrives, separates
/// "I am holding this to talk" from "this is the first half of a shortcut". It is also what a
/// six-minute phantom recording on macOS was traced to, from an Option-only binding with no
/// threshold.
///
/// THE THRESHOLD COSTS AN ORDINARY KEY NOTHING, because it is zero for one. F8 has no shortcut to be
/// confused with, so it starts on key-down exactly as it does today. Only a binding that could be
/// the start of a shortcut pays, and only that binding.
///
/// AND THE TAP WINDOW COSTS PUSH-TO-TALK NOTHING, WHICH IS THE POINT THAT KILLED THIS FEATURE LAST
/// TIME. An earlier attempt made every dictation wait half a second after release, to see whether a
/// second press was coming - so the common path paid for a gesture most people never use, and it was
/// rightly reverted. It is avoidable: a HOLD cannot be the first tap of a double-tap, because it was
/// not a tap. Releasing a hold finalises instantly. Only a SHORT press waits, and a short press
/// recorded nothing, so the wait costs nobody anything.
///
/// THE SECOND PRESS LOCKS AS IT GOES DOWN, as on macOS. Waiting for its release and the tap window put
/// the hands-free label a third of a second behind the finger. A third tap still throws the take away,
/// and another key while that press is held makes it a shortcut, which does too.
///
/// STOPPING HANDS-FREE DOES WAIT, and that is unavoidable rather than an oversight: one tap and
/// three taps begin identically, so "stop" cannot be told from "cancel" until the window closes. It
/// lands after the user has stopped speaking, where a quarter of a second is invisible beside the
/// polish that follows.
/// </remarks>
/// <summary>The record binding the Keybinds page offers when somebody wants the four gestures.</summary>
/// <remarks>
/// THE GESTURES SHIPPED AND NOBODY COULD REACH THEM. Hold to talk, double tap to record hands-free,
/// one tap to stop and three taps to throw away are all built and all tested, and every one of them
/// requires a modifier binding. The default is now Ctrl+Win (#66), so a fresh install has them; this
/// is the one-press way back to them for anyone who moved to an ordinary key such as F8, and a
/// one-handed alternative to the two-key default.
///
/// RIGHT CONTROL, AND THE CHOICE IS FORCED RATHER THAN PICKED. macOS binds right Option. Alt is
/// refused by the engine because a lone Alt tap opens a window's menu bar, which rules out the
/// literal twin. Right Windows opens the Start menu on its own. Right Shift is used by the shell for
/// sticky keys. Right Control is the one bare right-hand modifier Windows itself does nothing with,
/// and leaving the LEFT one alone means every shortcut somebody already knows keeps working.
///
/// IT IS AN OFFER, NOT THE DEFAULT. Which key a fresh install starts on is a separate question and
/// belongs to whoever owns the product; this changes nothing for anybody who does not press it.
/// </remarks>
public static class HandsFreeRecordBinding
{
    /// <summary>The gesture string the offer writes into the recording keybind.</summary>
    public const string Suggested = "RightCtrl";

    /// <summary>What the button says.</summary>
    public static string OfferLabel => Loc.T("Use Right Ctrl");
}

public sealed class HotkeyGesturePolicy
{
    /// <summary>How long a bare modifier must be held before it starts recording.</summary>
    /// <remarks>
    /// Long enough that reaching for Control-C never arms a recording, short enough that it does not
    /// feel like the key is ignoring you. The same figure another dictation app settled on for the
    /// same problem.
    ///
    /// NOT SYMMETRIC IF WRONG. Too long and a deliberate hold feels unresponsive, which the user
    /// notices and works around. Too short and a recording starts while they were typing a shortcut,
    /// which they may not notice until text appears somewhere.
    /// </remarks>
    public static readonly TimeSpan ModifierHoldThreshold = TimeSpan.FromMilliseconds(200);

    /// <summary>How long after a tap another tap still counts as part of the same gesture.</summary>
    /// <remarks>
    /// Windows' own double-click default is 500ms, which is generous for a deliberate gesture and
    /// adds that much to stopping a hands-free recording. 300 is comfortably reachable by anyone
    /// tapping on purpose and keeps the stop responsive.
    /// </remarks>
    public static readonly TimeSpan MultiTapWindow = TimeSpan.FromMilliseconds(300);

    /// <summary>Minimum delay after Space-locking a hold before pressing the record key stops the recording.</summary>
    public static readonly TimeSpan SpaceLockCooldown = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Window after another key press during which an unconfirmed bare-modifier press must satisfy
    /// <see cref="ModifierHoldThreshold"/> before activating capture (<c>startWhileTyping</c>).
    /// </summary>
    public static readonly TimeSpan OtherKeyDismissalWindow = TimeSpan.FromSeconds(1);

    /// <summary>How long after its latest key-down another key still counts as held, and so refuses a start.</summary>
    /// <remarks>
    /// A HELD KEY REPEATS AND STAYS FRESH; a key another program left down sends nothing more, and without an age
    /// limit it refused every start until it was tapped. macOS uses the same 2.5 seconds. Ref: #758.
    /// </remarks>
    public static readonly TimeSpan HeldKeyWindow = TimeSpan.FromSeconds(2.5);

    private readonly uint _boundKey;
    private readonly TimeSpan _holdThreshold;
    private readonly bool _toggleMode;
    private readonly Dictionary<uint, TimeSpan> _heldOtherKeys = [];

    private TimeSpan? _pressedAt;
    private TimeSpan? _lastOtherKeyDownAt;
    private bool _deferredStartWhileTyping;
    private bool _deferredToggleTap;
    private TimeSpan _deferredHoldElapsed;
    private bool _pressDisqualified;
    private bool _holding;
    private bool _holdConfirmed;
    private bool _tentativeRecording;
    private int _tapCount;
    private TimeSpan? _lastTapAt;
    private bool _toggleRecording;
    private bool _startedToggleOnPress;
    private bool _lockedBySecondTap;
    private bool _lockedWhileHeld;
    private TimeSpan? _lockedAt;

    /// <param name="boundKey">The virtual key the user bound.</param>
    /// <param name="needsHoldThreshold">
    /// True when the bound key could begin a shortcut - a bare modifier or a modifier set. False for
    /// an ordinary key, which then starts on key-down with no delay at all.
    /// </param>
    /// <param name="toggleMode">
    /// True when recording mode is Toggle so holding a modifier binding past the threshold toggles
    /// hands-free recording on instead of ending the take on release.
    /// </param>
    public HotkeyGesturePolicy(uint boundKey, bool needsHoldThreshold, bool toggleMode = false)
    {
        _boundKey = boundKey;
        _holdThreshold = needsHoldThreshold ? ModifierHoldThreshold : TimeSpan.Zero;
        _toggleMode = toggleMode;
    }

    /// <summary>True while hands-free recording is running.</summary>
    public bool IsRecordingHandsFree => _toggleRecording;

    /// <summary>True while the bound key is being held down as a recording.</summary>
    public bool IsHolding => _holding;

    /// <summary>True while a press of the bound key is open, whatever it turned out to mean.</summary>
    public bool IsBoundKeyDown => _pressedAt is not null;

    /// <summary>True while a modifier recording started immediately on press and has not yet settled as a confirmed hold or hands-free lock.</summary>
    public bool HasTentativeRecording => _tentativeRecording;

    /// <summary>True when the current hands-free take was locked by pressing Space while holding the record key.</summary>
    public bool IsLockedWhileHeld => _lockedWhileHeld;

    /// <summary>True while the press that locked hands-free as a second tap is still down.</summary>
    public bool IsSecondTapLockHeld => _lockedBySecondTap && _startedToggleOnPress && _pressedAt is not null;

    /// <summary>
    /// Returns and clears how long a deferred typing-guarded hold was already held before activation.
    /// </summary>
    public TimeSpan ConsumeDeferredHoldElapsed()
    {
        var elapsed = _deferredHoldElapsed;
        _deferredHoldElapsed = TimeSpan.Zero;
        return elapsed;
    }

    /// <summary>
    /// Promotes an active push-to-talk hold into a hands-free lock when Space is pressed alongside the
    /// held record modifier, suppressing release-to-stop for that hold and skipping triple-press cancel.
    /// </summary>
    public bool TryLockWhileHeld(TimeSpan now)
    {
        if (_toggleMode || !_holding || _toggleRecording || _pressDisqualified || _pressedAt is null)
        {
            return false;
        }

        _holding = false;
        _holdConfirmed = true;
        _tentativeRecording = false;
        _toggleRecording = true;
        _startedToggleOnPress = true;
        _lockedWhileHeld = true;
        _lockedAt = now;
        _tapCount = 0;
        _lastTapAt = null;
        return true;
    }

    /// <summary>Throws away everything, including a hands-free recording that is running.</summary>
    /// <remarks>
    /// FOR A CANCEL, WHICH IS THE ONE CASE Reset IS WRONG FOR. Reset deliberately leaves hands-free
    /// running, because losing focus is not a reason to discard what somebody is still saying. A
    /// cancel is the opposite: they have said to throw it away, and leaving the hold behind means
    /// letting go of the key afterwards delivers a recording that was already cancelled.
    /// </remarks>
    public void Abandon()
    {
        _toggleRecording = false;
        _lockedWhileHeld = false;
        _lockedAt = null;
        Reset();
    }

    /// <summary>Clears an active hands-free recording without disturbing any physical key press in progress.</summary>
    /// <remarks>THE TWO TAPS THAT LOCKED IT GO WITH IT: left waiting, they would start a new recording by themselves.</remarks>
    public void EndHandsFree()
    {
        _toggleRecording = false;
        if (_lockedBySecondTap)
        {
            _lockedBySecondTap = false;
            _pressDisqualified = _pressedAt is not null;
            _tapCount = 0;
            _lastTapAt = null;
        }

        _lockedWhileHeld = false;
        _lockedAt = null;
    }

    /// <summary>
    /// The app refused the press, so no part of it counts: the next one is a first press. A key still down is
    /// ignored until it is let go. Which other keys are down is left as it is.
    /// </summary>
    public void RefusePress()
    {
        EndHandsFree();
        _pressDisqualified = _pressedAt is not null;
        _deferredStartWhileTyping = false;
        _deferredToggleTap = false;
        _deferredHoldElapsed = TimeSpan.Zero;
        _holding = false;
        _holdConfirmed = false;
        _tentativeRecording = false;
        _startedToggleOnPress = false;
        _tapCount = 0;
        _lastTapAt = null;
    }

    /// <summary>Drops other keys that Windows says are up: their release went to a window the hook cannot see.</summary>
    public void ForgetReleasedKeys(Func<uint, bool> isKeyDown)
    {
        ArgumentNullException.ThrowIfNull(isKeyDown);
        foreach (var key in _heldOtherKeys.Keys)
        {
            if (!isKeyDown(key))
            {
                _heldOtherKeys.Remove(key);
            }
        }
    }

    /// <summary>Arms an idle policy temporarily to evaluate a cross-key stop gesture during a hands-free take.</summary>
    public void BeginExternalHandsFree()
    {
        if (_pressedAt is null && !_toggleRecording)
        {
            _toggleRecording = true;
            _lockedWhileHeld = false;
            _lockedAt = null;
        }
    }

    /// <summary>When the caller should next call <see cref="Elapsed"/>, or null if never.</summary>
    /// <remarks>
    /// A TAP-THEN-HOLD AND A TAP WINDOW BOTH COMPLETE WITHOUT A KEY EVENT, so the caller has to be
    /// told when to look again. Returning the deadline rather than owning a timer keeps this a pure
    /// decision that a test can drive by hand.
    /// </remarks>
    public TimeSpan? NextDeadline
    {
        get
        {
            if (_pressedAt is { } pressed && !_holdConfirmed && !_pressDisqualified &&
                (_tapCount > 0 || _toggleRecording || _toggleMode || !_holding))
            {
                return pressed + _holdThreshold;
            }

            return _pressedAt is null && _lastTapAt is { } tapped ? tapped + MultiTapWindow : null;
        }
    }

    /// <summary>Feeds one key event in.</summary>
    /// <param name="virtualKey">The key that changed.</param>
    /// <param name="isKeyDown">True on press, false on release.</param>
    /// <param name="now">A monotonic reading. Only differences are used.</param>
    public HotkeyGestureOutcome Process(uint virtualKey, bool isKeyDown, TimeSpan now)
    {
        if (virtualKey != _boundKey)
        {
            // Any other key going down during an unconfirmed modifier hold or tentative single-tap
            // window means this was a shortcut chord or typing after a stray brush. Once the hold
            // threshold has passed, accidental key presses do not discard the active dictation.
            // Key-UP is ignored so lift order never affects shortcut safety.
            if (isKeyDown)
            {
                _heldOtherKeys[virtualKey] = now;
                _lastOtherKeyDownAt = now;
                if (_deferredStartWhileTyping)
                {
                    _pressDisqualified = true;
                    _deferredStartWhileTyping = false;
                    return HotkeyGestureOutcome.Nothing;
                }

                var holdConfirmed = _holdConfirmed ||
                    (_pressedAt is { } heldSince && now - heldSince >= _holdThreshold);
                if (_toggleMode && _pressedAt is null && (_tentativeRecording || _deferredToggleTap))
                {
                    // The user already released the toggle key after a brief tap and immediately resumed
                    // typing inside MultiTapWindow: promote the completed tap instead of discarding it.
                    _holding = false;
                    _holdConfirmed = false;
                    _tentativeRecording = false;
                    _deferredToggleTap = false;
                    _tapCount = 0;
                    _lastTapAt = null;
                    _toggleRecording = true;
                    return HotkeyGestureOutcome.ToggleStarted;
                }

                // TOGGLE STARTS FOR GOOD AT THE HOLD THRESHOLD, so a Windows shortcut (Ctrl+Win+arrow switches
                // desktops) left a recording running. A shortcut still held, under a second old, that grows
                // another key was not a dictation. A second tap that locked as it went down is the same.
                var toggleJustStartedByThisHold = (_toggleMode || _lockedBySecondTap) && _startedToggleOnPress &&
                    _pressedAt is { } startedAt && now - startedAt < OtherKeyDismissalWindow;

                if (toggleJustStartedByThisHold ||
                    (_holdThreshold > TimeSpan.Zero && !_toggleRecording && !holdConfirmed &&
                        (_holding || _tentativeRecording)))
                {
                    _pressDisqualified = _pressedAt is not null;
                    _toggleRecording = false;
                    _startedToggleOnPress = false;
                    _lockedBySecondTap = false;
                    _holding = false;
                    _holdConfirmed = false;
                    _tentativeRecording = false;
                    _tapCount = 0;
                    _lastTapAt = null;
                    return HotkeyGestureOutcome.Discarded;
                }

                if (_pressedAt is not null && !holdConfirmed)
                {
                    _pressDisqualified = true;
                }
            }
            else
            {
                _heldOtherKeys.Remove(virtualKey);
            }

            return HotkeyGestureOutcome.Nothing;
        }

        return isKeyDown ? PressDown(now) : PressUp(now);
    }

    /// <summary>Call when <see cref="NextDeadline"/> has passed.</summary>
    /// <remarks>
    /// Two different deadlines land here and they cannot both be pending: a press either becomes a
    /// confirmed hold or it does not, and the tap window only opens once the key is up.
    /// </remarks>
    public HotkeyGestureOutcome Elapsed(TimeSpan now)
    {
        if (_pressedAt is { } pressed)
        {
            if (!_holdConfirmed && !_pressDisqualified && now - pressed >= _holdThreshold)
            {
                var wasDeferredStart = _deferredStartWhileTyping;
                _deferredStartWhileTyping = false;
                _holdConfirmed = true;
                _tapCount = 0;
                _lastTapAt = null;
                if (_toggleRecording)
                {
                    _holding = true;
                    return HotkeyGestureOutcome.Nothing;
                }

                var wasTentative = _tentativeRecording;
                _tentativeRecording = false;
                _deferredToggleTap = false;
                if (_toggleMode)
                {
                    _holding = false;
                    _toggleRecording = true;
                    _startedToggleOnPress = true;
                    return HotkeyGestureOutcome.ToggleStarted;
                }

                _holding = true;
                if (!wasTentative && wasDeferredStart)
                {
                    _deferredHoldElapsed = now - pressed;
                }

                return wasTentative ? HotkeyGestureOutcome.Nothing : HotkeyGestureOutcome.HoldStarted;
            }

            return HotkeyGestureOutcome.Nothing;
        }

        if (_lastTapAt is not { } tapped || now - tapped < MultiTapWindow)
        {
            return HotkeyGestureOutcome.Nothing;
        }

        var taps = _tapCount;
        _tapCount = 0;
        _lastTapAt = null;

        return ResolveTaps(taps);
    }

    /// <summary>Forgets any gesture in progress, without ending a hands-free recording.</summary>
    /// <remarks>
    /// For focus leaving the machine mid-press - a lock, a user switch, a remote session. The
    /// release never arrives, so without this the press stays open and the next release reads as a
    /// hold that lasted as long as the user was away.
    ///
    /// A HANDS-FREE RECORDING IS DELIBERATELY LEFT RUNNING. It does not depend on a key being held,
    /// so losing focus is not a reason to throw away what someone is still saying.
    /// </remarks>
    public void Reset()
    {
        _pressedAt = null;
        _pressDisqualified = false;
        _deferredStartWhileTyping = false;
        _deferredToggleTap = false;
        _deferredHoldElapsed = TimeSpan.Zero;
        _holding = false;
        _holdConfirmed = false;
        _tentativeRecording = false;
        _startedToggleOnPress = false;
        _lockedBySecondTap = false;
        if (!_toggleRecording)
        {
            _lockedWhileHeld = false;
            _lockedAt = null;
        }
        _tapCount = 0;
        _lastTapAt = null;
        _heldOtherKeys.Clear();
        _lastOtherKeyDownAt = null;
    }

    private HotkeyGestureOutcome PressDown(TimeSpan now)
    {
        if (_pressedAt is not null)
        {
            // Auto-repeat while the key is held. Taking the first press as the start is what stops
            // a long hold looking like a fresh gesture every few milliseconds.
            return HotkeyGestureOutcome.Nothing;
        }

        _pressedAt = now;
        if (_toggleRecording && _lockedAt is { } lockedAt && now - lockedAt < SpaceLockCooldown)
        {
            _pressDisqualified = true;
            _deferredStartWhileTyping = false;
            return HotkeyGestureOutcome.Nothing;
        }

        _pressDisqualified = false;
        _deferredStartWhileTyping = false;
        _deferredHoldElapsed = TimeSpan.Zero;

        // An ordinary key has no shortcut to be confused with, so it holds immediately and the
        // common path pays nothing for a feature it does not use.
        if (_holdThreshold == TimeSpan.Zero)
        {
            _holdConfirmed = true;
            if (_tapCount == 0)
            {
                _holding = true;
                return HotkeyGestureOutcome.HoldStarted;
            }

            return HotkeyGestureOutcome.Nothing;
        }

        // Instant start on bare modifier / modifier-set key-down without waiting 200ms. Quick
        // releases (< ModifierHoldThreshold) stay inside the multi-tap window so double-tap keeps
        // early words or a lone stray tap cleanly discards without committing.
        _holdConfirmed = false;
        if (!_toggleRecording && !_tentativeRecording && _tapCount == 0)
        {
            if (_heldOtherKeys.Values.Any(lastDown => now - lastDown <= HeldKeyWindow))
            {
                _pressDisqualified = true;
                return HotkeyGestureOutcome.Nothing;
            }

            if (_lastOtherKeyDownAt is { } recentOther &&
                now >= recentOther &&
                now - recentOther < OtherKeyDismissalWindow)
            {
                _deferredStartWhileTyping = true;
                return HotkeyGestureOutcome.Nothing;
            }
        }

        // Too late for a double tap even if the timer has not looked yet: then this press is a hold.
        if (!_toggleMode && !_toggleRecording && _tapCount == 1 &&
            _lastTapAt is { } firstTap && now - firstTap < MultiTapWindow)
        {
            _tentativeRecording = false;
            _toggleRecording = true;
            _startedToggleOnPress = true;
            _lockedBySecondTap = true;
            return HotkeyGestureOutcome.ToggleStarted;
        }

        if (!_toggleRecording)
        {
            _holding = true;
            if (_tapCount == 0 && !_tentativeRecording)
            {
                _tentativeRecording = true;
                return HotkeyGestureOutcome.HoldStarted;
            }
        }

        return HotkeyGestureOutcome.Nothing;
    }

    private HotkeyGestureOutcome PressUp(TimeSpan now)
    {
        if (_pressedAt is not { } pressed)
        {
            // A release with no press: the app started with the key down, or the press went to
            // another window first.
            return HotkeyGestureOutcome.Nothing;
        }

        var wasHolding = _holding;
        var disqualified = _pressDisqualified;
        var deferredStartWhileTyping = _deferredStartWhileTyping;
        var wasHoldConfirmed = _holdConfirmed || now - pressed >= _holdThreshold;
        var startedToggleOnPress = _startedToggleOnPress;
        _pressedAt = null;
        _pressDisqualified = false;
        _deferredStartWhileTyping = false;
        _holding = false;
        _holdConfirmed = false;
        _startedToggleOnPress = false;

        if (disqualified)
        {
            return HotkeyGestureOutcome.Nothing;
        }

        if (deferredStartWhileTyping)
        {
            if (_toggleMode && (wasHoldConfirmed || _holdThreshold == TimeSpan.Zero))
            {
                _toggleRecording = true;
                _tentativeRecording = false;
                _deferredToggleTap = false;
                _tapCount = 0;
                _lastTapAt = null;
                return HotkeyGestureOutcome.ToggleStarted;
            }

            if (!wasHoldConfirmed ||
                _holdThreshold == TimeSpan.Zero ||
                now - pressed < MultiTapWindow)
            {
                _tapCount++;
                _lastTapAt = now;
                if (_toggleMode && _tapCount == 1)
                {
                    _deferredToggleTap = true;
                }

                return HotkeyGestureOutcome.Nothing;
            }

            // In push-to-talk mode past MultiTapWindow without Elapsed ever activating HoldStarted,
            // no capture session was opened and the key is now released, so return Nothing cleanly
            // rather than emitting an unmatched HoldEnded or latching hands-free on release.
            return HotkeyGestureOutcome.Nothing;
        }

        if (wasHoldConfirmed)
        {
            // A hold is not a tap, so it opens no window and finalises immediately.
            _tentativeRecording = false;
            _lockedBySecondTap = false;
            _tapCount = 0;
            _lastTapAt = null;
            if (startedToggleOnPress)
            {
                return HotkeyGestureOutcome.Nothing;
            }

            if (_toggleRecording)
            {
                _toggleRecording = false;
                _lockedWhileHeld = false;
                _lockedAt = null;
                return HotkeyGestureOutcome.ToggleStopped;
            }

            if (_toggleMode)
            {
                _toggleRecording = true;
                return HotkeyGestureOutcome.ToggleStarted;
            }

            return wasHolding ? HotkeyGestureOutcome.HoldEnded : HotkeyGestureOutcome.Nothing;
        }

        _tapCount++;
        _lastTapAt = now;
        return HotkeyGestureOutcome.Nothing;
    }

    private HotkeyGestureOutcome ResolveTaps(int taps)
    {
        var lockedByTheseTaps = _lockedBySecondTap;
        _lockedBySecondTap = false;
        if (taps >= 3)
        {
            if (_toggleRecording)
            {
                var wasLockedWhileHeld = _lockedWhileHeld;
                _toggleRecording = false;
                _tentativeRecording = false;
                _lockedWhileHeld = false;
                _lockedAt = null;
                if (lockedByTheseTaps)
                {
                    // Three taps from idle: the take is a moment old, so there is nothing to offer back.
                    return HotkeyGestureOutcome.Discarded;
                }

                return wasLockedWhileHeld
                    ? HotkeyGestureOutcome.ToggleStopped
                    : HotkeyGestureOutcome.Cancelled;
            }

            if (_tentativeRecording)
            {
                _tentativeRecording = false;
                return HotkeyGestureOutcome.Discarded;
            }

            return HotkeyGestureOutcome.Nothing;
        }

        if (taps == 2)
        {
            if (_toggleRecording)
            {
                // Already hands-free. Two taps is not a second start, and treating it as one would
                // discard what the user has already said.
                return HotkeyGestureOutcome.Nothing;
            }

            _toggleRecording = true;
            _tentativeRecording = false;
            return HotkeyGestureOutcome.ToggleStarted;
        }

        if (taps == 1 && _toggleRecording)
        {
            _toggleRecording = false;
            _lockedWhileHeld = false;
            _lockedAt = null;
            return HotkeyGestureOutcome.ToggleStopped;
        }

        if (taps == 1 && _toggleMode && (_tentativeRecording || _deferredToggleTap))
        {
            _toggleRecording = true;
            _tentativeRecording = false;
            _deferredToggleTap = false;
            return HotkeyGestureOutcome.ToggleStarted;
        }

        if (taps == 1 && _tentativeRecording)
        {
            // A single super-brief tap (< ModifierHoldThreshold) with no second tap: abort quietly
            // without transcription or recovery so stray modifier presses never commit text.
            _tentativeRecording = false;
            return HotkeyGestureOutcome.Discarded;
        }

        return HotkeyGestureOutcome.Nothing;
    }
}
