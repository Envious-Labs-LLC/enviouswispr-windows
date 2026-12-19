using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using EnviousWispr.Core.Meetings;

namespace EnviousWispr.Audio;

/// <summary>
/// Queries Windows Core Audio capture endpoints on a dedicated MTA thread to discover
/// third-party processes currently holding an active microphone capture session.
/// </summary>
public sealed class WindowsCaptureAudioSessionWatcher : ICaptureSessionSource, ICaptureSessionMuteProbe
{
    private const int SOk = 0;
    private const int DataFlowCapture = 1;
    private const int DeviceStateActive = 0x00000001;
    private const int AudioSessionStateActive = 1;
    private const uint ClsCtxAll = 0x17;
    private const float QuietSignalFloor = 0.0015f;

    public Task<IReadOnlyList<ActiveCaptureProcess>> GetActiveCaptureProcessesAsync(
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyList<ActiveCaptureProcess>>(cancellationToken);
        }

        return RunOnMtaAsync(EnumerateCaptureProcessesCore, cancellationToken);
    }

    public Task<bool?> TryReadProcessCaptureMuteAsync(
        int processId,
        CancellationToken cancellationToken = default)
    {
        if (processId <= 0)
        {
            return Task.FromResult<bool?>(null);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<bool?>(cancellationToken);
        }

        return RunOnMtaAsync(() => ReadProcessCaptureMuteCore(processId), cancellationToken);
    }

    private static IReadOnlyList<ActiveCaptureProcess> EnumerateCaptureProcessesCore()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var enumerator = CreateDeviceEnumerator();
        if (enumerator is null)
        {
            return [];
        }

        var results = new List<ActiveCaptureProcess>();
        var seenPids = new HashSet<int>();
        var currentProcessId = Environment.ProcessId;
        var processNameCache = new Dictionary<int, string>();

        NativeMethods.IMMDeviceCollection? collection = null;
        try
        {
            if (enumerator.EnumAudioEndpoints(DataFlowCapture, DeviceStateActive, out collection) != SOk ||
                collection is null)
            {
                return [];
            }

            if (collection.GetCount(out var deviceCount) != SOk || deviceCount == 0)
            {
                return [];
            }

            for (uint deviceIndex = 0; deviceIndex < deviceCount; deviceIndex++)
            {
                NativeMethods.IMMDevice? device = null;
                NativeMethods.IAudioSessionManager2? manager = null;
                NativeMethods.IAudioSessionEnumerator? sessionEnum = null;
                object? managerObj = null;
                try
                {
                    if (collection.Item(deviceIndex, out device) != SOk || device is null)
                    {
                        continue;
                    }

                    var endpointHasAudio = ReadEndpointHasSignal(device);

                    var managerIid = typeof(NativeMethods.IAudioSessionManager2).GUID;
                    if (device.Activate(ref managerIid, ClsCtxAll, IntPtr.Zero, out managerObj) != SOk ||
                        managerObj is not NativeMethods.IAudioSessionManager2 resolvedManager)
                    {
                        continue;
                    }

                    manager = resolvedManager;
                    if (manager.GetSessionEnumerator(out sessionEnum) != SOk || sessionEnum is null)
                    {
                        continue;
                    }

                    if (sessionEnum.GetCount(out var sessionCount) != SOk || sessionCount <= 0)
                    {
                        continue;
                    }

                    for (var sessionIndex = 0; sessionIndex < sessionCount; sessionIndex++)
                    {
                        object? sessionObj = null;
                        try
                        {
                            if (sessionEnum.GetSession(sessionIndex, out sessionObj) != SOk || sessionObj is null)
                            {
                                continue;
                            }

                            if (sessionObj is not NativeMethods.IAudioSessionControl2 control2)
                            {
                                continue;
                            }

                            if (control2.GetState(out var state) != SOk || state != AudioSessionStateActive)
                            {
                                continue;
                            }

                            if (control2.IsSystemSoundsSession() == SOk)
                            {
                                continue;
                            }

                            if (control2.GetProcessId(out var rawPid) != SOk ||
                                rawPid == 0 ||
                                rawPid == (uint)currentProcessId)
                            {
                                continue;
                            }

                            var pid = unchecked((int)rawPid);
                            if (pid <= 0 || !seenPids.Add(pid))
                            {
                                continue;
                            }

                            var processName = ResolveProcessName(pid, processNameCache);
                            if (string.IsNullOrEmpty(processName))
                            {
                                continue;
                            }

                            var sessionHasAudio = ReadSessionHasSignal(sessionObj, endpointHasAudio);
                            results.Add(new ActiveCaptureProcess(pid, processName, sessionHasAudio));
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
                finally
                {
                    ReleaseCom(sessionEnum);
                    if (!ReferenceEquals(manager, managerObj))
                    {
                        ReleaseCom(manager);
                    }

                    ReleaseCom(managerObj);
                    ReleaseCom(device);
                }
            }
        }
        catch (COMException)
        {
        }
        finally
        {
            ReleaseCom(collection);
            ReleaseCom(enumerator);
        }

        return results;
    }

    private static bool? ReadProcessCaptureMuteCore(int targetProcessId)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var enumerator = CreateDeviceEnumerator();
        if (enumerator is null)
        {
            return null;
        }

        NativeMethods.IMMDeviceCollection? collection = null;
        try
        {
            if (enumerator.EnumAudioEndpoints(DataFlowCapture, DeviceStateActive, out collection) != SOk ||
                collection is null ||
                collection.GetCount(out var deviceCount) != SOk)
            {
                return null;
            }

            for (uint deviceIndex = 0; deviceIndex < deviceCount; deviceIndex++)
            {
                NativeMethods.IMMDevice? device = null;
                NativeMethods.IAudioSessionManager2? manager = null;
                NativeMethods.IAudioSessionEnumerator? sessionEnum = null;
                object? managerObj = null;
                try
                {
                    if (collection.Item(deviceIndex, out device) != SOk || device is null)
                    {
                        continue;
                    }

                    var managerIid = typeof(NativeMethods.IAudioSessionManager2).GUID;
                    if (device.Activate(ref managerIid, ClsCtxAll, IntPtr.Zero, out managerObj) != SOk ||
                        managerObj is not NativeMethods.IAudioSessionManager2 resolvedManager)
                    {
                        continue;
                    }

                    manager = resolvedManager;
                    if (manager.GetSessionEnumerator(out sessionEnum) != SOk ||
                        sessionEnum is null ||
                        sessionEnum.GetCount(out var sessionCount) != SOk)
                    {
                        continue;
                    }

                    for (var sessionIndex = 0; sessionIndex < sessionCount; sessionIndex++)
                    {
                        object? sessionObj = null;
                        try
                        {
                            if (sessionEnum.GetSession(sessionIndex, out sessionObj) != SOk ||
                                sessionObj is not NativeMethods.IAudioSessionControl2 control2)
                            {
                                continue;
                            }

                            if (control2.GetState(out var state) != SOk ||
                                state != AudioSessionStateActive ||
                                control2.GetProcessId(out var rawPid) != SOk ||
                                unchecked((int)rawPid) != targetProcessId)
                            {
                                continue;
                            }

                            if (sessionObj is NativeMethods.ISimpleAudioVolume volume &&
                                volume.GetMute(out var isMuted) == SOk &&
                                isMuted)
                            {
                                return true;
                            }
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
                finally
                {
                    ReleaseCom(sessionEnum);
                    if (!ReferenceEquals(manager, managerObj))
                    {
                        ReleaseCom(manager);
                    }

                    ReleaseCom(managerObj);
                    ReleaseCom(device);
                }
            }
        }
        catch (COMException)
        {
        }
        finally
        {
            ReleaseCom(collection);
            ReleaseCom(enumerator);
        }

        return null;
    }

    private static bool ReadEndpointHasSignal(NativeMethods.IMMDevice device)
    {
        object? meterObj = null;
        try
        {
            var meterIid = typeof(NativeMethods.IAudioMeterInformation).GUID;
            if (device.Activate(ref meterIid, ClsCtxAll, IntPtr.Zero, out meterObj) == SOk &&
                meterObj is NativeMethods.IAudioMeterInformation meter &&
                meter.GetPeakValue(out var peak) == SOk)
            {
                return peak > QuietSignalFloor;
            }
        }
        catch (COMException)
        {
        }
        finally
        {
            ReleaseCom(meterObj);
        }

        return true;
    }

    private static bool ReadSessionHasSignal(object sessionObj, bool fallbackSignal)
    {
        try
        {
            if (sessionObj is NativeMethods.IAudioMeterInformation meter &&
                meter.GetPeakValue(out var peak) == SOk)
            {
                return peak > QuietSignalFloor || fallbackSignal;
            }
        }
        catch (COMException)
        {
        }

        return fallbackSignal;
    }

    private static string ResolveProcessName(int processId, Dictionary<int, string> cache)
    {
        if (cache.TryGetValue(processId, out var existing))
        {
            return existing;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            var name = process.ProcessName ?? string.Empty;
            cache[processId] = name;
            return name;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            cache[processId] = string.Empty;
            return string.Empty;
        }
    }

    private static Task<T> RunOnMtaAsync<T>(Func<T> work, CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(cancellationToken);
                return;
            }

            try
            {
                tcs.TrySetResult(work());
            }
            catch (OperationCanceledException canceled)
            {
                tcs.TrySetCanceled(canceled.CancellationToken);
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "EnviousWispr-CaptureSessionWatcher",
        };
        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(ApartmentState.MTA);
        }

        thread.Start();
        return tcs.Task;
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
            int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection? ppDevices);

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
        [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDeviceCollection
        {
            [PreserveSig]
            int GetCount(out uint pcDevices);

            [PreserveSig]
            int Item(uint nDevice, out IMMDevice? ppDevice);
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
        [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioMeterInformation
        {
            [PreserveSig]
            int GetPeakValue(out float pfPeak);

            [PreserveSig]
            int GetMeteringChannelCount(out uint pnChannels);

            [PreserveSig]
            int GetChannelsPeakValues(uint u32ChannelCount, [Out] float[] afPeakValues);

            [PreserveSig]
            int QueryHardwareSupport(out uint pdwHardwareSupportMask);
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
