using EnviousWispr.Core.Settings;

namespace EnviousWispr.LLM;

/// <summary>Outcome of a single fast-lane request before any standard fallback runs.</summary>
public enum FastSendStatus
{
    ServedFast,
    AnsweredStandard,
    Refused,
    Missed,
}

/// <summary>Result returned by one fast-lane transport call.</summary>
public sealed record FastSendResult(
    FastSendStatus Status,
    string? Output = null,
    string? Reason = null);

/// <summary>
/// Process-scoped refusal memory (#5393): when a provider answers HTTP 400 rejecting the fast
/// parameter for a model, subsequent dictations in this run skip the fast attempt for that model.
/// </summary>
public static class FastModeRefusals
{
    private static readonly object Gate = new();
    private static readonly HashSet<string> Refused = new(StringComparer.Ordinal);

    public static bool Contains(PolishProvider provider, string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        lock (Gate)
        {
            return Refused.Contains(Key(provider, modelId));
        }
    }

    /// <summary>Records a fast-lane refusal for this process run and returns true if newly added.</summary>
    public static bool Record(PolishProvider provider, string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        lock (Gate)
        {
            return Refused.Add(Key(provider, modelId));
        }
    }

    /// <summary>Clears one refusal entry so scripted tests remain isolated.</summary>
    public static void Reset(PolishProvider provider, string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return;
        }

        lock (Gate)
        {
            Refused.Remove(Key(provider, modelId));
        }
    }

    private static string Key(PolishProvider provider, string modelId) =>
        $"{provider}:{modelId.Trim()}";
}

/// <summary>
/// Enforces the 1/3 polish budget on one fast-lane attempt (#5393), rethrowing caller
/// cancellation while turning budget expiration or transport failures into standard fallback.
/// </summary>
public static class FastAttemptRunner
{
    public static TimeSpan ResolveFastBudget(TimeSpan polishBudget) =>
        TimeSpan.FromTicks(Math.Max(1L, polishBudget.Ticks / 3));

    public static async Task<FastSendResult> RunAsync(
        TimeSpan budget,
        Func<CancellationToken, Task<FastSendResult>> sendFastAsync,
        CancellationToken callerCancellation)
    {
        ArgumentNullException.ThrowIfNull(sendFastAsync);
        callerCancellation.ThrowIfCancellationRequested();

        using var budgetCancellation = CancellationTokenSource.CreateLinkedTokenSource(callerCancellation);
        var sendTask = sendFastAsync(budgetCancellation.Token);
        var delayTask = Task.Delay(budget, budgetCancellation.Token);
        var completed = await Task.WhenAny(sendTask, delayTask).ConfigureAwait(false);
        await budgetCancellation.CancelAsync().ConfigureAwait(false);

        if (!ReferenceEquals(completed, sendTask))
        {
            ObserveFault(sendTask);
            if (callerCancellation.IsCancellationRequested)
            {
                throw new OperationCanceledException(callerCancellation);
            }

            return new FastSendResult(FastSendStatus.Missed, Reason: "budget");
        }

        try
        {
            return await sendTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerCancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is CloudPolishException or
            HttpRequestException or
            System.Text.Json.JsonException or
            IOException or
            InvalidOperationException or
            OperationCanceledException)
        {
            return new FastSendResult(FastSendStatus.Missed, Reason: exception.GetType().Name);
        }
    }

    private static void ObserveFault(Task task)
    {
        _ = task.ContinueWith(
            static completedTask => _ = completedTask.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
