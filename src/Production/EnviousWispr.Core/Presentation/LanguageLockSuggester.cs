using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Presentation;

/// <summary>What the offer asks the person to do.</summary>
public enum LanguageOfferKind
{
    /// <summary>Offer to pin the language from the pill itself.</summary>
    AskToLock,

    /// <summary>Say where the setting lives, and stop offering to do it for them.</summary>
    /// <remarks>
    /// THE LAST TIME OF ASKING. Somebody who has let two offers go by is not answering the question,
    /// so the third one stops asking it and tells them where the control is instead. macOS calls the
    /// same state "educate about Settings" and reaches it on the same count.
    /// </remarks>
    PointAtSettings,
}

/// <summary>One offer to pin the language the app keeps hearing.</summary>
/// <param name="LanguageCode">The canonical language code that would be saved.</param>
/// <param name="DisplayName">What that language is called on screen.</param>
/// <param name="Kind">Whether this offer still asks, or only points.</param>
public sealed record LanguageLockOffer(
    string LanguageCode,
    string DisplayName,
    LanguageOfferKind Kind);

/// <summary>
/// Notices that the same language keeps being heard, and offers to pin it.
/// </summary>
/// <remarks>
/// IT NEVER CHANGES THE LANGUAGE. The whole feature is one sentence and one button; the setting
/// moves only when the person presses it. That is the property worth stating first, because a
/// detector that quietly switched recognition mid-use would be a different and much worse feature.
///
/// THE CONFIDENCE IS ONE NUMBER PER TAKE. Whisper on Windows checks a take's language once and
/// reports how sure it was; a take counts toward the run only when that clears
/// <see cref="HighConfidenceThreshold"/>. An engine that reports no number is carried by the run
/// length alone, which is why it is the macOS value of three rather than something shorter.
///
/// AND ONE THING IT DELIBERATELY REFUSES: an offer to pin a language the active engine cannot lock.
/// Recognition can name any language it likes; when Whisper is active any lockable catalog code
/// (excluding English) can be offered, while Parakeet only offers its 25 supported European languages.
///
/// THE RUN IS FORGOTTEN ON RELAUNCH AND THE OFFERS ARE NOT, matching macOS, where the detector's
/// consecutive count is in memory and the presenter's per-language history is written down. The
/// split is the meaningful one: a run of three sentences is about the last few minutes, while "we
/// have asked this person about Spanish three times" is a fact about them, and a promise to go quiet
/// that a restart undoes is not a promise.
/// </remarks>
public sealed class LanguageLockSuggester
{
    /// <summary>How many times in a row the same language must be heard before the first offer.</summary>
    public const int RunLength = 3;

    /// <summary>How many offers one language gets before it goes quiet.</summary>
    public const int OffersPerLanguage = 3;

    /// <summary>Minimum probability from Whisper's language check before a take advances a lock run.</summary>
    /// <remarks>
    /// ONE CHECK PER TAKE, SO THE BAR IS HIGHER THAN THE 0.85 macOS USES (#521). There is no second
    /// window to disagree with the first, and a take that mixes two languages can score near 0.9 on
    /// one check. Measured 2026-12-23: single-language recordings 0.92 to 1.00, mixed ones up to 0.93.
    /// </remarks>
    public const double HighConfidenceThreshold = 0.95;

    /// <summary>Minimum probability margin over the runner-up language to prevent anti-flap churn.</summary>
    public const double MinimumConfidenceMargin = 0.10;

    private readonly Dictionary<string, int> _runs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _offers = new(StringComparer.Ordinal);

    /// <summary>Starts with no history, as a first run has none.</summary>
    public LanguageLockSuggester()
    {
    }

    /// <summary>Starts from what was written down last time.</summary>
    /// <param name="offerHistory">
    /// A value from <see cref="OfferHistory"/>, or null on a first run.
    /// </param>
    /// <remarks>
    /// ALL OF IT OR NONE OF IT, AND SKIPPING THE BAD PARTS WAS WORSE THAN IT LOOKED. Reading what
    /// parsed and dropping the rest turned "es:3|es:1|fr" into a Spanish count of one - a number
    /// nothing ever wrote, standing in for a promise to go quiet that this person may well have
    /// earned. A count that is wrong is worse than a count that is missing, because a missing one
    /// costs at most three more offers and a wrong one silently changes what they are owed.
    ///
    /// UNREADABLE STARTS EMPTY RATHER THAN REFUSING. A dictation app that will not dictate over a
    /// bookkeeping string is the larger failure.
    /// </remarks>
    public LanguageLockSuggester(string? offerHistory)
    {
        var parsed = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in (offerHistory ?? string.Empty).Split(
            '|', StringSplitOptions.TrimEntries))
        {
            if (entry.Length == 0)
            {
                return;
            }

            var separator = entry.IndexOf(':');
            if (separator <= 0 ||
                entry.IndexOf(':', separator + 1) >= 0 ||
                !int.TryParse(
                    entry.AsSpan(separator + 1),
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var made) ||
                made < 1 ||
                made > OffersPerLanguage)
            {
                return;
            }

            // THE EXACT CODES OfferHistory WRITES, not the forgiving normaliser recognition needs.
            // That one turns "es-garbage" into "es", so a string this app could never have written
            // came back as a real Spanish count. What is read has to be what was written.
            var code = entry[..separator];
            if (!TryPin(code, FinalAsrEngine.Whisper, out _) || !parsed.TryAdd(code, made))
            {
                return;
            }
        }

        foreach (var entry in parsed)
        {
            _offers[entry.Key] = entry.Value;
        }
    }

    /// <summary>How many offers each language has had, in a form that can be written down.</summary>
    /// <remarks>
    /// THE RUN IS NOT IN HERE. It describes the last few sentences and means nothing tomorrow, so
    /// writing it down would restore a two-thirds-complete run to somebody who has since said
    /// nothing at all.
    /// </remarks>
    public string OfferHistory => string.Join(
        '|',
        _offers.Where(entry => entry.Value > 0)
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => $"{entry.Key}:{entry.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}"));

    /// <summary>Takes one finished dictation's detected language and answers with an offer or nothing.</summary>
    /// <param name="detectedLanguage">What recognition said, or null when it said nothing.</param>
    /// <param name="current">The language setting as it stands right now.</param>
    /// <param name="activeEngine">The final ASR engine currently configured.</param>
    /// <param name="confidence">Optional probability of the take's language check in [0, 1]. When present, requires &gt;= <see cref="HighConfidenceThreshold"/>.</param>
    /// <param name="margin">Optional probability margin over runner-up language in [0, 1].</param>
    public LanguageLockOffer? Observe(
        string? detectedLanguage,
        string? current,
        FinalAsrEngine activeEngine = FinalAsrEngine.Whisper,
        double? confidence = null,
        double? margin = null)
    {
        // ALREADY PINNED MEANS THERE IS NOTHING TO OFFER. Somebody who has chosen a language has
        // answered this question, and asking again would be the app arguing with them.
        if (LanguageCatalog.NormalizeOrDefault(current) != LanguageCatalog.AutomaticCode)
        {
            return null;
        }

        var heard = NormalizedBase(detectedLanguage);
        if (heard.Length == 0)
        {
            return null;
        }

        // ENGLISH IS INVISIBLE HERE, and invisible means it does not break a run either. Somebody
        // working in Spanish who says one English sentence has not stopped working in Spanish.
        if (heard == "en")
        {
            return null;
        }

        // Anti-flap hysteresis: low confidence or narrow margin breaks the candidate streak.
        if (confidence is { } c && (double.IsNaN(c) || c < HighConfidenceThreshold))
        {
            _runs.Clear();
            return null;
        }

        if (margin is { } m && (double.IsNaN(m) || m < MinimumConfidenceMargin))
        {
            _runs.Clear();
            return null;
        }

        var next = (_runs.TryGetValue(heard, out var seen) ? seen : 0) + 1;
        _runs.Clear();
        _runs[heard] = next;
        if (next < RunLength)
        {
            return null;
        }

        // THE RUN IS SPENT WHETHER OR NOT AN OFFER COMES OF IT. Leaving it at three would fire again
        // on the very next sentence, which is a nag rather than a suggestion.
        _runs[heard] = 0;
        if (!TryPin(heard, activeEngine, out var languageCode))
        {
            return null;
        }

        var made = _offers.TryGetValue(heard, out var count) ? count : 0;
        if (made >= OffersPerLanguage)
        {
            return null;
        }

        _offers[heard] = made + 1;
        return new LanguageLockOffer(
            languageCode,
            DisplayName(languageCode),
            made + 1 >= OffersPerLanguage
                ? LanguageOfferKind.PointAtSettings
                : LanguageOfferKind.AskToLock);
    }

    /// <summary>The person pinned a language, so this one starts over with a clean slate.</summary>
    public void Accepted(string? languageCode)
    {
        var code = LanguageCatalog.NormalizeOrDefault(languageCode);
        if (code == LanguageCatalog.AutomaticCode)
        {
            return;
        }

        _runs.Remove(code);
        _offers.Remove(code);
    }

    /// <summary>Everything the person has been shown is forgotten.</summary>
    public void Reset()
    {
        _runs.Clear();
        _offers.Clear();
    }

    /// <summary>What a language is called on the pill.</summary>
    public static string DisplayName(string? languageCode) =>
        LanguageCatalog.EnglishNameFor(languageCode);

    private static bool TryPin(string code, FinalAsrEngine activeEngine, out string canonicalCode)
    {
        canonicalCode = string.Empty;
        if (string.Equals(code, LanguageCatalog.AutomaticCode, StringComparison.Ordinal) ||
            string.Equals(code, "en", StringComparison.Ordinal) ||
            !LanguageCatalog.IsCanonicalStoredCode(code) ||
            !LanguageCatalog.IsSupported(activeEngine, code))
        {
            return false;
        }

        canonicalCode = code;
        return true;
    }

    private static string NormalizedBase(string? language)
    {
        var trimmed = language?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return string.Empty;
        }

        var separator = trimmed.AsSpan().IndexOfAny('-', '_');
        var head = separator < 0 ? trimmed : trimmed[..separator];
        return head.ToLowerInvariant();
    }
}
