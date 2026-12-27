namespace EnviousWispr.PostProcessing;

// Spoken plus words and the unit and currency words of the phone rule. Generated from the macOS app's
// PhoneTriggerData, GermanPhonePrefixData and LanguageProtectedSpans (commit 1fc8519a). Do not edit by hand.
public static partial class InverseTextNormalizer
{
    private static readonly Dictionary<string, string[]> SpokenPlusWords = new(StringComparer.Ordinal)
    {
        ["de"] = ["plus"],
        ["es"] = ["más", "mas"],
        ["fr"] = ["plus"],
        ["it"] = ["più", "piu"],
        ["nl"] = ["plus"],
        ["pl"] = ["plus"],
        ["pt"] = ["mais"],
        ["sv"] = ["plus"],
        ["uk"] = ["плюс"],
    };

    // A number before one of these is a temperature or a percentage.
    private static readonly HashSet<string> PhoneHeatUnits = new(
    [
        "%", "‰", "°", "°c", "°f", "prozent", "grad",
    ], StringComparer.Ordinal);

    // A number before one of these is a quantity or a price.
    private static readonly HashSet<string> PhoneOtherUnits = new(
    [
        "uhr", "km", "m", "cm", "mm", "kg", "g", "mg", "t", "l", "ml", "h", "min", "s", "ms", "sek", "std",
        "kb", "mb", "gb", "tb", "hz", "khz", "mhz", "ghz", "w", "kw", "kwh", "v", "meter", "kilometer",
        "zentimeter", "millimeter", "kilogramm", "gramm", "liter", "minute", "minuten", "sekunde", "sekunden",
        "stunde", "stunden", "tag", "tage", "tagen", "woche", "wochen", "monat", "monate", "monaten", "jahr",
        "jahre", "jahren", "minutes", "minuto", "minutos", "minuti", "seconde", "secondes", "segundo",
        "segundos", "secondo", "secondi", "minuut", "seconden", "uren", "dag", "dagen", "week", "weken",
        "maand", "maanden", "jaar", "jaren", "€", "$", "£", "¥", "₹", "₽", "₩", "₺", "₪", "₫", "฿", "eur",
        "usd", "gbp", "chf", "jpy", "cny", "inr", "euro", "euros", "dollar", "cent", "franken", "rappen",
        "pfund", "brl", "mxn", "ars", "cop", "clp", "dollars", "dólar", "dólares", "dollaro", "dollari",
        "real", "reais", "peso", "pesos", "franc", "francs", "franchi", "livre", "livres", "libra", "libras",
        "sterline", "centime", "centimes", "céntimo", "céntimos", "centesimi", "centavo", "centavos",
        "cêntimo", "cêntimos", "pln", "zł", "złoty", "złote", "złotych", "grosz", "grosze", "groszy", "sek",
        "kr", "krona", "kronor", "öre", "uah", "грн", "₴", "гривня", "гривні", "гривень", "копійка", "копійки",
        "копійок",
    ], StringComparer.Ordinal);
}
