using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.Services.Diagnostics;

/// <summary>
/// Reads what a graphics card holds right now (#549). The card is found the way the speech library
/// finds it and matched by Windows' identifier for it (its LUID), so it is never just "the first one".
/// The usage figures are Windows' own counters, the ones Task Manager shows: reading them puts nothing
/// on the card.
/// </summary>
/// <remarks>
/// NOTHING WAITS LONG FOR IT. A reading runs off the caller's thread and gives up after
/// <see cref="DefaultTimeout"/>, the wait for one already running included; while one is stuck no other
/// is started. Every way of not knowing answers null.
/// </remarks>
public sealed class GraphicsMemoryReader : IGraphicsMemoryReader
{
    /// <summary>
    /// "total=24564,used=23000,own=0,spilled=600,polish=900" in MiB, for tests and pictures of a full card:
    /// what speech and the AI polish server hold in the PC's memory.
    /// </summary>
    public const string UatReadingEnvVar = "ENVIOUSWISPR_UAT_GRAPHICS_MEMORY";

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(2);

    private readonly Func<GraphicsCardChoice, IReadOnlyCollection<int>, int?, int?, GraphicsMemoryReading?> _read;
    private readonly TimeSpan _timeout;
    private readonly Lock _gate = new();
    private Task<GraphicsMemoryReading?>? _inFlight;

    private static readonly GraphicsCardReadings Windows = new(GraphicsCard.Find, GraphicsMemoryCounters.Read);

    public GraphicsMemoryReader()
        : this(Windows.Read, DefaultTimeout)
    {
    }

    internal GraphicsMemoryReader(
        Func<GraphicsCardChoice, IReadOnlyCollection<int>, int?, int?, GraphicsMemoryReading?> read,
        TimeSpan timeout)
    {
        _read = read;
        _timeout = timeout;
    }

    public async Task<GraphicsMemoryReading?> ReadAsync(
        GraphicsCardChoice card,
        IReadOnlyCollection<int> ownProcessIds,
        int? speechProcessId,
        int? polishProcessId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ownProcessIds);
        if (TryParseUatReading(Environment.GetEnvironmentVariable(UatReadingEnvVar), out var pretend))
        {
            return pretend;
        }

        var pids = ownProcessIds.ToArray();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_timeout);
        try
        {
            Task<GraphicsMemoryReading?>? mine;
            while ((mine = TryStart(card, pids, speechProcessId, polishProcessId, out var running)) is null)
            {
                // The one before may be about another card or other processes, so it is waited out.
                await Task.WhenAny(running!).WaitAsync(limit.Token).ConfigureAwait(false);
            }

            return await mine.WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            !cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    // One at a time: a driver that stopped answering must not collect a thread per take.
    private Task<GraphicsMemoryReading?>? TryStart(
        GraphicsCardChoice card,
        int[] pids,
        int? speechProcessId,
        int? polishProcessId,
        out Task<GraphicsMemoryReading?>? running)
    {
        lock (_gate)
        {
            running = _inFlight;
            return running is { IsCompleted: false }
                ? null
                : _inFlight = Task.Run(
                    () => _read(card, pids, speechProcessId, polishProcessId), CancellationToken.None);
        }
    }

    internal static bool TryParseUatReading(string? raw, out GraphicsMemoryReading? reading)
    {
        reading = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var values = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var segment in raw.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = segment.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 &&
                long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mib))
            {
                values[parts[0]] = mib * 1024 * 1024;
            }
        }

        if (!values.TryGetValue("total", out var total))
        {
            return false;
        }

        reading = new GraphicsMemoryReading(
            total,
            values.GetValueOrDefault("used"),
            values.GetValueOrDefault("own"),
            values.GetValueOrDefault("spilled"),
            values.TryGetValue("polish", out var polish) ? polish : null);
        return true;
    }
}

/// <summary>
/// A card is looked for once and kept while Windows' counters still know its identifier: a driver
/// update or restart gives it a new one. Finding nothing is not kept either.
/// </summary>
internal sealed class GraphicsCardReadings(
    Func<GraphicsCardChoice, GraphicsCard?> find,
    Func<GraphicsCard, IReadOnlyCollection<int>, int?, int?, GraphicsMemoryReading?> count)
{
    private readonly ConcurrentDictionary<GraphicsCardChoice, GraphicsCard> _found = new();

    public GraphicsMemoryReading? Read(
        GraphicsCardChoice choice,
        IReadOnlyCollection<int> ownProcessIds,
        int? speechProcessId,
        int? polishProcessId)
    {
        if (!_found.TryGetValue(choice, out var card))
        {
            if (find(choice) is not { } found)
            {
                return null;
            }

            card = _found[choice] = found;
        }

        var reading = count(card, ownProcessIds, speechProcessId, polishProcessId);
        if (reading is null)
        {
            _found.TryRemove(choice, out _);
        }

        return reading;
    }
}

/// <summary>A card with memory of its own: Windows' identifier for it, and its size.</summary>
internal sealed record GraphicsCard(uint LuidLow, uint LuidHigh, long TotalBytes)
{
    private const uint VkStructureTypeApplicationInfo = 0;
    private const uint VkStructureTypeInstanceCreateInfo = 1;
    private const uint VkStructureTypePhysicalDeviceIdProperties = 1_000_071_004;
    private const uint VkStructureTypePhysicalDeviceProperties2 = 1_000_059_001;
    private const uint VkApiVersion11 = (1u << 22) | (1u << 12);
    private const uint IntegratedGpu = 1;
    private const uint DiscreteGpu = 2;
    private const uint DeviceLocalBit = 0x1;

    // VkPhysicalDeviceProperties2: sType, pNext, then properties, whose deviceType is its fifth word.
    private const int DeviceTypeOffset = 16 + 16;

    // VkPhysicalDeviceIDProperties: sType, pNext, deviceUUID[16], driverUUID[16], deviceLUID[8], nodeMask, valid.
    private const int LuidOffset = 48;
    private const int LuidValidOffset = 60;
    private const int Properties2Bytes = 1024;
    private const int IdPropertiesBytes = 64;
    private const int MemoryPropertiesBytes = 520;
    private const int HeapCountOffset = 260;
    private const int HeapsOffset = 264;
    private const int HeapStride = 16;

    public static GraphicsCard? Find(GraphicsCardChoice choice) =>
        choice == GraphicsCardChoice.Cuda ? FindCuda() : FindVulkan((kinds, _) => Choose(kinds));

    /// <summary>Which of the listed devices the library opens, by their kinds in the order Vulkan gives them.</summary>
    /// <remarks>Graphics built into the processor shares the PC's memory, so it has none of its own to read.</remarks>
    internal static int? Choose(IReadOnlyList<uint> deviceTypes)
    {
        for (var index = 0; index < deviceTypes.Count; index++)
        {
            if (deviceTypes[index] == DiscreteGpu)
            {
                return index;
            }
        }

        return null;
    }

    private static GraphicsCard? FindVulkan(Func<uint[], (uint Low, uint High)?[], int?> pick)
    {
        if (!NativeLibrary.TryLoad("vulkan-1.dll", out var library))
        {
            return null;
        }

        var instance = IntPtr.Zero;
        VkDestroyInstance? destroy = null;
        var application = Marshal.AllocHGlobal(Marshal.SizeOf<VkApplicationInfo>());
        var properties = Marshal.AllocHGlobal(Properties2Bytes);
        var identity = Marshal.AllocHGlobal(IdPropertiesBytes);
        try
        {
            var create = Function<VkCreateInstance>(library, "vkCreateInstance");
            destroy = Function<VkDestroyInstance>(library, "vkDestroyInstance");
            var enumerate = Function<VkEnumeratePhysicalDevices>(library, "vkEnumeratePhysicalDevices");
            var getProperties = Function<VkGetPhysicalDeviceProperties2>(library, "vkGetPhysicalDeviceProperties2");
            var getMemory = Function<VkGetPhysicalDeviceMemoryProperties>(library, "vkGetPhysicalDeviceMemoryProperties");

            Marshal.StructureToPtr(
                new VkApplicationInfo { SType = VkStructureTypeApplicationInfo, ApiVersion = VkApiVersion11 },
                application,
                fDeleteOld: false);
            var createInfo = new VkInstanceCreateInfo
            {
                SType = VkStructureTypeInstanceCreateInfo,
                PApplicationInfo = application,
            };
            if (create(in createInfo, IntPtr.Zero, out instance) != 0 || instance == IntPtr.Zero)
            {
                return null;
            }

            uint count = 0;
            if (enumerate(instance, ref count, null) != 0 || count == 0)
            {
                return null;
            }

            var devices = new nint[Math.Min(count, 16u)];
            count = (uint)devices.Length;
            var result = enumerate(instance, ref count, devices);
            if (result != 0 && result != 5) // VK_SUCCESS or VK_INCOMPLETE
            {
                return null;
            }

            var listed = VisibleDevices(devices.Take((int)count).ToArray());
            var types = new uint[listed.Length];
            var luids = new (uint Low, uint High)?[listed.Length];
            for (var index = 0; index < listed.Length; index++)
            {
                Clear(properties, Properties2Bytes);
                Clear(identity, IdPropertiesBytes);
                Marshal.WriteInt32(identity, unchecked((int)VkStructureTypePhysicalDeviceIdProperties));
                Marshal.WriteInt32(properties, unchecked((int)VkStructureTypePhysicalDeviceProperties2));
                Marshal.WriteIntPtr(properties, IntPtr.Size, identity);
                getProperties(listed[index], properties);
                types[index] = unchecked((uint)Marshal.ReadInt32(properties, DeviceTypeOffset));
                if (Marshal.ReadInt32(identity, LuidValidOffset) != 0)
                {
                    luids[index] = (
                        unchecked((uint)Marshal.ReadInt32(identity, LuidOffset)),
                        unchecked((uint)Marshal.ReadInt32(identity, LuidOffset + 4)));
                }
            }

            if (pick(types, luids) is not { } chosen || luids[chosen] is not { } luid)
            {
                return null;
            }

            var memory = new byte[MemoryPropertiesBytes];
            getMemory(listed[chosen], memory);
            ulong total = 0;
            var heaps = Math.Min(BitConverter.ToUInt32(memory, HeapCountOffset), 16u);
            for (var heap = 0; heap < heaps; heap++)
            {
                var offset = HeapsOffset + (heap * HeapStride);
                if ((BitConverter.ToUInt32(memory, offset + 8) & DeviceLocalBit) != 0)
                {
                    total = Math.Max(total, BitConverter.ToUInt64(memory, offset));
                }
            }

            return total == 0 ? null : new GraphicsCard(luid.Low, luid.High, checked((long)total));
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or ArgumentException or OverflowException)
        {
            return null;
        }
        finally
        {
            if (instance != IntPtr.Zero)
            {
                destroy?.Invoke(instance, IntPtr.Zero);
            }

            Marshal.FreeHGlobal(application);
            Marshal.FreeHGlobal(properties);
            Marshal.FreeHGlobal(identity);
            NativeLibrary.Free(library);
        }
    }

    // ggml takes the devices this names, in its order, when it is set.
    private static nint[] VisibleDevices(nint[] devices)
    {
        var listed = Environment.GetEnvironmentVariable("GGML_VK_VISIBLE_DEVICES");
        if (string.IsNullOrWhiteSpace(listed))
        {
            return devices;
        }

        return listed.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(value => int.TryParse(value, out var index) && index >= 0 && index < devices.Length ? index : -1)
            .Where(index => index >= 0)
            .Select(index => devices[index])
            .ToArray();
    }

    private static GraphicsCard? FindCuda()
    {
        if (!NativeLibrary.TryLoad("nvcuda.dll", out var library))
        {
            return null;
        }

        try
        {
            var initialize = Function<CudaInitialize>(library, "cuInit");
            var getDevice = Function<CudaDeviceGet>(library, "cuDeviceGet");
            var getLuid = Function<CudaDeviceGetLuid>(library, "cuDeviceGetLuid");
            var getTotal = Function<CudaDeviceTotalMem>(library, "cuDeviceTotalMem_v2");
            var luid = new byte[8];
            if (initialize(0) != 0 ||
                getDevice(out var device, 0) != 0 ||
                getLuid(luid, out _, device) != 0 ||
                getTotal(out var total, device) != 0 ||
                total == 0)
            {
                return null;
            }

            // CUDA's size includes memory the driver keeps for itself, which no program gets (426 MiB of
            // 24564 on the card this was measured on, #549). Vulkan's heap for the same card leaves it out.
            (uint Low, uint High) same = (BitConverter.ToUInt32(luid, 0), BitConverter.ToUInt32(luid, 4));
            return FindVulkan((_, luids) => Array.IndexOf(luids, same) is var at && at >= 0 ? at : null) ??
                new GraphicsCard(same.Low, same.High, checked((long)total));
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or ArgumentException or OverflowException)
        {
            return null;
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }

    private static T Function<T>(nint library, string name)
        where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));

    private static void Clear(nint buffer, int bytes) => Marshal.Copy(new byte[bytes], 0, buffer, bytes);

    [StructLayout(LayoutKind.Sequential)]
    private struct VkApplicationInfo
    {
        public uint SType;
        public nint PNext;
        public nint PApplicationName;
        public uint ApplicationVersion;
        public nint PEngineName;
        public uint EngineVersion;
        public uint ApiVersion;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VkInstanceCreateInfo
    {
        public uint SType;
        public nint PNext;
        public uint Flags;
        public nint PApplicationInfo;
        public uint EnabledLayerCount;
        public nint PpEnabledLayerNames;
        public uint EnabledExtensionCount;
        public nint PpEnabledExtensionNames;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int VkCreateInstance(in VkInstanceCreateInfo createInfo, nint allocator, out nint instance);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void VkDestroyInstance(nint instance, nint allocator);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int VkEnumeratePhysicalDevices(nint instance, ref uint count, [Out] nint[]? devices);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void VkGetPhysicalDeviceProperties2(nint device, nint properties);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void VkGetPhysicalDeviceMemoryProperties(nint device, [Out] byte[] memory);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int CudaInitialize(uint flags);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int CudaDeviceGet(out int device, int ordinal);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int CudaDeviceGetLuid([Out] byte[] luid, out uint nodeMask, int device);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int CudaDeviceTotalMem(out nuint bytes, int device);
}

/// <summary>Windows' performance counters for graphics memory, under their English names on any system.</summary>
internal static class GraphicsMemoryCounters
{
    private const uint FormatLarge = 0x00000400;
    private const uint MoreData = 0x800007D2;

    public static GraphicsMemoryReading? Read(
        GraphicsCard card,
        IReadOnlyCollection<int> ownProcessIds,
        int? speechProcessId,
        int? polishProcessId)
    {
        var luid = string.Create(
            CultureInfo.InvariantCulture, $"luid_0x{card.LuidHigh:X8}_0x{card.LuidLow:X8}_phys_*");
        if (PdhOpenQueryW(null, IntPtr.Zero, out var query) != 0)
        {
            return null;
        }

        try
        {
            if (!TryAdd(query, $@"\GPU Adapter Memory({luid})\Dedicated Usage", out var adapter))
            {
                return null;
            }

            var processes = new List<nint>();
            foreach (var id in ownProcessIds.Distinct())
            {
                // A process that holds nothing on the card has no counter; that is zero, not unknown.
                if (TryAdd(
                        query,
                        string.Create(CultureInfo.InvariantCulture, $@"\GPU Process Memory(pid_{id}_{luid})\Dedicated Usage"),
                        out var counter))
                {
                    processes.Add(counter);
                }
            }

            // What a process holds of this card's work in the PC's memory: a model that spilled.
            nint? Watch(int? processId) => processId is { } id && TryAdd(
                query,
                string.Create(CultureInfo.InvariantCulture, $@"\GPU Process Memory(pid_{id}_{luid})\Shared Usage"),
                out var counter)
                ? counter
                : null;

            var speech = Watch(speechProcessId);
            var polish = Watch(polishProcessId);

            if (PdhCollectQueryData(query) != 0 || Sum(adapter) is not { } used)
            {
                return null;
            }

            var own = processes.Sum(counter => Sum(counter) ?? 0);
            return new GraphicsMemoryReading(
                card.TotalBytes,
                used,
                own,
                speech is { } speechShared ? Sum(speechShared) : null,
                polish is { } polishShared ? Sum(polishShared) : null);
        }
        finally
        {
            _ = PdhCloseQuery(query);
        }
    }

    private static bool TryAdd(nint query, string path, out nint counter) =>
        PdhAddEnglishCounterW(query, path, IntPtr.Zero, out counter) == 0;

    /// <summary>The total over every instance the path matched, or null when it matched none.</summary>
    private static long? Sum(nint counter)
    {
        uint size = 0;
        if (PdhGetFormattedCounterArrayW(counter, FormatLarge, ref size, out _, IntPtr.Zero) != MoreData || size == 0)
        {
            return null;
        }

        var buffer = Marshal.AllocHGlobal(checked((int)size));
        try
        {
            if (PdhGetFormattedCounterArrayW(counter, FormatLarge, ref size, out var count, buffer) != 0 || count == 0)
            {
                return null;
            }

            // PDH_FMT_COUNTERVALUE_ITEM_W on a 64-bit process: a name pointer, a status, then the value.
            const int ItemBytes = 24;
            long total = 0;
            for (var item = 0; item < count; item++)
            {
                var offset = item * ItemBytes;
                if (Marshal.ReadInt32(buffer, offset + 8) is 0 or 1) // valid or new data
                {
                    total += Marshal.ReadInt64(buffer, offset + 16);
                }
            }

            return total;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? dataSource, nint userData, out nint query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(nint query, string path, nint userData, out nint counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(nint query);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterArrayW(
        nint counter,
        uint format,
        ref uint bufferSize,
        out uint itemCount,
        nint itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(nint query);
}
