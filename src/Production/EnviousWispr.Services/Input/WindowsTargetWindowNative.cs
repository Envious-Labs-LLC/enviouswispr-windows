using System.Runtime.InteropServices;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;

namespace EnviousWispr.Services.Input;

/// <summary>How a pasted-into window answered a no-op message.</summary>
internal enum TargetWindowReply
{
    Answers,
    Silent,
    Gone,
}

internal static class WindowsTargetWindowNative
{
    private const uint MonitorDefaultToNearest = 2;
    private const uint WmGetObject = 0x003D;
    private const uint SmtoAbortIfHung = 0x0002;
    private const uint WakeTimeoutMilliseconds = 50;
    private const uint AnswerTimeoutMilliseconds = 100;
    private const uint SmtoErrorOnExit = 0x0020;
    private const uint WmGetTextLength = 0x000E;
    private const uint EmSetSel = 0x00B1;
    private const uint EmReplaceSel = 0x00C2;
    private const uint EmEmptyUndoBuffer = 0x00CD;
    private const uint EmGetLimitText = 0x00D5;
    private const uint GaRoot = 2;
    private const nint EsMultiline = 0x0004;
    private const nint EsAutoVScroll = 0x0040;
    private const nint EsAutoHScroll = 0x0080;
    // Long enough for a dialog that is briefly busy, and well under the five seconds at which Windows calls a
    // window hung. Ref: #758.
    private const uint ClassicEditTimeoutMilliseconds = 2000;
    private static readonly nint ObjidClient = unchecked((nint)(-4));
    private static readonly nint UiaRootObjectId = unchecked((nint)(-25));
    private const int GwlStyle = -16;
    private const nint WsCaption = 0x00C00000;
    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;
    private const int VkV = 0x56;
    private const int VkLeftWindows = 0x5B;
    private const int VkRightWindows = 0x5C;

    internal static TargetContextStatus ActivateAndValidateWindow(
        TargetWindowId target,
        UiaPreparationBudget budget,
        out bool wasReactivated,
        bool activate = true)
    {
        wasReactivated = false;
        if (!target.IsValid || !IsWindow(target.Value))
        {
            return TargetContextStatus.TargetUnavailable;
        }

        _ = GetWindowThreadProcessId(target.Value, out var currentProcessId);
        if (target.ProcessId == 0 || currentProcessId != target.ProcessId)
        {
            return TargetContextStatus.TargetChanged;
        }

        var integrity = WindowsWindowIdentity.TryIsHigherIntegrityProcess(target.ProcessId);
        if (integrity is null or true)
        {
            return TargetContextStatus.Elevated;
        }

        if (activate && GetForegroundWindow() != target.Value)
        {
            wasReactivated = true;
            _ = WindowsWindowIdentity.TryRestoreAndFocus(target.Value);
            while (GetForegroundWindow() != target.Value && !budget.IsExhausted)
            {
                Thread.Sleep(25);
            }
        }

        return GetForegroundWindow() == target.Value
            ? TargetContextStatus.Available
            : TargetContextStatus.TargetChanged;
    }

    internal static bool IsSameForegroundWindowAndProcess(TargetWindowId target)
    {
        if (GetForegroundWindow() != target.Value)
        {
            return false;
        }

        _ = GetWindowThreadProcessId(target.Value, out var processId);
        return processId == target.ProcessId;
    }

    internal static nint CurrentForegroundWindow() => GetForegroundWindow();

    internal static bool AnyInputKeyHeld() =>
        IsKeyHeld(VkControl) ||
        IsKeyHeld(VkMenu) ||
        IsKeyHeld(VkShift) ||
        IsKeyHeld(VkLeftWindows) ||
        IsKeyHeld(VkRightWindows) ||
        IsKeyHeld(VkV);

    private static bool IsKeyHeld(int virtualKey) =>
        (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    internal static bool IsFullscreen(nint window)
    {
        // A maximized window with a title bar is a window, not a full screen, even where no taskbar shows (#713).
        if (IsZoomed(window) && (GetWindowLongPtr(window, GwlStyle) & WsCaption) == WsCaption)
        {
            return false;
        }

        if (!GetWindowRect(window, out var windowRect))
        {
            return false;
        }

        var monitor = MonitorFromWindow(window, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return monitor != 0 &&
            GetMonitorInfo(monitor, ref info) &&
            windowRect.Left <= info.Monitor.Left &&
            windowRect.Top <= info.Monitor.Top &&
            windowRect.Right >= info.Monitor.Right &&
            windowRect.Bottom >= info.Monitor.Bottom;
    }

    /// <summary>Whether the pasted-into window still exists and its thread is serving messages.</summary>
    internal static TargetWindowReply AskWindow(TargetWindowId target)
    {
        if (!IsStillThatWindow(target))
        {
            return TargetWindowReply.Gone;
        }

        if (SendMessageTimeout(target.Value, 0 /* WM_NULL */, 0, 0, SmtoAbortIfHung, AnswerTimeoutMilliseconds, out _) != 0)
        {
            return TargetWindowReply.Answers;
        }

        // The send also fails for a window that closed while it was being asked.
        return IsStillThatWindow(target) ? TargetWindowReply.Silent : TargetWindowReply.Gone;
    }

    private static bool IsStillThatWindow(TargetWindowId target)
    {
        if (!IsWindow(target.Value))
        {
            return false;
        }

        _ = GetWindowThreadProcessId(target.Value, out var processId);
        return processId == target.ProcessId;
    }

    /// <summary>
    /// Issues a bounded <c>WM_GETOBJECT</c> UIA/MSAA accessibility wake nudge so cold
    /// Chromium/Electron hosts activate their accessibility tree before a focused-element retry.
    /// </summary>
    internal static bool TryWakeAccessibilityTree(nint window)
    {
        if (window == 0 || !IsWindow(window))
        {
            return false;
        }

        var wokeUia = SendMessageTimeout(
            window,
            WmGetObject,
            0,
            UiaRootObjectId,
            SmtoAbortIfHung,
            WakeTimeoutMilliseconds,
            out _) != 0;
        var wokeMsaa = SendMessageTimeout(
            window,
            WmGetObject,
            0,
            ObjidClient,
            SmtoAbortIfHung,
            WakeTimeoutMilliseconds,
            out _) != 0;
        return wokeUia || wokeMsaa;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint window);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(nint window);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint window, int index);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    /// <summary>
    /// Puts a classic edit box's caret at its end, over the last characters to be replaced if any, ready for <see cref="AppendKeepingUndo"/>. False means the caller
    /// writes the old way: it is not such a box, the box does not scroll or the text would pass its length limit (in
    /// both, replacing a selection cuts the text short without saying), or it did not answer. No text has been written
    /// either way.
    /// </summary>
    internal static bool PrepareAppend(nint box, TargetWindowId target, int existingLength, int addedLength, int replacedLength = 0)
    {
        if (box == 0 || GetAncestor(box, GaRoot) != target.Value ||
            !WindowsTextDeliveryPolicy.IsClassicEditClass(WindowsWindowIdentity.TryGetClassName(box)) ||
            !Scrolls(box) ||
            !AskBox(box, WmGetTextLength, 0, 0, out var length) || length != (nuint)existingLength ||
            !AskBox(box, EmGetLimitText, 0, 0, out var limit) || limit < (nuint)(existingLength - replacedLength) + (nuint)addedLength)
        {
            return false;
        }

        // Undo holds one step. Emptying it first stops this text joining the step before it, so Ctrl+Z takes back
        // the dictation alone.
        return AskBox(box, EmSetSel, (nuint)(existingLength - replacedLength), existingLength, out _) &&
            AskBox(box, EmEmptyUndoBuffer, 0, 0, out _);
    }

    /// <summary>
    /// Whether a classic or rich edit window was made to hold several lines. Null when its style could not be read:
    /// no window, or one that answered nothing, which is never taken for one line (#786).
    /// </summary>
    internal static bool? IsMultilineBox(nint box)
    {
        var style = box == 0 ? 0 : GetWindowLongPtr(box, GwlStyle);
        return style == 0 ? null : (style & EsMultiline) != 0;
    }

    private static bool Scrolls(nint box)
    {
        var style = GetWindowLongPtr(box, GwlStyle);
        return (style & ((style & EsMultiline) != 0 ? EsAutoVScroll : EsAutoHScroll)) != 0;
    }

    /// <summary>Writes at the caret with Ctrl+Z kept. After this call the text may still arrive when it returns false.</summary>
    internal static bool AppendKeepingUndo(nint box, string text) =>
        SendTextTimeout(box, EmReplaceSel, 1 /* can undo */, text, SmtoAbortIfHung | SmtoErrorOnExit,
            ClassicEditTimeoutMilliseconds, out _) != 0;

    private static bool AskBox(nint box, uint message, nuint wParam, nint lParam, out nuint result) =>
        SendWideTimeout(box, message, wParam, lParam, SmtoAbortIfHung | SmtoErrorOnExit,
            ClassicEditTimeoutMilliseconds, out result) != 0;

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    private static extern nint SendWideTimeout(
        nint window, uint message, nuint wParam, nint lParam, uint flags, uint timeoutMilliseconds, out nuint result);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SendTextTimeout(
        nint window, uint message, nuint wParam, string text, uint flags, uint timeoutMilliseconds, out nuint result);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SendMessageTimeout(
        nint window,
        uint message,
        nuint wParam,
        nint lParam,
        uint flags,
        uint timeoutMilliseconds,
        out nuint result);
}
