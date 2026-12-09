using System.Runtime.InteropServices;
using Aiursoft.StatHub.Client.Services;
using Aiursoft.StatHub.SDK.Models;
using Microsoft.Extensions.Logging.Abstractions;
using static Aiursoft.StatHub.Client.Services.NvidiaGpuReader;

namespace Aiursoft.StatHub.Tests.UnitTests;

[TestClass]
public class NvidiaGpuReaderTests
{
    [TestMethod]
    public void NvmlStructsMatchLinuxLp64Abi()
    {
        Assert.AreEqual(8, Marshal.SizeOf<NvmlUtilization>());
        Assert.AreEqual(0, Marshal.OffsetOf<NvmlUtilization>(nameof(NvmlUtilization.Gpu)).ToInt32());
        Assert.AreEqual(4, Marshal.OffsetOf<NvmlUtilization>(nameof(NvmlUtilization.Memory)).ToInt32());

        Assert.AreEqual(24, Marshal.SizeOf<NvmlMemoryV1>());
        Assert.AreEqual(0, Marshal.OffsetOf<NvmlMemoryV1>(nameof(NvmlMemoryV1.Total)).ToInt32());
        Assert.AreEqual(8, Marshal.OffsetOf<NvmlMemoryV1>(nameof(NvmlMemoryV1.Free)).ToInt32());
        Assert.AreEqual(16, Marshal.OffsetOf<NvmlMemoryV1>(nameof(NvmlMemoryV1.Used)).ToInt32());

        Assert.AreEqual(40, Marshal.SizeOf<NvmlMemoryV2>());
        Assert.AreEqual(0, Marshal.OffsetOf<NvmlMemoryV2>(nameof(NvmlMemoryV2.Version)).ToInt32());
        Assert.AreEqual(8, Marshal.OffsetOf<NvmlMemoryV2>(nameof(NvmlMemoryV2.Total)).ToInt32());
        Assert.AreEqual(16, Marshal.OffsetOf<NvmlMemoryV2>(nameof(NvmlMemoryV2.Reserved)).ToInt32());
        Assert.AreEqual(24, Marshal.OffsetOf<NvmlMemoryV2>(nameof(NvmlMemoryV2.Free)).ToInt32());
        Assert.AreEqual(32, Marshal.OffsetOf<NvmlMemoryV2>(nameof(NvmlMemoryV2.Used)).ToInt32());
        Assert.AreEqual(0x02000028u, NvmlMemoryV2.Create().Version);

        Assert.AreEqual(16, Marshal.SizeOf<NvmlProcessInfoV1>());
        Assert.AreEqual(0, Marshal.OffsetOf<NvmlProcessInfoV1>(nameof(NvmlProcessInfoV1.Pid)).ToInt32());
        Assert.AreEqual(8, Marshal.OffsetOf<NvmlProcessInfoV1>(nameof(NvmlProcessInfoV1.UsedGpuMemory)).ToInt32());

        Assert.AreEqual(24, Marshal.SizeOf<NvmlProcessInfoV2>());
        Assert.AreEqual(0, Marshal.OffsetOf<NvmlProcessInfoV2>(nameof(NvmlProcessInfoV2.Pid)).ToInt32());
        Assert.AreEqual(8, Marshal.OffsetOf<NvmlProcessInfoV2>(nameof(NvmlProcessInfoV2.UsedGpuMemory)).ToInt32());
        Assert.AreEqual(16, Marshal.OffsetOf<NvmlProcessInfoV2>(nameof(NvmlProcessInfoV2.GpuInstanceId)).ToInt32());
        Assert.AreEqual(20, Marshal.OffsetOf<NvmlProcessInfoV2>(nameof(NvmlProcessInfoV2.ComputeInstanceId)).ToInt32());
    }

    [TestMethod]
    public void SelectBusiestGpuBindsStrictlyToHighestUtilizationCard()
    {
        const long gib = 1024L * 1024 * 1024;
        var samples = new GpuDeviceSample[]
        {
            new(0, Utilization: 15, MemoryUsed: 22 * gib, MemoryTotal: 24 * gib, Name: "NVIDIA GeForce RTX 3090", IsUnifiedMemory: false),
            new(1, Utilization: 85, MemoryUsed: 4 * gib, MemoryTotal: 24 * gib, Name: "NVIDIA GeForce RTX 3090", IsUnifiedMemory: false)
        };

        var result = SelectBusiestGpu(samples, totalGpuCount: 2);
        Assert.IsNotNull(result);
        Assert.AreEqual(85, result.Utilization);
        Assert.AreEqual(4 * gib, result.MemoryUsed);
        Assert.AreEqual(24 * gib, result.MemoryTotal);
        Assert.AreEqual("NVIDIA GeForce RTX 3090", result.Name);
        Assert.AreEqual(2, result.Count);
        Assert.IsFalse(result.IsUnifiedMemory);
    }

    [TestMethod]
    public void SelectBusiestGpuTieBreaksByMemoryRateThenMemoryUsedThenIndex()
    {
        const long gib = 1024L * 1024 * 1024;

        // Equal GPU%, tie-break by VRAM usage rate.
        var byRate = SelectBusiestGpu([
            new(0, 50, 8 * gib, 24 * gib, "GPU-A", false),
            new(1, 50, 16 * gib, 24 * gib, "GPU-B", false)
        ], totalGpuCount: 2);
        Assert.IsNotNull(byRate);
        Assert.AreEqual("GPU-B", byRate.Name);
        Assert.AreEqual(16 * gib, byRate.MemoryUsed);

        // Equal GPU% and equal VRAM rate (50%), tie-break by higher MemoryUsed.
        var byUsed = SelectBusiestGpu([
            new(0, 50, 12 * gib, 24 * gib, "GPU-24G", false),
            new(1, 50, 20 * gib, 40 * gib, "GPU-40G", false)
        ], totalGpuCount: 2);
        Assert.IsNotNull(byUsed);
        Assert.AreEqual("GPU-40G", byUsed.Name);
        Assert.AreEqual(20 * gib, byUsed.MemoryUsed);

        // Fully tied, tie-break by lowest index deterministically.
        var byIndex = SelectBusiestGpu([
            new(1, 40, 10 * gib, 24 * gib, "GPU-1", false),
            new(0, 40, 10 * gib, 24 * gib, "GPU-0", false)
        ], totalGpuCount: 2);
        Assert.IsNotNull(byIndex);
        Assert.AreEqual("GPU-0", byIndex.Name);
    }

    [TestMethod]
    public void SelectBusiestGpuIgnoresInvalidUtilizationAndPreservesCount()
    {
        const long gib = 1024L * 1024 * 1024;
        var result = SelectBusiestGpu([
            new(0, double.NaN, 10 * gib, 24 * gib, "Bad-NaN", false),
            new(1, 101, 10 * gib, 24 * gib, "Bad-Over", false),
            new(2, 33, 30 * gib, 24 * gib, "Over-Mem-Cleared", false)
        ], totalGpuCount: 3);

        Assert.IsNotNull(result);
        Assert.AreEqual(33, result.Utilization);
        Assert.IsNull(result.MemoryUsed);
        Assert.IsNull(result.MemoryTotal);
        Assert.AreEqual(3, result.Count);
    }

    [TestMethod]
    public void ComputeUnifiedMemoryDeduplicatesPidCapsAndComputesDynamicTotal()
    {
        const ulong mibU = 1024UL * 1024;
        const ulong gibU = 1024UL * 1024 * 1024;
        const long mib = 1024L * 1024;
        const long gib = 1024L * 1024 * 1024;
        var processes = new GpuProcessMemory[]
        {
            new(1001, 6 * mibU),     // gnome-shell (graphics)
            new(1001, 6 * mibU),     // duplicate PID in another list
            new(1002, 6 * mibU),     // Xwayland
            new(2001, 96800 * mibU), // VLLM::Worker_TP0
            new(2001, 96000 * mibU)  // smaller duplicate for same PID: keep max
        };

        var hostTotal = 128 * gib;
        var hostAvailable = 25 * gib;
        var (used, total) = ComputeUnifiedMemory(processes, allQueriesSucceeded: true, hostTotal, hostAvailable);

        var expectedUsed = (6L + 6L + 96800L) * mib;
        Assert.AreEqual(expectedUsed, used);
        Assert.AreEqual(expectedUsed + hostAvailable, total);

        // When process sum exceeds host used (MemTotal - MemAvailable), cap at host used.
        var (cappedUsed, cappedTotal) = ComputeUnifiedMemory(
            [new(3001, 120 * gibU)],
            allQueriesSucceeded: true,
            hostTotal,
            hostAvailable);
        Assert.AreEqual(hostTotal - hostAvailable, cappedUsed);
        Assert.AreEqual(hostTotal, cappedTotal);
    }

    [TestMethod]
    public void ComputeUnifiedMemoryHandlesIdleUnavailableAndFailedQueries()
    {
        const long gib = 1024L * 1024 * 1024;

        // Idle GPU: zero processes, queries succeeded => 0 used, MemAvailable total.
        var (idleUsed, idleTotal) = ComputeUnifiedMemory([], allQueriesSucceeded: true, 128 * gib, 100 * gib);
        Assert.AreEqual(0L, idleUsed);
        Assert.AreEqual(100 * gib, idleTotal);

        // Processes exist, but all report NVML_VALUE_NOT_AVAILABLE => unknown (null), never fake 0.
        var (naUsed, naTotal) = ComputeUnifiedMemory(
            [new(1234, NvmlValueNotAvailable)],
            allQueriesSucceeded: true,
            128 * gib,
            100 * gib);
        Assert.IsNull(naUsed);
        Assert.IsNull(naTotal);

        // Any supported query failed => unknown (null).
        var (failedUsed, failedTotal) = ComputeUnifiedMemory(
            [new(1234, 1024)],
            allQueriesSucceeded: false,
            128 * gib,
            100 * gib);
        Assert.IsNull(failedUsed);
        Assert.IsNull(failedTotal);
    }

    [TestMethod]
    public void ParseProcMemInfoParsesStandardLinuxOutput()
    {
        const string sample = """
            MemTotal:       131072000 kB
            MemFree:         10240000 kB
            MemAvailable:    26214400 kB
            Buffers:           512000 kB
            """;

        var parsed = ParseProcMemInfo(sample);
        Assert.IsNotNull(parsed);
        Assert.AreEqual(131072000L * 1024L, parsed.Value.TotalBytes);
        Assert.AreEqual(26214400L * 1024L, parsed.Value.AvailableBytes);

        Assert.IsNull(ParseProcMemInfo("MemTotal: 1000 kB\n"));
        Assert.IsNull(ParseProcMemInfo(""));
    }

    [TestMethod]
    public void GpuInfoValidationAndMemoryRateWorkCorrectly()
    {
        var valid = new GpuInfo(62.5, 12_000, 24_000, "NVIDIA GB10", Count: 1, IsUnifiedMemory: true);
        Assert.IsTrue(valid.IsValid);
        Assert.AreEqual(50.0, valid.MemoryUsedRate);

        Assert.IsFalse(new GpuInfo(-1, 0, 100).IsValid);
        Assert.IsFalse(new GpuInfo(101, 0, 100).IsValid);
        Assert.IsFalse(new GpuInfo(double.NaN, 0, 100).IsValid);
        Assert.IsFalse(new GpuInfo(10, 200, 100).IsValid);
        Assert.IsFalse(new GpuInfo(10, 0, 0).IsValid);
        Assert.IsFalse(new GpuInfo(10, 0, 100, Count: 0).IsValid);
        Assert.IsTrue(new GpuInfo(10, null, null, "NVIDIA GB10", Count: 1, IsUnifiedMemory: true).IsValid);
    }

    [TestMethod]
    public void CaptureDoesNotThrowWhenNvmlIsUnavailable()
    {
        using var reader = new NvidiaGpuReader(NullLogger<NvidiaGpuReader>.Instance);
        var sample = new DstatResult("0 0 100 0 0 100M 700M 0 0 0 0 0 0 0.0 0.0 0.0");
        var captured = reader.Capture(sample);
        Assert.AreSame(sample, captured);
        if (captured.Gpu != null)
        {
            Assert.IsTrue(captured.Gpu.IsValid);
        }
    }
}
