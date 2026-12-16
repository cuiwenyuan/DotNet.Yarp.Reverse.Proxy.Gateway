using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Http;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// 失败重试中间件（对应 nginx 的 proxy_next_upstream）。
/// 仅对幂等方法（GET/HEAD/OPTIONS/TRACE）生效；WebSocket 升级请求跳过。
/// 通过临时接管 Response.Body 为"前缀缓冲流"，在首次转发失败（连接异常或命中可重试状态码）时
/// 重置响应并重新执行下游管线——YARP 会按负载均衡策略换一个目标节点，等效"失败后换 upstream 重试"。
/// 防风暴：最多重试 MaxRetries 次（默认 1），立即重试无等待；503（熔断/过载）默认不重试。
/// 纯 BCL 实现，不引入任何第三方 NuGet。
///
/// 关键设计：**只对"值得重试的响应"缓冲，而且只缓冲前缀**。
/// 早期实现是把整个响应体收进 MemoryStream 再一次性吐给客户端，后果有两个：
///   1) SSE / 大文件 / 分块推送完全不流式——客户端要等后端把整条流写完才能收到第一个字节
///      （实测 SSE 首包从 0.07s 变成整条流的 1.2s）；
///   2) 每个 GET 都多一次全量内存拷贝，内存与延迟双涨。
/// 现在的规则（三条，覆盖了重试真正有价值的全部场景）：
///   1) 下游抛异常（连接失败/超时）时一个字节都还没写，天然可重试；
///   2) 响应状态码命中 RetryableStatusCodes（默认 502/504）才缓冲前缀，因为只有这几种状态
///      才可能"换节点再试一次"；
///   3) 其余情况（绝大多数 200 响应）直接透传，零拷贝——SSE、大文件、分块推送全都保持流式。
/// 一旦开始向下游 Flush 或缓冲超过前缀上限，就放弃该请求的重试资格。
/// </summary>
public class RetryMiddleware
{
    /// <summary>
    /// 前缀缓冲上限：覆盖 502/504 错误页这类小响应即可。
    /// 超过它就说明这是个"大响应"，重试带来的价值远小于把它整段搬进内存的代价。
    /// </summary>
    private const Int32 MaxBufferBytes = 64 * 1024;

    /// <summary>共享缓冲流池上限：避免高并发下无界保留对象（每个对象最多持有 64KB 缓冲）。</summary>
    private const Int32 MaxPooledBuffers = 64;

    // 混合池：每线程一个无锁槽（绝大多数租/还命中这里，零原子操作、零锁），
    // 槽满时才落到共享池兜底。此前用 ConcurrentBag，高并发下跨线程 TryTake 需要抢锁，
    // 采样显示 Rent/Return 的 Monitor 争用占了约 4% 请求样本。
    [ThreadStatic] private static PrefixBufferStream? t_fastBuffer;
    private static readonly Object SharedPoolGate = new();
    private static readonly Stack<PrefixBufferStream> SharedPool = new(MaxPooledBuffers);

    private readonly RequestDelegate _next;
    private readonly RetryOptions _options;
    private readonly GatewayMetrics? _metrics;

    public RetryMiddleware(RequestDelegate next, RetryOptions options, GatewayMetrics? metrics = null)
    {
        _next = next;
        _options = options;
        _metrics = metrics;
    }

    public Task Invoke(HttpContext context)
    {
        var contentLength = context.Response.ContentLength;
        if (!_options.Enabled
            || !IsRetryableMethod(context.Request.Method)
            || context.WebSockets.IsWebSocketRequest
            // 已知是大响应（后端给了 Content-Length 且超过前缀上限）就别缓冲了，直接透传。
            || (contentLength.HasValue && contentLength.Value > MaxBufferBytes))
        {
            return _next(context);
        }

        return InvokeRetryableAsync(context);
    }

    private async Task InvokeRetryableAsync(HttpContext context)
    {
        _metrics?.RecordRetryRequest();
        var originalBody = context.Response.Body;
        // 池化缓冲流：GET/HEAD 是热路径，复用对象与内存流，避免每请求两次堆分配。
        var buffer = RentBuffer(originalBody, context);
        context.Response.Body = buffer;

        var attempt = 0;
        var retryExhausted = false;
        Exception? lastError = null;
        try
        {
            while (true)
            {
                buffer.Reset();
                lastError = null;
                try
                {
                    await _next(context);
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }

                var shouldRetry = lastError is not null
                    ? _options.RetryOnConnectionError
                    : IsRetryableStatus(context.Response.StatusCode);

                // 已经开始向客户端流式输出（或已超出前缀上限）就没有重试余地了：
                // 此时响应已发出去，再重放只会给客户端拼出两段自相矛盾的内容。
                if (!buffer.CanRetry) shouldRetry = false;

                if (shouldRetry && attempt < _options.MaxRetries && TryResetResponse(context))
                {
                    attempt++;
                    _metrics?.RecordRetryAttempt(attempt);
                    continue;
                }

                // 命中可重试条件但预算耗尽（响应已开始发送的场景不算耗尽）。
                if (shouldRetry && attempt >= _options.MaxRetries)
                {
                    retryExhausted = true;
                }
                break;
            }
        }
        finally
        {
            context.Response.Body = originalBody;
            if (lastError is null)
            {
                // 成功路径：把前缀缓冲里剩下的字节补写出去（流式路径下这里已经是空的）。
                await buffer.FlushToInnerAsync();
            }
            else
            {
                // 失败路径：上游可能已写出一段前缀后才断连/超时。绝不能把这半截内容当成
                // 成功响应发出去（客户端会收到一个被截断的 200）；直接丢弃并交给外层 500 兜底。
                buffer.Reset();
            }
            ReturnBuffer(buffer);
        }

        if (retryExhausted) _metrics?.RecordRetryExhausted();

        // 最终尝试仍抛异常（且不可重试/重试耗尽）时，向上层透传，交由外层日志/异常中间件处理。
        if (lastError is not null)
        {
            // 响应头还没发出的话，清掉失败尝试遗留的状态码与响应头，避免外层 500 继承脏头。
            if (!context.Response.HasStarted) TryResetResponse(context);
            _metrics?.RecordRetryFailure();
            // 保留原始堆栈，避免 throw ex 重写 StackTrace 影响排障。
            ExceptionDispatchInfo.Capture(lastError).Throw();
        }
    }

    private static bool IsRetryableMethod(string method)
    {
        return HttpMethods.IsGet(method)
            || HttpMethods.IsHead(method)
            || HttpMethods.IsOptions(method)
            || HttpMethods.IsTrace(method);
    }

    internal bool IsRetryableStatus(int statusCode)
    {
        if (statusCode == StatusCodes.Status500InternalServerError && !_options.RetryOnHttp500)
        {
            return false;
        }
        return Array.IndexOf(_options.RetryableStatusCodes, statusCode) >= 0;
    }

    private PrefixBufferStream RentBuffer(Stream inner, HttpContext context)
    {
        var pooled = t_fastBuffer;
        if (pooled is not null)
        {
            t_fastBuffer = null;
        }
        else
        {
            lock (SharedPoolGate)
            {
                if (SharedPool.Count > 0) pooled = SharedPool.Pop();
            }
        }
        if (pooled is not null)
        {
            pooled.Initialize(inner, this, context);
            return pooled;
        }
        return new PrefixBufferStream(inner, MaxBufferBytes, this, context);
    }

    private static void ReturnBuffer(PrefixBufferStream buffer)
    {
        buffer.Detach();
        if (t_fastBuffer is null)
        {
            t_fastBuffer = buffer;
            return;
        }
        lock (SharedPoolGate)
        {
            if (SharedPool.Count < MaxPooledBuffers) SharedPool.Push(buffer);
        }
    }

    /// <summary>
    /// 尝试重置响应以便重试：仅在响应尚未发送给客户端（HasStarted=false）时可重置。
    /// 重置失败（如已开始发送）则放弃本次重试，避免损坏已开始的响应。
    /// </summary>
    private static bool TryResetResponse(HttpContext context)
    {
        try
        {
            if (context.Response.HasStarted) return false;
            context.Response.Clear();
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// 前缀缓冲流：只有当响应状态码"值得重试"时才攒住响应体前缀，以便换节点后整段重放；
/// 其余响应（绝大多数 200）直接透传，不做任何拷贝。
/// 一旦下游要求 Flush（准备流式输出）或缓冲超过上限，就彻底切到直通并放弃重试资格。
/// </summary>
internal sealed class PrefixBufferStream : Stream
{
    private readonly Int32 _limit;
    private readonly MemoryStream _buffer = new();
    private Stream _inner;
    private RetryMiddleware? _owner;
    private HttpContext? _context;

    /// <summary>是否已切成直通（一旦直通就不能再重试）。</summary>
    private Boolean _passthrough;

    /// <summary>是否已经按响应状态码决定过模式（避免每次写入都重复判断）。</summary>
    private Boolean _modeDecided;

    public PrefixBufferStream(Stream inner, Int32 limit, RetryMiddleware owner, HttpContext context)
    {
        _inner = inner;
        _limit = limit;
        _owner = owner;
        _context = context;
    }

    /// <summary>从池中取出复用：重新绑定本次请求的目标流与上下文，并清空上一次的残余状态。</summary>
    internal void Initialize(Stream inner, RetryMiddleware owner, HttpContext context)
    {
        _inner = inner;
        _owner = owner;
        _context = context;
        Reset();
    }

    /// <summary>归还到池前解除对请求上下文的引用，缓冲容量保留供下次复用。</summary>
    internal void Detach()
    {
        _inner = Stream.Null;
        _owner = null;
        _context = null;
    }

    /// <summary>当前是否仍具备"整段重放"的能力。</summary>
    public Boolean CanRetry => !_passthrough;

    /// <summary>重试前清空状态：缓冲复用同一块内存，避免每次重试都新建 MemoryStream。</summary>
    public void Reset()
    {
        _buffer.SetLength(0);
        _passthrough = false;
        _modeDecided = false;
    }

    /// <summary>成功路径收尾：把还没吐出去的前缀写出去。直通/空缓冲走同步快路径，不建状态机。</summary>
    public ValueTask FlushToInnerAsync()
    {
        if (_passthrough || _buffer.Length == 0) return default;
        return new ValueTask(FlushToInnerCoreAsync());
    }

    private async Task FlushToInnerCoreAsync()
    {
        _buffer.Position = 0;
        await _buffer.CopyToAsync(_inner);
        _buffer.SetLength(0);
    }

    /// <summary>
    /// 决定要不要缓冲。200 这类"结果已定"的响应没有任何重试余地，
    /// 攒前缀只会把流式响应变成整段响应，所以第一次写入就直接放行。
    /// </summary>
    private void EnsureMode()
    {
        if (_modeDecided) return;

        _modeDecided = true;
        // 状态码此时尚未写出（处于响应体写入阶段），按中间件配置判定是否值得缓冲。
        // 池化流在归还前不会持有上下文引用；刚被取出时 _owner/_context 必然已设置。
        if (_owner is null || _context is null || !_owner.IsRetryableStatus(_context.Response.StatusCode))
        {
            _passthrough = true;
        }
    }

    /// <summary>切换为直通：把已缓冲的前缀先按顺序写出去，后续写入直接落到真实流。</summary>
    private async ValueTask SwitchToPassthroughAsync(CancellationToken cancellationToken)
    {
        if (_passthrough) return;

        _passthrough = true;
        if (_buffer.Length == 0) return;

        _buffer.Position = 0;
        await _buffer.CopyToAsync(_inner, cancellationToken);
        _buffer.SetLength(0);
    }

    public override Boolean CanRead => false;
    public override Boolean CanSeek => false;
    public override Boolean CanWrite => true;
    public override Int64 Length => throw new NotSupportedException();

    public override Int64 Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<Byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_modeDecided) EnsureMode();

        if (!_passthrough)
        {
            if (_buffer.Length + buffer.Length <= _limit)
            {
                _buffer.Write(buffer.Span);
                return default;
            }
            // 超过前缀上限：说明这不是错误页而是正常的大响应，立刻转直通，别再攒。
            return SwitchAndWriteAsync(buffer, cancellationToken);
        }

        // 200 等不可重试响应：直接转发，不经过 async 状态机，也不额外 await 一层。
        return _inner.WriteAsync(buffer, cancellationToken);
    }

    private async ValueTask SwitchAndWriteAsync(ReadOnlyMemory<Byte> buffer, CancellationToken cancellationToken)
    {
        await SwitchToPassthroughAsync(cancellationToken);
        await _inner.WriteAsync(buffer, cancellationToken);
    }

    public override Task WriteAsync(Byte[] buffer, Int32 offset, Int32 count, CancellationToken cancellationToken)
        => WriteAsync(new ReadOnlyMemory<Byte>(buffer, offset, count), cancellationToken).AsTask();

    public override void Write(Byte[] buffer, Int32 offset, Int32 count)
        => WriteAsync(new ReadOnlyMemory<Byte>(buffer, offset, count), default).AsTask().GetAwaiter().GetResult();

    public override void Flush() => FlushAsync(default).GetAwaiter().GetResult();

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        if (_passthrough) return _inner.FlushAsync(cancellationToken);
        return SwitchAndFlushAsync(cancellationToken);
    }

    private async Task SwitchAndFlushAsync(CancellationToken cancellationToken)
    {
        // 下游显式 Flush = 它要让客户端先看到已产生的数据（SSE/分块推送/流式下载）。
        // 继续攒缓冲就等于把流式响应变成"整段响应"，因此这里必须转直通。
        await SwitchToPassthroughAsync(cancellationToken);
        await _inner.FlushAsync(cancellationToken);
    }

    public override Int32 Read(Byte[] buffer, Int32 offset, Int32 count) => throw new NotSupportedException();
    public override Int64 Seek(Int64 offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(Int64 value) => throw new NotSupportedException();
}
