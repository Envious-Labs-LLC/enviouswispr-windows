using System.Globalization;
using System.Runtime.InteropServices;
using EnviousWispr.Core.Audio;
using NAudio.CoreAudioApi;

namespace EnviousWispr.Audio;

public sealed class WasapiDeviceCatalog : IAudioDeviceCatalog
{
    private const uint CrSuccess = 0;
    private const uint CmLocateDevNodeNormal = 0;
    private const int MaxParentEnumeratorHops = 4;

    private static readonly PropertyKey DevpkeyDeviceEnumeratorName =
        new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 24);

    private static readonly PropertyKey DevpkeyDeviceInstanceId =
        new(new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"), 256);

    // CoreAudio EndpointFormFactor values from mmdeviceapi.h.
    private const int FormFactorLineLevel = 2;
    private const int FormFactorMicrophone = 4;
    private const int FormFactorHeadset = 5;
    private const int FormFactorHandset = 6;
    private const int FormFactorUnknownDigitalPassthrough = 7;
    private const int FormFactorSpdif = 8;
    private const int FormFactorDigitalAudioDisplay = 9;
    private const int FormFactorUnknown = 10;

    private static readonly PropertyKey EndpointJackSubType =
        new(new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), 8);

    // KSNODETYPE_ANALOG_CONNECTOR from ksmedia.h.
    private const string AnalogConnectorJackSubType = "{DFF21FE1-F70F-11D0-B917-00A0C9223196}";

    private readonly MMDeviceEnumerator _enumerator;
    private readonly MMDeviceNotificationClient _notifications;
    private readonly AudioDeviceChangeTracker _changeTracker = new();
    private readonly object _cacheGate = new();
    private readonly HashSet<string> _knownCaptureIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _knownRenderIds = new(StringComparer.Ordinal);
    private IReadOnlyList<AudioDeviceInfo>? _cachedDevices;
    private Task<IReadOnlyList<AudioDeviceInfo>>? _inflightEnumeration;
    private long _inflightGeneration;
    private long _cacheGeneration;
    private bool _disposed;
    private static AudioDeviceInfo[]? _latestCaptureSnapshot;

    public WasapiDeviceCatalog()
    {
        _enumerator = new MMDeviceEnumerator();
        _notifications = _enumerator.CreateNotificationClient(useSynchronizationContext: false);
        _notifications.DeviceAdded += OnDeviceAdded;
        _notifications.DeviceRemoved += OnDeviceRemoved;
        _notifications.DeviceStateChanged += OnDeviceStateChanged;
        _notifications.DefaultDeviceChanged += OnDefaultDeviceChanged;
        _notifications.PropertyValueChanged += OnPropertyValueChanged;
    }

    public event EventHandler<AudioDeviceChange>? DevicesChanged;

    public Task<IReadOnlyList<AudioDeviceInfo>> GetCaptureDevicesAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        Task<IReadOnlyList<AudioDeviceInfo>> enumerationTask;
        lock (_cacheGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_cachedDevices is { } cached)
            {
                return Task.FromResult(cached);
            }

            if (_inflightEnumeration is { IsCompleted: false } existing && _inflightGeneration == _cacheGeneration)
            {
                enumerationTask = existing;
            }
            else
            {
                var generation = _cacheGeneration;
                enumerationTask = Task.Run<IReadOnlyList<AudioDeviceInfo>>(() => EnumerateCaptureDevices(generation));
                _inflightEnumeration = enumerationTask;
                _inflightGeneration = generation;
            }
        }

        return enumerationTask.IsCompleted
            ? enumerationTask
            : enumerationTask.WaitAsync(cancellationToken);
    }

    private System.Collections.ObjectModel.ReadOnlyCollection<AudioDeviceInfo> EnumerateCaptureDevices(long generation)
    {
        if (_disposed)
        {
            return Array.AsReadOnly(Array.Empty<AudioDeviceInfo>());
        }

        string? defaultDeviceId = null;
        try
        {
            using var defaultDevice = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
            defaultDeviceId = defaultDevice.ID;
        }
        catch
        {
            // Having no default capture endpoint is a normal, representable state.
        }

        var result = new List<AudioDeviceInfo>();
        try
        {
            using var devices = _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            foreach (var device in devices)
            {
                if (_disposed)
                {
                    device.Dispose();
                    return Array.AsReadOnly(Array.Empty<AudioDeviceInfo>());
                }

                using (device)
                {
                    var transport = ClassifyEndpoint(device);
                    var isMuted = TryReadEndpointMute(device);
                    var channels = TryReadNativeChannelCount(device);
                    result.Add(new AudioDeviceInfo(
                        new AudioDeviceId(device.ID),
                        device.FriendlyName,
                        string.Equals(device.ID, defaultDeviceId, StringComparison.Ordinal),
                        IsActive: true,
                        Transport: transport,
                        IsMuted: isMuted,
                        Channels: channels));
                }
            }
        }
        catch (ObjectDisposedException)
        {
            return Array.AsReadOnly(Array.Empty<AudioDeviceInfo>());
        }

        var snapshot = result.AsReadOnly();
        _changeTracker.ReplaceKnownCaptureDevices(snapshot.Select(device => device.Id));
        var snapshotCopy = result.ToArray();

        lock (_cacheGate)
        {
            if (!_disposed && _cacheGeneration == generation)
            {
                _cachedDevices = snapshot;
                _knownCaptureIds.Clear();
                foreach (var info in snapshot)
                {
                    _knownCaptureIds.Add(info.Id.Value);
                }
                Volatile.Write(ref _latestCaptureSnapshot, snapshotCopy);
            }
            if (_inflightGeneration == generation)
            {
                _inflightEnumeration = null;
            }
        }

        return snapshot;
    }

    /// <summary>
    /// Classifies an audio capture endpoint's transport from CoreAudio properties and driver hints.
    /// Falls back safely to <see cref="AudioDeviceTransport.Unknown"/> when metadata is missing.
    /// </summary>
    /// <remarks>
    /// WHAT THE HARDWARE SAYS WINS OVER THE NAME. A skipped default is a microphone taken away from
    /// somebody, so a device on a real bus is never virtual because of a word in its name (a USB
    /// interface's "Loopback" input is a real input). The name is read only when the connection cannot
    /// be. The exception is a sound card's copy of the speakers (Stereo Mix, What U Hear, a Focusrite
    /// interface's Loopback), which is on a real bus and records no voice. Ref: #501.
    /// </remarks>
    public static AudioDeviceTransport ClassifyTransport(
        int? formFactor,
        string? enumeratorName,
        string? interfaceFriendlyName,
        string? deviceDescription,
        string? friendlyName,
        string? iconPath = null,
        string? jackSubType = null)
    {
        var combined = string.Join(
            " ",
            friendlyName ?? string.Empty,
            interfaceFriendlyName ?? string.Empty,
            deviceDescription ?? string.Empty,
            iconPath ?? string.Empty);

        var normalizedEnumerator = enumeratorName?.Trim().ToUpperInvariant() ?? string.Empty;

        if (IsSpeakerCopy(formFactor, normalizedEnumerator, jackSubType, combined) ||
            IsFocusriteLoopback(interfaceFriendlyName, deviceDescription) ||
            normalizedEnumerator is "ROOT" or "SW" ||
            (!IsHardwareEnumerator(normalizedEnumerator) && ContainsVirtualAdapterMarker(combined)))
        {
            return AudioDeviceTransport.Virtual;
        }

        if (normalizedEnumerator.StartsWith("BTH", StringComparison.Ordinal) ||
            normalizedEnumerator.Contains("BLUETOOTH", StringComparison.Ordinal) ||
            combined.Contains("bluetooth", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("hands-free", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("ag audio", StringComparison.OrdinalIgnoreCase))
        {
            return AudioDeviceTransport.Bluetooth;
        }

        if (normalizedEnumerator.StartsWith("USB", StringComparison.Ordinal) ||
            combined.Contains("usb audio", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("usb microphone", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("usb pnp", StringComparison.OrdinalIgnoreCase))
        {
            return AudioDeviceTransport.Usb;
        }

        if (formFactor is FormFactorLineLevel or FormFactorSpdif or FormFactorUnknownDigitalPassthrough or FormFactorDigitalAudioDisplay ||
            combined.Contains("line in", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("line-in", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("thunderbolt", StringComparison.OrdinalIgnoreCase) ||
            ContainsWholeWord(combined, "dock"))
        {
            return AudioDeviceTransport.DockOrLine;
        }

        if (normalizedEnumerator is "HDAUDIO" or "INTELAUDIO" or "ACPI" or "SOUNDWIRE" or "QCOM" ||
            normalizedEnumerator.StartsWith("HDAUDIO\\", StringComparison.Ordinal) ||
            normalizedEnumerator.StartsWith("INTELAUDIO\\", StringComparison.Ordinal) ||
            combined.Contains("microphone array", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("built-in", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("builtin", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("internal microphone", StringComparison.OrdinalIgnoreCase) ||
            (combined.Contains("realtek", StringComparison.OrdinalIgnoreCase) &&
             formFactor is null or FormFactorMicrophone or FormFactorHeadset or FormFactorHandset))
        {
            return AudioDeviceTransport.BuiltIn;
        }

        return AudioDeviceTransport.Unknown;
    }

    private static AudioDeviceTransport ClassifyEndpoint(MMDevice device)
    {
        PropertyStore? store = null;
        try
        {
            store = device.Properties;
        }
        catch
        {
            // Unreadable property store falls back safely to friendly/icon hints or Unknown.
        }

        var formFactor = TryGetPropertyInt(store, PropertyKeys.PKEY_AudioEndpoint_FormFactor);
        var enumeratorName = TryResolveHardwareEnumerator(
            device,
            store,
            TryGetPropertyString(store, DevpkeyDeviceEnumeratorName));
        var interfaceFriendlyName = TryGetPropertyString(store, PropertyKeys.PKEY_DeviceInterface_FriendlyName);
        var deviceDescription = TryGetPropertyString(store, PropertyKeys.PKEY_Device_DeviceDesc);
        var friendlyName = TryReadString(() => device.FriendlyName);
        var jackSubType = TryGetPropertyString(store, EndpointJackSubType);
        var iconPath = TryReadString(() => device.IconPath);

        if (string.IsNullOrWhiteSpace(interfaceFriendlyName))
        {
            interfaceFriendlyName = TryReadString(() => device.DeviceFriendlyName);
        }

        return ClassifyTransport(
            formFactor,
            enumeratorName,
            interfaceFriendlyName,
            deviceDescription,
            friendlyName,
            iconPath,
            jackSubType);
    }

    /// <summary>Returns true when the resolved active or default capture endpoint is classified as Bluetooth.</summary>
    public static bool IsBluetoothDevice(AudioDeviceId? deviceId)
    {
        if (TryResolveIsBluetoothFromSnapshot(Volatile.Read(ref _latestCaptureSnapshot), deviceId, out var cachedResult))
        {
            return cachedResult;
        }

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = deviceId is { } id
                ? enumerator.GetDevice(id.Value)
                : enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
            return ClassifyEndpoint(device) == AudioDeviceTransport.Bluetooth;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The Windows default microphone as last listed, without asking the driver again.</summary>
    internal static string? CachedDefaultCaptureId() =>
        Volatile.Read(ref _latestCaptureSnapshot)?.FirstOrDefault(info => info.IsDefault)?.Id.Value;

    internal static bool TryResolveIsBluetoothFromSnapshot(
        AudioDeviceInfo[]? snapshot,
        AudioDeviceId? deviceId,
        out bool isBluetooth)
    {
        if (snapshot is null || snapshot.Length == 0)
        {
            isBluetooth = false;
            return false;
        }

        if (deviceId is { } id)
        {
            foreach (var info in snapshot)
            {
                if (string.Equals(info.Id.Value, id.Value, StringComparison.Ordinal))
                {
                    isBluetooth = info.Transport == AudioDeviceTransport.Bluetooth;
                    return true;
                }
            }

            isBluetooth = false;
            return false;
        }

        foreach (var info in snapshot)
        {
            if (info.IsDefault)
            {
                isBluetooth = info.Transport == AudioDeviceTransport.Bluetooth;
                return true;
            }
        }

        isBluetooth = false;
        return false;
    }

    internal static void SeedLatestSnapshotForTesting(AudioDeviceInfo[]? snapshot) =>
        Volatile.Write(ref _latestCaptureSnapshot, snapshot);

    private static bool TryReadEndpointMute(MMDevice device)
    {
        try
        {
            return device.AudioEndpointVolume?.Mute ?? false;
        }
        catch
        {
            return false;
        }
    }

    private static int TryReadNativeChannelCount(MMDevice device)
    {
        try
        {
            using var audioClient = device.CreateAudioClient();
            var channels = audioClient?.MixFormat?.Channels ?? 1;
            return Math.Clamp(channels, 1, 32);
        }
        catch
        {
            return 1;
        }
    }

    private static bool IsHardwareEnumerator(string enumerator) =>
        enumerator.StartsWith("USB", StringComparison.Ordinal) ||
        enumerator.StartsWith("BTH", StringComparison.Ordinal) ||
        enumerator.Contains("BLUETOOTH", StringComparison.Ordinal) ||
        enumerator.StartsWith("HDAUDIO", StringComparison.Ordinal) ||
        enumerator.StartsWith("INTELAUDIO", StringComparison.Ordinal) ||
        enumerator is "ACPI" or "SOUNDWIRE" or "QCOM" or "PCI" or "1394";

    /// <summary>
    /// True for the inputs that record what the speakers play ("Stereo Mix" and its kin).
    /// </summary>
    /// <remarks>
    /// The names are translated by Windows' language, so the sound card's own description is read too:
    /// a Realtek "Stereo Mix" says it is an analog connector of no known shape, while a real input on the
    /// same bus says microphone, headset or line.
    /// </remarks>
    private static bool IsSpeakerCopy(int? formFactor, string enumerator, string? jackSubType, string text) =>
        (formFactor == FormFactorUnknown &&
            enumerator.StartsWith("HDAUDIO", StringComparison.Ordinal) &&
            string.Equals(jackSubType, AnalogConnectorJackSubType, StringComparison.OrdinalIgnoreCase)) ||
        text.Contains("stereo mix", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("stereomix", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("mixage stéréo", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("mezcla estéreo", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("what u hear", StringComparison.OrdinalIgnoreCase);

    // Focusrite's playback loopback is listed as a recording device of the USB interface itself.
    private static bool IsFocusriteLoopback(string? interfaceFriendlyName, string? deviceDescription) =>
        interfaceFriendlyName?.Contains("Focusrite", StringComparison.OrdinalIgnoreCase) == true &&
        deviceDescription?.Trim() is { } description &&
        (description.Equals("Loopback", StringComparison.OrdinalIgnoreCase) ||
            description.StartsWith("Loopback ", StringComparison.OrdinalIgnoreCase));

    private static bool ContainsVirtualAdapterMarker(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (text.Contains("vb-audio", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("vbaudio", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("vb-cable", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("cable output", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("cable input", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("hi-fi cable", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("voicemeeter", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("wave link", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("wavelink", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("steelseries sonar", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("sonar microphone", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("blackhole", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("soundflower", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("virtual", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("loopback", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("cable-a", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("cable-b", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("steelseries sonar", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("sonar microphone", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool ContainsWholeWord(string text, string word)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(word))
        {
            return false;
        }

        var index = 0;
        while (index <= text.Length - word.Length)
        {
            var match = text.IndexOf(word, index, StringComparison.OrdinalIgnoreCase);
            if (match < 0)
            {
                return false;
            }

            var startBoundary = match == 0 || !char.IsLetterOrDigit(text[match - 1]);
            var endIndex = match + word.Length;
            var endBoundary = endIndex == text.Length || !char.IsLetterOrDigit(text[endIndex]);
            if (startBoundary && endBoundary)
            {
                return true;
            }

            index = match + word.Length;
        }

        return false;
    }

    private static int? TryGetPropertyInt(PropertyStore? store, PropertyKey key)
    {
        if (store is null)
        {
            return null;
        }

        try
        {
            if (!store.Contains(key))
            {
                return null;
            }

            var value = store[key].Value;
            return value is null ? null : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetPropertyString(PropertyStore? store, PropertyKey key)
    {
        if (store is null)
        {
            return null;
        }

        try
        {
            if (!store.Contains(key))
            {
                return null;
            }

            return store[key].Value?.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadString(Func<string> reader)
    {
        try
        {
            return reader();
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        InvalidateCache();
        _notifications.DeviceAdded -= OnDeviceAdded;
        _notifications.DeviceRemoved -= OnDeviceRemoved;
        _notifications.DeviceStateChanged -= OnDeviceStateChanged;
        _notifications.DefaultDeviceChanged -= OnDefaultDeviceChanged;
        _notifications.PropertyValueChanged -= OnPropertyValueChanged;
        _notifications.Dispose();
        _enumerator.Dispose();
    }

    private void OnDeviceAdded(object? sender, DeviceNotificationEventArgs args)
    {
        var affectsCapture = TryIsCaptureDevice(args.DeviceId);
        if (affectsCapture)
        {
            InvalidateCache(clearKnownEndpoints: true);
        }
        else
        {
            lock (_cacheGate)
            {
                _knownRenderIds.Add(args.DeviceId);
            }
        }

        Raise(_changeTracker.Added(args.DeviceId, affectsCapture));
    }

    private void OnDeviceRemoved(object? sender, DeviceNotificationEventArgs args)
    {
        InvalidateCache(clearKnownEndpoints: true);
        Raise(_changeTracker.Removed(args.DeviceId));
    }

    private void OnDeviceStateChanged(object? sender, DeviceStateChangedEventArgs args)
    {
        var affectsCapture = TryIsCaptureDevice(args.DeviceId);
        if (affectsCapture)
        {
            InvalidateCache(clearKnownEndpoints: true);
        }

        Raise(_changeTracker.StateChanged(
            args.DeviceId,
            affectsCapture,
            args.NewState == DeviceState.Active));
    }

    private void OnDefaultDeviceChanged(object? sender, DefaultDeviceChangedEventArgs args)
    {
        var affectsCapture = args.Flow is DataFlow.Capture or DataFlow.All;
        if (affectsCapture)
        {
            InvalidateCache(clearKnownEndpoints: false);
        }

        Raise(AudioDeviceChangeTracker.DefaultChanged(args.DeviceId, affectsCapture));
    }

    private void OnPropertyValueChanged(object? sender, DevicePropertyChangedEventArgs args)
    {
        if (!ShouldInvalidateForPropertyChange(args.DeviceId))
        {
            return;
        }

        InvalidateCache(clearKnownEndpoints: false);
    }

    internal bool ShouldInvalidateForPropertyChange(string? deviceId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        lock (_cacheGate)
        {
            if (_knownCaptureIds.Contains(deviceId))
            {
                return true;
            }

            if (_knownRenderIds.Contains(deviceId))
            {
                return false;
            }
        }

        var isCapture = TryIsCaptureDevice(deviceId);
        lock (_cacheGate)
        {
            if (isCapture)
            {
                _knownCaptureIds.Add(deviceId);
            }
            else
            {
                _knownRenderIds.Add(deviceId);
            }
        }

        return isCapture;
    }

    internal void SeedCacheForTesting(IReadOnlyList<AudioDeviceInfo> captureDevices, IEnumerable<string>? renderDeviceIds = null)
    {
        lock (_cacheGate)
        {
            _cachedDevices = captureDevices;
            _knownCaptureIds.Clear();
            foreach (var device in captureDevices)
            {
                _knownCaptureIds.Add(device.Id.Value);
            }

            _knownRenderIds.Clear();
            if (renderDeviceIds is not null)
            {
                foreach (var renderId in renderDeviceIds)
                {
                    _knownRenderIds.Add(renderId);
                }
            }
        }
    }

    internal bool HasCachedDevices
    {
        get
        {
            lock (_cacheGate)
            {
                return _cachedDevices is not null;
            }
        }
    }

    private void InvalidateCache(bool clearKnownEndpoints = false)
    {
        lock (_cacheGate)
        {
            _cachedDevices = null;
            _inflightEnumeration = null;
            _cacheGeneration++;
            if (clearKnownEndpoints)
            {
                _knownCaptureIds.Clear();
                _knownRenderIds.Clear();
            }
            Volatile.Write(ref _latestCaptureSnapshot, null);
        }
    }

    private bool TryIsCaptureDevice(string deviceId)
    {
        try
        {
            using var device = _enumerator.GetDevice(deviceId);
            return device.DataFlow == DataFlow.Capture;
        }
        catch
        {
            return false;
        }
    }

    private void Raise(AudioDeviceChange change) => DevicesChanged?.Invoke(this, change);

    private static string? TryResolveHardwareEnumerator(
        MMDevice device,
        PropertyStore? store,
        string? endpointEnumerator)
    {
        if (!string.IsNullOrWhiteSpace(endpointEnumerator) &&
            !string.Equals(endpointEnumerator, "SWD", StringComparison.OrdinalIgnoreCase))
        {
            return endpointEnumerator;
        }

        var instanceId = TryGetPropertyString(store, DevpkeyDeviceInstanceId);
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            var endpointId = TryReadString(() => device.ID);
            if (!string.IsNullOrWhiteSpace(endpointId))
            {
                instanceId = $"SWD\\MMDEVAPI\\{endpointId}";
            }
        }

        return TryResolveParentHardwareEnumerator(instanceId) ?? endpointEnumerator;
    }

    internal static string? TryResolveParentHardwareEnumerator(string? instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return null;
        }

        try
        {
            if (CM_Locate_DevNodeW(out var currentDevInst, instanceId, CmLocateDevNodeNormal) != CrSuccess)
            {
                return null;
            }

            for (var hop = 0; hop < MaxParentEnumeratorHops; hop++)
            {
                if (CM_Get_Parent(out var parentDevInst, currentDevInst, 0) != CrSuccess)
                {
                    return null;
                }

                var parentId = TryReadDeviceId(parentDevInst);
                if (string.IsNullOrWhiteSpace(parentId))
                {
                    return null;
                }

                var enumerator = ExtractEnumeratorPrefix(parentId);
                if (string.IsNullOrWhiteSpace(enumerator) ||
                    string.Equals(enumerator, "HTREE", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                if (!string.Equals(enumerator, "SWD", StringComparison.OrdinalIgnoreCase))
                {
                    return enumerator;
                }

                currentDevInst = parentDevInst;
            }
        }
        catch
        {
            // Keep endpoint-level classification when PnP devnode lookup is unavailable.
        }

        return null;
    }

    internal static string? ExtractEnumeratorPrefix(string? pnpDeviceId)
    {
        if (string.IsNullOrWhiteSpace(pnpDeviceId))
        {
            return null;
        }

        var slashIndex = pnpDeviceId.IndexOf('\\');
        return slashIndex > 0 ? pnpDeviceId[..slashIndex] : pnpDeviceId;
    }

    private static string? TryReadDeviceId(uint devInst)
    {
        if (CM_Get_Device_ID_Size(out var charCount, devInst, 0) != CrSuccess ||
            charCount == 0 ||
            charCount > 4096)
        {
            return null;
        }

        var buffer = new char[charCount + 1];
        if (CM_Get_Device_IDW(devInst, buffer, (uint)buffer.Length, 0) != CrSuccess)
        {
            return null;
        }

        var nullIndex = Array.IndexOf(buffer, '\0');
        var length = nullIndex >= 0 ? nullIndex : buffer.Length;
        return new string(buffer, 0, length);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("CfgMgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("CfgMgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_Device_ID_Size(out uint pulLen, uint dnDevInst, uint ulFlags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_IDW(uint dnDevInst, [Out] char[] buffer, uint bufferLen, uint ulFlags);
}
