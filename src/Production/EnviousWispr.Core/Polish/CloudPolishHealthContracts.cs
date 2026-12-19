namespace EnviousWispr.Core.Polish;

/// <summary>Outcome of a launch-time saved cloud key and configured model health check (#4721).</summary>
public enum CloudKeyHealthStatus
{
    Accepted,
    ModelUnavailable,
    KeyRejected,
    Inconclusive,
    NotApplicable,
}

/// <summary>Result returned by probing a saved cloud provider key without sending transcript text (#4721).</summary>
public sealed record CloudKeyHealthResult(
    CloudKeyHealthStatus Status,
    IReadOnlyList<string> AvailableModelIds,
    string? CheckedModelId = null);
