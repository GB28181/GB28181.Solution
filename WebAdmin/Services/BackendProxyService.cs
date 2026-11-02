using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace GB28181.WebAdmin.Services;

/// <summary>
/// 接口调用层：把 /v1、/swagger、/admin/api 原样转发给 GB28181.Server。
/// </summary>
public sealed class BackendProxyService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly BackendOptions _options;

    public BackendProxyService(IHttpClientFactory httpClientFactory, BackendOptions options)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
    }

    public async Task ProxyAsync(HttpContext context)
    {
        var client = _httpClientFactory.CreateClient("proxy");

        HttpRequestMessage request;
        try
        {
            // Kestrel 会对 Path 做解码（如 %20 → 空格），非法字符会让 Uri 构造抛异常；
            // 必须放在 try 内，统一按 502 兜底，而不是冒出 500。
            var target = _options.BaseUrl + context.Request.Path + context.Request.QueryString;
            request = new HttpRequestMessage(new HttpMethod(context.Request.Method), target);
        }
        catch (Exception ex)
        {
            await WriteBadGatewayAsync(context, "请求路径无法转发：" + ex.Message);
            return;
        }

        using (request)
        {
            if (context.Request.ContentLength > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))
            {
                request.Content = new StreamContent(context.Request.Body);
            }

            CopyAllowedRequestHeaders(context, request);

            try
            {
                using var response = await client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);

                context.Response.StatusCode = (int)response.StatusCode;

                foreach (var header in response.Headers)
                {
                    if (!header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                    {
                        context.Response.Headers[header.Key] = header.Value.ToArray();
                    }
                }

                foreach (var header in response.Content.Headers)
                {
                    if (!header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                    {
                        context.Response.Headers[header.Key] = header.Value.ToArray();
                    }
                }

                await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // 客户端主动断开：响应已无意义，不写 502 也不冒异常日志
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                if (context.Response.HasStarted)
                {
                    throw;
                }

                await WriteBadGatewayAsync(context, "无法连接接口服务 " + _options.BaseUrl + "：" + ex.Message);
            }
        }
    }

    /// <summary>
    /// 只透传业务需要的白名单请求头，并补充可信的转发头：
    /// 避免把客户端伪造的 X-Forwarded-For / Cookie / Connection / Upgrade 等原样透传给后端。
    /// </summary>
    private static void CopyAllowedRequestHeaders(HttpContext context, HttpRequestMessage request)
    {
        foreach (var header in context.Request.Headers)
        {
            string key = header.Key;
            if (key.Equals("Host", StringComparison.OrdinalIgnoreCase)
                || key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                || key.Equals("Connection", StringComparison.OrdinalIgnoreCase)
                || key.Equals("Upgrade", StringComparison.OrdinalIgnoreCase)
                || key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                || key.Equals("Expect", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!request.Headers.TryAddWithoutValidation(key, (IEnumerable<string>)header.Value))
            {
                request.Content?.Headers.TryAddWithoutValidation(key, (IEnumerable<string>)header.Value);
            }
        }

        // 让后端能感知客户端真实来源（代理自身补写，覆盖客户端伪造值）
        string remoteIp = context.Connection.RemoteIpAddress?.ToString();
        if (string.IsNullOrEmpty(remoteIp))
        {
            remoteIp = "unknown";
        }
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", remoteIp);
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto",
            context.Request.IsHttps ? "https" : "http");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Host",
            context.Request.Host.Value ?? "");
    }

    private static async Task WriteBadGatewayAsync(HttpContext context, string message)
    {
        context.Response.StatusCode = StatusCodes.Status502BadGateway;
        context.Response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(context.Response.Body, new
        {
            message
        });
    }
}
