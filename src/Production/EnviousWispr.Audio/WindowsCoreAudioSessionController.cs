using System.Runtime.InteropServices;
using EnviousWispr.Core.Audio;

namespace EnviousWispr.Audio;

/// <summary>
/// Windows Core Audio (<c>IAudioSessionManager2</c> / <c>ISimpleAudioVolume</c>) controller
/// for reading and temporarily adjusting active render sessions while excluding EnviousWispr's
/// own process ID so start/stop chimes continue playing normally.
/// </summary>
public sealed class WindowsCoreAudioSessionController : IOutputAudioSessionController
{
    private const int SOk = 0;
    private const int DataFlowRender = 0;
    private const int RoleConsole = 0;
    private const int RoleMultimedia = 1;
    private const int AudioSessionStateActive = 1;
    private const int AudioSessionStateExpired = 2;
    private const uint ClsCtxAll = 23;

    public Task<IReadOnlyList<OutputAudioSessionSnapshot>> SnapshotActiveSessionsAsync(
        int excludedProcessId,
        CancellationToken cancellationToken) =>
        RunOnMtaAsync<IReadOnlyList<OutputAudioSessionSnapshot>>(
            () => SnapshotActiveSessionsCore(excludedProcessId),
            cancellationToken);

    public Task<OutputAudioSessionState> ReadSessionStateAsync(
        string deviceId,
        string sessionInstanceIdentifier,
        int processId,
        CancellationToken cancellationToken) =>
        RunOnMtaAsync(
            () => ReadSessionStateCore(deviceId, sessionInstanceIdentifier, processId),
            cancellationToken);

    public Task<bool> TrySetSessionVolumeAsync(
        string deviceId,
        string sessionInstanceIdentifier,
        int processId,
        float volume,
        CancellationToken cancellationToken) =>
        RunOnMtaAsync(
            () => TrySetSessionVolumeCore(deviceId, sessionInstanceIdentifier, processId, volume),
            cancellationToken);

    public Task<bool> TrySetSessionMuteAsync(
        string deviceId,
        string sessionInstanceIdentifier,
        int processId,
        bool muted,
        CancellationToken cancellationToken) =>
        RunOnMtaAsync(
            () => TrySetSessionMuteCore(deviceId, sessionInstanceIdentifier, processId, muted),
            cancellationToken);

    private static Task<T> RunOnMtaAsync<T>(Func<T> work, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        // ThreadPool threads default to MTA, avoiding UI STA COM reentrancy stalls.
        return Task.Run(work, cancellationToken);
    }

    private static List<OutputAudioSessionSnapshot> SnapshotActiveSessionsCore(int excludedProcessId)
    {
        var enumerator = CreateDeviceEnumerator();
        if (enumerator is null)
        {
            return [];
        }

        try
        {
            var seenDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenSessions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var results = new List<OutputAudioSessionSnapshot>();
            var identifiers = new List<(string DeviceId, string Identifier)>();

            ReadRoleSessions(enumerator, RoleConsole, excludedProcessId, seenDevices, seenSessions, results, identifiers);
            ReadRoleSessions(enumerator, RoleMultimedia, excludedProcessId, seenDevices, seenSessions, results, identifiers);

            return KeepingOnlyUnsharedIdentifiers(results, identifiers);
        }
        finally
        {
            ReleaseCom(enumerator);
        }
    }

    /// <summary>Keeps a session identifier only where one session on its device carries it.</summary>
    /// <remarks>Two copies of a program share it, so it could not say which one to put right (#649).</remarks>
    internal static List<OutputAudioSessionSnapshot> KeepingOnlyUnsharedIdentifiers(
        List<OutputAudioSessionSnapshot> listed,
        IReadOnlyList<(string DeviceId, string Identifier)> everySession) =>
        listed.ConvertAll(session => everySession.Count(other =>
                string.Equals(other.DeviceId, session.DeviceId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(other.Identifier, session.SessionIdentifier, StringComparison.OrdinalIgnoreCase)) > 1
            ? session with { SessionIdentifier = null }
            : session);

    private static void ReadRoleSessions(
        NativeMethods.IMMDeviceEnumerator enumerator,
        int role,
        int excludedProcessId,
        HashSet<string> seenDevices,
        HashSet<string> seenSessions,
        List<OutputAudioSessionSnapshot> results,
        List<(string DeviceId, string Identifier)> identifiers)
    {
        NativeMethods.IMMDevice? device = null;
        try
        {
            if (enumerator.GetDefaultAudioEndpoint(DataFlowRender, role, out device) != SOk || device is null)
            {
                return;
            }

            var deviceId = ReadDeviceId(device);
            if (string.IsNullOrWhiteSpace(deviceId) || !seenDevices.Add(deviceId))
            {
                return;
            }

            EnumerateDeviceSessions(
                device,
                deviceId,
                excludedProcessId,
                seenSessions,
                results,
                identifiers);
        }
        catch (COMException)
        {
        }
        catch (InvalidCastException)
        {
        }
        finally
        {
            ReleaseCom(device);
        }
    }

    private static void EnumerateDeviceSessions(
        NativeMethods.IMMDevice device,
        string deviceId,
        int excludedProcessId,
        HashSet<string> seenSessions,
        List<OutputAudioSessionSnapshot> results,
        List<(string DeviceId, string Identifier)> identifiers)
    {
        object? managerObj = null;
        NativeMethods.IAudioSessionEnumerator? sessionEnum = null;
        try
        {
            var iidSessionManager2 = typeof(NativeMethods.IAudioSessionManager2).GUID;
            if (device.Activate(ref iidSessionManager2, ClsCtxAll, IntPtr.Zero, out managerObj) != SOk ||
                managerObj is not NativeMethods.IAudioSessionManager2 sessionManager)
            {
                return;
            }

            if (sessionManager.GetSessionEnumerator(out sessionEnum) != SOk || sessionEnum is null)
            {
                return;
            }

            if (sessionEnum.GetCount(out var count) != SOk || count <= 0)
            {
                return;
            }

            for (var i = 0; i < count; i++)
            {
                object? sessionObj = null;
                try
                {
                    if (sessionEnum.GetSession(i, out sessionObj) != SOk ||
                        sessionObj is not NativeMethods.IAudioSessionControl2 control2 ||
                        sessionObj is not NativeMethods.ISimpleAudioVolume volume)
                    {
                        continue;
                    }

                    if (control2.GetState(out var state) != SOk || state == AudioSessionStateExpired)
                    {
                        continue;
                    }

                    // Counted while idle too: a second copy of a program shares the identifier.
                    var sessionId = ConsumeCoTaskMemString(
                        control2.GetSessionIdentifier(out var sessionIdPtr),
                        sessionIdPtr);
                    identifiers.Add((deviceId, sessionId ?? string.Empty));
                    if (state != AudioSessionStateActive)
                    {
                        continue;
                    }

                    if (control2.IsSystemSoundsSession() == SOk)
                    {
                        continue;
                    }

                    if (control2.GetProcessId(out var rawPid) != SOk || rawPid == 0)
                    {
                        continue;
                    }

                    var pid = checked((int)rawPid);
                    if (pid == excludedProcessId)
                    {
                        continue;
                    }

                    var instanceId = ConsumeCoTaskMemString(
                        control2.GetSessionInstanceIdentifier(out var instancePtr),
                        instancePtr);
                    if (string.IsNullOrWhiteSpace(instanceId))
                    {
                        instanceId = string.IsNullOrWhiteSpace(sessionId)
                            ? $"pid:{pid}"
                            : $"{sessionId}#pid:{pid}";
                    }

                    var key = $"{deviceId}|{instanceId}";
                    if (!seenSessions.Add(key))
                    {
                        continue;
                    }

                    if (volume.GetMasterVolume(out var scalarVolume) != SOk ||
                        volume.GetMute(out var isMuted) != SOk)
                    {
                        continue;
                    }

                    results.Add(new OutputAudioSessionSnapshot(
                        deviceId,
                        instanceId,
                        pid,
                        IsActive: true,
                        Math.Clamp(scalarVolume, 0.0f, 1.0f),
                        isMuted,
                        sessionId));
                }
                catch (COMException)
                {
                }
                catch (OverflowException)
                {
                }
                finally
                {
                    ReleaseCom(sessionObj);
                }
            }
        }
        finally
        {
            ReleaseCom(sessionEnum);
            ReleaseCom(managerObj);
        }
    }

    private static OutputAudioSessionState ReadSessionStateCore(
        string deviceId,
        string sessionInstanceIdentifier,
        int processId)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(sessionInstanceIdentifier))
        {
            return new OutputAudioSessionState(Exists: false, 0.0f, false);
        }

        OutputAudioSessionState result = new(Exists: false, 0.0f, false);
        ForMatchingSession(
            deviceId,
            sessionInstanceIdentifier,
            processId,
            (_, simpleVolume) =>
            {
                if (simpleVolume.GetMasterVolume(out var scalarVolume) == SOk &&
                    simpleVolume.GetMute(out var isMuted) == SOk)
                {
                    result = new OutputAudioSessionState(
                        Exists: true,
                        Math.Clamp(scalarVolume, 0.0f, 1.0f),
                        isMuted);
                }
            });

        return result;
    }

    private static bool TrySetSessionVolumeCore(
        string deviceId,
        string sessionInstanceIdentifier,
        int processId,
        float volume)
    {
        var clamped = Math.Clamp(volume, 0.0f, 1.0f);
        var updated = false;
        ForMatchingSession(
            deviceId,
            sessionInstanceIdentifier,
            processId,
            (_, simpleVolume) =>
            {
                var context = Guid.Empty;
                updated = simpleVolume.SetMasterVolume(clamped, ref context) == SOk;
            });

        return updated;
    }

    private static bool TrySetSessionMuteCore(
        string deviceId,
        string sessionInstanceIdentifier,
        int processId,
        bool muted)
    {
        var updated = false;
        ForMatchingSession(
            deviceId,
            sessionInstanceIdentifier,
            processId,
            (_, simpleVolume) =>
            {
                var context = Guid.Empty;
                updated = simpleVolume.SetMute(muted, ref context) == SOk;
            });

        return updated;
    }

    private static void ForMatchingSession(
        string deviceId,
        string sessionInstanceIdentifier,
        int processId,
        Action<NativeMethods.IAudioSessionControl2, NativeMethods.ISimpleAudioVolume> action)
    {
        var enumerator = CreateDeviceEnumerator();
        if (enumerator is null)
        {
            return;
        }

        NativeMethods.IMMDevice? device = null;
        object? managerObj = null;
        NativeMethods.IAudioSessionEnumerator? sessionEnum = null;
        try
        {
            if (enumerator.GetDevice(deviceId, out device) != SOk || device is null)
            {
                return;
            }

            var iidSessionManager2 = typeof(NativeMethods.IAudioSessionManager2).GUID;
            if (device.Activate(ref iidSessionManager2, ClsCtxAll, IntPtr.Zero, out managerObj) != SOk ||
                managerObj is not NativeMethods.IAudioSessionManager2 sessionManager)
            {
                return;
            }

            if (sessionManager.GetSessionEnumerator(out sessionEnum) != SOk || sessionEnum is null)
            {
                return;
            }

            if (sessionEnum.GetCount(out var count) != SOk || count <= 0)
            {
                return;
            }

            for (var i = 0; i < count; i++)
            {
                object? sessionObj = null;
                try
                {
                    if (sessionEnum.GetSession(i, out sessionObj) != SOk ||
                        sessionObj is not NativeMethods.IAudioSessionControl2 control2 ||
                        sessionObj is not NativeMethods.ISimpleAudioVolume simpleVolume)
                    {
                        continue;
                    }

                    if (control2.GetState(out var state) != SOk || state == AudioSessionStateExpired)
                    {
                        continue;
                    }

                    if (!IsMatchingSession(control2, sessionInstanceIdentifier, processId))
                    {
                        continue;
                    }

                    action(control2, simpleVolume);
                    return;
                }
                catch (COMException)
                {
                }
                finally
                {
                    ReleaseCom(sessionObj);
                }
            }
        }
        catch (COMException)
        {
        }
        catch (InvalidCastException)
        {
        }
        finally
        {
            ReleaseCom(sessionEnum);
            ReleaseCom(managerObj);
            ReleaseCom(device);
            ReleaseCom(enumerator);
        }
    }

    private static bool IsMatchingSession(
        NativeMethods.IAudioSessionControl2 control2,
        string targetInstanceId,
        int targetProcessId)
    {
        var liveInstanceId = ConsumeCoTaskMemString(
            control2.GetSessionInstanceIdentifier(out var instancePtr),
            instancePtr);
        if (!string.IsNullOrWhiteSpace(liveInstanceId))
        {
            return string.Equals(liveInstanceId, targetInstanceId, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(
                       ConsumeCoTaskMemString(control2.GetSessionIdentifier(out var sessionIdPtr), sessionIdPtr),
                       targetInstanceId,
                       StringComparison.OrdinalIgnoreCase);
        }

        if (control2.GetProcessId(out var rawPid) != SOk || rawPid == 0)
        {
            return false;
        }

        return targetProcessId > 0 && rawPid == (uint)targetProcessId;
    }

    private static NativeMethods.IMMDeviceEnumerator? CreateDeviceEnumerator()
    {
        try
        {
            var clsid = NativeMethods.ClsidMmDeviceEnumerator;
            var iid = typeof(NativeMethods.IMMDeviceEnumerator).GUID;
            if (NativeMethods.CoCreateInstance(ref clsid, IntPtr.Zero, ClsCtxAll, ref iid, out var obj) == SOk &&
                obj is NativeMethods.IMMDeviceEnumerator enumerator)
            {
                return enumerator;
            }

            ReleaseCom(obj);
            return null;
        }
        catch (COMException)
        {
            return null;
        }
    }

    private static string? ReadDeviceId(NativeMethods.IMMDevice device) =>
        ConsumeCoTaskMemString(device.GetId(out var ptr), ptr);

    private static string? ConsumeCoTaskMemString(int hresult, IntPtr ptr)
    {
        try
        {
            return hresult == SOk && ptr != IntPtr.Zero
                ? Marshal.PtrToStringUni(ptr)
                : null;
        }
        finally
        {
            if (ptr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(ptr);
            }
        }
    }

    private static void ReleaseCom(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            _ = Marshal.FinalReleaseComObject(comObject);
        }
    }

    private static class NativeMethods
    {
        public static readonly Guid ClsidMmDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("ole32.dll", ExactSpelling = true)]
        public static extern int CoCreateInstance(
            ref Guid rclsid,
            IntPtr pUnkOuter,
            uint dwClsContext,
            ref Guid riid,
            [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);

        [ComImport]
        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDeviceEnumerator
        {
            [PreserveSig]
            int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);

            [PreserveSig]
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? ppEndpoint);

            [PreserveSig]
            int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice? ppDevice);

            [PreserveSig]
            int RegisterEndpointNotificationCallback(IntPtr pClient);

            [PreserveSig]
            int UnregisterEndpointNotificationCallback(IntPtr pClient);
        }

        [ComImport]
        [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDevice
        {
            [PreserveSig]
            int Activate(
                ref Guid iid,
                uint dwClsCtx,
                IntPtr pActivationParams,
                [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);

            [PreserveSig]
            int OpenPropertyStore(uint stgmAccess, out IntPtr ppProperties);

            [PreserveSig]
            int GetId(out IntPtr ppstrId);

            [PreserveSig]
            int GetState(out uint pdwState);
        }

        [ComImport]
        [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioSessionManager2
        {
            [PreserveSig]
            int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IntPtr sessionControl);

            [PreserveSig]
            int GetSimpleAudioVolume(IntPtr audioSessionGuid, uint streamFlags, out IntPtr audioVolume);

            [PreserveSig]
            int GetSessionEnumerator(out IAudioSessionEnumerator? sessionEnum);

            [PreserveSig]
            int RegisterSessionNotification(IntPtr sessionNotification);

            [PreserveSig]
            int UnregisterSessionNotification(IntPtr sessionNotification);

            [PreserveSig]
            int RegisterDuckNotification(
                [MarshalAs(UnmanagedType.LPWStr)] string sessionId,
                IntPtr duckNotification);

            [PreserveSig]
            int UnregisterDuckNotification(IntPtr duckNotification);
        }

        [ComImport]
        [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioSessionEnumerator
        {
            [PreserveSig]
            int GetCount(out int sessionCount);

            [PreserveSig]
            int GetSession(
                int sessionCount,
                [MarshalAs(UnmanagedType.IUnknown)] out object? session);
        }

        [ComImport]
        [Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioSessionControl2
        {
            [PreserveSig]
            int GetState(out int pRetVal);

            [PreserveSig]
            int GetDisplayName(out IntPtr pRetVal);

            [PreserveSig]
            int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);

            [PreserveSig]
            int GetIconPath(out IntPtr pRetVal);

            [PreserveSig]
            int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);

            [PreserveSig]
            int GetGroupingParam(out Guid pRetVal);

            [PreserveSig]
            int SetGroupingParam(ref Guid overrideId, ref Guid eventContext);

            [PreserveSig]
            int RegisterAudioSessionNotification(IntPtr newNotifications);

            [PreserveSig]
            int UnregisterAudioSessionNotification(IntPtr newNotifications);

            [PreserveSig]
            int GetSessionIdentifier(out IntPtr pRetVal);

            [PreserveSig]
            int GetSessionInstanceIdentifier(out IntPtr pRetVal);

            [PreserveSig]
            int GetProcessId(out uint pRetVal);

            [PreserveSig]
            int IsSystemSoundsSession();

            [PreserveSig]
            int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
        }

        [ComImport]
        [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface ISimpleAudioVolume
        {
            [PreserveSig]
            int SetMasterVolume(float fLevel, ref Guid eventContext);

            [PreserveSig]
            int GetMasterVolume(out float pfLevel);

            [PreserveSig]
            int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid eventContext);

            [PreserveSig]
            int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }
    }
}
