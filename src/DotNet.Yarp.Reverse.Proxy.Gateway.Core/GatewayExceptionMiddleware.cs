using Microsoft.AspNetCore.Http;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// 全局未处理异常兜底：统一记录异常并返回 JSON 500，避免 Kestrel 裸 500。
/// 放在 Metrics 之内，外层指标中间件仍能看到最终 500 状态码。
///
/// 快路径：同步返回且已成功完成的下游 Task 直接原样返回（短路响应、静态/管理端点等），
/// 不创建 async 状态机；只有下游异步未完成时才进入 await 慢路径监听异常。
/// 正常代理请求本来就异步未完成，因此该优化只覆盖同步完成的请求，代理热路径语义不变。
/// </summary>
public class GatewayExceptionMiddleware
{
    private readonly RequestDelegate _next;

    public GatewayExceptionMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public Task Invoke(HttpContext context)
    {
        Task task;
        try
        {
            task = _next(context);
        }
        catch (Exception ex)
        {
            return HandleAsync(context, ex);
        }

        if (task.IsCompletedSuccessfully)
        {
            return task;
        }

        return AwaitAndHandleAsync(context, task);
    }

    private static async Task AwaitAndHandleAsync(HttpContext context, Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex)
        {
            await HandleAsync(context, ex);
        }
    }

    private static Task HandleAsync(HttpContext context, Exception ex)
    {
        GatewayLogger.Error($"未处理异常：{context.Request.Method} {context.Request.Path}", ex);
        if (context.Response.HasStarted)
        {
            return Task.CompletedTask;
        }

        context.Response.Clear();
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync("{\"error\":\"Internal Server Error\"}");
    }
}
