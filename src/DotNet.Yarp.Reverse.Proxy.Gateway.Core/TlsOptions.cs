namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// Kestrel 监听端点与 TLS 配置（对应 appsettings.json 的 "Gateway:Tls" 节点）。
///
/// 只在「自己接管传输层」的宿主里生效——即 Windows 服务宿主（Gateway.Service）。
/// IIS/ANCM 托管时 TLS 由 IIS 终止，本节点被忽略（--test-config 会给出警告，不会假装生效）。
///
/// 设计取舍：配置项放在 "Gateway" 下而不是 "Kestrel"，是为了让一份 appsettings.json
/// 同时描述治理与监听，且两个宿主共用同一个文件时行为可预期（由宿主决定是否消费）。
/// </summary>
public class GatewayTlsOptions
{
    /// <summary>
    /// 是否由本进程接管 Kestrel 监听。默认 false：继续按 --urls / ASPNETCORE_URLS 监听，
    /// 保持既有部署（IIS 与前台直跑）行为完全不变。
    /// 为 true 时 <see cref="Endpoints"/> 成为唯一监听来源，--urls 会被忽略。
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>监听端点列表。每项既可监听 HTTP（不配证书），也可监听 HTTPS（配证书）。</summary>
    public TlsEndpointOptions[] Endpoints { get; set; } = Array.Empty<TlsEndpointOptions>();
}

/// <summary>单个监听端点。</summary>
public class TlsEndpointOptions
{
    /// <summary>端点名称，仅用于日志与排障。</summary>
    public string Name { get; set; } = "https";

    /// <summary>
    /// 监听地址：IP 字面量、"*"、"0.0.0.0"（IPv4 任意）或 "::"（IPv6 任意，双栈）。
    /// 默认 0.0.0.0（只监听 IPv4；需要 IPv6 请再加一条 "::" 端点）。
    /// </summary>
    public string Address { get; set; } = "0.0.0.0";

    /// <summary>监听端口，如 443 / 80。</summary>
    public int Port { get; set; } = 443;

    /// <summary>
    /// 该端点允许的协议：<c>Http1</c> / <c>Http2</c> / <c>Http1AndHttp2</c>，留空表示用 Kestrel 默认。
    ///
    /// 为什么需要它：明文端点（不配证书）在 Kestrel 里只能协商 HTTP/1.1——没有 ALPN 就没有
    /// 协议协商，默认的 Http1AndHttp2 实际退化成 Http1。gRPC 只走 HTTP/2，要承载它必须
    /// 显式写 <c>Http2</c>，此时客户端用"prior knowledge"直连（发送 h2 前导帧），
    /// 等价 nginx 的 <c>listen 8080 http2</c>。典型拓扑是前置 LB 终止 TLS、回源 h2c。
    ///
    /// TLS 端点默认已通过 ALPN 协商 h2，通常不用配；配成 <c>Http2</c> 可禁止客户端降级到 1.1。
    /// </summary>
    public string Protocols { get; set; } = "";

    /// <summary>
    /// 默认证书。留空表示该端点是纯 HTTP（不启用 TLS）。
    /// </summary>
    public CertificateReference Certificate { get; set; } = new();

    /// <summary>
    /// 可选 SNI 证书映射：主机名 → 证书。用于同一端口（如 443）承载多个域名，
    /// 等价 nginx 的多个 server_name + ssl_certificate。
    /// 未命中的主机名回退到 <see cref="Certificate"/>。
    /// </summary>
    public Dictionary<string, CertificateReference> Sni { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// 证书引用：两种来源，证书存储优先、pfx 文件兜底。
///
/// 生产首选证书存储（LocalMachine/My）：私钥不落地到应用目录，由 Windows 统一授权与轮换，
/// 运维换证书不需要改配置、不需要重启（重启后自然读到新证书）。
/// pfx 文件适合便携部署与容器，但私钥会随发布产物扩散，需自行管控文件权限。
/// </summary>
public class CertificateReference
{
    /// <summary>
    /// 证书存储查找条件一：主题。支持 "CN=gw.example.com" 形式，或直接写主机名（按 SAN/CN 匹配）。
    /// </summary>
    public string Subject { get; set; } = String.Empty;

    /// <summary>
    /// 证书存储查找条件二：指纹（SHA-1 十六进制，可带空格）。指纹最精确，适合证书轮换时锁定唯一一张。
    /// 与 <see cref="Subject"/> 同时配置时以指纹为准。
    /// </summary>
    public string Thumbprint { get; set; } = String.Empty;

    /// <summary>存储名：My / Root / CA / TrustedPeople 等，默认 My。</summary>
    public string StoreName { get; set; } = "My";

    /// <summary>存储位置：LocalMachine（服务模式推荐）或 CurrentUser，默认 LocalMachine。</summary>
    public string StoreLocation { get; set; } = "LocalMachine";

    /// <summary>pfx/pkcs12 文件路径。相对路径按 appsettings.json 所在目录解析。</summary>
    public string PfxPath { get; set; } = String.Empty;

    /// <summary>
    /// pfx 口令。支持 <c>${ENV_NAME}</c> 引用环境变量，**不要把明文口令提交进仓库**。
    /// 环境变量未设置时会直接报错，而不是拿空口令去猜。
    /// </summary>
    public string PfxPassword { get; set; } = String.Empty;

    /// <summary>是否未配置任何来源（此时端点按纯 HTTP 监听）。</summary>
    public bool IsEmpty =>
        String.IsNullOrWhiteSpace(Subject)
        && String.IsNullOrWhiteSpace(Thumbprint)
        && String.IsNullOrWhiteSpace(PfxPath);

    /// <summary>用于日志的描述（绝不包含口令）。</summary>
    public override string ToString()
    {
        if (!String.IsNullOrWhiteSpace(Thumbprint)) return $"{StoreLocation}/{StoreName} thumbprint={Thumbprint.Trim()}";
        if (!String.IsNullOrWhiteSpace(Subject)) return $"{StoreLocation}/{StoreName} subject={Subject}";
        if (!String.IsNullOrWhiteSpace(PfxPath)) return "file:" + PfxPath;
        return "(none)";
    }
}

/// <summary>停止时的连接排空窗口（对应 "Gateway:Shutdown" 节点）。</summary>
public class ShutdownOptions
{
    /// <summary>排空窗口上限（秒）。超过按上限处理，避免配置笔误导致服务停不下来。</summary>
    public const int MaxDrainSeconds = 600;

    /// <summary>
    /// 停止时等待在途请求/长连接自然结束的秒数，默认 30。
    /// 0 表示立刻停止（会硬断正在传输的响应，仅建议用于无长连接的纯 API）。
    /// </summary>
    public int DrainSeconds { get; set; } = 30;

    /// <summary>排空窗口（已做 0..600 夹取），供 HostOptions.ShutdownTimeout 与 ServiceBase.StopWork 共用。</summary>
    public TimeSpan DrainTimeout => TimeSpan.FromSeconds(ClampDrainSeconds(DrainSeconds));

    /// <summary>把配置值夹取到合法区间。</summary>
    public static int ClampDrainSeconds(int seconds)
    {
        if (seconds < 0) return 0;
        return seconds > MaxDrainSeconds ? MaxDrainSeconds : seconds;
    }
}
