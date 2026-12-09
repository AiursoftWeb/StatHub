using System.Diagnostics.CodeAnalysis;
using Aiursoft.AiurObserver;
using Aiursoft.AiurObserver.Command;
using Aiursoft.StatHub.SDK.Models;
using Microsoft.Extensions.Logging;

namespace Aiursoft.StatHub.Client.Services;

[ExcludeFromCodeCoverage] // This class is not a part of our test.
public class ServerMonitor(
    AgentChannelService agentChannelService,
    LongCommandRunner commandService,
    ReportingWatchdog watchdog,
    NvidiaGpuReader gpuReader,
    ILogger<ServerMonitor> logger)
{
    private static readonly TimeSpan WatchdogCheckInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DstatRestartDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan AbortGracePeriod = TimeSpan.FromSeconds(5);

    private readonly object _dstatCtsLock = new();
    private ISubscription? _subscription;
    private CancellationTokenSource? _activeDstatCts;
    private string? _watchdogAbortReason;

    public async Task MonitorServerAsync(CancellationToken cancellationToken, bool onlyOneTrigger = false)
    {
        using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var hardExitCts = new CancellationTokenSource();
        Task? watchdogTask = null;

        try
        {
            logger.LogInformation("Starting to monitor server...");
            watchdog.Start();
            await agentChannelService.StartAsync();

            if (!onlyOneTrigger)
            {
                watchdogTask = RunWatchdogLoopAsync(monitorCts, hardExitCts.Token);
            }

            var args = "--cpu --mem --disk --net --load --nocolor --noheaders";
            if (onlyOneTrigger)
            {
                args += " 1 1";
            }

            while (!monitorCts.IsCancellationRequested)
            {
                _subscription?.Unsubscribe();
                _subscription = commandService
                    .Output
                    .Filter(t => !string.IsNullOrWhiteSpace(t))
                    .Filter(t => !t.StartsWith("----", StringComparison.Ordinal))
                    .Filter(t => !t.StartsWith("usr", StringComparison.Ordinal))
                    .Map(t => t.Replace("|", " "))
                    .Filter(t => t.Split(" ", StringSplitOptions.RemoveEmptyEntries).Length >= 16)
                    .Pipe(t => { logger.LogTrace("Received dstat metrics: {Trace}.", t); })
                    .Map(t => gpuReader.Capture(PressureReader.Capture(new DstatResult(t))))
                    .Pipe(_ => { watchdog.RecordDstatSample(); })
                    .Aggregate(10) // Aggregate 10 results into one array.
                    .Throttle(TimeSpan.FromSeconds(9)) // Max speed is every 9 seconds one request.
                    .InNewThread(e => { logger.LogCritical(e, "Failed to submit to server."); })
                    .Pipe(result => { logger.LogTrace("Sending {Count} metrics.", result.Length); })
                    .Subscribe(agentChannelService);

                var restartedByWatchdog = false;
                using var dstatCts = CancellationTokenSource.CreateLinkedTokenSource(monitorCts.Token);
                SetActiveDstatCts(dstatCts);
                try
                {
                    await commandService.Run("dstat", args, Directory.GetCurrentDirectory(), dstatCts.Token);
                }
                catch (OperationCanceledException) when (monitorCts.IsCancellationRequested)
                {
                    break;
                }
                catch (OperationCanceledException)
                {
                    restartedByWatchdog = true;
                }
                catch (Exception ex) when (!onlyOneTrigger)
                {
                    logger.LogWarning(ex, "dstat failed unexpectedly; restarting in {DelaySeconds}s...", DstatRestartDelay.TotalSeconds);
                    restartedByWatchdog = true;
                }
                finally
                {
                    ClearActiveDstatCts(dstatCts);
                }

                if (onlyOneTrigger || monitorCts.IsCancellationRequested)
                {
                    break;
                }

                if (!restartedByWatchdog)
                {
                    logger.LogWarning("dstat exited unexpectedly; restarting in {DelaySeconds}s...", DstatRestartDelay.TotalSeconds);
                }

                try
                {
                    await Task.Delay(DstatRestartDelay, monitorCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            var abortReason = Volatile.Read(ref _watchdogAbortReason);
            if (abortReason != null)
            {
                throw new TimeoutException($"Reporting watchdog aborted StatHub.Client: {abortReason}");
            }
        }
        finally
        {
            await hardExitCts.CancelAsync();
            await monitorCts.CancelAsync();
            if (watchdogTask != null)
            {
                try
                {
                    await watchdogTask;
                }
                catch (OperationCanceledException)
                {
                    // Normal shutdown.
                }
            }

            _subscription?.Unsubscribe();
            agentChannelService.Stop();
        }
    }

    private async Task RunWatchdogLoopAsync(CancellationTokenSource monitorCts, CancellationToken hardExitToken)
    {
        using var timer = new PeriodicTimer(WatchdogCheckInterval);
        while (await timer.WaitForNextTickAsync(monitorCts.Token))
        {
            var decision = watchdog.Evaluate(
                agentChannelService.IsConnected,
                agentChannelService.TimeSinceLastSuccessfulReport,
                agentChannelService.CurrentReportElapsed);

            switch (decision.Action)
            {
                case WatchdogAction.None:
                    break;
                case WatchdogAction.RestartDstat:
                    logger.LogWarning("Reporting watchdog restarting dstat: {Reason}", decision.Reason);
                    CancelActiveDstat();
                    break;
                case WatchdogAction.ReconnectWebSocket:
                    logger.LogWarning("Reporting watchdog reconnecting WebSocket: {Reason}", decision.Reason);
                    agentChannelService.ForceReconnect();
                    break;
                case WatchdogAction.AbortProcess:
                    logger.LogCritical("Reporting watchdog aborting monitor so systemd can restart the agent: {Reason}", decision.Reason);
                    Volatile.Write(ref _watchdogAbortReason, decision.Reason);
                    _ = ForceExitIfGracefulShutdownHangsAsync(hardExitToken);
                    await monitorCts.CancelAsync();
                    return;
            }
        }
    }

    private async Task ForceExitIfGracefulShutdownHangsAsync(CancellationToken hardExitToken)
    {
        try
        {
            await Task.Delay(AbortGracePeriod, hardExitToken);
            logger.LogCritical("Graceful shutdown did not complete within {Seconds}s after watchdog abort; forcing process exit.", AbortGracePeriod.TotalSeconds);
            Environment.Exit(1);
        }
        catch (OperationCanceledException)
        {
            // Graceful shutdown completed in time.
        }
    }

    private void SetActiveDstatCts(CancellationTokenSource cts)
    {
        lock (_dstatCtsLock)
        {
            _activeDstatCts = cts;
        }
    }

    private void ClearActiveDstatCts(CancellationTokenSource cts)
    {
        lock (_dstatCtsLock)
        {
            if (_activeDstatCts == cts)
            {
                _activeDstatCts = null;
            }
        }
    }

    private void CancelActiveDstat()
    {
        lock (_dstatCtsLock)
        {
            try
            {
                _activeDstatCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already finished.
            }
        }
    }
}
