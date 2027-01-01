namespace EnviousWispr.Core.NoteApps;

#if DEBUG
/// <summary>
/// For screen runs of a Debug build only: OneNote is asked about one test notebook and nothing else. A Release build
/// has no such switch.
/// </summary>
public static class OneNoteUatNotebook
{
    public const string Variable = "ENVIOUSWISPR_UAT_ONENOTE_NOTEBOOK";

    /// <summary>As the variable's value: act as on a PC without OneNote.</summary>
    public const string NotInstalled = "not-installed";

    /// <summary>The test notebook's folder, or null for OneNote as it is.</summary>
    /// <param name="read">Reads one environment variable.</param>
    public static string? Resolve(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        // Only beside a test credential suffix, as the Notion switch is.
        return !string.IsNullOrWhiteSpace(read("ENVIOUSWISPR_UAT_CREDENTIAL_SUFFIX")) &&
            read(Variable) is { Length: > 0 } folder ? folder : null;
    }
}
#endif
