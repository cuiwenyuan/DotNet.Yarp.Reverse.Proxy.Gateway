using Microsoft.AspNetCore.Http;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// 安全响应头中间件（对应各网关的 SecurityHeaders 能力）。
/// 为所有响应统一附加 X-Frame-Options / X-Content-Type-Options / Referrer-Policy /
/// Content-Security-Policy / X-Permitted-Cross-Domain-Policies；后端或上游已设置同名头时不覆盖。
/// 附加动作放在 Response.OnStarting：此刻下游（含 YARP 转发的上游头）已全部写入，
/// "不覆盖上游同名头"的检查才真正成立（旧实现写在 _next 之前，实际只靠后续覆盖生效）。
/// 纯 BCL 实现，不引入任何第三方 NuGet。HSTS 头由框架自带 UseHsts（仅 HTTPS 生效）另行处理。
/// </summary>
public class SecurityHeadersMiddleware
{
    private readonly RequestDelegate _next;
    private readonly SecurityHeadersOptions _options;
    private readonly Func<object, Task> _onStarting;

    public SecurityHeadersMiddleware(RequestDelegate next, SecurityHeadersOptions options)
    {
        _next = next;
        _options = options;
        _onStarting = ApplyHeaders;
    }

    public Task Invoke(HttpContext context)
    {
        if (_options.Enabled)
        {
            // 复用构造期缓存好的委托，并把 HttpContext 本身当 state：
            // 旧写法每请求 `(context, _options)` 元组装箱 + 方法组转新委托，这里是每请求零分配。
            context.Response.OnStarting(_onStarting, context);
        }

        return _next(context);
    }

    private Task ApplyHeaders(object state)
    {
        var context = (HttpContext)state;
        var options = _options;
        var headers = context.Response.Headers;
        SetIfAbsent(headers, "X-Frame-Options", options.XFrameOptions);
        SetIfAbsent(headers, "X-Content-Type-Options", options.XContentTypeOptions);
        SetIfAbsent(headers, "Referrer-Policy", options.ReferrerPolicy);
        SetIfAbsent(headers, "Content-Security-Policy", options.ContentSecurityPolicy);
        SetIfAbsent(headers, "X-Permitted-Cross-Domain-Policies", options.XPermittedCrossDomainPolicies);
        return Task.CompletedTask;
    }

    private static void SetIfAbsent(IHeaderDictionary headers, string name, string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        if (headers.ContainsKey(name)) return;
        headers[name] = value;
    }
}
