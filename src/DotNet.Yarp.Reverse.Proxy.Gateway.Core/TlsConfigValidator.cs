using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// TLS 配置校验：语法（端口/地址/必填项）总是校验，证书能否真正加载则视宿主而定。
///
/// 为什么要分两档：同一份 appsettings.json 被两个宿主共用，IIS 托管时 TLS 由 IIS 终止，
/// 证书根本不在这台机器上（或不需要）——若 IIS 侧预检也去查证书，CI 上的 --test-config 会
/// 因为"没有生产证书"而失败。因此：
///   Web/IIS 宿主    → 只校验语法，并明确警告"本节点在 IIS 下不生效"；
///   Service 宿主    → 语法 + 真实加载证书，证书缺失即启动前失败。
/// </summary>
public static class TlsConfigValidator
{
    /// <summary>
    /// 校验 <paramref name="tls"/>。
    /// </summary>
    /// <param name="tls">TLS 配置。</param>
    /// <param name="baseDirectory">pfx 相对路径基准目录。</param>
    /// <param name="resolveCertificates">是否真正去加载证书（服务宿主为 true，IIS 宿主为 false）。</param>
    /// <param name="error">首个致命错误。</param>
    /// <param name="warnings">非致命提示（过期证书、不生效的节点等）。</param>
    public static bool Validate(
        GatewayTlsOptions tls,
        string? baseDirectory,
        bool resolveCertificates,
        out string? error,
        out IReadOnlyList<string> warnings)
    {
        var notes = new List<string>();
        warnings = notes;

        if (tls is null)
        {
            error = "Gateway:Tls is null";
            return false;
        }

        if (!tls.Enabled)
        {
            if (tls.Endpoints is { Length: > 0 })
                notes.Add("Gateway:Tls:Endpoints is configured but Enabled=false — endpoints are ignored.");
            error = null;
            return true;
        }

        if (tls.Endpoints is null || tls.Endpoints.Length == 0)
        {
            error = "Gateway:Tls:Enabled=true but no Endpoints configured.";
            return false;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var endpoint in tls.Endpoints)
        {
            var label = String.IsNullOrWhiteSpace(endpoint.Name) ? "(unnamed)" : endpoint.Name;

            if (!TryParseAddress(endpoint.Address, out var ip, out var addressError))
            {
                error = $"Tls endpoint '{label}': {addressError}";
                return false;
            }

            if (endpoint.Port is < 1 or > 65535)
            {
                error = $"Tls endpoint '{label}': Port {endpoint.Port} is out of range (1-65535).";
                return false;
            }

            // Kestrel 自己也会因重复绑定报错，但报错发生在启动瞬间且信息含糊；
            // 在这里提前拦下，能直接指出是哪两条配置撞了。
            if (!seen.Add(ip + ":" + endpoint.Port))
            {
                error = $"Tls endpoint '{label}': duplicate listen address {ip}:{endpoint.Port}.";
                return false;
            }

            var hasDefaultCert = endpoint.Certificate is { IsEmpty: false };
            var sni = endpoint.Sni ?? new Dictionary<string, CertificateReference>();

            if (!TryMapProtocols(endpoint.Protocols, out var protocols, out var protocolError))
            {
                error = $"Tls endpoint '{label}': {protocolError}";
                return false;
            }

            // 明文端点的默认（或显式 Http1AndHttp2）在 Kestrel 里实际只有 HTTP/1.1：
            // 没有 TLS 就没有 ALPN，h2 只能靠 prior knowledge 显式开启。这条提示是为了
            // 拦住"我要在这里跑 gRPC，配了端口却一直 400/连接被重置"的经典误判。
            if (!hasDefaultCert && protocols is HttpProtocols.None or HttpProtocols.Http1AndHttp2)
            {
                notes.Add($"Tls endpoint '{label}': plain-text endpoint serves HTTP/1.1 only "
                          + "(HTTP/2 needs TLS+ALPN, or set Protocols=Http2 for h2c prior knowledge).");
            }

            if (sni.Count > 0)
            {
                if (!hasDefaultCert)
                {
                    error = $"Tls endpoint '{label}': Sni is configured but the default Certificate is empty "
                          + "(requests whose SNI does not match any entry would fail the handshake).";
                    return false;
                }

                foreach (var kv in sni)
                {
                    if (String.IsNullOrWhiteSpace(kv.Key) || kv.Key.Contains("://", StringComparison.Ordinal)
                        || kv.Key.Contains('/') || kv.Key.Contains(':'))
                    {
                        error = $"Tls endpoint '{label}': invalid SNI host name '{kv.Key}' (use a bare host name like gw.example.com).";
                        return false;
                    }

                    if (kv.Value is null || kv.Value.IsEmpty)
                    {
                        error = $"Tls endpoint '{label}': SNI entry '{kv.Key}' has no certificate reference.";
                        return false;
                    }
                }
            }

            if (!hasDefaultCert) continue; // 纯 HTTP 端点，无需加载证书

            if (!resolveCertificates) continue;

            if (!TryResolveForValidation(endpoint.Certificate!, label, baseDirectory, notes, out error))
                return false;

            foreach (var kv in sni)
            {
                if (!TryResolveForValidation(kv.Value, $"{label} (sni {kv.Key})", baseDirectory, notes, out error))
                    return false;
            }
        }

        error = null;
        return true;
    }

    private static bool TryResolveForValidation(
        CertificateReference reference,
        string label,
        string? baseDirectory,
        List<string> notes,
        out string? error)
    {
        if (!CertificateResolver.TryResolve(reference, baseDirectory, out var cert, out var resolveError))
        {
            // 控制台消息只用 ASCII 标点：Windows 控制台默认代码页下非 ASCII 标点会变成乱码，
            // 而这条消息正是运维排查 TLS 时最先看到的一行。
            error = $"Tls endpoint '{label}': {resolveError}";
            return false;
        }

        // 过期证书不阻断启动（与 nginx 一致），但必须在预检里说出来：
        // "能启动"和"浏览器不报警"是两件事。
        if (CertificateResolver.IsExpired(cert!))
            notes.Add($"Tls endpoint '{label}': certificate expired on {cert!.NotAfter:yyyy-MM-dd}.");
        else if (CertificateResolver.IsNotYetValid(cert!))
            notes.Add($"Tls endpoint '{label}': certificate is not valid before {cert!.NotBefore:yyyy-MM-dd} (check system clock).");

        error = null;
        return true;
    }

    /// <summary>
    /// 把配置里的 <c>Protocols</c> 文本翻译成 <see cref="HttpProtocols"/>。
    /// 空值返回 <see cref="HttpProtocols.None"/>——Kestrel 把 None 解释为"沿用全局设置"，
    /// 正好对应"这一项不配"。校验与 Kestrel 绑定共用这一份映射，避免两处各写一遍判定。
    /// </summary>
    public static bool TryMapProtocols(string? protocols, out HttpProtocols value, out string? error)
    {
        error = null;
        value = HttpProtocols.None;

        if (String.IsNullOrWhiteSpace(protocols)) return true;

        switch (protocols.Trim().ToLowerInvariant())
        {
            case "http1": value = HttpProtocols.Http1; return true;
            case "http2": value = HttpProtocols.Http2; return true;
            case "http1andhttp2": value = HttpProtocols.Http1AndHttp2; return true;
            case "http3":
                error = "Protocols=Http3 is not supported (QUIC needs a separate listener and OS support); "
                      + "use Http1AndHttp2 or terminate HTTP/3 at the front-end proxy";
                return false;
            default:
                error = $"invalid Protocols '{protocols}' (use Http1, Http2 or Http1AndHttp2)";
                return false;
        }
    }

    /// <summary>
    /// 解析监听地址：IP 字面量、"*"、"0.0.0.0"（IPv4 任意）、"::"（IPv6 任意，双栈）。
    /// 主机名不允许——Kestrel 监听需要具体地址，写主机名在不同机器上会解析出不同结果。
    /// </summary>
    public static bool TryParseAddress(string? address, out IPAddress ip, out string? error)
    {
        ip = IPAddress.Any;
        error = null;

        if (String.IsNullOrWhiteSpace(address) || address == "*" || address == "0.0.0.0")
            return true;

        var text = address.Trim();
        if (text == "::" || text == "[::]")
        {
            ip = IPAddress.IPv6Any;
            return true;
        }

        if (IPAddress.TryParse(text.Trim('[', ']'), out var parsed))
        {
            ip = parsed;
            return true;
        }

        error = $"invalid listen address '{address}' (use an IP literal, '*' , '0.0.0.0' or '::')";
        return false;
    }
}
