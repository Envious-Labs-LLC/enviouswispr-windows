using System.Text;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Presentation;

public enum OpenSourceLicenseDocumentKind
{
    Gpl3,
    ThirdPartyNotices,
}

public sealed record OpenSourceLicenseDocument(
    OpenSourceLicenseDocumentKind Kind,
    string Title,
    string Subtitle,
    string BodyText,
    bool IsAvailable);

/// <summary>
/// Loads bundled license and third-party notice files packaged under the app's licenses directory.
/// </summary>
public static class OpenSourceLicensesCatalog
{
    public const string BundledSubdirectory = "licenses";
    public const string GplLicenseFileName = "LICENSE-GPLv3.txt";
    public const string ThirdPartyNoticesFileName = "THIRD-PARTY-NOTICES.md";

    private static string UnavailableMessage =>
        Loc.T("License information is not available in this build. Please reinstall EnviousWispr or view LICENSE and THIRD-PARTY-NOTICES.md in the source repository.");

    public static OpenSourceLicenseDocument Load(OpenSourceLicenseDocumentKind kind, string? baseDirectory = null)
    {
        var root = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        var licensesDir = Path.Combine(root, BundledSubdirectory);

        return kind switch
        {
            OpenSourceLicenseDocumentKind.Gpl3 => LoadGpl(licensesDir, root),
            OpenSourceLicenseDocumentKind.ThirdPartyNotices => LoadThirdPartyNotices(licensesDir, root),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };
    }

    private static OpenSourceLicenseDocument LoadGpl(string licensesDir, string root)
    {
        var bundledPath = Path.Combine(licensesDir, GplLicenseFileName);
        var fallbackRootPath = Path.Combine(root, "LICENSE");
        var text = TryReadFirstExisting(bundledPath, fallbackRootPath);

        return text is null
            ? new OpenSourceLicenseDocument(
                OpenSourceLicenseDocumentKind.Gpl3,
                "GNU General Public License (GPL-3.0)",
                Loc.T("Copyleft license governing EnviousWispr source and builds."),
                UnavailableMessage,
                IsAvailable: false)
            : new OpenSourceLicenseDocument(
                OpenSourceLicenseDocumentKind.Gpl3,
                "GNU General Public License (GPL-3.0)",
                Loc.T("Copyleft license governing EnviousWispr source and builds."),
                text,
                IsAvailable: true);
    }

    private static OpenSourceLicenseDocument LoadThirdPartyNotices(string licensesDir, string root)
    {
        var sections = new List<string>();
        var summaryText = TryReadFirstExisting(
            Path.Combine(licensesDir, ThirdPartyNoticesFileName),
            Path.Combine(root, ThirdPartyNoticesFileName));
        if (!string.IsNullOrWhiteSpace(summaryText))
        {
            sections.Add(summaryText.Trim());
        }

        if (Directory.Exists(licensesDir))
        {
            var extraNoticeFiles = Directory
                .EnumerateFiles(licensesDir, "*.txt", SearchOption.TopDirectoryOnly)
                .Where(path => !string.Equals(
                    Path.GetFileName(path),
                    GplLicenseFileName,
                    StringComparison.OrdinalIgnoreCase))
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);

            foreach (var file in extraNoticeFiles)
            {
                var content = TryReadFirstExisting(file);
                if (string.IsNullOrWhiteSpace(content))
                {
                    continue;
                }

                var header = Path.GetFileNameWithoutExtension(file);
                var sb = new StringBuilder();
                sb.Append("=== ").Append(header).AppendLine(" ===");
                sb.AppendLine();
                sb.Append(content.Trim());
                sections.Add(sb.ToString());
            }
        }

        if (sections.Count == 0)
        {
            return new OpenSourceLicenseDocument(
                OpenSourceLicenseDocumentKind.ThirdPartyNotices,
                Loc.T("Third-Party Notices & Model Licenses"),
                Loc.T("Attribution and licenses for open-source dependencies, Whisper, and runtimes."),
                UnavailableMessage,
                IsAvailable: false);
        }

        return new OpenSourceLicenseDocument(
            OpenSourceLicenseDocumentKind.ThirdPartyNotices,
            Loc.T("Third-Party Notices & Model Licenses"),
            Loc.T("Attribution and licenses for open-source dependencies, Whisper, and runtimes."),
            string.Join($"{Environment.NewLine}{Environment.NewLine}----------------------------------------{Environment.NewLine}{Environment.NewLine}", sections),
            IsAvailable: true);
    }

    private static string? TryReadFirstExisting(params string[] paths)
    {
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                continue;
            }

            try
            {
                var text = File.ReadAllText(path);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return null;
    }
}
