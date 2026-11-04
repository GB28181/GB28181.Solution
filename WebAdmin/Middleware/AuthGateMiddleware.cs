using System.Collections.Concurrent;
using System.Net;
using GB28181.WebAdmin.Services;

namespace GB28181.WebAdmin.Middleware;

/// <summary>
/// 控制台登录门卫：页面（.html / 根路径）必须已登录才放行，未登录跳转 /login.html。
///
/// 登录态由服务端会话表维护（Cookie: gb_console），这里带着 Cookie 调一次
/// 服务端 /admin/api/auth/me 校验，结果按 token 缓存 10 秒，避免每次翻页都打后端。
/// - /admin/api 等接口路径不经过本中间件（由反代与服务端自行鉴权，返回 401）；
/// - 静态资源在 UseStaticFiles 已先短路，不受影响；
/// - 服务端不可达时按"放行"处理，避免服务重启期间控制台连登录页都打不开。
/// </summary>
public sealed class AuthGateMiddleware
{
    private const string CookieName = "gb_console";
    private static readonly TimeSpan CacheValid = TimeSpan.FromSeconds(10);
    private static readonly ConcurrentDictionary<string, DateTime> ValidTokens = new();

    private static readonly HashSet<string> PublicPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "/login.html",
        "/login",
        "/favicon.ico",
        "/health"
    };

    private readonly RequestDelegate _next;
    private readonly BackendOptions _options;
    private readonly IHttpClientFactory _httpClientFactory;

    public AuthGateMiddleware(RequestDelegate next, BackendOptions options, IHttpClientFactory httpClientFactory)
    {
        _next = next;
        _options = options;
        _httpClientFactory = httpClientFactory;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        string path = context.Request.Path.Value ?? "";

        if (PublicPaths.Contains(path) || !IsPageRequest(path))
        {
            await _next(context);
            return;
        }

        string token = context.Request.Cookies[CookieName] ?? "";
        if (token.Length == 0)
        {
            RedirectToLogin(context);
            return;
        }

        if (ValidTokens.TryGetValue(token, out DateTime validUntil) && validUntil > DateTime.UtcNow)
        {
            await _next(context);
            return;
        }

        int status = await CheckAsync(context, token, context.RequestAborted);
        if (status == 200)
        {
            ValidTokens[token] = DateTime.UtcNow.Add(CacheValid);
            PruneValidTokens();
            await _next(context);
            return;
        }

        if (status < 0)
        {
            // 仅「服务端不可达/网络异常」放行，避免整站打不开（页面上的接口仍会被后端 401 拦下）
            await _next(context);
            return;
        }

        // 401：会话确实失效，清缓存、删 Cookie、回登录页
        if (status == 401)
        {
            ValidTokens.TryRemove(token, out _);
            context.Response.Cookies.Delete(CookieName, new CookieOptions { Path = "/" });
        }
        // 其它状态码（500/404 等服务端故障）只跳登录、不删 Cookie，避免误登出
        RedirectToLogin(context);
    }

    private static readonly object PruneLock = new();
    private static long _lastPruneTicks;

    /// <summary>缓存膨胀时顺手清理过期条目，避免长期运行只增不减</summary>
    private static void PruneValidTokens()
    {
        if (ValidTokens.Count < 256) { return; }
        lock (PruneLock)
        {
            long now = DateTime.UtcNow.Ticks;
            if (now - _lastPruneTicks < TimeSpan.FromSeconds(30).Ticks) { return; }
            _lastPruneTicks = now;
            DateTime cutoff = DateTime.UtcNow;
            foreach (KeyValuePair<string, DateTime> pair in ValidTokens)
            {
                if (pair.Value <= cutoff)
                {
                    ValidTokens.TryRemove(pair.Key, out _);
                }
            }
        }
    }

    private static bool IsPageRequest(string path)
    {
        if (path.Length == 0 || path == "/") { return true; }
        return path.EndsWith(".html", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<int> CheckAsync(HttpContext context, string token, CancellationToken cancellationToken)
    {
        try
        {
            HttpClient client = _httpClientFactory.CreateClient("authCheck");
            var request = new HttpRequestMessage(HttpMethod.Get, _options.BaseUrl + "/admin/api/auth/me");
            request.Headers.TryAddWithoutValidation("Cookie", CookieName + "=" + token);
            using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized) { return 401; }
            return response.IsSuccessStatusCode ? 200 : (int)response.StatusCode;
        }
        catch
        {
            return -1;
        }
    }

    private static void RedirectToLogin(HttpContext context)
    {
        string target = context.Request.Path + context.Request.QueryString;
        string redirect = Uri.EscapeDataString(target);
        context.Response.Redirect("/login.html?redirect=" + redirect);
    }
}
