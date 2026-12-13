using DotNet.Yarp.Reverse.Proxy.Gateway.Core.Logging;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NewLife;
using NewLife.Log;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Hosting;

/// <summary>
/// 两个宿主共用的日志接线：把 NewLife 的 XTrace 统一到 ILoggerFactory 管道里。
///
/// 统一之后的分工（这也是排查日志问题时唯一需要记住的表）：
///   级别    —— 只看 <c>Config/Core.config</c> 的 <c>LogLevel</c>（NewLife 原生，方案：Core.config 优先）；
///   过滤    —— 网关自有日志落在 <c>Gateway</c> 这个 category，宿主把同一级别登记成它的放行门槛；
///   落地    —— provider 决定（控制台 / 文件 / IIS 的 stdout）。
/// 刻意**不**从 <c>Logging:LogLevel:Default</c> 反向覆盖 NewLife 的级别：
/// 同一个级别有两个可配处才是真正的坑，所以级别只有一个来源。
/// </summary>
public static class GatewayLogging
{
    /// <summary>构建阶段：登记 category 过滤规则与文件 provider。</summary>
    public static GatewayLogSetup Configure(WebApplicationBuilder builder)
    {
        // 方案「Core.config 优先」：级别来源就是 NewLife 自己的配置对象，
        // 不读 appsettings 的 Logging 节，也不去改写 Setting.Current —— 用户改文件即生效。
        var setting = Setting.Current;
        var level = setting.LogLevel;

        // NewLife 的默认配置文件就是 <程序目录>/Config/Core.config（XmlConfigProvider），
        // 首次访问时自动生成；IsNew 表示"没读到文件、用的是代码默认值"。
        var source = setting.IsNew
            ? "内置默认值（Config/Core.config 不存在）"
            : "Config/Core.config";

        // 关键：框架默认的 Logging:LogLevel:Default（模板里是 Information，生产常改 Warning）
        // 会把已经通过 NewLife 闸门的日志**二次**丢掉。显式给 Gateway 这个 category
        // 登记一条更具体的规则，其放行级别与 Core.config 对齐，两边才不会互相打脸。
        builder.Logging.AddFilter(XTraceLoggerAdapter.DefaultCategory, XTraceLoggerAdapter.ToMicrosoft(level));

        // 文件落盘：服务/IIS 场景没有 stdout，缺了它就是"统一日志"却把日志统一没了。
        var fileEnabled = builder.Configuration.GetValue("Logging:File:Enabled", true);
        if (fileEnabled) builder.Logging.AddProvider(NewLifeFileLoggerProvider.FromSettings());

        // Windows 事件日志（可选，默认关闭）：Warning+ 写进事件查看器 Application 日志。
        // 非 Windows / 未启用时工厂返回 null，不挂载、零副作用。
        var eventLog = WindowsEventLogLoggerProvider.FromConfiguration(builder.Configuration);
        var eventLogEnabled = eventLog is not null;
        if (eventLog is not null) builder.Logging.AddProvider(eventLog);

        return new GatewayLogSetup
        {
            Level = level,
            Source = source,
            FileEnabled = fileEnabled,
            FilePath = fileEnabled ? setting.LogPath : null,
            EventLogEnabled = eventLogEnabled,
        };
    }

    /// <summary>Build 之后：把 XTrace 的出口换成 ILoggerFactory。必须早于任何一次写日志。</summary>
    public static void Attach(WebApplication app, GatewayLogSetup setup)
    {
        XTrace.Log = new XTraceLoggerAdapter(
            app.Services.GetRequiredService<ILoggerFactory>(),
            XTraceLoggerAdapter.DefaultCategory);

        // 先把 Build 期间缓冲的诊断补进管道，再输出本行——顺序反了会看到"日志管道"出现在
        // 它自己之前那些消息的前面，读起来像时间倒流。
        StartupLog.FlushPending();

        StartupLog.Write($"日志管道：NewLife XTrace -> ILoggerFactory（category={XTraceLoggerAdapter.DefaultCategory}），"
            + $"级别 {setup.Level} 来自 {setup.Source}；"
            + (setup.FileEnabled ? $"文件输出 {setup.FilePath}" : "文件输出已关闭")
            + $"；事件日志 {(setup.EventLogEnabled ? "已启用" : "已关闭")}");
    }
}

/// <summary>日志接线的结果，供启动诊断输出。</summary>
public sealed class GatewayLogSetup
{
    /// <summary>当前生效的 NewLife 级别。</summary>
    public NewLife.Log.LogLevel Level { get; init; }

    /// <summary>级别来源描述（配置文件名 / 内置默认值）。</summary>
    public String Source { get; init; } = String.Empty;

    /// <summary>是否挂了文件 provider。</summary>
    public Boolean FileEnabled { get; init; }

    /// <summary>文件日志目录。</summary>
    public String? FilePath { get; init; }

    /// <summary>是否挂了 Windows 事件日志 provider（Warning+）。</summary>
    public Boolean EventLogEnabled { get; init; }
}
