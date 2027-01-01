using EnviousWispr.Core.Localization;

namespace EnviousWispr.Presentation;

/// <summary>What an empty History tab says.</summary>
public sealed record HistoryEmptyStateWords(string Title, string Description, string AutomationName, bool ShowsHotkey);

/// <summary>
/// The words of History's two empty states. Each sentence is whole: the word for what a tab lists
/// changes the words around it in other languages.
/// </summary>
public static class HistoryEmptyStateCopy
{
    /// <summary>A tab with nothing saved in it.</summary>
    public static HistoryEmptyStateWords Tab(HistoryKindFilter kind) => kind switch
    {
        HistoryKindFilter.TranscribeFile => new(
            Loc.T("No transcribed files yet"),
            Loc.T("Audio and video files you transcribe will appear here once saved."),
            Loc.T("No transcribed files yet"),
            ShowsHotkey: false),
        HistoryKindFilter.Meeting => new(
            Loc.T("No meetings yet"),
            Loc.T("Recorded meetings will appear here once saved."),
            Loc.T("No meetings yet"),
            ShowsHotkey: false),
        _ => new(
            Loc.T("Ready to Transcribe"),
            Loc.T("Press the record button or hold your shortcut to start dictating. Saved transcripts will appear here chronologically."),
            Loc.T("No dictation history yet"),
            ShowsHotkey: true),
    };

    /// <summary>The title when a search or filter leaves a tab with nothing to show.</summary>
    public static string NoMatchTitle(HistoryKindFilter kind) => kind switch
    {
        HistoryKindFilter.TranscribeFile => Loc.T("No matching transcribed files"),
        HistoryKindFilter.Meeting => Loc.T("No matching meetings"),
        _ => Loc.T("No matching dictations"),
    };

    /// <summary>The sentence under that title.</summary>
    /// <param name="kind">The tab.</param>
    /// <param name="query">The search words, or null when nothing was searched for.</param>
    /// <param name="dateFilterOnly">Without a search: whether the date filter is the only filter on.</param>
    public static string NoMatchDescription(HistoryKindFilter kind, string? query, bool dateFilterOnly) => kind switch
    {
        HistoryKindFilter.TranscribeFile => query is not null
            ? Loc.Format("No transcribed files match “{0}” under the active filters.", query)
            : dateFilterOnly
                ? Loc.T("No transcribed files match the active date filter.")
                : Loc.T("No transcribed files match the active filters."),
        HistoryKindFilter.Meeting => query is not null
            ? Loc.Format("No meetings match “{0}” under the active filters.", query)
            : dateFilterOnly
                ? Loc.T("No meetings match the active date filter.")
                : Loc.T("No meetings match the active filters."),
        _ => query is not null
            ? Loc.Format("No saved dictations match “{0}” under the active filters.", query)
            : dateFilterOnly
                ? Loc.T("No saved dictations match the active date filter.")
                : Loc.T("No saved dictations match the active filters."),
    };
}
