using DotNet.Yarp.Reverse.Proxy.Gateway.Core;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Hosting;

/// <summary>
/// 启动期诊断输出：同时写 NewLife 日志（落盘、供事后追溯）与控制台（供当场排查）。
///
/// 为什么两路都写：Windows 服务以 SCM 拉起时没有控制台，运维只能翻日志文件；
/// 而前台直跑 / <c>-run</c> 排查 TLS 时，日志文件未必已经初始化，控制台反而是唯一可见的出口。
/// 实测：仅用 XTrace 时，直跑模式看不到任何启动诊断（日志系统尚未初始化），
/// 这恰好是证书出问题时最需要的那几行。
/// </summary>
public static class StartupLog
{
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

    public static void Write(String message)
    {
        GatewayLogger.Info(message);
        WriteConsole(message);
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
