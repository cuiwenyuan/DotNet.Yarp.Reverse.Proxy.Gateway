using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core.Logging;

/// <summary>
/// 把 Warning 及以上级别的日志写进 Windows 事件查看器（Application 日志）。
///
/// 为什么用 P/Invoke 而不是 <c>Microsoft.Extensions.Logging.EventLog</c>：
///   后者是独立 NuGet 包，会打破本项目"治理层零第三方包"的约束。advapi32 是 Windows
///   系统 DLL，DllImport 不引入任何包；在 net6/8/10 三个目标框架下都能编译。
///
/// 设计要点：
///   · 默认关闭（<c>Logging:EventLog:Enabled=false</c>）——写系统日志是有副作用的重操作，
///     不能默认给所有部署都开；需要的人显式打开并选 Source。
///   · 非 Windows 平台：RegisterEventSource 不存在，工厂直接返回 null，宿主不会挂载，
///     跨平台运行/测试无痛降级。
///   · 写事件永远不能让业务请求失败：所有 P/Invoke 包在 try/catch 里吞掉异常。
///   · 只收 Warning+：错误进事件查看器是运维习惯，Info/Debug 写进去只会冲掉真正的问题。
///   · 事件 ID 与类型：Warning→2，Error/Critical→1，均归入注册的 Source。
/// </summary>
public sealed class WindowsEventLogLoggerProvider : ILoggerProvider
{
    /// <summary>配置节名：Logging:EventLog。</summary>
    public const string SectionName = "Logging:EventLog";

    private const string DefaultSource = "DotNet.Yarp.Gateway";
    private const ushort EventTypeWarning = 2; // EVENTLOG_WARNING_TYPE
    private const ushort EventTypeError = 1;   // EVENTLOG_ERROR_TYPE

    private readonly string _source;
    private readonly MsLogLevel _minLevel;
    private readonly IntPtr _handle;
    private readonly bool _available;
    private int _disposed;

    /// <param name="source">事件源名（事件查看器里显示的"来源"）。</param>
    /// <param name="minLevel">最低写盘级别，默认 Warning。</param>
    /// <param name="forceUnavailable">仅供测试注入：模拟非 Windows/注册失败场景。</param>
    public WindowsEventLogLoggerProvider(string source, MsLogLevel minLevel = MsLogLevel.Warning,
        bool forceUnavailable = false)
    {
        _source = string.IsNullOrWhiteSpace(source) ? DefaultSource : source;
        _minLevel = minLevel;

        _available = false;
        _handle = IntPtr.Zero;
        if (forceUnavailable || !OperatingSystem.IsWindows()) return;

        // 平台守卫已成立，把真正的 P/Invoke 收进带特性的私有方法，消除 CA1416。
        _handle = TryRegisterOnWindows(_source, out _available);
    }

    [SupportedOSPlatform("windows")]
    private static IntPtr TryRegisterOnWindows(string source, out bool available)
    {
        available = false;
        try
        {
            // 以本机（null）为服务器名注册事件源。事件源不存在也没关系：Windows 会在
            // Application 日志下用该名字记录，并在首次写入时自动创建来源（无需管理员权限）。
            var handle = RegisterEventSource(null, source);
            available = handle != IntPtr.Zero;
            return handle;
        }
        catch
        {
            // 注册失败（权限/平台等）时静默降级为"不写"，绝不让宿主构建失败。
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// 按配置创建 provider；未启用、非 Windows、级别非法时返回 null（宿主据此不挂载）。
    /// </summary>
    public static WindowsEventLogLoggerProvider? FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        if (!section.GetValue("Enabled", false)) return null;
        if (!OperatingSystem.IsWindows()) return null;

        var source = section.GetValue("Source", DefaultSource) ?? DefaultSource;
        var minLevelRaw = section.GetValue("MinLevel", "Warning") ?? "Warning";
        if (!Enum.TryParse<MsLogLevel>(minLevelRaw, ignoreCase: true, out var minLevel)
            || minLevel == MsLogLevel.None)
        {
            minLevel = MsLogLevel.Warning;
        }
        return new WindowsEventLogLoggerProvider(source, minLevel);
    }

    public ILogger CreateLogger(string categoryName) => new EventLogLogger(this, categoryName);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_handle != IntPtr.Zero)
        {
#pragma warning disable CA1416 // _handle 非零只可能来自 Windows 分支的 TryRegisterOnWindows
            try { DeregisterEventSource(_handle); }
            catch { /* 关闭阶段失败不影响进程退出 */ }
#pragma warning restore CA1416
        }
    }

    /// <summary>供 logger 判断是否要写，同时避免 dispose 后继续写已释放的句柄。</summary>
    internal bool ShouldWrite(MsLogLevel level)
        => _available && Volatile.Read(ref _disposed) == 0 && level >= _minLevel;

    internal void Write(MsLogLevel level, string message)
    {
        // ShouldWrite 已确保只在 Windows 注册成功且未 dispose 时走到这里。
        if (!ShouldWrite(level)) return;
        var type = level >= MsLogLevel.Error ? EventTypeError : EventTypeWarning;
#pragma warning disable CA1416
        ReportOnWindows(_handle, type, message);
#pragma warning restore CA1416
    }

    private static void ReportOnWindows(IntPtr handle, ushort type, string message)
    {
        try
        {
            // 单条字符串：用指针数组传给 ReportEvent，numStrings=1。
            var messagePtr = Marshal.StringToHGlobalUni(message);
            try
            {
                var stringArray = Marshal.AllocHGlobal(IntPtr.Size);
                try
                {
                    Marshal.WriteIntPtr(stringArray, messagePtr);
                    ReportEvent(handle, type, 0, 0, IntPtr.Zero, 1, 0, stringArray, IntPtr.Zero);
                }
                finally { Marshal.FreeHGlobal(stringArray); }
            }
            finally { Marshal.FreeHGlobal(messagePtr); }
        }
        catch
        {
            // 事件日志写失败绝不能影响业务请求
        }
    }

    private sealed class EventLogLogger : ILogger
    {
        private readonly WindowsEventLogLoggerProvider _provider;
        private readonly string _category;

        public EventLogLogger(WindowsEventLogLoggerProvider provider, string category)
        {
            _provider = provider;
            _category = category;
        }

#pragma warning disable CS8768
        IDisposable? ILogger.BeginScope<TState>(TState state) => NullScope.Instance;
#pragma warning restore CS8768

        public bool IsEnabled(MsLogLevel logLevel) => _provider.ShouldWrite(logLevel);

        public void Log<TState>(MsLogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel) || formatter is null) return;

            string message;
            try { message = formatter(state, exception); }
            catch { return; }

            if (exception is not null)
                message = string.IsNullOrEmpty(message) ? exception.ToString() : message + Environment.NewLine + exception;

            if (string.IsNullOrWhiteSpace(message)) return;

            _provider.Write(logLevel, string.IsNullOrEmpty(_category) ? message : "[" + _category + "] " + message);
        }
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        private NullScope() { }
        public void Dispose() { }
    }

    // ---- advapi32 P/Invoke（仅在 Windows 上被调用，工厂已做平台门控）----
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterEventSource(string? lpUNCServerName, string lpSourceName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReportEvent(IntPtr hEventLog, ushort wType, ushort wCategory,
        uint dwEventID, IntPtr lpUserSid, ushort wNumStrings, uint dwDataSize,
        IntPtr lpStrings, IntPtr lpRawData);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeregisterEventSource(IntPtr hEventLog);
}
