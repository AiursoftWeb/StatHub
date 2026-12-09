using Aiursoft.StatHub.SDK.Models;
using Aiursoft.StatHub.Entities.MetricsExport;
using Aiursoft.StatHub.Services.MetricsExport;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;

namespace Aiursoft.StatHub.Tests;

[TestClass]
public class MetricsExportTests
{
    private static MetricsExportBuffer Buffer(bool enabled = true, int capacity = 100) =>
        new(Options.Create(new MetricsExportOptions { Enabled = enabled, MaxBufferedSamples = capacity }));

    [TestMethod]
    public async Task DisabledAndEmptyExportDoesNotWrite()
    {
        var disabled = Buffer(enabled: false);
        disabled.Capture("server", "host", new DstatResult(), DateTime.UtcNow);
        Assert.AreEqual(0, disabled.Count);
        Assert.AreEqual(0, await disabled.FlushAsync(_ => throw new AssertFailedException("Disabled export must not write.")));
        Assert.AreEqual(0, await Buffer().FlushAsync(_ => throw new AssertFailedException("Empty export must not write.")));
    }

    [TestMethod]
    public async Task EveryRawSampleAndMetricIsPreserved()
    {
        var buffer = Buffer();
        var first = new DstatResult("1 2 90 3 4 100M 200M 30M 40M 50M 60M 70M 80M 0.1 0.2 0.3");
        var second = new DstatResult("5 6 80 7 2 110M 210M 31M 41M 51M 61M 71M 81M 0.4 0.5 0.6");
        first.Pressure = new PressureInfo(12.5, 2.5, 6.5);
        first.Gpu = new GpuInfo(78.0, 22_000_000_000L, 25_769_803_776L, "NVIDIA GeForce RTX 3090", Count: 2, IsUnifiedMemory: false);
        var firstTime = new DateTime(2026, 10, 21, 8, 0, 1, DateTimeKind.Utc);
        first.SampleTime = firstTime;
        second.SampleTime = firstTime.AddSeconds(1);
        var received = firstTime.AddSeconds(10);
        buffer.Capture("server", "host", first, received);
        buffer.Capture("server", "host", second, received);
        // Receiving later metrics must not mutate already captured history.
        first.CpuUsr = 99;
        var exported = await buffer.FlushAsync(batch =>
        {
            Assert.AreEqual(2, batch.Count);
            var row = batch[0];
            Assert.AreEqual(first.SampleId, row.SampleId);
            Assert.AreEqual("server", row.ClientId);
            Assert.AreEqual("host", row.Hostname);
            Assert.AreEqual(firstTime, row.SampleTime);
            Assert.AreEqual(received, row.ReceivedTime);
            Assert.IsTrue(row.HasSampleTime);
            Assert.AreEqual(1, row.CpuUsr);
            Assert.AreEqual(2, row.CpuSys);
            Assert.AreEqual(90, row.CpuIdl);
            Assert.AreEqual(3, row.CpuWai);
            Assert.AreEqual(4, row.CpuStl);
            Assert.AreEqual(first.MemUsed, row.MemUsed);
            Assert.AreEqual(first.MemFree, row.MemFree);
            Assert.AreEqual(first.MemBuf, row.MemBuf);
            Assert.AreEqual(first.MemCach, row.MemCach);
            Assert.AreEqual(first.DskRead, row.DskRead);
            Assert.AreEqual(first.DskWrit, row.DskWrit);
            Assert.AreEqual(first.NetRecv, row.NetRecv);
            Assert.AreEqual(first.NetSend, row.NetSend);
            Assert.AreEqual(0.1, row.Load1M);
            Assert.AreEqual(0.2, row.Load5M);
            Assert.AreEqual(0.3, row.Load15M);
            Assert.AreEqual(12.5, row.PressureCpu);
            Assert.AreEqual(2.5, row.PressureMemory);
            Assert.AreEqual(6.5, row.PressureIo);
            Assert.AreEqual(78.0, row.GpuUtilization);
            Assert.AreEqual(22_000_000_000L, row.GpuMemoryUsed);
            Assert.AreEqual(25_769_803_776L, row.GpuMemoryTotal);
            Assert.AreEqual(2, row.GpuCount);

            var firstValues = row.ToRow();
            Assert.AreEqual(typeof(MetricsSample).GetProperties().Length, firstValues.Length);
            Assert.AreEqual(78.0, firstValues[^4]);
            Assert.AreEqual(22_000_000_000L, firstValues[^3]);
            Assert.AreEqual(25_769_803_776L, firstValues[^2]);
            Assert.AreEqual(2, firstValues[^1]);

            Assert.IsNull(batch[1].PressureCpu);
            Assert.IsNull(batch[1].GpuUtilization);
            Assert.IsNull(batch[1].GpuMemoryUsed);
            Assert.IsNull(batch[1].GpuMemoryTotal);
            Assert.IsNull(batch[1].GpuCount);
            var secondValues = batch[1].ToRow();
            Assert.AreEqual(DBNull.Value, secondValues[^5]);
            Assert.AreEqual(DBNull.Value, secondValues[^4]);
            Assert.AreEqual(DBNull.Value, secondValues[^3]);
            Assert.AreEqual(DBNull.Value, secondValues[^2]);
            Assert.AreEqual(DBNull.Value, secondValues[^1]);
            Assert.AreEqual(firstTime.AddSeconds(1), batch[1].SampleTime);
            Assert.AreEqual(5, batch[1].CpuUsr);
            return Task.CompletedTask;
        });
        Assert.AreEqual(2, exported);
        Assert.AreEqual(0, buffer.Count);
    }

    [TestMethod]
    public async Task InvalidGpuMetricsExportAsNullNotZero()
    {
        var buffer = Buffer();
        var invalid = new DstatResult("0 0 100 0 0 100M 200M 0 0 0 0 0 0 0.1 0.2 0.3")
        {
            Gpu = new GpuInfo(150.0, 200, 100, "Bad GPU", Count: 1)
        };
        buffer.Capture("server", "host", invalid, DateTime.UtcNow);
        await buffer.FlushAsync(batch =>
        {
            var row = batch.Single();
            Assert.IsNull(row.GpuUtilization);
            Assert.IsNull(row.GpuMemoryUsed);
            Assert.IsNull(row.GpuMemoryTotal);
            Assert.IsNull(row.GpuCount);
            var values = row.ToRow();
            Assert.AreEqual(DBNull.Value, values[^4]);
            Assert.AreEqual(DBNull.Value, values[^3]);
            Assert.AreEqual(DBNull.Value, values[^2]);
            Assert.AreEqual(DBNull.Value, values[^1]);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void ClickhouseColumnTypeMappingCoversAllMetricsSampleProperties()
    {
        var mapped = typeof(MetricsSample)
            .GetProperties()
            .ToDictionary(p => p.Name, p => MetricsClickhouseWriter.MapColumnType(p.PropertyType));

        Assert.AreEqual("DateTime64(3, 'UTC')", mapped[nameof(MetricsSample.SampleTime)]);
        Assert.AreEqual("Nullable(Float64)", mapped[nameof(MetricsSample.PressureCpu)]);
        Assert.AreEqual("Nullable(Float64)", mapped[nameof(MetricsSample.GpuUtilization)]);
        Assert.AreEqual("Nullable(Int64)", mapped[nameof(MetricsSample.GpuMemoryUsed)]);
        Assert.AreEqual("Nullable(Int64)", mapped[nameof(MetricsSample.GpuMemoryTotal)]);
        Assert.AreEqual("Nullable(Int32)", mapped[nameof(MetricsSample.GpuCount)]);
    }

    [TestMethod]
    public async Task OldClientsHaveExplicitReceiptTimeAndStableRetryIdentity()
    {
        var old = JsonConvert.DeserializeObject<DstatResult>("{\"CpuUsr\":5}")!;
        Assert.IsNull(old.SampleTime);
        Assert.AreEqual(Guid.Empty, old.SampleId);
        Assert.IsNull(old.Gpu);
        var buffer = Buffer();
        var received = DateTime.UtcNow;
        buffer.Capture("old-client", "host", old, received);
        Guid id = default;
        await Assert.ThrowsExactlyAsync<IOException>(() => buffer.FlushAsync(batch =>
        {
            Assert.IsFalse(batch[0].HasSampleTime);
            Assert.AreEqual(received, batch[0].SampleTime);
            Assert.IsNull(batch[0].GpuUtilization);
            id = batch[0].SampleId;
            Assert.AreNotEqual(Guid.Empty, id);
            throw new IOException("Unknown write result");
        }));
        Assert.AreEqual(1, buffer.Count);
        await buffer.FlushAsync(batch =>
        {
            Assert.AreEqual(id, batch[0].SampleId);
            Assert.AreEqual(received, batch[0].SampleTime);
            return Task.CompletedTask;
        });
        Assert.AreEqual(0, buffer.Count);
    }

    [TestMethod]
    public async Task ReceivingDuringSuccessfulFlushDoesNotLoseNewSamples()
    {
        var buffer = Buffer();
        buffer.Capture("server", "host", new DstatResult { CpuUsr = 1 }, DateTime.UtcNow);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flushing = buffer.FlushAsync(async batch =>
        {
            Assert.AreEqual(1, batch.Count);
            entered.SetResult();
            await release.Task;
        });
        await entered.Task;
        buffer.Capture("server", "host", new DstatResult { CpuUsr = 2 }, DateTime.UtcNow);
        release.SetResult();
        Assert.AreEqual(1, await flushing);
        Assert.AreEqual(1, buffer.Count);
        await buffer.FlushAsync(batch =>
        {
            Assert.AreEqual(2, batch[0].CpuUsr);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task CapacityIncludesInFlightSamplesAndPreservesPendingData()
    {
        var buffer = Buffer(capacity: 2);
        buffer.Capture("server", "host", new DstatResult { CpuUsr = 1 }, DateTime.UtcNow);
        buffer.Capture("server", "host", new DstatResult { CpuUsr = 2 }, DateTime.UtcNow);
        await Assert.ThrowsExactlyAsync<IOException>(() => buffer.FlushAsync(_ =>
        {
            buffer.Capture("server", "host", new DstatResult { CpuUsr = 3 }, DateTime.UtcNow);
            throw new IOException("ClickHouse unavailable");
        }));
        Assert.AreEqual(2, buffer.Count);
        Assert.AreEqual(1L, buffer.DroppedSamples);
        await buffer.FlushAsync(batch =>
        {
            CollectionAssert.AreEqual(new[] { 1, 2 }, batch.Select(sample => sample.CpuUsr).ToArray());
            return Task.CompletedTask;
        });
        buffer.Capture("server", "host", new DstatResult { CpuUsr = 4 }, DateTime.UtcNow);
        Assert.AreEqual(1, buffer.Count);
    }

    [TestMethod]
    public async Task ConcurrentFlushesDoNotExportTheSameBatchTwice()
    {
        var buffer = Buffer();
        buffer.Capture("server", "host", new DstatResult(), DateTime.UtcNow);
        var writes = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = buffer.FlushAsync(async _ =>
        {
            Interlocked.Increment(ref writes);
            entered.SetResult();
            await release.Task;
        });
        await entered.Task;
        var second = buffer.FlushAsync(_ =>
        {
            Interlocked.Increment(ref writes);
            return Task.CompletedTask;
        });
        release.SetResult();
        await Task.WhenAll(first, second);
        Assert.AreEqual(1, writes);
        Assert.AreEqual(0, buffer.Count);
    }

    [TestMethod]
    public void SamplingTimeAndIdentitySurviveTransport()
    {
        var sample = new DstatResult("1 2 97 0 0 100M 200M 0 0 0 0 0 0 0.5 0.6 0.7")
        {
            Gpu = new GpuInfo(42.5, 96_800L * 1024 * 1024, 121_800L * 1024 * 1024, "NVIDIA GB10", Count: 1, IsUnifiedMemory: true)
        };
        Assert.AreNotEqual(Guid.Empty, sample.SampleId);
        Assert.IsNotNull(sample.SampleTime);
        var copy = JsonConvert.DeserializeObject<DstatResult>(JsonConvert.SerializeObject(sample))!;
        Assert.AreEqual(sample.SampleId, copy.SampleId);
        Assert.AreEqual(sample.SampleTime, copy.SampleTime);
        Assert.AreEqual(sample.Gpu, copy.Gpu);
    }

    [TestMethod]
    [DataRow(false, true, "none", false)]
    [DataRow(false, false, "include", false)]
    [DataRow(true, true, "none", true)]
    [DataRow(true, true, "include", true)]
    [DataRow(true, true, "exclude", false)]
    [DataRow(true, false, "none", false)]
    [DataRow(true, false, "include", true)]
    [DataRow(true, false, "exclude", false)]
    public async Task ExportSelectionMatchesMonitoringPrecedence(bool enabled, bool all, string selection, bool expected)
    {
        var buffer = Buffer();
        var policy = new MetricsExportPolicy { IsEnabled = enabled, ExportAllServers = all };
        if (selection != "none")
            policy.Targets.Add(new MetricsExportTarget { ClientId = "server", IsExcluded = selection == "exclude" });
        await buffer.ApplyPolicyAsync(policy);
        buffer.Capture("server", "host", new DstatResult(), DateTime.UtcNow);
        Assert.AreEqual(expected ? 1 : 0, buffer.Count);
        Assert.AreEqual(expected ? 1 : 0, await buffer.FlushAsync(_ => Task.CompletedTask));
        Assert.AreEqual(0L, buffer.DroppedSamples);
    }

    [TestMethod]
    public async Task ChangedSelectionPrunesPendingSamplesAndKeepsRetryIdentity()
    {
        var buffer = Buffer();
        var kept = new DstatResult { CpuUsr = 7, SampleId = Guid.NewGuid() };
        buffer.Capture("removed", "removed", new DstatResult(), DateTime.UtcNow);
        buffer.Capture("kept", "kept", kept, DateTime.UtcNow);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = buffer.FlushAsync(async _ =>
        {
            entered.SetResult();
            await release.Task;
            throw new IOException("Retry after an interrupted write.");
        });
        await entered.Task;
        var change = buffer.ApplyPolicyAsync(new MetricsExportPolicy
        {
            ExportAllServers = false,
            Targets = [new MetricsExportTarget { ClientId = "kept" }]
        });
        Assert.IsFalse(change.IsCompleted);
        buffer.Capture("new-unlisted", "new-unlisted", new DstatResult(), DateTime.UtcNow);
        release.SetResult();
        await Assert.ThrowsExactlyAsync<IOException>(async () => await write);
        await change;
        Assert.AreEqual(1, buffer.Count);
        buffer.Capture("removed", "removed", new DstatResult(), DateTime.UtcNow);
        Assert.AreEqual(1, await buffer.FlushAsync(batch =>
        {
            Assert.AreEqual("kept", batch.Single().ClientId);
            Assert.AreEqual(kept.SampleId, batch.Single().SampleId);
            Assert.AreEqual(7, batch.Single().CpuUsr);
            return Task.CompletedTask;
        }));
        Assert.AreEqual(0L, buffer.DroppedSamples);
    }

    [TestMethod]
    public async Task DisablingAndReenablingRetainsSelectionWithoutRestoringDiscardedSamples()
    {
        var buffer = Buffer();
        var policy = new MetricsExportPolicy
        {
            ExportAllServers = false,
            Targets = [new MetricsExportTarget { ClientId = "selected" }]
        };
        await buffer.ApplyPolicyAsync(policy);
        buffer.Capture("selected", "host", new DstatResult(), DateTime.UtcNow);
        policy.IsEnabled = false;
        policy.Version = Guid.NewGuid();
        await buffer.ApplyPolicyAsync(policy);
        buffer.Capture("selected", "host", new DstatResult(), DateTime.UtcNow);
        Assert.AreEqual(0, buffer.Count);
        policy.IsEnabled = true;
        policy.Version = Guid.NewGuid();
        await buffer.ApplyPolicyAsync(policy);
        Assert.AreEqual(0, buffer.Count);
        buffer.Capture("unlisted", "host", new DstatResult(), DateTime.UtcNow);
        buffer.Capture("selected", "host", new DstatResult(), DateTime.UtcNow);
        Assert.AreEqual(1, await buffer.FlushAsync(_ => Task.CompletedTask));
    }
}
