using System;
using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// 限流共享状态（单例）：持有全局令牌桶与 per-IP 分桶，并支持运行时热更新配置。
/// 配置 + 全局桶打包为不可变代快照，一次 Volatile.Write 发布，请求线程一次读取整代，
/// 避免"新配置 + 旧令牌桶"跨代组合。纯 BCL 实现。
/// 分桶键直接用 <see cref="IPAddress"/>（自带 Equals/GetHashCode 且不分配），
/// 避免每请求一次 <c>RemoteIpAddress.ToString()</c>；时间用单调的 <see cref="Environment.TickCount64"/>。
/// </summary>
public sealed class RateLimitState
{
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<IPAddress, IpBucket> _buckets = new();

    /// <summary>按 IP 分桶的条目：令牌桶 + 最近访问时间（用于空闲回收）。</summary>
    private sealed class IpBucket
    {
        private long _lastAccessMs;

        public IpBucket(SimpleRateLimiter limiter, long nowMs)
        {
            Limiter = limiter;
            _lastAccessMs = nowMs;
        }

        public SimpleRateLimiter Limiter { get; }
        public long LastAccessMs
        {
            get => Volatile.Read(ref _lastAccessMs);
            set => Volatile.Write(ref _lastAccessMs, value);
        }
    }

    /// <summary>一代完整限流配置：选项与由它构造的全局令牌桶必须配套。</summary>
    private sealed class Generation
    {
        public readonly RateLimitOptions Options;
        public readonly SimpleRateLimiter Global;

        /// <summary>X-Rate-Limit-Limit 头的值：每代常量，预格式化一次，省掉每请求一次 int.ToString()。</summary>
        public readonly string LimitHeader;

        public Generation(RateLimitOptions options)
        {
            Options = options;
            Global = CreateLimiter(options);
            LimitHeader = options.PerMinute.ToString();
        }
    }

    private Generation _generation;
    private long _lastEvictMs = Environment.TickCount64;
    private long _evictedBuckets;

    public RateLimitState(RateLimitOptions options) => _generation = new Generation(options);

    /// <summary>当前每分钟配额（用于 X-Rate-Limit-Limit 头）。</summary>
    public int PerMinute => Volatile.Read(ref _generation).Options.PerMinute;

    /// <summary>当前在册的 per-IP 分桶数量（受 <see cref="RateLimitOptions.MaxIpBuckets"/> 封顶）。</summary>
    public int BucketCount => _buckets.Count;

    /// <summary>
    /// 累计回收的空闲分桶数。**只看 <see cref="BucketCount"/> 判断不了回收是否有效**：
    /// 分桶表打满后，新 IP 会一边触发回收一边立刻补位，数量恒定在上限。
    /// 这个计数器增长才说明回收真的在删条目（长稳压测用它验证 <see cref="RateLimitOptions.BucketIdleMinutes"/>）。
    /// </summary>
    public long EvictedBuckets => Interlocked.Read(ref _evictedBuckets);

    /// <summary>当前每分钟配额的预格式化字符串（热路径直接用，避免每请求 int.ToString）。</summary>
    public string LimitHeader => Volatile.Read(ref _generation).LimitHeader;

    /// <summary>当前生效的限流配置（热重载后为最新代）。</summary>
    public RateLimitOptions Options => Volatile.Read(ref _generation).Options;

    /// <summary>
    /// 尝试获取令牌；返回是否放行与限流头数据。
    /// <paramref name="ip"/> 为空或 PerIp=false 时使用全局桶。
    /// </summary>
    public SimpleRateLimiter.RateLimitInfo Acquire(IPAddress? ip)
    {
        // 一次读取整代快照：后续 PerIp / MaxIpBuckets / 全局桶都来自同一代配置。
        var generation = Volatile.Read(ref _generation);
        var options = generation.Options;

        if (options.PerIp && ip is not null)
        {
            var now = Environment.TickCount64;
            if (!_buckets.TryGetValue(ip, out var bucket))
            {
                // 只对"新 IP"触发回收，且回收按 1 分钟节流，避免满桶后每请求 O(n) 全表扫描。
                TryEvictIdleBuckets(options, now);
                if (_buckets.Count < options.MaxIpBuckets)
                {
                    bucket = _buckets.GetOrAdd(ip, _ => new IpBucket(CreateLimiter(options), now));
                }
            }

            if (bucket is not null)
            {
                bucket.LastAccessMs = now;
                return bucket.Limiter.TryAcquireDetailed();
            }
        }

        return generation.Global.TryAcquireDetailed();
    }

    /// <summary>字符串 IP 重载（保留给管理端 / 测试调用）；解析失败按全局桶处理。</summary>
    public SimpleRateLimiter.RateLimitInfo Acquire(string? ip)
        => Acquire(IPAddress.TryParse(ip, out var address) ? address : null);

    /// <summary>热重载：构造新代（新配置 + 新全局桶）后原子发布，并清空按 IP 分桶按新参数重建。</summary>
    public void ApplyOptions(RateLimitOptions options)
    {
        var next = new Generation(options);
        lock (_gate)
        {
            Volatile.Write(ref _generation, next);
            _buckets.Clear();
        }
    }

    /// <summary>回收空闲 IP 桶；每分钟最多真正扫描一次。</summary>
    private void TryEvictIdleBuckets(RateLimitOptions options, long now)
    {
        const long scanIntervalMs = 60_000;
        var last = Interlocked.Read(ref _lastEvictMs);
        if (now - last < scanIntervalMs) return;
        if (Interlocked.CompareExchange(ref _lastEvictMs, now, last) != last) return;

        var idleThresholdMs = Math.Max(1, options.BucketIdleMinutes) * 60_000L;
        foreach (var kv in _buckets)
        {
            if (now - kv.Value.LastAccessMs > idleThresholdMs)
            {
                if (_buckets.TryRemove(kv.Key, out _)) Interlocked.Increment(ref _evictedBuckets);
            }
        }
    }

    private static SimpleRateLimiter CreateLimiter(RateLimitOptions options)
    {
        var burst = options.Burst > options.PerMinute ? options.Burst : options.PerMinute;
        return new SimpleRateLimiter(options.PerMinute, TimeSpan.FromMinutes(1), burst);
    }
}

/// <summary>
/// 限流中间件：基于 SimpleRateLimiter（纯 C# 令牌桶）实现，等价于 nginx 的 limit_req。
/// - 默认按客户端 IP 分桶（limit_req 按 remote_addr 计 key），桶数量有上限，超出回退全局桶；
/// - 输出 X-Rate-Limit-Limit / Remaining / Reset 标准响应头（对齐 Ocelot）；
/// - DelayEnabled=true 时超额请求最多等待 MaxDelayMs 毫秒平滑放行（对齐 nginx limit_req delay）；
/// - 超限（等待超时或非平滑模式）返回 429 + Retry-After。
/// 客户端 IP 取自 Connection.RemoteIpAddress——Program.cs 已通过 UseForwardedHeaders 还原。
/// </summary>
public class RateLimitMiddleware
{
    private readonly RequestDelegate _next;
    private readonly RateLimitState _state;
    private readonly GatewayMetrics? _metrics;

    public RateLimitMiddleware(RequestDelegate next, RateLimitState state, GatewayMetrics? metrics = null)
    {
        _next = next;
        _state = state;
        _metrics = metrics;
    }

    // 未启用 delay 平滑时整条路径同步完成：允许就直接返回下游 Task，拒绝才异步写 429。
    // 只有确实需要等待放行（delay 模式）的请求才进入异步等待循环。
    public Task Invoke(HttpContext context)
    {
        var options = _state.Options;
        // 直接传 IPAddress：分桶键不再需要 ToString()，省掉每请求一个字符串分配 + 字符串哈希。
        var ip = context.Connection.RemoteIpAddress;

        var info = _state.Acquire(ip);
        if (info.Allowed)
        {
            return Complete(context, info, delayed: false);
        }

        if (options.DelayEnabled)
        {
            var deadline = Environment.TickCount64 + Math.Max(0, options.MaxDelayMs);
            if (info.WaitMs > 0 && Environment.TickCount64 + info.WaitMs <= deadline)
            {
                return InvokeDelayedAsync(context, ip, info, deadline);
            }
        }

        return Complete(context, info, delayed: false);
    }

    private async Task InvokeDelayedAsync(HttpContext context, IPAddress? ip, SimpleRateLimiter.RateLimitInfo info, long deadline)
    {
        var delayed = false;
        while (!info.Allowed)
        {
            var delayMs = info.WaitMs;
            if (delayMs > 0 && Environment.TickCount64 + delayMs <= deadline)
            {
                delayed = true;
                await Task.Delay(delayMs);
                info = _state.Acquire(ip);
                continue;
            }
            break;
        }

        await Complete(context, info, delayed);
    }

    private Task Complete(HttpContext context, SimpleRateLimiter.RateLimitInfo info, bool delayed)
    {
        SetRateLimitHeaders(context, info);

        if (!info.Allowed)
        {
            _metrics?.RecordRateLimitRejected();
            GatewayLogger.Warn($"限流触发：{context.Connection.RemoteIpAddress} -> {context.Request.Path}");
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = info.ResetSeconds > 0 ? info.ResetSeconds.ToString() : "60";
            return context.Response.WriteAsync("Too Many Requests");
        }

        if (delayed) _metrics?.RecordRateLimitDelayed();
        _metrics?.RecordRateLimitAllowed();
        return _next(context);
    }

    private void SetRateLimitHeaders(HttpContext context, SimpleRateLimiter.RateLimitInfo info)
    {
        // 对齐 Ocelot 的 X-Rate-Limit-* 标准响应头
        var headers = context.Response.Headers;
        headers["X-Rate-Limit-Limit"] = _state.LimitHeader;
        headers["X-Rate-Limit-Remaining"] = ((long)info.Remaining).ToString();
        headers["X-Rate-Limit-Reset"] = info.ResetSeconds.ToString();
    }
}
