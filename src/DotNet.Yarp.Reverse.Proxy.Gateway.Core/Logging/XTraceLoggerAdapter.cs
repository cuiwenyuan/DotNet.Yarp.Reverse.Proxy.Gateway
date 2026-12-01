using Microsoft.Extensions.Logging;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core.Logging;

/// <summary>
/// NewLife <c>ILog</c> → Microsoft.Extensions.Logging 的桥接适配器。
///
/// 存在的理由：本项目被约束为「只用 YARP + NewLife.Core」，于是进程里天然有两套日志体系：
///   · 框架侧（YARP / Kestrel / Hosting）只认 <c>ILogger&lt;T&gt;</c>，读 <c>Logging:LogLevel:*</c>；
///   · 网关自有中间件走 NewLife 的 <c>XTrace</c>，读 <c>Setting.LogLevel</c>（Config/Core.config）。
/// 两套互不相识，表现为「appsettings 里写 Warning 而网关日志照旧 Info 全量输出」。
///
/// 做法：把 <c>XTrace.Log</c> 换成这个适配器，NewLife 写出的日志直接进入
/// <c>ILoggerFactory</c> —— 从此只有一条管道、一批 provider、一套级别语义。
///
/// 级别语义（关键）：本类继承 <see cref="NewLife.Log.Logger"/>，而 <c>Logger.Level</c> 的默认值
/// 就是 <c>Setting.Current.LogLevel</c>，即 <c>Config/Core.config</c> 里的 <c>LogLevel</c>。
/// 因此**级别仍由 NewLife 原生配置决定**，不需要也不应该在启动时从 appsettings 反向覆盖。
/// 宿主侧只需把同一个级别登记成 <c>Gateway</c> 这个 category 的放行门槛，
/// 避免框架默认的 <c>Logging:LogLevel:Default</c> 把已经过闸的日志二次丢弃。
/// </summary>
public sealed class XTraceLoggerAdapter : NewLife.Log.Logger
{
    /// <summary>网关自有日志统一使用的 category 名。框架日志则是 <c>Yarp.ReverseProxy.*</c> / <c>Microsoft.AspNetCore.*</c>。</summary>
    public const String DefaultCategory = "Gateway";

    private readonly ILoggerFactory _factory;
    private readonly String _category;
    private ILogger? _logger;

    /// <param name="factory">目标日志工厂（由宿主在 Build 之后注入）。</param>
    /// <param name="category">category 名称，省略时用 <see cref="DefaultCategory"/>。</param>
    public XTraceLoggerAdapter(ILoggerFactory factory, String? category = null)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _category = String.IsNullOrWhiteSpace(category) ? DefaultCategory : category!;
    }

    /// <summary>日志 category。用于 <c>Logging:LogLevel:Gateway</c> 一类的按类过滤。</summary>
    public String Category => _category;

    // ILoggerFactory.CreateLogger 本身有缓存，这里再缓存一层，省掉每行日志一次字典查找。
    private ILogger Inner => _logger ??= _factory.CreateLogger(_category);

    /// <summary>由 <see cref="NewLife.Log.Logger.Write"/> 在通过 <c>Enable</c> + <c>Level</c> 闸门后调用。</summary>
    protected override void OnWrite(NewLife.Log.LogLevel level, String format, Object?[] args)
    {
        var msLevel = ToMicrosoft(level);
        if (msLevel == MsLogLevel.None) return;

        var logger = Inner;
        // 双重闸门：NewLife 的 Level 决定"要不要拼串"，provider 级过滤（IsEnabled）决定"有没有人收"。
        if (!logger.IsEnabled(msLevel)) return;

        try
        {
            // 单个异常参数：交异常对象给日志管道，保留堆栈（默认会被格式化成一句话，堆栈就没了）。
            if (args is { Length: 1 } && args[0] is Exception ex)
            {
                logger.Log(msLevel, ex, ex.Message);
                return;
            }

            // 已格式化好的整行当 state 直传，不再走 String.Format：
            // 请求体里的 JSON 花括号不会被当成占位符，也不会多一次解析。
            var message = args is { Length: > 0 } ? Format(format, args) : format;
            if (String.IsNullOrEmpty(message)) return;

            logger.Log(msLevel, default(EventId), message, null, static (state, _) => state);
        }
        catch
        {
            // 日志永远不能让业务请求失败：宿主已释放、provider 写盘 IO 异常等一律吞掉。
        }
    }

    /// <summary>NewLife 级别 → .NET 级别。</summary>
    public static MsLogLevel ToMicrosoft(NewLife.Log.LogLevel level) => level switch
    {
        NewLife.Log.LogLevel.All => MsLogLevel.Trace,
        NewLife.Log.LogLevel.Debug => MsLogLevel.Debug,
        NewLife.Log.LogLevel.Info => MsLogLevel.Information,
        NewLife.Log.LogLevel.Warn => MsLogLevel.Warning,
        NewLife.Log.LogLevel.Error => MsLogLevel.Error,
        NewLife.Log.LogLevel.Fatal => MsLogLevel.Critical,
        _ => MsLogLevel.None,
    };

    /// <summary>.NET 级别 → NewLife 级别。</summary>
    public static NewLife.Log.LogLevel FromMicrosoft(MsLogLevel level) => level switch
    {
        MsLogLevel.Trace => NewLife.Log.LogLevel.All,
        MsLogLevel.Debug => NewLife.Log.LogLevel.Debug,
        MsLogLevel.Information => NewLife.Log.LogLevel.Info,
        MsLogLevel.Warning => NewLife.Log.LogLevel.Warn,
        MsLogLevel.Error => NewLife.Log.LogLevel.Error,
        MsLogLevel.Critical => NewLife.Log.LogLevel.Fatal,
        _ => NewLife.Log.LogLevel.Off,
    };
}
