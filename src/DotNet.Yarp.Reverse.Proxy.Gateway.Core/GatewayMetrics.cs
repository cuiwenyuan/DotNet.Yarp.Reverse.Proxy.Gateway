using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// 网关运行指标采集器（纯 BCL，Interlocked + ConcurrentDictionary 原子计数）。
/// 基础指标：总请求数、并发数、耗时总和/最大值、按状态码分布、按路径前缀分布。
/// 治理指标：限流允许/拒绝/延迟、并发占用/拒绝/等待、熔断拒绝/成败/分桶状态、
/// 缓存命中/未命中/写入/绕过、重试请求/次数/耗尽/失败。
/// 通过 MetricsMiddleware 的 /metrics 端点以 Prometheus 文本格式暴露。
/// </summary>
public sealed class GatewayMetrics
{
    private long _totalRequests;
    private long _inFlight;
    private long _totalDurationMs;
    private long _maxDurationMs;
    // 状态码计数走定长数组 + Interlocked：每请求一次 AddOrUpdate 要拿桶锁、走委托调用；
    // 换成一次原子加即可，热路径零分配、无锁竞争点。覆盖 100–699（索引 = code - 100），
    // 越界状态码（如自定义 0 或 7xx）落到 _statusOther，行为与原先一致。
    private const int StatusCodeBase = 100;
    private const int StatusCodeRange = 600;
    private readonly long[] _statusCounts = new long[StatusCodeRange];
    private long _statusOther;
    private readonly ConcurrentDictionary<string, long> _pathCounts = new();
    private readonly bool _includePathLabels;
    private readonly int _maxPathLabels;
    /// <summary>超出上限后归入 other 的请求数：证明"总数没丢，只是不再细分"。</summary>
    private long _pathOverflow;
    private const string PathLabelOther = "other";

    private long _rateLimitAllowed;
    private long _rateLimitRejected;
    private long _rateLimitDelayed;

    private long _concurrencyAcquired;
    private long _concurrencyRejected;
    private long _concurrencyWaitMsTotal;
    private long _concurrencyWaitTimeouts;

    private long _circuitRejected;
    private long _circuitFailures;
    private long _circuitSuccesses;

    private long _cacheHits;
    private long _cacheMisses;
    private long _cacheStores;
    private long _cacheBypassed;

    private long _retryRequests;
    private long _retryAttempts;
    private long _retryExhausted;
    private long _retryFailures;

    private readonly ConcurrencyLimitState? _concurrencyState;
    private readonly CircuitBreakerRegistry? _circuitRegistry;
    private readonly RateLimitState? _rateLimitState;

    public GatewayMetrics(
        MetricsOptions options,
        ConcurrencyLimitState? concurrencyState = null,
        CircuitBreakerRegistry? circuitRegistry = null,
        RateLimitState? rateLimitState = null)
    {
        _includePathLabels = options.IncludePathLabels;
        // 0/负值不是"无限"，而是配置写错；夹到至少 1 个标签，避免 /metrics 被无界标签表拖死。
        _maxPathLabels = Math.Max(1, options.MaxPathLabels);
        _concurrencyState = concurrencyState;
        _circuitRegistry = circuitRegistry;
        _rateLimitState = rateLimitState;
    }

    /// <summary>请求开始：并发计数 +1。应在进入下游管线前调用。</summary>
    public void RecordStart() => Interlocked.Increment(ref _inFlight);

    /// <summary>请求结束：更新总量/耗时/状态码分布。</summary>
    public void RecordEnd(int statusCode, string? path, long elapsedMs)
    {
        Interlocked.Increment(ref _totalRequests);
        Interlocked.Add(ref _totalDurationMs, elapsedMs);
        Interlocked.Decrement(ref _inFlight);
        UpdateMax(ref _maxDurationMs, elapsedMs);

        // 状态码分布：数组下标命中即一次原子加，未命中计入 other
        var statusIndex = statusCode - StatusCodeBase;
        if ((uint)statusIndex < (uint)StatusCodeRange)
        {
            Interlocked.Increment(ref _statusCounts[statusIndex]);
        }
        else
        {
            Interlocked.Increment(ref _statusOther);
        }

        if (_includePathLabels)
        {
            var prefix = GetPathPrefix(path);
            // 先查再写：已知前缀 Hot 路径只多一次 TryGetValue，避免每次都构造委托。
            // 表满后新前缀归入 other（与状态码越界同构），不淘汰也不让表无界增长；
            // 并发下可能短暂超过上限几个条目，与 MaxIpBuckets 一样是近似约束。
            if (!_pathCounts.TryGetValue(prefix, out _) && _pathCounts.Count >= _maxPathLabels)
            {
                Interlocked.Increment(ref _pathOverflow);
                prefix = PathLabelOther;
            }
            _pathCounts.AddOrUpdate(prefix, 1, (_, c) => c + 1);
        }
    }

    /// <summary>当前路径标签数（含 other 桶）；受 MaxPathLabels 近似约束。</summary>
    public int PathLabelCount => _pathCounts.Count;

    /// <summary>因标签表已满而归入 other 的累计请求数。</summary>
    public long PathLabelOverflow => Interlocked.Read(ref _pathOverflow);

    // ---- WAF 威胁检测（类别标签有上限，防扫描器把标签表撑爆）----
    private const int MaxWafCategoryLabels = 64;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _wafDetectedByCategory = new();
    private long _wafDetectedTotal;
    private long _wafBlockedTotal;

    /// <summary>WAF 命中一次（按类别计数）。类别来自固定特征库，数量天然有限，仍设硬上限保险。</summary>
    public void RecordWafDetected(string? category)
    {
        Interlocked.Increment(ref _wafDetectedTotal);
        var key = string.IsNullOrEmpty(category) ? "other" : category;
        if (!_wafDetectedByCategory.ContainsKey(key) && _wafDetectedByCategory.Count >= MaxWafCategoryLabels)
            key = "other";
        _wafDetectedByCategory.AddOrUpdate(key, 1, (_, c) => c + 1);
    }

    /// <summary>WAF 拦截一次请求。</summary>
    public void RecordWafBlocked() => Interlocked.Increment(ref _wafBlockedTotal);

    public long WafDetectedTotal => Interlocked.Read(ref _wafDetectedTotal);
    public long WafBlockedTotal => Interlocked.Read(ref _wafBlockedTotal);
    public int WafCategoryCount => _wafDetectedByCategory.Count;

    public void RecordRateLimitAllowed() => Interlocked.Increment(ref _rateLimitAllowed);

    public void RecordRateLimitRejected() => Interlocked.Increment(ref _rateLimitRejected);

    public void RecordRateLimitDelayed() => Interlocked.Increment(ref _rateLimitDelayed);

    public void RecordConcurrencyAcquired() => Interlocked.Increment(ref _concurrencyAcquired);

    public void RecordConcurrencyRejected() => Interlocked.Increment(ref _concurrencyRejected);

    public void RecordConcurrencyWait(long waitMs)
    {
        if (waitMs > 0) Interlocked.Add(ref _concurrencyWaitMsTotal, waitMs);
    }

    public void RecordConcurrencyWaitTimeout() => Interlocked.Increment(ref _concurrencyWaitTimeouts);

    public void RecordCircuitRejected() => Interlocked.Increment(ref _circuitRejected);

    public void RecordCircuitFailure() => Interlocked.Increment(ref _circuitFailures);

    public void RecordCircuitSuccess() => Interlocked.Increment(ref _circuitSuccesses);

    public void RecordCacheHit() => Interlocked.Increment(ref _cacheHits);

    public void RecordCacheMiss() => Interlocked.Increment(ref _cacheMisses);

    public void RecordCacheStore() => Interlocked.Increment(ref _cacheStores);

    public void RecordCacheBypass() => Interlocked.Increment(ref _cacheBypassed);

    public void RecordRetryRequest() => Interlocked.Increment(ref _retryRequests);

    /// <summary>记录一次额外尝试；attempt 为本次请求的第几次重试（从 1 开始）。</summary>
    public void RecordRetryAttempt(int attempt)
    {
        if (attempt <= 0) return;
        Interlocked.Increment(ref _retryAttempts);
    }

    public void RecordRetryExhausted() => Interlocked.Increment(ref _retryExhausted);

    public void RecordRetryFailure() => Interlocked.Increment(ref _retryFailures);

    /// <summary>基础指标快照（供管理端点 /admin/status 使用）。</summary>
    public MetricsSnapshot GetSnapshot()
    {
        var statusCodes = new Dictionary<int, long>();
        for (var i = 0; i < _statusCounts.Length; i++)
        {
            var count = Interlocked.Read(ref _statusCounts[i]);
            if (count != 0) statusCodes[i + StatusCodeBase] = count;
        }
        var other = Interlocked.Read(ref _statusOther);
        if (other != 0) statusCodes[0] = other;

        return new MetricsSnapshot(
            Interlocked.Read(ref _totalRequests),
            Interlocked.Read(ref _inFlight),
            Interlocked.Read(ref _totalDurationMs),
            Interlocked.Read(ref _maxDurationMs),
            statusCodes);
    }

    /// <summary>治理指标快照（供管理端点 /admin/status 与排障使用）。</summary>
    public GovernanceMetricsSnapshot GetGovernanceSnapshot() => new(
        Interlocked.Read(ref _rateLimitAllowed),
        Interlocked.Read(ref _rateLimitRejected),
        Interlocked.Read(ref _rateLimitDelayed),
        Interlocked.Read(ref _concurrencyAcquired),
        Interlocked.Read(ref _concurrencyRejected),
        Interlocked.Read(ref _concurrencyWaitMsTotal),
        Interlocked.Read(ref _concurrencyWaitTimeouts),
        Interlocked.Read(ref _circuitRejected),
        Interlocked.Read(ref _circuitFailures),
        Interlocked.Read(ref _circuitSuccesses),
        Interlocked.Read(ref _cacheHits),
        Interlocked.Read(ref _cacheMisses),
        Interlocked.Read(ref _cacheStores),
        Interlocked.Read(ref _cacheBypassed),
        Interlocked.Read(ref _retryRequests),
        Interlocked.Read(ref _retryAttempts),
        Interlocked.Read(ref _retryExhausted),
        Interlocked.Read(ref _retryFailures));

    public readonly record struct MetricsSnapshot(
        long TotalRequests, long InFlight, long TotalDurationMs, long MaxDurationMs,
        IReadOnlyDictionary<int, long> StatusCodes);

    public readonly record struct GovernanceMetricsSnapshot(
        long RateLimitAllowed,
        long RateLimitRejected,
        long RateLimitDelayed,
        long ConcurrencyAcquired,
        long ConcurrencyRejected,
        long ConcurrencyWaitMsTotal,
        long ConcurrencyWaitTimeouts,
        long CircuitRejected,
        long CircuitFailures,
        long CircuitSuccesses,
        long CacheHits,
        long CacheMisses,
        long CacheStores,
        long CacheBypassed,
        long RetryRequests,
        long RetryAttempts,
        long RetryExhausted,
        long RetryFailures);

    /// <summary>渲染 Prometheus 文本格式指标。</summary>
    public string RenderPrometheus()
    {
        var sb = new StringBuilder(1024);

        // ---- 基础流量指标 ----
        AppendCounter(sb, "gateway_requests_total", "Total HTTP requests processed by the gateway.",
            Interlocked.Read(ref _totalRequests));
        AppendGauge(sb, "gateway_requests_inflight", "Currently in-flight requests.",
            Interlocked.Read(ref _inFlight));
        // Prometheus 约定：counter 名称必须以 _total 结尾（_sum 属于 histogram/summary）。
        AppendCounter(sb, "gateway_request_duration_ms_total", "Cumulative request duration in milliseconds.",
            Interlocked.Read(ref _totalDurationMs));
        AppendGauge(sb, "gateway_request_duration_ms_max", "Maximum request duration in milliseconds.",
            Interlocked.Read(ref _maxDurationMs));

        sb.Append("# HELP gateway_requests_by_status Requests by HTTP status code.\n");
        sb.Append("# TYPE gateway_requests_by_status counter\n");
        for (var i = 0; i < _statusCounts.Length; i++)
        {
            var count = Interlocked.Read(ref _statusCounts[i]);
            if (count == 0) continue;
            sb.Append("gateway_requests_by_status{code=\"").Append(i + StatusCodeBase).Append("\"} ").Append(count).Append('\n');
        }
        var otherCount = Interlocked.Read(ref _statusOther);
        if (otherCount != 0)
        {
            sb.Append("gateway_requests_by_status{code=\"other\"} ").Append(otherCount).Append('\n');
        }

        if (_includePathLabels)
        {
            // 条数放在逐条明细之前：长稳采样只读这一个数字，不必把几十 MB 的路径明细抓下来。
            AppendGauge(sb, "gateway_metrics_path_labels",
                "Current number of path labels tracked by the metrics collector.",
                _pathCounts.Count);
            AppendCounter(sb, "gateway_metrics_path_labels_overflow_total",
                "Requests attributed to path=\"other\" because the label cap was reached.",
                Interlocked.Read(ref _pathOverflow));
            sb.Append("# HELP gateway_requests_by_path Requests by path prefix.\n");
            sb.Append("# TYPE gateway_requests_by_path counter\n");
            foreach (var kv in _pathCounts.OrderBy(k => k.Key))
            {
                _pathCounts.TryGetValue(kv.Key, out var count);
                sb.Append("gateway_requests_by_path{path=\"").Append(EscapeLabelValue(kv.Key))
                  .Append("\"} ").Append(count).Append('\n');
            }
        }

        // ---- 限流（nginx limit_req）----
        AppendCounter(sb, "gateway_ratelimit_allowed_total", "Requests allowed by the rate limiter.",
            Interlocked.Read(ref _rateLimitAllowed));
        AppendCounter(sb, "gateway_ratelimit_rejected_total", "Requests rejected by the rate limiter (HTTP 429).",
            Interlocked.Read(ref _rateLimitRejected));
        AppendCounter(sb, "gateway_ratelimit_delayed_total", "Requests delayed by the rate limiter before being released.",
            Interlocked.Read(ref _rateLimitDelayed));
        if (_rateLimitState is not null)
        {
            // 长稳观测点：per-IP 分桶字典是"蓄水池"，正常应稳定在 MaxIpBuckets 附近并随空闲回收下降；
            // 只涨不降就说明回收失效（这正是短跑压测看不出来的那类漏）。
            AppendGauge(sb, "gateway_ratelimit_buckets",
                "Per-IP rate-limit buckets currently tracked (bounded by MaxIpBuckets).",
                _rateLimitState.BucketCount);
            // 分桶数恒定在上限时无法判断回收是否生效（删多少补多少），必须看这个累计值。
            AppendCounter(sb, "gateway_ratelimit_buckets_evicted_total",
                "Idle per-IP rate-limit buckets evicted so far (proves BucketIdleMinutes works).",
                _rateLimitState.EvictedBuckets);
        }

        // ---- 全局并发上限（nginx limit_conn）----
        AppendCounter(sb, "gateway_concurrency_acquired_total", "Requests that acquired a concurrency slot.",
            Interlocked.Read(ref _concurrencyAcquired));
        AppendCounter(sb, "gateway_concurrency_rejected_total", "Requests rejected because the concurrency limit was reached.",
            Interlocked.Read(ref _concurrencyRejected));
        AppendCounter(sb, "gateway_concurrency_wait_ms_total", "Total milliseconds spent waiting for a concurrency slot.",
            Interlocked.Read(ref _concurrencyWaitMsTotal));
        AppendCounter(sb, "gateway_concurrency_wait_timeouts_total", "Requests that timed out while waiting for a concurrency slot.",
            Interlocked.Read(ref _concurrencyWaitTimeouts));
        if (_concurrencyState is not null)
        {
            AppendGauge(sb, "gateway_concurrency_inflight", "Current in-flight requests holding a concurrency slot.",
                _concurrencyState.InFlight);
            AppendGauge(sb, "gateway_concurrency_peak_inflight", "Peak in-flight concurrency slots observed.",
                _concurrencyState.PeakInFlight);
            AppendGauge(sb, "gateway_concurrency_limit_max", "Configured maximum concurrency slots.",
                Math.Max(1, _concurrencyState.Options.MaxConcurrent));
        }

        // ---- 熔断（Ocelot QoS / Kong circuit-breaker）----
        AppendCounter(sb, "gateway_circuit_rejected_total", "Requests fast-failed while a circuit breaker was open or saturated.",
            Interlocked.Read(ref _circuitRejected));
        AppendCounter(sb, "gateway_circuit_failures_total", "Downstream failures recorded by circuit breakers.",
            Interlocked.Read(ref _circuitFailures));
        AppendCounter(sb, "gateway_circuit_successes_total", "Downstream successes recorded by circuit breakers.",
            Interlocked.Read(ref _circuitSuccesses));
        sb.Append("# HELP gateway_circuit_breaker_state Circuit breaker state by path bucket (0=closed, 1=open, 2=half-open).\n");
        sb.Append("# TYPE gateway_circuit_breaker_state gauge\n");
        if (_circuitRegistry is not null)
        {
            foreach (var kv in _circuitRegistry.Snapshot().OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                sb.Append("gateway_circuit_breaker_state{bucket=\"").Append(EscapeLabelValue(kv.Key))
                  .Append("\"} ").Append((int)kv.Value).Append('\n');
            }
        }

        // ---- 响应缓存（nginx proxy_cache）----
        AppendCounter(sb, "gateway_cache_hits_total", "Requests served from the response cache.",
            Interlocked.Read(ref _cacheHits));
        AppendCounter(sb, "gateway_cache_misses_total", "Cacheable requests that missed the response cache.",
            Interlocked.Read(ref _cacheMisses));
        AppendCounter(sb, "gateway_cache_stored_total", "Responses written to the response cache.",
            Interlocked.Read(ref _cacheStores));
        AppendCounter(sb, "gateway_cache_bypassed_total", "Requests bypassed caching by policy (non-idempotent or private headers).",
            Interlocked.Read(ref _cacheBypassed));

        // ---- 失败重试（nginx proxy_next_upstream）----
        AppendCounter(sb, "gateway_retry_requests_total", "Requests eligible for retry middleware.",
            Interlocked.Read(ref _retryRequests));
        AppendCounter(sb, "gateway_retry_attempts_total", "Additional upstream attempts triggered by retries.",
            Interlocked.Read(ref _retryAttempts));
        AppendCounter(sb, "gateway_retry_exhausted_total", "Requests whose retry budget was exhausted.",
            Interlocked.Read(ref _retryExhausted));
        AppendCounter(sb, "gateway_retry_failed_total", "Requests that finally failed after retries.",
            Interlocked.Read(ref _retryFailures));

        // ---- WAF 威胁检测 ----
        AppendCounter(sb, "gateway_waf_detected_total", "Requests that matched a WAF threat signature.",
            Interlocked.Read(ref _wafDetectedTotal));
        AppendCounter(sb, "gateway_waf_blocked_total", "Requests blocked by the WAF.",
            Interlocked.Read(ref _wafBlockedTotal));
        sb.Append("# HELP gateway_waf_detected_by_category_total WAF detections by threat category.\n");
        sb.Append("# TYPE gateway_waf_detected_by_category_total counter\n");
        foreach (var kv in _wafDetectedByCategory)
        {
            sb.Append("gateway_waf_detected_by_category_total{category=\"").Append(EscapeLabelValue(kv.Key))
              .Append("\"} ").Append(kv.Value).Append('\n');
        }

        return sb.ToString();
    }

    private static void AppendCounter(StringBuilder sb, string name, string help, long value)
    {
        sb.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
        sb.Append("# TYPE ").Append(name).Append(" counter\n");
        sb.Append(name).Append(' ').Append(value).Append('\n');
    }

    private static void AppendGauge(StringBuilder sb, string name, string help, long value)
    {
        sb.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
        sb.Append("# TYPE ").Append(name).Append(" gauge\n");
        sb.Append(name).Append(' ').Append(value).Append('\n');
    }

    private static string GetPathPrefix(string? path)
    {
        var key = path ?? "/";
        var idx = key.IndexOf('/', 1);
        return idx > 0 ? key[..idx] : key;
    }

    /// <summary>Prometheus 标签值转义：反斜杠、双引号与换行必须转义，避免破坏文本格式。</summary>
    internal static string EscapeLabelValue(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        return value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal);
    }

    private static void UpdateMax(ref long field, long value)
    {
        long current;
        while (value > (current = Interlocked.Read(ref field)))
        {
            Interlocked.CompareExchange(ref field, value, current);
        }
    }
}

/// <summary>
/// 监控指标中间件：最外层挂载。
/// - GET /metrics：返回 Prometheus 文本格式指标；
/// - GET /health：返回 200 ok（存活探针，等价 nginx 的 stub_status / health 端点）；
/// - 其余请求：记录总量/耗时/状态码分布后继续下游。
/// </summary>
public class MetricsMiddleware
{
    private readonly RequestDelegate _next;
    private readonly MetricsOptions _options;
    private readonly GatewayMetrics _metrics;

    // 单调时间戳 + 差值换算，避免每请求 new Stopwatch（class 分配）。
    private static readonly double MsPerTimestampTick = 1000.0 / Stopwatch.Frequency;

    public MetricsMiddleware(RequestDelegate next, MetricsOptions options, GatewayMetrics metrics)
    {
        _next = next;
        _options = options;
        _metrics = metrics;
    }

    public async Task Invoke(HttpContext context)
    {
        if (_options.Enabled && HttpMethods.IsGet(context.Request.Method))
        {
            if (context.Request.Path.Equals(_options.MetricsPath, StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "text/plain; version=0.0.4; charset=utf-8";
                await context.Response.WriteAsync(_metrics.RenderPrometheus());
                return;
            }

            if (context.Request.Path.Equals(_options.HealthPath, StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                await context.Response.WriteAsync("ok");
                return;
            }
        }

        var startTimestamp = Stopwatch.GetTimestamp();
        _metrics.RecordStart();
        try
        {
            await _next(context);
        }
        catch
        {
            // 未处理异常到达本层时 Response.StatusCode 通常仍是默认的 200；
            // 若不在抛出前修正，状态码分布会错误地记成 200。响应已开始则无法改写，保持原值。
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            }
            throw;
        }
        finally
        {
            var elapsedMs = (long)((Stopwatch.GetTimestamp() - startTimestamp) * MsPerTimestampTick);
            _metrics.RecordEnd(context.Response.StatusCode, context.Request.Path.Value, elapsedMs);
        }
    }
}
