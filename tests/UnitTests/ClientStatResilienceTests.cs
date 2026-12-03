using Aiursoft.Canon;
using Aiursoft.CSTools.Services;
using Aiursoft.StatHub.Client.Services.Stat;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.StatHub.Tests.UnitTests;

[TestClass]
public class ClientStatResilienceTests
{
    [TestMethod]
    public async Task ExpensiveProcessServiceUsesStrictTimeoutAndPreservesLastKnownValueOnTimeout()
    {
        var shouldTimeout = new MutableFlag();
        var commands = new FakeCommandService((bin, arg, timeout, kill) =>
        {
            Assert.AreEqual("ps", bin);
            Assert.AreEqual("-eo cmd --sort=-%cpu", arg);
            Assert.AreEqual(ExpensiveProcessService.PsTimeout, timeout);
            Assert.IsTrue(kill);
            if (shouldTimeout.Value) throw new TimeoutException("ps timed out");
            return Task.FromResult((0, "CMD\n/usr/bin/caddy run --config /etc/caddy/Caddyfile\n", ""));
        });

        var service = new ExpensiveProcessService(commands, NullLogger<ExpensiveProcessService>.Instance);
        Assert.AreEqual("caddy", await service.GetExpensiveProcessAsync());

        shouldTimeout.Value = true;
        Assert.AreEqual("caddy", await service.GetExpensiveProcessAsync());
    }

    [TestMethod]
    public async Task ExpensiveProcessServiceReturnsUnknownOnEmptyOutputWithoutThrowing()
    {
        var commands = new FakeCommandService((_, _, _, _) => Task.FromResult((0, "CMD\n\n", "")));
        var service = new ExpensiveProcessService(commands, NullLogger<ExpensiveProcessService>.Instance);
        Assert.AreEqual("Unknown", await service.GetExpensiveProcessAsync());
    }

    [TestMethod]
    public async Task SkuInfoServiceFallsBackToProcessorCountWhenNprocTimesOut()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cacheService = new CacheService(memoryCache, NullLogger<CacheService>.Instance);
        var commands = new FakeCommandService((bin, _, timeout, kill) =>
        {
            Assert.AreEqual("nproc", bin);
            Assert.AreEqual(SkuInfoService.NprocTimeout, timeout);
            Assert.IsTrue(kill);
            throw new TimeoutException("nproc timed out");
        });

        var service = new SkuInfoService(cacheService, commands, NullLogger<SkuInfoService>.Instance);
        Assert.AreEqual(Environment.ProcessorCount, await service.GetCpuCores());
    }

    [TestMethod]
    public async Task SkuInfoServicePreservesDisksOnDfTimeoutAndAppliesFailureBackoff()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cacheService = new CacheService(memoryCache, NullLogger<CacheService>.Instance);
        var clock = new TestClock();
        var shouldTimeout = new MutableFlag();
        var calls = 0;
        var commands = new FakeCommandService((bin, arg, timeout, kill) =>
        {
            calls++;
            Assert.AreEqual("df", bin);
            Assert.AreEqual("-PT", arg);
            Assert.AreEqual(SkuInfoService.DfTimeout, timeout);
            Assert.IsTrue(kill);
            if (shouldTimeout.Value) throw new TimeoutException("df timed out");
            return Task.FromResult((0, "Filesystem Type 1024-blocks Used Available Capacity Mounted on\n/dev/sda1 ext4 104857600 52428800 52428800 50% /\n", ""));
        });

        var service = new SkuInfoService(cacheService, commands, NullLogger<SkuInfoService>.Instance, clock);
        var initial = await service.GetDisksSpace();
        Assert.AreEqual(1, initial.Length);
        Assert.AreEqual("/", initial[0].Name);
        Assert.AreEqual(100, initial[0].Total, 0.01);
        Assert.AreEqual(1, calls);

        // Cached for 10 minutes.
        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.AreEqual(1, (await service.GetDisksSpace()).Length);
        Assert.AreEqual(1, calls);

        // After 10 minutes, df times out -> preserves previous disks and backs off 60s.
        shouldTimeout.Value = true;
        clock.Advance(TimeSpan.FromMinutes(2));
        var preserved = await service.GetDisksSpace();
        Assert.AreEqual(1, preserved.Length);
        Assert.AreEqual(2, calls);

        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.AreEqual(1, (await service.GetDisksSpace()).Length);
        Assert.AreEqual(2, calls);

        // After 60s backoff, retries and refreshes.
        shouldTimeout.Value = false;
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.AreEqual(1, (await service.GetDisksSpace()).Length);
        Assert.AreEqual(3, calls);
    }

    [TestMethod]
    public async Task UfwServiceAppliesTimeoutAndPreservesLastKnownStatusOnTimeout()
    {
        var shouldTimeout = new MutableFlag();
        var commands = new FakeCommandService((bin, arg, timeout, kill) =>
        {
            Assert.AreEqual("ufw", bin);
            Assert.AreEqual("status", arg);
            Assert.AreEqual(UfwService.UfwTimeout, timeout);
            Assert.IsTrue(kill);
            if (shouldTimeout.Value) throw new TimeoutException("ufw timed out");
            return Task.FromResult((0, "Status: active\n\nTo                         Action      From\n--                         ------      ----\n22/tcp                     ALLOW       Anywhere\n", ""));
        });

        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cacheService = new CacheService(memoryCache, NullLogger<CacheService>.Instance);
        var service = new UfwService(cacheService, commands, NullLogger<UfwService>.Instance);
        var active = await service.GetUfwStatusAsync();
        Assert.IsTrue(active.IsEnabled);
        CollectionAssert.Contains(active.OpenPorts, "22/tcp");

        memoryCache.Remove("ufw-status");
        shouldTimeout.Value = true;
        var preserved = await service.GetUfwStatusAsync();
        Assert.IsTrue(preserved.IsEnabled);
        CollectionAssert.Contains(preserved.OpenPorts, "22/tcp");
    }

    private sealed class MutableFlag
    {
        public bool Value { get; set; }
    }

    private sealed class FakeCommandService(
        Func<string, string, TimeSpan?, bool, Task<(int code, string output, string error)>> handler)
        : CommandService
    {
        public override Task<(int code, string output, string error)> RunCommandAsync(
            string bin,
            string arg,
            string path,
            TimeSpan? timeout = null,
            bool killTimeoutProcess = true,
            IDictionary<string, string?>? environmentVariables = null) =>
            handler(bin, arg, timeout, killTimeoutProcess);
    }

    private sealed class TestClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
    }
}
