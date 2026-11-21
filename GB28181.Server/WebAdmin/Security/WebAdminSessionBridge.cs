using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace GB28181.Server.WebAdmin.Security
{
    /// <summary>
    /// 与物联后台（WebAdmin）会话打通：校验后台登录 Cookie（Data_LoginInfo），
    /// 校验通过后以超级管理员身份进入视频监控控制台，无需在控制台单独登录。
    ///
    /// Cookie 结构（由 WebAdmin.MagerLoginController.writeCookie 生成）：
    ///   UrlEncode( MD5(CookiesKey + cu_guid + 时间戳) + "|" + cu_guid + "|" + 时间戳 )
    /// 校验规则与 WebAdmin.Common.BaseMagerController.BaseUserLoginInfo 一致：
    ///   MD5 匹配，且时间戳距现在不超过 1 天。
    ///
    /// 配置（GB28181.Server 的 appsettings.json）：
    ///   "WebAdminBridge": { "Enabled": true, "CookiesKey": "后台的 MyWebSite:CookiesKey 值" }
    /// </summary>
    public static class WebAdminSessionBridge
    {
        private const string CookieName = "Data_LoginInfo";

        private static IConfiguration _configuration;

        /// <summary>在应用启动时注入配置（Startup.Configure 调用）</summary>
        public static void Initialize(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        /// <summary>
        /// 校验请求中的后台登录 Cookie；通过返回桥接的超级管理员用户，否则返回 null。
        /// </summary>
        public static UserRecord TryGetUser(HttpContext context)
        {
            if (_configuration == null) { return null; }
            bool enabled = _configuration.GetSection("WebAdminBridge")?.GetValue<bool>("Enabled") ?? false;
            if (!enabled) { return null; }

            string cookiesKey = _configuration.GetSection("WebAdminBridge")?.GetValue<string>("CookiesKey") ?? "";
            if (cookiesKey.Length == 0) { return null; }

            if (!context.Request.Cookies.TryGetValue(CookieName, out string raw) || string.IsNullOrEmpty(raw))
            {
                return null;
            }

            try
            {
                string decoded = Uri.UnescapeDataString(raw);
                string[] parts = decoded.Split('|');
                if (parts.Length < 3) { return null; }

                string token = parts[0].Trim();
                string guid = parts[1].Trim();
                string ts = parts[2].Trim();
                if (token.Length == 0 || guid.Length == 0 || ts.Length == 0) { return null; }

                string expected = Md5Hex(cookiesKey + guid + ts);
                if (!string.Equals(token, expected, StringComparison.OrdinalIgnoreCase)) { return null; }

                DateTime loginTime = ParseTimestamp(ts);
                if (loginTime == DateTime.MinValue || loginTime < DateTime.Now.AddDays(-1)) { return null; }

                return new UserRecord
                {
                    Id = long.MaxValue, // 桥接用户，不落用户表
                    Username = "webadmin-bridge",
                    DisplayName = "后台用户",
                    RoleCode = UserStore.AdminRoleCode,
                    RoleName = "超级管理员",
                    Enabled = true
                };
            }
            catch
            {
                return null;
            }
        }

        /// <summary>MD5 十六进制小写（与 WebAdmin UtilsDecrypt.MD5Encrypt 一致）</summary>
        private static string Md5Hex(string input)
        {
            using (MD5 md5 = MD5.Create())
            {
                byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(input));
                var sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash)
                {
                    sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                }
                return sb.ToString();
            }
        }

        /// <summary>时间戳可能是秒（10 位）或毫秒（13 位），兼容两者</summary>
        private static DateTime ParseTimestamp(string ts)
        {
            if (!long.TryParse(ts, out long value) || value <= 0) { return DateTime.MinValue; }
            long seconds = value < 10000000000L ? value : value / 1000L;
            try
            {
                return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                    .AddSeconds(seconds).ToLocalTime();
            }
            catch
            {
                return DateTime.MinValue;
            }
        }
    }
}
