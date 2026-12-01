using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using DotNet.Yarp.Reverse.Proxy.Gateway.Bench;

// ---------------------------------------------------------------------------
// 压测用后端（零 NuGet，只依赖框架引用）。
//
// 存在的意义：给网关压测提供几个"形状"确定的上游，避免用真实业务系统压测
// 时把后端的抖动、GC、业务逻辑混进网关开销里。
//   1) /api/echo   —— 小 JSON（约 60 字节，低于压缩阈值），代表典型 API 调用
//   2) /api/file   —— 大响应（默认 1MB，可由 bytes 指定），代表文件下载
//   3) /api/stream —— SSE 长连接（间隔可控的事件流），代表推送/长连接场景
//   4) /ws         —— WebSocket 回声，代表双向长连接（聊天/协作/实时推送）
//   5) /grpc/*     —— 手写 gRPC 存根，代表 HTTP/2 多路复用 + trailer（见 GrpcStub.cs）
// 另外 /health 供网关主动健康检查与编排脚本探活。
//
// 两个监听端口：主端口（默认 5101）吃 HTTP/1.1（既有场景原样不动），
// gRPC 端口（默认 5102）显式 Http2 —— 明文端点没有 ALPN 可协商，不写死 Http2 就只能是 1.1。
//
// 用法：dotnet run --project tools/GatewayBenchBackend -c Release -- --port 5101 --grpc-port 5102
// ---------------------------------------------------------------------------

var port = 5101;
var grpcPort = 5102;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] is "--port" && i + 1 < args.Length) port = int.Parse(args[++i]);
    else if (args[i] is "--grpc-port" && i + 1 < args.Length) grpcPort = int.Parse(args[++i]);
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = Array.Empty<string>() });
// 用 Listen 而不是 UseUrls：UseUrls 出来的端点无法单独指定协议，
// h2c（明文 HTTP/2）必须显式 HttpProtocols.Http2 才有 prior-knowledge 能力。
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.Listen(IPAddress.Loopback, port);
    kestrel.Listen(IPAddress.Loopback, grpcPort, listen => listen.Protocols = HttpProtocols.Http2);
});
// 压测时日志本身就是瓶颈：每请求一条 Information 会把吞吐压成日志的吞吐。
builder.Logging.SetMinimumLevel(LogLevel.Warning);

var app = builder.Build();

// gRPC 存根：四条方法覆盖一元/服务端流/双向流/错误状态。
GrpcStub.Map(app);

app.MapGet("/health", (HttpContext ctx) =>
{
    ctx.Response.ContentType = "text/plain";
    return ctx.Response.WriteAsync("ok");
});

// 场景一：小 JSON。刻意压到 60 字节左右，用来验证"小响应不该被压缩"的阈值逻辑。
app.MapGet("/api/echo", async (HttpContext ctx) =>
{
    var body = Encoding.UTF8.GetBytes("{\"ok\":true,\"id\":1,\"msg\":\"hello gateway\",\"seq\":" + Environment.TickCount64 % 100000 + "}");
    ctx.Response.ContentType = "application/json; charset=utf-8";
    ctx.Response.ContentLength = body.Length;
    await ctx.Response.Body.WriteAsync(body);
});

// 场景二：大响应。type=bin（默认）不可压缩，type=text 高度可压缩，
// 两者对比能直接看出压缩开关在带宽与 CPU 上的取舍。
app.MapGet("/api/file", async (HttpContext ctx) =>
{
    var size = 1024 * 1024;
    if (int.TryParse(ctx.Request.Query["bytes"], out var requested)) size = Math.Clamp(requested, 1, 64 * 1024 * 1024);
    var asText = string.Equals(ctx.Request.Query["type"], "text", StringComparison.OrdinalIgnoreCase);

    var payload = PayloadCache.Get(size, asText);
    ctx.Response.ContentType = asText ? "text/plain; charset=utf-8" : "application/octet-stream";
    ctx.Response.ContentLength = payload.Length;
    await ctx.Response.Body.WriteAsync(payload);
});

// 场景三：SSE 长连接。连接建立后按 interval 毫秒持续推送，共 count 条后关闭。
app.MapGet("/api/stream", async (HttpContext ctx) =>
{
    var interval = 20;
    if (int.TryParse(ctx.Request.Query["interval"], out var requestedInterval)) interval = Math.Clamp(requestedInterval, 1, 5000);
    var count = 50;
    if (int.TryParse(ctx.Request.Query["count"], out var requestedCount)) count = Math.Clamp(requestedCount, 1, 100000);

    ctx.Response.ContentType = "text/event-stream";
    ctx.Response.Headers["Cache-Control"] = "no-cache";
    ctx.Response.Headers["X-Accel-Buffering"] = "no";

    var aborted = ctx.RequestAborted;
    try
    {
        for (var i = 0; i < count; i++)
        {
            if (aborted.IsCancellationRequested) break;
            await ctx.Response.WriteAsync($"data: {{\"seq\":{i},\"ts\":{Stopwatch.GetTimestamp()}}}\n\n", aborted);
            await ctx.Response.Body.FlushAsync(aborted);
            if (i < count - 1) await Task.Delay(interval, aborted);
        }
    }
    catch (OperationCanceledException)
    {
        // 客户端主动断开是长连接场景的常态，不算错误。
    }
});

// 场景四：WebSocket 回声。收到什么原样回什么，不解析内容——
// 压测要的是"网关转发双向帧"的开销，不是后端的业务逻辑。
// KeepAliveInterval 设为 0：默认 2 分钟一次 ping 会在长稳里引入与业务无关的帧。
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.Zero });

static async Task EchoAsync(HttpContext ctx)
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        ctx.Response.ContentType = "text/plain";
        await ctx.Response.WriteAsync("websocket upgrade required");
        return;
    }

    using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
    var buffer = new Byte[16 * 1024];
    var aborted = ctx.RequestAborted;

    try
    {
        while (!aborted.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            var received = await socket.ReceiveAsync(new ArraySegment<Byte>(buffer), aborted);
            if (received.MessageType == WebSocketMessageType.Close)
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, aborted);
                break;
            }

            // 逐帧回显：endOfMessage 标志一并透传，所以分片消息也能被原样还原。
            await socket.SendAsync(
                new ArraySegment<Byte>(buffer, 0, received.Count),
                received.MessageType,
                received.EndOfMessage,
                aborted);
        }
    }
    catch (OperationCanceledException)
    {
        // 客户端断开是长连接场景的常态。
    }
    catch (WebSocketException)
    {
        // 对端强行断开（RST / 未完成关闭握手）同样不计为后端故障。
    }
}

app.Map("/ws", EchoAsync);
// 同一端点的第二个入口：压测用的 bench.appsettings.json 里 api-route 刻意不做
// PathRemovePrefix（后端其余端点本身就带 /api 前缀），所以经网关访问的路径是 /api/ws。
app.Map("/api/ws", EchoAsync);

app.Run();

/// <summary>大响应体缓存：按 (大小, 是否文本) 预生成一次，避免每请求都分配一块新数组，把 GC 混进压测结果。</summary>
internal static class PayloadCache
{
    private static readonly ConcurrentDictionary<(int Size, Boolean Text), Byte[]> Cache = new();

    public static Byte[] Get(Int32 size, Boolean asText) =>
        Cache.GetOrAdd((size, asText), key => Build(key.Size, key.Text));

    private static Byte[] Build(Int32 size, Boolean asText)
    {
        var buffer = new Byte[size];
        if (!asText)
        {
            // 二进制：伪随机，几乎不可压缩，代表图片/压缩包/视频这类流量。
            var state = 12345u;
            for (var i = 0; i < size; i++)
            {
                state = state * 1103515245 + 12345;
                buffer[i] = (Byte)(state >> 16);
            }
            return buffer;
        }

        // 文本：重复的 JSON 行，gzip 压缩比通常能到 20~40 倍，代表 HTML/JSON/JS 这类资源。
        var line = Encoding.UTF8.GetBytes("{\"id\":12345,\"name\":\"gateway-benchmark\",\"tag\":\"compressible\"}\n");
        var offset = 0;
        while (offset < size)
        {
            var copy = Math.Min(line.Length, size - offset);
            Buffer.BlockCopy(line, 0, buffer, offset, copy);
            offset += copy;
        }
        return buffer;
    }
}
