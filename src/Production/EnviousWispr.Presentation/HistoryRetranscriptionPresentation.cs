using EnviousWispr.Core.History;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>One model in History's "Transcribe again with" menu.</summary>
public sealed record HistoryRetranscriptionRow(FinalAsrEngine Engine, string Name, string Label);

/// <summary>The words of "Transcribe again" on a History entry. Ref: #522.</summary>
public static class HistoryRetranscriptionPresentation
{
    public const string MenuText = "Transcribe again with";
    public const string ConfirmText = "Transcribe again";
    public const string PolishBoxText = "Clean up with AI Polish";
    public const string StopText = "Stop";
    public const string UndoText = "Undo";
    public const string UndoneText = "Undone. The old text is back.";
    public const string UndoChangedText = "This entry changed meanwhile, so it wasn't undone.";
    public const string UndoBusyText = "Wait for the current work to finish, then press Undo again.";
    public const string UndoFailedText = "Couldn't undo. The text wasn't changed.";
    public const string BusyText = "Another file is being transcribed. Try again when it finishes.";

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
                speech.Engine == current ? $"{speech.Name} (current)" : speech.Name))
            .ToArray();
    }

    public static string ConfirmTitle(string name) => $"Transcribe again with {name}?";

    public static string ConfirmBody(bool isFileEntry) =>
        "The new text replaces the text on this entry. " +
        (isFileEntry ? "Your original file isn't changed." : "Your recording isn't changed.");

    /// <summary>Said before the run when the model does not know the entry's language; null otherwise.</summary>
    /// <summary>Asked about the language the words were spoken in, which the run hears them in.</summary>
    public static string? LanguageWarning(DictationHistoryEntry entry, FinalAsrEngine model)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var language = LanguageCatalog.NormalizeOrDefault(entry.SpokenWordsLanguageCode);
        var saved = entry.SpokenLanguageCode is null ? "This entry is saved as" : "This was spoken in";
        return language != LanguageCatalog.AutomaticCode && !LanguageCatalog.IsSupported(model, language)
            ? $"{saved} {LanguageCatalog.EnglishNameFor(language)}, which {SpeechModels.For(model).Name} doesn't know. " +
                "If that's right, the new text will be wrong."
            : null;
    }

    public static string RunningLine(string name, TimeSpan elapsed, string? currentEngineId)
    {
        var from = EngineOf(currentEngineId) is { } current
            ? $" The text above is still from {SpeechModels.For(current).Name}."
            : string.Empty;
        return $"Transcribing again with {name}\u2026 {(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}.{from}";
    }

    /// <summary>
    /// A text polished in part says so in the words Transcribe a File uses, never that AI Polish did not run. Ref: #801.
    /// </summary>
    public static string DoneLine(string name, bool wasPolished, string? polishReason) =>
        polishReason is null
            ? $"Transcribed again with {name}."
            : wasPolished
                ? $"Transcribed again with {name}. {polishReason}"
                : $"Transcribed again with {name}. AI Polish didn't run, so the new text is unpolished.";

    public static string StoppedText => "Stopped. The text wasn't changed.";

    public static string FailedText => "Couldn't transcribe again. The text wasn't changed.";

    public static string UnloadableText(string name) => $"Couldn't load {name}. The text wasn't changed.";

    public static string UnreadableText => "The recording can't be read, so nothing was changed.";

    public static string ChangedText => "This entry changed meanwhile, so nothing was replaced. Try again.";
}
