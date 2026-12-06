using System.Collections.Concurrent;
using System.Net.WebSockets;
using Aiursoft.Canon.BackgroundJobs;
using Aiursoft.StatHub.Controllers;
using Aiursoft.StatHub.Data;
using Aiursoft.StatHub.SDK.AddressModels;
using Aiursoft.StatHub.SDK.Models;
using Aiursoft.StatHub.Services;
using Aiursoft.StatHub.Services.MetricsExport;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;

namespace Aiursoft.StatHub.Tests.IntegrationTests;

[TestClass]
public class AgentChannelRpcErrorLoggingTests : TestBase
{
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Enqueue((logLevel, formatter(state, exception), exception));
    }

    private (AgentChannelController Controller, Agent Agent, CapturingLogger<AgentChannelController> Logger, CancellationTokenSource RequestAborted) CreateController()
    {
        var sp = Server!.Services;
        var db = sp.GetRequiredService<InMemoryDatabase>();
        var agent = db.GetOrAddClient($"rpc-log-test-{Guid.NewGuid():N}");
        agent.CountryCode = "US"; // skip async geolocation lookup

        var logger = new CapturingLogger<AgentChannelController>();
        var controller = new AgentChannelController(
            db,
            sp.GetRequiredService<MetricsExportBuffer>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<BackgroundJobRegistry>(),
            sp.GetRequiredService<IpGeolocationService>(),
            logger);

        var requestAborted = new CancellationTokenSource();
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { RequestAborted = requestAborted.Token }
        };
        return (controller, agent, logger, requestAborted);
    }

    private static JsonRpcMessage CreateMetricsMessage() => new()
    {
        Id = "rpc-1",
        Method = "metrics",
        Params = JToken.FromObject(new MetricsAddressModel
        {
            Hostname = "test-host",
            CpuCores = 4,
            Stats = []
        })
    };

    [TestMethod]
    public async Task RequestAbortedCancellationLogsInformationNotError()
    {
        var (controller, agent, logger, requestAborted) = CreateController();
        using var _ = requestAborted;

        await controller.HandleRpcMessage(agent, CreateMetricsMessage(), _ =>
        {
            requestAborted.Cancel();
            throw new TaskCanceledException("A task was canceled.");
        });

        Assert.IsTrue(logger.Entries.Any(e => e.Level == LogLevel.Information));
        Assert.IsFalse(logger.Entries.Any(e => e.Level >= LogLevel.Warning));
    }

    [TestMethod]
    public async Task SendTimeoutCancellationLogsWarningNotError()
    {
        var (controller, agent, logger, requestAborted) = CreateController();
        using var _ = requestAborted;

        await controller.HandleRpcMessage(agent, CreateMetricsMessage(), _ =>
            throw new TaskCanceledException("A task was canceled."));

        Assert.IsTrue(logger.Entries.Any(e => e.Level == LogLevel.Warning));
        Assert.IsFalse(logger.Entries.Any(e => e.Level >= LogLevel.Error));
    }

    [TestMethod]
    [DataRow("io")]
    [DataRow("ws")]
    public async Task ConnectionClosedExceptionsLogWarningNotError(string kind)
    {
        var (controller, agent, logger, requestAborted) = CreateController();
        using var _ = requestAborted;

        await controller.HandleRpcMessage(agent, CreateMetricsMessage(), _ =>
        {
            if (kind == "io")
                throw new IOException("The agent connection closed during send.");
            throw new WebSocketException("The remote party closed the WebSocket connection.");
        });

        Assert.IsTrue(logger.Entries.Any(e => e.Level == LogLevel.Warning));
        Assert.IsFalse(logger.Entries.Any(e => e.Level >= LogLevel.Error));
    }

    [TestMethod]
    public async Task UnexpectedExceptionStillLogsError()
    {
        var (controller, agent, logger, requestAborted) = CreateController();
        using var _ = requestAborted;

        await controller.HandleRpcMessage(agent, CreateMetricsMessage(), _ =>
            throw new InvalidOperationException("Unexpected server bug"));

        Assert.IsTrue(logger.Entries.Any(e => e.Level == LogLevel.Error));
    }
}
