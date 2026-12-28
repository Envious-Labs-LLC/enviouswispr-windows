namespace EnviousWispr.PostProcessing.Screen;

/// <summary>
/// What this PC and the app know about English words, for the on-screen names. Injected, so the rules stay pure.
/// Port of macOS <c>ScreenNames.WordKnowledge</c>.
/// </summary>
/// <param name="IsOrdinary">Is this an ordinary English word?</param>
/// <param name="IsKnownSpelling">Does a dictionary accept this spelling, as a word or as a well known name?</param>
/// <param name="NameWords">The words of a text that read as a person, place or organisation in that text, and those of
/// them that read as a place or an organisation. Windows has no name tagger, so both are empty: an ordinary word is
/// then left as said where only its use in a sentence would show that it is a name.</param>
/// <param name="IsFamous">Is this the full name of somebody a reference work has an entry for?</param>
/// <param name="IsOrdinaryPhrase">Is this phrase of two or more words a reference entry of its own?</param>
public sealed record ScreenWordKnowledge(
    Func<string, bool> IsOrdinary,
    Func<string, bool> IsKnownSpelling,
    Func<string, (IReadOnlySet<string> All, IReadOnlySet<string> Places)> NameWords,
    Func<string, string, bool> IsFamous,
    Func<string, bool> IsOrdinaryPhrase)
{
    private static readonly IReadOnlySet<string> None = new HashSet<string>(0, StringComparer.Ordinal);

    /// <summary>
    /// The bundled ordinary words and the bundled English dictionary. The first call may load the dictionary, so it
    /// is made off the paste's clock. Null when either cannot be read.
    /// </summary>
    public static ScreenWordKnowledge? Bundled()
    {
        var runtime = SeamCasingOracleRuntime.Shared;
        return runtime.WarmLanguage("en") && runtime.LoadedDictionary("en") is { } dictionary
            ? English(dictionary.Check)
            : null;
    }

    /// <summary>
    /// The bundled ordinary words and the given spell check. Null when the words cannot be read, or the spell check
    /// does not answer as one: the rules would work with nothing.
    /// </summary>
    public static ScreenWordKnowledge? English(Func<string, bool> isSpelled)
    {
        ArgumentNullException.ThrowIfNull(isSpelled);
        if (OrdinaryEnglishWords.Shared.Value is not { } ordinary || !isSpelled("table") || isSpelled("zqxvkjw"))
        {
            return null;
        }

        return new ScreenWordKnowledge(
            word => OrdinaryEnglishWords.Contains(ordinary, word),
            isSpelled,
            _ => (None, None),
            (_, _) => false,
            _ => false);
    }
}
