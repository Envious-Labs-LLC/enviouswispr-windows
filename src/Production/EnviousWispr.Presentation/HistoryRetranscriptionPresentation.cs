using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>One model in History's "Transcribe again with" menu.</summary>
public sealed record HistoryRetranscriptionRow(FinalAsrEngine Engine, string Name, string Label);

/// <summary>The words of "Transcribe again" on a History entry. Ref: #522.</summary>
public static class HistoryRetranscriptionPresentation
{
    public static string MenuText => Loc.T("Transcribe again with");
    public static string ConfirmText => Loc.T("Transcribe again");
    public static string PolishBoxText => Loc.T("Clean up with AI Polish");
    public static string StopText => Loc.T("Stop");
    public static string UndoText => Loc.T("Undo");
    public static string UndoneText => Loc.T("Undone. The old text is back.");
    public static string UndoChangedText => Loc.T("This entry changed meanwhile, so it wasn't undone.");
    public static string UndoBusyText => Loc.T("Wait for the current work to finish, then press Undo again.");
    public static string UndoFailedText => Loc.T("Couldn't undo. The text wasn't changed.");
    public static string BusyText => Loc.T("Another file is being transcribed. Try again when it finishes.");

    /// <summary>The model that made a text, from the engine id saved with it; null for one the app no longer offers.</summary>
    public static FinalAsrEngine? EngineOf(string? engineId)
    {
        if (string.IsNullOrWhiteSpace(engineId))
        {
            return null;
        }

        var model = engineId.Split(':')[0];
        if (string.Equals(model, EnviousWispr.Core.Runtime.ParakeetModelIds.LegacyV3, StringComparison.OrdinalIgnoreCase))
        {
            return FinalAsrEngine.Parakeet;
        }

        if (string.Equals(model, EnviousWispr.Core.Runtime.WhisperModelIds.Preview, StringComparison.OrdinalIgnoreCase))
        {
            return FinalAsrEngine.Whisper;
        }

        return SpeechModels.All.FirstOrDefault(speech => string.Equals(speech.ModelId, model, StringComparison.OrdinalIgnoreCase))?.Engine;
    }

    /// <summary>Installed models only, the one that made the entry's text marked.</summary>
    public static IReadOnlyList<HistoryRetranscriptionRow> Rows(IEnumerable<FinalAsrEngine> installed, string? engineId)
    {
        var present = installed.ToHashSet();
        var current = EngineOf(engineId);
        return SpeechModels.All
            .Where(speech => present.Contains(speech.Engine))
            .Select(speech => new HistoryRetranscriptionRow(
                speech.Engine,
                speech.Name,
                speech.Engine == current ? Loc.Format("{0} (current)", speech.Name) : speech.Name))
            .ToArray();
    }

    public static string ConfirmTitle(string name) => Loc.Format("Transcribe again with {0}?", name);

    public static string ConfirmBody(bool isFileEntry) =>
        Loc.T("The new text replaces the text on this entry.") + " " +
        (isFileEntry ? Loc.T("Your original file isn't changed.") : Loc.T("Your recording isn't changed."));

    /// <summary>Said before the run when the model does not know the entry's language; null otherwise.</summary>
    /// <summary>Asked about the language the words were spoken in, which the run hears them in.</summary>
    public static string? LanguageWarning(DictationHistoryEntry entry, FinalAsrEngine model)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var language = LanguageCatalog.NormalizeOrDefault(entry.SpokenWordsLanguageCode);
        if (language == LanguageCatalog.AutomaticCode || LanguageCatalog.IsSupported(model, language))
        {
            return null;
        }

        var spoken = LanguageScreenNames.InSentence(language, LanguageCatalog.EnglishNameFor(language));
        return entry.SpokenLanguageCode is null
            ? Loc.Format("This entry is saved as {0}, which {1} doesn't know. If that's right, the new text will be wrong.", spoken, SpeechModels.For(model).Name)
            : Loc.Format("This was spoken in {0}, which {1} doesn't know. If that's right, the new text will be wrong.", spoken, SpeechModels.For(model).Name);
    }

    public static string RunningLine(string name, TimeSpan elapsed, string? currentEngineId)
    {
        var from = EngineOf(currentEngineId) is { } current
            ? " " + Loc.Format("The text above is still from {0}.", SpeechModels.For(current).Name)
            : string.Empty;
        var clock = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}");
        return Loc.Format("Transcribing again with {0}… {1}.", name, clock) + from;
    }

    /// <summary>
    /// A text polished in part says so in the words Transcribe a File uses, never that AI Polish did not run. Ref: #801.
    /// </summary>
    public static string DoneLine(string name, bool wasPolished, string? polishReason) =>
        polishReason is null
            ? Loc.Format("Transcribed again with {0}.", name)
            : wasPolished
                ? Loc.Format("Transcribed again with {0}.", name) + " " + polishReason
                : Loc.Format("Transcribed again with {0}.", name) + " " + Loc.T("AI Polish didn't run, so the new text is unpolished.");

    public static string StoppedText => Loc.T("Stopped. The text wasn't changed.");

    public static string FailedText => Loc.T("Couldn't transcribe again. The text wasn't changed.");

    public static string UnloadableText(string name) => Loc.Format("Couldn't load {0}. The text wasn't changed.", name);

    public static string UnreadableText => Loc.T("The recording can't be read, so nothing was changed.");

    public static string ChangedText => Loc.T("This entry changed meanwhile, so nothing was replaced. Try again.");
}
