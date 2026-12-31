using System.Runtime.InteropServices;
using EnviousWispr.Core.Audio;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace EnviousWispr.Audio;

/// <summary>
/// Says whether a held Bluetooth headset may stay held: true only when no other program is playing through
/// any output of the same physical device. Every doubt answers false, because an open microphone keeps the
/// whole headset in call quality and letting go only costs the next dictation its head start. Ref: #840.
/// </summary>
/// <remarks>
/// Our own sounds (the start and stop chimes) are left out by process id. Windows' own notification sounds
/// count: they are playing through the headset too.
/// </remarks>
public sealed class WindowsHeadsetPlaybackProbe
{
    // Above this a stream is making sound; a paused player that still sends silence stays below it.
    private const float AudiblePeak = 0.0001f;

    private static readonly PropertyKey DeviceContainerId =
        new(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);

    // "Part of this computer": not a device of its own, so it matches nothing.
    private static readonly Guid ComputerContainer = new("00000000-0000-0000-ffff-ffffffffffff");

    private readonly int _ownProcessId = Environment.ProcessId;

    public bool IsQuiet(AudioDeviceId captureDeviceId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var capture = enumerator.GetDevice(captureDeviceId.Value);
            if (ContainerOf(capture) is not { } headset)
            {
                return false;
            }

            var foundOutput = false;
            using var outputs = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var output in outputs)
            {
                using (output)
                {
                    if (ContainerOf(output) != headset)
                    {
                        continue;
                    }

                    foundOutput = true;
                    if (IsAnotherProgramAudible(output, _ownProcessId))
                    {
                        return false;
                    }
                }
            }

            return foundOutput;
        }
        catch (Exception exception) when (exception is COMException or InvalidCastException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Whether any program but <paramref name="ownProcessId"/> is making sound on this output.</summary>
    public static bool IsAnotherProgramAudible(MMDevice output, int ownProcessId)
    {
        ArgumentNullException.ThrowIfNull(output);

        // The device owns the manager and the manager owns the list: both are kept and reused, and go when
        // the device is disposed. The list is a snapshot, so it is read again for each question.
        var manager = output.AudioSessionManager;
        manager.RefreshSessions();
        if (manager.Sessions is not { } sessions)
        {
            return true;
        }

        for (var index = 0; index < sessions.Count; index++)
        {
            using var session = sessions[index];
            if (CountsAsPlaying(
                    session.State, checked((int)session.GetProcessID), session.AudioMeterInformation.MasterPeakValue, ownProcessId))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether one output session is another program making sound right now.</summary>
    internal static bool CountsAsPlaying(AudioSessionState state, int processId, float peak, int ownProcessId) =>
        state == AudioSessionState.AudioSessionStateActive && processId != ownProcessId && peak > AudiblePeak;

    private static Guid? ContainerOf(MMDevice device)
    {
        var store = device.Properties;
        return store.Contains(DeviceContainerId) &&
               store[DeviceContainerId].Value is Guid container &&
               container != Guid.Empty &&
               container != ComputerContainer
            ? container
            : null;
    }
}
