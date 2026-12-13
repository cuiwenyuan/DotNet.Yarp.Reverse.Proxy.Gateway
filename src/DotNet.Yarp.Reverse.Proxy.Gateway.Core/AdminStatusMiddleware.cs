using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// 轻量管理端点中间件（对应 nginx plus 的 API / GoReverseProxy 的管理端点）。
/// - GET  /admin/status：运行状态 JSON 摘要（版本、启动时间、运行时长、内存、指标快照、最近重载时间）；
/// - POST /admin/reload：仅限 localhost 调用，热重载可热载的治理配置（RateLimit / IpFilter）。
/// 挂载在最外层（Metrics 之后），绕过治理与限流。纯 BCL 实现。
/// </summary>
public class AdminStatusMiddleware
{
    /// <summary>
    /// Program.cs 在 UseForwardedHeaders 之前保存的原始连接 IP。
    /// localhost 判定必须读它，不能读被 X-Forwarded-For 改写过的 RemoteIpAddress，
    /// 否则远端客户端可伪造 XFF 绕过 /admin/reload 的回环限制。
    /// </summary>
    public const string OriginalRemoteIpItemsKey = "__GatewayOriginalRemoteIp";

    private static readonly DateTime StartedAtUtc = DateTime.UtcNow;
    private static readonly string AssemblyVersion =
        Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";

    private readonly RequestDelegate _next;
    private readonly AdminOptions _options;
    private readonly GatewayMetrics _metrics;
    private readonly GatewayConfigReloader? _reloader;
    private readonly GatewayHotReload? _hotReload;
    private readonly ConcurrencyLimitState? _concurrencyState;
    private readonly CircuitBreakerRegistry? _circuitRegistry;
    private readonly WafOptions _wafOptions;
    private readonly WafState? _wafState;

    public AdminStatusMiddleware(
        RequestDelegate next,
        AdminOptions options,
        GatewayMetrics metrics,
        WafOptions? wafOptions = null,
        WafState? wafState = null,
        GatewayConfigReloader? reloader = null,
        GatewayHotReload? hotReload = null,
        ConcurrencyLimitState? concurrencyState = null,
        CircuitBreakerRegistry? circuitRegistry = null)
    {
        _next = next;
        _options = options;
        _metrics = metrics;
        _wafOptions = wafOptions ?? new WafOptions();
        _wafState = wafState;
        _reloader = reloader;
        _hotReload = hotReload;
        _concurrencyState = concurrencyState;
        _circuitRegistry = circuitRegistry;
    }

    public async Task Invoke(HttpContext context)
    {
        if (!_options.Enabled)
        {
            await _next(context);
            return;
        }

        // POST /admin/reload：配置热重载（需 ReloadEnabled 开启，且仅 localhost）
        if (_options.ReloadEnabled
            && HttpMethods.IsPost(context.Request.Method)
            && context.Request.Path.Equals(_options.ReloadPath, StringComparison.OrdinalIgnoreCase))
        {
            await HandleReloadAsync(context);
            return;
        }

        // 配置审计三端点：均要求 ConfigAudit 启用 + ConfigAuditEndpointsEnabled + localhost。
        // 快照正文与审计 diff 可能含上游地址/路径，禁止远端读取。
        if (_options.ConfigAuditEndpointsEnabled && _hotReload is not null)
        {
            if (HttpMethods.IsPost(context.Request.Method)
                && context.Request.Path.Equals(_options.RollbackPath, StringComparison.OrdinalIgnoreCase))
            {
                await HandleRollbackAsync(context);
                return;
            }

            if (HttpMethods.IsGet(context.Request.Method)
                && context.Request.Path.Equals(_options.SnapshotsPath, StringComparison.OrdinalIgnoreCase))
            {
                await HandleSnapshotsAsync(context);
                return;
            }

            if (HttpMethods.IsGet(context.Request.Method)
                && context.Request.Path.Equals(_options.AuditPath, StringComparison.OrdinalIgnoreCase))
            {
                await HandleAuditAsync(context);
                return;
            }
        }

        // GET /admin/status：运行状态摘要
        if (HttpMethods.IsGet(context.Request.Method)
            && context.Request.Path.Equals(_options.Path, StringComparison.OrdinalIgnoreCase))
        {
            await HandleStatusAsync(context);
            return;
        }

        // GET /admin：只读状态页（人看得懂的 HTML，浏览器自行轮询上面的 status 端点）。
        // 页面里没有任何数据，脱敏完全交给 status 端点，因此不会比 API 泄露更多信息。
        if (_options.DashboardEnabled
            && HttpMethods.IsGet(context.Request.Method)
            && context.Request.Path.Equals(_options.DashboardPath, StringComparison.OrdinalIgnoreCase))
        {
            await HandleDashboardAsync(context);
            return;
        }

        await _next(context);
    }

    private async Task HandleStatusAsync(HttpContext context)
    {
        var snapshot = _metrics.GetSnapshot();
        var governance = _metrics.GetGovernanceSnapshot();
        // 远端请求只看摘要：错误详情可能包含后端地址，分桶名可能暴露内部路径。
        var isLocal = IsLocalRequest(context);
        var payload = new
        {
            app = "DotNet.Yarp.Reverse.Proxy.Gateway",
            version = AssemblyVersion,
            startedAt = StartedAtUtc.ToString("o"),
            uptimeSeconds = (long)(DateTime.UtcNow - StartedAtUtc).TotalSeconds,
            workingSetMB = Math.Round(Environment.WorkingSet / 1024d / 1024d, 1),
            managedMemoryMB = Math.Round(GC.GetTotalMemory(false) / 1024d / 1024d, 1),
            lastConfigReloadAt = _reloader?.LastReloadAtUtc?.ToString("o"),
            hotReload = _hotReload is null ? null : new
            {
                enabled = true,
                reloadCount = _hotReload.ReloadCount,
                lastReloadAt = _hotReload.LastReloadAtUtc?.ToString("o"),
                lastAttemptAt = _hotReload.LastAttemptAtUtc?.ToString("o"),
                lastError = isLocal ? _hotReload.LastError : null
            },
            metrics = new
            {
                totalRequests = snapshot.TotalRequests,
                inFlight = snapshot.InFlight,
                totalDurationMs = snapshot.TotalDurationMs,
                maxDurationMs = snapshot.MaxDurationMs,
                statusCodes = snapshot.StatusCodes
            },
            concurrency = _concurrencyState is null ? null : new
            {
                enabled = _concurrencyState.Options.Enabled,
                maxConcurrent = _concurrencyState.Options.MaxConcurrent,
                inFlight = _concurrencyState.InFlight,
                peakInFlight = _concurrencyState.PeakInFlight,
                rejected = _concurrencyState.Rejected
            },
            governance = new
            {
                rateLimit = new
                {
                    allowed = governance.RateLimitAllowed,
                    rejected = governance.RateLimitRejected,
                    delayed = governance.RateLimitDelayed
                },
                concurrency = new
                {
                    acquired = governance.ConcurrencyAcquired,
                    rejected = governance.ConcurrencyRejected,
                    waitMs = governance.ConcurrencyWaitMsTotal,
                    waitTimeouts = governance.ConcurrencyWaitTimeouts
                },
                circuitBreaker = new
                {
                    rejected = governance.CircuitRejected,
                    failures = governance.CircuitFailures,
                    successes = governance.CircuitSuccesses,
                    states = isLocal ? _circuitRegistry?.Snapshot() : null
                },
                cache = new
                {
                    hits = governance.CacheHits,
                    misses = governance.CacheMisses,
                    stored = governance.CacheStores,
                    bypassed = governance.CacheBypassed
                },
                retry = new
                {
                    requests = governance.RetryRequests,
                    attempts = governance.RetryAttempts,
                    exhausted = governance.RetryExhausted,
                    failures = governance.RetryFailures
                },
                waf = new
                {
                    enabled = _wafOptions.Enabled,
                    mode = _wafOptions.Mode,
                    detected = _metrics.WafDetectedTotal,
                    blocked = _metrics.WafBlockedTotal,
                    blockedIps = _wafState?.BlockedIpCount ?? 0,
                    globallyEscalated = _wafState?.IsGloballyEscalated ?? false
                }
            }
        };

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(JsonSerializer.Serialize(payload, JsonOptions));
    }

    private async Task HandleDashboardAsync(HttpContext context)
    {
        // 内联 CSS/JS 的页面必须显式放宽 CSP，否则若宿主/前置加了默认策略会被拦成空白页。
        // 只放行自身脚本与样式，不引任何外部资源；页面本身不含数据，最小权限即可。
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'self'";
        var html = AdminDashboard.RenderPage(_options.Path, _options.ReloadPath);
        await context.Response.WriteAsync(html);
    }

    private async Task HandleSnapshotsAsync(HttpContext context)
    {
        if (!IsLocalRequest(context))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync("Access denied: only localhost allowed.");
            return;
        }

        var payload = new
        {
            success = true,
            enabled = _hotReload!.Snapshots.Enabled,
            directory = _hotReload.Snapshots.Directory,
            count = _hotReload.Snapshots.ListSnapshots().Count,
            snapshots = _hotReload.Snapshots.ListSnapshots()
        };
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(JsonSerializer.Serialize(payload, JsonOptions));
    }

    private async Task HandleAuditAsync(HttpContext context)
    {
        if (!IsLocalRequest(context))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync("Access denied: only localhost allowed.");
            return;
        }

        var take = 50;
        if (int.TryParse(context.Request.Query["take"], out var parsed) && parsed > 0) take = Math.Min(parsed, 200);
        var payload = new
        {
            success = true,
            entries = _hotReload!.Snapshots.ReadAudit(take)
        };
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(JsonSerializer.Serialize(payload, JsonOptions));
    }

    private async Task HandleRollbackAsync(HttpContext context)
    {
        if (!IsLocalRequest(context))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync("Access denied: only localhost allowed.");
            return;
        }

        string? id = null;
        try
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync();
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("id", out var idProp))
                {
                    id = idProp.GetString();
                }
            }
        }
        catch (JsonException)
        {
            id = null;
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{\"success\":false,\"message\":\"missing snapshot id\"}");
            return;
        }

        var actor = context.Connection.RemoteIpAddress?.ToString() ?? "localhost";
        var ok = _hotReload!.Rollback(id!, actor, out var error);
        var payload = new
        {
            success = ok,
            id,
            timestamp = DateTimeOffset.UtcNow,
            message = ok ? "OK" : error
        };
        context.Response.StatusCode = ok ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(JsonSerializer.Serialize(payload, JsonOptions));
    }

    private async Task HandleReloadAsync(HttpContext context)
    {
        // 仅允许真正的本机回环地址（127.0.0.1 / ::1）触发重载，防止 XFF 伪造绕过。
        if (!IsLocalRequest(context))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync("Access denied: only localhost allowed.");
            return;
        }

        if (_reloader is null)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("{\"success\":false,\"message\":\"Reloader not registered\"}");
            return;
        }

        var ok = _reloader.Reload(out var error);
        var result = new
        {
            success = ok,
            timestamp = DateTimeOffset.UtcNow,
            message = ok ? "OK" : error,
            viaHotReload = _hotReload != null,
            reloaded = _hotReload != null
                ? new[] { "All Gateway sections (validated + in-place mapped)" }
                : new[] { "RateLimit", "IpFilter" }
        };

        context.Response.StatusCode = ok ? StatusCodes.Status200OK : StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(JsonSerializer.Serialize(result, JsonOptions));
    }

    /// <summary>
    /// 回环判定优先使用 UseForwardedHeaders 之前保存的原始连接 IP；
    /// 没有该项时（例如单测直接构造 HttpContext）退回 Connection.RemoteIpAddress。
    /// </summary>
    private static bool IsLocalRequest(HttpContext context)
    {
        IPAddress? ip = null;
        if (context.Items.TryGetValue(OriginalRemoteIpItemsKey, out var saved) && saved is IPAddress savedIp)
        {
            ip = savedIp;
        }
        ip ??= context.Connection.RemoteIpAddress;
        return ip is not null && IPAddress.IsLoopback(ip);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}
