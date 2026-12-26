using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Input;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;

const byte F24 = 0x87;
const byte Escape = 0x1B;
const byte Control = 0x11;
const byte Alt = 0x12;
const byte W = 0x57;
const byte Shift = 0x10;
const byte F22 = 0x85;
// Unrelated keys: idle, while the record key is held, just before teardown, and after it. Unassigned key codes, so
// they type nothing into any window even if the watcher below is lost.
const byte IdleKey = 0x97;
const byte HeldKey = 0x98;
const byte LastKey = 0x99;
const byte AfterKey = 0x9A;
const int ConflictRegistrationId = 0x6204;
const uint ControlAltShift = 0x0001 | 0x0002 | 0x0004;

if (args.Contains("--emit-quick-add", StringComparer.OrdinalIgnoreCase))
{
    SendKey(Control, keyDown: true);
    Thread.Sleep(30);
    SendKey(Alt, keyDown: true);
    Thread.Sleep(30);
    SendKey(W, keyDown: true);
    SendKey(W, keyDown: false);
    SendKey(Alt, keyDown: false);
    SendKey(Control, keyDown: false);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        inputKind = "SyntheticSendInput",
        emittedQuickAdd = true,
    }));
    return 0;
}

var target = new WindowsForegroundTargetProvider().CaptureForegroundTarget();
var conflictRegistered = NativeMethods.RegisterHotKey(
    0,
    ConflictRegistrationId,
    ControlAltShift,
    0x86);
var conflictDetected = false;
if (conflictRegistered)
{
    conflictDetected = !WindowsPushToTalkHook.TryCreate(
        "Ctrl+Alt+Shift+F23",
        out var conflictingHook,
        out var conflictError) &&
        conflictingHook is null &&
        conflictError?.Code == AppErrorCode.HotkeyConflict;
    NativeMethods.UnregisterHotKey(0, ConflictRegistrationId);
}

// INSTALLED BEFORE THE HOOK UNDER TEST, so Windows calls it after: what it sees is what the app let through. It
// swallows the keys this run sends, so they reach no window. A key without the tool's tag, a person's own included,
// is handed on unread.
using var watcher = KeyWatcher.Start(F24, F22, Escape, IdleKey, HeldKey, LastKey, AfterKey);

// Quick add is bound away from its Ctrl+Alt+W default, so this run sends no Ctrl or Alt.
if (!WindowsPushToTalkHook.TryCreate(
        "F24",
        DictationRecordingMode.PushToTalk,
        "Escape",
        "Shift+F22",
        out var hook,
        out var installationError) || hook is null)
{
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        inputKind = "SyntheticSendInput",
        installed = false,
        installationError = installationError?.Code.ToString(),
        targetFrozen = target?.IsValid == true,
        conflictDetected,
    }));
    return 2;
}

var signals = Channel.CreateUnbounded<PushToTalkSignal>();
hook.Signalled += (_, args) => signals.Writer.TryWrite(args.Signal);

Type(IdleKey);
SendKey(F24, keyDown: true);
SendKey(F24, keyDown: true);
Type(HeldKey);
SendKey(F24, keyDown: false);
var holdReleaseSignals = await ReadSignalsAsync(signals.Reader, count: 2);

SendKey(F24, keyDown: true);
hook.SetRecordingActive(active: true);
SendKey(Escape, keyDown: true);
SendKey(Escape, keyDown: false);
SendKey(F24, keyDown: false);
hook.SetRecordingActive(active: false);
var cancellationSignals = await ReadSignalsAsync(signals.Reader, count: 2);

SendKey(Shift, keyDown: true);
Type(F22);
SendKey(Shift, keyDown: false);
var quickAddSignals = await ReadSignalsAsync(signals.Reader, count: 1);

// Keys arrive in the order they were sent, so once the last one is here nothing sent before it can still come. Without
// it neither answer below is known, and both read as not proven.
Type(LastKey);
var sawLastKey = watcher.WaitFor(LastKey, keyDown: false);
var otherKeysPassedWhileInstalled = sawLastKey &&
    watcher.Saw(IdleKey, keyDown: true) && watcher.Saw(IdleKey, keyDown: false) &&
    watcher.Saw(HeldKey, keyDown: true) && watcher.Saw(HeldKey, keyDown: false);
var recordKeyWithheld = sawLastKey && !watcher.Saw(F24, keyDown: true) && !watcher.Saw(F24, keyDown: false);

await hook.DisposeAsync();

// Once the hook is gone its record key is an ordinary key again, and other keys still arrive.
Type(F24);
Type(AfterKey);
var keyboardNormalAfterTeardown = watcher.WaitFor(AfterKey, keyDown: false) &&
    watcher.Saw(F24, keyDown: true) && watcher.Saw(F24, keyDown: false) &&
    watcher.Saw(AfterKey, keyDown: true);
var summary = new
{
    inputKind = "SyntheticSendInput",
    installed = true,
    targetFrozen = target?.IsValid == true,
    conflictDetected,
    pressRelease = holdReleaseSignals is
        [PushToTalkSignal.Pressed, PushToTalkSignal.Released],
    cancellation = cancellationSignals is
        [PushToTalkSignal.Pressed, PushToTalkSignal.Cancelled],
    quickAdd = quickAddSignals is [PushToTalkSignal.QuickAdd],
    teardownReleasedHook = !hook.IsInstalled,
    otherKeysPassedWhileInstalled,
    recordKeyWithheld,
    keyboardNormalAfterTeardown,
};
Console.WriteLine(JsonSerializer.Serialize(summary));

return summary.targetFrozen &&
    summary.conflictDetected &&
    summary.pressRelease &&
    summary.cancellation &&
    summary.quickAdd &&
    summary.teardownReleasedHook &&
    summary.otherKeysPassedWhileInstalled &&
    summary.recordKeyWithheld &&
    summary.keyboardNormalAfterTeardown
    ? 0
    : 4;

static async Task<IReadOnlyList<PushToTalkSignal>> ReadSignalsAsync(
    ChannelReader<PushToTalkSignal> reader,
    int count)
{
    var result = new List<PushToTalkSignal>(count);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
    while (result.Count < count)
    {
        result.Add(await reader.ReadAsync(timeout.Token));
    }

    return result;
}

static void Type(byte virtualKey)
{
    SendKey(virtualKey, keyDown: true);
    SendKey(virtualKey, keyDown: false);
}

static void SendKey(byte virtualKey, bool keyDown)
{
    var input = new Input
    {
        Type = 1,
        Data = new InputUnion
        {
            Keyboard = new KeyboardInput
            {
                VirtualKey = virtualKey,
                Flags = keyDown ? 0u : 0x0002u,
                ExtraInfo = NativeMethods.ToolTag,
            },
        },
    };
    if (NativeMethods.SendInput(1, [input], Marshal.SizeOf<Input>()) != 1)
    {
        throw new InvalidOperationException("Synthetic keyboard input was rejected.");
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct Input
{
    public uint Type;
    public InputUnion Data;
}

[StructLayout(LayoutKind.Explicit)]
internal struct InputUnion
{
    [FieldOffset(0)]
    public KeyboardInput Keyboard;

    [FieldOffset(0)]
    public MouseInput Mouse;
}

[StructLayout(LayoutKind.Sequential)]
internal struct KeyboardInput
{
    public ushort VirtualKey;
    public ushort ScanCode;
    public uint Flags;
    public uint Time;
    public nuint ExtraInfo;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MouseInput
{
    public int DeltaX;
    public int DeltaY;
    public uint MouseData;
    public uint Flags;
    public uint Time;
    public nuint ExtraInfo;
}

/// <summary>A low-level keyboard hook that records the keys carrying the tool's tag and swallows the listed ones.</summary>
internal sealed class KeyWatcher : IDisposable
{
    private readonly uint[] _swallowed;
    private readonly ConcurrentQueue<(uint Key, bool Down)> _seen = new();
    private readonly NativeMethods.HookProcedure _procedure;
    private readonly Thread _thread;
    private nint _hook;
    private uint _threadId;

    private KeyWatcher(uint[] swallowed)
    {
        _swallowed = swallowed;
        _procedure = OnKey;
        _thread = new Thread(Pump) { IsBackground = true };
    }

    public static KeyWatcher Start(params uint[] swallowed)
    {
        var watcher = new KeyWatcher(swallowed);
        watcher._thread.Start();

        // Nothing may be typed without it: the letters would land in whatever window is in front.
        return SpinWait.SpinUntil(() => Volatile.Read(ref watcher._hook) != 0, 2_000)
            ? watcher
            : throw new InvalidOperationException("The watcher hook was not installed.");
    }

    public bool WaitFor(uint key, bool keyDown) => SpinWait.SpinUntil(() => Saw(key, keyDown), 2_000);

    public bool Saw(uint key, bool keyDown) => _seen.Contains((key, keyDown));

    public void Dispose()
    {
        NativeMethods.PostThreadMessage(_threadId, 0x0012 /* WM_QUIT */, 0, 0);
        _thread.Join(TimeSpan.FromSeconds(2));
    }

    private void Pump()
    {
        _threadId = NativeMethods.GetCurrentThreadId();
        Volatile.Write(ref _hook, NativeMethods.SetWindowsHookEx(
            13 /* WH_KEYBOARD_LL */, _procedure, NativeMethods.GetModuleHandle(null), 0));
        while (NativeMethods.GetMessage(out _, 0, 0, 0) > 0)
        {
        }

        NativeMethods.UnhookWindowsHookEx(_hook);
    }

    private nint OnKey(int code, nint message, nint data)
    {
        if (code >= 0)
        {
            var key = Marshal.PtrToStructure<HookedKey>(data);
            if (key.ExtraInfo == NativeMethods.ToolTag)
            {
                _seen.Enqueue((key.VirtualKey, message is 0x0100 or 0x0104));
                if (_swallowed.Contains(key.VirtualKey))
                {
                    return 1;
                }
            }
        }

        return NativeMethods.CallNextHookEx(_hook, code, message, data);
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct HookedKey
{
    public uint VirtualKey;
    public uint ScanCode;
    public uint Flags;
    public uint Time;
    public nuint ExtraInfo;
}

[StructLayout(LayoutKind.Sequential)]
internal struct ThreadMessage
{
    public nint Window;
    public uint Id;
    public nuint WParam;
    public nint LParam;
    public uint Time;
    public int X;
    public int Y;
}

internal static class NativeMethods
{
    /// <summary>Carried by every key this tool sends. Not the app's own tag, which the hook under test passes unread.</summary>
    internal const nuint ToolTag = 0x45575541;

    internal delegate nint HookProcedure(int code, nint message, nint data);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern nint SetWindowsHookEx(int hookId, HookProcedure procedure, nint module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    internal static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);

    [DllImport("user32.dll")]
    internal static extern int GetMessage(out ThreadMessage message, nint window, uint minimum, uint maximum);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool PostThreadMessage(uint threadId, uint message, nint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    internal static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    internal static extern nint GetModuleHandle(string? moduleName);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint SendInput(uint inputCount, Input[] inputs, int inputSize);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UnregisterHotKey(nint window, int id);
}
