using System.Diagnostics;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.Runtime;
using EnviousWispr.ModelDelivery;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.Runtime;

namespace EnviousWispr.App;

/// <summary>Where the app tells usage counts about a new install: hardware at first launch, model downloads and updates.</summary>
public partial class App
{
    /// <summary>For the window, which reports setup screens. Null before startup made the service, and once leaving.</summary>
    internal static WindowsObservabilityService? CurrentUsage => (Current as App)?._observabilityService;

    /// <summary>A start with no speech model still says what the PC is. Nothing on the screen waits for it.</summary>
    private async Task RecordAppLaunchedWithHardwareAsync(bool hasParakeet, bool hasWhisper)
    {
        if (_appLaunchedTelemetryRecorded)
        {
            return;
        }

        HardwareSnapshot? hardware = null;
        try
        {
            hardware = await Task.Run(() => new WindowsHardwareDiscovery().ProbeAsync()).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // The launch is still counted, with unknown hardware.
        }

        RecordAppLaunchedOnce(hardware, hasParakeet, hasWhisper);
    }

    private async Task<ModelDeliveryResult> ProvisionWithUsageAsync(
        ModelProvisioner provisioner,
        string modelId,
        CancellationToken cancellationToken)
    {
        var duringSetup = !_settings.HasCompletedOnboarding;
        var clock = Stopwatch.StartNew();
        void Report(UsageModelResult outcome, ModelDeliveryFailure? failure) =>
            _observabilityService?.RecordModelDeliveryAttempt(modelId, outcome, failure, clock.Elapsed, duringSetup);

        try
        {
            var result = await provisioner.ProvisionAsync(modelId, cancellationToken).ConfigureAwait(true);
            if (result.Succeeded)
            {
                Report(UsageModelResult.Ok, null);
            }
            else
            {
                Report(
                    result.Failure == ModelDeliveryFailure.Cancelled ? UsageModelResult.Cancelled : UsageModelResult.Failed,
                    result.Failure);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            Report(UsageModelResult.Cancelled, ModelDeliveryFailure.Cancelled);
            throw;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            Report(UsageModelResult.Failed, null);
            throw;
        }
    }

    /// <summary>What an update attempt came to. Says nothing while it goes on, and nothing in a Store copy, which starts none.</summary>
    private void ReportUpdateEnded(UpdateOperationStatus status)
    {
        UsageUpdateFailure? reason = status switch
        {
            _ when Leaving => UsageUpdateFailure.AppClosed,
            UpdateOperationStatus.Installing or UpdateOperationStatus.UpdateAvailable => null,
            UpdateOperationStatus.Cancelled => UsageUpdateFailure.Cancelled,
            UpdateOperationStatus.Unverified => UsageUpdateFailure.Unverified,
            UpdateOperationStatus.NotInstalled => UsageUpdateFailure.NotUnpacked,
            UpdateOperationStatus.DownloadFailed => UsageUpdateFailure.DownloadFailed,
            _ => UsageUpdateFailure.Failed,
        };
        if (reason is { } ended)
        {
            _observabilityService?.RecordUpdateInstallFailed(ended);
        }
    }
}
