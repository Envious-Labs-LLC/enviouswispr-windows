using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;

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

    /// <summary>
    /// The folder of NVIDIA files Parakeet's worker is given: the environment override, a pack the model
    /// store verifies, or a hand-provisioned folder, in that order (<see cref="CudaRuntimeDirectory"/>).
    /// </summary>
    /// <remarks>
    /// THE APP NO LONGER OFFERS THE PACK. Whisper needs no NVIDIA files, so this reads only what a PC
    /// already has. The store re-hashes a pack to say it is installed, as it does every speech model at
    /// launch. Ref: #547.
    /// </remarks>
    private async Task<string?> ResolveCudaRuntimeDirectoryAsync()
    {
        var active = await OfflineModelStore
            .OpenActiveOfflineAsync(CudaRuntimeDirectory.PackId)
            .ConfigureAwait(true);
        var packDirectory = active.Succeeded ? active.Installed?.DirectoryPath : null;
        return CudaRuntimeDirectory.ForApplication(_dataDirectory, packDirectory);
    }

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
        }
        finally
        {
            _engineReconfiguration.Release();
        }
    }
}
