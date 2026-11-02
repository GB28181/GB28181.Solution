using GB28181.WebAdmin.Services;

namespace GB28181.WebAdmin.Middleware;

/// <summary>
/// 接口路径统一交给 BackendProxyService 转发；其余请求继续走静态资源或 Controller。
/// </summary>
public sealed class BackendProxyMiddleware
{
    private readonly RequestDelegate _next;
    private readonly BackendOptions _options;
    private readonly BackendProxyService _proxy;

    public BackendProxyMiddleware(
        RequestDelegate next,
        BackendOptions options,
        BackendProxyService proxy)
    {
        _next = next;
        _options = options;
        _proxy = proxy;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (_options.ShouldProxy(context.Request.Path))
        {
            await _proxy.ProxyAsync(context);
            return;
        }

        await _next(context);
    }
}
