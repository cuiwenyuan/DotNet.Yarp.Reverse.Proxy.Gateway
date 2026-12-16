using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// 链路 ID 访问器：让拿不到 HttpContext 的静态组件（如 GatewayLogger/XTrace）也能读取当前请求的 ID。
/// 用 AsyncLocal 存储，随 async 调用链在请求作用域内自动流动，天然线程隔离、无需锁。
/// 与 HttpContext.Items 双写：中间件持有 context 时优先读 Items，静态组件读 AsyncLocal。
/// </summary>
public static class CorrelationContext
{
    private static readonly AsyncLocal<string?> Current = new();

    /// <summary>HttpContext.Items 中存放链路 ID 的键。</summary>
    public const string ItemsKey = "__GatewayCorrelationId";

    /// <summary>当前 async 上下文的链路 ID；非请求上下文（如启动日志）为 null。</summary>
    public static string? RequestId => Current.Value;

    internal static void Set(string? id) => Current.Value = id;

    /// <summary>从 HttpContext 取链路 ID（供持有 context 的中间件使用）。</summary>
    public static string? FromHttpContext(HttpContext context)
    {
        return context.Items.TryGetValue(ItemsKey, out var value) ? value as string : null;
    }
}

/// <summary>
/// 请求链路 ID 中间件（对应 X-Request-ID / Correlation-Id 行业惯例）：
///   - 每个请求生成或透传一个 ID，写入 HttpContext.Items 与 AsyncLocal；
///   - 回写响应头，客户端可据此追踪；
///   - ProxyLogging / NginxAccessLog / XTrace 读取该 ID 并附带在日志行上，把一次请求的日志串起来。
///
/// 应挂载在管线最外层（ForwardedHeaders 之后、其他日志/治理之前），确保所有下游组件都能读到。
/// 纯 BCL 实现（Guid + AsyncLocal + HttpContext.Items），零第三方 NuGet。
/// </summary>
public class CorrelationIdMiddleware
{
    private readonly RequestDelegate _next;
    private readonly CorrelationIdOptions _options;
    private readonly string _headerName;

    // 每线程独立序号（线程内自增，无 Interlocked、无跨核缓存行争用）+ 进程内唯一线程编号。
    // 二者拼成 128 位后分别过 SplitMix64 双射，保证同进程内不重复；仍是 32 位十六进制（与旧版 N 格式同形）。
    [ThreadStatic] private static Int32 t_workerId;
    [ThreadStatic] private static UInt64 t_sequence;
    private static Int32 _nextWorkerId;
    private static readonly UInt64 ProcessSeed = (UInt64)Random.Shared.NextInt64();
    private const String HexDigits = "0123456789abcdef";

    public CorrelationIdMiddleware(RequestDelegate next, CorrelationIdOptions options)
    {
        _next = next;
        _options = options;
        _headerName = string.IsNullOrWhiteSpace(options.HeaderName) ? "X-Request-ID" : options.HeaderName;
    }

    public Task Invoke(HttpContext context)
    {
        if (!_options.Enabled)
        {
            return _next(context);
        }

        return InvokeEnabledAsync(context);
    }

    private async Task InvokeEnabledAsync(HttpContext context)
    {
        try
        {
            // 初始化全部放进 try：若写响应头抛异常，finally 仍能清理 AsyncLocal，
            // 避免后续代码误用上一个请求的链路 ID。
            var requestId = ResolveRequestId(context);
            context.Items[CorrelationContext.ItemsKey] = requestId;
            CorrelationContext.Set(requestId);

            if (_options.EchoResponseHeader && !context.Response.HasStarted)
                context.Response.Headers[_headerName] = requestId;

            await _next(context);
        }
        finally
        {
            // 请求结束清理 AsyncLocal，避免在非请求上下文（如后台任务）中残留上一个请求的 ID。
            CorrelationContext.Set(null);
        }
    }

    /// <summary>确定本请求的链路 ID：优先透传合法的入站 ID，否则生成新 ID。</summary>
    private string ResolveRequestId(HttpContext context)
    {
        if (_options.TrustIncoming
            && context.Request.Headers.TryGetValue(_headerName, out var incoming))
        {
            var candidate = incoming.ToString();
            if (IsValidId(candidate)) return candidate;
        }
        return NewRequestId();
    }

    /// <summary>
    /// 生成 32 位十六进制链路 ID（堆分配只剩最终 string）。
    /// 每线程一个唯一 workerId，线程内序号自增，二者做双射混合后不重复；
    /// 不用于鉴权，只用于日志串联/排障，因此不追求密码学随机性。
    /// </summary>
    private static string NewRequestId()
    {
        var workerId = t_workerId;
        if (workerId == 0) workerId = t_workerId = Interlocked.Increment(ref _nextWorkerId);
        var sequence = ++t_sequence;
        var high = Mix((((UInt64)(UInt32)workerId << 32) | (sequence >> 32)) ^ ProcessSeed);
        var low = Mix(sequence ^ (ProcessSeed * 0x9E3779B97F4A7C15UL));

        Span<char> chars = stackalloc char[32];
        WriteHex(chars[..16], high);
        WriteHex(chars[16..], low);
        return new string(chars);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteHex(Span<char> destination, UInt64 value)
    {
        for (var i = 15; i >= 0; i--)
        {
            destination[i] = HexDigits[(Int32)(value & 0xF)];
            value >>= 4;
        }
    }

    private static ulong Mix(ulong z)
    {
        z += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>
    /// 入站 ID 合法性校验（防日志注入）：非空、长度 ≤ 128、不含控制字符或空白。
    /// 超长或含控制字符的 ID 一律拒绝并重新生成。
    /// </summary>
    private static bool IsValidId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128) return false;
        foreach (var c in id)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c)) return false;
        }
        return true;
    }
}
