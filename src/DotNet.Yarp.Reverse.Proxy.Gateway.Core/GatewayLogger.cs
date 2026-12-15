using NewLife.Log;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// 日志封装：仅依赖 NewLife.Core 的 XTrace，满足"只允许 NewLife.Core"的约束。
/// 若后续要切换日志后端，只需改这里，不动业务中间件。
/// 请求上下文内自动附带链路 ID（见 CorrelationContext），把同一次请求的日志串起来。
///
/// 与其他日志的关系：<c>XTrace.Log</c> 在宿主启动时被替换为
/// <see cref="Logging.XTraceLoggerAdapter"/>，于是这里写出的每一行都会流进
/// Microsoft.Extensions.Logging 的管道（Console + 文件等 provider）。
/// 因此**级别只看 <c>Config/Core.config</c> 的 <c>LogLevel</c>**（NewLife 原生行为），
/// appsettings.json 里的 <c>Logging:LogLevel</c> 不会反向覆盖它。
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

    public static void Warn(string message) => WriteWithLevel(LogLevel.Warn, Tag() + "WARN " + message);

    public static void Error(string message, Exception? ex = null)
    {
        // 旧实现带异常时走 WriteException(ex)，把 message 与 [req=] 标签整段丢掉；
        // 现在用选择符 "{0}" 包住整段文本，保留 message、链路标签与完整异常（含堆栈/内部异常），
        // 同时明确落在 Error 级别，而不是被 WriteLine 当成 Info。
        var text = ex is null
            ? Tag() + "ERROR " + message
            : Tag() + "ERROR " + message + Environment.NewLine + ex;
        WriteWithLevel(LogLevel.Error, text);
    }

    private static void WriteWithLevel(LogLevel level, string text)
    {
        var log = XTrace.Log;
        if (log is null)
        {
            // 尚未初始化日志系统时退回静态入口（其内部会触发 InitLog）。
            XTrace.WriteLine(text);
            return;
        }
        log.Write(level, "{0}", text);
    }
}
