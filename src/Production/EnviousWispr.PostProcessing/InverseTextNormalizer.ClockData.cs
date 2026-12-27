namespace EnviousWispr.PostProcessing;

// Clock tables of French, Spanish, Italian, Portuguese and Dutch. Generated from the macOS app's
// HourFirstClockData, ClockIdiomData and DutchNumberData (commit 1fc8519a). The Dutch number words come from
// Unicode CLDR 48.2: see THIRD-PARTY-NOTICES.md. Do not edit by hand.
public static partial class InverseTextNormalizer
{
    private static readonly Dictionary<string, HourFirstClock> HourFirstClocks = new(StringComparer.Ordinal)
    {
        ["es"] = new(
            Separator: ":",
            HourAnchors: [["a", "las"], ["a", "la"], ["hasta", "las"], ["hasta", "la"], ["desde", "las"],
                ["desde", "la"], ["sobre", "las"], ["sobre", "la"], ["para", "las"], ["para", "la"], ["de",
                "las"], ["de", "la"], ["son", "las"], ["es", "la"]],
            GluedAnchors: [],
            Hours: new(StringComparer.Ordinal)
                { ["cinco"] = 5, ["cuatro"] = 4, ["diez"] = 10, ["doce"] = 12, ["dos"] = 2, ["nueve"] = 9,
                ["ocho"] = 8, ["once"] = 11, ["seis"] = 6, ["siete"] = 7, ["tres"] = 3, ["una"] = 1 },
            HourMarkers: [],
            Noon: [],
            Midnight: [],
            NoonAnchors: [],
            Connector: "y",
            Fractions: [(["media"], 30), (["cuarto"], 15), (["un", "cuarto"], 15)],
            Minus: "menos",
            MinusFractions: [(["cuarto"], 15), (["un", "cuarto"], 15)],
            BeforeWord: "para",
            BeforeArticles: ["las", "la"],
            ArticleBeforeTime: true,
            MinuteFirstAnchors: [["a"], ["son"], ["es"]]),
        ["fr"] = new(
            Separator: "h",
            HourAnchors: [["à"], ["vers"], ["jusqu'à"], ["dès"], ["avant"], ["après"]],
            GluedAnchors: [],
            Hours: new(StringComparer.Ordinal)
                { ["cinq"] = 5, ["deux"] = 2, ["dix"] = 10, ["douze"] = 12, ["huit"] = 8, ["neuf"] = 9,
                ["onze"] = 11, ["quatre"] = 4, ["sept"] = 7, ["six"] = 6, ["trois"] = 3, ["une"] = 1 },
            HourMarkers: ["heure", "heures"],
            Noon: ["midi"],
            Midnight: ["minuit"],
            NoonAnchors: [["à"], ["vers"], ["jusqu'à"], ["dès"], ["avant"], ["après"]],
            Connector: "et",
            Fractions: [(["demie"], 30), (["demi"], 30), (["quart"], 15)],
            Minus: "moins",
            MinusFractions: [(["le", "quart"], 15)],
            BeforeWord: null,
            BeforeArticles: [],
            ArticleBeforeTime: false,
            MinuteFirstAnchors: []),
        ["it"] = new(
            Separator: ":",
            HourAnchors: [["alle"], ["dalle"], ["verso", "le"], ["fino", "alle"], ["entro", "le"], ["per",
                "le"], ["sono", "le"]],
            GluedAnchors: ["all'", "dall'", "l'"],
            Hours: new(StringComparer.Ordinal)
                { ["cinque"] = 5, ["dieci"] = 10, ["dodici"] = 12, ["due"] = 2, ["nove"] = 9, ["otto"] = 8,
                ["quattro"] = 4, ["sei"] = 6, ["sette"] = 7, ["tre"] = 3, ["una"] = 1, ["undici"] = 11 },
            HourMarkers: [],
            Noon: ["mezzogiorno"],
            Midnight: ["mezzanotte"],
            NoonAnchors: [["a"], ["per"], ["verso"], ["entro"], ["dopo"], ["è"]],
            Connector: "e",
            Fractions: [(["mezza"], 30), (["mezzo"], 30), (["un", "quarto"], 15), (["tre", "quarti"], 45),
                (["3", "quarti"], 45)],
            Minus: "meno",
            MinusFractions: [(["un", "quarto"], 15), (["1", "quarto"], 15)],
            BeforeWord: null,
            BeforeArticles: [],
            ArticleBeforeTime: false,
            MinuteFirstAnchors: []),
        ["pt"] = new(
            Separator: "h",
            HourAnchors: [["às"], ["à"], ["para", "as"], ["para", "a"], ["até", "às"], ["até", "à"], ["até",
                "as"], ["desde", "as"], ["pelas"], ["pela"]],
            GluedAnchors: [],
            Hours: new(StringComparer.Ordinal)
                { ["cinco"] = 5, ["dez"] = 10, ["doze"] = 12, ["duas"] = 2, ["nove"] = 9, ["oito"] = 8,
                ["onze"] = 11, ["quatro"] = 4, ["seis"] = 6, ["sete"] = 7, ["três"] = 3, ["uma"] = 1 },
            HourMarkers: [],
            Noon: ["meio-dia"],
            Midnight: ["meia-noite"],
            NoonAnchors: [["ao"], ["à"], ["até", "ao"], ["até", "à"], ["pelo"], ["pela"]],
            Connector: "e",
            Fractions: [(["meia"], 30), (["um", "quarto"], 15), (["1", "quarto"], 15)],
            Minus: "menos",
            MinusFractions: [(["um", "quarto"], 15), (["1", "quarto"], 15)],
            BeforeWord: "para",
            BeforeArticles: ["as", "a", "às"],
            ArticleBeforeTime: false,
            MinuteFirstAnchors: [["às"], ["à"]]),
    };

    private static readonly string[][] DutchClockAnchors = [["om"], ["tegen"], ["tot"], ["vanaf"], ["rond"],
                ["het", "is"], ["het", "is", "nu"], ["is", "het"], ["is", "het", "nu"], ["het", "is",
                "inmiddels"], ["is", "inmiddels"]];
    private const string DutchClockMarker = "uur";
    private const string DutchClockSeparator = ".";
    private static readonly ClockTemplate[] DutchClockTemplates =
    [
        new(["kwart", "over"], 0, 15, 1, 11, 0, 0),
        new(["kwart", "voor"], -1, 45, 2, 12, 0, 0),
        new(["over", "half"], -1, 30, 2, 12, 1, 14),
        new(["voor", "half"], -1, 30, 2, 12, -1, 14),
        new(["half"], -1, 30, 2, 12, 0, 0),
        new(["over"], 0, 0, 1, 11, 1, 29),
        new(["voor"], -1, 60, 2, 11, -1, 29),
    ];
    private static readonly Dictionary<string, int> DutchStandaloneWords =
        new(StringComparer.Ordinal) { ["nul"] = 0, ["een"] = 1, ["twee"] = 2, ["drie"] = 3, ["vier"] = 4,
                ["vijf"] = 5, ["zes"] = 6, ["zeven"] = 7, ["acht"] = 8, ["negen"] = 9, ["tien"] = 10,
                ["elf"] = 11, ["twaalf"] = 12, ["dertien"] = 13, ["veertien"] = 14, ["vijftien"] = 15,
                ["zestien"] = 16, ["zeventien"] = 17, ["achttien"] = 18, ["negentien"] = 19, ["één"] = 1,
                ["twintig"] = 20, ["dertig"] = 30, ["veertig"] = 40, ["vijftig"] = 50, ["zestig"] = 60,
                ["zeventig"] = 70, ["tachtig"] = 80, ["negentig"] = 90 };
    private static readonly Dictionary<string, int> DutchCompoundUnits =
        new(StringComparer.Ordinal) { ["eenen"] = 1, ["tweeën"] = 2, ["drieën"] = 3, ["vieren"] = 4,
                ["vijfen"] = 5, ["zesen"] = 6, ["zevenen"] = 7, ["achten"] = 8, ["negenen"] = 9 };
    private static readonly Dictionary<string, int> DutchTens =
        new(StringComparer.Ordinal) { ["twintig"] = 20, ["dertig"] = 30, ["veertig"] = 40, ["vijftig"] = 50,
                ["zestig"] = 60, ["zeventig"] = 70, ["tachtig"] = 80, ["negentig"] = 90 };
    private static readonly string[] DutchArticleForms = ["een"];
}
