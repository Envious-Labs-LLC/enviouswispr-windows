using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace EnviousWispr.Core.Meetings;

/// <summary>A running program, as far as Windows lets this app see it.</summary>
public sealed record RunningProgram(
    int ProcessId,
    string Path,
    DateTimeOffset StartedAtUtc,
    int ParentProcessId,
    string? AppId = null,
    string? Description = null);

/// <summary>Reads the programs on this PC. Null and empty are Windows not saying.</summary>
public interface IRunningProgramSource
{
    RunningProgram? Read(int processId);
}

public enum AddCallAppRefusal
{
    OwnApp = 0,
    Browser = 1,
    AlreadyThere = 2,
    SharedPart = 3,
    Unreadable = 4,
}

/// <summary>A program offered in the "Add a call app" list.</summary>
public sealed record CallAppCandidate(AddedCallApp App, bool UsesMicrophone, AddCallAppRefusal? Refusal);

/// <summary>
/// A program a person added as a call app. It is known by its Store app id, or by its file name and its folder with
/// version numbers left out, so an update that moves it to a new version folder keeps it.
/// </summary>
public sealed partial record AddedCallApp(string Name, string FileName, string? AppId = null, string? Folder = null, bool IsOff = false)
{
    public const int MaximumCount = 50;
    public const int MaximumNameLength = 128;
    public const int MaximumIdentityLength = 1_024;

    // A helper is this many starts below its app at the most.
    private const int MaximumOwnerSteps = 5;

    private static readonly string[] SharedHosts = ["msedgewebview2", "java", "javaw", "python", "pythonw", "dotnet"];

    [JsonIgnore]
    public string Identity => AppId ?? $"{Folder}\\{FileName}";

    public static AddedCallApp From(RunningProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        var fileName = System.IO.Path.GetFileName(program.Path);
        var bare = System.IO.Path.GetFileNameWithoutExtension(program.Path);
        var name = program.Description?.Trim();
        // A name the app gives a built-in service would be treated as that service.
        if (string.IsNullOrEmpty(name) || CallAppCatalog.IsBuiltInName(name))
        {
            name = bare;
        }

        name = name.Length > MaximumNameLength ? name[..MaximumNameLength] : name;
        return program.AppId is { Length: > 0 } appId
            ? new(name, fileName, appId)
            : new(name, fileName, Folder: Versions().Replace(System.IO.Path.GetDirectoryName(program.Path) ?? string.Empty, "*"));
    }

    public bool Matches(RunningProgram program) =>
        string.Equals(Identity, From(program).Identity, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The holder, then each program that it is a helper of: one whose folder holds the helper's file, or that shows
    /// its web page through WebView2. A parent that started after its child is another process with the old number.
    /// </summary>
    public static IReadOnlyList<RunningProgram> SelfAndOwners(
        RunningProgram holder,
        IRunningProgramSource programs,
        string windowsFolder)
    {
        ArgumentNullException.ThrowIfNull(holder);
        ArgumentNullException.ThrowIfNull(programs);
        var chain = new List<RunningProgram> { holder };
        var current = holder;
        for (var step = 0; step < MaximumOwnerSteps; step++)
        {
            if (programs.Read(current.ParentProcessId) is not { } parent ||
                parent.StartedAtUtc > current.StartedAtUtc ||
                IsInside(parent.Path, windowsFolder) ||
                !(IsNamed(current.Path, "msedgewebview2") ||
                    IsInside(current.Path, System.IO.Path.GetDirectoryName(parent.Path))))
            {
                break;
            }

            chain.Add(current = parent);
        }

        return chain;
    }

    /// <summary>Why this program cannot be added, or null when it can.</summary>
    public static AddCallAppRefusal? Refusal(
        RunningProgram? program,
        IReadOnlyList<AddedCallApp> added,
        IReadOnlySet<string> registeredBrowsers,
        string windowsFolder)
    {
        ArgumentNullException.ThrowIfNull(added);
        ArgumentNullException.ThrowIfNull(registeredBrowsers);
        // A path too long to be saved would make the whole settings save fail.
        if (program is null || From(program).Identity.Length > MaximumIdentityLength)
        {
            return AddCallAppRefusal.Unreadable;
        }

        var bare = System.IO.Path.GetFileNameWithoutExtension(program.Path);
        if (bare.StartsWith("EnviousWispr", StringComparison.OrdinalIgnoreCase))
        {
            return AddCallAppRefusal.OwnApp;
        }

        var role = CallAppCatalog.ClassifyProcess(bare, out _);
        if (role == CallAppRole.Browser || registeredBrowsers.Contains(System.IO.Path.GetFileName(program.Path)))
        {
            return AddCallAppRefusal.Browser;
        }

        if (role == CallAppRole.CallApp || added.Any(app => app.Matches(program)))
        {
            return AddCallAppRefusal.AlreadyThere;
        }

        return IsInside(program.Path, windowsFolder) || SharedHosts.Any(host => IsNamed(program.Path, host))
            ? AddCallAppRefusal.SharedPart
            : null;
    }

    /// <summary>
    /// The programs a person can pick from: those on the microphone first, then those with a window. Windows parts,
    /// shared hosts and this app are left out, as nobody looks for them and they are always refused.
    /// </summary>
    public static IReadOnlyList<CallAppCandidate> Candidates(
        IReadOnlyList<ActiveCaptureProcess> onMicrophone,
        IReadOnlyList<int> withWindows,
        IRunningProgramSource programs,
        IReadOnlyList<AddedCallApp> added,
        IReadOnlySet<string> registeredBrowsers,
        string windowsFolder)
    {
        ArgumentNullException.ThrowIfNull(onMicrophone);
        ArgumentNullException.ThrowIfNull(withWindows);
        ArgumentNullException.ThrowIfNull(programs);
        var found = new Dictionary<string, CallAppCandidate>(StringComparer.OrdinalIgnoreCase);
        var running = onMicrophone.Select(holder => (holder.ProcessId, Holder: (string?)holder.ProcessName))
            .Concat(withWindows.Select(id => (ProcessId: id, Holder: (string?)null)));
        foreach (var (processId, holder) in running)
        {
            if (programs.Read(processId) is not { } program)
            {
                // Only a program on the microphone is worth naming when Windows will not say what it is.
                if (holder is not null)
                {
                    found.TryAdd(holder, new(new(holder, holder), true, AddCallAppRefusal.Unreadable));
                }

                continue;
            }

            var owner = SelfAndOwners(program, programs, windowsFolder)[^1];
            var refusal = Refusal(owner, added, registeredBrowsers, windowsFolder);
            if (refusal is not (AddCallAppRefusal.OwnApp or AddCallAppRefusal.SharedPart))
            {
                var app = From(owner);
                found.TryAdd(app.Identity, new(app, holder is not null, refusal));
            }
        }

        return [.. found.Values
            .OrderByDescending(candidate => candidate.UsesMicrophone)
            .ThenBy(candidate => candidate.App.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    private static bool IsNamed(string path, string bare) =>
        string.Equals(System.IO.Path.GetFileNameWithoutExtension(path), bare, StringComparison.OrdinalIgnoreCase);

    private static bool IsInside(string path, string? folder) =>
        !string.IsNullOrEmpty(folder) &&
        path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\d+(\.\d+)+", RegexOptions.None, matchTimeoutMilliseconds: 1_000)]
    private static partial Regex Versions();
}
