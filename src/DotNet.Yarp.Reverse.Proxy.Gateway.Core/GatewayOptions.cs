using Microsoft.AspNetCore.Http;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// 网关自研治理组件的配置绑定（对应 appsettings.json 的 "Gateway" 节点）。
/// 仅使用 .NET 配置绑定（Microsoft.Extensions.Configuration），属于 BCL/框架自带能力。
/// </summary>
public class GatewayOptions
{
    public RateLimitOptions RateLimit { get; set; } = new();
    public CorsOptions Cors { get; set; } = new();
    public AuthOptions Auth { get; set; } = new();
    public CacheOptions Cache { get; set; } = new();
    public SecurityOptions Security { get; set; } = new();
    public LocationRewriteOptions LocationRewrite { get; set; } = new();
    public ProxyLoggingOptions ProxyLogging { get; set; } = new();
    public IpFilterOptions IpFilter { get; set; } = new();
    public RequestSizeOptions RequestSize { get; set; } = new();
    public RetryOptions Retry { get; set; } = new();
    public CircuitBreakerOptions CircuitBreaker { get; set; } = new();
    public SecurityHeadersOptions SecurityHeaders { get; set; } = new();
    public MetricsOptions Metrics { get; set; } = new();
    public HttpTimeoutOptions HttpTimeout { get; set; } = new();
    public AdminOptions Admin { get; set; } = new();
    /// <summary>nginx 兼容访问日志（combined/common 格式 + 文件轮转）。</summary>
    public NginxAccessLogOptions NginxAccessLog { get; set; } = new();
    /// <summary>请求链路 ID（X-Request-ID），贯穿所有日志便于排障。</summary>
    public CorrelationIdOptions CorrelationId { get; set; } = new();
    /// <summary>全局并发连接上限（等价 nginx limit_conn），保护后端不被并发打爆。</summary>
    public ConcurrencyLimitOptions ConcurrencyLimit { get; set; } = new();
    /// <summary>Kestrel 监听端点与 TLS（仅 Windows 服务宿主消费；IIS 由 IIS 终止 TLS）。</summary>
    public GatewayTlsOptions Tls { get; set; } = new();
    /// <summary>停止时的连接排空窗口（kestrel 优雅停机 + 服务 StopWork 共用）。</summary>
    public ShutdownOptions Shutdown { get; set; } = new();
    /// <summary>响应压缩（对应 nginx gzip / gzip_min_length / gzip_types）。</summary>
    public CompressionOptions Compression { get; set; } = new();
    /// <summary>WAF 威胁检测（移植自 NewLife.Cube 的内置特征库，零 NuGet 依赖）。</summary>
    public WafOptions Waf { get; set; } = new();
}

/// <summary>
/// 响应压缩配置（对应 nginx 的 gzip、gzip_min_length、gzip_types、gzip_comp_level）。
/// 框架自带的 ResponseCompression 没有"最小体积"概念，因此由 ThresholdResponseCompressionMiddleware 自行实现。
/// </summary>
public class CompressionOptions
{
    /// <summary>是否启用响应压缩。默认开启（等价 nginx gzip on）。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>HTTPS 下是否也压缩（框架默认 false，这里默认 true，避免 http/https 行为不一致）。</summary>
    public bool EnableForHttps { get; set; } = true;

    /// <summary>
    /// 最小压缩体积（字节），对应 nginx gzip_min_length，默认 1024。
    /// 小于该值的响应直接透传——几百字节的 JSON 压缩后往往更大，还白付一次 gzip 初始化成本。
    /// 设为 0 表示不设阈值（一律压缩，等价框架默认行为）。
    /// </summary>
    public int MinimumBodyBytes { get; set; } = 1024;

    /// <summary>
    /// 压缩级别：Fastest（默认）/ Optimal / NoCompression，net7+ 还可用 SmallestSize。
    /// 网关属于吞吐型中间件，默认 Fastest：压缩率略低但 CPU 约为 Optimal 的一半。
    /// </summary>
    public string Level { get; set; } = "Fastest";

    /// <summary>
    /// 可压缩的 MIME 类型（按 media type 精确匹配，忽略大小写；带 charset 的部分会被剥离）。
    /// 注意 text/event-stream（SSE）刻意不在默认列表中：它是增量推送的长连接，压缩会让首字节延迟变得不可控。
    /// </summary>
    public string[] MimeTypes { get; set; } = DefaultMimeTypes;

    /// <summary>默认可压缩类型，对齐框架 ResponseCompressionDefaults 并略作补充。</summary>
    public static readonly string[] DefaultMimeTypes =
    {
        // 文本
        "text/plain", "text/css", "text/html", "text/xml", "text/json",
        "text/javascript", "text/markdown", "text/csv",
        // 结构化数据
        "application/json", "application/xml", "application/ld+json",
        "application/manifest+json", "application/problem+json",
        // 脚本与前端资源
        "application/javascript", "application/x-javascript", "application/xhtml+xml",
        // 其它常见可压缩资源
        "application/wasm", "image/svg+xml", "application/rtf"
    };
}

/// <summary>
/// 全局并发上限配置（对应 nginx 的 limit_conn / limit_conn_zone）。
/// 限制"同时在途"的请求数（不是速率），用于后端承压保护：后端慢时并发堆积会被闸门挡在入口。
/// 纯 BCL 实现（Interlocked CAS 计数），零第三方 NuGet。
/// </summary>
public class ConcurrencyLimitOptions
{
    /// <summary>是否启用并发上限。默认关闭，避免改变既有部署行为。</summary>
    public bool Enabled { get; set; }

    /// <summary>允许的最大在途请求数。默认 100（近似 nginx limit_conn 的 zone 大小）。</summary>
    public int MaxConcurrent { get; set; } = 100;

    /// <summary>
    /// 超额请求是否排队等待空位（平滑模式，类似 nginx limit_conn 的排队语义）。
    /// 默认 false：超额立即拒绝；true 时最多等待 MaxWaitMs 毫秒，仍无空位才拒绝。
    /// </summary>
    public bool WaitEnabled { get; set; }

    /// <summary>排队模式下最长等待毫秒数，默认 1000。超过则拒绝。</summary>
    public int MaxWaitMs { get; set; } = 1000;

    /// <summary>拒绝时返回的 HTTP 状态码，默认 503 Service Unavailable（对齐 nginx limit_conn 默认行为）。</summary>
    public int StatusCode { get; set; } = StatusCodes.Status503ServiceUnavailable;
}

/// <summary>
/// 请求链路 ID 配置（对应 appsettings.json 的 "Gateway:CorrelationId" 节点）。
/// 生成或透传一个 ID，写入 HttpContext.Items、AsyncLocal 与响应头，贯穿代理日志/访问日志/XTrace。
/// 纯 BCL 实现，零第三方 NuGet。
/// </summary>
public class CorrelationIdOptions
{
    /// <summary>是否启用链路 ID。默认开启。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>请求头 / 响应头名称，默认 X-Request-ID。</summary>
    public string HeaderName { get; set; } = "X-Request-ID";

    /// <summary>是否把 ID 回写到响应头，便于客户端据此追踪。默认开启。</summary>
    public bool EchoResponseHeader { get; set; } = true;

    /// <summary>
    /// 是否信任并透传客户端传入的 ID。默认开启（便于跨服务串联）。
    /// 关闭时总是为新请求生成新 ID。无论开关，非法 ID（超长/含控制字符）都会被拒绝并重新生成。
    /// </summary>
    public bool TrustIncoming { get; set; } = true;
}

public class RateLimitOptions
{
    /// <summary>每分钟允许的请求数（令牌补充速率）。对应 nginx 的 limit_req rate。</summary>
    public int PerMinute { get; set; } = 600;

    /// <summary>
    /// 桶容量（允许的瞬时突发积压令牌数，对应 nginx limit_req burst）。
    /// 0 或小于 PerMinute 时取 PerMinute（无额外突发，等价原行为）；
    /// 大于 PerMinute 时允许瞬时突发（如 PerMinute=60、Burst=120 允许瞬时 120 后按 1/s 平滑）。
    /// </summary>
    public int Burst { get; set; }

    /// <summary>
    /// 平滑模式（对应 nginx limit_req delay / nodelay）。
    /// 为 true 时，超额请求最多等待 MaxDelayMs 毫秒放行（平滑排队）而非立即拒绝；
    /// 等待仍超限才返回 429。默认 false：超限立即 429。
    /// </summary>
    public bool DelayEnabled { get; set; }

    /// <summary>平滑模式下允许的最大等待时长（毫秒），默认 1000。超过则拒绝。</summary>
    public int MaxDelayMs { get; set; } = 1000;

    /// <summary>
    /// 是否按客户端 IP 分桶限流（对应 nginx limit_req 默认按 remote_addr 计 key）。
    /// 开启后每个 IP 独立配额，防止单客户端打满全局额度；关闭则退回全局共享令牌桶。
    /// </summary>
    public bool PerIp { get; set; } = true;

    /// <summary>按 IP 分桶的桶数量上限，防止内存无限增长（超出后回退到全局桶）。</summary>
    public int MaxIpBuckets { get; set; } = 10000;

    /// <summary>IP 桶空闲回收时间（分钟）。超过该时长无访问的 IP 桶将被惰性清理。</summary>
    public int BucketIdleMinutes { get; set; } = 30;
}

public class CorsOptions
{
    /// <summary>允许的来源列表；为空表示放行任意来源（*）。</summary>
    public string[] AllowedOrigins { get; set; } = Array.Empty<string>();

    public string[] AllowedMethods { get; set; } = { "GET", "POST", "PUT", "DELETE", "OPTIONS" };

    public string[] AllowedHeaders { get; set; } = { "Content-Type", "Authorization", "X-Api-Key" };
}

public class AuthOptions
{
    /// <summary>是否开启简易 API Key 校验（等价于 nginx 的 auth_request 轻量版）。</summary>
    public bool Required { get; set; }

    /// <summary>合法的 Key 集合（生产环境建议从配置中心/密钥库读取，勿硬编码）。</summary>
    public string[] Keys { get; set; } = Array.Empty<string>();

    /// <summary>JWT Bearer 认证配置（自研纯 BCL 校验，支持 HS256 / RS256）。</summary>
    public JwtOptions Jwt { get; set; } = new();
}

/// <summary>JWT Bearer 认证配置（对应 Kong jwt 插件 / nginx plus JWT 校验）。</summary>
public class JwtOptions
{
    /// <summary>是否启用 JWT 校验。启用后请求必须携带合法的 `Authorization: Bearer &lt;token&gt;`。</summary>
    public bool Enabled { get; set; }

    /// <summary>HS256 对称密钥。编码由 <see cref="SecretEncoding"/> 决定。</summary>
    public string Secret { get; set; } = string.Empty;

    /// <summary>
    /// HS256 密钥编码：auto（默认，含 '='/'+'/'/' 时按 Base64，否则按 UTF-8）/ utf8 / base64。
    /// 建议生产显式配置，避免纯字母数字密钥被误判为 Base64。
    /// </summary>
    public string SecretEncoding { get; set; } = "auto";

    /// <summary>RS256 公钥 PEM（含 -----BEGIN PUBLIC KEY----- 头尾，或裸 Base64 SubjectPublicKeyInfo）。</summary>
    public string PublicKeyPem { get; set; } = string.Empty;

    /// <summary>可选：配置后校验 token 的 iss 声明。</summary>
    public string Issuer { get; set; } = string.Empty;

    /// <summary>可选：配置后校验 token 的 aud 声明。</summary>
    public string Audience { get; set; } = string.Empty;

    /// <summary>时间偏移容差（秒），默认 60。</summary>
    public int ClockSkewSeconds { get; set; } = 60;

    /// <summary>是否强制要求 exp 声明（默认 true，无 exp 视为无效）。</summary>
    public bool RequireExpiry { get; set; } = true;

    /// <summary>校验通过后透传给后端的用户标识头（默认取 sub 声明，头名 X-Jwt-Sub）。</summary>
    public string ClaimsHeader { get; set; } = "X-Jwt-Sub";

    /// <summary>密钥解析缓存（按配置值惰性建立；热重载改值后自动重建）。</summary>
    internal readonly JwtKeyCache KeyCache = new();
}

public class CacheOptions
{
    /// <summary>是否启用响应缓存（对应 nginx proxy_cache；默认关闭，按站点显式开启）。</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>响应缓存默认 TTL（秒）。</summary>
    public int DefaultTtlSeconds { get; set; } = 30;

    /// <summary>缓存条目上限（防止缓存投毒导致内存膨胀，超出后不再写入新缓存）。</summary>
    public int MaxCacheEntries { get; set; } = 10000;

    /// <summary>可缓存的状态码（默认仅 200）。</summary>
    public int[] CacheableStatusCodes { get; set; } = { StatusCodes.Status200OK };
}

/// <summary>扩展名黑名单拦截配置（对应 Gitee 的 SecurityConfig / AspxBlocker）。</summary>
public class SecurityOptions
{
    /// <summary>是否启用扩展名黑名单拦截。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>被拦截的扩展名列表（可带或不带点，如 ".aspx" 或 "aspx"）。</summary>
    public string[] BlockedExtensions { get; set; } =
        { "aspx", "asp", "php", "jsp", "asa", "asax", "ashx", "axd", "config" };

    /// <summary>拦截时返回的 HTTP 状态码（默认 403 Forbidden）。</summary>
    public int StatusCode { get; set; } = StatusCodes.Status403Forbidden;
}

/// <summary>Location 改写单条规则（Match 前缀 -> Replace 前缀）。</summary>
public class LocationRewriteRule
{
    /// <summary>要匹配的后端 origin 前缀，如 "http://localhost:5101"。</summary>
    public string Match { get; set; } = string.Empty;

    /// <summary>替换为的公网入口前缀，如 "https://gw.example.com"。</summary>
    public string Replace { get; set; } = string.Empty;
}

/// <summary>重定向 Location 改写配置（对应 Gitee 的 LocationRewrite / nginx proxy_redirect）。</summary>
public class LocationRewriteOptions
{
    /// <summary>是否启用 Location 改写。</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// 为 true 时，将后端绝对 Location 的 origin 直接替换为请求自身的 scheme://host
    /// （等价 nginx `proxy_redirect default`）。相对路径 Location 不会受影响。
    /// </summary>
    public bool UseRequestHostAsPublic { get; set; } = true;

    /// <summary>
    /// 仅改写同主机或内网/回环/单标签主机的绝对 Location，外部域名（如 OAuth 跳转）保持原样。
    /// 默认 true；设为 false 恢复"所有绝对 Location 都替换为请求主机"的旧行为。
    /// </summary>
    public bool RestrictToInternalOrigins { get; set; } = true;

    /// <summary>显式前缀替换规则（Match -> Replace），首个匹配生效。UseRequestHostAsPublic 为 false 或需固定映射时使用。</summary>
    public LocationRewriteRule[] Rules { get; set; } = Array.Empty<LocationRewriteRule>();
}

/// <summary>
/// 代理请求/响应详情日志配置（对应 Gitee 的 ProxyLoggingMiddleware）。
/// 默认只记录方法、URL、客户端 IP、状态码、耗时这些"零成本元数据"；
/// 请求头/请求体/响应体三个高开销开关一律默认关闭。
/// </summary>
public class ProxyLoggingOptions
{
    /// <summary>是否启用代理日志。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>请求体/响应体读取上限（字节）。超过此大小的文本体将被截断，二进制体不读取。默认 64KB。</summary>
    public int MaxBodyBytes { get; set; } = 64 * 1024;

    /// <summary>是否记录请求头（默认关闭，避免日志过噪）。</summary>
    public bool LogRequestHeaders { get; set; }

    /// <summary>
    /// 是否记录请求体（默认关闭）。
    /// 开启后每个请求都要 EnableBuffering 并完整读一遍请求体（ArrayPool 复用，但仍是额外一次拷贝 + UTF-8 解码 + 日志落盘），
    /// 高 QPS 下这是纯 CPU 与 I/O 开销；而且请求体常含口令/身份证/银行卡等敏感字段，默认落日志本身就是合规风险。
    /// 排障时按需开启，建议配合 BodyLogRules 只对指定路径 + 状态码开启，而不是全局打开。
    /// </summary>
    public bool LogRequestBody { get; set; }

    /// <summary>
    /// 是否记录响应体（默认关闭）。
    /// 注意：开启后用 MemoryStream 接管 Response.Body，等于给每个响应加一层全量内存缓冲
    /// （大响应同时压内存与首字节延迟），故与 LogRequestBody 一样默认关闭。
    /// </summary>
    public bool LogResponseBody { get; set; }

    /// <summary>忽略规则：命中这些状态码的请求不写日志（减少噪声，例如填入 304 可忽略缓存命中）。</summary>
    public int[] IgnoreStatusCodes { get; set; } = Array.Empty<int>();

    /// <summary>
    /// 是否以单行 JSON 格式输出代理日志（便于 ELK / Loki 采集）。
    /// 默认 false：保持人类可读的多行文本格式。
    /// </summary>
    public bool Json { get; set; }

    /// <summary>
    /// 细粒度请求体日志规则（对应 GoReverseProxy 的 BodyLogRules）。
    /// 非空时仅"路径包含 PathContains 且状态码命中 StatusCodes"的请求记录请求体；
    /// 为空时按全局 LogRequestBody 开关记录。PathContains 忽略大小写，StatusCodes 为空表示任意状态码。
    /// </summary>
    public BodyLogRule[] BodyLogRules { get; set; } = Array.Empty<BodyLogRule>();
}

/// <summary>请求体日志规则：路径包含 + 状态码组合。</summary>
public class BodyLogRule
{
    /// <summary>路径需包含的子串（忽略大小写），如 "/api/login"。</summary>
    public string PathContains { get; set; } = string.Empty;

    /// <summary>命中的状态码列表；为空表示任意状态码。</summary>
    public int[] StatusCodes { get; set; } = Array.Empty<int>();
}

/// <summary>IP 黑白名单拦截配置（对应 nginx 的 allow / deny 指令）。</summary>
public class IpFilterOptions
{
    /// <summary>是否启用 IP 过滤。</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// 白名单（CIDR 或单 IP，如 "10.0.0.0/8"、"192.168.1.1"、"::1"）。
    /// 非空时仅放行名单内来源；空表示不启用白名单。
    /// </summary>
    public string[] Allow { get; set; } = Array.Empty<string>();

    /// <summary>黑名单（CIDR 或单 IP）。命中即拒绝；黑名单优先于白名单。</summary>
    public string[] Deny { get; set; } = Array.Empty<string>();

    /// <summary>拦截时返回的 HTTP 状态码（默认 403 Forbidden）。</summary>
    public int StatusCode { get; set; } = StatusCodes.Status403Forbidden;
}

/// <summary>请求体大小限制配置（对应 nginx 的 client_max_body_size）。</summary>
public class RequestSizeOptions
{
    /// <summary>是否启用请求体大小限制。</summary>
    public bool Enabled { get; set; }

    /// <summary>允许的最大请求体大小（字节）。默认 10MB。</summary>
    public long MaxBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>超限时返回的 HTTP 状态码（默认 413 Payload Too Large）。</summary>
    public int StatusCode { get; set; } = StatusCodes.Status413PayloadTooLarge;
}

/// <summary>失败重试配置（对应 nginx 的 proxy_next_upstream）。</summary>
public class RetryOptions
{
    /// <summary>是否启用失败重试。</summary>
    public bool Enabled { get; set; }

    /// <summary>最多重试次数（不含首次请求），默认 1 次，防风暴。</summary>
    public int MaxRetries { get; set; } = 1;

    /// <summary>可重试的响应状态码（默认 502/504：网关连接失败、上游超时类）。</summary>
    public int[] RetryableStatusCodes { get; set; } = { StatusCodes.Status502BadGateway, StatusCodes.Status504GatewayTimeout };

    /// <summary>是否在转发异常（连接失败/超时抛错）时重试。默认开启。</summary>
    public bool RetryOnConnectionError { get; set; } = true;

    /// <summary>是否对 500 内部错误也重试（默认关闭，500 一般代表后端业务异常，重试意义有限）。</summary>
    public bool RetryOnHttp500 { get; set; }
}

/// <summary>熔断/降级配置（对应 Ocelot QoS、Kong 熔断插件、nginx plus 被动健康检查升级版）。</summary>
public class CircuitBreakerOptions
{
    /// <summary>是否启用熔断。</summary>
    public bool Enabled { get; set; }

    /// <summary>连续失败达到该次数后熔断打开（Closed -> Open）。</summary>
    public int FailureThreshold { get; set; } = 5;

    /// <summary>熔断打开持续时间（秒），到期后进入半开状态放行探测请求。</summary>
    public int OpenSeconds { get; set; } = 30;

    /// <summary>半开状态允许同时放行的探测请求数。</summary>
    public int HalfOpenMaxRequests { get; set; } = 1;

    /// <summary>视为"失败"的响应状态码（默认 5xx）。</summary>
    public int[] FailureStatusCodes { get; set; } =
        { StatusCodes.Status500InternalServerError, StatusCodes.Status502BadGateway,
          StatusCodes.Status503ServiceUnavailable, StatusCodes.Status504GatewayTimeout };

    /// <summary>熔断打开时返回的 HTTP 状态码（默认 503 Service Unavailable）。</summary>
    public int StatusCode { get; set; } = StatusCodes.Status503ServiceUnavailable;
}

/// <summary>安全响应头配置（对应各网关的安全头插件，如 SecurityHeaders）。</summary>
public class SecurityHeadersOptions
{
    /// <summary>是否启用安全响应头。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>X-Frame-Options 值（空字符串 = 不添加）。</summary>
    public string XFrameOptions { get; set; } = "SAMEORIGIN";

    /// <summary>X-Content-Type-Options 值（空字符串 = 不添加）。</summary>
    public string XContentTypeOptions { get; set; } = "nosniff";

    /// <summary>Referrer-Policy 值（空字符串 = 不添加）。</summary>
    public string ReferrerPolicy { get; set; } = "strict-origin-when-cross-origin";

    /// <summary>Content-Security-Policy 值（空字符串 = 不添加；按需配置，如 "default-src 'self'"）。</summary>
    public string ContentSecurityPolicy { get; set; } = string.Empty;

    /// <summary>X-Permitted-Cross-Domain-Policies 值（空字符串 = 不添加）。</summary>
    public string XPermittedCrossDomainPolicies { get; set; } = "none";
}

/// <summary>监控指标配置（自研 /metrics 与 /health 端点，Prometheus 文本格式）。</summary>
public class MetricsOptions
{
    /// <summary>是否启用监控指标端点。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Prometheus 指标端点路径，默认 /metrics。</summary>
    public string MetricsPath { get; set; } = "/metrics";

    /// <summary>存活探针路径，默认 /health。</summary>
    public string HealthPath { get; set; } = "/health";

    /// <summary>是否按路径前缀打标（会引入高基数标签，默认关闭）。</summary>
    public bool IncludePathLabels { get; set; }

    /// <summary>
    /// 路径标签数量上限，防止扫描器/随机 token 把标签表撑到无界（默认 1000）。
    /// 超出后新前缀统一计入 path="other"，总量不丢；上限是近似值（并发下可能多出几个条目）。
    /// </summary>
    public int MaxPathLabels { get; set; } = 1000;
}

/// <summary>上游超时控制配置（对应 nginx 的 proxy_connect_timeout / proxy_read_timeout）。</summary>
public class HttpTimeoutOptions
{
    /// <summary>是否启用超时控制。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>到后端的 TCP 连接超时（秒），默认 10。通过 SocketsHttpHandler.ConnectTimeout 生效。</summary>
    public int ConnectSeconds { get; set; } = 10;
}

/// <summary>管理状态端点配置（轻量管理 API）。</summary>
public class AdminOptions
{
    /// <summary>是否启用管理端点。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>运行状态 JSON 摘要路径，默认 /admin/status。</summary>
    public string Path { get; set; } = "/admin/status";

    /// <summary>
    /// 是否启用只读状态页（人看得懂的 HTML，浏览器端轮询 Path 取数）。默认开启。
    /// 页面本身不含任何数据，远端访问时能看到的信息量由 Path 端点的脱敏规则决定。
    /// </summary>
    public bool DashboardEnabled { get; set; } = true;

    /// <summary>只读状态页路径，默认 /admin。</summary>
    public string DashboardPath { get; set; } = "/admin";

    /// <summary>是否启用配置热重载端点（POST，仅 localhost 可调用）。</summary>
    public bool ReloadEnabled { get; set; } = true;

    /// <summary>配置热重载端点路径，默认 /admin/reload。</summary>
    public string ReloadPath { get; set; } = "/admin/reload";

    /// <summary>
    /// 配置快照 / 回滚 / 审计。默认开启：每次成功热重载前留档上一版已生效配置，
    /// 校验拦截时只记审计。快照正文是配置副本（可能含敏感项），务必按配置文件同等等级保护目录。
    /// </summary>
    public ConfigAuditOptions ConfigAudit { get; set; } = new();

    /// <summary>配置审计相关管理端点是否随 Admin 一起启用（仍各自要求 localhost）。默认 true。</summary>
    public bool ConfigAuditEndpointsEnabled { get; set; } = true;

    /// <summary>快照列表端点路径，默认 /admin/snapshots。</summary>
    public string SnapshotsPath { get; set; } = "/admin/snapshots";

    /// <summary>审计记录端点路径，默认 /admin/audit。</summary>
    public string AuditPath { get; set; } = "/admin/audit";

    /// <summary>回滚端点路径（POST，仅 localhost），默认 /admin/rollback。</summary>
    public string RollbackPath { get; set; } = "/admin/rollback";
}

/// <summary>配置快照 / 回滚审计选项（Admin:ConfigAudit）。</summary>
public class ConfigAuditOptions
{
    /// <summary>是否启用快照与审计。默认 true。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 快照目录。留空 = 配置文件同目录下的 .gateway-snapshots；可给绝对路径或相对配置文件目录的路径。
    /// </summary>
    public string? Directory { get; set; }

    /// <summary>最多保留的快照份数，默认 10，硬上限 100。</summary>
    public int MaxSnapshots { get; set; } = 10;

    /// <summary>审计日志最多保留的行数，默认 500，硬上限 2000。</summary>
    public int MaxAuditEntries { get; set; } = 500;

    /// <summary>单条审计里最多保留的 diff 行数，默认 50。</summary>
    public int MaxDiffLines { get; set; } = 50;
}

/// <summary>
/// WAF 威胁检测配置（Gateway:Waf）。移植自 NewLife.Cube 的安全模式与内置特征库思路，
/// 但未引用其 NuGet 包；检测核心为纯 BCL 实现。
///
/// 安全模式（Mode）：0=关闭；1=观察（只记录不拦截）；2=拦截（Level≥2 返回拦截响应）；
/// 3=自动（默认观察，同 IP 在窗口内累计攻击达标后封禁，大范围攻击时全局临时收紧）。
/// 注意：反向代理场景下请求体读取需要缓冲，会破坏 SSE / WebSocket / gRPC 流式语义，
/// 因此 ScanBody 默认关闭；确需开启时应只针对小体积表单类接口。
/// </summary>
public class WafOptions
{
    /// <summary>是否启用 WAF。默认关闭，避免改变既有部署行为（与其余治理项一致）。</summary>
    public bool Enabled { get; set; }

    /// <summary>安全模式：0 关闭 / 1 观察 / 2 拦截 / 3 自动。默认 2（拦截）。</summary>
    public int Mode { get; set; } = 2;

    /// <summary>是否扫描 URL（含查询串）。默认开启，零成本。</summary>
    public bool ScanUrl { get; set; } = true;

    /// <summary>
    /// 是否扫描请求体。默认关闭：读取请求体会缓冲并破坏 SSE/WS/gRPC 流式，
    /// 且请求体可能含敏感数据。开启后仅扫描文本类型且体积 ≤ MaxBodyBytes 的请求。
    /// </summary>
    public bool ScanBody { get; set; }

    /// <summary>请求体扫描上限（字节），默认 8192；硬上限 65536，超限直接跳过。</summary>
    public int MaxBodyBytes { get; set; } = 8192;

    /// <summary>拦截时返回的 HTTP 状态码，默认 403。</summary>
    public int StatusCode { get; set; } = StatusCodes.Status403Forbidden;

    /// <summary>拦截时返回的响应体文本，默认一句通用提示（不回显命中特征，避免信息泄露）。</summary>
    public string BlockContent { get; set; } = "Forbidden";

    /// <summary>是否把命中片段写入日志。默认关闭，避免敏感请求体内容落盘。</summary>
    public bool LogSnippet { get; set; }

    /// <summary>
    /// 豁免路径前缀（逗号分隔，支持 * 通配符）。命中者完全跳过 WAF 检测。
    /// 默认把管理/指标端点排除：它们是本机运维面，且路径中的查询参数可能被误判。
    /// </summary>
    public string[] ExemptPaths { get; set; } = { "/admin", "/metrics", "/health" };

    /// <summary>
    /// 豁免的 User-Agent（逗号分隔，支持 * 通配符）。用于放行受信任的内部扫描器 / 监控探针。
    /// </summary>
    public string[] ExemptUserAgents { get; set; } = Array.Empty<string>();

    /// <summary>同一 IP 触发 Level 2 攻击的累计窗口（秒），默认 300。仅 Mode=3 使用。</summary>
    public int AutoBlockWindowSeconds { get; set; } = 300;

    /// <summary>同一 IP 在窗口内触发多少次 Level 2 攻击后封禁，默认 3。仅 Mode=3 使用。</summary>
    public int AutoBlockTimes { get; set; } = 3;

    /// <summary>自动封禁持续时间（秒），默认 300。到期自动解除。</summary>
    public int AutoBlockDurationSeconds { get; set; } = 300;

    /// <summary>
    /// 全局临时收紧：窗口内 Level 2 攻击事件达到阈值时，对所有请求收紧为拦截，到期自动回落。
    /// 默认 60 秒窗口 / 100 次 / 持续 300 秒。仅 Mode=3 使用。
    /// </summary>
    public int GlobalEscalateWindowSeconds { get; set; } = 60;
    public int GlobalEscalateTimes { get; set; } = 100;
    public int GlobalEscalateHoldSeconds { get; set; } = 300;
}

