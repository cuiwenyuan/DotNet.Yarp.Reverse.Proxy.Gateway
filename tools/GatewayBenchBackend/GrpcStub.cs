using System.Buffers.Binary;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Bench;

// ---------------------------------------------------------------------------
// 手写 gRPC 服务端存根（零 NuGet，只用 ASP.NET Core 框架引用）。
//
// 为什么不用 Grpc.AspNetCore：本项目"整个解决方案只允许两个 NuGet"是硬约束，
// 而 gRPC 的成本并不在协议栈上——它就是"HTTP/2 POST + 定长帧 + trailer"三件事：
//   1) 请求：POST，content-type: application/grpc，te: trailers
//   2) 消息：1 字节压缩标志(0) + 4 字节大端长度 + protobuf 载荷，可多帧（流式）
//   3) 结束：HTTP/2 trailer 里带 grpc-status（0=OK，5=NOT_FOUND...），
//      或 headers-only 的"trailers-only"响应（无 body，状态直接放在 header 里）
// 因此只要网关能原样透传这三样，它就是 gRPC 兼容的；用真包反而会把"网关是否丢 trailer"
// 藏进框架里看不出来。载荷用真 protobuf 编码（message Echo { string text = 1; int32 seq = 2; }），
// 这样"帧能过、内容被改"的故障也能被识别出来。
//
// 端点（路径即 gRPC 方法名：/grpc/{service}/{method}）：
//   Unary         —— 收 1 帧回 1 帧
//   ServerStream  —— 收 1 帧（字段2 = 要回的消息数）回 N 帧
//   Bidi          —— 收一帧回一帧，逐帧 flush（双向流）
//   Fail          —— trailers-only 的 NOT_FOUND(5)，用来验证非零状态也能透传
// ---------------------------------------------------------------------------
internal static class GrpcStub
{
    public const String ContentType = "application/grpc";

    public static void Map(WebApplication app)
    {
        app.MapPost("/grpc/bench.Echo/Unary", UnaryAsync);
        app.MapPost("/grpc/bench.Echo/ServerStream", ServerStreamAsync);
        app.MapPost("/grpc/bench.Echo/Bidi", BidiAsync);
        app.MapPost("/grpc/bench.Echo/Fail", FailAsync);
    }

    /// <summary>一元调用：读一帧、回一帧、结束 trailer 里带 grpc-status。</summary>
    private static async Task UnaryAsync(HttpContext ctx)
    {
        Begin(ctx);

        var payload = await GrpcFrame.ReadAsync(ctx.Request.Body, ctx.RequestAborted);
        if (payload is null)
        {
            await TrailersOnlyAsync(ctx, 13, "no request message"); // INTERNAL
            return;
        }

        // 必须读到请求流 EOF 再回包：只取走"一帧"就把控制权还回去，Kestrel 会认为
        // 应用没读完 body；代理侧随后收尾时发出的 RST_STREAM 会被计入 Kestrel 的
        // 客户端取消限流，高并发下反过来用 ENHANCE_YOUR_CALM 打掉后续流。
        await DrainRequestAsync(ctx);

        await WriteMessageAsync(ctx, GrpcMessage.Echo(payload, 0));
        await FinishAsync(ctx, 0, null);
    }

    /// <summary>服务端流：客户端只发一帧，服务端回 N 帧，每帧都带序号（客户端可校验顺序）。</summary>
    private static async Task ServerStreamAsync(HttpContext ctx)
    {
        Begin(ctx);

        var payload = await GrpcFrame.ReadAsync(ctx.Request.Body, ctx.RequestAborted);
        if (payload is null)
        {
            await TrailersOnlyAsync(ctx, 13, "no request message");
            return;
        }

        // 字段 2 是"要回几条"，缺省 10。上限 1000：避免一个压测请求把后端写成无限流。
        var count = Math.Clamp(GrpcMessage.ReadSeq(payload), 1, 1000);

        await DrainRequestAsync(ctx);

        for (var i = 0; i < count; i++)
        {
            await WriteMessageAsync(ctx, GrpcMessage.Echo(payload, i));
            if (ctx.RequestAborted.IsCancellationRequested) return;
        }

        await FinishAsync(ctx, 0, null);
    }

    /// <summary>双向流：收到一帧立刻回一帧并 flush，客户端在写的同时能读到回包。</summary>
    private static async Task BidiAsync(HttpContext ctx)
    {
        Begin(ctx);

        var seq = 0;
        while (true)
        {
            var payload = await GrpcFrame.ReadAsync(ctx.Request.Body, ctx.RequestAborted);
            if (payload is null) break;

            await WriteMessageAsync(ctx, GrpcMessage.Echo(payload, seq++));

            // 每条消息都要真正推出去：攒在 Kestrel 的写缓冲里，"网关逐帧转发"就测不出来。
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
        }

        await FinishAsync(ctx, 0, null);
    }

    /// <summary>
    /// 错误路径：trailers-only 响应（无 body，grpc-status/grpc-message 放在 header 里）。
    /// gRPC 的失败绝大多数长这样，而"失败响应没有 body"恰好是很多代理最容易改坏的地方。
    /// </summary>
    private static async Task FailAsync(HttpContext ctx)
    {
        Begin(ctx);
        await DrainRequestAsync(ctx);
        await TrailersOnlyAsync(ctx, 5, "bench: deliberate NOT_FOUND"); // 5 = NOT_FOUND
    }

    /// <summary>读到请求流末尾：让"请求已完整消费"在回包之前成立。</summary>
    private static async Task DrainRequestAsync(HttpContext ctx)
    {
        var buffer = new Byte[4096];
        while (await ctx.Request.Body.ReadAsync(buffer, ctx.RequestAborted) > 0) { }
    }

    private static void Begin(HttpContext ctx)
    {
        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentType = ContentType;
        // 关掉响应缓冲：流式场景要的是"写一帧走一帧"，缓冲会把首帧延迟变成整段延迟。
        ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        // 必须在响应开始前声明，否则 Kestrel 到 AppendTrailer 时会抛"响应已开始"。
        ctx.Response.DeclareTrailer("grpc-status");
        ctx.Response.DeclareTrailer("grpc-message");
    }

    private static async Task WriteMessageAsync(HttpContext ctx, Byte[] message)
    {
        await GrpcFrame.WriteAsync(ctx.Response.Body, message, ctx.RequestAborted);
    }

    private static async Task FinishAsync(HttpContext ctx, Int32 status, String? message)
    {
        ctx.Response.AppendTrailer("grpc-status", status.ToString());
        if (message is not null) ctx.Response.AppendTrailer("grpc-message", message);
        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
    }

    private static async Task TrailersOnlyAsync(HttpContext ctx, Int32 status, String? message)
    {
        // trailers-only：状态直接当 header 发，body 为空。客户端读 TrailingHeaders 拿不到时
        // 要回落到 header —— 这个回落行为本身就是 gRPC 规范的一部分。
        ctx.Response.Headers["grpc-status"] = status.ToString();
        if (message is not null) ctx.Response.Headers["grpc-message"] = message;
        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
    }
}

/// <summary>gRPC 定长帧：1 字节压缩标志 + 4 字节大端长度 + 载荷。</summary>
internal static class GrpcFrame
{
    private const Int32 MaxMessageBytes = 32 * 1024 * 1024;

    /// <summary>读一帧；流正常结束（一帧都没读到）返回 null。</summary>
    public static async Task<Byte[]?> ReadAsync(Stream body, CancellationToken token)
    {
        // 帧头缓冲区必须每次新建：静态共享数组在多连接并发下会被写花（帧头错位 → 长度荒谬）。
        var header = new Byte[5];
        var read = await ReadExactAsync(body, header, token);
        if (read == 0) return null;
        if (read < header.Length) throw new InvalidDataException("truncated gRPC frame header");

        var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1));
        if (length > MaxMessageBytes) throw new InvalidDataException($"gRPC message too large: {length} bytes");

        var payload = new Byte[length];
        if (length > 0 && await ReadExactAsync(body, payload, token) < payload.Length)
            throw new InvalidDataException("truncated gRPC message payload");

        return payload;
    }

    public static async Task WriteAsync(Stream body, Byte[] message, CancellationToken token)
    {
        var header = new Byte[5];
        header[0] = 0; // 不压缩：压测要的是网关开销，不是压缩比
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(1), (UInt32)message.Length);

        // 头与载荷分两次写：网络栈会合并成一段 TLS 记录/一个 DATA 帧，
        // 但若改成一个拼接数组，大消息会多一次整块拷贝——这里刻意避免。
        await body.WriteAsync(header, token);
        if (message.Length > 0) await body.WriteAsync(message, token);
    }

    private static async Task<Int32> ReadExactAsync(Stream body, Byte[] buffer, CancellationToken token)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await body.ReadAsync(buffer.AsMemory(total), token);
            if (read == 0) break;
            total += read;
        }
        return total;
    }
}

/// <summary>
/// 最小 protobuf 编解码：只处理 Echo 消息用到的两个字段
/// <c>string text = 1</c>（tag 0x0A）与 <c>int32 seq = 2</c>（tag 0x10）。
/// </summary>
internal static class GrpcMessage
{
    /// <summary>回包 = 原样文本 + 序号，客户端借此校验"顺序与内容都没被改"。</summary>
    public static Byte[] Echo(ReadOnlySpan<Byte> requestPayload, Int32 seq)
    {
        var text = TryReadString(requestPayload, out var value) ? value : ReadOnlySpan<Byte>.Empty;

        // 5 字节帧头之外，文本长度前缀最多 3 字节（32MB 上限），seq 最多 5 字节。
        var buffer = new Byte[text.Length + 12];
        var offset = 0;

        buffer[offset++] = 0x0A;
        offset += WriteVarint(buffer.AsSpan(offset), (UInt32)text.Length);
        text.CopyTo(buffer.AsSpan(offset));
        offset += text.Length;

        buffer[offset++] = 0x10;
        offset += WriteVarint(buffer.AsSpan(offset), (UInt32)seq);

        return buffer.AsSpan(0, offset).ToArray();
    }

    /// <summary>读字段 1（字符串）。</summary>
    public static Boolean TryReadString(ReadOnlySpan<Byte> payload, out ReadOnlySpan<Byte> text)
    {
        text = default;
        var offset = 0;
        while (offset < payload.Length)
        {
            var tag = payload[offset++];
            if (tag == 0x0A)
            {
                if (!TryReadVarint(payload, ref offset, out var length)) return false;
                if (offset + (Int32)length > payload.Length) return false;
                text = payload.Slice(offset, (Int32)length);
                return true;
            }
            if (!SkipField(payload, ref offset, tag)) return false;
        }
        return false;
    }

    /// <summary>读字段 2（varint）。缺失返回 0 —— 与 protobuf 的默认值语义一致。</summary>
    public static Int32 ReadSeq(ReadOnlySpan<Byte> payload)
    {
        var offset = 0;
        while (offset < payload.Length)
        {
            var tag = payload[offset++];
            if (tag == 0x10)
                return TryReadVarint(payload, ref offset, out var value) ? (Int32)value : 0;
            if (!SkipField(payload, ref offset, tag)) return 0;
        }
        return 0;
    }

    private static Boolean SkipField(ReadOnlySpan<Byte> payload, ref Int32 offset, Byte tag)
    {
        switch (tag & 0x07)
        {
            case 0: return TryReadVarint(payload, ref offset, out _);
            case 2:
                if (!TryReadVarint(payload, ref offset, out var length)) return false;
                offset += (Int32)length;
                return offset <= payload.Length;
            case 5: offset += 4; return offset <= payload.Length;
            case 1: offset += 8; return offset <= payload.Length;
            default: return false;
        }
    }

    private static Boolean TryReadVarint(ReadOnlySpan<Byte> payload, ref Int32 offset, out UInt32 value)
    {
        value = 0;
        var shift = 0;
        while (offset < payload.Length && shift < 35)
        {
            var b = payload[offset++];
            value |= (UInt32)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
            shift += 7;
        }
        return false;
    }

    private static Int32 WriteVarint(Span<Byte> destination, UInt32 value)
    {
        var offset = 0;
        while (value >= 0x80)
        {
            destination[offset++] = (Byte)(value | 0x80);
            value >>= 7;
        }
        destination[offset++] = (Byte)value;
        return offset;
    }
}
