namespace EnviousWispr.Core.Localization;

/// <summary>The text a person reads or hears, in the app's language (#834).</summary>
/// <remarks>
/// HOW TO WRITE A SENTENCE: <c>Loc.T("The English sentence.")</c> where it is written, or
/// <c>Text="{l:T Text='...'}"</c> in XAML; a sentence with an apostrophe or braces takes the element form
/// <c>&lt;l:T Text="..."/&gt;</c>. The argument is always a literal, so the check can find its translations.
/// Never put a translated text into a decision, a log, a model prompt or stored data.
/// <para/>
/// THE LANGUAGE IS SET ONCE, before the first window, and never changes during a run. Tests use
/// <see cref="LocCatalog"/> and leave this one alone: it is shared by every test in the process.
/// </remarks>
public static class Loc
{
    private static volatile LocCatalog s_current = LocCatalog.English;

    public static string Language => s_current.Language;

    /// <summary>For a lookup whose key is data, like a language name, which the literal rule cannot take.</summary>
    internal static LocCatalog Current => s_current;

    public static void Use(string language) => s_current = LocCatalog.Load(language);

    /// <param name="english">The sentence as English shows it.</param>
    /// <param name="context">Only where one English word needs two translations; then it names the use.</param>
    public static string T(string english, string context = "") => s_current.T(english, context);

    public static string Format(string english, params object?[] args) => s_current.Format(english, args);

    public static string Plural(long count, string one, string other, params object?[] args) =>
        s_current.Plural(count, one, other, args);
}
