using EnviousWispr.Core.History;
using EnviousWispr.Pipeline;

namespace EnviousWispr.Architecture.Tests;

internal static class RepolishSteps
{
    /// <summary>Writes a new version and keeps it, as a person who chooses "Keep new" does.</summary>
    public static async Task<HistoryRepolishResult> RepolishAndKeepAsync(this HistoryRepolishService service, Guid entryId)
    {
        var written = await service.PrepareAsync(entryId);
        return written.Proposal is { } proposal ? await service.KeepAsync(proposal) : written;
    }
}
