using EnviousWispr.Core.Localization;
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
    public static string CardTitle => Loc.T("Speech model for this file");
    public static string ChooserFootnote => Loc.T("Only models on this PC are listed.");

    public static string LoadingText(FinalAsrEngine engine) => Loc.Format("Loading {0}...", SpeechModels.For(engine).Name);

    /// <summary>
    /// The model a file runs on when nothing else is picked: the one dictation reports ready, which is another one
    /// while the set model is missing or still warming up; otherwise the set one.
    /// </summary>
    public static FinalAsrEngine RunningModel(FinalAsrEngine set, FinalAsrEngine? ready) => ready ?? set;

    public static string ConfirmText(string modelName) => Loc.Format("Use {0}", modelName);

    public static string CouldNotLoadText(FinalAsrEngine engine) =>
        Loc.Format("Couldn't load {0}. Nothing was transcribed.", SpeechModels.For(engine).Name);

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
                    ? Loc.Format("Doesn't know {0}. Uses Automatic.", LanguageScreenNames.InSentence(language, LanguageCatalog.EnglishNameFor(language)))
                    : null,
                speech.Engine == selected))
            .ToArray();

        var dictationName = SpeechModels.For(dictation).Name;
        var keeps = Loc.Format("Only for this file. Dictation keeps {0}.", dictationName);
        var detail = picked is null ? Loc.Format("Same as dictation: {0}", dictationName) : keeps;
        if (picked is { } shown)
        {
            detail = $"{SpeechModels.For(shown).Name}. {detail}";
        }

        return new FileSpeechModelPresentation(
            // With one model on this PC there is nothing to choose.
            IsOffered: rows.Length > 1,
            picked,
            detail,
            keeps,
            rows);
    }
}
