namespace EnviousWispr.PostProcessing;

// German number words. Generated from the macOS app's GermanNumberData.swift (commit 1fc8519a),
// which is built from Unicode CLDR 48.2 and NVIDIA NeMo text processing 1.2.0: see THIRD-PARTY-NOTICES.md.
// Do not edit by hand.
public static partial class InverseTextNormalizer
{
    private static readonly Dictionary<string, int> GermanStandaloneWords = new(StringComparer.Ordinal)
    {
        ["null"] = 0, ["eins"] = 1, ["zwei"] = 2, ["drei"] = 3, ["vier"] = 4, ["fünf"] = 5, ["sechs"] = 6,
        ["sieben"] = 7, ["acht"] = 8, ["neun"] = 9, ["zehn"] = 10, ["elf"] = 11, ["zwölf"] = 12,
        ["dreizehn"] = 13, ["vierzehn"] = 14, ["fünfzehn"] = 15, ["sechzehn"] = 16, ["siebzehn"] = 17,
        ["achtzehn"] = 18, ["neunzehn"] = 19, ["zwanzig"] = 20, ["dreißig"] = 30, ["vierzig"] = 40,
        ["fünfzig"] = 50, ["sechzig"] = 60, ["siebzig"] = 70, ["achtzig"] = 80, ["neunzig"] = 90,
    };
    private static readonly Dictionary<string, int> GermanCompoundUnits = new(StringComparer.Ordinal)
    {
        ["ein"] = 1, ["zwei"] = 2, ["drei"] = 3, ["vier"] = 4, ["fünf"] = 5, ["sechs"] = 6, ["sieben"] = 7,
        ["acht"] = 8, ["neun"] = 9,
    };
    private static readonly Dictionary<string, int> GermanTens = new(StringComparer.Ordinal)
    {
        ["zwanzig"] = 20, ["dreißig"] = 30, ["vierzig"] = 40, ["fünfzig"] = 50, ["sechzig"] = 60,
        ["siebzig"] = 70, ["achtzig"] = 80, ["neunzig"] = 90,
    };
    private const string GermanNumberJoint = "und";
    private static readonly string[] GermanArticleForms = ["ein", "eine"];
    private static readonly string[] GermanIrregularOrdinals = ["nullte", "erste", "zweite", "dritte",
        "vierte", "fünfte", "sechste", "siebte", "achte"];
    private const string GermanOrdinalSuffix = "te";
    private const string GermanOrdinalSuffixFromTwenty = "ste";
    private static readonly string[] GermanOrdinalEndings = ["", "n", "r"];
}
