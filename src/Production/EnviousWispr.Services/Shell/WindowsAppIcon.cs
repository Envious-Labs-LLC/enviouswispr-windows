using System.Runtime.InteropServices;
using EnviousWispr.Core.Meetings;
using Microsoft.Win32;

namespace EnviousWispr.Services.Shell;

/// <summary>Reads the picture Windows itself shows for an installed app.</summary>
public static class WindowsAppIcon
{
    // Where Windows lists each call app; the first one installed gives its picture. Webex has no fixed Start menu id.
    private static readonly Dictionary<string, string[]> CallApps = new(StringComparer.Ordinal)
    {
        ["zoom"] = [Listed("zoom.us.Zoom Video Meetings")],
        ["teams"] = [Listed("MSTeams_8wekyb3d8bbwe!MSTeams"), Listed("com.squirrel.Teams.Teams")],
        ["slack"] = [Listed("91750D7E.Slack_8she8kybcnzg4!Slack"), Listed("com.squirrel.slack.slack")],
        ["webex"] =
        [
            @"%ProgramFiles%\Cisco Spark\CiscoCollabHost.exe",
            @"%LOCALAPPDATA%\CiscoSparkLauncher\CiscoCollabHost.exe",
        ],
        ["discord"] =
        [
            Listed("com.squirrel.Discord.Discord"),
            Listed("com.squirrel.DiscordPTB.DiscordPTB"),
            Listed("com.squirrel.DiscordCanary.DiscordCanary"),
        ],
    };

    /// <summary>The picture of a built-in call app, or for the browser switch that of the browser in use.</summary>
    /// <returns>Square, premultiplied BGRA, top row first; null when Windows knows no such app.</returns>
    public static byte[]? ForCallApp(string switchId, int size)
    {
        var places = switchId == CallAppCatalog.BrowserSwitch
            ? DefaultBrowser() is { } browser ? [browser] : []
            : CallApps.GetValueOrDefault(switchId, []);
        return places.Select(place => Read(Environment.ExpandEnvironmentVariables(place), size)).FirstOrDefault(icon => icon is not null);
    }

    public static byte[]? ForAddedApp(AddedCallApp app, int size)
    {
        ArgumentNullException.ThrowIfNull(app);
        var place = app.AppId is { } id ? Listed(id) : ProgramFile(app);
        return place is null ? null : Read(place, size);
    }

    private static string Listed(string appId) => $@"shell:AppsFolder\{appId}";

    // The saved folder has a * for every version number, so the newest folder that fits is the app now.
    private static string? ProgramFile(AddedCallApp app)
    {
        if (app.Folder is not { Length: > 0 } folder)
        {
            return null;
        }

        try
        {
            var parts = folder.Split('\\');
            string[] found = [parts[0] + "\\"];
            foreach (var part in parts.Skip(1))
            {
                found = part.Contains('*')
                    ? [.. found.Where(Directory.Exists).SelectMany(parent => Directory.EnumerateDirectories(parent, part))]
                    : [.. found.Select(parent => Path.Combine(parent, part))];
            }

            return found.Select(parent => Path.Combine(parent, app.FileName))
                .Where(File.Exists)
                .MaxBy(File.GetLastWriteTimeUtc);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    // Only a browser whose calls are noticed, so the picture never promises another one.
    private static string? DefaultBrowser()
    {
        try
        {
            using var choice = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            if (choice?.GetValue("ProgId") is not string id)
            {
                return null;
            }

            using var command = Registry.ClassesRoot.OpenSubKey($@"{id}\shell\open\command");
            var line = command?.GetValue(null) as string;
            var end = line?.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) ?? -1;
            var path = end < 0 ? null : line![..(end + 4)].TrimStart('"');
            return CallAppCatalog.SwitchFor(Path.GetFileNameWithoutExtension(path)) == CallAppCatalog.BrowserSwitch ? path : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or ArgumentException)
        {
            return null;
        }
    }

    private static byte[]? Read(string place, int size)
    {
        var kind = typeof(IShellItemImageFactory).GUID;
        if (SHCreateItemFromParsingName(place, 0, in kind, out var item) != 0 || item is null)
        {
            return null;
        }

        nint bitmap = 0;
        try
        {
            // 4: the icon, never a preview of the file.
            if (item.GetImage(new ImageSize { Width = size, Height = size }, 4, out bitmap) != 0 || bitmap == 0)
            {
                return null;
            }

            var pixels = new byte[size * size * 4];
            var header = new BitmapHeader
            {
                Size = Marshal.SizeOf<BitmapHeader>(),
                Width = size,
                Height = -size, // Negative: the top row comes first.
                Planes = 1,
                BitCount = 32,
            };
            var screen = GetDC(0);
            var rows = GetDIBits(screen, bitmap, 0, (uint)size, pixels, ref header, 0);
            _ = ReleaseDC(0, screen);
            return rows == size ? pixels : null;
        }
        finally
        {
            if (bitmap != 0)
            {
                _ = DeleteObject(bitmap);
            }

            _ = Marshal.ReleaseComObject(item);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ImageSize
    {
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public short Planes;
        public short BitCount;
        public int Compression;
        public int ImageBytes;
        public int XPerMeter;
        public int YPerMeter;
        public int ColorsUsed;
        public int ColorsImportant;
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(ImageSize size, int flags, out nint bitmap);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        string name, nint context, in Guid kind, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? item);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    private static extern nint GetDC(nint window);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint window, nint context);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        nint context, nint bitmap, uint start, uint lines, [Out] byte[] pixels, ref BitmapHeader header, uint usage);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint bitmap);
}
