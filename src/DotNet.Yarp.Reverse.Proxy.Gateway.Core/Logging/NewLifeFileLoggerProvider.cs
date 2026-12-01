using Microsoft.Extensions.Logging;
using NewLife.Log;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core.Logging;

/// <summary>
/// 把日志落盘的 provider，转发给 NewLife 的 <c>TextFileLog</c>。
///
/// 为什么需要它：日志管道统一到 <c>ILoggerFactory</c> 之后，默认 provider 只有
/// Console / Debug / EventSource。而 Windows 服务（无控制台）与 IIS 进程内托管（ANCM
/// 默认不收集 stdout）都拿不到任何输出——日志会"悄悄消失"。
/// 所以必须显式挂一个文件 provider，否则这次统一就是以丢日志为代价的。
///
/// 用 <c>TextFileLog</c> 而不是自己写滚动文件：滚动、按大小切分、按数量淘汰、
/// 目录解析全部沿用 <c>Config/Core.config</c> 的 <c>LogPath / LogFileMaxBytes / LogFileBackups</c>，
/// 与既有运维认知一致，也不再新增一份"另一套文件日志配置"。
/// 注意它是**直接**调 <c>TextFileLog</c>，不经过 <c>XTrace</c>——否则
/// XTrace → ILoggerFactory → XTrace 会成环。
/// </summary>
public sealed class NewLifeFileLoggerProvider : ILoggerProvider
{
    private readonly ILog _log;
    private readonly Boolean _owns;

    /// <param name="log">文件日志实现（通常是 <see cref="TextFileLog"/>）。</param>
    /// <param name="owns">是否在本 provider 释放时一并释放 <paramref name="log"/>。</param>
    public NewLifeFileLoggerProvider(ILog log, Boolean owns = true)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _owns = owns;
    }

    /// <summary>按 <c>Config/Core.config</c> 的 LogPath / 切分大小 / 保留份数创建文件日志。</summary>
    public static NewLifeFileLoggerProvider FromSettings()
    {
        var setting = NewLife.Setting.Current;

        var path = setting.LogPath;
        if (String.IsNullOrWhiteSpace(path)) path = "Log";

        var log = TextFileLog.Create(path);
        log.MaxBytes = setting.LogFileMaxBytes;
        log.Backups = setting.LogFileBackups;

        return new NewLifeFileLoggerProvider(log);
    }

    /// <inheritdoc />
    public ILogger CreateLogger(String categoryName) => new FileLogger(_log, categoryName);

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_owns) return;
        try
        {
            if (_log is IDisposable disposable) disposable.Dispose();
        }
        catch
        {
            // 关闭阶段写盘失败不应影响进程退出
        }
    }

    private sealed class FileLogger : ILogger
    {
        private readonly ILog _log;
        private readonly String _category;

        public FileLogger(ILog log, String category)
        {
            _log = log;
            _category = category;
        }

        // 显式实现：接口在 net6 上把返回值标成不可空、net8/10 标成可空，
        // 普通实现与显式实现必有一边对不上。用 #pragma 局部静音，避免为它引入条件编译。
#pragma warning disable CS8768
        IDisposable? ILogger.BeginScope<TState>(TState state) => NullScope.Instance;
#pragma warning restore CS8768

        public Boolean IsEnabled(MsLogLevel logLevel) => logLevel != MsLogLevel.None;

        public void Log<TState>(MsLogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, String> formatter)
        {
            if (!IsEnabled(logLevel) || formatter is null) return;

            String message;
            try
            {
                message = formatter(state, exception);
            }
            catch
            {
                return;
            }

            if (exception is not null)
                message = String.IsNullOrEmpty(message) ? exception.ToString() : message + Environment.NewLine + exception;

            if (String.IsNullOrEmpty(message)) return;

            var text = String.IsNullOrEmpty(_category) ? message : String.Concat("[", _category, "] ", message);

            try
            {
                // 用 {0} 占位而非把正文当格式串：请求体里的 JSON 花括号不会被当占位符解析。
                _log.Write(XTraceLoggerAdapter.FromMicrosoft(logLevel), "{0}", text);
            }
            catch
            {
                // 同上：日志失败不能影响业务
            }
        }
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        private NullScope() { }
        public void Dispose() { }
    }
}
