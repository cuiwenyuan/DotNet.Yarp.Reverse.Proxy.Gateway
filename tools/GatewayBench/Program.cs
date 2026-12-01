using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

// ---------------------------------------------------------------------------
// 网关压测客户端（零 NuGet，纯 BCL）。
//
// 为什么不用 wrk / bombardier：Windows Server 上没有现成的包管理器路径，
// 而且压测要能和 CI/脚本串起来、要能区分"直连"与"经网关"两组数据算开销。
// 这个工具只做三件事：发压力、收延迟分布、把结果打成可对比的一行。
//
// 三个场景（与 tools/GatewayBenchBackend 的三个端点一一对应）：
//   json —— 小 JSON API：看每秒请求数与 P99 延迟，最贴近业务网关的真实负载
//   file —— 大响应下载：看聚合带宽（MB/s），压缩开关在这里体现最明显
//   sse  —— 长连接事件流：看首包延迟（TTFF）与事件吞吐
//   ws   —— WebSocket 双向长连接：看消息往返延迟（RTT）与握手速率
//           （--ws-reconnect 时每条消息后重连，测的才是"升级握手"的成本）
//
// 用法：
//   dotnet run --project tools/GatewayBench -c Release -- \
//     --url http://127.0.0.1:8080/api/echo --mode json --concurrency 32 --duration 15 --label gateway
// ---------------------------------------------------------------------------

var options = BenchOptions.Parse(args);
if (options is null) return 1;

// 连接数默认为并发数：HTTP/1.1 下这就是"每个 worker 一条 keep-alive 连接"。
// HTTP/2 下可以把它压到 1，去测"单连接多路复用"——那才是 h2 该被比较的形状。
var connections = options.Connections > 0 ? options.Connections : options.Concurrency;

using var handler = new SocketsHttpHandler
{
    MaxConnectionsPerServer = connections,
    // 压测要的是 keep-alive 复用下的稳态吞吐，不能让连接池定期回收把结果搅乱。
    PooledConnectionLifetime = Timeout.InfiniteTimeSpan,
    PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan,
    // 关掉自动解压：否则 HttpClient 会替我们把 gzip 解开，带宽一栏全变成"解压后的体积"。
    AutomaticDecompression = DecompressionMethods.None,
    AllowAutoRedirect = false,
    UseProxy = false,
    ConnectTimeout = TimeSpan.FromSeconds(10)
};

if (options.Insecure)
{
    // 只跳过证书链校验：握手与对称加解密全程照跑，测出来的仍是真实 TLS 开销。
    handler.SslOptions = new SslClientAuthenticationOptions
    {
        RemoteCertificateValidationCallback = static (_, _, _, _) => true
    };
}

using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
if (options.UseHttp2)
{
    // RequestVersionExact：协商不到 h2 就直接报错，而不是静默降级到 1.1。
    // 否则会拿 h1.1 的数字冒充 h2 的结果，比测不出更糟。
    client.DefaultRequestVersion = HttpVersion.Version20;
    client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;
}

// 预热：JIT、TLS、连接建立、首个请求的路径缓存都会污染前几百毫秒的数据。
if (options.WarmupSeconds > 0)
{
    Console.WriteLine($"预热 {options.WarmupSeconds:0.#}s ...");
    await RunAsync(client, options, options.WarmupSeconds, collect: false, quiet: true);
}

Console.WriteLine($"开始压测 {options.Mode}/{options.Label} -> {options.Url}（并发 {options.Concurrency}，时长 {options.DurationSeconds:0.#}s）");
var result = await RunAsync(client, options, options.DurationSeconds, collect: true, quiet: false);

result.Print(options);
if (!string.IsNullOrEmpty(options.OutPath))
{
    await File.WriteAllTextAsync(options.OutPath, result.ToJson(options));
    Console.WriteLine($"结果已写入 {options.OutPath}");
}
return 0;

// ---------------------------------------------------------------------------

static async Task<BenchResult> RunAsync(HttpClient client, BenchOptions options, Double seconds, Boolean collect, Boolean quiet)
{
    var stopAt = Stopwatch.GetTimestamp() + (Int64)(seconds * Stopwatch.Frequency);
    var wall = Stopwatch.StartNew();

    var workers = new Task<WorkerResult>[options.Concurrency];
    for (var i = 0; i < workers.Length; i++)
    {
        workers[i] = options.Mode switch
        {
            "sse" => RunSseWorkerAsync(client, options, stopAt, collect),
            "ws" => RunWebSocketWorkerAsync(options, stopAt, collect),
            _ => RunRequestWorkerAsync(client, options, stopAt, collect, i)
        };
    }
    var results = await Task.WhenAll(workers);
    wall.Stop();

    return BenchResult.Aggregate(results, wall.Elapsed.TotalSeconds, options.Mode);
}

/// <summary>闭环保压：每个 worker 串行发请求（一条连接上 keep-alive 复用），直到时间到。</summary>
static async Task<WorkerResult> RunRequestWorkerAsync(HttpClient client, BenchOptions options, Int64 stopAt, Boolean collect, Int32 workerIndex)
{
    var result = new WorkerResult(collect);
    var buffer = new Byte[64 * 1024];
    // 每个 worker 从错开的序号起步，避免所有连接同时打同一个 IP / 同一个缓存键。
    var seq = (Int64)workerIndex * 7919;
    var hasQuery = options.Url.IndexOf('?') >= 0;

    while (Stopwatch.GetTimestamp() < stopAt)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var n = seq++;
            var url = options.Url;
            if (options.QueryPool > 0)
            {
                url = url + (hasQuery ? "&" : "?") + "k=" + (n % options.QueryPool).ToString(CultureInfo.InvariantCulture);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            // 必须逐请求设版本：HttpRequestMessage.Version 默认就是 1.1（非 null），
            // 它会盖掉 HttpClient.DefaultRequestVersion —— 只在 client 上设的话，
            // --http2 会静默跑成 1.1，拿到的数字会冒充 h2 结果。
            if (options.UseHttp2)
            {
                request.Version = HttpVersion.Version20;
                request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            }
            if (options.AcceptGzip) request.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
            if (options.XffPool > 0)
            {
                var id = (n % options.XffPool) + options.XffBase;
                var ip = $"10.{(id >> 16) & 0xFF}.{(id >> 8) & 0xFF}.{id & 0xFF}";
                request.Headers.TryAddWithoutValidation("X-Forwarded-For", ip);
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            result.Protocol ??= response.Version.ToString();
            if ((Int32)response.StatusCode >= 400) result.Errors++;

            // 必须把响应体读完，否则连接无法归还连接池并复用——那样测的就不是 keep-alive 吞吐了。
            await using var stream = await response.Content.ReadAsStreamAsync();
            Int32 read;
            while ((read = await stream.ReadAsync(buffer)) > 0) result.Bytes += read;
            result.Requests++;
        }
        catch (Exception)
        {
            result.Errors++;
            result.Requests++;
        }

        if (collect) result.Latencies.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }
    return result;
}

/// <summary>SSE 长连接：每条连接读完整事件流后重连，记录首包延迟与事件数。</summary>
static async Task<WorkerResult> RunSseWorkerAsync(HttpClient client, BenchOptions options, Int64 stopAt, Boolean collect)
{
    var result = new WorkerResult(collect);

    while (Stopwatch.GetTimestamp() < stopAt)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, options.Url);
            if (options.UseHttp2)
            {
                request.Version = HttpVersion.Version20;
                request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            }
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if ((Int32)response.StatusCode >= 400)
            {
                result.Errors++;
                continue;
            }

            await using var stream = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8);

            var firstByte = true;
            while (true)
            {
                var line = await reader.ReadLineAsync();
                if (line is null) break;

                if (firstByte && line.Length > 0)
                {
                    firstByte = false;
                    if (collect) result.TimeToFirstByte.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }

                // 一行 "data:" 记一个事件；其余（空行、event:/id:）不算。
                if (line.StartsWith("data:", StringComparison.Ordinal)) result.Events++;
            }

            result.Requests++;
            if (collect) result.Latencies.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception)
        {
            result.Errors++;
            result.Requests++;
        }
    }
    return result;
}

// ---------------------------------------------------------------------------

/// <summary>
/// WebSocket 往返：每条连接上"发一帧、等回显"串行循环。
/// 默认一路连接跑到底（测稳态消息吞吐与 RTT）；<c>--ws-reconnect</c> 时每条消息后关闭重连，
/// 此时 <c>Connections</c> 就是握手次数——升级请求（GET + Upgrade 头 + 101）是独立于普通
/// 请求的一条路径，字节流型压测覆盖不到它。
/// </summary>
static async Task<WorkerResult> RunWebSocketWorkerAsync(BenchOptions options, Int64 stopAt, Boolean collect)
{
    var result = new WorkerResult(collect);
    var payload = new Byte[options.WsMessageSize];
    Array.Fill(payload, (Byte)'x');
    // 回声帧不会大于请求帧；留 4 倍余量，足够容纳分帧聚合。
    var receive = new Byte[Math.Max(4096, options.WsMessageSize * 4)];
    var uri = new Uri(options.Url);

    // TLS 下的 WS（wss://）同样要能跳过自签证书校验。
    static void Configure(ClientWebSocket socket, BenchOptions opts)
    {
        if (!opts.Insecure) return;
        socket.Options.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
    }

    while (Stopwatch.GetTimestamp() < stopAt)
    {
        using var socket = new ClientWebSocket();
        Configure(socket, options);
        var connectStarted = Stopwatch.GetTimestamp();
        try
        {
            await socket.ConnectAsync(uri, CancellationToken.None);
            result.Connections++;
            if (collect) result.ConnectLatencies.Add(Stopwatch.GetElapsedTime(connectStarted).TotalMilliseconds);

            do
            {
                var started = Stopwatch.GetTimestamp();
                await socket.SendAsync(new ArraySegment<Byte>(payload), WebSocketMessageType.Text, true, CancellationToken.None);

                // 必须收到对端完整回显才算一次往返：只统计"发出去"会得到虚高的消息数，
                // 而且会把网关只收不转的故障算成成功。
                WebSocketReceiveResult received;
                var bytes = 0;
                do
                {
                    received = await socket.ReceiveAsync(new ArraySegment<Byte>(receive), CancellationToken.None);
                    if (received.MessageType == WebSocketMessageType.Close) break;
                    bytes += received.Count;
                } while (!received.EndOfMessage);

                if (received.MessageType == WebSocketMessageType.Close)
                {
                    result.Errors++;
                    break;
                }

                result.Requests++;
                result.Bytes += bytes;
                if (collect) result.Latencies.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);

                if (options.WsInterval > 0) await Task.Delay(options.WsInterval).ConfigureAwait(false);
            } while (!options.WsReconnect && Stopwatch.GetTimestamp() < stopAt);

            if (socket.State == WebSocketState.Open)
            {
                // 走完关闭握手，避免网关侧留下半开连接把下一次测量的基线拖高。
                using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, closeTimeout.Token); }
                catch { /* 关闭失败不影响已采集的数据 */ }
            }
        }
        catch (Exception)
        {
            result.Errors++;
        }
    }
    return result;
}

// ---------------------------------------------------------------------------

internal sealed class BenchOptions
{
    public String Url { get; private set; } = "http://127.0.0.1:8080/api/echo";
    public String Mode { get; private set; } = "json";
    public Int32 Concurrency { get; private set; } = 32;
    public Double DurationSeconds { get; private set; } = 15;
    public Double WarmupSeconds { get; private set; } = 2;
    public String Label { get; private set; } = "run";
    public String? OutPath { get; private set; }
    /// <summary>手动带上 Accept-Encoding: gzip，用于对比压缩开关带来的带宽差异。</summary>
    public Boolean AcceptGzip { get; private set; }
    /// <summary>
    /// 伪造 X-Forwarded-For 的取值池大小（0=不发）。网关默认信任本机来的 XFF，
    /// 所以压测可以借此制造大量不同客户端 IP，专门把"per-IP 限流分桶"这张表打满并逼出空闲回收。
    /// </summary>
    public Int32 XffPool { get; private set; }
    /// <summary>XFF 取值的起始序号，用于错开两批互不相交的 IP（长稳里验证"老桶会被空闲回收"）。</summary>
    public Int32 XffBase { get; private set; }
    /// <summary>在 URL 后追加循环变化的 k 参数（0=不加），用于制造大量不同缓存键、逼出缓存淘汰。</summary>
    public Int32 QueryPool { get; private set; }
    /// <summary>强制 HTTP/2（严格协商，失败即报错，不静默降级到 1.1）。需配 https URL。</summary>
    public Boolean UseHttp2 { get; private set; }
    /// <summary>跳过证书链校验，用于自签名证书的 TLS 压测（握手与加解密仍全程执行）。</summary>
    public Boolean Insecure { get; private set; }
    /// <summary>连接数上限（0=等于并发）。h2 下设为 1 可测"单连接多路复用"。</summary>
    public Int32 Connections { get; private set; }
    /// <summary>WebSocket 每帧载荷字节数（ws 模式）。</summary>
    public Int32 WsMessageSize { get; private set; } = 64;
    /// <summary>WebSocket 每条消息后重连（ws 模式）：测的是升级握手速率而不是稳态消息吞吐。</summary>
    public Boolean WsReconnect { get; private set; }
    /// <summary>
    /// ws 模式每条往返后的间隔毫秒（0=不等待，满速打）。
    /// 用于把连接压到"活着但空闲"的状态：测每连接内存占用时，满速发消息会让在途缓冲区
    /// 主导内存曲线，量到的是缓冲区而不是连接状态。
    /// </summary>
    public Int32 WsInterval { get; private set; }

    public static BenchOptions? Parse(String[] args)
    {
        var options = new BenchOptions();
        for (var i = 0; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--url" when value is not null: options.Url = value; i++; break;
                case "--mode" when value is not null: options.Mode = value.ToLowerInvariant(); i++; break;
                case "--concurrency" when value is not null: options.Concurrency = Math.Max(1, Int32.Parse(value)); i++; break;
                case "--duration" when value is not null: options.DurationSeconds = Double.Parse(value, CultureInfo.InvariantCulture); i++; break;
                case "--warmup" when value is not null: options.WarmupSeconds = Double.Parse(value, CultureInfo.InvariantCulture); i++; break;
                case "--label" when value is not null: options.Label = value; i++; break;
                case "--out" when value is not null: options.OutPath = value; i++; break;
                case "--gzip": options.AcceptGzip = true; break;
                case "--xff-pool" when value is not null: options.XffPool = Math.Max(0, Int32.Parse(value)); i++; break;
                case "--xff-base" when value is not null: options.XffBase = Math.Max(0, Int32.Parse(value)); i++; break;
                case "--query-pool" when value is not null: options.QueryPool = Math.Max(0, Int32.Parse(value)); i++; break;
                case "--http2": options.UseHttp2 = true; break;
                case "--insecure": options.Insecure = true; break;
                case "--connections" when value is not null: options.Connections = Math.Max(1, Int32.Parse(value)); i++; break;
                case "--ws-size" when value is not null: options.WsMessageSize = Math.Clamp(Int32.Parse(value), 1, 1024 * 1024); i++; break;
                case "--ws-reconnect": options.WsReconnect = true; break;
                case "--ws-interval" when value is not null: options.WsInterval = Math.Clamp(Int32.Parse(value), 0, 10000); i++; break;
                case "-h":
                case "--help":
                    PrintHelp();
                    return null;
                default:
                    Console.Error.WriteLine($"未知参数：{args[i]}（--help 查看用法）");
                    return null;
            }
        }

        if (options.Mode is not ("json" or "file" or "sse" or "ws"))
        {
            Console.Error.WriteLine($"--mode 只能是 json / file / sse / ws，收到：{options.Mode}");
            return null;
        }
        if (options.Mode == "ws" && !options.Url.StartsWith("ws://", StringComparison.OrdinalIgnoreCase)
            && !options.Url.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"--mode ws 需要 ws:// 或 wss:// 地址，收到：{options.Url}");
            return null;
        }
        if (options.UseHttp2 && !options.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            // Kestrel 只在 TLS 上协商 h2（除显式配置的 h2c）。这里直接拒绝，
            // 免得"明文 + --http2"被当成 h2 数据拿去对比。
            Console.Error.WriteLine("--http2 需要 https:// 地址：Kestrel 只在 TLS 上通过 ALPN 协商 h2。");
            return null;
        }
        return options;
    }

    private static void PrintHelp() => Console.WriteLine(
        """
        用法：GatewayBench --url <地址> [选项]

          --url <地址>        目标 URL，必填。例：http://127.0.0.1:8080/api/echo
          --mode <模式>       json | file | sse | ws（默认 json）
          --concurrency <n>   并发连接数，默认 32
          --duration <秒>     压测时长，默认 15
          --warmup <秒>       预热时长，默认 2
          --label <名称>      结果标签，默认 run（用于对比"直连 vs 经网关"）
          --gzip              请求时带上 Accept-Encoding: gzip（测压缩后的线缆带宽）
          --xff-pool <n>      每请求伪造 X-Forwarded-For，取值循环覆盖 n 个不同 IP（长稳压测用：
                              把 per-IP 限流分桶打满并逼出空闲回收；网关只信任本机来的 XFF）
          --query-pool <n>    在 URL 后追加循环变化的 k 参数（长稳压测用：制造 n 个缓存键、逼出缓存淘汰）
          --xff-base <n>      XFF 序号偏移，两段负载用不同 base 可验证"上一批 IP 的桶会被空闲回收"
          --http2             强制 HTTP/2（严格协商，失败即报错而不是静默降级）。需配 https:// 地址
          --insecure          跳过证书链校验，用于自签名证书的 TLS 压测（握手与加解密照跑）
          --connections <n>   连接数上限（默认等于 --concurrency）。h2 下设为 1 可测"单连接多路复用"
          --ws-size <n>       ws 模式每帧载荷字节数，默认 64
          --ws-reconnect      ws 模式每条消息后重连：测升级握手速率（conn/s）而非稳态消息吞吐
          --ws-interval <ms>  ws 模式每条往返后的间隔（0=满速）。测每连接内存时用它把连接压成
                              "活着但空闲"，否则在途缓冲区会主导内存曲线
          --out <路径>        把结果以 JSON 写到文件，便于脚本汇总
        """);
}

internal sealed class WorkerResult
{
    public Int64 Requests;
    public Int64 Errors;
    public Int64 Bytes;
    public Int64 Events;
    /// <summary>ws 模式下成功建立的 WebSocket 连接数（每条连接一个升级握手）。</summary>
    public Int64 Connections;
    /// <summary>首个成功响应实际协商到的协议（"1.1" / "2"）。</summary>
    public String? Protocol;
    public List<Double> Latencies { get; }
    public List<Double> TimeToFirstByte { get; }
    public List<Double> ConnectLatencies { get; }

    public WorkerResult(Boolean collect)
    {
        Latencies = collect ? new List<Double>(8192) : new List<Double>(0);
        TimeToFirstByte = collect ? new List<Double>(1024) : new List<Double>(0);
        ConnectLatencies = collect ? new List<Double>(1024) : new List<Double>(0);
    }
}

internal sealed class BenchResult
{
    public Double Seconds;
    public Int64 Requests;
    public Int64 Errors;
    public Int64 Bytes;
    public Int64 Events;
    public Double Mean;
    public Double P50, P90, P95, P99, Max;
    public Double TtfbP50, TtfbP95;
    /// <summary>ws 模式：建立的连接数（= 升级握手次数）与握手延迟分位。</summary>
    public Int64 Connections;
    public Double ConnectP50, ConnectP95;
    public String Mode = "json";
    /// <summary>实际协商到的 HTTP 版本；用 --http2 时若这里不是 2，说明数据不能当 h2 用。</summary>
    public String? Protocol;

    public Double Rps => Seconds > 0 ? Requests / Seconds : 0;
    public Double ConnPerSecond => Seconds > 0 ? Connections / Seconds : 0;
    public Double Mbps => Seconds > 0 ? Bytes / Seconds / 1024 / 1024 : 0;
    public Double EventRate => Seconds > 0 ? Events / Seconds : 0;
    public Double ErrorRate => Requests > 0 ? (Double)Errors / Requests * 100 : 0;

    public static BenchResult Aggregate(WorkerResult[] workers, Double seconds, String mode)
    {
        var result = new BenchResult { Seconds = seconds, Mode = mode };

        var latencies = new List<Double>();
        var ttfb = new List<Double>();
        var connects = new List<Double>();
        foreach (var worker in workers)
        {
            result.Protocol ??= worker.Protocol;
            result.Requests += worker.Requests;
            result.Errors += worker.Errors;
            result.Bytes += worker.Bytes;
            result.Events += worker.Events;
            result.Connections += worker.Connections;
            if (worker.Latencies.Count > 0) latencies.AddRange(worker.Latencies);
            if (worker.TimeToFirstByte.Count > 0) ttfb.AddRange(worker.TimeToFirstByte);
            if (worker.ConnectLatencies.Count > 0) connects.AddRange(worker.ConnectLatencies);
        }

        if (connects.Count > 0)
        {
            connects.Sort();
            result.ConnectP50 = Percentile(connects, 50);
            result.ConnectP95 = Percentile(connects, 95);
        }

        if (latencies.Count > 0)
        {
            latencies.Sort();
            result.Mean = latencies.Average();
            result.P50 = Percentile(latencies, 50);
            result.P90 = Percentile(latencies, 90);
            result.P95 = Percentile(latencies, 95);
            result.P99 = Percentile(latencies, 99);
            result.Max = latencies[^1];
        }

        if (ttfb.Count > 0)
        {
            ttfb.Sort();
            result.TtfbP50 = Percentile(ttfb, 50);
            result.TtfbP95 = Percentile(ttfb, 95);
        }

        return result;
    }

    private static Double Percentile(List<Double> sorted, Double percentile)
    {
        if (sorted.Count == 0) return 0;
        var rank = percentile / 100.0 * (sorted.Count - 1);
        var low = (Int32)Math.Floor(rank);
        var high = (Int32)Math.Ceiling(rank);
        return sorted[low] + (sorted[high] - sorted[low]) * (rank - low);
    }

    public void Print(BenchOptions options)
    {
        Console.WriteLine();
        Console.WriteLine($"[{options.Label}] mode={options.Mode} concurrency={options.Concurrency}"
                          + (options.Connections > 0 ? $" connections={options.Connections}" : "")
                          + (options.Mode == "ws" ? $" ws-size={options.WsMessageSize}"
                              + (options.WsReconnect ? " reconnect" : "")
                              + (options.WsInterval > 0 ? $" interval={options.WsInterval}ms" : "") : "")
                          + $" http={Protocol ?? "?"} duration={Seconds:0.#}s"
                          + (options.AcceptGzip ? " accept-gzip" : ""));
        if (options.Mode == "ws")
        {
            Console.WriteLine($"  消息数   : {Requests}（失败 {Errors}，{ErrorRate:0.00}%）");
            Console.WriteLine($"  消息吞吐 : {Rps:0.0} msg/s");
            Console.WriteLine($"  连接数   : {Connections}（{ConnPerSecond:0.0} conn/s）");
            if (ConnectP50 > 0)
                Console.WriteLine($"  握手(ms) : p50 {ConnectP50:0.00}  p95 {ConnectP95:0.00}");
            if (Bytes > 0) Console.WriteLine($"  线缆带宽 : {Mbps:0.00} MB/s（{Bytes / 1024.0 / 1024.0:0.0} MB）");
            Console.WriteLine($"  往返(ms) : avg {Mean:0.00}  p50 {P50:0.00}  p90 {P90:0.00}  p95 {P95:0.00}  p99 {P99:0.00}  max {Max:0.00}");
            Console.WriteLine();
            return;
        }
        Console.WriteLine($"  请求数   : {Requests}（失败 {Errors}，{ErrorRate:0.00}%）");
        Console.WriteLine($"  吞吐     : {Rps:0.0} req/s");
        if (Bytes > 0) Console.WriteLine($"  线缆带宽 : {Mbps:0.00} MB/s（{Bytes / 1024.0 / 1024.0:0.0} MB）");
        if (Events > 0) Console.WriteLine($"  事件吞吐 : {EventRate:0.0} events/s（共 {Events}）");
        Console.WriteLine($"  延迟(ms) : avg {Mean:0.00}  p50 {P50:0.00}  p90 {P90:0.00}  p95 {P95:0.00}  p99 {P99:0.00}  max {Max:0.00}");
        if (TtfbP50 > 0 || TtfbP95 > 0)
            Console.WriteLine($"  首包(ms) : p50 {TtfbP50:0.00}  p95 {TtfbP95:0.00}");
        Console.WriteLine();
    }

    public String ToJson(BenchOptions options) => JsonSerializer.Serialize(new
    {
        label = options.Label,
        mode = options.Mode,
        url = options.Url,
        httpVersion = Protocol,
        concurrency = options.Concurrency,
        connections = options.Connections > 0 ? options.Connections : options.Concurrency,
        durationSeconds = Math.Round(Seconds, 3),
        acceptGzip = options.AcceptGzip,
        requests = Requests,
        errors = Errors,
        errorRatePercent = Math.Round(ErrorRate, 4),
        rps = Math.Round(Rps, 2),
        mbPerSecond = Math.Round(Mbps, 3),
        events = Events,
        eventsPerSecond = Math.Round(EventRate, 2),
        // 与上面的 connections（连接池上限）区分：这个是 ws 实际建立的握手次数。
        wsConnections = Connections,
        wsConnectionsPerSecond = Math.Round(ConnPerSecond, 2),
        connectLatencyMs = new { p50 = Math.Round(ConnectP50, 3), p95 = Math.Round(ConnectP95, 3) },
        wsMessageSize = options.Mode == "ws" ? options.WsMessageSize : 0,
        wsReconnect = options.WsReconnect,
        wsIntervalMs = options.WsInterval,
        latencyMs = new
        {
            mean = Math.Round(Mean, 3),
            p50 = Math.Round(P50, 3),
            p90 = Math.Round(P90, 3),
            p95 = Math.Round(P95, 3),
            p99 = Math.Round(P99, 3),
            max = Math.Round(Max, 3)
        },
        ttfbMs = new { p50 = Math.Round(TtfbP50, 3), p95 = Math.Round(TtfbP95, 3) }
    }, new JsonSerializerOptions { WriteIndented = true });
}
