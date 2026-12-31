using EnviousWispr.Core.Input;

namespace EnviousWispr.Services.Input;

/// <summary>Which modifiers a person is holding, as the hook's own event stream says. Ref: #66, #207.</summary>
/// <remarks>
/// THE KEYBOARD STATE LAGS THE HOOK, IN BOTH DIRECTIONS. A low-level hook runs before Windows records the key that
/// just moved, so the Win key going down reads as not held and going up reads as still held. Worse, releasing Win
/// makes the shell inject a Control press and a second Win release of its own, synchronously, while the real
/// release has still not reached the state - so that injected Control read as "Ctrl+Win complete" a second time.
/// A Ctrl+Win binding saw nothing at all on a hold, and one tap counted as two, which is a double tap, which starts
/// a hands-free recording. #207 was the first half of the same fact, met by a single modifier.
///
/// SO THE EVENT STREAM DECIDES, AND THE STATE MAY ONLY SAY UP. A key is held when this stream saw it go down and not
/// up, and the keyboard state does not say it is up. The stream alone would keep a key held forever after a release
/// it never saw - a lock or a secure desktop takes the key-up - and a stuck Control would turn every later Ctrl tap
/// into half a recording gesture. The state alone is the lag above. Together: the key moving now is its own edge,
/// and every other key needs both. A key already down when the hook was installed reads as not held until this
/// stream observes another down event for it. Use this reading for modifier-set gesture completion only;
/// keyed shortcuts need the keyboard-state reading so pre-install modifiers still qualify their bindings.
///
/// Owned by the keyboard hook. The reconcile timer and the mouse hook's thread read it too, so every member locks.
/// </remarks>
public sealed class HeldModifierKeys
{
    public static readonly TimeSpan ReconcileGracePeriod = TimeSpan.FromMilliseconds(100);

    private static readonly (uint Key, HotkeyModifiers Flag)[] Sided =
    [
        (0xA0, HotkeyModifiers.Shift),
        (0xA1, HotkeyModifiers.Shift),
        (0xA2, HotkeyModifiers.Control),
        (0xA3, HotkeyModifiers.Control),
        (0xA4, HotkeyModifiers.Alt),
        (0xA5, HotkeyModifiers.Alt),
        (0x5B, HotkeyModifiers.Windows),
        (0x5C, HotkeyModifiers.Windows),
    ];

    private readonly TimeProvider _timeProvider;
    private readonly Lock _sync = new();
    private readonly HashSet<uint> _down = [];
    private readonly Dictionary<uint, long> _downTimestamps = [];

    public HeldModifierKeys(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>True when at least one modifier key is currently tracked as physically down.</summary>
    public bool HasAny
    {
        get
        {
            lock (_sync)
            {
                return _down.Count > 0;
            }
        }
    }

    /// <summary>Which modifiers are held now, for an event that moves no key, such as a mouse button.</summary>
    public HotkeyModifiers Current(Func<uint, bool> stateSaysDown)
    {
        ArgumentNullException.ThrowIfNull(stateSaysDown);
        lock (_sync)
        {
            return BuildFlagsLocked(movingKey: null, isKeyDown: false, stateSaysDown);
        }
    }

    /// <summary>Clears all tracked modifier down state (used on session lock, suspend, or capture).</summary>
    public void Clear()
    {
        lock (_sync)
        {
            _down.Clear();
            _downTimestamps.Clear();
        }
    }

    /// <summary>
    /// Removes any tracked modifier keys that <paramref name="stateSaysDown"/> reports as physically released
    /// once <see cref="ReconcileGracePeriod"/> has elapsed since key-down, returning the released virtual
    /// keys alongside the updated active modifier flags.
    /// </summary>
    public IReadOnlyList<uint> Reconcile(Func<uint, bool> stateSaysDown, out HotkeyModifiers observedModifiers)
    {
        ArgumentNullException.ThrowIfNull(stateSaysDown);

        lock (_sync)
        {
            List<uint>? released = null;
            foreach (var key in _down)
            {
                if (_downTimestamps.TryGetValue(key, out var downAt) &&
                    _timeProvider.GetElapsedTime(downAt) < ReconcileGracePeriod)
                {
                    continue;
                }

                if (!stateSaysDown(key))
                {
                    released ??= [];
                    released.Add(key);
                }
            }

            if (released is not null)
            {
                foreach (var key in released)
                {
                    _down.Remove(key);
                    _downTimestamps.Remove(key);
                }
            }

            observedModifiers = BuildFlagsLocked(movingKey: null, isKeyDown: false, stateSaysDown);
            return (IReadOnlyList<uint>?)released ?? [];
        }
    }

    /// <summary>Takes one key event in and answers which modifiers are held once it has happened.</summary>
    /// <param name="virtualKey">The key this event is about.</param>
    /// <param name="isKeyDown">Whether it went down.</param>
    /// <param name="stateSaysDown">The keyboard state for a key; trusted only when it says up.</param>
    public HotkeyModifiers Observe(uint virtualKey, bool isKeyDown, Func<uint, bool> stateSaysDown)
    {
        ArgumentNullException.ThrowIfNull(stateSaysDown);
        var key = Canonical(virtualKey);
        lock (_sync)
        {
            if (IsModifier(key))
            {
                if (isKeyDown)
                {
                    if (_down.Add(key))
                    {
                        _downTimestamps[key] = _timeProvider.GetTimestamp();
                    }
                }
                else
                {
                    _down.Remove(key);
                    _downTimestamps.Remove(key);
                }
            }

            return BuildFlagsLocked(key, isKeyDown, stateSaysDown);
        }
    }

    private HotkeyModifiers BuildFlagsLocked(uint? movingKey, bool isKeyDown, Func<uint, bool> stateSaysDown)
    {
        var allowGrace = movingKey is null || IsModifier(movingKey.Value);
        var held = HotkeyModifiers.None;
        foreach (var (sided, flag) in Sided)
        {
            var down = movingKey == sided
                ? isKeyDown
                : _down.Contains(sided) && (stateSaysDown(sided) || (allowGrace && IsWithinGraceLocked(sided)));
            if (down)
            {
                held |= flag;
            }
        }

        return held;
    }

    private bool IsWithinGraceLocked(uint key) =>
        _downTimestamps.TryGetValue(key, out var downAt) &&
        _timeProvider.GetElapsedTime(downAt) < ReconcileGracePeriod;

    private static bool IsModifier(uint key) => Array.Exists(Sided, entry => entry.Key == key);

    /// <summary>A generic modifier code named as its left-hand key; the hook normally reports the sided one.</summary>
    private static uint Canonical(uint virtualKey) => virtualKey switch
    {
        0x10 => 0xA0,
        0x11 => 0xA2,
        0x12 => 0xA4,
        _ => virtualKey,
    };
}
