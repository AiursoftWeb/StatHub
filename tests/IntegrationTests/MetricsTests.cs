// ReSharper disable all
using System.Net;
using System.Net.WebSockets;
using System.Text;
using Aiursoft.StatHub.Controllers;
using Aiursoft.StatHub.Data;
using Aiursoft.StatHub.Entities;
using Aiursoft.StatHub.Entities.MetricsExport;
using Aiursoft.StatHub.SDK.Models;
using Aiursoft.StatHub.Services.Monitoring;
using Aiursoft.StatHub.Services.MetricsExport;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Aiursoft.StatHub.SDK.AddressModels;

namespace Aiursoft.StatHub.Tests.IntegrationTests;

[TestClass]
public class MetricsTests : TestBase
{
    [TestMethod]
    public async Task SparseDockerReportsPreserveContainersWhileHostMetricsContinue()
    {
        GetService<IOptions<MetricsExportOptions>>().Value.Enabled = true;
        var clientId = Guid.NewGuid().ToString();
        using var ws = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await ws.ConnectAsync(new Uri($"ws://localhost:{Port}/api/agent/channel?clientId={clientId}"), timeout.Token);
        var reports = 0;
        async Task Report(ContainerInfo[]? containers, bool explicitNull = false)
        {
            var payload = JObject.FromObject(new MetricsAddressModel
            {
                ClientId = clientId,
                Hostname = $"host-report-{++reports}",
                CpuCores = 4,
                Stats = Enumerable.Range(0, 10)
                    .Select(_ => new DstatResult("0 0 100 0 0 100M 700M 0 0 0 0 0 0 0.0 0.0 0.0")).ToArray(),
                Containers = containers
            });
            if (explicitNull) payload["containers"] = JValue.CreateNull();
            var message = new JsonRpcMessage { Method = "metrics", Id = $"report-{reports}", Params = payload };
            await ws.SendAsync(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(message)), WebSocketMessageType.Text, true, timeout.Token);
            var buffer = new byte[4096];
            var result = await ws.ReceiveAsync(buffer, timeout.Token);
            var ack = JsonConvert.DeserializeObject<JsonRpcMessage>(Encoding.UTF8.GetString(buffer, 0, result.Count));
            Assert.IsNotNull(ack);
            Assert.AreEqual("metrics-ack", ack.Method);
            Assert.AreEqual(message.Id, ack.Id);
        }

        await Report([new ContainerInfo { Id = "one", Name = "original" }]);
        var agent = GetService<InMemoryDatabase>().GetClient(clientId)!;
        for (var report = 1; report < 12; report++)
        {
            await Report(null);
            Assert.AreEqual("original", agent.Containers.Single().Name);
            Assert.AreEqual($"host-report-{reports}", agent.Hostname);
        }

        await Report(null, explicitNull: true);
        Assert.AreEqual("original", agent.Containers.Single().Name);
        await Report([new ContainerInfo { Id = "two", Name = "replacement" }]);
        Assert.AreEqual("replacement", agent.Containers.Single().Name);
        await Report([]);
        Assert.AreEqual(0, agent.Containers.Count);
        await Report(null);
        Assert.AreEqual(0, agent.Containers.Count);
        Assert.AreEqual(reports * 10, GetService<MetricsExportBuffer>().Count);
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", timeout.Token);
    }

    [TestMethod]
    public async Task TestSubmitMetricsAndDisplay()
    {
        GetService<IOptions<MetricsExportOptions>>().Value.Enabled = true;
        var clientId = Guid.NewGuid().ToString();
        var hostname = "test-host";
        var kernelVersion = "6.8.0-test-kernel";
        var osName = "Test OS";
        
        var metricsPayload = new
        {
            clientId,
            hostname,
            bootTime = DateTime.UtcNow.AddDays(-1),
            version = "1.0.0",
            process = "test-process",
            osName,
            kernelVersion,
            cpuCores = 4,
            ramInGb = 8,
            usedRoot = 20,
            totalRoot = 100,
            motd = "Test MOTD",
            stats = Enumerable.Range(0, 10).Select(_ => new DstatResult("0 0 100 0 0 100M 700M 0 0 0 0 0 0 0.0 0.0 0.0")
            {
                Pressure = new PressureInfo(12.5, 2.5, 6.5)
            }).ToArray(),
            containers = new[]
            {
                new 
                {
                    id = "container-id-1234567890",
                    name = "test-container",
                    image = "test-image",
                    state = "running",
                    status = "Up 1 hour",
                    cpuPercentage = 1.5,
                    memoryUsage = 1024L * 1024 * 10,
                    memoryLimit = 1024L * 1024 * 100,
                    uptime = "1 hour",
                    ports = "80/tcp",
                    isHealthy = true
                }
            }
        };

        var rpcMessage = new
        {
            jsonrpc = "2.0",
            method = "metrics",
            id = "metrics-acceptance",
            @params = metricsPayload
        };

        using (var ws = new ClientWebSocket())
        {
            await ws.ConnectAsync(new Uri($"ws://localhost:{Port}/api/agent/channel?clientId={clientId}"), CancellationToken.None);
            var json = JsonConvert.SerializeObject(rpcMessage);
            var bytes = Encoding.UTF8.GetBytes(json);
            await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
            
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var ackBuffer = new byte[4096];
            var ackResult = await ws.ReceiveAsync(ackBuffer, timeout.Token);
            var acknowledgement = JsonConvert.DeserializeObject<JsonRpcMessage>(Encoding.UTF8.GetString(ackBuffer, 0, ackResult.Count));
            Assert.IsNotNull(acknowledgement);
            Assert.AreEqual("metrics-ack", acknowledgement.Method);
            Assert.AreEqual("metrics-acceptance", acknowledgement.Id);
            Assert.IsTrue(GetService<MonitoringCoordinator>().Snapshot().Any(state => state.ClientId == clientId));
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None);
        }

        var export = GetService<MetricsExportBuffer>();
        Assert.AreEqual(10, export.Count);
        await export.FlushAsync(batch =>
        {
            Assert.AreEqual(10, batch.Count);
            Assert.IsTrue(batch.All(sample => sample.ClientId == clientId && sample.Hostname == hostname));
            Assert.IsTrue(batch.All(sample => sample.HasSampleTime && sample.CpuIdl == 100));
            Assert.IsTrue(batch.All(sample => sample.PressureCpu == 12.5 && sample.PressureMemory == 2.5 && sample.PressureIo == 6.5));
            Assert.IsTrue(batch.All(sample => sample.GpuUtilization == null && sample.GpuMemoryUsed == null && sample.GpuMemoryTotal == null && sample.GpuCount == null));
            Assert.AreEqual(10, batch.Select(sample => sample.SampleId).Distinct().Count());
            return Task.CompletedTask;
        });

        // Now check if it's in the database
        var database = GetService<InMemoryDatabase>();
        var agent = database.GetClient(clientId);
        Assert.IsNotNull(agent);
        Assert.AreEqual(kernelVersion, agent.KernelVersion);
        Assert.AreEqual(1, agent.Containers.Count);
        Assert.AreEqual("test-container", agent.Containers[0].Name);

        // Now check if it's displayed on the details page.
        await LoginAsAdmin();
        
        var detailsResponse = await Http.GetAsync($"/Dashboard/Details/{clientId}");
        detailsResponse.EnsureSuccessStatusCode();
        var detailsHtml = await detailsResponse.Content.ReadAsStringAsync();
        Assert.IsTrue(detailsHtml.Contains(kernelVersion));
        Assert.IsTrue(detailsHtml.Contains("Resource pressure"));
        Assert.IsTrue(detailsHtml.Contains("12.5"));
        Assert.IsTrue(detailsHtml.Contains("test-container"));
        Assert.IsTrue(detailsHtml.Contains("test-image"));
        Assert.IsTrue(detailsHtml.Contains("data-sort=\"10485760\"")); // 10MB in bytes
        Assert.IsFalse(detailsHtml.Contains("SendCommand"));
        Assert.IsFalse(detailsHtml.Contains("Execute Command"));
        Assert.IsFalse(detailsHtml.Contains("id=\"gpuChart\""));
        Assert.IsFalse(detailsHtml.Contains("id=\"gpuMemChart\""));
    }

    [TestMethod]
    public async Task GpuMetricsDisplayExportAndStreamEndToEnd()
    {
        GetService<IOptions<MetricsExportOptions>>().Value.Enabled = true;
        var gpuClientId = Guid.NewGuid().ToString();
        var cpuClientId = Guid.NewGuid().ToString();
        const long gib = 1024L * 1024 * 1024;
        var gpuInfo = new GpuInfo(87.5, 22 * gib, 24 * gib, "NVIDIA GeForce RTX 3090", Count: 2, IsUnifiedMemory: false);

        async Task SendMetricsAsync(string clientId, string hostname, GpuInfo? gpu, string rpcId)
        {
            using var ws = new ClientWebSocket();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ws.ConnectAsync(new Uri($"ws://localhost:{Port}/api/agent/channel?clientId={clientId}"), timeout.Token);
            var payload = new
            {
                jsonrpc = "2.0",
                method = "metrics",
                id = rpcId,
                @params = new
                {
                    clientId,
                    hostname,
                    bootTime = DateTime.UtcNow.AddDays(-1),
                    version = "10.1.2",
                    osName = "Ubuntu 24.04",
                    cpuCores = 16,
                    ramInGb = 64,
                    usedRoot = 40,
                    totalRoot = 500,
                    stats = new[]
                    {
                        new DstatResult("0 0 100 0 0 100M 700M 0 0 0 0 0 0 0.0 0.0 0.0")
                        {
                            Pressure = new PressureInfo(0.1, 0.1, 0.1),
                            Gpu = gpu
                        }
                    }
                }
            };
            await ws.SendAsync(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(payload)), WebSocketMessageType.Text, true, timeout.Token);
            var ackBuffer = new byte[4096];
            var ackResult = await ws.ReceiveAsync(ackBuffer, timeout.Token);
            var ack = JsonConvert.DeserializeObject<JsonRpcMessage>(Encoding.UTF8.GetString(ackBuffer, 0, ackResult.Count));
            Assert.IsNotNull(ack);
            Assert.AreEqual("metrics-ack", ack.Method);
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", timeout.Token);
        }

        await SendMetricsAsync(gpuClientId, "gpu-node", gpuInfo, "gpu-1");
        await SendMetricsAsync(cpuClientId, "cpu-node", null, "cpu-1");

        // ClickHouse export buffer captures GPU metrics for GPU host and NULL for CPU-only host.
        var export = GetService<MetricsExportBuffer>();
        Assert.AreEqual(2, export.Count);
        await export.FlushAsync(batch =>
        {
            var gpuSample = batch.Single(s => s.ClientId == gpuClientId);
            Assert.AreEqual(87.5, gpuSample.GpuUtilization);
            Assert.AreEqual(22 * gib, gpuSample.GpuMemoryUsed);
            Assert.AreEqual(24 * gib, gpuSample.GpuMemoryTotal);
            Assert.AreEqual(2, gpuSample.GpuCount);

            var cpuSample = batch.Single(s => s.ClientId == cpuClientId);
            Assert.IsNull(cpuSample.GpuUtilization);
            Assert.IsNull(cpuSample.GpuMemoryUsed);
            Assert.IsNull(cpuSample.GpuMemoryTotal);
            Assert.IsNull(cpuSample.GpuCount);
            return Task.CompletedTask;
        });

        // High GPU/VRAM usage must not trigger Warning or Critical health status.
        var gpuAgent = GetService<InMemoryDatabase>().GetClient(gpuClientId)!;
        var healthStatus = gpuAgent.GetHealthReport().Status;
        Assert.AreNotEqual(AgentStatus.Warning, healthStatus);
        Assert.AreNotEqual(AgentStatus.Critical, healthStatus);

        await LoginAsAdmin();

        // Details page renders GPU info and charts for GPU host, and omits them for CPU-only host.
        var gpuDetailsHtml = await (await Http.GetAsync($"/Dashboard/Details/{gpuClientId}")).Content.ReadAsStringAsync();
        Assert.IsTrue(gpuDetailsHtml.Contains("NVIDIA GeForce RTX 3090"));
        Assert.IsTrue(gpuDetailsHtml.Contains("2x"));
        Assert.IsTrue(gpuDetailsHtml.Contains("id=\"gpuChart\""));
        Assert.IsTrue(gpuDetailsHtml.Contains("id=\"gpuMemChart\""));
        Assert.IsTrue(gpuDetailsHtml.Contains("startGpuChart(clientId)"));
        Assert.IsTrue(gpuDetailsHtml.Contains($"startGpuMemChart(clientId, {24 * gib})"));

        var cpuDetailsHtml = await (await Http.GetAsync($"/Dashboard/Details/{cpuClientId}")).Content.ReadAsStringAsync();
        Assert.IsFalse(cpuDetailsHtml.Contains("id=\"gpuChart\""));
        Assert.IsFalse(cpuDetailsHtml.Contains("id=\"gpuMemChart\""));

        // Dashboard index renders the GPU column when at least one host has a GPU.
        var indexHtml = await (await Http.GetAsync("/Dashboard/Index")).Content.ReadAsStringAsync();
        Assert.IsTrue(indexHtml.Contains("NVIDIA GeForce RTX 3090"));
        Assert.IsTrue(indexHtml.Contains("data-sort=\"87.5\""));
        Assert.IsTrue(indexHtml.Contains("data-sort=\"-1\""));

        // Real-time WebSocket endpoints /metrics/{id}/gpu.ws and /metrics/{id}/gpu-mem.ws stream values.
        using var gpuWs = new ClientWebSocket();
        gpuWs.Options.Cookies = Cookies;
        using var memWs = new ClientWebSocket();
        memWs.Options.Cookies = Cookies;
        using var wsTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await gpuWs.ConnectAsync(new Uri($"ws://localhost:{Port}/metrics/{gpuClientId}/gpu.ws"), wsTimeout.Token);
        await memWs.ConnectAsync(new Uri($"ws://localhost:{Port}/metrics/{gpuClientId}/gpu-mem.ws"), wsTimeout.Token);

        var nextGpu = new GpuInfo(91.5, 23 * gib, 24 * gib, "NVIDIA GeForce RTX 3090", Count: 2, IsUnifiedMemory: false);
        await gpuAgent.Stats.BroadcastAsync(new DstatResult("0 0 100 0 0 100M 700M 0 0 0 0 0 0 0.0 0.0 0.0")
        {
            Gpu = nextGpu
        });

        var recvBuf = new byte[1024];
        var gpuFrame = await gpuWs.ReceiveAsync(recvBuf, wsTimeout.Token);
        Assert.AreEqual("91.5", Encoding.UTF8.GetString(recvBuf, 0, gpuFrame.Count));

        var memFrame = await memWs.ReceiveAsync(recvBuf, wsTimeout.Token);
        Assert.AreEqual($"{23 * gib},{24 * gib}", Encoding.UTF8.GetString(recvBuf, 0, memFrame.Count));

        await gpuWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", wsTimeout.Token);
        await memWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", wsTimeout.Token);
    }

    [TestMethod]
    public async Task RemoteCommandExecutionEndpointsRemovedAndLegacyFramesIgnored()
    {
        var clientId = Guid.NewGuid().ToString();
        using var ws = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ws.ConnectAsync(new Uri($"ws://localhost:{Port}/api/agent/channel?clientId={clientId}"), timeout.Token);

        await LoginAsAdmin();
        var token = await GetAntiCsrfToken($"/Dashboard/Details/{clientId}");
        var sendResponse = await Http.PostAsync($"/Dashboard/SendCommand/{clientId}", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            { "commandText", "echo 'should-not-exist'" },
            { "__RequestVerificationToken", token }
        }));
        Assert.AreEqual(HttpStatusCode.NotFound, sendResponse.StatusCode);

        var cancelResponse = await Http.PostAsync($"/Dashboard/CancelCommand/{clientId}/{Guid.NewGuid()}", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            { "__RequestVerificationToken", token }
        }));
        Assert.AreEqual(HttpStatusCode.NotFound, cancelResponse.StatusCode);

        // Legacy agent output frames are ignored without breaking subsequent metrics reporting.
        foreach (var legacy in new object[]
        {
            new { jsonrpc = "2.0", method = "stdout-chunk", @params = new { id = Guid.NewGuid().ToString(), data = "ignored\n" } },
            new { jsonrpc = "2.0", method = "stderr-chunk", @params = new { id = Guid.NewGuid().ToString(), data = "ignored\n" } },
            new { jsonrpc = "2.0", method = "exec-done", @params = new { id = Guid.NewGuid().ToString(), exitCode = 0 } }
        })
        {
            await ws.SendAsync(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(legacy)), WebSocketMessageType.Text, true, timeout.Token);
        }

        var metricsPayload = JsonConvert.SerializeObject(new
        {
            jsonrpc = "2.0",
            method = "metrics",
            id = "after-legacy-frames",
            @params = new
            {
                clientId,
                hostname = "metrics-still-works",
                cpuCores = 2,
                stats = new[] { new DstatResult("0 0 100 0 0 100M 700M 0 0 0 0 0 0 0.0 0.0 0.0") }
            }
        });
        await ws.SendAsync(Encoding.UTF8.GetBytes(metricsPayload), WebSocketMessageType.Text, true, timeout.Token);
        var buffer = new byte[4096];
        var result = await ws.ReceiveAsync(buffer, timeout.Token);
        var ack = JsonConvert.DeserializeObject<JsonRpcMessage>(Encoding.UTF8.GetString(buffer, 0, result.Count));
        Assert.IsNotNull(ack);
        Assert.AreEqual("metrics-ack", ack.Method);
        Assert.AreEqual("after-legacy-frames", ack.Id);
        Assert.AreEqual("metrics-still-works", GetService<InMemoryDatabase>().GetClient(clientId)!.Hostname);
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", timeout.Token);
    }

    [TestMethod]
    public async Task ExcludedMetricsStillUpdateLiveStatsAndAlertObservation()
    {
        GetService<IOptions<MetricsExportOptions>>().Value.Enabled = true;
        var clientId = Guid.NewGuid().ToString();
        await GetService<MetricsExportBuffer>().ApplyPolicyAsync(new MetricsExportPolicy
        {
            Targets = [new MetricsExportTarget { ClientId = clientId, IsExcluded = true }]
        });
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://localhost:{Port}/api/agent/channel?clientId={clientId}"), CancellationToken.None);
        var payload = JsonConvert.SerializeObject(new
        {
            jsonrpc = "2.0", method = "metrics", id = "excluded-metrics",
            @params = new
            {
                clientId, hostname = "excluded-live-host", cpuCores = 4,
                stats = new[] { new DstatResult("0 0 100 0 0 100M 700M 0 0 0 0 0 0 0.0 0.0 0.0") }
            }
        });
        await ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var bytes = new byte[4096];
        var ack = await ws.ReceiveAsync(bytes, timeout.Token);
        var message = JsonConvert.DeserializeObject<JsonRpcMessage>(Encoding.UTF8.GetString(bytes, 0, ack.Count));
        Assert.AreEqual("metrics-ack", message!.Method);
        Assert.AreEqual("excluded-live-host", GetService<InMemoryDatabase>().GetClient(clientId)!.Hostname);
        Assert.IsTrue(GetService<MonitoringCoordinator>().Snapshot().Any(state => state.ClientId == clientId && state.CurrentState == "collecting"));
        Assert.AreEqual(AgentStatus.Unknown, GetService<InMemoryDatabase>().GetClient(clientId)!.GetHealthReport().Status);
        Assert.AreEqual(0, GetService<MetricsExportBuffer>().Count);
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
    }

    [TestMethod]
    public void MetricsWebSocketOriginValidationMatrix_HandlesDefaultPortsReverseProxyAndRejections()
    {
        static HttpRequest BuildRequest(string scheme, string host, string? origin, string? forwardedProto = null)
        {
            var context = new DefaultHttpContext();
            context.Request.Scheme = scheme;
            context.Request.Host = new HostString(host);
            if (origin != null)
            {
                context.Request.Headers.Origin = origin;
            }
            if (forwardedProto != null)
            {
                context.Request.Headers["X-Forwarded-Proto"] = forwardedProto;
            }
            return context.Request;
        }

        // Allowed: direct HTTPS default port & explicit :443 normalization.
        Assert.IsTrue(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("https", "stathub.aiursoft.com", "https://stathub.aiursoft.com")));
        Assert.IsTrue(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("https", "stathub.aiursoft.com", "https://stathub.aiursoft.com:443")));
        Assert.IsTrue(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("https", "stathub.aiursoft.com:443", "https://stathub.aiursoft.com")));
        Assert.IsTrue(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("wss", "stathub.aiursoft.com", "https://stathub.aiursoft.com")));

        // Allowed: single-hop and multi-hop reverse proxy terminating TLS (Cloudflare -> Caddy -> Swarm).
        Assert.IsTrue(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("http", "stathub.aiursoft.com", "https://stathub.aiursoft.com", "https")));
        Assert.IsTrue(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("http", "stathub.aiursoft.com:443", "https://stathub.aiursoft.com", "https")));
        Assert.IsTrue(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("http", "stathub.aiursoft.com", "https://stathub.aiursoft.com", "https, http")));
        Assert.IsTrue(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("http", "stathub.aiursoft.com", "https://stathub.aiursoft.com:443", "https, http")));

        // Allowed: direct HTTP default port :80, custom port, local dev, and non-browser clients omitting Origin.
        Assert.IsTrue(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("http", "stathub.local", "http://stathub.local")));
        Assert.IsTrue(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("http", "stathub.local:80", "http://stathub.local")));
        Assert.IsTrue(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("http", "stathub.local", "http://stathub.local:80")));
        Assert.IsTrue(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("http", "localhost:5000", "http://localhost:5000")));
        Assert.IsTrue(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("https", "stathub.aiursoft.com:8443", "https://stathub.aiursoft.com:8443")));
        Assert.IsTrue(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("https", "stathub.aiursoft.com", null)));

        // Rejected: HTTP downgrade on HTTPS or reverse-proxied HTTPS.
        Assert.IsFalse(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("https", "stathub.aiursoft.com", "http://stathub.aiursoft.com")));
        Assert.IsFalse(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("https", "stathub.aiursoft.com", "http://stathub.aiursoft.com", "http")));
        Assert.IsFalse(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("http", "stathub.aiursoft.com", "http://stathub.aiursoft.com", "https")));
        Assert.IsFalse(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("http", "stathub.aiursoft.com", "http://stathub.aiursoft.com", "https, http")));

        // Rejected: cross-origin, cross-subdomain, cross-port, unproxied scheme mismatch, and invalid schemes.
        Assert.IsFalse(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("https", "stathub.aiursoft.com", "https://evil.example")));
        Assert.IsFalse(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("https", "stathub.aiursoft.com", "https://sub.stathub.aiursoft.com")));
        Assert.IsFalse(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("https", "stathub.aiursoft.com", "https://other.aiursoft.com")));
        Assert.IsFalse(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("https", "stathub.aiursoft.com", "https://stathub.aiursoft.com:8443")));
        Assert.IsFalse(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("http", "localhost:5000", "https://localhost:5000")));
        Assert.IsFalse(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("https", "stathub.aiursoft.com", "null")));
        Assert.IsFalse(MetricsController.IsAllowedWebSocketOrigin(BuildRequest("https", "stathub.aiursoft.com", "javascript:alert(1)")));
    }

    [TestMethod]
    public async Task MetricsWebSocketAllowsSameOriginAndProxiedHttpsAndRejectsCrossOriginAndDowngradeEndToEnd()
    {
        await LoginAsAdmin();
        var clientId = Guid.NewGuid().ToString();
        var endpoint = new Uri($"ws://localhost:{Port}/metrics/{clientId}/cpu.ws");
        var httpOrigin = $"http://localhost:{Port}";
        var httpsOrigin = $"https://localhost:{Port}";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        async Task<ClientWebSocket> ConnectAsync(string origin, string? forwardedProto = null)
        {
            var socket = new ClientWebSocket();
            socket.Options.Cookies = Cookies;
            socket.Options.SetRequestHeader("Origin", origin);
            if (!string.IsNullOrWhiteSpace(forwardedProto))
            {
                socket.Options.SetRequestHeader("X-Forwarded-Proto", forwardedProto);
            }
            try
            {
                await socket.ConnectAsync(endpoint, timeout.Token);
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        using (var sameOrigin = await ConnectAsync(httpOrigin))
        {
            Assert.AreEqual(WebSocketState.Open, sameOrigin.State);
            await sameOrigin.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", timeout.Token);
        }

        using (var singleHop = await ConnectAsync(httpsOrigin, forwardedProto: "https"))
        {
            Assert.AreEqual(WebSocketState.Open, singleHop.State);
            await singleHop.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", timeout.Token);
        }

        using (var multiHop = await ConnectAsync(httpsOrigin, forwardedProto: "https, http"))
        {
            Assert.AreEqual(WebSocketState.Open, multiHop.State);
            await multiHop.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", timeout.Token);
        }

        await Assert.ThrowsExactlyAsync<WebSocketException>(async () =>
        {
            using var crossOrigin = await ConnectAsync("https://evil.example", forwardedProto: "https");
        });

        await Assert.ThrowsExactlyAsync<WebSocketException>(async () =>
        {
            using var crossSubdomain = await ConnectAsync($"https://evil.localhost:{Port}", forwardedProto: "https");
        });

        await Assert.ThrowsExactlyAsync<WebSocketException>(async () =>
        {
            using var downgrade = await ConnectAsync(httpOrigin, forwardedProto: "https");
        });
    }
}
