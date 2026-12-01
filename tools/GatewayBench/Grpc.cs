using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

// 与 Program.cs 同处全局命名空间：压测工具是一支独立小工具，不值得为它拆命名空间层级。

// ---------------------------------------------------------------------------
// 手写 gRPC 客户端（零 NuGet，纯 BCL：HttpClient + HTTP/2 + trailer）。
//
// 为什么能不用 Grpc.Net.Client：gRPC 的调用就是一次 HTTP/2 POST——
//   · 请求头 content-type: application/grpc + te: trailers
//   · 请求体是若干"1 字节压缩标志 + 4 字节大端长度 + protobuf 载荷"的帧
//   · 响应体同样是帧；结束状态在 HTTP/2 trailer 的 grpc-status 里
// .NET 的 HttpClient 原生支持 h2、双向流和 HttpResponseMessage.TrailingHeaders，
// 所以协议这一层全在框架里，gRPC 的"包"主要是代码生成与错误映射。
//
// 与后端的存根刻意各写一份编解码：一份编码错、另一份按同错解码就会互相印证成"通过"，
// 两份独立实现才能让"网关改了载荷/丢了 trailer"这类故障暴露出来。
//
// 判定比数字更重要：一次调用只有同时满足
//   ① 协商到 h2（不是降级）② HTTP 200 ③ 帧数与序号正确 ④ grpc-status 符合预期
// 才计入成功。任一条不满足都进 Errors，避免"网关把 gRPC 打成 200 空响应"仍被当成高吞吐。
// ---------------------------------------------------------------------------
internal static class GrpcClient
{
    public const String ContentType = "application/grpc";

    /// <summary>发起一次 RPC（可能包含多条消息），返回本次调用的观测结果。</summary>
    public static async Task<GrpcCall> CallAsync(HttpClient client, BenchOptions options, CancellationToken token)
    {
        var call = new GrpcCall { Call = options.GrpcCall };
        var echo = GrpcProto.EncodeText(options.GrpcSize);

        // 服务端流的"回几条"走消息里的字段 2，与真实 gRPC 一致（不靠自定义头传参）。
        var requestPayload = call.Call == "server-stream" ? GrpcProto.EncodeText(options.GrpcSize, options.GrpcCount) : echo;
        var requestFrames = call.Call == "bidi" ? options.GrpcCount : 1;

        // 一元/服务端流/错误路径：请求体一次性备好。
        // 曾经这里统一用流式 HttpContent，结果高并发下有 0.2%~0.3% 的调用拿不到任何帧和 trailer：
        // 响应先完成、客户端随即取消"还没写完的请求体"，这个取消以 RST_STREAM 打到服务端，
        // 可能连响应体一起作废。单帧请求没有任何"边写边读"的必要，一次备好就没有这个竞态。
        HttpContent content = call.Call == "bidi"
            ? new GrpcContent(requestPayload, requestFrames)
            : new ByteArrayContent(GrpcContent.Frame(requestPayload, requestFrames));

        using var request = new HttpRequestMessage(HttpMethod.Post, options.Url)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = content
        };
        // te: trailers 是 gRPC 的必备请求头：告诉服务端"我要读 trailer"。
        request.Headers.TryAddWithoutValidation("te", "trailers");

        // 一元/错误路径用 ResponseContentRead：等响应体读完才返回，客户端就不会在
        // "响应头已到、请求体上传尚未收尾"的窗口里 dispose 请求而发出 RST_STREAM。
        // Kestrel 对客户端 RST_STREAM 有限流，超阈值会用 ENHANCE_YOUR_CALM 打掉后续流，
        // 表现为 0.0x% 的调用拿到 200 空响应 + 丢失 trailer。
        // 流式场景必须 ResponseHeadersRead，否则整段响应被缓冲，测的就不是流式了。
        var completion = call.Call is "unary" or "fail"
            ? HttpCompletionOption.ResponseContentRead
            : HttpCompletionOption.ResponseHeadersRead;
        using var response = await client.SendAsync(request, completion, token).ConfigureAwait(false);
        call.Protocol = response.Version.ToString();

        if ((Int32)response.StatusCode != 200)
        {
            call.Error = $"HTTP {(Int32)response.StatusCode}";
            return call;
        }

        // 响应体：帧流。必须读到 EOF 才能拿到 trailer，所以这里一定读到底。
        // fail 是 trailers-only（错误响应无 body），所以期望 0 条消息。
        var expectedMessages = call.Call switch
        {
            "unary" => 1,
            "fail" => 0,
            _ => options.GrpcCount
        };
        await using (var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
        {
            var seq = 0;
            while (true)
            {
                var frame = await GrpcFrameReader.ReadAsync(body, token).ConfigureAwait(false);
                if (frame is null) break;

                call.Messages++;
                call.Bytes += frame.Length;

                // 顺序校验：服务端把序号写在字段 2，回包顺序被改（例如被并行化/重排）立刻能发现。
                if (call is { Call: "server-stream" or "bidi" } && seq < options.GrpcCount)
                {
                    var got = GrpcProto.ReadSeq(frame);
                    if (got != seq && call.Error is null) call.Error = $"seq out of order: expected {seq}, got {got}";
                }

                // 内容校验：回包文本必须与请求等长（后端原样回显）。
                if (call.Error is null && !GrpcProto.TextLengthEquals(frame, options.GrpcSize))
                    call.Error = "echo payload length mismatch";

                seq++;
                if (seq > expectedMessages * 4 + 16) { call.Error ??= "too many response messages"; break; }
            }
        }

        // trailer：gRPC 的结束状态。拿不到就是"网关吞了 trailer"——绝大多数代理踩的正是这一脚。
        if (TryReadStatus(response, out var status, out var message, out var fromTrailer))
        {
            call.Status = status;
            call.StatusMessage = message;
            call.StatusFromTrailer = fromTrailer;
        }
        else
        {
            call.Status = null;
            call.Error ??= "missing grpc-status";
        }

        var expectedStatus = call.Call == "fail" ? 5 : 0;
        if (call.Status is not null && call.Status != expectedStatus)
            call.Error ??= $"grpc-status {call.Status} (expected {expectedStatus})";

        if (call.Messages != expectedMessages)
            call.Error ??= $"messages {call.Messages} (expected {expectedMessages})";

        return call;
    }

    private static Boolean TryReadStatus(
        HttpResponseMessage response,
        out Int32 status,
        out String? message,
        out Boolean fromTrailer)
    {
        status = 0;
        message = null;
        fromTrailer = false;

        // 先 trailer，再 header：trailers-only 响应（错误无 body）把状态直接放在 header 里。
        if (TryGet(response.TrailingHeaders, "grpc-status", out var text))
            fromTrailer = true;
        else if (!TryGet(response.Headers, "grpc-status", out text))
            return false;

        if (!Int32.TryParse(text, out status)) return false;

        if (TryGet(response.TrailingHeaders, "grpc-message", out var detail)
            || TryGet(response.Headers, "grpc-message", out detail))
            message = detail;

        return true;
    }

    private static Boolean TryGet(HttpHeaders headers, String name, out String? value)
    {
        value = null;
        if (!headers.TryGetValues(name, out var values)) return false;
        value = values.FirstOrDefault();
        return value is not null;
    }
}

/// <summary>一次 RPC 的观测结果。字段都是"可判定"的：协议、消息数、结束状态。</summary>
internal sealed class GrpcCall
{
    public String Call = "unary";
    public Int32 Messages;
    public Int64 Bytes;
    /// <summary>实际协商到的 HTTP 版本（"2" 才说明是真 h2）。</summary>
    public String? Protocol;
    public Int32? Status;
    public String? StatusMessage;
    /// <summary>grpc-status 来自 trailer（true）还是 header（trailers-only，false）。</summary>
    public Boolean StatusFromTrailer;
    public String? Error;
    public Boolean Ok => Error is null;
}

/// <summary>
/// 把 N 条消息编码成请求体。用自定义 HttpContent 而不是 ByteArrayContent：
/// 双向流需要"边写边读"，只有 SerializeToStreamAsync 才拿得到真正的请求流。
/// </summary>
internal sealed class GrpcContent : HttpContent
{
    private readonly Byte[] _payload;
    private readonly Int32 _frames;

    public GrpcContent(Byte[] payload, Int32 frames)
    {
        _payload = payload;
        _frames = frames;
        Headers.ContentType = new MediaTypeHeaderValue(GrpcClient.ContentType);
    }

    /// <summary>把 N 条消息拼成一整块请求体（单帧场景用它，避免流式写入的取消竞态）。</summary>
    public static Byte[] Frame(Byte[] payload, Int32 frames)
    {
        var body = new Byte[frames * (5 + payload.Length)];
        var offset = 0;
        for (var i = 0; i < frames; i++)
        {
            body[offset] = 0; // 不压缩
            BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(offset + 1), (UInt32)payload.Length);
            offset += 5;
            payload.CopyTo(body.AsSpan(offset));
            offset += payload.Length;
        }
        return body;
    }

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        var header = new Byte[5];
        header[0] = 0; // 不压缩
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(1), (UInt32)_payload.Length);

        for (var i = 0; i < _frames; i++)
        {
            await stream.WriteAsync(header).ConfigureAwait(false);
            await stream.WriteAsync(_payload).ConfigureAwait(false);
            // 逐帧 flush：双向流里"发一条"应该立刻到对端，攒批会把 RTT 测成批量延迟。
            await stream.FlushAsync().ConfigureAwait(false);
        }
    }

    protected override Boolean TryComputeLength(out Int64 length)
    {
        // 已知长度 → Content-Length。gRPC 允许也推荐这样（服务端不必等分块结束）。
        length = (Int64)_frames * (5 + _payload.Length);
        return true;
    }
}

/// <summary>gRPC 帧读取（客户端侧）。</summary>
internal static class GrpcFrameReader
{
    private const Int32 MaxMessageBytes = 32 * 1024 * 1024;

    public static async Task<Byte[]?> ReadAsync(Stream body, CancellationToken token)
    {
        var header = new Byte[5];
        var read = await ReadExactAsync(body, header, token).ConfigureAwait(false);
        if (read == 0) return null;
        if (read < header.Length) throw new InvalidDataException("truncated gRPC frame header");

        var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1));
        if (length > MaxMessageBytes) throw new InvalidDataException($"gRPC message too large: {length}");

        var payload = new Byte[length];
        if (length > 0 && await ReadExactAsync(body, payload, token).ConfigureAwait(false) < payload.Length)
            throw new InvalidDataException("truncated gRPC message payload");

        return payload;
    }

    private static async Task<Int32> ReadExactAsync(Stream body, Byte[] buffer, CancellationToken token)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await body.ReadAsync(buffer.AsMemory(total), token).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }
        return total;
    }
}

/// <summary>
/// 最小 protobuf 编解码（客户端侧独立实现）：<c>string text = 1</c> 与 <c>int32 seq = 2</c>。
/// </summary>
internal static class GrpcProto
{
    public static Byte[] EncodeText(Int32 size, Int32 seq = -1)
    {
        // 载荷是 'x'*(size-?) —— 用单字节字符，长度即字节数，便于两端对长度做断言。
        var buffer = new Byte[size + 12];
        var offset = 0;

        buffer[offset++] = 0x0A;
        offset += WriteVarint(buffer.AsSpan(offset), (UInt32)size);
        for (var i = 0; i < size; i++) buffer[offset++] = (Byte)'x';

        if (seq >= 0)
        {
            buffer[offset++] = 0x10;
            offset += WriteVarint(buffer.AsSpan(offset), (UInt32)seq);
        }

        return buffer.AsSpan(0, offset).ToArray();
    }

    /// <summary>回包文本长度是否等于请求长度（后端原样回显，长度不等就说明内容被改过）。</summary>
    public static Boolean TextLengthEquals(ReadOnlySpan<Byte> payload, Int32 expected)
    {
        var offset = 0;
        while (offset < payload.Length)
        {
            var tag = payload[offset++];
            if (tag == 0x0A)
            {
                if (!TryReadVarint(payload, ref offset, out var length)) return false;
                return (Int32)length == expected;
            }
            if (!SkipField(payload, ref offset, tag)) return false;
        }
        return false;
    }

    public static Int32 ReadSeq(ReadOnlySpan<Byte> payload)
    {
        var offset = 0;
        while (offset < payload.Length)
        {
            var tag = payload[offset++];
            if (tag == 0x10) return TryReadVarint(payload, ref offset, out var value) ? (Int32)value : 0;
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
