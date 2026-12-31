namespace EnviousWispr.Core.Audio;

/// <summary>One headset on the Microphone page: its switch, and whether Windows has it connected now.</summary>
public sealed record FastBluetoothHeadset(string Id, string Name, bool Enabled, bool Connected);

/// <summary>
/// Which headsets get a Fast Bluetooth Mode switch: every Bluetooth microphone connected now, and every one
/// switched on, connected or not, so it can still be switched off (macOS <c>FastBluetoothMode.choices</c>).
/// The first is the one the person is using. Ref: #840.
/// </summary>
public static class FastBluetoothHeadsetList
{
    public static IReadOnlyList<FastBluetoothHeadset> Build(
        IReadOnlyList<AudioDeviceInfo> devices,
        IReadOnlyDictionary<string, string>? enabled,
        string? preferredDeviceId)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var headsets = new List<FastBluetoothHeadset>();
        foreach (var device in devices)
        {
            if (device.Transport == AudioDeviceTransport.Bluetooth && device.IsActive)
            {
                headsets.Add(new(
                    device.Id.Value,
                    device.DisplayName,
                    enabled?.ContainsKey(device.Id.Value) == true,
                    Connected: true));
            }
        }

        var selected = InputDeviceResolver.Resolve(devices, preferredDeviceId).SelectedDeviceId?.Value;
        var ordered = headsets
            .OrderByDescending(headset => string.Equals(headset.Id, selected, StringComparison.Ordinal))
            .ToList();
        if (enabled is not null)
        {
            ordered.AddRange(enabled
                .Where(saved => !ordered.Any(headset => string.Equals(headset.Id, saved.Key, StringComparison.Ordinal)))
                .OrderBy(saved => saved.Value, StringComparer.CurrentCultureIgnoreCase)
                .Select(saved => new FastBluetoothHeadset(saved.Key, saved.Value, Enabled: true, Connected: false)));
        }

        return ordered;
    }

    /// <summary>The saved list with one headset switched on or off. The oldest goes when the list is full.</summary>
    public static IReadOnlyDictionary<string, string>? With(
        IReadOnlyDictionary<string, string>? enabled,
        string deviceId,
        string name,
        bool on,
        int maximum,
        int maximumNameLength)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentNullException.ThrowIfNull(name);
        var updated = (enabled ?? new Dictionary<string, string>())
            .Where(saved => !string.Equals(saved.Key, deviceId, StringComparison.Ordinal))
            .ToList();
        if (on)
        {
            updated.Add(new(deviceId, name.Length > maximumNameLength ? name[..maximumNameLength] : name));
        }

        return updated.Count == 0
            ? null
            : updated.TakeLast(maximum).ToDictionary(saved => saved.Key, saved => saved.Value, StringComparer.Ordinal);
    }
}
