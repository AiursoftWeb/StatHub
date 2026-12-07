using Aiursoft.AiurObserver;
using Aiursoft.StatHub.Client.Services.Stat;
using Aiursoft.StatHub.SDK.AddressModels;
using Aiursoft.StatHub.SDK.Models;
using Microsoft.Extensions.Logging;

namespace Aiursoft.StatHub.Client.Services;

public class AgentChannelService(
    MotdService motdService,
    ClientIdService clientIdService,
    SkuInfoService skuInfoService,
    OsInfoService osInfoService,
    KernelVersionService kernelVersionService,
    ExpensiveProcessService expensiveProcessService,
    VersionService versionService,
    HostnameService hostnameService,
    BootTimeService bootTimeService,
    DockerService dockerService,
    SshKeyService sshKeyService,
    UfwService ufwService,
    AgentChannelConnection connection,
    ILogger<AgentChannelService> logger,
    TimeProvider? timeProvider = null)
    : IConsumer<DstatResult[]>
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly CancellationTokenSource _cts = new();
    private int _isReporting;
    private long _reportStartedAt;
    private int _hasSuccessfulReport;
    private long _lastSuccessfulReportAt;

    public bool IsConnected => connection.IsConnected;

    public TimeSpan? TimeSinceLastSuccessfulReport =>
        Volatile.Read(ref _hasSuccessfulReport) == 1
            ? _timeProvider.GetElapsedTime(Volatile.Read(ref _lastSuccessfulReportAt))
            : null;

    public TimeSpan? CurrentReportElapsed
    {
        get
        {
            if (Volatile.Read(ref _isReporting) == 0) return null;
            var startedAt = Volatile.Read(ref _reportStartedAt);
            return startedAt == 0 ? null : _timeProvider.GetElapsedTime(startedAt);
        }
    }

    public void ForceReconnect() => connection.ForceReconnect();

    public void Stop() => _cts.Cancel();

    public async Task StartAsync()
    {
        var clientId = await clientIdService.GetClientId();
        _ = Task.Run(() => connection.RunAsync(clientId, _cts.Token), _cts.Token);
    }

    public async Task Consume(DstatResult[] items)
    {
        if (!connection.IsConnected)
        {
            logger.LogWarning("Skipping metrics submission because WebSocket is not connected.");
            return;
        }

        if (Interlocked.CompareExchange(ref _isReporting, 1, 0) != 0)
        {
            logger.LogWarning("Skipping metrics submission because a previous report is still in progress.");
            return;
        }

        Volatile.Write(ref _reportStartedAt, _timeProvider.GetTimestamp());
        try
        {
            var metrics = await GatherMetrics(items);
            if (await connection.SendMetricsAsync(metrics, _cts.Token))
            {
                Volatile.Write(ref _lastSuccessfulReportAt, _timeProvider.GetTimestamp());
                Volatile.Write(ref _hasSuccessfulReport, 1);
                dockerService.AcknowledgeContainers(metrics.Containers);
                logger.LogInformation("Metrics acknowledged by server via AiurObserver WebSocket.");
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error gathering or sending metrics.");
        }
        finally
        {
            Volatile.Write(ref _reportStartedAt, 0);
            Volatile.Write(ref _isReporting, 0);
        }
    }

    private async Task<MetricsAddressModel> GatherMetrics(DstatResult[] statResults)
    {
        var bootTime = await bootTimeService.GetBootTimeAsync();
        var hostname = await hostnameService.GetHostnameAsync();
        var version = versionService.GetAppVersion();
        var expensiveProcess = await expensiveProcessService.GetExpensiveProcessAsync();
        var osName = await osInfoService.GetOsInfoAsync();
        var kernelVersion = await kernelVersionService.GetKernelVersionAsync();
        var cpuCores = await skuInfoService.GetCpuCores();
        var totalRam = await skuInfoService.GetTotalRamInGb();
        var disks = await skuInfoService.GetDisksSpace();
        var rootDisk = disks.FirstOrDefault(d => d.Name == "/") ?? disks.FirstOrDefault();
        var totalRoot = rootDisk?.Total ?? 0;
        var usedRoot = rootDisk?.Used ?? 0;
        var clientId = await clientIdService.GetClientId();
        var motd = await motdService.GetMotdFirstLine();
        var containers = await dockerService.GetContainersForReportAsync();
        var sshKeys = await sshKeyService.GetSshKeysAsync();
        var ufwStatus = await ufwService.GetUfwStatusAsync();

        return new MetricsAddressModel
        {
            ClientId = clientId,
            Hostname = hostname,
            BootTime = bootTime,
            Version = version,
            Process = expensiveProcess,
            OsName = osName,
            KernelVersion = kernelVersion,
            CpuCores = cpuCores,
            RamInGb = totalRam,
            UsedRoot = usedRoot,
            TotalRoot = totalRoot,
            Disks = disks,
            Motd = motd,
            Stats = statResults,
            Containers = containers,
            SshKeys = sshKeys,
            UfwStatus = ufwStatus
        };
    }
}
