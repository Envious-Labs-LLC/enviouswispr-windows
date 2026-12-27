using EnviousWispr.Core.History;

namespace EnviousWispr.Presentation;

/// <summary>The words of "Re-polish" while a long entry is asked about and written. Ref: #703.</summary>
public static class HistoryRepolishPresentation
{
    public const string QuestionTitle = "Re-polish this long entry?";

    public const string ConfirmText = "Re-polish";

    public const string CancelText = "Cancel";

    // "About": a request that does not get through is sent again.
    public static string QuestionBody(HistoryRepolishQuestion question)
    {
        ArgumentNullException.ThrowIfNull(question);
        var service = HistoryDiaryPresentation.FormatPolishProviderLabel(question.ProviderId) ?? question.ProviderId;
        return $"This sends it to {service} in about {question.Requests} requests, which count against your key or plan.";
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
        var line = $"Polishing again with {model}…";
        return progress.Parts > 1 ? $"{line} Part {progress.Part} of {progress.Parts}" : line;
    }
}
