using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// 重定向 Location 改写中间件（对应 Gitee GoReverseProxy 的 LocationRewriteMiddleware）。
/// 等价于 nginx 的 `proxy_redirect`：后端在 3xx 响应里返回的 Location 往往带后端内部主机/端口，
/// 经网关对外暴露前需要改写为网关的公网入口，避免浏览器被重定向到内网地址。
/// 支持两种模式：
///   1) UseRequestHostAsPublic=true：把绝对 Location 的 origin 替换为请求自身的 scheme://host（proxy_redirect default 行为）；
///      默认只处理内网/回环/单标签主机或与请求同主机的地址，外部域名（如 OAuth 跳转）保持原样；
///   2) Rules：显式前缀替换（Match -> Replace），首个匹配生效，可用于相对路径或固定映射。
///
/// 关键：改写挂在 OnStarting 回调里，而不是 await _next 之后——YARP 返回时响应往往已经 Start，
/// 那时再改响应头会失效甚至抛异常，3xx 的内网 Location 会原样泄漏给浏览器。
/// 纯 BCL 实现，不引入任何第三方 NuGet。
/// </summary>
public class LocationRewriteMiddleware
{
    private readonly RequestDelegate _next;
    private readonly LocationRewriteOptions _options;
    private readonly Func<object, Task> _onStarting;

    public LocationRewriteMiddleware(RequestDelegate next, LocationRewriteOptions options)
    {
        _next = next;
        _options = options;
        _onStarting = RewriteLocationAsync;
    }

    public Task Invoke(HttpContext context)
    {
        if (!_options.Enabled) return _next(context);

        // 必须在响应头发出前登记：回调在下游准备发送响应头时执行，此时 HasStarted 仍为 false，
        // 可以安全改写 Location；即使 await _next 返回时响应已经 Start 也不受影响。
        context.Response.OnStarting(_onStarting, context);
        return _next(context);
    }

    private Task RewriteLocationAsync(object state)
    {
        RewriteLocation((HttpContext)state);
        return Task.CompletedTask;
    }

    private void RewriteLocation(HttpContext context)
    {
        var location = context.Response.Headers.Location.ToString();
        if (string.IsNullOrEmpty(location)) return;

        // 模式1：用请求公网入口（scheme://host）替换后端 origin
        if (_options.UseRequestHostAsPublic &&
            Uri.TryCreate(location, UriKind.Absolute, out var locUri) &&
            ShouldRewriteToRequestHost(context, locUri))
        {
            var pub = new Uri($"{context.Request.Scheme}://{context.Request.Host.Value}");
            context.Response.Headers.Location = new Uri(pub, locUri.PathAndQuery + locUri.Fragment).ToString();
            return;
        }

        // 模式2：显式规则前缀替换（首个匹配生效）
        for (var i = 0; i < _options.Rules.Length; i++)
        {
            var rule = _options.Rules[i];
            if (string.IsNullOrEmpty(rule.Match) ||
                !location.StartsWith(rule.Match, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            context.Response.Headers.Location = rule.Replace + location.Substring(rule.Match.Length);
            return;
        }
    }

    /// <summary>
    /// 是否应把该绝对 Location 收敛到请求自身的公网入口。
    /// 默认保守策略：只改写"同主机"或"内网/回环/单标签主机"，避免把外部 OAuth / 第三方跳转改坏；
    /// 需要旧的全量替换行为时把 RestrictToInternalOrigins 设为 false。
    /// </summary>
    private bool ShouldRewriteToRequestHost(HttpContext context, Uri location)
    {
        var requestHost = context.Request.Host.Host;
        if (!string.IsNullOrEmpty(requestHost) &&
            location.Host.Equals(requestHost, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!_options.RestrictToInternalOrigins) return true;
        return IsInternalHost(location.Host);
    }

    private static bool IsInternalHost(string host)
    {
        if (string.IsNullOrEmpty(host)) return false;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;

        if (IPAddress.TryParse(host, out var ip)) return IsInternalAddress(ip);

        // 单标签主机名（如 http://backend:8080）以及常见内网后缀。
        if (host.IndexOf('.') < 0) return true;
        return host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsInternalAddress(IPAddress ip)
    {
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)
                || b[0] == 127
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv4MappedToIPv6) return IsInternalAddress(ip.MapToIPv4());
            if (IPAddress.IsLoopback(ip)) return true; // ::1

            var b = ip.GetAddressBytes();
            return (b[0] == 0xfe && (b[1] & 0xc0) == 0x80)   // fe80::/10 链路本地
                || (b[0] == 0xfe && (b[1] & 0xc0) == 0xc0)   // fec0::/10 站点本地
                || (b[0] & 0xfe) == 0xfc;                    // fc00::/7 唯一本地
        }

        return false;
    }
}
