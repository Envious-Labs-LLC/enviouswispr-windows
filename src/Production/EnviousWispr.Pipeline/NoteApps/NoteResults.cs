using System.Security;
using EnviousWispr.Core.NoteApps;

namespace EnviousWispr.Pipeline.NoteApps;

/// <summary>What the engine and every app's destination share about results, disks and waiting. Ref: #842.</summary>
internal static class NoteResults
{
    public static bool IsDiskError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException
            or NotSupportedException;

    public static NoteSendResult Failure(NoteSendReason reason, string? folder = null, string? path = null) =>
        new(
            reason is NoteSendReason.Unsure or NoteSendReason.RecordNotSaved ? NoteSendOutcome.Unsure : NoteSendOutcome.Failed,
            reason,
            path,
            folder);

    /// <summary>Waits no longer than <paramref name="limit"/>. The work itself goes on.</summary>
    public static async Task<(bool Finished, T? Value)> WithinAsync<T>(
        Task<T> work, TimeSpan limit, TimeProvider time, CancellationToken cancellationToken)
    {
        try
        {
            return (true, await work.WaitAsync(limit, time, cancellationToken).ConfigureAwait(false));
        }
        catch (TimeoutException)
        {
            return (false, default);
        }
    }
}
