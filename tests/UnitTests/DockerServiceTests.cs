using Aiursoft.CSTools.Services;
using Aiursoft.StatHub.Client.Services.Stat;
using Aiursoft.StatHub.SDK.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.StatHub.Tests.UnitTests;

[TestClass]
public class DockerServiceTests
{
    [TestMethod]
    public async Task StartBackgroundCollectionWithoutBlockingThenOmitUntil120SecondsHaveElapsed()
    {
        var clock = new TestClock();
        var service = new RecordingDockerService(clock)
        {
            Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };

        // First heartbeat kicks off background collection and returns immediately without waiting.
        Assert.IsNull(await service.GetContainersForReportAsync());
        service.Release.SetResult();
        await service.WaitForActiveCollectionAsync();
        Assert.AreEqual(1, service.Collections);

        // Next heartbeat picks up the completed snapshot.
        var first = await service.GetContainersForReportAsync();
        Assert.IsNotNull(first);
        Assert.AreEqual("snapshot-1", first.Single().Name);
        service.AcknowledgeContainers(first);

        for (var report = 1; report < 12; report++)
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            Assert.IsNull(await service.GetContainersForReportAsync());
        }

        clock.Advance(TimeSpan.FromSeconds(9.999));
        Assert.IsNull(await service.GetContainersForReportAsync());
        Assert.AreEqual(1, service.Collections);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        service.Release = null;
        Assert.IsNull(await service.GetContainersForReportAsync());
        await service.WaitForActiveCollectionAsync();
        var next = await service.GetContainersForReportAsync();
        Assert.IsNotNull(next);
        Assert.AreEqual(2, service.Collections);
        Assert.AreEqual("snapshot-2", next.Single().Name);
    }

    [TestMethod]
    public async Task RetryUnacknowledgedSnapshotWithoutRepeatingDockerCollection()
    {
        var clock = new TestClock();
        var service = new RecordingDockerService(clock);
        await service.GetContainersForReportAsync();
        await service.WaitForActiveCollectionAsync();

        var first = await service.GetContainersForReportAsync();
        Assert.IsNotNull(first);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.AreSame(first, await service.GetContainersForReportAsync());
        Assert.AreEqual(1, service.Collections);

        service.AcknowledgeContainers(first);
        Assert.IsNull(await service.GetContainersForReportAsync());
    }

    [TestMethod]
    public async Task LateAcknowledgementDoesNotDiscardANewerSnapshot()
    {
        var clock = new TestClock();
        var service = new RecordingDockerService(clock);
        await service.GetContainersForReportAsync();
        await service.WaitForActiveCollectionAsync();
        var first = await service.GetContainersForReportAsync();
        Assert.IsNotNull(first);

        clock.Advance(TimeSpan.FromSeconds(120));
        await service.GetContainersForReportAsync();
        await service.WaitForActiveCollectionAsync();
        var next = await service.GetContainersForReportAsync();
        Assert.IsNotNull(next);
        Assert.AreNotSame(first, next);

        service.AcknowledgeContainers(first);
        Assert.AreSame(next, await service.GetContainersForReportAsync());
        service.AcknowledgeContainers(next);
        Assert.IsNull(await service.GetContainersForReportAsync());
    }

    [TestMethod]
    public async Task EmptyContainerSnapshotIsReportedAndAcknowledged()
    {
        var clock = new TestClock();
        var service = new RecordingDockerService(clock) { Empty = true };
        await service.GetContainersForReportAsync();
        await service.WaitForActiveCollectionAsync();

        var containers = await service.GetContainersForReportAsync();
        Assert.IsNotNull(containers);
        Assert.AreEqual(0, containers.Length);
        Assert.AreSame(containers, await service.GetContainersForReportAsync());

        service.AcknowledgeContainers(containers);
        Assert.IsNull(await service.GetContainersForReportAsync());

        clock.Advance(TimeSpan.FromSeconds(120));
        await service.GetContainersForReportAsync();
        await service.WaitForActiveCollectionAsync();
        Assert.IsNotNull(await service.GetContainersForReportAsync());
        Assert.AreEqual(2, service.Collections);
    }

    [TestMethod]
    public async Task OverlappingHeartbeatsShareOneBackgroundCollection()
    {
        var clock = new TestClock();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new RecordingDockerService(clock) { Release = release };

        Assert.IsNull(await service.GetContainersForReportAsync());
        Assert.IsNull(await service.GetContainersForReportAsync());
        Assert.IsNull(await service.GetContainersForReportAsync());

        release.SetResult();
        await service.WaitForActiveCollectionAsync();
        Assert.AreEqual(1, service.Collections);
        Assert.IsNotNull(await service.GetContainersForReportAsync());
    }

    [TestMethod]
    public async Task DockerPsOmitsSizeFlagAndRefreshesSizesOnlyEvery30Minutes()
    {
        var clock = new TestClock();
        var sizeCalls = 0;
        var psCalls = 0;
        var commands = new FakeCommandService((bin, arg, timeout, kill) =>
        {
            Assert.AreEqual("docker", bin);
            Assert.IsTrue(kill);
            if (arg == "--version")
            {
                Assert.AreEqual(DockerService.DockerVersionTimeout, timeout);
                return Task.FromResult((0, "Docker version 27.0.0", ""));
            }

            if (arg.StartsWith("ps --format", StringComparison.Ordinal))
            {
                psCalls++;
                Assert.IsFalse(arg.Contains(" -s", StringComparison.Ordinal));
                Assert.IsFalse(arg.Contains("{{.Size}}", StringComparison.Ordinal));
                Assert.AreEqual(DockerService.DockerPsTimeout, timeout);
                return Task.FromResult((0, "abc123456789|web|nginx:latest|running|Up 2 hours (healthy)|80/tcp|2 hours|2026-12-01 00:00:00 +0000 UTC\n", ""));
            }

            if (arg.StartsWith("ps -s", StringComparison.Ordinal))
            {
                sizeCalls++;
                Assert.AreEqual(DockerService.DockerSizeTimeout, timeout);
                var size = sizeCalls == 1 ? "12MB (virtual 150MB)" : "24MB (virtual 160MB)";
                return Task.FromResult((0, $"abc123456789|{size}\n", ""));
            }

            if (arg.StartsWith("stats --no-stream", StringComparison.Ordinal))
            {
                Assert.AreEqual(DockerService.DockerStatsTimeout, timeout);
                return Task.FromResult((0, "abc123456789|1.5%|50MiB / 1GiB|1MB / 2MB|3MB / 4MB\n", ""));
            }

            throw new AssertFailedException($"Unexpected docker arg: {arg}");
        });

        var service = new DockerService(commands, NullLogger<DockerService>.Instance, clock);
        var first = await service.GetDockerContainersAsync();
        Assert.AreEqual(1, first.Length);
        Assert.AreEqual("12MB", first[0].DiskUsage);
        Assert.AreEqual("150MB", first[0].ImageSize);
        Assert.AreEqual(1.5, first[0].CpuPercentage, 0.01);
        Assert.AreEqual(1, psCalls);
        Assert.AreEqual(1, sizeCalls);

        // 29 minutes later: docker ps runs again, but docker ps -s is skipped and cached sizes are reused.
        clock.Advance(TimeSpan.FromMinutes(29));
        var second = await service.GetDockerContainersAsync();
        Assert.AreEqual(2, psCalls);
        Assert.AreEqual(1, sizeCalls);
        Assert.AreEqual("12MB", second[0].DiskUsage);
        Assert.AreEqual("150MB", second[0].ImageSize);

        // At 30 minutes: docker ps -s refreshes sizes.
        clock.Advance(TimeSpan.FromMinutes(1));
        var third = await service.GetDockerContainersAsync();
        Assert.AreEqual(3, psCalls);
        Assert.AreEqual(2, sizeCalls);
        Assert.AreEqual("24MB", third[0].DiskUsage);
        Assert.AreEqual("160MB", third[0].ImageSize);
    }

    [TestMethod]
    public async Task DockerStatsAndSizeTimeoutsStillReturnContainerInventory()
    {
        var clock = new TestClock();
        var commands = new FakeCommandService((_, arg, _, _) =>
        {
            if (arg == "--version") return Task.FromResult((0, "Docker version 27.0.0", ""));
            if (arg.StartsWith("ps --format", StringComparison.Ordinal))
            {
                return Task.FromResult((0, "abc123456789|web|nginx:latest|running|Up 2 hours|80/tcp|2 hours|2026-12-01 00:00:00 +0000 UTC\n", ""));
            }

            throw new TimeoutException($"{arg} timed out");
        });

        var service = new DockerService(commands, NullLogger<DockerService>.Instance, clock);
        var containers = await service.GetDockerContainersAsync();
        Assert.AreEqual(1, containers.Length);
        Assert.AreEqual("web", containers[0].Name);
        Assert.AreEqual(0, containers[0].CpuPercentage);
        Assert.AreEqual(string.Empty, containers[0].DiskUsage);
    }

    [TestMethod]
    public async Task DockerPsTimeoutPreservesNullSnapshotAndBacksOff()
    {
        var clock = new TestClock();
        var psCalls = 0;
        var commands = new FakeCommandService((_, arg, _, _) =>
        {
            if (arg == "--version") return Task.FromResult((0, "Docker version 27.0.0", ""));
            if (arg.StartsWith("ps --format", StringComparison.Ordinal))
            {
                psCalls++;
                throw new TimeoutException("docker ps timed out");
            }

            throw new AssertFailedException($"Unexpected arg: {arg}");
        });

        var service = new DockerService(commands, NullLogger<DockerService>.Instance, clock);
        Assert.IsNull(await service.GetContainersForReportAsync());
        await service.WaitForActiveCollectionAsync();
        Assert.AreEqual(1, psCalls);
        Assert.IsNull(await service.GetContainersForReportAsync());

        // Backs off for 120 seconds instead of hammering dockerd every 10 seconds.
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.IsNull(await service.GetContainersForReportAsync());
        await service.WaitForActiveCollectionAsync();
        Assert.AreEqual(1, psCalls);

        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.IsNull(await service.GetContainersForReportAsync());
        await service.WaitForActiveCollectionAsync();
        Assert.AreEqual(2, psCalls);
    }

    private sealed class RecordingDockerService(TestClock clock)
        : DockerService(null!, NullLogger<DockerService>.Instance, clock)
    {
        public int Collections { get; private set; }
        public bool Empty { get; init; }
        public TaskCompletionSource? Release { get; set; }

        public override async Task<ContainerInfo[]> GetDockerContainersAsync()
        {
            Collections++;
            if (Release != null) await Release.Task;
            return Empty ? [] : [new ContainerInfo { Name = $"snapshot-{Collections}" }];
        }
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
