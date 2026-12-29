using System.Runtime.InteropServices;
using System.Windows.Forms;
using EnviousWispr.Core.Diagnostics;

namespace EnviousWispr.Services.Input;

internal static partial class WindowsClipboardPaste
{
    internal static int NativeInputSize => Marshal.SizeOf<NativeInput>();

    internal static int NativeKeyboardInputSize => Marshal.SizeOf<NativeKeyboardInput>();

    internal static int NativeKeyboardFlagsOffset =>
        Marshal.OffsetOf<NativeKeyboardInput>(nameof(NativeKeyboardInput.Flags)).ToInt32();

    internal static readonly TimeSpan SyntheticPasteKeyHoldDuration = TimeSpan.FromMilliseconds(20);

    /// <summary>What one SendInput call took: all of it, or how far it got (-1 when there is no count) and why.</summary>
    internal readonly record struct KeyEvents(bool Complete, int Inserted, int Win32Error)
    {
        public static implicit operator KeyEvents(bool complete) => new(complete, complete ? 0 : -1, 0);
    }

    /// <summary>What the whole paste chord did; Failure is null when it went in.</summary>
    internal readonly record struct PasteKeySend(PasteSendFailure? Failure, int Inserted, int Win32Error)
    {
        public bool Sent => Failure is null;

        public static implicit operator PasteKeySend(bool sent) =>
            sent ? default : new(PasteSendFailure.Unavailable, 0, 0);
    }

    private static bool SendCtrlInsert() => SendInputs(BuildCtrlInsertInputs()).Complete;

    private static PasteKeySend SendCtrlV(int replacedSpaces = 0) =>
        SendHoldAndReleaseChord(
            BuildCtrlVInputs(), SyntheticPasteKeyHoldDuration, SendInputs, PumpingWait, BuildBackspaceInputs(replacedSpaces));

    private static PasteKeySend SendShiftInsert(int replacedSpaces = 0) =>
        SendHoldAndReleaseChord(
            BuildShiftInsertInputs(), SyntheticPasteKeyHoldDuration, SendInputs, PumpingWait, BuildBackspaceInputs(replacedSpaces));

    /// <summary>
    /// #3978: Dispatch key-down, hold on the STA clipboard thread without sleeping via
    /// <see cref="PumpingWait"/>, then release key-up so Chromium/Electron/TinyMCE editors
    /// observe a distinct key press rather than a zero-duration chord.
    /// </summary>
    /// <remarks>
    /// A KEY-DOWN THAT PUT IN NOTHING IS NOT RELEASED (#499): no key is held, a key-up is one more thing a
    /// target could answer, and the caller may try the chord again.
    ///
    /// KEYS THAT COME FIRST GO IN THE SAME SEND, before the modifier is down: they are then counted with the
    /// key-down, so a try after "nothing went in" never erases twice, and a Backspace is never a Ctrl+Backspace.
    /// </remarks>
    internal static PasteKeySend SendHoldAndReleaseChord(
        NativeInput[] fullChord,
        TimeSpan holdDuration,
        Func<NativeInput[], KeyEvents> send,
        Action<TimeSpan> wait,
        NativeInput[]? first = null)
    {
        first ??= [];
        if (fullChord.Length < 2 || fullChord.Length % 2 != 0)
        {
            var whole = send(fullChord);
            return whole.Complete ? true : Failed(PasteSendFailure.Unavailable, whole);
        }

        var mid = fullChord.Length / 2;
        NativeInput[] down = [.. first, .. fullChord[..mid]];
        var up = fullChord[mid..];
        var pressed = send(down);
        if (!pressed.Complete)
        {
            if (pressed.Inserted != 0)
            {
                _ = send([.. first.Where(key => (key.Union.Keyboard.Flags & KeyEventKeyUp) != 0), .. up]);
            }

            return Failed(
                pressed.Inserted switch
                {
                    0 => PasteSendFailure.KeyDownNothingSent,
                    > 0 => PasteSendFailure.KeyDownPartlySent,
                    _ => PasteSendFailure.Unavailable,
                },
                pressed);
        }

        var released = false;
        try
        {
            wait(holdDuration);
            var lifted = send(up);
            released = lifted.Complete;
            return released ? true : Failed(PasteSendFailure.KeyUpFailed, lifted);
        }
        finally
        {
            if (!released)
            {
                _ = send(up);
            }
        }

        static PasteKeySend Failed(PasteSendFailure failure, KeyEvents events) =>
            new(failure, Math.Max(0, events.Inserted), events.Win32Error);
    }

    /// <summary>The kind of desktop that is receiving input now. Its name is compared here and never kept.</summary>
    internal static PasteDesktopKind ReadInputDesktopKind()
    {
        var desktop = OpenInputDesktop(0, false, DesktopReadObjects);
        if (desktop == IntPtr.Zero)
        {
            return PasteDesktopKind.CouldNotOpen;
        }

        try
        {
            var name = new char[64];
            if (!GetUserObjectInformation(desktop, UserObjectName, name, name.Length * sizeof(char), out _))
            {
                return PasteDesktopKind.CouldNotOpen;
            }

            var length = Array.IndexOf(name, '\0');
            return name.AsSpan(0, length < 0 ? name.Length : length).Equals("Default", StringComparison.OrdinalIgnoreCase)
                ? PasteDesktopKind.Ordinary
                : PasteDesktopKind.Other;
        }
        finally
        {
            _ = CloseDesktop(desktop);
        }
    }

    /// <summary>The copy chord for reading a selection. Ref: #714.</summary>
    /// <remarks>
    /// CTRL+INSERT, NEVER CTRL+C: the same copy in Windows programs, and it never stops a program running in a
    /// terminal, the terminals this app cannot recognise included. Insert is sent extended: without the flag, with
    /// Num Lock on, it arrives as the 0 of the number pad.
    /// </remarks>
    internal static NativeInput[] BuildCtrlInsertInputs() =>
    [
        MakeInput(VkControl, keyUp: false),
        MakeInput(VkInsert, keyUp: false, extended: true),
        MakeInput(VkInsert, keyUp: true, extended: true),
        MakeInput(VkControl, keyUp: true),
    ];

    /// <summary>Takes back the space after the last dictation, for a paste that starts with its full stop.</summary>
    internal static NativeInput[] BuildBackspaceInputs(int count) =>
    [
        .. Enumerable.Range(0, count).SelectMany(static _ => new[]
        {
            MakeInput(VkBack, keyUp: false),
            MakeInput(VkBack, keyUp: true),
        }),
    ];

    internal static NativeInput[] BuildCtrlVInputs() =>
    [
        MakeInput(VkControl, keyUp: false),
        MakeInput(VkV, keyUp: false),
        MakeInput(VkV, keyUp: true),
        MakeInput(VkControl, keyUp: true),
    ];

    internal static NativeInput[] BuildShiftInsertInputs() =>
    [
        MakeInput(VkShift, keyUp: false),
        MakeInput(VkInsert, keyUp: false, extended: true),
        MakeInput(VkInsert, keyUp: true, extended: true),
        MakeInput(VkShift, keyUp: true),
    ];

    private static KeyEvents SendInputs(NativeInput[] inputs)
    {
        if (NativeInputSize != 40)
        {
            return false;
        }

        var inserted = (int)SendInput(checked((uint)inputs.Length), inputs, NativeInputSize);
        // READ AT ONCE, before the release send or anything else can set its own.
        return inserted == inputs.Length
            ? true
            : new KeyEvents(false, inserted, Marshal.GetLastWin32Error());
    }

    private static NativeInput MakeInput(ushort virtualKey, bool keyUp, bool extended = false) => new()
    {
        Type = InputKeyboard,
        Union = new NativeInputUnion
        {
            Keyboard = new NativeKeyboardInput
            {
                VirtualKey = virtualKey,
                Flags = (extended ? KeyEventExtendedKey : 0u) | (keyUp ? KeyEventKeyUp : 0u),
                // THE APP'S OWN KEYSTROKE, SO ITS OWN HOOK STEPS ASIDE. With a last-dictation shortcut bound to
                // Ctrl+V or Ctrl+C, the hook would otherwise swallow the very paste or copy this sends. Ref: #206.
                ExtraInfo = MenuKeyMask.Tag,
            },
        },
    };

    private sealed class ClipboardMessageWindow : NativeWindow, IDisposable
    {
        public ClipboardMessageWindow()
        {
            CreateHandle(new CreateParams { Parent = new IntPtr(-3) });
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
            {
                DestroyHandle();
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeInput
    {
        public uint Type;
        public NativeInputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    internal struct NativeInputUnion
    {
        [FieldOffset(0)]
        public NativeKeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeKeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(
        uint inputCount,
        NativeInput[] inputs,
        int inputSize);

    private const uint DesktopReadObjects = 0x0001;
    private const int UserObjectName = 2;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint desiredAccess);

    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformation(IntPtr userObject, int index, [Out] char[] information, int length, out int needed);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr newOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint EnumClipboardFormats(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint format, IntPtr memory);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClipboardFormatName(uint format, [Out] char[] formatName, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormat(string formatName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr memory);

    [DllImport("gdi32.dll")]
    private static extern uint GetEnhMetaFileBits(IntPtr enhMetaFile, uint bufferSize, [Out] byte[]? buffer);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SetEnhMetaFileBits(uint bufferSize, byte[] data);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteEnhMetaFile(IntPtr enhMetaFile);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr gdiObject);

    [DllImport("gdi32.dll")]
    private static extern uint GetMetaFileBitsEx(IntPtr metaFile, uint bufferSize, [Out] byte[]? buffer);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SetMetaFileBitsEx(uint bufferSize, byte[] data);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteMetaFile(IntPtr metaFile);
}
