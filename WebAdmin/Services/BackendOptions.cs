using Microsoft.AspNetCore.Http;

namespace GB28181.WebAdmin.Services;

/// <summary>
/// 接口服务地址与需要反代的路径，来自部署配置 Backend。
/// </summary>
public sealed class BackendOptions
{
    private static readonly string[] ProxyPrefixes = { "/open/v1", "/open/api", "/v1", "/swagger", "/admin/api" };

    private BackendOptions(string baseUrl)
    {
        BaseUrl = baseUrl;
    }

    public string BaseUrl { get; }

    public static BackendOptions FromConfiguration(IConfiguration configuration)
    {
        var value = (configuration["Backend"] ?? "").Trim().TrimEnd('/');
        if (value.Length == 0)
        {
            value = "http://127.0.0.1:82";
        }

        if (!value.Contains("://", StringComparison.Ordinal))
        {
            value = "http://" + value;
        }

        return new BackendOptions(value.TrimEnd('/'));
    }

    /// <summary>只有接口路径才转发，静态资源和页面不经过这一层</summary>
    public bool ShouldProxy(PathString path)
    {
        foreach (var prefix in ProxyPrefixes)
        {
            if (path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
