using EnviousWispr.Core.Localization;

namespace EnviousWispr.Core.Audio;

/// <summary>
/// Why a capture device was chosen by <see cref="InputDeviceResolver"/>.
/// </summary>
public enum InputDeviceResolutionSource
{
    None,
    Pinned,
    SystemDefault,
    PhysicalPriorityFallback,
    VirtualFallback,
}

/// <summary>
/// Immutable result of resolving which active capture device to use for dictation or testing.
/// </summary>
public sealed record InputDeviceResolution(
    AudioDeviceInfo? SelectedDevice,
    InputDeviceResolutionSource Source,
    AudioDeviceInfo? BypassedDefaultDevice = null,
    bool FallbackFromPinned = false)
{
    public AudioDeviceId? SelectedDeviceId => SelectedDevice?.Id;
}

/// <summary>
/// Stateless, hardware-free microphone selection authority shared by live capture, microphone tests, and settings UI.
/// </summary>
public static class InputDeviceResolver
{
    public static InputDeviceResolution Resolve(
        IReadOnlyList<AudioDeviceInfo> devices,
        string? preferredDeviceId = null)
    {
        ArgumentNullException.ThrowIfNull(devices);

        var hasPreferred = !string.IsNullOrWhiteSpace(preferredDeviceId);
        var active = devices.Where(static device => device.IsActive).ToList();
        if (active.Count == 0)
        {
            return new InputDeviceResolution(
                SelectedDevice: null,
                Source: InputDeviceResolutionSource.None,
                FallbackFromPinned: hasPreferred);
        }

        if (hasPreferred)
        {
            var pinned = active.FirstOrDefault(device =>
                string.Equals(device.Id.Value, preferredDeviceId, StringComparison.Ordinal));
            if (pinned is not null)
            {
                return new InputDeviceResolution(pinned, InputDeviceResolutionSource.Pinned);
            }
        }

        var physical = active.Where(static device => !device.IsVirtualOrLoopback).ToList();
        var defaultDevice = active.FirstOrDefault(static device => device.IsDefault);

        if (defaultDevice is not null)
        {
            if (!defaultDevice.IsVirtualOrLoopback)
            {
                return new InputDeviceResolution(
                    defaultDevice,
                    InputDeviceResolutionSource.SystemDefault,
                    FallbackFromPinned: hasPreferred);
            }

            if (physical.Count > 0)
            {
                return new InputDeviceResolution(
                    SelectByPriority(physical),
                    InputDeviceResolutionSource.PhysicalPriorityFallback,
                    BypassedDefaultDevice: defaultDevice,
                    FallbackFromPinned: hasPreferred);
            }

            return new InputDeviceResolution(
                defaultDevice,
                InputDeviceResolutionSource.VirtualFallback,
                FallbackFromPinned: hasPreferred);
        }

        if (physical.Count > 0)
        {
            return new InputDeviceResolution(
                SelectByPriority(physical),
                InputDeviceResolutionSource.PhysicalPriorityFallback,
                FallbackFromPinned: hasPreferred);
        }

        return new InputDeviceResolution(
            active[0],
            InputDeviceResolutionSource.VirtualFallback,
            FallbackFromPinned: hasPreferred);
    }

    /// <summary>
    /// The microphone to take when a recording loses the one it had: the rule of <see cref="Resolve"/> over the
    /// devices not passed over, to be opened by name. A software-only last resort records silence, so it is taken
    /// only when the recording started on it. Null when there is none.
    /// </summary>
    public static AudioDeviceId? ResolveReplacement(
        IReadOnlyList<AudioDeviceInfo> devices,
        string? preferredDeviceId,
        AudioDeviceId? startedOn,
        IReadOnlySet<string> passedOver)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(passedOver);

        AudioDeviceInfo[] eligible = [.. devices.Where(device => !passedOver.Contains(device.Id.Value))];
        var resolution = Resolve(eligible, preferredDeviceId);
        if (resolution.Source != InputDeviceResolutionSource.VirtualFallback)
        {
            return resolution.SelectedDeviceId;
        }

        return eligible.Any(device => device.IsActive && device.Id == startedOn) ? startedOn : null;
    }

    /// <summary>
    /// Which device to hand a recorder for this resolution. Null means "follow the Windows default",
    /// which keeps Windows moving the stream when the default changes.
    /// </summary>
    public static AudioDeviceId? DeviceToOpen(InputDeviceResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);

        return resolution.SelectedDevice is { IsDefault: true } &&
            resolution.Source != InputDeviceResolutionSource.Pinned
                ? null
                : resolution.SelectedDeviceId;
    }

    /// <summary>
    /// Reads the device list and resolves what a long recording should open. If the list cannot be read
    /// within <paramref name="limit"/>, the saved pick (or the Windows default) is used, so a stuck audio
    /// driver never holds a recording back.
    /// </summary>
    public static async Task<AudioDeviceId?> ResolveDeviceToOpenAsync(
        IAudioDeviceCatalog? catalog,
        string? preferredDeviceId,
        TimeSpan limit,
        CancellationToken cancellationToken = default)
    {
        var saved = string.IsNullOrWhiteSpace(preferredDeviceId)
            ? (AudioDeviceId?)null
            : new AudioDeviceId(preferredDeviceId);
        if (catalog is null)
        {
            return saved;
        }

        try
        {
            // ON ANOTHER THREAD, so a driver that blocks before returning a task is under the limit too.
            var devices = await Task.Run(() => catalog.GetCaptureDevicesAsync(cancellationToken), cancellationToken)
                .WaitAsync(limit, cancellationToken)
                .ConfigureAwait(false);
            return DeviceToOpen(Resolve(devices, preferredDeviceId));
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            return saved;
        }
    }

    /// <summary>
    /// The Microphone page's line for a Windows default that was passed over, or null when there is nothing
    /// to explain: the default is in use, the person picked a device, or there is no other microphone.
    /// </summary>
    public static string? FormatPassedOverNote(IReadOnlyList<AudioDeviceInfo> devices, string? preferredDeviceId)
    {
        var resolution = Resolve(devices, preferredDeviceId);
        return resolution is { SelectedDevice: { } used, BypassedDefaultDevice: { } passedOver }
            ? Loc.Format(
                "Using {0}. Your Windows default, {1}, is not a physical microphone and may be silent. To use it anyway, choose it above.",
                used.DisplayName,
                passedOver.DisplayName)
            : null;
    }

    public static int GetTransportPriorityRank(AudioDeviceTransport transport) =>
        transport switch
        {
            AudioDeviceTransport.BuiltIn => 0,
            AudioDeviceTransport.Usb => 1,
            AudioDeviceTransport.Bluetooth => 2,
            AudioDeviceTransport.DockOrLine => 3,
            AudioDeviceTransport.Unknown => 4,
            AudioDeviceTransport.Virtual => 5,
            _ => 6,
        };

    public static string? FormatTransportLabel(AudioDeviceTransport transport) =>
        transport switch
        {
            AudioDeviceTransport.Usb => "USB",
            AudioDeviceTransport.BuiltIn => Loc.T("Built-in"),
            AudioDeviceTransport.Bluetooth => "Bluetooth",
            AudioDeviceTransport.DockOrLine => Loc.T("Dock/Line"),
            AudioDeviceTransport.Virtual => Loc.T("Virtual"),
            _ => null,
        };

    public static string FormatDeviceDisplayName(AudioDeviceInfo device)
    {
        ArgumentNullException.ThrowIfNull(device);

        var transportLabel = FormatTransportLabel(device.Transport);
        if (transportLabel is not null && device.IsDefault)
        {
            return Loc.Format("{0} ({1} · Windows default)", device.DisplayName, transportLabel);
        }

        if (transportLabel is not null)
        {
            return $"{device.DisplayName} ({transportLabel})";
        }

        return device.IsDefault
            ? Loc.Format("{0} (Windows default)", device.DisplayName)
            : device.DisplayName;
    }

    public static string FormatAutoSelectionLabel(InputDeviceResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);

        if (resolution.SelectedDevice is not { } selected)
        {
            return Loc.T("Auto");
        }

        var transportLabel = FormatTransportLabel(selected.Transport);
        return transportLabel is null
            ? Loc.Format("Auto · {0}", selected.DisplayName)
            : Loc.Format("Auto · {0} ({1})", selected.DisplayName, transportLabel);
    }

    private static AudioDeviceInfo SelectByPriority(IReadOnlyList<AudioDeviceInfo> devices) =>
        devices.OrderBy(static device => GetTransportPriorityRank(device.Transport)).First();
}
