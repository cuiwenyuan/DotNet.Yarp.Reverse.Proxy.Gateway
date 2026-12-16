using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// 跨域中间件：纯 BCL 实现，等价于 nginx 的 add_header Access-Control-Allow-*。
/// 未使用 Microsoft.AspNetCore.Cors 包，便于完全掌控头逻辑且不引入额外依赖。
/// </summary>
public class CorsMiddleware
{
    private readonly RequestDelegate _next;
    private readonly CorsOptions _options;

    // 预拼 Allow-Methods / Allow-Headers 头值：旧实现每请求 string.Join 分配两个字符串。
    // 配置热重载会替换数组实例，因此按数组引用失效；未变化时只做引用比较。
    private string[] _cachedMethods = Array.Empty<string>();
    private string[] _cachedHeaders = Array.Empty<string>();
    private string _allowMethodsHeader = string.Empty;
    private string _allowHeadersHeader = string.Empty;

    public CorsMiddleware(RequestDelegate next, CorsOptions options)
    {
        _next = next;
        _options = options;
    }

    public Task Invoke(HttpContext context)
    {
        var allowedOrigins = _options.AllowedOrigins ?? Array.Empty<string>();
        string? allowOrigin;

        if (allowedOrigins.Length == 0)
        {
            // 空列表 = 放行任意来源；响应与请求 Origin 无关，连 Origin 头都不必读取，也无需 Vary: Origin。
            allowOrigin = "*";
        }
        else
        {
            // 响应内容取决于 Origin（含被拒绝与无 Origin 的响应），必须声明 Vary: Origin，
            // 否则共享缓存可能把给 A 源的响应（带/不带 ACAO）复用给 B 源。
            EnsureVaryOrigin(context.Response);

            var requestOrigin = context.Request.Headers.Origin.ToString();
            allowOrigin = !string.IsNullOrEmpty(requestOrigin)
                && allowedOrigins.Contains(requestOrigin, StringComparer.OrdinalIgnoreCase)
                    ? requestOrigin
                    : null;
        }

        // 只有真正允许的来源才下发 CORS 头；不匹配时绝不能写 Access-Control-Allow-Origin: null
        // （字面量 null 是浏览器认可的合法源，会放行 file:// 与沙箱 iframe）。
        if (allowOrigin is not null)
        {
            EnsureHeaderCache();
            context.Response.Headers.AccessControlAllowOrigin = allowOrigin;
            context.Response.Headers.AccessControlAllowMethods = _allowMethodsHeader;
            context.Response.Headers.AccessControlAllowHeaders = _allowHeadersHeader;
        }

        // 预检请求直接返回 204，不再向后传递（未获允许时无 ACAO，浏览器仍会拒绝）。
        if (HttpMethods.IsOptions(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        }

        return _next(context);
    }

    private void EnsureHeaderCache()
    {
        var methods = _options.AllowedMethods ?? Array.Empty<string>();
        if (!ReferenceEquals(methods, _cachedMethods))
        {
            _cachedMethods = methods;
            _allowMethodsHeader = string.Join(",", methods);
        }

        var headers = _options.AllowedHeaders ?? Array.Empty<string>();
        if (!ReferenceEquals(headers, _cachedHeaders))
        {
            _cachedHeaders = headers;
            _allowHeadersHeader = string.Join(",", headers);
        }
    }

    /// <summary>
    /// 立即写入 Vary: Origin，并在响应头真正发出前再兜底一次：
    /// 下游（YARP 复制上游响应头等）可能覆盖 Vary，OnStarting 能保证最终头仍包含 Origin。
    /// </summary>
    private static void EnsureVaryOrigin(HttpResponse response)
    {
        AddVaryOrigin(response.Headers);
        response.OnStarting(static state =>
        {
            AddVaryOrigin(((HttpResponse)state).Headers);
            return Task.CompletedTask;
        }, response);
    }

    private static void AddVaryOrigin(IHeaderDictionary headers)
    {
        if (!headers.TryGetValue(HeaderNames.Vary, out var vary) || string.IsNullOrWhiteSpace(vary))
        {
            headers[HeaderNames.Vary] = "Origin";
            return;
        }

        foreach (var part in vary.ToString().Split(','))
        {
            var token = part.Trim();
            if (token == "*" || token.Equals("Origin", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        headers[HeaderNames.Vary] = vary + ", Origin";
    }
}
