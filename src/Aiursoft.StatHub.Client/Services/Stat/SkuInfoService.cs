using System.Globalization;
using Aiursoft.Canon;
using Aiursoft.CSTools.Services;
using Aiursoft.StatHub.SDK.Models;
using Microsoft.Extensions.Logging;

namespace Aiursoft.StatHub.Client.Services.Stat;

public class SkuInfoService(
    CacheService cacheService,
    CommandService commandService,
    ILogger<SkuInfoService> logger,
    TimeProvider? timeProvider = null)
{
    public static readonly TimeSpan NprocTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DfTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan DiskSuccessCacheDuration = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DiskFailureBackoffDuration = TimeSpan.FromSeconds(60);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _diskGate = new(1, 1);
    private DiskSpaceInfo[] _lastKnownDisks = [];
    private long? _lastDiskRefreshAt;
    private TimeSpan _diskCacheDuration = DiskSuccessCacheDuration;

    public Task<int> GetCpuCores()
    {
        return cacheService.RunWithCache("cpu-cores", async () =>
        {
            try
            {
                // In docker, this will return the number of cores of the host machine.
                var commandResult = await commandService.RunCommandAsync(
                    "nproc",
                    "",
                    Path.GetTempPath(),
                    timeout: NprocTimeout,
                    killTimeoutProcess: true);
                if (commandResult.code == 0 &&
                    int.TryParse(commandResult.output.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var cores) &&
                    cores > 0)
                {
                    return cores;
                }

                logger.LogWarning("nproc returned code {Code}; falling back to Environment.ProcessorCount.", commandResult.code);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "nproc timed out or failed; falling back to Environment.ProcessorCount.");
            }

            return Environment.ProcessorCount;
        }, cachedMinutes: _ => TimeSpan.FromDays(1));
    }

    public Task<int> GetTotalRamInGb()
    {
        return cacheService.RunWithCache("total-ram", async () =>
        {
            // In docker, this will return the total ram of the host machine.
            var mem = await File.ReadAllTextAsync("/proc/meminfo");
            var totalRam = mem
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .First(t => t.StartsWith("MemTotal", StringComparison.Ordinal))
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];
            var totalRamInGb = double.Parse(totalRam, CultureInfo.InvariantCulture) / 1024 / 1024;

            // Hack here. Because 16 GB ram will be 15.6 GB in Linux.
            var totalRamInGbInt = Math.Ceiling(totalRamInGb);
            return (int)totalRamInGbInt;
        }, cachedMinutes: _ => TimeSpan.FromDays(1));
    }

    public async Task<DiskSpaceInfo[]> GetDisksSpace()
    {
        await _diskGate.WaitAsync();
        try
        {
            var now = _timeProvider.GetTimestamp();
            if (_lastDiskRefreshAt != null &&
                _timeProvider.GetElapsedTime(_lastDiskRefreshAt.Value, now) < _diskCacheDuration)
            {
                return _lastKnownDisks;
            }

            try
            {
                // In docker, this will return the disks space of the host machine if the host's / is mounted to the container's /.
                var dfResult = await commandService.RunCommandAsync(
                    "df",
                    "-PT",
                    Path.GetTempPath(),
                    timeout: DfTimeout,
                    killTimeoutProcess: true);
                if (dfResult.code != 0)
                {
                    logger.LogWarning("df -PT failed with exit code {Code}; preserving last known disk usage.", dfResult.code);
                    _lastDiskRefreshAt = _timeProvider.GetTimestamp();
                    _diskCacheDuration = DiskFailureBackoffDuration;
                    return _lastKnownDisks;
                }

                var lines = dfResult.output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1);
                var results = new List<DiskSpaceInfo>();
                foreach (var line in lines)
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 7) continue;

                    var type = parts[1];
                    var mountedOn = parts[6];

                    if (type is "tmpfs" or "devtmpfs" or "overlay" or "vfat" or "squashfs" or "iso9660" or "efivarfs")
                    {
                        continue;
                    }

                    if (!long.TryParse(parts[2], CultureInfo.InvariantCulture, out var totalBlocks) ||
                        !long.TryParse(parts[3], CultureInfo.InvariantCulture, out var usedBlocks))
                    {
                        continue;
                    }

                    results.Add(new DiskSpaceInfo
                    {
                        Name = mountedOn,
                        Total = totalBlocks / 1024.0 / 1024.0,
                        Used = usedBlocks / 1024.0 / 1024.0
                    });
                }

                _lastKnownDisks = results.OrderBy(r => r.Name, StringComparer.Ordinal).ToArray();
                _lastDiskRefreshAt = _timeProvider.GetTimestamp();
                _diskCacheDuration = DiskSuccessCacheDuration;
                return _lastKnownDisks;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "df -PT timed out or failed; preserving last known disk usage.");
                _lastDiskRefreshAt = _timeProvider.GetTimestamp();
                _diskCacheDuration = DiskFailureBackoffDuration;
                return _lastKnownDisks;
            }
        }
        finally
        {
            _diskGate.Release();
        }
    }
}
