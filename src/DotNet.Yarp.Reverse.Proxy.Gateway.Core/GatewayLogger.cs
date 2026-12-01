using NewLife.Log;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// 日志封装：仅依赖 NewLife.Core 的 XLog（XTrace），满足"只允许 NewLife.Core"的约束。
/// 若后续要切换日志后端，只需改这里，不动业务中间件。
/// 请求上下文内自动附带链路 ID（见 CorrelationContext），把同一次请求的日志串起来。
/// </summary>
public static class GatewayLogger
{
    // 有链路 ID 时加 "[req=xxxx] " 前缀；非请求上下文（启动/后台）不加，保持原样。
    private static string Tag()
    {
        var id = CorrelationContext.RequestId;
        return string.IsNullOrEmpty(id) ? string.Empty : "[req=" + id + "] ";
    }

    public static void Info(string message) => XTrace.WriteLine(Tag() + message);

    public static void Warn(string message) => XTrace.WriteLine(Tag() + "WARN " + message);

    public static void Error(string message, Exception? ex = null)
    {
        if (ex is null)
            XTrace.WriteLine(Tag() + "ERROR " + message);
        else
            XTrace.WriteException(ex);
    }

    /// <summary>
    /// 把标准 <c>Logging:LogLevel:Default</c> 的级别同步到 NewLife 的 XTrace。
    ///
    /// 为什么必须显式同步：NewLife 的 <c>XTrace.Log</c> 是自带的日志体系，**不读**
    /// Microsoft.Extensions.Logging 的配置。历史上 appsettings.json 里把级别写成 Warning
    /// 对网关自己写的日志（ProxyLogging / NginxAccessLog 等）完全无效——日志照常按 Info 输出，
    /// 压测中表现为"每请求白白拼一整行字符串再写出去"，约占 15% 吞吐。
    /// 同步之后，"文档里写的日志级别"与"实际行为"才一致。
    /// </summary>
    /// <param name="level">.NET 的 LogLevel 名称（Trace/Debug/Information/Warning/Error/Critical/None），大小写不敏感。</param>
    /// <returns>实际生效的 NewLife 级别；无法识别时返回 null（保持原级别不变）。</returns>
    public static LogLevel? ApplyLevel(string? level)
    {
        var log = XTrace.Log;
        if (log is null || String.IsNullOrWhiteSpace(level)) return null;

        NewLife.Log.LogLevel target;
        switch (level.Trim().ToLowerInvariant())
        {
            case "trace":
            case "all":
                target = NewLife.Log.LogLevel.All; break;
            case "debug":
                target = NewLife.Log.LogLevel.Debug; break;
            case "information":
            case "info":
                target = NewLife.Log.LogLevel.Info; break;
            case "warning":
            case "warn":
                target = NewLife.Log.LogLevel.Warn; break;
            case "error":
                target = NewLife.Log.LogLevel.Error; break;
            case "critical":
            case "fatal":
                target = NewLife.Log.LogLevel.Fatal; break;
            case "none":
            case "off":
                target = NewLife.Log.LogLevel.Off; break;
            default:
                return null;
        }

        log.Level = target;
        return target;
    }
}
