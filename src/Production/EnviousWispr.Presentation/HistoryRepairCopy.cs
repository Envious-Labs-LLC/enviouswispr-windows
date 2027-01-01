using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Presentation;

public sealed record HistoryRepairMessage(string Title, string Body);

/// <summary>What the History page says, once, after a damaged history file was repaired.</summary>
public static class HistoryRepairCopy
{
    public static HistoryRepairMessage? For(HistoryRepairNotice notice) => notice switch
    {
        HistoryRepairNotice.Repaired => new(
            Loc.T("History was repaired"),
            Loc.T("The history file was damaged. EnviousWispr brought back what it could. The old file stays on this PC for up to 30 days.")),
        HistoryRepairNotice.StartedAgain => new(
            Loc.T("History was started again"),
            Loc.T("The history file was damaged and could not be read. The old file stays on this PC for up to 30 days.")),
        _ => null,
    };
}
