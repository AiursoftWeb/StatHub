using System.Globalization;
using Aiursoft.AiurObserver;
using Aiursoft.AiurObserver.WebSocket.Server;
using Aiursoft.StatHub.Authorization;
using Aiursoft.StatHub.Data;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Mvc;

namespace Aiursoft.StatHub.Controllers;

[Authorize(Policy = AppPermissionNames.CanViewDashboard)]
[Route("metrics")]
[LimitPerMin]
public class MetricsController(
    InMemoryDatabase database) : ControllerBase
{
    // NEVER use HostString.FromUriComponent(Uri) here: on .NET 10 it appends explicit :443/:80
    // for default ports and breaks reverse-proxied same-origin comparisons with 403.
    // Always compare exact host, normalized default port (443/80), and non-downgradeable scheme / X-Forwarded-Proto.
    public static bool IsAllowedWebSocketOrigin(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("Origin", out var originValues))
        {
            // Non-browser WebSocket clients (e.g. CLI/tests) may omit Origin.
            return true;
        }

        var rawOrigin = originValues.ToString().Trim();
        if (string.IsNullOrEmpty(rawOrigin))
        {
            return true;
        }

        if (!Uri.TryCreate(rawOrigin, UriKind.Absolute, out var originUri))
        {
            return false;
        }

        var originIsHttps = string.Equals(originUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var originIsHttp = string.Equals(originUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        if (!originIsHttps && !originIsHttp)
        {
            return false;
        }

        if (!request.Host.HasValue ||
            !string.Equals(originUri.Host, request.Host.Host, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var requestIsSecure = IsRequestSecure(request);
        if (originIsHttps != requestIsSecure)
        {
            return false;
        }

        var defaultPort = requestIsSecure ? 443 : 80;
        var originPort = originUri.IsDefaultPort ? (int?)null : originUri.Port;
        var requestPort = request.Host.Port is { } port && port != defaultPort ? port : (int?)null;
        return originPort == requestPort;
    }

    private static bool IsRequestSecure(HttpRequest request)
    {
        if (string.Equals(request.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(request.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (request.Headers.TryGetValue("X-Forwarded-Proto", out var forwardedProto))
        {
            foreach (var rawValue in forwardedProto)
            {
                if (string.IsNullOrWhiteSpace(rawValue))
                {
                    continue;
                }

                foreach (var segment in rawValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (string.Equals(segment, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(segment, "wss", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private async Task StreamMetricAsync<T>(
        IAsyncObservable<T> observable,
        Func<T, string> formatter,
        TimeSpan? throttle = null)
    {
        if (!IsAllowedWebSocketOrigin(Request))
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var pusher = await HttpContext.AcceptWebSocketClient();

        var stream = observable.InNewThread()
            .Throttle(throttle ?? TimeSpan.FromSeconds(1));

        var outSub = stream
            .Map(formatter)
            .Subscribe(t => pusher.Send(t, HttpContext.RequestAborted));

        try
        {
            await pusher.Listen(HttpContext.RequestAborted);
        }
        catch (TaskCanceledException)
        {
            // 忽略。客户端关闭连接时发生。
        }
        catch (ConnectionAbortedException)
        {
            // 忽略。客户端关闭连接时发生。
        }
        finally
        {
            outSub.Unsubscribe();
            if (pusher.Connected)
            {
                await pusher.Close(HttpContext.RequestAborted);
            }
        }
    }

    [Route("{id}/cpu.ws")]
    [EnforceWebSocket]
    public async Task Cpu([FromRoute]string id)
    {
        var client = database.GetOrAddClient(id);
        await StreamMetricAsync(
            client.CpuIdl,
            t => (100 - t).ToString());
    }

    [Route("{id}/ram.ws")]
    [EnforceWebSocket]
    public async Task Ram([FromRoute]string id)
    {
        var client = database.GetOrAddClient(id);
        await StreamMetricAsync(
            client.MemUsed,
            t => t.ToString());
    }


    [Route("{id}/load1m.ws")]
    [EnforceWebSocket]
    public async Task Load1M([FromRoute]string id)
    {
        var client = database.GetOrAddClient(id);
        await StreamMetricAsync(
            client.Load1M,
            t => t.ToString("F2", CultureInfo.InvariantCulture));
    }

    [Route("{id}/load5m.ws")]
    [EnforceWebSocket]
    public async Task Load5M([FromRoute]string id)
    {
        var client = database.GetOrAddClient(id);
        await StreamMetricAsync(
            client.Load5M,
            t => t.ToString("F2", CultureInfo.InvariantCulture));
    }

    [Route("{id}/load15m.ws")]
    [EnforceWebSocket]
    public async Task Load15M([FromRoute]string id)
    {
        var client = database.GetOrAddClient(id);
        await StreamMetricAsync(
            client.Load15M,
            t => t.ToString("F2", CultureInfo.InvariantCulture));
    }


    [Route("{id}/net-recv.ws")]
    [EnforceWebSocket]
    public async Task NetRecv([FromRoute]string id)
    {
        var client = database.GetOrAddClient(id);
        await StreamMetricAsync(
            client.Stats.Map(s => s.NetRecv),
            t => t.ToString());
    }

    [Route("{id}/net-send.ws")]
    [EnforceWebSocket]
    public async Task NetSend([FromRoute]string id)
    {
        var client = database.GetOrAddClient(id);
        await StreamMetricAsync(
            client.Stats.Map(s => s.NetSend),
            t => t.ToString());
    }

    [Route("{id}/disk-read.ws")]
    [EnforceWebSocket]
    public async Task DiskRead([FromRoute]string id)
    {
        var client = database.GetOrAddClient(id);
        await StreamMetricAsync(
            client.Stats.Map(s => s.DskRead),
            t => t.ToString());
    }

    [Route("{id}/disk-writ.ws")]
    [EnforceWebSocket]
    public async Task DiskWrit([FromRoute]string id)
    {
        var client = database.GetOrAddClient(id);
        await StreamMetricAsync(
            client.Stats.Map(s => s.DskWrit),
            t => t.ToString());
    }

    [Route("{id}/gpu.ws")]
    [EnforceWebSocket]
    public async Task Gpu([FromRoute]string id)
    {
        var client = database.GetOrAddClient(id);
        await StreamMetricAsync(
            client.Gpu.Filter(g => g is { IsValid: true }),
            t => t!.Utilization.ToString("F1", CultureInfo.InvariantCulture));
    }

    [Route("{id}/gpu-mem.ws")]
    [EnforceWebSocket]
    public async Task GpuMem([FromRoute]string id)
    {
        var client = database.GetOrAddClient(id);
        await StreamMetricAsync(
            client.Gpu.Filter(g => g is { IsValid: true, MemoryUsed: not null, MemoryTotal: > 0 }),
            t => $"{t!.MemoryUsed!.Value.ToString(CultureInfo.InvariantCulture)},{t.MemoryTotal!.Value.ToString(CultureInfo.InvariantCulture)}");
    }
}
