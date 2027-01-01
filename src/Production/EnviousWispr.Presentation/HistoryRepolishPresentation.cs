using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Presentation;

/// <summary>The words of "Re-polish" while a long entry is asked about and written. Ref: #703.</summary>
public static class HistoryRepolishPresentation
{
    public static string QuestionTitle => Loc.T("Re-polish this long entry?");

    public static string ConfirmText => Loc.T("Re-polish");

    public static string CancelText => Loc.T("Cancel");

    // "About": a request that does not get through is sent again.
    public static string QuestionBody(HistoryRepolishQuestion question)
    {
        ArgumentNullException.ThrowIfNull(question);
        var service = HistoryDiaryPresentation.FormatPolishProviderLabel(question.ProviderId) ?? question.ProviderId;
        return Loc.Format("This sends it to {0} in about {1} requests, which count against your key or plan.", service, question.Requests);
    }

    /// <summary>The Mac's line while it polishes again, with how far it is when there is more than one part.</summary>
    public static string RunningLine(HistoryRepolishProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var model = HistoryDiaryPresentation.FormatPolishModelLabel(
                progress.ModelId,
                HistoryDiaryPresentation.ParsePolishProviderId(progress.ProviderId))
            ?? HistoryDiaryPresentation.FormatPolishProviderLabel(progress.ProviderId)
            ?? "EG-1";
        var line = Loc.Format("Polishing again with {0}…", model);
        return progress.Parts > 1 ? line + " " + Loc.Format("Part {0} of {1}", progress.Part, progress.Parts) : line;
    }
}
