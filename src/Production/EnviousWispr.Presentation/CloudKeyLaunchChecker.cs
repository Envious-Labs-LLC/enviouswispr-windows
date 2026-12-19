using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

public sealed record CloudKeyLaunchTarget(
    PolishProvider Provider,
    string? ConfiguredModelId);

public sealed record CloudKeyLaunchOutcome(
    PolishProvider Provider,
    CloudKeyHealthStatus Status,
    string? CheckedModelId,
    IReadOnlyList<string> AvailableModelIds,
    bool IsRetry,
    long Revision = 0);

/// <summary>
/// Port of macOS <c>CloudKeyLaunchCheck</c> (#4721): probes the active cloud provider key and
/// chosen model once per launch without blocking shell startup, and retries once on window
/// activation if offline or transient provider errors left the check inconclusive.
/// </summary>
public sealed class CloudKeyLaunchChecker
{
    private readonly Func<PolishProvider, string?, CancellationToken, Task<CloudKeyHealthResult>> _probeAsync;
    private readonly Action<CloudKeyLaunchOutcome> _applyOutcome;
    private readonly Dictionary<PolishProvider, long> _providerRevisions = [];
    private readonly object _gate = new();

    private bool _started;
    private bool _running;
    private bool _retried;
    private (CloudKeyLaunchTarget Target, long Revision)? _inconclusive;

    public CloudKeyLaunchChecker(
        Func<PolishProvider, string?, CancellationToken, Task<CloudKeyHealthResult>> probeAsync,
        Action<CloudKeyLaunchOutcome> applyOutcome)
    {
        ArgumentNullException.ThrowIfNull(probeAsync);
        ArgumentNullException.ThrowIfNull(applyOutcome);
        _probeAsync = probeAsync;
        _applyOutcome = applyOutcome;
    }

    public bool HasPendingRetry
    {
        get
        {
            lock (_gate)
            {
                return _started && !_running && !_retried && _inconclusive is not null;
            }
        }
    }

    public bool IsCurrent(PolishProvider provider, long revision)
    {
        lock (_gate)
        {
            return revision == _providerRevisions.GetValueOrDefault(provider);
        }
    }

    /// <summary>
    /// Invalidates any in-flight or pending retry result for a provider after a user saves, removes,
    /// or switches keys so a slow network response never overwrites a newer user action.
    /// </summary>
    public void Invalidate(PolishProvider provider)
    {
        lock (_gate)
        {
            _providerRevisions[provider] = _providerRevisions.GetValueOrDefault(provider) + 1;
            if (_inconclusive is { Target.Provider: var pendingProvider } && pendingProvider == provider)
            {
                _inconclusive = null;
            }
        }
    }

    /// <summary>Starts the single launch check when onboarding is complete and a cloud provider uses an API key.</summary>
    public Task TryStartAsync(
        bool hasCompletedOnboarding,
        PolishProvider activeProvider,
        string? configuredModelId,
        CancellationToken cancellationToken = default) =>
        TryStartAsync(
            hasCompletedOnboarding,
            activeProvider,
            OpenAiAuthMode.ApiKey,
            configuredModelId,
            cancellationToken);

    public Task TryStartAsync(
        bool hasCompletedOnboarding,
        PolishProvider activeProvider,
        OpenAiAuthMode openAiAuthMode,
        string? configuredModelId,
        CancellationToken cancellationToken = default)
    {
        if (!hasCompletedOnboarding ||
            !ProviderSettingsPresenter.IsCloudProvider(activeProvider) ||
            (activeProvider == PolishProvider.OpenAI && openAiAuthMode == OpenAiAuthMode.ChatGptPlan))
        {
            lock (_gate)
            {
                _started = true;
            }

            return Task.CompletedTask;
        }

        CloudKeyLaunchTarget target;
        long revision;
        lock (_gate)
        {
            if (_started)
            {
                return Task.CompletedTask;
            }

            _started = true;
            _running = true;
            target = new CloudKeyLaunchTarget(activeProvider, configuredModelId);
            revision = _providerRevisions.GetValueOrDefault(activeProvider);
        }

        return ExecuteAsync(target, revision, isRetry: false, cancellationToken);
    }

    /// <summary>
    /// Retries once per launch on window activation if the initial launch probe was inconclusive
    /// and the user still has the same provider active without a superseding save/clear.
    /// </summary>
    public Task TryRetryOnActivationAsync(
        PolishProvider currentProvider,
        string? currentModelId,
        CancellationToken cancellationToken = default)
    {
        CloudKeyLaunchTarget target;
        long revision;
        lock (_gate)
        {
            if (!_started || _running || _retried || _inconclusive is not { } pending)
            {
                return Task.CompletedTask;
            }

            _retried = true;
            _inconclusive = null;
            if (pending.Target.Provider != currentProvider ||
                pending.Revision != _providerRevisions.GetValueOrDefault(currentProvider))
            {
                return Task.CompletedTask;
            }

            _running = true;
            target = new CloudKeyLaunchTarget(currentProvider, currentModelId);
            revision = pending.Revision;
        }

        return ExecuteAsync(target, revision, isRetry: true, cancellationToken);
    }

    private async Task ExecuteAsync(
        CloudKeyLaunchTarget target,
        long capturedRevision,
        bool isRetry,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _probeAsync(target.Provider, target.ConfiguredModelId, cancellationToken)
                .ConfigureAwait(false);

            lock (_gate)
            {
                if (capturedRevision != _providerRevisions.GetValueOrDefault(target.Provider))
                {
                    return;
                }

                if (result.Status == CloudKeyHealthStatus.Inconclusive && !isRetry)
                {
                    _inconclusive = (target, capturedRevision);
                }
            }

            _applyOutcome(new CloudKeyLaunchOutcome(
                target.Provider,
                result.Status,
                result.CheckedModelId ?? target.ConfiguredModelId,
                result.AvailableModelIds,
                isRetry,
                capturedRevision));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            lock (_gate)
            {
                if (capturedRevision == _providerRevisions.GetValueOrDefault(target.Provider) && !isRetry)
                {
                    _inconclusive = (target, capturedRevision);
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                _running = false;
            }
        }
    }
}
