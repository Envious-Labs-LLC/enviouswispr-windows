using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.ModelDelivery;

namespace EnviousWispr.App;

/// <summary>
/// What the last engine configuration saw, and the one way the engines are torn down and configured again.
/// </summary>
public partial class App
{
    private ConfiguredTranscription? _configuredTranscription;

    // ONE RECONFIGURATION AT A TIME. Two deliveries that each tear the engines down and configure them
    // again, interleaved, would leave one engine built and unowned.
    private readonly SemaphoreSlim _engineReconfiguration = new(1, 1);

    /// <summary>What the last configuration chose and saw.</summary>
    private sealed record ConfiguredTranscription(
        FinalAsrEngine Engine,
        string ModelDirectory,
        HardwareSnapshot Hardware);

    /// <summary>Tears the engines down and runs the launch configuration again, one caller at a time.</summary>
    private async Task ReconfigureTranscriptionAsync()
    {
        await _engineReconfiguration.WaitAsync().ConfigureAwait(true);
        try
        {
            // NOT UNDER AN EXIT: the engines are the lifetime's to dispose once leaving has begun, and none
            // are built after it.
            if (Leaving)
            {
                return;
            }

            await TeardownTranscriptionAsync().ConfigureAwait(true);
            if (Leaving)
            {
                return;
            }

            await ConfigureTranscriptionAsync(_settings.Preferences.Dictation.FinalEngine).ConfigureAwait(true);

            // A rescue that had no engine, or gave up with another one, gets its turn now. Ref: #650.
            PostToLiveWindow(_ => StartStartupRecoveryReplay());
        }
        finally
        {
            _engineReconfiguration.Release();
        }
    }

    /// <summary>Deletes what is left of the NVIDIA add-on, after speech is ready and off the dictation's way. Ref: #547.</summary>
    private async Task RemoveRetiredCudaRuntimeAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        AppEventCode? outcome = null;
        try
        {
            var removal = await Task.Run(() => RetiredCudaRuntimeCleanup.Run(
                _dataDirectory,
                Environment.GetEnvironmentVariable(RetiredCudaRuntimeCleanup.OverrideVariable))).ConfigureAwait(false);
            outcome = removal.LeftBehind > 0 || removal.StoreBusy
                ? AppEventCode.RetiredRuntimeRemovalIncomplete
                : removal.Removed > 0 ? AppEventCode.RetiredRuntimeRemoved : null;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            outcome = AppEventCode.RetiredRuntimeRemovalIncomplete;
        }

        if (outcome is { } code)
        {
            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow, code, ElapsedMilliseconds: clock.ElapsedMilliseconds));
        }
    }
}
