using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace EnviousWispr.Core.Runtime;

/// <summary>
/// Keeps a process a person is waiting for out of Windows power throttling ("efficiency mode").
/// </summary>
/// <remarks>
/// The app is used from the tray with another program in front, and Windows then runs the speech
/// and polish processes slower: speech took about a seventh longer to arrive for a 30 second take, and
/// polish somewhat longer (#538). Only execution speed is opted out; priority, timer resolution and everything else are left to Windows.
/// </remarks>
public static class WindowsPowerThrottling
{
    private const int ProcessPowerThrottling = 4;
    private const uint CurrentVersion = 1;
    private const uint ExecutionSpeed = 0x1;

    /// <summary>Best effort: false leaves the process as Windows had it, which only costs speed.</summary>
    public static bool TryKeepAtFullSpeed(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        // Controlled and off. A clear control bit would hand the decision back to Windows.
        var state = new State { Version = CurrentVersion, ControlMask = ExecutionSpeed, StateMask = 0 };
        try
        {
            return SetProcessInformation(process.Handle, ProcessPowerThrottling, ref state, Marshal.SizeOf<State>());
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Whether execution speed throttling is switched off for the process; null where Windows cannot say.</summary>
    internal static bool? IsKeptAtFullSpeed(Process process)
    {
        var state = new State { Version = CurrentVersion };
        if (!OperatingSystem.IsWindows() ||
            !GetProcessInformation(process.Handle, ProcessPowerThrottling, ref state, Marshal.SizeOf<State>()))
        {
            return null;
        }

        return (state.ControlMask & ExecutionSpeed) != 0 && (state.StateMask & ExecutionSpeed) == 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct State
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(nint process, int informationClass, ref State information, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessInformation(nint process, int informationClass, ref State information, int size);
}
