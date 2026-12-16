using Microsoft.AspNetCore.Http;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// 扩展名黑名单拦截中间件（对应 Gitee GoReverseProxy 的 AspxBlockerMiddleware / SecurityConfig）。
/// 拦截 URL 路径中任一路径段以黑名单扩展名结尾的请求（如 .aspx / .asp / .php 等），直接拒绝，
/// 防止恶意请求穿透到后端。等价于在 nginx 入口做：
///   location ~* \.(aspx|asp|php|...)$ { return 403; }
/// 同时覆盖 /x.aspx/、/x.aspx/foo 这类"后缀不在整条路径末尾"的规范化绕过。
/// 纯 BCL 实现，不引入任何第三方 NuGet。
/// </summary>
public class AspxBlockerMiddleware
{
    private readonly RequestDelegate _next;
    private readonly SecurityOptions _options;
    private readonly object _gate = new();
    private string[]? _source;
    private string[] _normalized = Array.Empty<string>();

    public AspxBlockerMiddleware(RequestDelegate next, SecurityOptions options)
    {
        _next = next;
        _options = options;
    }

    // 热路径做成同步透传：绝大多数请求不命中黑名单，直接返回下游 Task，
    // 不创建 async 状态机、不多一次 await 续体。拒绝路径才进入异步写响应。
    public Task Invoke(HttpContext context)
    {
        var extensions = ResolveExtensions();
        if (_options.Enabled && extensions.Length > 0)
        {
            var path = context.Request.Path.Value ?? string.Empty;
            if (HasBlockedSegment(path, extensions))
            {
                return RejectAsync(context, path);
            }
        }

        return _next(context);
    }

    private Task RejectAsync(HttpContext context, string path)
    {
        GatewayLogger.Warn($"扩展名黑名单拦截：{context.Connection.RemoteIpAddress} -> {path}");
        context.Response.StatusCode = _options.StatusCode;
        return context.Response.WriteAsync("Forbidden");
    }

    /// <summary>按当前配置缓存带前导点的扩展名（配置未变时零分配）；热重载替换数组后自动重建。</summary>
    private string[] ResolveExtensions()
    {
        var source = _options.BlockedExtensions;
        if (ReferenceEquals(source, _source)) return _normalized;
        lock (_gate)
        {
            if (ReferenceEquals(source, _source)) return _normalized;
            var list = new List<string>();
            if (source is not null)
            {
                foreach (var raw in source)
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    var ext = raw.Trim();
                    if (ext.Length == 0) continue;
                    list.Add(ext[0] == '.' ? ext : "." + ext);
                }
            }
            _normalized = list.ToArray();
            _source = source;
            return _normalized;
        }
    }

    /// <summary>逐路径段检查（Span 切片，不 Split、不分配）：任一段以黑名单扩展名结尾即拦截。</summary>
    private static bool HasBlockedSegment(string path, string[] extensions)
    {
        if (path.Length == 0) return false;
        var start = 0;
        while (start <= path.Length)
        {
            var slash = path.IndexOf('/', start);
            var end = slash < 0 ? path.Length : slash;
            if (end > start)
            {
                var segment = path.AsSpan(start, end - start);
                for (var i = 0; i < extensions.Length; i++)
                {
                    var ext = extensions[i].AsSpan();
                    if (segment.Length >= ext.Length
                        && segment.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            if (slash < 0) break;
            start = slash + 1;
        }
        return false;
    }
}
