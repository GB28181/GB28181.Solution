using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace GB28181.Server.WebAdmin.Security
{
    /// <summary>
    /// 接口鉴权：/admin/api/*、/open/v1/* 与 /open/api/* 未登录一律 401
    /// （登录/登出/当前用户等 auth 接口除外，它们自己判断登录态）。
    /// 已登录 = 控制台会话有效，或携带有效的物联后台登录 Cookie（WebAdminSessionBridge）。
    /// </summary>
    public sealed class ConsoleAuthMiddleware
    {
        private readonly RequestDelegate _next;

        public ConsoleAuthMiddleware(RequestDelegate next)
        {
            _next = next;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            string path = context.Request.Path.Value ?? "";
            if ((!path.StartsWith("/admin/api", StringComparison.OrdinalIgnoreCase)
                 && !path.StartsWith("/open/v1", StringComparison.OrdinalIgnoreCase)
                 && !path.StartsWith("/open/api", StringComparison.OrdinalIgnoreCase))
                || path.StartsWith("/admin/api/auth/", StringComparison.OrdinalIgnoreCase))
            {
                await _next(context);
                return;
            }

            UserRecord user = null;
            if (context.Request.Cookies.TryGetValue(UserStore.CookieName, out string token))
            {
                user = UserStore.GetSessionUser(token);
            }
            if (user == null)
            {
                user = WebAdminSessionBridge.TryGetUser(context);
            }

            if (user == null)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsync("{\"success\":false,\"message\":\"未登录或会话已过期\"}");
                return;
            }

            await _next(context);
        }
    }
}
