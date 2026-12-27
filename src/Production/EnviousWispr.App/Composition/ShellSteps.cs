using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;

namespace EnviousWispr.App.Composition;

/// <summary>What a key and the saved settings mean for a take.</summary>
/// <remarks>
/// HERE RATHER THAN IN THE SHELL SO THE TESTS COMPILE IT. Each line below was one the shell could lose with every
/// test green: the words go to the cloud although the key said not to, or a delivery setting goes dead. The
/// settings are asked for at the call, never held, so a change saved between takes reaches the next one. Ref: #759.
/// </remarks>
public static class SessionSettings
{
    public static DictationPolishIntent PolishIntent(PushToTalkSignal signal, DictationRecordRole role) =>
        signal == PushToTalkSignal.Pressed
            ? role switch
            {
                DictationRecordRole.RecordUnpolished => DictationPolishIntent.SkipPolish,
                DictationRecordRole.RecordTranslate => DictationPolishIntent.Translate,
                _ => DictationPolishIntent.Configured,
            }
            : DictationPolishIntent.Configured;

    /// <summary>The recording controller, with the saved delivery settings and the microphone choice handed to it.</summary>
    public static PushToTalkSessionController CreateController(
        IAudioCapture audioCapture,
        IForegroundTargetProvider targetProvider,
        TimeSpan? minimumHoldDuration,
        Func<UserPreferences> preferences,
        Func<CancellationToken, Task<AudioDeviceId?>> resolveAudioDevice) =>
        new(
            audioCapture,
            targetProvider,
            minimumHoldDuration: minimumHoldDuration,
            deliveryOptions: () => TextDeliveryOptions.Default with
            {
                CopyInsteadOfPaste = preferences().CopyInsteadOfPaste,
                TargetMode = preferences().PasteTargetMode,
                SmartInsertionEnabled = preferences().SmartInsertionEnabled,
                ExcludeFromClipboardHistory = preferences().ExcludeDictationsFromClipboardHistory,
                RemoteDesktopPasteMode = preferences().RemoteDesktopPasteMode,
            },
            resolveAudioDevice: resolveAudioDevice);

    /// <summary>How an earlier dictation is delivered again: paste-last, Home's Undo and History's Paste.</summary>
    public static TextDeliveryOptions ReuseDeliveryOptions(UserPreferences preferences) =>
        TextDeliveryOptions.Default with
        {
            SmartInsertionEnabled = preferences.SmartInsertionEnabled,
            ExcludeFromClipboardHistory = preferences.ExcludeDictationsFromClipboardHistory,
            RemoteDesktopPasteMode = preferences.RemoteDesktopPasteMode,
        };
}

/// <summary>The two steps of leaving that keep a dictation in flight. Ref: #759.</summary>
public static class ExitSteps
{
    /// <summary>Admission closes: the take in flight is kept, and no new one starts.</summary>
    public static void CloseAdmission(SessionPersistence persistence, DictationSessionCoordinator? coordinator)
    {
        persistence.SetExitPreservationMode(true);
        coordinator?.CloseForExitPreservation();
    }

    /// <summary>Waits, within <paramref name="window"/>, for the take in flight, then for the clipboard and History.</summary>
    public static async Task PreserveInFlightDictationAsync(
        DictationSessionCoordinator? inFlight,
        Func<TimeSpan, Task> drainClipboard,
        SessionPersistence persistence,
        TimeSpan window)
    {
        var started = TimeProvider.System.GetTimestamp();
        if (inFlight is { } coordinator)
        {
            await coordinator.WaitForInFlightOnExitAsync(window).ConfigureAwait(true);
        }

        var remaining = window - TimeProvider.System.GetElapsedTime(started);
        var drainBudget = remaining > TimeSpan.Zero ? remaining : TimeSpan.FromSeconds(1);
        await drainClipboard(drainBudget).ConfigureAwait(true);
        await persistence.DrainPendingHistoryAsync(drainBudget).ConfigureAwait(true);
    }
}
