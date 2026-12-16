using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// JWT Bearer 认证中间件（对应 Kong jwt 插件 / nginx plus JWT 校验）。
/// 纯 BCL 实现：System.Security.Cryptography（HMAC/RSA）+ System.Text.Json + Base64Url 解码，
/// 不引入 System.IdentityModel.Tokens.Jwt 等任何第三方 NuGet，严格满足依赖约束。
/// 支持：
///   - HS256：Jwt.Secret 对称密钥（SecretEncoding 显式指定 utf8/base64，默认 auto）
///   - RS256：Jwt.PublicKeyPem（PEM 或裸 Base64 SubjectPublicKeyInfo）
///   - 校验 exp（默认必填）、nbf、iss、aud（配置后才校验）、签名（恒定时间比较）
/// 校验通过后把 sub 声明写入配置的请求头（默认 X-Jwt-Sub）透传给后端，对应 nginx 的 proxy_set_header。
/// 密钥解析结果按配置值缓存（PEM 只解析一次、RSA 实例池复用、HMAC 走一次性 API），
/// 热重载修改 Secret/PublicKeyPem 后自动失效重建。
/// </summary>
public class JwtAuthMiddleware
{
    private readonly RequestDelegate _next;
    private readonly JwtOptions _options;

    public JwtAuthMiddleware(RequestDelegate next, AuthOptions authOptions)
    {
        _next = next;
        _options = authOptions.Jwt;
    }

    // 校验全部是同步操作：通过时直接把下游 Task 返回给框架，不再让每个已鉴权请求承担一次 async 状态机。
    public Task Invoke(HttpContext context)
    {
        if (!_options.Enabled)
        {
            return _next(context);
        }

        var authHeader = context.Request.Headers.Authorization.ToString();
        if (!authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return RejectAsync(context);
        }

        var token = authHeader["Bearer ".Length..].Trim();
        if (!JwtToken.TryValidate(token, _options, out var sub))
        {
            GatewayLogger.Warn($"JWT 校验失败：{context.Connection.RemoteIpAddress} -> {context.Request.Path}");
            return RejectAsync(context);
        }

        // 透传用户标识给后端（对应 nginx 的 proxy_set_header X-Jwt-Sub）
        var headerName = string.IsNullOrWhiteSpace(_options.ClaimsHeader) ? "X-Jwt-Sub" : _options.ClaimsHeader;
        context.Request.Headers[headerName] = sub;
        context.Items["JwtSubject"] = sub;

        return _next(context);
    }

    private async Task RejectAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = "Bearer";
        await context.Response.WriteAsync("Unauthorized");
    }
}

/// <summary>纯 BCL 的 JWT 校验器（HS256 / RS256，恒定时间签名比较）。</summary>
public static class JwtToken
{
    private const int HmacSha256Size = 32;

    /// <summary>校验 token；成功返回 true 并输出 sub 声明。</summary>
    public static bool TryValidate(string token, JwtOptions options, out string subject)
    {
        subject = string.Empty;
        if (options is null || string.IsNullOrWhiteSpace(token)) return false;

        var parts = token.Split('.');
        if (parts.Length != 3) return false;

        try
        {
            // 1) 签名验证（header.payload 的签名）
            var headerBytes = Base64UrlDecode(parts[0]);
            var payloadBytes = Base64UrlDecode(parts[1]);
            var signature = Base64UrlDecode(parts[2]);
            var signedData = Encoding.UTF8.GetBytes(parts[0] + "." + parts[1]);

            if (!VerifySignature(signedData, signature, headerBytes, options))
            {
                return false;
            }

            // 2) 声明校验（exp/nbf/iss/aud）：直接按 UTF-8 字节解析，避免中间 string 分配
            using var doc = JsonDocument.Parse(payloadBytes);
            var root = doc.RootElement;
            var now = DateTimeOffset.UtcNow;
            var skew = TimeSpan.FromSeconds(Math.Max(0, options.ClockSkewSeconds));

            if (root.TryGetProperty("exp", out var expEl) && expEl.TryGetInt64(out var exp))
            {
                if (DateTimeOffset.FromUnixTimeSeconds(exp) < now.AddSeconds(-skew.TotalSeconds))
                {
                    return false; // 已过期
                }
            }
            else if (options.RequireExpiry)
            {
                return false; // 要求 exp 但缺失
            }

            if (root.TryGetProperty("nbf", out var nbfEl) && nbfEl.TryGetInt64(out var nbf))
            {
                if (DateTimeOffset.FromUnixTimeSeconds(nbf) > now.AddSeconds(skew.TotalSeconds))
                {
                    return false; // 尚未生效
                }
            }

            if (!string.IsNullOrEmpty(options.Issuer))
            {
                if (!root.TryGetProperty("iss", out var issEl) || issEl.GetString() != options.Issuer)
                {
                    return false;
                }
            }

            if (!string.IsNullOrEmpty(options.Audience))
            {
                if (!root.TryGetProperty("aud", out var audEl))
                {
                    return false;
                }
                var aud = audEl.ValueKind == JsonValueKind.Array
                    ? audEl.EnumerateArray().Any(e => e.GetString() == options.Audience)
                    : audEl.GetString() == options.Audience;
                if (!aud) return false;
            }

            if (root.TryGetProperty("sub", out var subEl))
            {
                subject = subEl.GetString() ?? string.Empty;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>根据 header 的 alg 选择 HS256 / RS256 校验签名，恒定时间比较。</summary>
    private static bool VerifySignature(byte[] signedData, byte[] signature, byte[] headerBytes, JwtOptions options)
    {
        using var headerDoc = JsonDocument.Parse(headerBytes);
        var alg = headerDoc.RootElement.TryGetProperty("alg", out var algEl)
            ? algEl.GetString()
            : null;

        switch (alg)
        {
            case "HS256":
            {
                var key = options.KeyCache.GetHmacKey(options.Secret, options.SecretEncoding);
                if (key.Length == 0 || signature.Length != HmacSha256Size) return false;
                Span<byte> expected = stackalloc byte[HmacSha256Size];
                _ = HMACSHA256.HashData(key, signedData, expected);
                return CryptographicOperations.FixedTimeEquals(expected, signature);
            }
            case "RS256":
            {
                var pool = options.KeyCache.GetRsaPool(options.PublicKeyPem);
                if (pool is null) return false;
                var rsa = pool.Rent();
                try
                {
                    return rsa.VerifyData(signedData, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                }
                finally
                {
                    pool.Return(rsa);
                }
            }
            default:
                return false; // 只允许 HS256/RS256，拒绝 none 与其它算法
        }
    }

    /// <summary>Base64Url 解码（RFC 7515）：-/_ 还原为 +//，补齐 padding。</summary>
    private static byte[] Base64UrlDecode(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
        }
        return Convert.FromBase64String(s);
    }
}

/// <summary>
/// 每个 JwtOptions 实例自带的密钥解析缓存：首次使用解析一次，配置值变化（热重载）后自动重建。
/// 不污染全局静态状态，测试或热重载替换密钥时无需额外失效通知。
/// </summary>
internal sealed class JwtKeyCache
{
    private readonly object _gate = new();
    private string? _secretSource;
    private string? _secretEncoding;
    private byte[] _hmacKey = Array.Empty<byte>();
    private bool _pemCached;
    private string? _pemSource;
    private RsaKeyPool? _rsaPool;

    public byte[] GetHmacKey(string? secret, string? encoding)
    {
        var source = secret ?? string.Empty;
        var mode = encoding ?? string.Empty;
        lock (_gate)
        {
            if (string.Equals(_secretSource, source, StringComparison.Ordinal)
                && string.Equals(_secretEncoding, mode, StringComparison.Ordinal))
            {
                return _hmacKey;
            }

            _hmacKey = ResolveSecret(source, mode);
            _secretSource = source;
            _secretEncoding = mode;
            return _hmacKey;
        }
    }

    public RsaKeyPool? GetRsaPool(string? pem)
    {
        var source = pem ?? string.Empty;
        lock (_gate)
        {
            if (_pemCached && string.Equals(_pemSource, source, StringComparison.Ordinal))
            {
                return _rsaPool;
            }

            var old = _rsaPool;
            _pemCached = true;
            _pemSource = source;
            _rsaPool = string.IsNullOrWhiteSpace(source) ? null : RsaKeyPool.TryCreate(source);
            old?.Dispose();
            return _rsaPool;
        }
    }

    /// <summary>
    /// HS256 密钥解析：
    ///   - SecretEncoding = utf8   ：按原始 UTF-8 字节（不做任何猜测）；
    ///   - SecretEncoding = base64 ：按 Base64 解码，非法则校验失败；
    ///   - auto/空（默认）        ：带 padding('=') 或 '+' '/' 的才按 Base64，否则按 UTF-8，
    ///                              避免"长度是 4 倍数且纯字母数字"的普通密钥被偷偷解码。
    /// 建议生产显式配置 SecretEncoding 消除歧义。
    /// </summary>
    private static byte[] ResolveSecret(string secret, string? encoding)
    {
        if (string.IsNullOrEmpty(secret)) return Array.Empty<byte>();

        var mode = (encoding ?? string.Empty).Trim();
        if (mode.Equals("base64", StringComparison.OrdinalIgnoreCase))
        {
            return TryDecodeBase64(secret.Trim(), out var bytes) ? bytes : Array.Empty<byte>();
        }
        if (mode.Equals("utf8", StringComparison.OrdinalIgnoreCase))
        {
            return Encoding.UTF8.GetBytes(secret);
        }

        var trimmed = secret.Trim();
        if (trimmed.Length % 4 == 0
            && (trimmed.Contains('=') || trimmed.Contains('+') || trimmed.Contains('/'))
            && trimmed.All(c => char.IsLetterOrDigit(c) || c is '+' or '/' or '='))
        {
            if (TryDecodeBase64(trimmed, out var bytes)) return bytes;
        }
        return Encoding.UTF8.GetBytes(secret);
    }

    private static bool TryDecodeBase64(string value, out byte[] bytes)
    {
        try
        {
            bytes = Convert.FromBase64String(value);
            return bytes.Length > 0;
        }
        catch (FormatException)
        {
            bytes = Array.Empty<byte>();
            return false;
        }
    }
}

/// <summary>
/// RSA 公钥解析池：PEM 只解析一次，并发校验时按需租用独立 RSA 实例（实例本身非线程安全），
/// 用完后归还复用；密钥热重载时标记销毁并回收空闲实例。池上限约 2×CPU，防止异常并发下无界增长。
/// </summary>
internal sealed class RsaKeyPool
{
    private readonly object _gate = new();
    private readonly Stack<RSA> _idle = new();
    private readonly string _pem;
    private readonly int _maxIdle;
    private bool _disposed;

    private RsaKeyPool(string pem)
    {
        _pem = pem;
        _maxIdle = Math.Clamp(Environment.ProcessorCount * 2, 4, 32);
    }

    public static RsaKeyPool? TryCreate(string pem)
    {
        try
        {
            var rsa = Parse(pem);
            var pool = new RsaKeyPool(pem);
            pool._idle.Push(rsa);
            return pool;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>租用一个 RSA 实例；池空或已销毁时解析创建一个新的（调用方负责 Return/Dispose）。</summary>
    public RSA Rent()
    {
        lock (_gate)
        {
            if (!_disposed && _idle.Count > 0) return _idle.Pop();
        }
        return Parse(_pem);
    }

    public void Return(RSA rsa)
    {
        lock (_gate)
        {
            if (!_disposed && _idle.Count < _maxIdle)
            {
                _idle.Push(rsa);
                return;
            }
        }
        rsa.Dispose();
    }

    public void Dispose()
    {
        RSA[] idle;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            idle = _idle.ToArray();
            _idle.Clear();
        }
        foreach (var rsa in idle) rsa.Dispose();
    }

    /// <summary>RSA 公钥解析：优先 PEM（ImportFromPem），回退裸 Base64 SubjectPublicKeyInfo。</summary>
    private static RSA Parse(string pem)
    {
        var rsa = RSA.Create();
        try
        {
            try
            {
                rsa.ImportFromPem(pem);
            }
            catch (ArgumentException)
            {
                var bytes = Convert.FromBase64String(pem.Trim());
                rsa.ImportSubjectPublicKeyInfo(bytes, out _);
            }
            return rsa;
        }
        catch
        {
            rsa.Dispose();
            throw;
        }
    }
}
