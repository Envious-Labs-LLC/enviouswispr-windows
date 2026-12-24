using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>One installed model in the file page's chooser.</summary>
/// <param name="Note">What a person has to know before picking it, or null.</param>
public sealed record FileSpeechModelRow(
    FinalAsrEngine Engine,
    string Name,
    string IconGlyph,
    string Tagline,
    string? Note,
    bool IsSelected);

/// <summary>The "Speech model for this file" card and the chooser behind it. Ref: #522.</summary>
/// <param name="Chosen">The model for this file; null means the one dictation uses.</param>
public sealed record FileSpeechModelPresentation(
    bool IsOffered,
    FinalAsrEngine? Chosen,
    string CardDetail,
    string ChooserLead,
    IReadOnlyList<FileSpeechModelRow> Rows)
{
    public const string CardTitle = "Speech model for this file";
    public const string ChooserFootnote = "Only models on this PC are listed.";

    public static string LoadingText(FinalAsrEngine engine) => $"Loading {SpeechModels.For(engine).Name}...";

    /// <summary>
    /// The model dictation is really running: the one it is set to, or the one standing in while that one is not on
    /// this PC.
    /// </summary>
    public static FinalAsrEngine RunningModel(FinalAsrEngine set, bool setIsInstalled, FinalAsrEngine? ready) =>
        ready is { } running && !setIsInstalled ? running : set;

    public static string ConfirmText(string modelName) => $"Use {modelName}";

    public static string CouldNotLoadText(FinalAsrEngine engine) =>
        $"Couldn't load {SpeechModels.For(engine).Name}. Nothing was transcribed.";

    /// <param name="installed">The models on this PC.</param>
    /// <param name="dictation">The model dictation is set to.</param>
    /// <param name="chosen">What was picked for this file, if anything. One that is no longer installed is dropped.</param>
    /// <param name="languageCode">The saved language setting.</param>
    public static FileSpeechModelPresentation Build(
        IEnumerable<FinalAsrEngine> installed,
        FinalAsrEngine dictation,
        FinalAsrEngine? chosen,
        string? languageCode)
    {
        var present = installed.ToHashSet();
        var picked = chosen is { } model && model != dictation && present.Contains(model) ? chosen : null;
        var selected = picked ?? dictation;
        var language = LanguageCatalog.NormalizeOrDefault(languageCode);
        var rows = SpeechModels.All
            .Where(speech => present.Contains(speech.Engine))
            .Select(speech => new FileSpeechModelRow(
                speech.Engine,
                speech.Name,
                EnginePolishPresentation.DescribeEngine(speech.Engine).IconGlyph,
                EnginePolishPresentation.DescribeModelChoice(speech.Engine).Tagline,
                language != LanguageCatalog.AutomaticCode && !LanguageCatalog.IsSupported(speech.Engine, language)
                    ? $"Doesn't know {LanguageCatalog.EnglishNameFor(language)}. Uses Automatic."
                    : null,
                speech.Engine == selected))
            .ToArray();

        var dictationName = SpeechModels.For(dictation).Name;
        var detail = picked is { } other
            ? $"Only for this file. Dictation keeps {dictationName}."
            : $"Same as dictation: {dictationName}";
        if (picked is { } shown)
        {
            detail = $"{SpeechModels.For(shown).Name}. {detail}";
        }

        return new FileSpeechModelPresentation(
            // With one model on this PC there is nothing to choose.
            IsOffered: rows.Length > 1,
            picked,
            detail,
            $"Only for this file. Dictation keeps {dictationName}.",
            rows);
    }
}
