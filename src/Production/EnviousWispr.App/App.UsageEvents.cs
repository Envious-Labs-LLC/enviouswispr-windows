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

    /// <summary>A direct copy's install ended before the updater was started.</summary>
    private void ReportUpdateEnded(UpdateOperationStatus status) =>
        _observabilityService?.RecordUpdateInstallFailed(
            _directUpdate?.InstalledVersion,
            Leaving ? UsageUpdateFailure.AppClosed
                : status == UpdateOperationStatus.Cancelled ? UsageUpdateFailure.Cancelled
                : UsageUpdateFailure.DownloadFailed);

    /// <summary>A direct copy's download is here, and a dictation, a meeting or a file still runs.</summary>
    private void ReportUpdateBusy()
    {
        if (_directUpdate is { } update)
        {
            _observabilityService?.RecordUpdateInstallFailed(update.InstalledVersion, UsageUpdateFailure.Busy);
        }
    }

    /// <summary>The verify and unpack step refused the downloaded Setup.</summary>
    private void ReportUpdateRefused(UpdateOperationStatus status)
    {
        UsageUpdateFailure? reason = status switch
        {
            UpdateOperationStatus.Installing or UpdateOperationStatus.UpdateAvailable => null,
            UpdateOperationStatus.Unverified => UsageUpdateFailure.Unverified,
            UpdateOperationStatus.NotInstalled => UsageUpdateFailure.NotUnpacked,
            UpdateOperationStatus.DownloadFailed => UsageUpdateFailure.DownloadFailed,
            _ => UsageUpdateFailure.Failed,
        };
        if (reason is { } failed)
        {
            _observabilityService?.RecordUpdateInstallFailed(_directUpdate?.InstalledVersion, failed);
        }
    }

    /// <summary>The direct update service, passing on how each install request ended.</summary>
    private sealed class UsageReportingUpdateService(IAppUpdateService inner, Action<UpdateOperationStatus> ended)
        : IAppUpdateService
    {
        public bool IsStoreInstalled => inner.IsStoreInstalled;

        public string? InstalledVersion => inner.InstalledVersion;

        public string? PackagedAppUserModelTarget => inner.PackagedAppUserModelTarget;

        public Task<UpdateOperationResult> CheckAsync(CancellationToken cancellationToken = default) =>
            inner.CheckAsync(cancellationToken);

        public bool CanSilentlyInstallUpdates() => inner.CanSilentlyInstallUpdates();

        public async Task<UpdateOperationStatus> RequestInstallAsync(
            bool silentOnly = false,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var status = await inner.RequestInstallAsync(silentOnly, cancellationToken).ConfigureAwait(true);
                ended(status);
                return status;
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
                ended(UpdateOperationStatus.Failed);
                throw;
            }
        }
    }
}
