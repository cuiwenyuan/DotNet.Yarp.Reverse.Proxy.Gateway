using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// WAF 自动封禁状态（单例，纯 BCL）。移植自 NewLife.Cube 的 AccessService/BlockService 思路，
/// 但用内存滑动窗口替代其数据库 + 缓存依赖，保持零新增 NuGet。
///
/// 两种状态：
/// 1) per-IP 攻击计数窗口：同 IP 在窗口内触发 Level 2 攻击达阈值 → 封禁一段时间；
/// 2) 全局升级窗口：短时间内大量攻击事件 → 对所有 IP 临时收紧拦截，到期自动回落。
/// 使用单调时钟 TickCount64（不受 NTP 回拨影响），分桶数有硬上限防无界增长。
/// </summary>
public sealed class WafState
{
    private const int MaxBlockBuckets = 10000;

    private sealed class StrikeBucket
    {
        public int Count;
        public long WindowStartMs;
        public long BlockedUntilMs;
    }

    private readonly ConcurrentDictionary<IPAddress, StrikeBucket> _strikes = new();
    private long _globalWindowStartMs = Environment.TickCount64;
    private int _globalCount;
    private long _globalEscalateUntilMs;

    private WafOptions _options;

    public WafState(WafOptions options)
    {
        _options = options;
        _globalWindowStartMs = Environment.TickCount64;
    }

    /// <summary>当前被自动封禁的 IP 数（近似）。</summary>
    public int BlockedIpCount
    {
        get
        {
            var now = Environment.TickCount64;
            var n = 0;
            foreach (var kv in _strikes)
            {
                if (Volatile.Read(ref kv.Value.BlockedUntilMs) > now) n++;
            }
            return n;
        }
    }

    /// <summary>当前是否处于全局临时收紧状态。</summary>
    public bool IsGloballyEscalated
    {
        get
        {
            ResetGlobalWindowIfExpired(Environment.TickCount64, Volatile.Read(ref _options));
            return Volatile.Read(ref _globalEscalateUntilMs) > Environment.TickCount64;
        }
    }

    /// <summary>
    /// 记录一次 Level 2 攻击，返回本次是否应拦截该请求。
    /// - Mode=3：同 IP 达阈值或全局升级时拦截；
    /// - 其它模式：状态机不参与判定，返回 false，由中间件按 Mode 决定。
    /// </summary>
    public bool RecordAttack(IPAddress? ip)
    {
        var options = Volatile.Read(ref _options);
        if (options.Mode != 3) return false;

        var now = Environment.TickCount64;
        var windowMs = Math.Max(1, options.AutoBlockWindowSeconds) * 1000L;
        var escalate = TrackGlobal(now, options);

        if (ip is null) return escalate;

        if (!_strikes.TryGetValue(ip, out var bucket))
        {
            if (_strikes.Count >= MaxBlockBuckets) return escalate; // 打满则只靠全局升级兜底
            bucket = _strikes.GetOrAdd(ip, _ => new StrikeBucket { WindowStartMs = now });
        }

        lock (bucket)
        {
            // 封禁期内直接拒绝
            if (bucket.BlockedUntilMs > now) return true;

            if (now - bucket.WindowStartMs > windowMs)
            {
                bucket.WindowStartMs = now;
                bucket.Count = 0;
            }
            bucket.Count++;
            var hit = bucket.Count >= Math.Max(1, options.AutoBlockTimes);
            if (hit)
            {
                bucket.BlockedUntilMs = now + Math.Max(1, options.AutoBlockDurationSeconds) * 1000L;
                bucket.Count = 0;
                bucket.WindowStartMs = now;
            }
            return hit || escalate;
        }
    }

    /// <summary>检查该 IP 当前是否处于自动封禁期（用于被封后所有请求都拒绝，而非仅命中攻击的请求）。</summary>
    public bool IsBlocked(IPAddress? ip)
    {
        if (ip is null) return false;
        if (!_strikes.TryGetValue(ip, out var bucket)) return false;
        return Volatile.Read(ref bucket.BlockedUntilMs) > Environment.TickCount64;
    }

    private bool TrackGlobal(long now, WafOptions options)
    {
        ResetGlobalWindowIfExpired(now, options);
        if (Volatile.Read(ref _globalEscalateUntilMs) > now) return true;

        if (Interlocked.Increment(ref _globalCount) >= Math.Max(1, options.GlobalEscalateTimes))
        {
            Volatile.Write(ref _globalEscalateUntilMs,
                now + Math.Max(1, options.GlobalEscalateHoldSeconds) * 1000L);
            return true;
        }
        return false;
    }

    private void ResetGlobalWindowIfExpired(long now, WafOptions options)
    {
        var windowMs = Math.Max(1, options.GlobalEscalateWindowSeconds) * 1000L;
        var start = Volatile.Read(ref _globalWindowStartMs);
        if (now - start <= windowMs) return;
        if (Interlocked.CompareExchange(ref _globalWindowStartMs, now, start) != start) return;
        Interlocked.Exchange(ref _globalCount, 0);
        Volatile.Write(ref _globalEscalateUntilMs, 0);
    }

    /// <summary>
    /// 热重载：发布新配置代；清空封禁状态（新规则从干净状态开始，避免旧阈值残留）。
    /// </summary>
    public void ApplyOptions(WafOptions options)
    {
        Volatile.Write(ref _options, options);
        _strikes.Clear();
        Interlocked.Exchange(ref _globalCount, 0);
        Volatile.Write(ref _globalEscalateUntilMs, 0);
        Volatile.Write(ref _globalWindowStartMs, Environment.TickCount64);
    }
}

/// <summary>
/// WAF 中间件。移植 NewLife.Cube 的内置威胁检测与分级处置思路：
/// - Mode 1=观察（只记日志/指标）；2=拦截；3=自动（配合 WafState 封禁）。
/// - 默认只扫 URL（含查询串）与 UA，零缓冲成本；ScanBody 需显式开启且只扫小体积文本。
/// - 管理/指标端点默认豁免，避免运维面被自身查询参数误伤。
/// 自身短路于治理链最前，被拦截请求不进入限流/认证/YARP。
/// </summary>
public class WafMiddleware
{
    private readonly RequestDelegate _next;
    private readonly WafOptions _options;
    private readonly WafState _state;
    private readonly GatewayMetrics? _metrics;

    public WafMiddleware(RequestDelegate next, WafOptions options, WafState state, GatewayMetrics? metrics = null)
    {
        _next = next;
        _options = options;
        _state = state;
        _metrics = metrics;
    }

    public async Task Invoke(HttpContext context)
    {
        var options = _options;
        if (!options.Enabled || options.Mode <= 0)
        {
            await _next(context);
            return;
        }

        // 自动封禁期内：所有请求直接拒绝（不只命中攻击特征的）
        var ip = context.Connection.RemoteIpAddress;
        if (options.Mode == 3 && _state.IsBlocked(ip))
        {
            _metrics?.RecordWafBlocked();
            context.Response.StatusCode = NormalizeStatus(options.StatusCode);
            await context.Response.WriteAsync(options.BlockContent);
            return;
        }

        var path = context.Request.Path.Value ?? string.Empty;
        var ua = context.Request.Headers.UserAgent.ToString();

        // 豁免判断（路径 / UA 通配符），放在检测前，零检测成本
        if (IsExempt(path, options.ExemptPaths) || IsExempt(ua, options.ExemptUserAgents))
        {
            await _next(context);
            return;
        }

        string? body = null;
        if (options.ScanBody && IsTextContentType(context.Request.ContentType))
        {
            body = await ReadBodyAsync(context.Request, options.MaxBodyBytes);
        }

        var url = context.Request.Path.Value ?? string.Empty;
        if (!string.IsNullOrEmpty(context.Request.QueryString.Value)) url += context.Request.QueryString.Value;

        WafThreat? threat = null;
        try
        {
            threat = WafDetector.Detect(options.ScanUrl ? url : null, body, ua);
        }
        catch (Exception ex)
        {
            // 检测异常绝不影响正常请求，记录后放行（防御性：正则均已设超时，理论上不会走到这里）
            GatewayLogger.Warn($"WAF 检测异常，已放行：{ex.Message}");
        }

        if (threat is not null)
        {
            _metrics?.RecordWafDetected(threat.Category);
            var shouldBlock = threat.Level >= 2 && options.Mode >= 2;
            var autoBlocked = options.Mode == 3 && _state.RecordAttack(ip);

            var detail = $"WAF 命中 [{threat.Category}]{threat.Pattern}@{threat.Target} " +
                         $"{context.Connection.RemoteIpAddress} -> {url}";
            if (options.LogSnippet) detail += $"；片段：{threat.Snippet}";
            if (shouldBlock || autoBlocked) GatewayLogger.Warn(detail + "（已拦截）");
            else GatewayLogger.Info(detail + "（观察）");

            if (shouldBlock || autoBlocked)
            {
                _metrics?.RecordWafBlocked();
                context.Response.StatusCode = NormalizeStatus(options.StatusCode);
                await context.Response.WriteAsync(options.BlockContent);
                return;
            }
        }

        await _next(context);
    }

    private static int NormalizeStatus(int code)
        => code >= 400 && code <= 599 ? code : StatusCodes.Status403Forbidden;

    /// <summary>通配符匹配：支持 * 与 ?，大小写不敏感；空规则不放行（避免配置失误全拦截）。</summary>
    private static bool IsExempt(string value, string[]? patterns)
    {
        if (patterns is null || patterns.Length == 0) return false;
        foreach (var raw in patterns)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var pattern = raw.Trim();
            if (pattern.Length == 0) continue;
            if (WildcardMatch(value, pattern)) return true;
        }
        return false;
    }

    private static bool WildcardMatch(string text, string pattern)
    {
        if (string.Equals(text, pattern, StringComparison.OrdinalIgnoreCase)) return true;
        // 简单通配：把 * / ? 转成正则，输入来自配置（可信），仍转义其余元字符
        var regex = new string(pattern.SelectMany(c => c switch
        {
            '*' => ".*".ToCharArray(),
            '?' => ".".ToCharArray(),
            _ => System.Text.RegularExpressions.Regex.Escape(c.ToString()).ToCharArray()
        }).ToArray());
        try
        {
            return System.Text.RegularExpressions.Regex.IsMatch(
                text, "^" + regex + "$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(50));
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return false; }
    }

    private static bool IsTextContentType(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType)) return false;
        var mediaType = contentType.Split(';')[0].Trim();
        return mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/xml", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>读取请求体前 N 字节用于检测，并复位 position 供下游继续读取；失败返回 null 放行。</summary>
    private static async Task<string?> ReadBodyAsync(HttpRequest request, int maxBytes)
    {
        if (maxBytes <= 0) return null;
        var limit = Math.Min(maxBytes, 65536);
        try
        {
            request.EnableBuffering();
            var buffer = new byte[limit];
            var read = 0;
            while (read < limit)
            {
                var n = await request.Body.ReadAsync(buffer, read, limit - read);
                if (n == 0) break;
                read += n;
            }
            request.Body.Position = 0;
            return read == 0 ? null : System.Text.Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch
        {
            try { request.Body.Position = 0; } catch { /* 复位失败也只能放行 */ }
            return null;
        }
    }
}
