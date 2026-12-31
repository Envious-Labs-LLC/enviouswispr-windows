namespace EnviousWispr.Core.NoteApps;

/// <summary>
/// For screen pictures of a Debug build only: a fake Notion on this PC takes the place of the real one. A Release
/// build reads nothing and always answers null.
/// </summary>
public static class NotionUatOrigin
{
    public const string Variable = "ENVIOUSWISPR_UAT_NOTION_ORIGIN";

    /// <summary>The fake's address, or null for the real Notion.</summary>
    /// <param name="read">Reads one environment variable.</param>
    public static Uri? Resolve(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
#if DEBUG
        // Only beside a test sign-in entry, so a fake sign-in is never kept in the real one.
        if (!string.IsNullOrWhiteSpace(read("ENVIOUSWISPR_UAT_CREDENTIAL_SUFFIX")) &&
            read(Variable) is { } value &&
            Uri.TryCreate(value, UriKind.Absolute, out var origin) &&
            origin.Host is "127.0.0.1" or "localhost" &&
            origin.Port > 0 &&
            // Written out in full: plain http, an explicit port and nothing after it.
            value.TrimEnd('/') == $"http://{origin.Host}:{origin.Port}")
        {
            return origin;
        }
#endif
        return null;
    }
}
