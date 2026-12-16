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
            if (_strikes.Count >= MaxBlockBuckets)
            {
                // 先回收过期桶（修复前打满 10000 后永不回收，新 IP 自动封禁静默失效直到热重载）。
                EvictExpired(now, windowMs);
                if (_strikes.Count >= MaxBlockBuckets) EvictOldest(ip, now);
            }
            if (_strikes.Count >= MaxBlockBuckets) return escalate; // 仍满则只靠全局升级兜底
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

    private void EvictExpired(long now, long windowMs)
    {
        foreach (var kv in _strikes)
        {
            var bucket = kv.Value;
            bool expired;
            lock (bucket)
            {
                expired = bucket.BlockedUntilMs <= now && now - bucket.WindowStartMs > windowMs;
            }
            if (expired) _strikes.TryRemove(kv.Key, out _);
        }
    }

    private void EvictOldest(IPAddress except, long now)
    {
        IPAddress? oldestKey = null;
        long oldestStart = long.MaxValue;
        foreach (var kv in _strikes)
        {
            if (kv.Key.Equals(except)) continue;
            var bucket = kv.Value;
            long start;
            lock (bucket) { start = bucket.WindowStartMs; }
            if (start < oldestStart)
            {
                oldestStart = start;
                oldestKey = kv.Key;
            }
        }
        if (oldestKey is not null) _strikes.TryRemove(oldestKey, out _);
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
    private static readonly char[] WildcardChars = { '*', '?' };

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

    // 关闭/豁免/不扫请求体时全部同步判断后直接返回下游 Task，不创建 async 状态机；
    // 只有确实需要读取请求体（ScanBody）或写拦截响应时才异步。
    public Task Invoke(HttpContext context)
    {
        var options = _options;
        if (!options.Enabled || options.Mode <= 0)
        {
            return _next(context);
        }

        // 自动封禁期内：所有请求直接拒绝（不只命中攻击特征的）
        var ip = context.Connection.RemoteIpAddress;
        if (options.Mode == 3 && _state.IsBlocked(ip))
        {
            _metrics?.RecordWafBlocked();
            context.Response.StatusCode = NormalizeStatus(options.StatusCode);
            return context.Response.WriteAsync(options.BlockContent);
        }

        var path = context.Request.Path.Value ?? string.Empty;
        var ua = context.Request.Headers.UserAgent.ToString();

        // 豁免判断（路径 / UA 通配符），放在检测前，零检测成本
        if (IsExemptPath(path, options.ExemptPaths) || IsExempt(ua, options.ExemptUserAgents))
        {
            return _next(context);
        }

        if (options.ScanBody && IsTextContentType(context.Request.ContentType))
        {
            return InvokeScanBodyAsync(context, options, ip, path, ua);
        }

        return DetectAndContinue(context, options, ip, path, ua, body: null);
    }

    private async Task InvokeScanBodyAsync(HttpContext context, WafOptions options, System.Net.IPAddress? ip, string path, string ua)
    {
        var body = await ReadBodyAsync(context.Request, options.MaxBodyBytes);
        await DetectAndContinue(context, options, ip, path, ua, body);
    }

    private Task DetectAndContinue(HttpContext context, WafOptions options, System.Net.IPAddress? ip, string path, string ua, string? body)
    {
        var url = path;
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
                return context.Response.WriteAsync(options.BlockContent);
            }
        }

        return _next(context);
    }

    private static int NormalizeStatus(int code)
        => code >= 400 && code <= 599 ? code : StatusCodes.Status403Forbidden;

    /// <summary>
    /// 路径豁免：通配符匹配；不含通配符的规则同时按路径前缀生效，
    /// 因此默认 "/admin" 会同时豁免 /admin、/admin/status、/admin/sub/x。
    /// 空规则不放行（避免配置失误全拦截）。
    /// </summary>
    private static bool IsExemptPath(string value, string[]? patterns)
    {
        if (patterns is null || patterns.Length == 0) return false;
        foreach (var raw in patterns)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var pattern = raw.Trim();
            if (pattern.Length == 0) continue;
            if (WildcardMatch(value, pattern)) return true;

            if (pattern.IndexOfAny(WildcardChars) < 0)
            {
                var len = pattern.Length;
                while (len > 1 && pattern[len - 1] == '/') len--;
                if (value.Length >= len
                    && string.Compare(value, 0, pattern, 0, len, StringComparison.OrdinalIgnoreCase) == 0
                    && (value.Length == len || value[len] == '/'))
                    return true;
            }
        }
        return false;
    }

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

    /// <summary>
    /// 通配符匹配：支持 * 与 ?，大小写不敏感。经典回溯算法，零分配、无正则开销；
    /// 修复前每个请求每命中一条豁免规则都要依次构造字符串、拼正则并解析，WAF 开启即明显放大开销。
    /// </summary>
    private static bool WildcardMatch(string text, string pattern)
    {
        int ti = 0, pi = 0, star = -1, mark = 0;
        while (ti < text.Length)
        {
            if (pi < pattern.Length && (pattern[pi] == '?'
                || char.ToUpperInvariant(pattern[pi]) == char.ToUpperInvariant(text[ti])))
            {
                ti++;
                pi++;
            }
            else if (pi < pattern.Length && pattern[pi] == '*')
            {
                star = pi++;
                mark = ti;
            }
            else if (star >= 0)
            {
                pi = star + 1;
                ti = ++mark;
            }
            else
            {
                return false;
            }
        }
        while (pi < pattern.Length && pattern[pi] == '*') pi++;
        return pi == pattern.Length;
    }

    private static bool IsTextContentType(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType)) return false;
        var semicolon = contentType.IndexOf(';');
        var mediaType = (semicolon >= 0 ? contentType.Substring(0, semicolon) : contentType).Trim();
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
