using System.Buffers.Binary;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// 响应缓存中间件（对应 nginx 的 proxy_cache）。
/// 复用 SimpleMemoryCache（纯 BCL ConcurrentDictionary + TTL）缓存 GET/HEAD 的 200 响应：
///   - 命中缓存：直接以缓存的状态码/Content-Type/Content-Encoding/Vary/缓存体回复，不再转发到后端；
///   - 未命中：转发后端，响应完成后按 Cache-Control max-age（无则用 DefaultTtlSeconds）写入缓存；
///   - 保守策略：带 Authorization / Cookie / Range 的请求、升级请求不缓存；响应带
///     `Cache-Control: no-store/private/no-cache`、`Set-Cookie` 或已知 Content-Length 超限时不缓存；
///   - 防膨胀：超过 MaxCacheEntries 后不再写入新缓存；过期条目定期回收，不会永久占满配额。
///
/// 流式设计（修复旧实现"所有 GET 全量攒进 MemoryStream"的问题）：
///   - 未命中时用"旁路捕获流"接管响应体：所有字节立即原样直通给客户端（SSE / 大文件 / 分块推送
///     保持流式），同时只把不超过 MaxCacheResponseBytes 的前缀复制到私有缓冲；一旦超限立即停止捕获
///     并释放缓冲，后续字节只透传，不会把整个大响应攒进内存；
///   - 事件流（text/event-stream）、带 Vary 非 Accept-Encoding 维度的响应不捕获；
///   - 缓存 key 含 Host + Method + Path + Query + Accept-Encoding，避免多站点/多编码互相串缓存；
///   - Content-Encoding / Vary 与响应体打包进同一个缓存条目并原样恢复，命中不会丢编码头。
/// 纯 BCL 实现，不引入任何第三方 NuGet。
/// </summary>
public class ResponseCacheMiddleware
{
    // 单条缓存体上限：超过后停止捕获并释放缓冲（响应仍继续流式透传），避免缓存大对象导致内存放大。
    private const long MaxCacheResponseBytes = 8 * 1024 * 1024;

    private readonly RequestDelegate _next;
    private readonly CacheOptions _options;
    private readonly SimpleMemoryCache _cache;
    private readonly GatewayMetrics? _metrics;

    private readonly struct CacheMeta
    {
        public CacheMeta(int statusCode, string contentType, string cacheControl, string contentEncoding, string vary)
        {
            StatusCode = statusCode;
            ContentType = contentType;
            CacheControl = cacheControl;
            ContentEncoding = contentEncoding;
            Vary = vary;
        }

        public int StatusCode { get; }
        public string ContentType { get; }
        public string CacheControl { get; }
        public string ContentEncoding { get; }
        public string Vary { get; }
    }

    public ResponseCacheMiddleware(
        RequestDelegate next,
        CacheOptions options,
        SimpleMemoryCache cache,
        GatewayMetrics? metrics = null)
    {
        _next = next;
        _options = options;
        _cache = cache;
        _metrics = metrics;
    }

    // 关闭时直接同步透传，不做任何治理计数（关闭态不应承担每请求开销）。
    public Task Invoke(HttpContext context)
    {
        if (!_options.Enabled)
        {
            return _next(context);
        }

        if (!IsCacheableRequest(context))
        {
            _metrics?.RecordCacheBypass();
            return _next(context);
        }

        return InvokeCacheableAsync(context);
    }

    private async Task InvokeCacheableAsync(HttpContext context)
    {
        var key = BuildKey(context);

        // 命中缓存：body 与 meta 来自同一条目，不会错配。
        if (_cache.TryGet(key, out var cached) && TryUnpack(cached, out var meta, out var body))
        {
            _metrics?.RecordCacheHit();
            context.Response.StatusCode = meta.StatusCode;
            context.Response.ContentType = meta.ContentType;
            if (!string.IsNullOrEmpty(meta.CacheControl))
            {
                context.Response.Headers.CacheControl = meta.CacheControl;
            }
            if (!string.IsNullOrEmpty(meta.ContentEncoding))
            {
                context.Response.Headers.ContentEncoding = meta.ContentEncoding;
            }
            if (!string.IsNullOrEmpty(meta.Vary))
            {
                context.Response.Headers.Vary = meta.Vary;
            }
            if (!HttpMethods.IsHead(context.Request.Method))
            {
                context.Response.ContentLength = body.Length;
            }
            await context.Response.Body.WriteAsync(body);
            return;
        }

        _metrics?.RecordCacheMiss();

        var originalBody = context.Response.Body;
        var capture = new CacheCaptureStream(context, originalBody, _options, MaxCacheResponseBytes);
        context.Response.Body = capture;
        try
        {
            await _next(context);

            if (capture.TryTakeResult(out var newMeta, out var capturedBody))
            {
                var ttl = ResolveTtl(newMeta.CacheControl) ?? TimeSpan.FromSeconds(Math.Max(1, _options.DefaultTtlSeconds));
                PurgeExpiredIfNeeded();
                if (ttl > TimeSpan.Zero && _cache.Count < _options.MaxCacheEntries)
                {
                    _cache.Set(key, Pack(newMeta, capturedBody), ttl);
                    _metrics?.RecordCacheStore();
                }
            }
        }
        finally
        {
            // 无论成功/异常都只还原响应体；字节已经边写边直通，异常路径不会再补写半截缓冲。
            context.Response.Body = originalBody;
            capture.Release();
        }
    }

    /// <summary>
    /// 仅在配额已满时扫描过期条目：平时零开销，满额后能立即释放过期 key，
    /// 避免高基数 query 把配额占满导致缓存永久停止写入。
    /// </summary>
    private void PurgeExpiredIfNeeded()
    {
        if (_cache.Count >= _options.MaxCacheEntries) _cache.PurgeExpired();
    }

    /// <summary>[status:int32][ct][cc][ce][vary][body...]（每个字符串前置 int32 长度，UTF8）</summary>
    private static ReadOnlyMemory<byte> Pack(CacheMeta meta, ReadOnlyMemory<byte> body)
    {
        var ct = Encoding.UTF8.GetBytes(meta.ContentType ?? string.Empty);
        var cc = Encoding.UTF8.GetBytes(meta.CacheControl ?? string.Empty);
        var ce = Encoding.UTF8.GetBytes(meta.ContentEncoding ?? string.Empty);
        var vary = Encoding.UTF8.GetBytes(meta.Vary ?? string.Empty);

        var total = 4 + (4 + ct.Length) + (4 + cc.Length) + (4 + ce.Length) + (4 + vary.Length) + body.Length;
        var packed = new byte[total];
        var dest = packed.AsSpan();
        var pos = 0;

        BinaryPrimitives.WriteInt32LittleEndian(dest, meta.StatusCode);
        pos += 4;
        WriteString(dest, ref pos, ct);
        WriteString(dest, ref pos, cc);
        WriteString(dest, ref pos, ce);
        WriteString(dest, ref pos, vary);
        body.Span.CopyTo(dest[pos..]);
        return packed;
    }

    private static void WriteString(Span<byte> dest, ref int pos, byte[] value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(dest[pos..], value.Length);
        pos += 4;
        value.CopyTo(dest[pos..]);
        pos += value.Length;
    }

    private static bool TryUnpack(ReadOnlyMemory<byte> packed, out CacheMeta meta, out ReadOnlyMemory<byte> body)
    {
        meta = default;
        body = default;
        var span = packed.Span;
        if (span.Length < 4) return false;

        var statusCode = BinaryPrimitives.ReadInt32LittleEndian(span);
        var pos = 4;
        if (!TryReadString(span, ref pos, out var contentType)) return false;
        if (!TryReadString(span, ref pos, out var cacheControl)) return false;
        if (!TryReadString(span, ref pos, out var contentEncoding)) return false;
        if (!TryReadString(span, ref pos, out var vary)) return false;

        meta = new CacheMeta(statusCode, contentType, cacheControl, contentEncoding, vary);
        body = packed[pos..];
        return true;
    }

    private static bool TryReadString(ReadOnlySpan<byte> span, ref int pos, out string value)
    {
        value = string.Empty;
        if (span.Length - pos < 4) return false;
        var len = BinaryPrimitives.ReadInt32LittleEndian(span[pos..]);
        pos += 4;
        if (len < 0 || span.Length - pos < len) return false;
        value = len == 0 ? string.Empty : Encoding.UTF8.GetString(span.Slice(pos, len));
        pos += len;
        return true;
    }

    /// <summary>仅缓存幂等且无敏感头的请求。</summary>
    private static bool IsCacheableRequest(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            return false;
        }
        if (context.Request.Headers.ContainsKey("Authorization"))
        {
            return false;
        }
        if (context.Request.Headers.ContainsKey("Cookie"))
        {
            return false;
        }
        // 升级请求（WebSocket/gRPC 隧道）响应体是双向长流，不能接管。
        if (context.Request.Headers.ContainsKey("Upgrade") || context.WebSockets.IsWebSocketRequest)
        {
            return false;
        }
        // Range 请求可能拿到 206 局部内容，不进入共享缓存语义。
        if (context.Request.Headers.ContainsKey("Range"))
        {
            return false;
        }
        return true;
    }

    private static string BuildKey(HttpContext context)
    {
        // Host 区分虚拟主机；Accept-Encoding 区分后端可能返回的不同编码版本。
        return (context.Request.Host.Value ?? string.Empty) + "|" +
               context.Request.Method + "|" +
               (context.Request.Path.Value ?? string.Empty) + "|" +
               context.Request.QueryString.Value + "|" +
               context.Request.Headers.AcceptEncoding.ToString();
    }

    /// <summary>优先取响应 Cache-Control max-age，无则返回 null（用默认 TTL）。</summary>
    private static TimeSpan? ResolveTtl(string? cacheControl)
    {
        if (string.IsNullOrEmpty(cacheControl)) return null;
        foreach (var part in cacheControl.Split(','))
        {
            var kv = part.Trim().Split('=');
            if (kv.Length == 2 && kv[0].Trim().Equals("max-age", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(kv[1].Trim(), out var seconds))
            {
                return TimeSpan.FromSeconds(Math.Max(0, seconds));
            }
        }
        return null;
    }

    /// <summary>
    /// 旁路捕获流：写入字节立即直通下游（保持流式与首字节延迟），同时在限定上限内复制一份用于缓存。
    /// 一旦判定不可缓存或超过上限，立刻停止捕获并释放缓冲，后续写入变成纯透传。
    /// </summary>
    private sealed class CacheCaptureStream : Stream
    {
        private readonly HttpContext _context;
        private readonly Stream _inner;
        private readonly CacheOptions _options;
        private readonly int _limit;

        private MemoryStream? _buffer;
        private bool _decided;
        private bool _capturing;
        private CacheMeta _meta;

        public CacheCaptureStream(HttpContext context, Stream inner, CacheOptions options, long limit)
        {
            _context = context;
            _inner = inner;
            _options = options;
            _limit = (int)Math.Min(limit, int.MaxValue);
        }

        private void Decide()
        {
            if (_decided) return;
            _decided = true;

            var response = _context.Response;
            if (Array.IndexOf(_options.CacheableStatusCodes, response.StatusCode) < 0) return;

            var headers = response.Headers;

            // 响应显式禁止共享缓存时绝不接管：no-store/private/no-cache 以及 max-age=0。
            var cacheControl = headers.CacheControl.ToString();
            if (ForbidsSharedCache(cacheControl)) return;
            var maxAge = ResolveTtl(cacheControl);
            if (maxAge.HasValue && maxAge.Value <= TimeSpan.Zero) return;

            // 带 Set-Cookie 的响应通常与某个会话绑定，跳过以免命中时丢失会话语义或串内容。
            if (headers.ContainsKey("Set-Cookie")) return;

            // 已知长度就超过缓存体上限：连前缀都不复制，直接全程透传。
            if (response.ContentLength is long contentLength && contentLength > _limit) return;

            var vary = headers.Vary.ToString();
            if (HasUnsupportedVary(vary)) return;

            var contentType = response.ContentType ?? string.Empty;
            if (IsEventStream(contentType)) return;

            _meta = new CacheMeta(
                response.StatusCode,
                contentType,
                cacheControl,
                headers.ContentEncoding.ToString(),
                vary);
            _capturing = true;
        }

        private void Capture(ReadOnlySpan<byte> data)
        {
            Decide();
            if (!_capturing) return;

            if ((_buffer?.Length ?? 0) + data.Length > _limit)
            {
                // 超过单条缓存上限：停止捕获并释放缓冲，响应继续流式透传。
                _capturing = false;
                _buffer?.Dispose();
                _buffer = null;
                return;
            }

            _buffer ??= new MemoryStream();
            _buffer.Write(data);
        }

        internal bool TryTakeResult(out CacheMeta meta, out ReadOnlyMemory<byte> body)
        {
            meta = default;
            body = default;
            if (!_decided) Decide();
            if (!_capturing) return false;

            meta = _meta;
            body = _buffer is null
                ? ReadOnlyMemory<byte>.Empty
                : new ReadOnlyMemory<byte>(_buffer.GetBuffer(), 0, (int)_buffer.Length);
            return true;
        }

        internal void Release()
        {
            _capturing = false;
            _buffer?.Dispose();
            _buffer = null;
        }

        /// <summary>响应是否声明了禁止共享缓存/必须回源校验的指令。</summary>
        private static bool ForbidsSharedCache(string? cacheControl)
        {
            if (string.IsNullOrEmpty(cacheControl)) return false;
            foreach (var part in cacheControl.Split(','))
            {
                var token = part.AsSpan().Trim();
                if (token.IsEmpty) continue;
                var eq = token.IndexOf('=');
                if (eq >= 0) token = token[..eq].Trim();
                if (token.Equals("no-store".AsSpan(), StringComparison.OrdinalIgnoreCase)
                    || token.Equals("private".AsSpan(), StringComparison.OrdinalIgnoreCase)
                    || token.Equals("no-cache".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>只允许按 Accept-Encoding 区分变体（已在 key 中）；其它 Vary 维度无法安全命中。</summary>
        private static bool HasUnsupportedVary(string? vary)
        {
            if (string.IsNullOrEmpty(vary)) return false;
            foreach (var part in vary.Split(','))
            {
                var token = part.Trim();
                if (token.Length == 0) continue;
                if (!token.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static bool IsEventStream(string contentType)
        {
            return contentType.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty) return default;
            Capture(buffer.Span);
            return _inner.WriteAsync(buffer, cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(new ReadOnlyMemory<byte>(buffer, offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count)
            => WriteAsync(new ReadOnlyMemory<byte>(buffer, offset, count), default).AsTask().GetAwaiter().GetResult();

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            // Flush 前先把元数据快照下来：响应一旦 Start 之后响应头就不宜再读取。
            Decide();
            return _inner.FlushAsync(cancellationToken);
        }

        public override void Flush() => FlushAsync(default).GetAwaiter().GetResult();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
