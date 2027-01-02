using System.Globalization;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;
using EnviousWispr.Core.Speakers;

namespace EnviousWispr.Presentation.TranscribeFile;

/// <summary>When the footer's line is read.</summary>
public enum TranscribeFileMoment
{
    Before,
    During,
    After,
}

/// <summary>Which of the three polish outcomes a finished transcript has.</summary>
public enum TranscribeFilePolishOutcome
{
    Polished,
    Off,
    NotApplied,
}

/// <summary>What a run has reported so far. Null is not known yet.</summary>
/// <param name="AudioDone">While finding speakers, how much of the recording that step has heard.</param>
public sealed record TranscribeFileRunCounts(
    TimeSpan AudioDone,
    TimeSpan? AudioTotal,
    bool IsLoadingModel = false,
    bool IsFindingSpeakers = false,
    bool IsPolishing = false,
    int? Words = null,
    int? Speakers = null,
    int? SectionActive = null,
    int? SectionsDone = null,
    int? SectionsTotal = null,
    IReadOnlyList<SpeakerTurn>? Turns = null);

/// <summary>The words of the Transcribe a File page that depend on what is going on. Ref: #924.</summary>
public static class TranscribeFileText
{
    private const string Dot = " \u00b7 ";

    public static TranscribeFileFacts Facts(TranscribeFileMedia media)
    {
        ArgumentNullException.ThrowIfNull(media);
        var brief = Join(media.Duration is { } length ? Duration(length) : null, Size(media.Bytes));
        var detail = Join(
            brief,
            media.Codec,
            media.SampleRate is { } rate
                ? string.Create(CultureInfo.CurrentCulture, $"{rate / 1000.0:0.0} kHz")
                : null,
            media.Channels switch
            {
                null => null,
                1 => Loc.T("mono"),
                2 => Loc.T("stereo"),
                var count => Loc.Format("{0} channels", count),
            });
        return new(media.Name, detail, brief, media.Duration, media.HasVideo);
    }

    /// <summary>A length as "48 sec", "3 min" or "1 hr 12 min". Seconds are cut, as the player shows them.</summary>
    public static string Duration(TimeSpan length)
    {
        var seconds = length.TotalSeconds;
        if (Math.Round(seconds, MidpointRounding.AwayFromZero) < 60)
        {
            return Loc.Format("{0} sec", Math.Max(1, (int)seconds));
        }

        var minutes = WholeMinutes(length);
        return minutes < 60
            ? Loc.Format("{0} min", minutes)
            : Loc.Format("{0} hr {1} min", minutes / 60, minutes % 60);
    }

    /// <param name="provider">The AI polish the text goes through; None or one on this PC leaves it here.</param>
    /// <param name="twoVersions">The finished transcript has the untouched words beside the cleaned ones.</param>
    public static TranscribeFileFooter Footer(
        TranscribeFileMoment moment,
        PolishProvider provider = PolishProvider.None,
        bool isOllamaHosted = false,
        bool twoVersions = false,
        bool pausesDictation = true)
    {
        var during = moment == TranscribeFileMoment.During;
        var after = moment == TranscribeFileMoment.After;
        var lead = during ? Loc.T("Safe to leave this page.") : Loc.T("Secure. Private. Local.");
        var warning = during && pausesDictation ? Loc.T("Dictation is paused until this is done") : null;
        if (!FileTranscriptionPolishPresentation.IsCloudOrHostedProvider(provider, isOllamaHosted))
        {
            var local = during ? Loc.T("We tell you when it is ready.")
                : after && twoVersions ? Loc.T("Your untouched words are kept beside this one.")
                : Loc.T("Your audio and text both stay on this PC.");
            return new(lead, local, null, warning);
        }

        var name = FileTranscriptionPolishPresentation.CloudDestinationLabel(provider, isOllamaHosted);
        var ownKey = provider is PolishProvider.Gemini or PolishProvider.Anthropic;
        var detail = (after, ownKey) switch
        {
            (true, true) => Loc.Format("Your audio stayed on this PC. Only the text went to {0}, under your own key.", name),
            (true, false) => Loc.Format("Your audio stayed on this PC. Only the text went to {0}.", name),
            (false, true) => Loc.Format("Your audio never leaves this PC. Only the text goes to {0}, under your own key.", name),
            (false, false) => Loc.Format("Your audio never leaves this PC. Only the text goes to {0}.", name),
        };
        var narrow = after
            ? Loc.Format("Only the text went to {0}.", name)
            : Loc.Format("Only the text goes to {0}.", name);
        return new(lead, detail, narrow, warning);
    }

    /// <param name="hasWords">The speech step is not repeated, so it cannot be changed.</param>
    public static TranscribeFileChoice SpeechCell(string modelName, string strength, bool hasWords) =>
        new(Loc.T("Speech model"), modelName, strength, !hasWords);

    /// <param name="provider">None is no AI polish for this file.</param>
    /// <param name="isOllamaHosted">Null while where an Ollama model runs has not been checked.</param>
    /// <param name="readiness">What the setup says is missing, or null when it is ready.</param>
    public static TranscribeFileChoice PolishCell(PolishProvider provider, bool? isOllamaHosted, string? readiness = null) =>
        new(
            Loc.T("AI polish"),
            provider == PolishProvider.None ? Loc.T("No AI polish") : PolishProviderCopy.DisplayName(provider),
            readiness ?? (provider == PolishProvider.None ? string.Empty : Destination(provider, isOllamaHosted)),
            CanChange: true);

    /// <param name="languageName">Null is Automatic.</param>
    public static TranscribeFileChoice LanguageCell(string? languageName, bool hasWords) =>
        new(
            Loc.T("Language"),
            languageName ?? Loc.T("Automatic"),
            languageName is null ? Loc.T("Good if you are not sure") : string.Empty,
            !hasWords);

    public static TranscribeFileChoice SpeakersCell() =>
        new(Loc.T("Speaker labels"), Loc.T("Automatic"), Loc.T("When two or more people talk"), CanChange: false);

    /// <summary>Where the words go for AI polish.</summary>
    public static string Destination(PolishProvider provider, bool? isOllamaHosted)
    {
        if (provider == PolishProvider.Ollama && isOllamaHosted is null)
        {
            return Loc.T("Location not checked");
        }

        var hosted = isOllamaHosted == true;
        return FileTranscriptionPolishPresentation.IsCloudOrHostedProvider(provider, hosted)
            ? Loc.Format("The text goes to {0}", FileTranscriptionPolishPresentation.CloudDestinationLabel(provider, hosted))
            : Loc.T("Runs on this PC");
    }

    /// <param name="length">The recording's length as the file says it, or null.</param>
    /// <param name="cleanAgain">Only the cleanup runs: the words and voices are already there.</param>
    /// <param name="timeLine">The run's estimate or time left, from <see cref="FileTimeLeft.Title"/>.</param>
    public static TranscribeFileWorkingModel Working(
        TranscribeFileRunCounts counts,
        string fileName,
        TimeSpan? length,
        bool polishing,
        bool cleanAgain,
        string? timeLine,
        string? transcribingLeft,
        string? cleaningLeft,
        bool isStopping,
        TranscribeFileFooter footer)
    {
        ArgumentNullException.ThrowIfNull(counts);
        var total = counts.AudioTotal ?? length;
        var heard = total is { } whole && whole > TimeSpan.Zero ? Math.Clamp(counts.AudioDone / whole, 0, 1) : (double?)null;
        var finding = counts.IsFindingSpeakers;
        var cleaning = counts.IsPolishing;
        var transcribed = cleanAgain || finding || cleaning;

        var transcribingName = !transcribed && counts.IsLoadingModel ? Loc.T("Getting the engine ready")
            : !transcribed && total is { } all && WholeMinutes(all) > 0
                ? Loc.Format("Transcribing {0} of {1} minutes", Math.Min(WholeMinutes(counts.AudioDone), WholeMinutes(all)), WholeMinutes(all))
                : Loc.T("Transcribing");
        var stages = new List<TranscribeFileStage>
        {
            new(
                transcribingName,
                transcribed ? TranscribeFileStageMark.Done : TranscribeFileStageMark.Active,
                null,
                transcribed ? 1 : counts.IsLoadingModel ? null : heard,
                transcribed ? null : transcribingLeft),
            new(
                Loc.T("Finding who said what"),
                finding ? TranscribeFileStageMark.Active
                    : cleanAgain || cleaning ? TranscribeFileStageMark.Done
                    : TranscribeFileStageMark.Pending,
                counts.Speakers is { } voices ? Loc.Plural(voices, "{0} speaker", "{0} speakers") : null,
                finding ? heard : cleanAgain || cleaning ? 1 : 0,
                null),
        };

        if (polishing)
        {
            var sections = counts.SectionsTotal is > 0 ? counts.SectionsTotal : null;
            var done = sections is { } of ? Math.Clamp(counts.SectionsDone ?? 0, 0, of) : 0;
            var current = sections is { } count ? Math.Clamp(counts.SectionActive ?? (done + 1), 1, count) : 0;
            stages.Add(new(
                !cleaning ? Loc.T("Cleaning up the text")
                    : sections is { } n ? Loc.Format("Cleaning section {0} of {1}", current, n)
                    : Loc.T("Preparing cleanup"),
                cleaning ? TranscribeFileStageMark.Active : TranscribeFileStageMark.Pending,
                cleaning && sections is { } m ? Loc.Format("Section {0} of {1}", current, m) : null,
                !cleaning ? 0 : sections is { } parts ? (double)done / parts : null,
                cleaning ? cleaningLeft : null));
        }

        // Under a minute there are no minutes to count: nothing until the words are in, then the length itself.
        var reached = cleanAgain || total is not { } span ? null
            : WholeMinutes(span) == 0 ? transcribed ? Duration(span) : null
            : transcribed ? Loc.Format("{0} min", WholeMinutes(span))
            : Loc.Format("{0} of {1} min", WholeMinutes(counts.AudioDone), WholeMinutes(span));
        var numbers = new TranscribeFileNumbers(
            reached,
            counts.Words?.ToString("N0", CultureInfo.CurrentCulture),
            counts.Speakers?.ToString(CultureInfo.CurrentCulture),
            counts.SectionsTotal is { } split ? Loc.Format("{0} of {1}", counts.SectionsDone ?? 0, split) : null);

        return new(
            timeLine ?? Loc.T("Writing down what was said"),
            Join(fileName, length is { } known ? Duration(known) : null),
            stages,
            numbers,
            transcribed ? 1 : heard ?? 0,
            total is { } shown ? SpeakerTranscriptPresentation.Clock((long)shown.TotalMilliseconds) : null,
            counts.Speakers ?? 0,
            cleaning,
            isStopping,
            footer,
            FileTimeline.Colours(counts.Turns, total),
            cleaning && counts.SectionsTotal is > 0 and { } every
                ? Math.Clamp((double)(counts.SectionsDone ?? 0) / every, 0, 1)
                : 0);
    }

    /// <summary>The line under the Done heading.</summary>
    /// <param name="words">Null for a language that puts no spaces between words.</param>
    public static string DoneFacts(string name, TimeSpan? length, int? words, int speakers) =>
        Join(
            name,
            length is { } known ? Duration(known) : null,
            words is { } count ? Loc.Plural(count, "{0} word", "{0} words") : null,
            speakers > 0 ? Loc.Plural(speakers, "{0} speaker", "{0} speakers") : null);

    public static int CountWords(string? text) =>
        text?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length ?? 0;

    public static IReadOnlyList<string> DoneChips(
        string modelName,
        TranscribeFilePolishOutcome outcome,
        PolishProvider provider,
        DateTimeOffset date) =>
    [
        modelName,
        outcome switch
        {
            TranscribeFilePolishOutcome.Polished => Loc.Format("Polished by {0}", PolishProviderCopy.DisplayName(provider)),
            TranscribeFilePolishOutcome.Off => Loc.T("No AI polish"),
            TranscribeFilePolishOutcome.NotApplied => Loc.T("No AI polish applied"),
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null),
        },
        date.ToString(SnippetPlaceholders.LongDatePattern(Loc.Dates), Loc.Dates),
    ];

    public static string SavedText(bool isSaved) =>
        isSaved ? Loc.T("Saved to History") : Loc.T("This version is not saved");

    private static int WholeMinutes(TimeSpan length) => (int)Math.Round(length.TotalSeconds, MidpointRounding.AwayFromZero) / 60;

    private static string Size(long bytes)
    {
        const double Kilo = 1024;
        return bytes >= Kilo * Kilo * Kilo ? SizeText.Measured(bytes / (Kilo * Kilo * Kilo), "0.#", "GB", Loc.Language)
            : bytes >= Kilo * Kilo ? SizeText.Measured(bytes / (Kilo * Kilo), "0.#", "MB", Loc.Language)
            : Loc.Format("{0} KB", (long)Math.Ceiling(bytes / Kilo));
    }

    private static string Join(params string?[] parts) => string.Join(Dot, parts.Where(part => !string.IsNullOrEmpty(part)));
}

/// <summary>The two AI polish choices for one file: what dictation uses, or none.</summary>
public static class FilePolishRows
{
    /// <param name="dictation">Dictation's AI polish; None leaves only the row that turns it off.</param>
    /// <param name="isOllamaHosted">Null while where an Ollama model runs has not been checked.</param>
    /// <param name="status">The readiness in a few words, as the AI Polish page says it.</param>
    /// <param name="why">What has to be finished first, when the choice is not ready.</param>
    public static IReadOnlyList<TranscribeFilePolishRow> Build(
        PolishProvider dictation,
        bool? isOllamaHosted,
        bool isReady,
        string status,
        bool isOff,
        string? why = null)
    {
        var none = new TranscribeFilePolishRow(
            null,
            Loc.T("No AI polish"),
            Loc.T("No cleanup"),
            Loc.T("Your regular cleanup settings still apply."),
            IsReady: true,
            IsSelected: isOff || dictation == PolishProvider.None);
        if (dictation == PolishProvider.None)
        {
            return [none];
        }

        return
        [
            new(
                dictation,
                PolishProviderCopy.DisplayName(dictation),
                isReady ? Loc.T("Ready") : status,
                isReady ? TranscribeFileText.Destination(dictation, isOllamaHosted) : why ?? TranscribeFileText.Destination(dictation, isOllamaHosted),
                isReady,
                !isOff),
            none,
        ];
    }
}
