using System.Globalization;
using System.IO.Compression;
using System.IO.Pipelines;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// 带"最小体积阈值"的响应压缩中间件（对应 nginx 的 gzip + gzip_min_length）。
///
/// 为什么不用框架自带的 UseResponseCompression：
///   Microsoft.AspNetCore.ResponseCompression.ResponseCompressionOptions 只有
///   EnableForHttps / Providers / MimeTypes / ExcludedMimeTypes 四个属性，**没有最小体积阈值**。
///   框架的语义是"只要客户端接受 gzip 就压"，于是 30 字节的 JSON 也会被包成 100 多字节的 gzip 帧：
///   客户端体积反而变大、网关每请求多一次 gzip 初始化与 DEFLATE 收尾、CPU 与延迟双输。
///   实测小响应占比高的 API 网关，这一项能吃掉可观的 CPU（见 docs/Performance-Baseline）。
///
/// 本实现的行为（纯 BCL，零第三方 NuGet）：
///   1) Content-Length 已知：小于阈值直接透传，大于等于阈值立即压缩——不需要缓冲，零额外内存。
///   2) Content-Length 未知（chunked）：先缓冲至阈值，达到阈值才切换成 gzip；
///      缓冲区不足阈值就遇到 Flush/StartAsync/Complete 时按"不压缩"原样透传（正确性优先）。
///   3) 静态文件 SendFile 路径直接透传（大文件压缩只增加 CPU 与内存）。
///   4) 已有 Content-Encoding / Content-Range、升级请求（WebSocket/gRPC）、不可压缩 MIME 一律不接管。
///
/// 压缩级别默认 Fastest：网关是吞吐型中间件，Optimal 换来的几个百分点压缩率不值得翻倍的 CPU。
/// </summary>
public sealed class ThresholdResponseCompressionMiddleware
{
    /// <summary>
    /// 唯一支持的编码。只做 gzip：与 nginx 默认配置一致，且 gzip 在 net6/net8/net10 上行为完全相同
    /// （Brotli 的分级 API 在三个 TFM 上有差异，会破坏"零条件编译"的约定）。
    /// </summary>
    internal const string GzipCodingName = "gzip";

    private readonly RequestDelegate _next;
    private readonly CompressionOptions _options;
    private readonly HashSet<string> _mimeTypes;
    private readonly CompressionLevel _level;

    public ThresholdResponseCompressionMiddleware(RequestDelegate next, CompressionOptions options)
    {
        _next = next;
        _options = options;
        _mimeTypes = new HashSet<string>(options.MimeTypes ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);

        // Enum.TryParse 只在运行期按名字匹配：net6 上 "SmallestSize"（net7 才引入）会解析失败并回落到 Fastest，
        // 这样三个目标框架共用同一份代码，无需 #if 条件编译。
        _level = Enum.TryParse<CompressionLevel>(options.Level, ignoreCase: true, out var level)
            ? level
            : CompressionLevel.Fastest;
    }

    public Task Invoke(HttpContext context)
    {
        if (!ShouldHandle(context))
        {
            return _next(context);
        }

        var original = context.Features.Get<IHttpResponseBodyFeature>();
        if (original is null)
        {
            return _next(context);
        }

        var body = new CompressionBody(context, original, _options, _mimeTypes, _level);
        context.Features.Set<IHttpResponseBodyFeature>(body);
        return InvokeCoreAsync(context, body, original);
    }

    private async Task InvokeCoreAsync(HttpContext context, CompressionBody body, IHttpResponseBodyFeature original)
    {
        try
        {
            await _next(context);
            // 必须在还原 feature 之前收尾，否则 gzip 尾帧写不出去，客户端会拿到被截断的响应。
            await body.FinishAsync();
        }
        finally
        {
            context.Features.Set(original);
        }
    }

    /// <summary>请求级别的快速筛选：只要能确定"这个请求不可能压缩"，就完全不接管响应体。</summary>
    private bool ShouldHandle(HttpContext context)
    {
        if (!_options.Enabled) return false;

        var request = context.Request;
        if (HttpMethods.IsHead(request.Method)) return false;
        if (request.IsHttps && !_options.EnableForHttps) return false;
        if (context.WebSockets.IsWebSocketRequest) return false;
        // WebSocket / HTTP2 升级请求会变成双向长流，接管响应体没有任何意义且可能破坏握手。
        if (request.Headers.ContainsKey("Upgrade")) return false;

        return AcceptsGzip(request.Headers["Accept-Encoding"]);
    }

    /// <summary>
    /// 解析 Accept-Encoding，判断客户端是否接受 gzip（支持 gzip;q=、* 通配与 q=0 显式拒绝）。
    /// 手工解析而不是用框架的 MediaTypeHeaderValue：这里只需要一个布尔，避免每请求构造对象数组。
    /// </summary>
    internal static bool AcceptsGzip(StringValues acceptEncoding)
    {
        if (acceptEncoding.Count == 0) return false;

        var hasExplicitGzip = false;
        var gzipQuality = 0.0;
        var hasWildcard = false;
        var wildcardQuality = 0.0;

        foreach (var raw in acceptEncoding)
        {
            if (string.IsNullOrEmpty(raw)) continue;

            foreach (var part in raw.Split(','))
            {
                var token = part.AsSpan().Trim();
                if (token.IsEmpty) continue;

                var semicolon = token.IndexOf(';');
                var coding = semicolon < 0 ? token : token[..semicolon].Trim();
                var quality = semicolon < 0 ? 1.0 : ParseQuality(token[(semicolon + 1)..]);

                if (coding.Equals(GzipCodingName.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    hasExplicitGzip = true;
                    gzipQuality = quality;
                }
                else if (coding.Equals("*".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    hasWildcard = true;
                    wildcardQuality = quality;
                }
            }
        }

        // 显式 gzip（含 q=0）优先于通配符：RFC 9110 中 `gzip;q=0, *` 仍表示客户端拒绝 gzip，
        // 不能被后面的 `*` 覆盖。只有未显式提及 gzip 时才看通配符的 q 值。
        if (hasExplicitGzip) return gzipQuality > 0;
        return hasWildcard && wildcardQuality > 0;
    }

    private static double ParseQuality(ReadOnlySpan<char> parameters)
    {
        foreach (var param in parameters.ToString().Split(';'))
        {
            var item = param.AsSpan().Trim();
            if (item.Length < 2) continue;
            if (!item.StartsWith("q=".AsSpan(), StringComparison.OrdinalIgnoreCase)) continue;
            if (double.TryParse(item[2..], NumberStyles.Float, CultureInfo.InvariantCulture, out var q)
                && q >= 0 && q <= 1)
            {
                return q;
            }
            return 1.0;
        }
        return 1.0;
    }
}

/// <summary>
/// 接管响应体的流：先按阈值判断"压不压"，再决定把字节交给 GZipStream 还是原样透传。
/// 同时实现 Stream 与 IHttpResponseBodyFeature，使 <c>Response.Body</c> 与
/// <c>Response.BodyWriter</c> 两条写路径都落到同一套判定上。
/// </summary>
internal sealed class CompressionBody : Stream, IHttpResponseBodyFeature
{
    private enum Decision
    {
        /// <summary>还不确定：已缓冲的数据不足以做决定。</summary>
        Pending,
        Compress,
        PassThrough
    }

    private readonly HttpContext _context;
    private readonly IHttpResponseBodyFeature _inner;
    private readonly HashSet<string> _mimeTypes;
    private readonly CompressionLevel _level;
    private readonly int _minimumBytes;

    private MemoryStream? _buffer;
    private GZipStream? _gzip;
    private PipeWriter? _writer;
    private Decision _decision = Decision.Pending;
    private bool _finished;

    public CompressionBody(HttpContext context, IHttpResponseBodyFeature inner,
        CompressionOptions options, HashSet<string> mimeTypes, CompressionLevel level)
    {
        _context = context;
        _inner = inner;
        _mimeTypes = mimeTypes;
        _level = level;
        // 0 表示不设阈值（对齐 nginx gzip_min_length 0 的语义：一律压缩）。
        _minimumBytes = Math.Max(0, options.MinimumBodyBytes);
    }

    // ---------- IHttpResponseBodyFeature ----------

    public Stream Stream => this;

    public PipeWriter Writer => _writer ??= PipeWriter.Create(this, new StreamPipeWriterOptions(leaveOpen: true));

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        // 头一旦发出就改不了 Content-Encoding，因此这里必须把决定定下来：
        // 有 Content-Length 时按长度判定（最常见路径：静态文件、JSON API、YARP 代理响应）；
        // 没有长度且缓冲仍不足阈值时，头马上就要发出，只能按"不压缩"锁定并先刷出已缓冲前缀，
        // 不能把 chunked 小响应硬压成 gzip（那正是本中间件存在的意义）。
        var decision = EnsureDecided(force: true);
        if (decision == Decision.Compress)
        {
            EnsureGzip();
            await DrainBufferAsync();
        }
        else if (decision == Decision.PassThrough)
        {
            await FlushBufferToInnerAsync(cancellationToken);
        }
        await _inner.StartAsync(cancellationToken);
    }

    public async Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
    {
        // SendFile 只会出现在静态大文件场景，压缩纯属自找 CPU 与内存。
        await SwitchToPassThroughAsync(cancellationToken);
        await _inner.SendFileAsync(path, offset, count, cancellationToken);
    }

    public async Task CompleteAsync()
    {
        await FinishAsync();
        await _inner.CompleteAsync();
    }

    public void DisableBuffering() => _inner.DisableBuffering();

    // ---------- Stream ----------

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => FlushAsync(default).GetAwaiter().GetResult();

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        if (_finished) return;

        var decision = EnsureDecided(force: false);
        if (decision == Decision.Pending)
        {
            // 缓冲区还没到阈值。Flush 的语义是"把已有数据交给客户端"，
            // 而此刻一旦发头就再也不能加 Content-Encoding，所以只能锁定为透传。
            // 影响面很小：可压缩 MIME + 未知长度 + 单次输出不足阈值，才会走到这里。
            await SwitchToPassThroughAsync(cancellationToken);
            await _inner.Stream.FlushAsync(cancellationToken);
            return;
        }

        if (decision == Decision.Compress)
        {
            var gzip = EnsureGzip();
            await DrainBufferAsync();
            await gzip.FlushAsync(cancellationToken);
            return;
        }

        await _inner.Stream.FlushAsync(cancellationToken);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_finished) throw new InvalidOperationException("响应体已完成，不能再写入。");
        if (buffer.IsEmpty) return default;
        return WriteCoreAsync(buffer, cancellationToken);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(new ReadOnlyMemory<byte>(buffer, offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count)
        => WriteAsync(new ReadOnlyMemory<byte>(buffer, offset, count), default).AsTask().GetAwaiter().GetResult();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    // ---------- 内部实现 ----------

    private async ValueTask WriteCoreAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (EnsureDecided(force: false) == Decision.Pending)
        {
            _buffer ??= new MemoryStream(Math.Max(_minimumBytes, 4096));
            _buffer.Write(data.Span);
            if (_buffer.Length < _minimumBytes) return;

            // 攒够阈值，切换成 gzip。缓冲区里已经包含本次写入的数据，
            // 所以灌完缓冲后绝不能再写一遍 data，否则跨越阈值的那一块会重复一次。
            EnsureDecided(force: false);
            EnsureGzip();
            await DrainBufferAsync();
            return;
        }

        if (_decision == Decision.Compress)
        {
            var gzip = EnsureGzip();
            await DrainBufferAsync();
            await gzip.WriteAsync(data, cancellationToken);
            return;
        }

        await _inner.Stream.WriteAsync(data, cancellationToken);
    }

    /// <summary>
    /// 做出"压/不压"的决定。返回 Pending 表示数据还不够，调用方应继续缓冲。
    /// </summary>
    private Decision EnsureDecided(bool force)
    {
        if (_decision != Decision.Pending) return _decision;

        if (!CanCompress())
        {
            _decision = Decision.PassThrough;
            return _decision;
        }

        // 已知长度：不需要预读一个字节就能精确判断，这是最省的一条路径。
        var contentLength = _context.Response.ContentLength;
        if (contentLength.HasValue)
        {
            _decision = contentLength.Value >= _minimumBytes ? Decision.Compress : Decision.PassThrough;
            return _decision;
        }

        var buffered = _buffer?.Length ?? 0;
        if (buffered >= _minimumBytes)
        {
            _decision = Decision.Compress;
            return _decision;
        }

        if (force)
        {
            // 头即将发出而缓冲仍不足阈值：锁定透传，已缓冲前缀由调用方刷出。
            _decision = Decision.PassThrough;
            return _decision;
        }

        return Decision.Pending;
    }

    /// <summary>响应级别的判定：头能不能改、体能不能压。</summary>
    private bool CanCompress()
    {
        var response = _context.Response;

        if (response.HasStarted) return false;                                        // 头已发，改不了
        if (response.Headers.ContainsKey("Content-Encoding")) return false;           // 上游已压缩（gzip/br/zstd）
        if (response.Headers.ContainsKey("Content-Range")) return false;              // 分段响应，压缩会破坏 Range 语义

        var status = response.StatusCode;
        if (status < 200 || status == StatusCodes.Status204NoContent
            || status == StatusCodes.Status205ResetContent
            || status == StatusCodes.Status304NotModified)
        {
            return false;
        }

        return IsCompressibleMime(response.ContentType);
    }

    private bool IsCompressibleMime(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType)) return false;

        // "application/json; charset=utf-8" -> "application/json"
        var semicolon = contentType.IndexOf(';');
        var mediaType = semicolon < 0 ? contentType : contentType[..semicolon];
        return _mimeTypes.Contains(mediaType.Trim());
    }

    private GZipStream EnsureGzip()
    {
        if (_gzip is not null) return _gzip;

        var response = _context.Response;
        response.Headers["Content-Encoding"] = ThresholdResponseCompressionMiddleware.GzipCodingName;
        // 压缩后长度未知，必须清掉 Content-Length，否则客户端会按原长度读而卡住。
        response.ContentLength = null;
        AppendVary();

        // leaveOpen: true —— 底层流归 Kestrel 所有，这里不能替它关闭。
        // 注意：这里刻意不把缓冲区灌进 gzip，灌入必须走 DrainBufferAsync 的异步写，
        // 同步拷贝会在压缩流内部缓冲打满时同步写 Kestrel 的 HttpResponseStream，丢字节。
        _gzip = new GZipStream(_inner.Stream, _level, leaveOpen: true);
        return _gzip;
    }

    /// <summary>把阈值判定阶段攒下的原始字节异步灌进 gzip 流（仅一次）。</summary>
    private async ValueTask DrainBufferAsync()
    {
        if (_buffer is not { Length: > 0 } || _gzip is null) return;

        _buffer.Position = 0;
        await _buffer.CopyToAsync(_gzip);
        _buffer.SetLength(0);
    }

    private void AppendVary()
    {
        var headers = _context.Response.Headers;
        if (!headers.TryGetValue("Vary", out var vary) || StringValues.IsNullOrEmpty(vary))
        {
            headers["Vary"] = "Accept-Encoding";
            return;
        }

        // 已经有了别的 Vary（例如 Origin），按需追加，避免重复项。
        foreach (var value in vary)
        {
            if (value is not null && value.Contains("Accept-Encoding", StringComparison.OrdinalIgnoreCase)) return;
        }
        headers["Vary"] = vary + ", Accept-Encoding";
    }

    /// <summary>把阈值判定阶段攒下的原始字节异步透传到下游（仅一次）。</summary>
    private async Task FlushBufferToInnerAsync(CancellationToken cancellationToken)
    {
        if (_buffer is not { Length: > 0 }) return;
        _buffer.Position = 0;
        await _buffer.CopyToAsync(_inner.Stream, cancellationToken);
        _buffer.SetLength(0);
    }

    private async Task SwitchToPassThroughAsync(CancellationToken cancellationToken)
    {
        _decision = Decision.PassThrough;
        await FlushBufferToInnerAsync(cancellationToken);
    }

    /// <summary>收尾：把 gzip 尾帧写出去（或把缓冲的字节原样吐出去）。由中间件在管线返回后调用。</summary>
    public async Task FinishAsync()
    {
        if (_finished) return;
        _finished = true;

        if (_decision == Decision.Compress)
        {
            // 若头已标记 gzip 却一个字节都没写过，也要吐一个合法的空 gzip 帧，
            // 否则客户端解压会直接报"数据意外结束"。
            var gzip = EnsureGzip();
            await DrainBufferAsync();
            // 必须 DisposeAsync 而不是 Dispose：GZipStream.Dispose() 会用同步 Write 把尾帧
            // 直接写到 Kestrel 的 HttpResponseStream 上，那条同步路径会把最后几个字节丢掉，
            // 客户端拿到的是"缺结束标记"的 gzip（curl 不报错，解压直接 EOF）。
            await gzip.DisposeAsync();
        }
        else if (_buffer is { Length: > 0 })
        {
            _buffer.Position = 0;
            await _buffer.CopyToAsync(_inner.Stream);
        }

        _buffer?.Dispose();
        _buffer = null;
    }
}
