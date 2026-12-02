using System.ComponentModel;
using System.Globalization;
using Aiursoft.CSTools.Services;
using Aiursoft.StatHub.SDK.Models;
using Microsoft.Extensions.Logging;

namespace Aiursoft.StatHub.Client.Services.Stat;

public class DockerService(
    CommandService commandService,
    ILogger<DockerService> logger,
    TimeProvider? timeProvider = null,
    TimeSpan? collectionInterval = null,
    TimeSpan? sizeCollectionInterval = null)
{
    public static readonly TimeSpan DockerVersionTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DockerPsTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DockerStatsTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DockerSizeTimeout = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan _collectionInterval = collectionInterval ?? TimeSpan.FromSeconds(120);
    private readonly TimeSpan _sizeCollectionInterval = sizeCollectionInterval ?? TimeSpan.FromMinutes(30);
    private readonly object _sync = new();

    private long? _lastCollection;
    private long? _lastSizeCollection;
    private Task? _activeCollection;
    private ContainerInfo[]? _pendingContainers;
    private Dictionary<string, ContainerSizeSnapshot> _cachedSizes = new(StringComparer.Ordinal);

    public Task<ContainerInfo[]?> GetContainersForReportAsync()
    {
        StartCollectionIfDue();
        return Task.FromResult(Volatile.Read(ref _pendingContainers));
    }

    public void AcknowledgeContainers(ContainerInfo[]? containers)
    {
        // A late acknowledgement must not discard a newer snapshot.
        if (containers != null)
            Interlocked.CompareExchange(ref _pendingContainers, null, containers);
    }

    public Task WaitForActiveCollectionAsync()
    {
        Task? active;
        lock (_sync)
        {
            active = _activeCollection;
        }

        return active ?? Task.CompletedTask;
    }

    private void StartCollectionIfDue()
    {
        lock (_sync)
        {
            if (_activeCollection != null)
            {
                return;
            }

            var now = _timeProvider.GetTimestamp();
            if (_lastCollection != null &&
                _timeProvider.GetElapsedTime(_lastCollection.Value, now) < _collectionInterval)
            {
                return;
            }

            _activeCollection = Task.Run(CollectInBackgroundAsync);
        }
    }

    private async Task CollectInBackgroundAsync()
    {
        try
        {
            var collected = await GetDockerContainersAsync();
            Volatile.Write(ref _pendingContainers, collected);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Docker container collection failed; preserving previous server container state and backing off until next interval.");
        }
        finally
        {
            var completedAt = _timeProvider.GetTimestamp();
            lock (_sync)
            {
                _lastCollection = completedAt;
                _activeCollection = null;
            }
        }
    }

    public virtual async Task<ContainerInfo[]> GetDockerContainersAsync()
    {
        (int code, string output, string error) dockerCheck;
        try
        {
            dockerCheck = await commandService.RunCommandAsync(
                "docker",
                "--version",
                Path.GetTempPath(),
                timeout: DockerVersionTimeout,
                killTimeoutProcess: true);
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            logger.LogDebug(ex, "Docker binary was not found on this host.");
            return [];
        }

        if (dockerCheck.code != 0)
        {
            logger.LogDebug("Docker is not installed or not working.");
            return [];
        }

        // Do NOT pass -s here: computing writable layer sizes walks overlayfs on disk and can stall under heavy I/O.
        // Do NOT use spaces in the format string. If there are no spaces, it works better with some command runners.
        var psResult = await commandService.RunCommandAsync(
            "docker",
            "ps --format {{.ID}}|{{.Names}}|{{.Image}}|{{.State}}|{{.Status}}|{{.Ports}}|{{.RunningFor}}|{{.CreatedAt}} --no-trunc",
            Path.GetTempPath(),
            timeout: DockerPsTimeout,
            killTimeoutProcess: true);
        if (psResult.code != 0)
        {
            throw new InvalidOperationException($"docker ps failed with exit code {psResult.code}: {psResult.error}");
        }

        var containers = new List<ContainerInfo>();
        var lines = psResult.output.Replace("\r", "").Split("\n", StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            var parts = line.Split("|");
            if (parts.Length < 8)
            {
                logger.LogDebug("Failed to parse docker ps line: {Line}. Expected at least 8 parts but got {Length}.", line, parts.Length);
                continue;
            }

            var createdTimeStr = parts[7];
            // Example: 2024-05-22 14:12:57 +0800 CST
            if (!DateTime.TryParse(createdTimeStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out var createdTime))
            {
                // Fallback: try to parse the first 19 characters (yyyy-MM-dd HH:mm:ss)
                if (createdTimeStr.Length >= 19 && DateTime.TryParseExact(createdTimeStr[..19], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fallbackTime))
                {
                    createdTime = fallbackTime;
                }
                else
                {
                    createdTime = DateTime.MinValue;
                }
            }

            var status = parts[4];
            var hasHealthCheck = status.Contains("(healthy)") || status.Contains("(unhealthy)") || status.Contains("health: starting");

            containers.Add(new ContainerInfo
            {
                Id = parts[0],
                Name = parts[1].Split('.')[0],
                Image = parts[2].Split('@')[0].Trim(),
                State = parts[3],
                Status = status,
                Ports = parts[5],
                Uptime = parts[6],
                CreatedTime = createdTime,
                HasHealthCheck = hasHealthCheck,
                IsHealthy = hasHealthCheck ? status.Contains("(healthy)") : parts[3] == "running"
            });
        }

        if (containers.Count == 0)
        {
            return [];
        }

        await RefreshContainerSizesIfDueAsync();
        foreach (var container in containers)
        {
            if (_cachedSizes.TryGetValue(container.Id, out var size))
            {
                container.DiskUsage = size.DiskUsage;
                container.DiskUsageBytes = size.DiskUsageBytes;
                container.ImageSize = size.ImageSize;
                container.ImageSizeBytes = size.ImageSizeBytes;
            }
        }

        try
        {
            var statsResult = await commandService.RunCommandAsync(
                "docker",
                "stats --no-stream --format {{.ID}}|{{.CPUPerc}}|{{.MemUsage}}|{{.BlockIO}}|{{.NetIO}}",
                Path.GetTempPath(),
                timeout: DockerStatsTimeout,
                killTimeoutProcess: true);
            if (statsResult.code == 0)
            {
                var statsLines = statsResult.output.Replace("\r", "").Split("\n", StringSplitOptions.RemoveEmptyEntries);
                foreach (var statsLine in statsLines)
                {
                    var parts = statsLine.Split("|");
                    if (parts.Length < 5) continue;

                    var container = containers.FirstOrDefault(c => c.Id.StartsWith(parts[0], StringComparison.Ordinal));
                    if (container != null)
                    {
                        if (double.TryParse(parts[1].Replace("%", ""), CultureInfo.InvariantCulture, out var cpu))
                        {
                            container.CpuPercentage = cpu;
                        }

                        // MemUsage contains both usage and limit in format "usage / limit"
                        var memUsageAndLimit = parts[2];
                        container.MemoryUsage = DockerNumberProcessor.ParseDockerSize(memUsageAndLimit);
                        if (memUsageAndLimit.Contains('/'))
                        {
                            var limitPart = memUsageAndLimit.Split('/')[1].Trim();
                            container.MemoryLimit = DockerNumberProcessor.ParseDockerSize(limitPart);
                        }

                        container.BlockIo = parts[3];
                        if (parts[3].Contains('/'))
                        {
                            var ioParts = parts[3].Split('/');
                            container.BlockIoRead = DockerNumberProcessor.ParseDockerSize(ioParts[0].Trim());
                            container.BlockIoWrite = DockerNumberProcessor.ParseDockerSize(ioParts[1].Trim());
                        }

                        container.NetIo = parts[4];
                        if (parts[4].Contains('/'))
                        {
                            var netParts = parts[4].Split('/');
                            container.NetIoIn = DockerNumberProcessor.ParseDockerSize(netParts[0].Trim());
                            container.NetIoOut = DockerNumberProcessor.ParseDockerSize(netParts[1].Trim());
                        }
                    }
                }
            }
            else
            {
                logger.LogWarning("docker stats failed with exit code {Code}. Error: {Error}", statsResult.code, statsResult.error);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "docker stats timed out or failed; returning container inventory without fresh resource stats.");
        }

        return containers.ToArray();
    }

    private async Task RefreshContainerSizesIfDueAsync()
    {
        var now = _timeProvider.GetTimestamp();
        if (_lastSizeCollection != null &&
            _timeProvider.GetElapsedTime(_lastSizeCollection.Value, now) < _sizeCollectionInterval)
        {
            return;
        }

        try
        {
            var sizeResult = await commandService.RunCommandAsync(
                "docker",
                "ps -s --format {{.ID}}|{{.Size}} --no-trunc",
                Path.GetTempPath(),
                timeout: DockerSizeTimeout,
                killTimeoutProcess: true);

            if (sizeResult.code != 0)
            {
                logger.LogWarning("docker ps -s failed with exit code {Code}. Error: {Error}", sizeResult.code, sizeResult.error);
                return;
            }

            var updated = new Dictionary<string, ContainerSizeSnapshot>(StringComparer.Ordinal);
            var lines = sizeResult.output.Replace("\r", "").Split("\n", StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                var parts = line.Split('|', 2);
                if (parts.Length < 2 || string.IsNullOrWhiteSpace(parts[0]))
                {
                    continue;
                }

                updated[parts[0]] = ParseSizeField(parts[1]);
            }

            _cachedSizes = updated;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "docker ps -s timed out or failed; keeping cached container sizes until next 30-minute window.");
        }
        finally
        {
            _lastSizeCollection = _timeProvider.GetTimestamp();
        }
    }

    private static ContainerSizeSnapshot ParseSizeField(string sizePart)
    {
        var diskUsage = sizePart;
        var imageSize = string.Empty;
        if (sizePart.Contains(" (virtual "))
        {
            var sizeParts = sizePart.Split(" (virtual ");
            diskUsage = sizeParts[0];
            imageSize = sizeParts[1].TrimEnd(')');
        }

        return new ContainerSizeSnapshot(
            diskUsage,
            DockerNumberProcessor.ParseDockerSize(diskUsage),
            imageSize,
            DockerNumberProcessor.ParseDockerSize(imageSize));
    }

    private readonly record struct ContainerSizeSnapshot(
        string DiskUsage,
        long DiskUsageBytes,
        string ImageSize,
        long ImageSizeBytes);
}
