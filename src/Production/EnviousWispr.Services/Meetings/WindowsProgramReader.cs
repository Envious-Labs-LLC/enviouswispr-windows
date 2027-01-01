using System.Diagnostics;
using System.Runtime.InteropServices;
using EnviousWispr.Core.Meetings;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace EnviousWispr.Services.Meetings;

/// <summary>Reads running programs with the least access Windows offers. What it does not say is null.</summary>
public sealed class WindowsProgramReader : IRunningProgramSource
{
    private const uint QueryLimitedInformation = 0x1000;

    public static string WindowsFolder => Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    public RunningProgram? Read(int processId)
    {
        // 0 and 4 are Windows itself.
        if (processId <= 4)
        {
            return null;
        }

        using var process = OpenProcess(QueryLimitedInformation, inheritHandle: false, processId);
        var path = new char[32_768];
        var length = path.Length;
        if (process.IsInvalid ||
            !QueryFullProcessImageName(process, 0, path, ref length) ||
            !GetProcessTimes(process, out var created, out _, out _, out _))
        {
            return null;
        }

        var file = new string(path, 0, length);
        var basic = default(ProcessBasicInformation);
        var parent = NtQueryInformationProcess(process, 0, ref basic, Marshal.SizeOf<ProcessBasicInformation>(), out _) == 0
            ? (int)basic.InheritedFromUniqueProcessId
            : 0;
        return new RunningProgram(
            processId,
            file,
            DateTimeOffset.FromFileTime(created),
            parent,
            AppIdOf(process, file),
            DescriptionOf(file));
    }

    /// <summary>The programs that have a window open.</summary>
    public static IReadOnlyList<int> ProgramsWithWindows()
    {
        var found = new List<int>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.MainWindowHandle != IntPtr.Zero)
                {
                    found.Add(process.Id);
                }
            }
        }

        return found;
    }

    /// <summary>The program files of every browser registered with Windows.</summary>
    public static IReadOnlySet<string> RegisteredBrowsers()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            foreach (var view in new[] { @"SOFTWARE\Clients\StartMenuInternet", @"SOFTWARE\WOW6432Node\Clients\StartMenuInternet" })
            {
                try
                {
                    using var browsers = root.OpenSubKey(view);
                    foreach (var browser in browsers?.GetSubKeyNames() ?? [])
                    {
                        using var command = browsers!.OpenSubKey(browser + @"\shell\open\command");
                        if (command?.GetValue(null) is string line && ProgramFileIn(line) is { } file)
                        {
                            found.Add(file);
                        }
                    }
                }
                catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException or IOException)
                {
                }
            }
        }

        return found;
    }

    // "C:\...\browser.exe" -arguments, quoted or not.
    private static string? ProgramFileIn(string command)
    {
        var end = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return end < 0 ? null : Path.GetFileName(command[..(end + 4)].TrimStart('"'));
    }

    // A Store app by its own id, which an update keeps; a packaged program without one by its package and file.
    private static string? AppIdOf(SafeProcessHandle process, string path)
    {
        var id = new char[256];
        var length = id.Length;
        if (GetApplicationUserModelId(process, ref length, id) == 0)
        {
            return Text(id, length);
        }

        length = id.Length;
        return GetPackageFamilyName(process, ref length, id) == 0 ? $"{Text(id, length)}|{Path.GetFileName(path)}" : null;
    }

    // The length Windows gives back counts the ending zero.
    private static string Text(char[] buffer, int length) => new(buffer, 0, Math.Max(0, length - 1));

    private static string? DescriptionOf(string path)
    {
        try
        {
            var version = FileVersionInfo.GetVersionInfo(path);
            return string.IsNullOrWhiteSpace(version.FileDescription) ? version.ProductName : version.FileDescription;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public nint ExitStatus;
        public nint PebBaseAddress;
        public nint AffinityMask;
        public nint BasePriority;
        public nint UniqueProcessId;
        public nint InheritedFromUniqueProcessId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, [Out] char[] name, ref int size);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref int length, [Out] char[] id);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackageFamilyName(SafeProcessHandle process, ref int length, [Out] char[] name);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        SafeProcessHandle process, int informationClass, ref ProcessBasicInformation information, int length, out int returned);
}
