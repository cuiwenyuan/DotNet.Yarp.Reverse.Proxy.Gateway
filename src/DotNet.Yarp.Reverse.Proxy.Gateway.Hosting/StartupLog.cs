using DotNet.Yarp.Reverse.Proxy.Gateway.Core;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Hosting;

/// <summary>
/// 启动期诊断输出。
///
/// 日志管道统一（<see cref="GatewayLogging"/>）之前，这里必须"同时写 NewLife 与控制台"：
/// 服务模式没有控制台只能翻文件，而前台直跑时日志系统可能还没初始化、控制台是唯一出口。
/// 统一之后两个出口其实都归 ILoggerFactory 管了，再双写就变成每行启动诊断打印两遍。
///
/// 于是改成两段式：
///   · 管道未就绪（Build 期间，如证书解析）—— 先缓冲并在控制台显示；
///   · <see cref="FlushPending"/> 之后 —— 只写日志管道，由 provider 决定去控制台还是文件。
/// 缓冲的意义：服务模式下 Build 期间的诊断（TLS 端点、证书回退）不会因为"没有控制台"而彻底丢失。
/// </summary>
public static class StartupLog
{
    private const Int32 MaxPending = 200;

    private static readonly List<String> _pending = new();
    private static Boolean _attached;

    /// <summary>
    /// 输出被重定向时把控制台编码切成 UTF-8。
    ///
    /// Windows 控制台默认代码页是 936（GBK），重定向到文件/管道后，
    /// grep、CI 日志、编辑器按 UTF-8 解码就会看到乱码——而这恰好是运维复制启动日志去搜索的场景。
    /// 只在重定向时切换：交互式控制台保持系统代码页，避免老式控制台字体显示异常。
    /// </summary>
    public static void EnsureUtf8WhenRedirected()
    {
        try
        {
            if (Console.IsOutputRedirected) Console.OutputEncoding = System.Text.Encoding.UTF8;
        }
        catch
        {
            // 某些宿主（无控制台的服务环境）不允许改编码：忽略，诊断输出不受影响。
        }
    }

    /// <summary>写一条启动诊断。管道就绪后入日志；被日志级别过滤掉时补写控制台。</summary>
    public static void Write(String message)
    {
        if (!_attached)
        {
            lock (_pending)
            {
                // 极端情况下（管道一直没接上，例如 --test-config）不能让缓冲无限增长。
                if (_pending.Count < MaxPending) _pending.Add(message);
            }
            WriteConsole(message);
            return;
        }

        GatewayLogger.Info(message);

        // 级别调到 Warning 之后（生产推荐值），启动诊断会被日志系统整体过滤掉——
        // 而"证书回退到 pfx""排空窗口 30 秒"这些恰是出问题时最需要看的东西。
        // 所以只有在管道不输出 Info 时，才补一次控制台；否则控制台 provider 已经打过了，补写就是重复。
        if (!InfoWillBeWritten()) WriteConsole(message);
    }

    /// <summary>日志管道当前是否会输出 Info（与 ProxyLogging 的短路判定同源）。</summary>
    private static Boolean InfoWillBeWritten()
    {
        var log = NewLife.Log.XTrace.Log;
        return log is not null && log.Enable && log.Level <= NewLife.Log.LogLevel.Info;
    }

    /// <summary>管道接通后调用：把缓冲的启动诊断补写进日志，之后不再双写。</summary>
    public static void FlushPending()
    {
        _attached = true;

        String[] items;
        lock (_pending)
        {
            items = _pending.ToArray();
            _pending.Clear();
        }

        foreach (var item in items) GatewayLogger.Info(item);
    }

    private static void WriteConsole(String message)
    {
        try
        {
            Console.WriteLine(message);
        }
        catch
        {
            // 无控制台或输出被重定向关闭：诊断输出失败绝不能影响启动。
        }
    }
}
