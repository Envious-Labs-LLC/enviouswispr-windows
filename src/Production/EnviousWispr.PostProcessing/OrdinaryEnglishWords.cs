namespace EnviousWispr.PostProcessing;

/// <summary>
/// The macOS app's bundled list of ordinary lower-case English words (SCOWL 2020.12.07, see
/// Resources/scowl-LICENSE.txt), asked one question by the spoken-email rules: is this word ordinary English?
/// It is read by the first dictation that asks, never at start. Ref: #734.
/// </summary>
internal static class OrdinaryEnglishWords
{
    private const string ResourceName = "EnviousWispr.PostProcessing.Resources.ordinary-words.txt";

    /// <summary>The process-wide list, or null when it cannot be read: a caller then writes no address.</summary>
    internal static Lazy<HashSet<string>?> Shared { get; } = new(Load, LazyThreadSafetyMode.PublicationOnly);

    /// <summary>Whether <paramref name="word"/>, in any case, is on the list, with or without a possessive.</summary>
    internal static bool Contains(HashSet<string> words, string word)
    {
        var lower = word.ToLowerInvariant();
        return words.Contains(lower) ||
            ((lower.EndsWith("'s", StringComparison.Ordinal) || lower.EndsWith("’s", StringComparison.Ordinal)) &&
             words.Contains(lower[..^2]));
    }

    private static HashSet<string>? Load()
    {
        using var stream = typeof(OrdinaryEnglishWords).Assembly.GetManifestResourceStream(ResourceName);
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream);
        var words = new HashSet<string>(120_000, StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            words.Add(line);
        }

        return words.Count == 0 ? null : words;
    }
}
