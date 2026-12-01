using System.Net;
using System.Security.Cryptography.X509Certificates;
using DotNet.Yarp.Reverse.Proxy.Gateway.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Hosting;

/// <summary>
/// 把 <c>Gateway:Tls</c> 配置翻译成 Kestrel 的监听端点。
///
/// 为什么先 Prepare 再 ApplyTo，而不是直接在 ConfigureKestrel 回调里读配置：
/// Kestrel 的配置回调在 **服务器启动时** 才执行。若证书路径写错，异常会从
/// <c>RunAsync</c> 里冒出来——而 Windows 服务宿主的 <c>RunAsync</c> 是"不阻塞 + 延续写日志"的，
/// 结果是 SCM 显示"正在运行"、端口却没在听。把证书解析提前到 Build 阶段，
/// 服务才能以"启动失败"的形态被 SCM 与运维看到。
/// </summary>
public sealed class KestrelTransportPlan
{
    private readonly List<KestrelEndpointPlan> _endpoints;

    private KestrelTransportPlan(List<KestrelEndpointPlan> endpoints) => _endpoints = endpoints;

    /// <summary>解析后的端点（已含证书），用于日志与断言。</summary>
    public IReadOnlyList<KestrelEndpointPlan> Endpoints => _endpoints;

    /// <summary>
    /// 解析配置并加载证书。返回 null 表示"本宿主不接管传输层"，继续走 --urls / ASPNETCORE_URLS。
    /// 任何配置错误都会在此抛出（此时还在 StartWork 里，SCM 能看到启动失败）。
    /// </summary>
    public static KestrelTransportPlan? Prepare(GatewayTlsOptions? tls, string contentRoot, Action<string>? log = null)
    {
        if (tls is null || !tls.Enabled)
        {
            log?.Invoke("未启用 Gateway:Tls，Kestrel 监听交给 --urls / ASPNETCORE_URLS");
            return null;
        }

        if (tls.Endpoints is null || tls.Endpoints.Length == 0)
            throw new InvalidOperationException("Gateway:Tls:Enabled=true 但没有配置 Endpoints。");

        var plans = new List<KestrelEndpointPlan>(tls.Endpoints.Length);

        foreach (var endpoint in tls.Endpoints)
        {
            var label = String.IsNullOrWhiteSpace(endpoint.Name) ? "(unnamed)" : endpoint.Name;

            if (!TlsConfigValidator.TryParseAddress(endpoint.Address, out var ip, out var addressError))
                throw new InvalidOperationException($"TLS 端点 '{label}' 配置错误：{addressError}");

            if (endpoint.Port is < 1 or > 65535)
                throw new InvalidOperationException($"TLS 端点 '{label}' 配置错误：端口 {endpoint.Port} 超出 1-65535。");

            if (!TlsConfigValidator.TryMapProtocols(endpoint.Protocols, out var protocols, out var protocolError))
                throw new InvalidOperationException($"TLS 端点 '{label}' 配置错误：{protocolError}");

            // 证书为空 = 该端点只监听 HTTP（常见于 443 由前置 LB 终止、网关只听 80 的部署）。
            X509Certificate2? cert = null;
            if (endpoint.Certificate is { IsEmpty: false })
                cert = CertificateResolver.Resolve(endpoint.Certificate, contentRoot, log);

            var sni = new Dictionary<string, X509Certificate2>(StringComparer.OrdinalIgnoreCase);
            if (endpoint.Sni is { Count: > 0 })
            {
                foreach (var kv in endpoint.Sni)
                {
                    if (kv.Value is null || kv.Value.IsEmpty)
                        throw new InvalidOperationException($"TLS 端点 '{label}'：SNI '{kv.Key}' 没有配置证书引用。");
                    sni[kv.Key] = CertificateResolver.Resolve(kv.Value, contentRoot, log);
                }
            }

            if (sni.Count > 0 && cert is null)
                throw new InvalidOperationException($"TLS 端点 '{label}'：配置了 Sni 但没有默认 Certificate，未命中的主机名会握手失败。");

            var plan = new KestrelEndpointPlan(label, ip, endpoint.Port, cert, sni, protocols);
            plans.Add(plan);
            log?.Invoke("监听端点已配置：" + plan.Describe());
        }

        return new KestrelTransportPlan(plans);
    }

    /// <summary>把解析结果写入 Kestrel。只能在 ConfigureKestrel 回调里调用。</summary>
    public void ApplyTo(KestrelServerOptions kestrel)
    {
        foreach (var endpoint in _endpoints)
        {
            var cert = endpoint.Certificate;
            if (cert is null)
            {
                // 纯 HTTP 端点。Protocols 只在显式配置时才写：Kestrel 把 HttpProtocols.None
                // 解释为"沿用全局设置"，与"这一项不配"语义一致，所以不动它。
                if (endpoint.Protocols == HttpProtocols.None)
                    kestrel.Listen(endpoint.Address, endpoint.Port);
                else
                    kestrel.Listen(endpoint.Address, endpoint.Port, listen => listen.Protocols = endpoint.Protocols);
                continue;
            }

            kestrel.Listen(endpoint.Address, endpoint.Port, listen =>
            {
                if (endpoint.Protocols != HttpProtocols.None) listen.Protocols = endpoint.Protocols;

                listen.UseHttps(https =>
                {
                    https.ServerCertificate = cert;
                    if (endpoint.Sni.Count > 0)
                    {
                        // SNI：按握手时的主机名选证书，等价 nginx 的多 server_name + ssl_certificate。
                        // 未命中回退到默认证书，保证"没列出来的域名"仍有确定的证书，而不是握手直接失败。
                        var sni = endpoint.Sni;
                        https.ServerCertificateSelector = (_, serverName) =>
                            serverName is not null && sni.TryGetValue(serverName, out var selected) ? selected : cert;
                    }
                });
            });
        }
    }
}

/// <summary>单个已解析的监听端点。</summary>
public sealed class KestrelEndpointPlan
{
    internal KestrelEndpointPlan(
        string name,
        IPAddress address,
        int port,
        X509Certificate2? certificate,
        IReadOnlyDictionary<string, X509Certificate2> sni,
        HttpProtocols protocols)
    {
        Name = name;
        Address = address;
        Port = port;
        Certificate = certificate;
        Sni = sni;
        Protocols = protocols;
    }

    public string Name { get; }
    public IPAddress Address { get; }
    public int Port { get; }

    /// <summary>该端点允许的协议；<see cref="HttpProtocols.None"/> 表示沿用 Kestrel 默认。</summary>
    public HttpProtocols Protocols { get; }

    /// <summary>默认证书；null 表示该端点是 HTTP。</summary>
    public X509Certificate2? Certificate { get; }

    /// <summary>SNI 主机名 → 证书。</summary>
    public IReadOnlyDictionary<string, X509Certificate2> Sni { get; }

    /// <summary>URL 形态（用于日志，IPv6 需要方括号）。</summary>
    public string Url => (Certificate is null ? "http://" : "https://")
        + (Address.Equals(IPAddress.IPv6Any) ? "[::]" : Address.ToString())
        + ":" + Port;

    /// <summary>人类可读描述，不含任何私密信息。</summary>
    public string Describe()
    {
        var text = $"{Url} ({Name})";
        if (Certificate is null) text += " — 纯 HTTP"; else text += " — " + CertificateResolver.Describe(Certificate);
        if (Protocols != HttpProtocols.None) text += $"，协议 {Protocols}";
        if (Sni.Count > 0) text += $"，SNI {Sni.Count} 个：" + String.Join(", ", Sni.Keys);
        return text;
    }
}
