using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Aiursoft.StatHub.SDK.Models;
using Microsoft.Extensions.Logging;

namespace Aiursoft.StatHub.Client.Services;

public sealed class NvidiaGpuReader(ILogger<NvidiaGpuReader> logger) : IDisposable
{
    public const ulong NvmlValueNotAvailable = ulong.MaxValue;

    private const int NvmlSuccess = 0;
    private const int NvmlErrorUninitialized = 1;
    private const int NvmlErrorNotSupported = 3;
    private const int NvmlErrorAlreadyInitialized = 5;
    private const int NvmlErrorInsufficientSize = 7;
    private const int NvmlErrorGpuIsLost = 15;
    private const int NvmlErrorResetRequired = 17;
    private const int NvmlErrorFunctionNotFound = 23;
    private const int NvmlDeviceNameBufferSize = 96;

    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(5);
    private static readonly string[] NvmlLibraryNames = ["libnvidia-ml.so.1", "libnvidia-ml.so"];

    private readonly Lock _sync = new();
    private NvmlBindings? _nvml;
    private DateTime _nextRetryUtc = DateTime.MinValue;
    private bool _loggedUnavailable;
    private bool _disposed;
    private readonly Dictionary<uint, string> _deviceNameCache = new();

    public readonly record struct GpuDeviceSample(
        int Index,
        double Utilization,
        long? MemoryUsed,
        long? MemoryTotal,
        string? Name,
        bool IsUnifiedMemory);

    public readonly record struct GpuProcessMemory(uint Pid, ulong UsedGpuMemory);

    [StructLayout(LayoutKind.Sequential)]
    public struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NvmlMemoryV1
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NvmlMemoryV2
    {
        public uint Version;
        public ulong Total;
        public ulong Reserved;
        public ulong Free;
        public ulong Used;

        public static NvmlMemoryV2 Create() => new()
        {
            Version = (uint)Marshal.SizeOf<NvmlMemoryV2>() | (2u << 24)
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NvmlProcessInfoV1
    {
        public uint Pid;
        public ulong UsedGpuMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NvmlProcessInfoV2
    {
        public uint Pid;
        public ulong UsedGpuMemory;
        public uint GpuInstanceId;
        public uint ComputeInstanceId;
    }

    public DstatResult Capture(DstatResult sample)
    {
        try
        {
            sample.Gpu = ReadBusiestGpu();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to read NVIDIA GPU metrics.");
        }

        return sample;
    }

    public GpuInfo? ReadBusiestGpu()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return null;
            }

            if (_nvml == null)
            {
                if (DateTime.UtcNow < _nextRetryUtc)
                {
                    return null;
                }

                if (!TryInitializeNvmlLocked())
                {
                    _nextRetryUtc = DateTime.UtcNow + RetryInterval;
                    return null;
                }
            }

            var nvml = _nvml!;
            var countResult = nvml.DeviceGetCount(out var deviceCount);
            if (countResult != NvmlSuccess)
            {
                if (IsFatalNvmlError(countResult))
                {
                    ShutdownNvmlLocked();
                    _nextRetryUtc = DateTime.UtcNow + RetryInterval;
                }

                return null;
            }

            if (deviceCount == 0)
            {
                _deviceNameCache.Clear();
                return null;
            }

            if (_deviceNameCache.Count > deviceCount)
            {
                _deviceNameCache.Clear();
            }

            (long TotalBytes, long AvailableBytes)? hostMemInfo = null;
            var hostMemInfoLoaded = false;
            var samples = new List<GpuDeviceSample>((int)Math.Min(deviceCount, 64));

            for (uint i = 0; i < deviceCount; i++)
            {
                var handleResult = nvml.DeviceGetHandleByIndex(i, out var device);
                if (handleResult != NvmlSuccess)
                {
                    if (IsFatalNvmlError(handleResult))
                    {
                        ShutdownNvmlLocked();
                        _nextRetryUtc = DateTime.UtcNow + RetryInterval;
                        return null;
                    }

                    continue;
                }

                var utilResult = nvml.DeviceGetUtilizationRates(device, out var util);
                if (utilResult != NvmlSuccess)
                {
                    if (IsFatalNvmlError(utilResult))
                    {
                        ShutdownNvmlLocked();
                        _nextRetryUtc = DateTime.UtcNow + RetryInterval;
                        return null;
                    }

                    continue;
                }

                if (util.Gpu > 100)
                {
                    continue;
                }

                var name = GetOrReadDeviceNameLocked(nvml, i, device);
                var (memUsed, memTotal, isUnified) = ReadDeviceMemory(nvml, device, ref hostMemInfo, ref hostMemInfoLoaded);

                samples.Add(new GpuDeviceSample(
                    Index: (int)i,
                    Utilization: util.Gpu,
                    MemoryUsed: memUsed,
                    MemoryTotal: memTotal,
                    Name: name,
                    IsUnifiedMemory: isUnified));
            }

            return SelectBusiestGpu(samples, (int)deviceCount);
        }
    }

    public static GpuInfo? SelectBusiestGpu(IReadOnlyList<GpuDeviceSample> samples, int? totalGpuCount = null)
    {
        GpuDeviceSample? best = null;
        double bestMemRate = -1;
        long bestMemUsed = -1;

        foreach (var candidate in samples)
        {
            if (!double.IsFinite(candidate.Utilization) || candidate.Utilization is < 0 or > 100)
            {
                continue;
            }

            var candidateMemUsed = candidate.MemoryUsed is >= 0 ? candidate.MemoryUsed : null;
            var candidateMemTotal = candidate.MemoryTotal is > 0 ? candidate.MemoryTotal : null;
            if (candidateMemUsed.HasValue && candidateMemTotal.HasValue && candidateMemUsed.Value > candidateMemTotal.Value)
            {
                candidateMemUsed = null;
                candidateMemTotal = null;
            }

            var memRate = candidateMemUsed.HasValue && candidateMemTotal.HasValue
                ? candidateMemUsed.Value * 100.0 / candidateMemTotal.Value
                : -1;
            var memUsed = candidateMemUsed ?? -1;

            var normalized = candidate with
            {
                MemoryUsed = candidateMemUsed,
                MemoryTotal = candidateMemTotal
            };

            if (best is null || IsBusierThan(normalized, memRate, memUsed, best.Value, bestMemRate, bestMemUsed))
            {
                best = normalized;
                bestMemRate = memRate;
                bestMemUsed = memUsed;
            }
        }

        if (best is null)
        {
            return null;
        }

        var count = Math.Max(totalGpuCount ?? samples.Count, 1);
        var winner = best.Value;
        var gpu = new GpuInfo(
            Utilization: winner.Utilization,
            MemoryUsed: winner.MemoryUsed,
            MemoryTotal: winner.MemoryTotal,
            Name: string.IsNullOrWhiteSpace(winner.Name) ? null : winner.Name.Trim(),
            Count: count,
            IsUnifiedMemory: winner.IsUnifiedMemory);

        return gpu.IsValid ? gpu : null;
    }

    /// <summary>
    /// Computes unified-memory (e.g. NVIDIA GB10 / Grace Blackwell) GPU memory usage and dynamic total
    /// following nvtop's semantics: deduplicate per-process GPU memory by PID, cap at host (MemTotal - MemAvailable),
    /// and report dynamic total as used + MemAvailable.
    /// </summary>
    public static (long? UsedBytes, long? TotalBytes) ComputeUnifiedMemory(
        IReadOnlyList<GpuProcessMemory> processes,
        bool allQueriesSucceeded,
        long? hostMemTotalBytes,
        long? hostMemAvailableBytes)
    {
        if (!allQueriesSucceeded)
        {
            return (null, null);
        }

        var validByPid = new Dictionary<uint, ulong>();
        var sawUnavailable = false;

        foreach (var proc in processes)
        {
            if (proc.UsedGpuMemory == NvmlValueNotAvailable)
            {
                sawUnavailable = true;
                continue;
            }

            if (validByPid.TryGetValue(proc.Pid, out var existing))
            {
                if (proc.UsedGpuMemory > existing)
                {
                    validByPid[proc.Pid] = proc.UsedGpuMemory;
                }
            }
            else
            {
                validByPid[proc.Pid] = proc.UsedGpuMemory;
            }
        }

        if (validByPid.Count == 0 && sawUnavailable)
        {
            return (null, null);
        }

        ulong sum = 0;
        foreach (var mem in validByPid.Values)
        {
            sum = ulong.MaxValue - sum < mem ? ulong.MaxValue : sum + mem;
        }

        var usedBytes = sum > long.MaxValue ? long.MaxValue : (long)sum;

        if (hostMemTotalBytes is not > 0 || hostMemAvailableBytes is not >= 0)
        {
            return (usedBytes, null);
        }

        var hostUsedCap = hostMemTotalBytes.Value > hostMemAvailableBytes.Value
            ? hostMemTotalBytes.Value - hostMemAvailableBytes.Value
            : 0L;
        var cappedUsed = Math.Min(usedBytes, hostUsedCap);

        var dynamicTotal = long.MaxValue - cappedUsed < hostMemAvailableBytes.Value
            ? long.MaxValue
            : cappedUsed + hostMemAvailableBytes.Value;

        if (dynamicTotal <= 0)
        {
            dynamicTotal = hostMemTotalBytes.Value;
        }

        return (cappedUsed, dynamicTotal);
    }

    public static (long TotalBytes, long AvailableBytes)? ParseProcMemInfo(string text)
    {
        long? totalKiB = null;
        long? availableKiB = null;

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
            {
                totalKiB = ParseMemInfoKiB(line.AsSpan("MemTotal:".Length));
            }
            else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
            {
                availableKiB = ParseMemInfoKiB(line.AsSpan("MemAvailable:".Length));
            }

            if (totalKiB.HasValue && availableKiB.HasValue)
            {
                break;
            }
        }

        if (totalKiB is not > 0 || availableKiB is not >= 0)
        {
            return null;
        }

        return (totalKiB.Value * 1024L, availableKiB.Value * 1024L);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ShutdownNvmlLocked();
        }
    }

    private static bool IsBusierThan(
        GpuDeviceSample candidate,
        double candidateMemRate,
        long candidateMemUsed,
        GpuDeviceSample current,
        double currentMemRate,
        long currentMemUsed)
    {
        if (Math.Abs(candidate.Utilization - current.Utilization) > 1e-9)
        {
            return candidate.Utilization > current.Utilization;
        }

        if (Math.Abs(candidateMemRate - currentMemRate) > 1e-9)
        {
            return candidateMemRate > currentMemRate;
        }

        if (candidateMemUsed != currentMemUsed)
        {
            return candidateMemUsed > currentMemUsed;
        }

        return candidate.Index < current.Index;
    }

    private static long? ParseMemInfoKiB(ReadOnlySpan<char> valueSpan)
    {
        var trimmed = valueSpan.Trim();
        var spaceIndex = trimmed.IndexOfAny(' ', '\t');
        var numberSpan = spaceIndex >= 0 ? trimmed[..spaceIndex] : trimmed;
        return long.TryParse(numberSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 0
            ? value
            : null;
    }

    private static (long TotalBytes, long AvailableBytes)? ReadProcMemInfo()
    {
        try
        {
            return ParseProcMemInfo(File.ReadAllText("/proc/meminfo"));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static (long? Used, long? Total, bool IsUnifiedMemory) ReadDeviceMemory(
        NvmlBindings nvml,
        nint device,
        ref (long TotalBytes, long AvailableBytes)? hostMemInfo,
        ref bool hostMemInfoLoaded)
    {
        if (nvml.DeviceGetMemoryInfoV2 != null)
        {
            var memV2 = NvmlMemoryV2.Create();
            var res = nvml.DeviceGetMemoryInfoV2(device, ref memV2);
            if (res == NvmlSuccess)
            {
                if (memV2.Total > 0)
                {
                    return (ToNullableBytes(memV2.Used), ToNullableBytes(memV2.Total), false);
                }
            }
            else if (res != NvmlErrorNotSupported)
            {
                if (nvml.DeviceGetMemoryInfoV1 == null)
                {
                    return (null, null, false);
                }

                var fallback = ReadDeviceMemoryV1(nvml, device);
                if (!fallback.IsSharedWithHost)
                {
                    return (fallback.Used, fallback.Total, false);
                }
            }
        }
        else if (nvml.DeviceGetMemoryInfoV1 != null)
        {
            var v1 = ReadDeviceMemoryV1(nvml, device);
            if (!v1.IsSharedWithHost)
            {
                return (v1.Used, v1.Total, false);
            }
        }
        else
        {
            return (null, null, false);
        }

        // Unified memory / UMA device (e.g. NVIDIA GB10): sum deduplicated per-process VRAM
        // and combine with host /proc/meminfo following nvtop semantics.
        if (!hostMemInfoLoaded)
        {
            hostMemInfo = ReadProcMemInfo();
            hostMemInfoLoaded = true;
        }

        var processes = new List<GpuProcessMemory>();
        var anyCategorySupported = false;
        var allQueriesSucceeded = true;

        QueryProcessCategory(nvml.GraphicsProcesses, device, processes, ref anyCategorySupported, ref allQueriesSucceeded);
        QueryProcessCategory(nvml.ComputeProcesses, device, processes, ref anyCategorySupported, ref allQueriesSucceeded);
        QueryProcessCategory(nvml.MpsComputeProcesses, device, processes, ref anyCategorySupported, ref allQueriesSucceeded);

        if (!anyCategorySupported || !allQueriesSucceeded)
        {
            return (null, null, true);
        }

        var (used, total) = ComputeUnifiedMemory(
            processes,
            allQueriesSucceeded: true,
            hostMemInfo?.TotalBytes,
            hostMemInfo?.AvailableBytes);
        return (used, total, true);
    }

    private static (long? Used, long? Total, bool IsSharedWithHost) ReadDeviceMemoryV1(NvmlBindings nvml, nint device)
    {
        var res = nvml.DeviceGetMemoryInfoV1!(device, out var memV1);
        if (res == NvmlSuccess)
        {
            if (memV1.Total > 0)
            {
                return (ToNullableBytes(memV1.Used), ToNullableBytes(memV1.Total), false);
            }

            return (null, null, true);
        }

        return res == NvmlErrorNotSupported ? (null, null, true) : (null, null, false);
    }

    private static void QueryProcessCategory(
        ProcessQueryDelegate? query,
        nint device,
        List<GpuProcessMemory> destination,
        ref bool anyCategorySupported,
        ref bool allQueriesSucceeded)
    {
        if (query == null)
        {
            return;
        }

        var status = query(device, destination);
        switch (status)
        {
            case ProcessQueryStatus.Success:
                anyCategorySupported = true;
                break;
            case ProcessQueryStatus.NotSupported:
                break;
            case ProcessQueryStatus.Failed:
                anyCategorySupported = true;
                allQueriesSucceeded = false;
                break;
        }
    }

    private static long? ToNullableBytes(ulong value) =>
        value > long.MaxValue ? long.MaxValue : (long)value;

    private string? GetOrReadDeviceNameLocked(NvmlBindings nvml, uint index, nint device)
    {
        if (_deviceNameCache.TryGetValue(index, out var cached))
        {
            return cached;
        }

        if (nvml.DeviceGetName == null)
        {
            return null;
        }

        var buffer = new byte[NvmlDeviceNameBufferSize];
        if (nvml.DeviceGetName(device, buffer, (uint)buffer.Length) != NvmlSuccess)
        {
            return null;
        }

        var nullTerminator = Array.IndexOf(buffer, (byte)0);
        var length = nullTerminator >= 0 ? nullTerminator : buffer.Length;
        var name = Encoding.UTF8.GetString(buffer, 0, length).Trim();
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        _deviceNameCache[index] = name;
        return name;
    }

    private static bool IsFatalNvmlError(int code) =>
        code is NvmlErrorUninitialized or NvmlErrorGpuIsLost or NvmlErrorResetRequired;

    private bool TryInitializeNvmlLocked()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        nint handle = 0;
        foreach (var libraryName in NvmlLibraryNames)
        {
            if (NativeLibrary.TryLoad(libraryName, out handle))
            {
                break;
            }
        }

        if (handle == 0)
        {
            if (!_loggedUnavailable)
            {
                logger.LogDebug("NVML library not found; NVIDIA GPU metrics collection disabled on this host.");
                _loggedUnavailable = true;
            }

            return false;
        }

        var bindings = NvmlBindings.TryBind(handle);
        if (bindings == null)
        {
            NativeLibrary.Free(handle);
            if (!_loggedUnavailable)
            {
                logger.LogWarning("NVML library loaded, but required symbols were missing.");
                _loggedUnavailable = true;
            }

            return false;
        }

        var initResult = bindings.Init();
        if (initResult != NvmlSuccess && initResult != NvmlErrorAlreadyInitialized)
        {
            NativeLibrary.Free(handle);
            if (!_loggedUnavailable)
            {
                logger.LogDebug("NVML initialization returned status {Status}; NVIDIA GPU metrics disabled.", initResult);
                _loggedUnavailable = true;
            }

            return false;
        }

        _nvml = bindings;
        _loggedUnavailable = false;
        logger.LogInformation("Initialized NVIDIA NVML GPU metrics reader.");
        return true;
    }

    private void ShutdownNvmlLocked()
    {
        _deviceNameCache.Clear();
        if (_nvml == null)
        {
            return;
        }

        var nvml = _nvml;
        _nvml = null;
        try
        {
            nvml.Shutdown();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Ignored error while shutting down NVML.");
        }
        finally
        {
            NativeLibrary.Free(nvml.LibraryHandle);
        }
    }

    private enum ProcessQueryStatus
    {
        Success,
        NotSupported,
        Failed
    }

    private delegate ProcessQueryStatus ProcessQueryDelegate(nint device, List<GpuProcessMemory> destination);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlInitDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlShutdownDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetCountDelegate(out uint deviceCount);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetHandleByIndexDelegate(uint index, out nint device);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetNameDelegate(nint device, [Out] byte[] name, uint length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetUtilizationRatesDelegate(nint device, out NvmlUtilization utilization);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetMemoryInfoV2Delegate(nint device, ref NvmlMemoryV2 memory);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetMemoryInfoV1Delegate(nint device, out NvmlMemoryV1 memory);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlGetProcessesV2Delegate(nint device, ref uint infoCount, [In, Out] NvmlProcessInfoV2[]? infos);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlGetProcessesV1Delegate(nint device, ref uint infoCount, [In, Out] NvmlProcessInfoV1[]? infos);

    private sealed class NvmlBindings
    {
        public required nint LibraryHandle { get; init; }
        public required NvmlInitDelegate Init { get; init; }
        public required NvmlShutdownDelegate Shutdown { get; init; }
        public required NvmlDeviceGetCountDelegate DeviceGetCount { get; init; }
        public required NvmlDeviceGetHandleByIndexDelegate DeviceGetHandleByIndex { get; init; }
        public required NvmlDeviceGetUtilizationRatesDelegate DeviceGetUtilizationRates { get; init; }
        public NvmlDeviceGetNameDelegate? DeviceGetName { get; init; }
        public NvmlDeviceGetMemoryInfoV2Delegate? DeviceGetMemoryInfoV2 { get; init; }
        public NvmlDeviceGetMemoryInfoV1Delegate? DeviceGetMemoryInfoV1 { get; init; }
        public ProcessQueryDelegate? GraphicsProcesses { get; init; }
        public ProcessQueryDelegate? ComputeProcesses { get; init; }
        public ProcessQueryDelegate? MpsComputeProcesses { get; init; }

        public static NvmlBindings? TryBind(nint handle)
        {
            var init = TryGetDelegate<NvmlInitDelegate>(handle, "nvmlInit_v2", "nvmlInit");
            var shutdown = TryGetDelegate<NvmlShutdownDelegate>(handle, "nvmlShutdown");
            var getCount = TryGetDelegate<NvmlDeviceGetCountDelegate>(handle, "nvmlDeviceGetCount_v2", "nvmlDeviceGetCount");
            var getHandle = TryGetDelegate<NvmlDeviceGetHandleByIndexDelegate>(handle, "nvmlDeviceGetHandleByIndex_v2", "nvmlDeviceGetHandleByIndex");
            var getUtil = TryGetDelegate<NvmlDeviceGetUtilizationRatesDelegate>(handle, "nvmlDeviceGetUtilizationRates");

            if (init == null || shutdown == null || getCount == null || getHandle == null || getUtil == null)
            {
                return null;
            }

            return new NvmlBindings
            {
                LibraryHandle = handle,
                Init = init,
                Shutdown = shutdown,
                DeviceGetCount = getCount,
                DeviceGetHandleByIndex = getHandle,
                DeviceGetUtilizationRates = getUtil,
                DeviceGetName = TryGetDelegate<NvmlDeviceGetNameDelegate>(handle, "nvmlDeviceGetName"),
                DeviceGetMemoryInfoV2 = TryGetDelegate<NvmlDeviceGetMemoryInfoV2Delegate>(handle, "nvmlDeviceGetMemoryInfo_v2"),
                DeviceGetMemoryInfoV1 = TryGetDelegate<NvmlDeviceGetMemoryInfoV1Delegate>(handle, "nvmlDeviceGetMemoryInfo"),
                GraphicsProcesses = BindProcessQuery(
                    handle,
                    ["nvmlDeviceGetGraphicsRunningProcesses_v3", "nvmlDeviceGetGraphicsRunningProcesses_v2"],
                    "nvmlDeviceGetGraphicsRunningProcesses"),
                ComputeProcesses = BindProcessQuery(
                    handle,
                    ["nvmlDeviceGetComputeRunningProcesses_v3", "nvmlDeviceGetComputeRunningProcesses_v2"],
                    "nvmlDeviceGetComputeRunningProcesses"),
                MpsComputeProcesses = BindProcessQuery(
                    handle,
                    ["nvmlDeviceGetMPSComputeRunningProcesses_v3", "nvmlDeviceGetMPSComputeRunningProcesses_v2"],
                    "nvmlDeviceGetMPSComputeRunningProcesses")
            };
        }

        private static T? TryGetDelegate<T>(nint handle, params string[] symbolNames) where T : Delegate
        {
            foreach (var name in symbolNames)
            {
                if (NativeLibrary.TryGetExport(handle, name, out var address))
                {
                    return Marshal.GetDelegateForFunctionPointer<T>(address);
                }
            }

            return null;
        }

        private static ProcessQueryDelegate? BindProcessQuery(nint handle, string[] v2SymbolNames, string v1SymbolName)
        {
            var v2 = TryGetDelegate<NvmlGetProcessesV2Delegate>(handle, v2SymbolNames);
            if (v2 != null)
            {
                return (device, destination) => QueryProcessesV2(v2, device, destination);
            }

            var v1 = TryGetDelegate<NvmlGetProcessesV1Delegate>(handle, v1SymbolName);
            if (v1 != null)
            {
                return (device, destination) => QueryProcessesV1(v1, device, destination);
            }

            return null;
        }

        private static ProcessQueryStatus QueryProcessesV2(
            NvmlGetProcessesV2Delegate fn,
            nint device,
            List<GpuProcessMemory> destination)
        {
            uint capacity = 32;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var buffer = new NvmlProcessInfoV2[capacity];
                var count = capacity;
                var res = fn(device, ref count, buffer);
                if (res == NvmlSuccess)
                {
                    var validCount = (int)Math.Min(count, (uint)buffer.Length);
                    for (var i = 0; i < validCount; i++)
                    {
                        destination.Add(new GpuProcessMemory(buffer[i].Pid, buffer[i].UsedGpuMemory));
                    }

                    return ProcessQueryStatus.Success;
                }

                if (res == NvmlErrorNotSupported || res == NvmlErrorFunctionNotFound)
                {
                    return ProcessQueryStatus.NotSupported;
                }

                if (res == NvmlErrorInsufficientSize && count > capacity && count <= 65536)
                {
                    capacity = count + 16;
                    continue;
                }

                return ProcessQueryStatus.Failed;
            }

            return ProcessQueryStatus.Failed;
        }

        private static ProcessQueryStatus QueryProcessesV1(
            NvmlGetProcessesV1Delegate fn,
            nint device,
            List<GpuProcessMemory> destination)
        {
            uint capacity = 32;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var buffer = new NvmlProcessInfoV1[capacity];
                var count = capacity;
                var res = fn(device, ref count, buffer);
                if (res == NvmlSuccess)
                {
                    var validCount = (int)Math.Min(count, (uint)buffer.Length);
                    for (var i = 0; i < validCount; i++)
                    {
                        destination.Add(new GpuProcessMemory(buffer[i].Pid, buffer[i].UsedGpuMemory));
                    }

                    return ProcessQueryStatus.Success;
                }

                if (res == NvmlErrorNotSupported || res == NvmlErrorFunctionNotFound)
                {
                    return ProcessQueryStatus.NotSupported;
                }

                if (res == NvmlErrorInsufficientSize && count > capacity && count <= 65536)
                {
                    capacity = count + 16;
                    continue;
                }

                return ProcessQueryStatus.Failed;
            }

            return ProcessQueryStatus.Failed;
        }
    }
}
