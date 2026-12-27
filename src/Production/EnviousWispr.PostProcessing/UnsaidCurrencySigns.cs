using System.Text.RegularExpressions;

namespace EnviousWispr.PostProcessing;

/// <summary>
/// Takes away a currency sign or code the polish put beside an amount when that currency was not said. Ref: #804.
/// </summary>
/// <remarks>
/// THE TEXT BEFORE THE POLISH DECIDES, so a sign our own cleaning wrote ("five dollars" as "$5") counts as said.
/// A word that only looks like money ("a pound of apples") keeps a sign: the harmless mistake. Money words of every
/// language below count in any take, because people say "euros" inside an English sentence.
/// </remarks>
public static partial class UnsaidCurrencySigns
{
    // The languages with number rules. Elsewhere the list is not wide enough to say that no money was said.
    private static readonly HashSet<string> CoveredLanguages =
        new(["en", "de", "fr", "es", "it", "pt", "nl", "pl", "sv", "uk"], StringComparer.Ordinal);

    // Each currency: the signs and codes the polish may write for it, and the words that say it.
    private static readonly (string[] Marks, Regex Said)[] Currencies =
    [
        Currency("$ ¢ USD CAD AUD NZD HKD SGD MXN", @"dollar\w*|d[oó]lar\w*|долар\w*|доллар\w*|bucks?|pesos?|reais|reales|cents?|centavos?|центи?|центів|penny|pennies|nickels?|dimes?",
            @"(?<=\d(?:[kKmM]|bn))(?:USD|CAD|AUD|NZD|HKD|SGD|MXN)(?![\p{L}\d])"),
        Currency("€ ¢ EUR", "euros?|euri|euroa|euron|eurot|eurów|euroa?mi|euroach|eurach|eur|євро|евро|cents?|c[eé]ntimos?|centimes?|centesim[oi]|centów"),
        // "50p" is pence; "5 p.m." is not.
        Currency("£ GBP", @"pounds?|quid|pence|penny|pennies|sterling|pfund|livres?|libras?|sterlin[ae]|pond|ponden|pund|funt\w{0,3}|фунт\w*", @"\d ?p\b(?!\.m)"),
        Currency("¥ JPY", @"yens?|jen|jeny|jenów|єн[аи]?|ієн\w*|иен\w*"),
        Currency("¥ CNY", @"yuans?|renminbi|rmb|juan\w{0,3}|юан\w*"),
        Currency("₹ INR", @"rupees?|rupi[ae]s?|rupie\w*|rupiah|roepies?|рупі\w*"),
        Currency("kr Kč SEK NOK DKK CZK", @"crowns?|kron\w{0,3}|koron\w{0,4}|korun\w{0,2}|couronnes?|coronas?|kč|крон\w*|øre|öre"),
        Currency("zł PLN", @"zł|z[łl]ot\w{0,4}|złocisz\w*|grosz\w{0,2}|злот\w*"),
        Currency("CHF", @"francs?|franken|francos?|franchi|franki|franków|франк\w*|centimes?|rappen"),
        Currency("₴ грн UAH", @"hryv\w*|hrywi?e?n\w*|грив\w*|грн"),
        Currency("₽ RUB", @"rubles?|roubles?|rubel\w*|rubli|rublos?|руб\w*"),
        Currency("₩ KRW", "won|вон"),
        Currency("₺", @"lira\w{0,2}|lire|liry|lir|kuruş|лір\w*"),
        Currency("₪ ILS", @"shekels?|sheqel|шекел\w*"),
        Currency("R$ BRL", "real|reais|reales"),
        Currency("RON", "lei|leu"),
        Currency("HUF", @"forint\w{0,4}"),
        Currency("₱", "pesos?"),
        Currency("₫", "dong"),
        Currency("฿", "bahts?"),
        Currency("₦", "naira"),
        Currency("kn HRK", "kuna|kune|kn"),
    ];

    private const string Mark =
        @"(?<mark>(?:US|CA|AU|NZ|HK|SG|MX|R|A|C|USD|CAD|AUD|NZD|HKD|SGD|MXN)?\$|[€£¥₹₽₩₺₪₫฿₴₦₱¢]|zł|Kč|kr|грн|" +
        // Not CAD, SGD, CNY or ILS standing alone: each is also an everyday short form ("2 CAD drawings").
        "(?:USD|AUD|NZD|HKD|MXN|EUR|GBP|JPY|INR|SEK|NOK|DKK|CZK|PLN|CHF|UAH|RUB|KRW|BRL|RON|HUF|HRK)(?![A-Z]))";

    // A mark touching a number, on either side: "$18", "$ -5", "USD 4,500", "18 €", "5m zł".
    [GeneratedRegex(
        @"(?<![\p{L}\d])" + Mark + @"[ \u00A0\u202F]?(?=[-+\u2212]?[.,]?\d)" +
        @"|(?<=\d(?:[kKmM]|bn)?)[ \u00A0\u202F]?" + Mark + @"(?![\p{L}\d$])",
        RegexOptions.CultureInvariant, 1000)]
    private static partial Regex MarkedAmountRegex();

    // Money words that name no currency: any sign may stand for these.
    [GeneratedRegex(
        @"\b(?:fivers?|tenners?|smackers|balles|pavos|spänn)\b|(?:\d|\b(?:a|one|two|three|four|five|six|seven|eight|nine|ten|few))[ -]grand\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AnyMoneyRegex();

    /// <param name="said">The text the polish was given.</param>
    /// <param name="polished">What it wrote.</param>
    /// <param name="language">The take's language when the app knows it.</param>
    public static string Remove(string said, string polished, string? language)
    {
        try
        {
            if (!MarkedAmountRegex().IsMatch(polished) || AnyMoneyRegex().IsMatch(said))
            {
                return polished;
            }

            // UNSURE COUNTS BY THE BEST GUESS, for this repair only: the app was sure of 307 of 307 takes of 11 words
            // or more but of 75 of 105 shorter ones, and the guess placed 102 of those in a language below.
            var code = SeamCasingPolicies.NormalizeBaseCode(
                language ?? LanguageIdentifier.Shared?.IdentifyHybrid(said).TopHypothesis);
            if (code is null || !CoveredLanguages.Contains(code))
            {
                return polished;
            }

            // Whatever this would take out of the polish counts as said when the text before already has it, so a
            // path or a name carried over unchanged is never cut.
            var spoken = Currencies
                .Where(currency => currency.Said.IsMatch(said))
                .SelectMany(currency => currency.Marks)
                .Concat(MarkedAmountRegex().Matches(said).Select(Sign))
                .ToHashSet(StringComparer.Ordinal);
            return MarkedAmountRegex().Replace(polished, match => spoken.Contains(Sign(match)) ? match.Value : string.Empty);
        }
        catch (RegexMatchTimeoutException)
        {
            // Could not be judged, so the polish is left as it is.
            return polished;
        }
    }

    // "US$" is a dollar; "R$" is its own.
    private static string Sign(Match match)
    {
        var mark = match.Groups["mark"].Value;
        return mark.EndsWith('$') && mark != "R$" ? "$" : mark;
    }

    // Said by one of its words, or by a sign or code already in the text ("kr" alone, not inside "Ukraine").
    private static (string[] Marks, Regex Said) Currency(string marks, string words, string? also = null)
    {
        var written = marks.Split(' ').Select(mark =>
            char.IsLetter(mark[0]) ? $@"(?<!\p{{L}}){mark}(?!\p{{L}})" : Regex.Escape(mark));
        var said = $@"\b(?:{words})\b|{string.Join('|', written)}" + (also is null ? string.Empty : "|" + also);
        return (marks.Split(' '), new Regex(said, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)));
    }
}
