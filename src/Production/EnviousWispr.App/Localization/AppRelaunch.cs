using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace EnviousWispr.App.Localization;

/// <summary>Closes the app and opens it again, so a setting read only at start applies (#834).</summary>
/// <remarks>
/// THE NEW COPY IS STARTED FIRST AND WAITS FOR THE OLD ONE. A start that Windows refuses is then known while the app
/// is still whole, and it keeps running. Started the other way round, a failed start would leave no app.
/// </remarks>
internal static class AppRelaunch
{
    private const string AfterArgument = "--relaunch-after";

    // Longer than an orderly exit may take. After it the new copy goes on, and finds the old one by the app's
    // single-instance lock.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>At the start of the new copy: waits for the one that asked, and returns the other arguments.</summary>
    public static string[] WaitForTheOldCopy(string[] args)
    {
        var at = Array.IndexOf(args, AfterArgument);
        if (at < 0)
        {
            return args;
        }

        if (at + 1 < args.Length &&
            int.TryParse(args[at + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var processId))
        {
            try
            {
                using var old = Process.GetProcessById(processId);
                _ = old.WaitForExit(Patience);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
            {
                // It has gone already.
            }
        }

        return [.. args[..at], .. args[Math.Min(at + 2, args.Length)..]];
    }

    /// <summary>Starts the copy that takes over. False, and nothing has changed, when Windows would not start it.</summary>
    public static bool TryStartNextCopy()
    {
        if (ProgramPath() is not { } path)
        {
            return false;
        }

        try
        {
            var start = new ProcessStartInfo(path) { UseShellExecute = false };
            start.ArgumentList.Add(AfterArgument);
            start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            using var next = Process.Start(start);
            return next is not null;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    private static string? ProgramPath()
    {
#if !ENVIOUSWISPR_UNPACKAGED
        try
        {
            // An installed package is started through its alias; its program file started directly loses the package.
            var alias = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft",
                "WindowsApps",
                Windows.ApplicationModel.Package.Current.Id.FamilyName,
                "EnviousWispr.exe");
            return alias;
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // A copy that runs unpackaged, from a build folder.
        }
#endif
        return Environment.ProcessPath;
    }
}
