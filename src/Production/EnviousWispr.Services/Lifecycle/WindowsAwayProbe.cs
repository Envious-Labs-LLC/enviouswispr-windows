using System.Runtime.InteropServices;
using EnviousWispr.Core.Distribution;

namespace EnviousWispr.Services.Lifecycle;

/// <summary>Asks Windows whether somebody is at the PC. A question Windows does not answer is null, never a guess.</summary>
public static class WindowsAwayProbe
{
    private const int SystemExecutionState = 16;
    private const uint DisplayRequired = 0x2;

    // How far ahead of the tick count an input time is still read as "just now" and not as a wrapped, very old one.
    private const uint InputAheadTolerance = 60_000;

    public static AwayMoment Read() => new(ReadSinceInput(), ReadScreenKeptOn(), ReadFullScreenApp());

    /// <summary>The time since the last input, from two 32-bit millisecond counts that start over every 49.7 days.</summary>
    internal static TimeSpan Elapsed(uint tickCount, uint lastInput) =>
        unchecked(lastInput - tickCount) <= InputAheadTolerance
            ? TimeSpan.Zero
            : TimeSpan.FromMilliseconds(unchecked(tickCount - lastInput));

    /// <summary>What a notification state says about a full-screen program; null for a state we do not know.</summary>
    internal static bool? IsFullScreen(int notificationState) => notificationState switch
    {
        // Busy, a full-screen game, and presentation mode.
        2 or 3 or 4 => true,
        // Not present, accepts notifications, quiet time, and a Store app.
        1 or 5 or 6 or 7 => false,
        _ => null,
    };

    private static TimeSpan? ReadSinceInput()
    {
        try
        {
            var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };

            // The input time is read first, so the tick count is not older than it.
            return GetLastInputInfo(ref info) ? Elapsed(GetTickCount(), info.Time) : null;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return null;
        }
    }

    private static bool? ReadScreenKeptOn()
    {
        try
        {
            var status = CallNtPowerInformation(SystemExecutionState, IntPtr.Zero, 0, out var state, sizeof(uint));
            return status == 0 ? (state & DisplayRequired) != 0 : null;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return null;
        }
    }

    private static bool? ReadFullScreenApp()
    {
        try
        {
            return SHQueryUserNotificationState(out var state) == 0 ? IsFullScreen(state) : null;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetTickCount();

    [DllImport("powrprof.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CallNtPowerInformation(
        int informationLevel, IntPtr inputBuffer, uint inputLength, out uint outputBuffer, uint outputLength);

    [DllImport("shell32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHQueryUserNotificationState(out int state);
}
