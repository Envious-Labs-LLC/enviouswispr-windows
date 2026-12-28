using EnviousWispr.Core.Input;

namespace EnviousWispr.Services.Screen;

/// <summary>Whether a box is in a mail app or on a web mail page. Port of the macOS <c>MailDestination</c>.</summary>
internal static class MailDestination
{
    private static readonly HashSet<string> MailApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "OUTLOOK", "olk", "HxOutlook", "thunderbird", "betterbird", "Mailbird", "MailClient", "postbox", "mailspring",
        "Superhuman", "Proton Mail", "Front", "Spark Desktop", "claws-mail",
    };

    // No path: the whole site is mail. Else the page must be one of these paths or below it.
    private static readonly (string Host, string[] Paths)[] MailSites =
    [
        ("mail.google.com", ["/mail"]),
        ("outlook.live.com", ["/mail", "/owa"]),
        ("outlook.office.com", ["/mail", "/owa"]),
        ("outlook.office365.com", ["/mail", "/owa"]),
        ("outlook.cloud.microsoft", ["/mail"]),
        ("www.icloud.com", ["/mail"]),
        ("mail.superhuman.com", []),
        ("mail.yahoo.com", []),
        ("mail.aol.com", []),
        ("mail.proton.me", []),
        ("mail.zoho.com", []),
        ("mail.zoho.eu", []),
        ("mail.missiveapp.com", []),
        ("app.hey.com", []),
        ("app.fastmail.com", ["/mail"]),
        ("app.tuta.com", []),
        ("app.frontapp.com", []),
        ("app.shortwave.com", []),
    ];

    public static bool IsMailApp(string? processName) =>
        MailApps.Contains(RemoteDesktopTargetCatalog.NormalizeProcessName(processName));

    public static bool IsMailPage(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var page) || page.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        // Gmail's chat lives inside the mail page.
        if (page.Host == "mail.google.com" &&
            (page.Fragment.StartsWith("#chat", StringComparison.Ordinal) ||
             page.AbsolutePath.StartsWith("/chat", StringComparison.Ordinal)))
        {
            return false;
        }

        return MailSites.Any(site =>
            string.Equals(page.Host, site.Host, StringComparison.OrdinalIgnoreCase) &&
            (site.Paths.Length == 0 || site.Paths.Any(path =>
                page.AbsolutePath == path || page.AbsolutePath.StartsWith(path + "/", StringComparison.Ordinal))));
    }
}
