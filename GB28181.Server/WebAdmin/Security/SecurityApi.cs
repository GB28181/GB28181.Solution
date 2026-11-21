using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace GB28181.Server.WebAdmin.Security
{
    /* ---------------- 请求体 ---------------- */

    public sealed class LoginRequest
    {
        public string Username { get; set; }
        public string Password { get; set; }
    }

    public sealed class PasswordRequest
    {
        public string OldPassword { get; set; }
        public string NewPassword { get; set; }
    }

    public sealed class UserSaveRequest
    {
        public long Id { get; set; }
        public string Username { get; set; }
        public string Password { get; set; }
        public string DisplayName { get; set; }
        public string RoleCode { get; set; }
        public bool Enabled { get; set; } = true;
    }

    public sealed class RoleSaveRequest
    {
        public string Code { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string Permissions { get; set; }
        public bool Enabled { get; set; } = true;
    }

    /// <summary>
    /// 控制台账号与审计接口（全部挂在 /admin/api 下，由 WebAdmin 反代到本服务）：
    ///   POST /admin/api/auth/login | POST /admin/api/auth/logout | GET /admin/api/auth/me | POST /admin/api/auth/password
    ///   GET/POST /admin/api/users | PUT/DELETE /admin/api/users/{id}
    ///   GET/POST /admin/api/roles | PUT/DELETE /admin/api/roles/{code}
    ///   GET /admin/api/permissions
    ///   GET /admin/api/syslogs | GET /admin/api/syslogs/actions
    ///
    /// 鉴权用 Cookie（gb_console）+ 库内会话表；登录、登出、账号与角色变更都会写系统操作日志。
    /// </summary>
    public static class SecurityApi
    {
        private const string TimeFmt = "yyyy-MM-dd HH:mm:ss";

        public static void MapSecurityApi(this IEndpointRouteBuilder endpoints)
        {
            /* ---------------- 登录 / 登出 / 当前用户 ---------------- */

            endpoints.MapPost("/admin/api/auth/login", (HttpContext context, LoginRequest req) =>
            {
                string username = req == null ? "" : (req.Username ?? "").Trim();
                string password = req == null ? "" : (req.Password ?? "");
                UserRecord user = UserStore.Verify(username, password, out string message);

                if (user == null)
                {
                    WriteLog(context, null, username, "", "login", "登录", "失败", message);
                    return Results.Json(new { success = false, message }, statusCode: StatusCodes.Status401Unauthorized);
                }

                string token = UserStore.CreateSession(user.Id, ClientIp(context), UserAgent(context));
                context.Response.Cookies.Append(UserStore.CookieName, token, new CookieOptions
                {
                    HttpOnly = true,
                    SameSite = SameSiteMode.Lax,
                    Path = "/",
                    Expires = DateTimeOffset.Now.AddHours(UserStore.SessionHours),
                    IsEssential = true
                });

                UserStore.TouchLogin(user.Id);
                WriteLog(context, user, user.Username, user.DisplayName, "login", "登录", "成功", "登录控制台");
                return Results.Json(new { success = true, message = "登录成功", user = ToUserDto(user, true) });
            });

            endpoints.MapPost("/admin/api/auth/logout", (HttpContext context) =>
            {
                UserRecord user = CurrentUser(context);
                if (user != null)
                {
                    WriteLog(context, user, user.Username, user.DisplayName, "logout", "退出登录", "成功", "退出控制台");
                }
                UserStore.DeleteSession(TokenOf(context));
                context.Response.Cookies.Delete(UserStore.CookieName, new CookieOptions { Path = "/" });
                return Results.Json(new { success = true, message = "已退出登录" });
            });

            endpoints.MapGet("/admin/api/auth/me", (HttpContext context) =>
            {
                UserRecord user = CurrentUser(context);
                if (user == null)
                {
                    return Results.Json(new { success = false, message = "未登录或会话已过期" },
                        statusCode: StatusCodes.Status401Unauthorized);
                }

                RoleRecord role = UserStore.GetRole(user.RoleCode);
                return Results.Json(new
                {
                    success = true,
                    user = ToUserDto(user, UserStore.IsAdmin(user)),
                    permissions = PermissionListOf(role, UserStore.IsAdmin(user)),
                    isAdmin = UserStore.IsAdmin(user)
                });
            });

            endpoints.MapPost("/admin/api/auth/password", (HttpContext context, PasswordRequest req) =>
            {
                UserRecord user = CurrentUser(context);
                if (user == null) { return Unauthorized(); }
                if (req == null) { return Fail("请求体为空"); }

                UserRecord fresh = UserStore.GetUser(user.Id);
                if (fresh == null || !PasswordHasher.Verify(req.OldPassword ?? "", fresh.PasswordHash ?? ""))
                {
                    WriteLog(context, user, user.Username, user.DisplayName, "password.change", "修改密码", "失败", "原密码不正确");
                    return Fail("原密码不正确");
                }

                try
                {
                    UserStore.ChangePassword(user.Id, req.NewPassword);
                }
                catch (Exception ex)
                {
                    return Fail(ex.Message);
                }

                WriteLog(context, user, user.Username, user.DisplayName, "password.change", "修改密码", "成功", "修改本人密码");
                // 改密后其他会话全部失效，当前会话也一并失效，前端应跳回登录页
                context.Response.Cookies.Delete(UserStore.CookieName, new CookieOptions { Path = "/" });
                return Results.Json(new { success = true, message = "密码已修改，请重新登录" });
            });

            /* ---------------- 用户管理 ---------------- */

            endpoints.MapGet("/admin/api/users", (HttpContext context, string keyword) =>
            {
                UserRecord current = CurrentUser(context);
                if (current == null) { return Unauthorized(); }
                if (!CanManageUsers(current)) { return Forbidden(); }

                var users = UserStore.LoadUsers(keyword).Select(u => ToUserDto(u, false)).ToList();
                return Results.Json(new { users, total = users.Count });
            });

            endpoints.MapPost("/admin/api/users", (HttpContext context, UserSaveRequest req) =>
            {
                UserRecord current = CurrentUser(context);
                if (current == null) { return Unauthorized(); }
                if (!CanManageUsers(current)) { return Forbidden(); }
                if (req == null) { return Fail("请求体为空"); }

                try
                {
                    long id = UserStore.CreateUser(req.Username, req.Password, req.DisplayName, req.RoleCode, req.Enabled);
                    WriteLog(context, current, current.Username, current.DisplayName,
                        "user.create", "新增用户", "成功", "新增用户 " + (req.Username ?? ""));
                    return Results.Json(new { success = true, id, message = "已创建" });
                }
                catch (Exception ex)
                {
                    WriteLog(context, current, current.Username, current.DisplayName,
                        "user.create", "新增用户", "失败", (req.Username ?? "") + "：" + ex.Message);
                    return Fail(ex.Message);
                }
            });

            endpoints.MapPut("/admin/api/users/{id:long}", (HttpContext context, long id, UserSaveRequest req) =>
            {
                UserRecord current = CurrentUser(context);
                if (current == null) { return Unauthorized(); }
                if (!CanManageUsers(current)) { return Forbidden(); }
                if (req == null) { return Fail("请求体为空"); }

                try
                {
                    string username = (UserStore.GetUser(id) ?? new UserRecord()).Username ?? "";
                    UserStore.UpdateUser(id, req.DisplayName, req.RoleCode, req.Enabled, req.Password);
                    WriteLog(context, current, current.Username, current.DisplayName,
                        "user.update", "修改用户", "成功", "修改用户 " + username);
                    return Results.Json(new { success = true, message = "已保存" });
                }
                catch (Exception ex)
                {
                    WriteLog(context, current, current.Username, current.DisplayName,
                        "user.update", "修改用户", "失败", "id=" + id + "：" + ex.Message);
                    return Fail(ex.Message);
                }
            });

            endpoints.MapDelete("/admin/api/users/{id:long}", (HttpContext context, long id) =>
            {
                UserRecord current = CurrentUser(context);
                if (current == null) { return Unauthorized(); }
                if (!CanManageUsers(current)) { return Forbidden(); }

                UserRecord target = UserStore.GetUser(id);
                if (target == null) { return Fail("用户不存在"); }
                if (target.Id == current.Id) { return Fail("不能删除当前登录账号"); }

                try
                {
                    UserStore.DeleteUser(id);
                    WriteLog(context, current, current.Username, current.DisplayName,
                        "user.delete", "删除用户", "成功", "删除用户 " + target.Username);
                    return Results.Json(new { success = true, message = "已删除" });
                }
                catch (Exception ex)
                {
                    WriteLog(context, current, current.Username, current.DisplayName,
                        "user.delete", "删除用户", "失败", target.Username + "：" + ex.Message);
                    return Fail(ex.Message);
                }
            });

            /* ---------------- 角色管理 ---------------- */

            endpoints.MapGet("/admin/api/roles", (HttpContext context) =>
            {
                UserRecord current = CurrentUser(context);
                if (current == null) { return Unauthorized(); }
                if (!CanViewRoles(current)) { return Forbidden(); }

                var roles = UserStore.LoadRoles().Select(r => new
                {
                    code = r.Code,
                    name = r.Name,
                    description = r.Description,
                    permissions = r.Permissions,
                    builtin = r.Builtin,
                    enabled = r.Enabled,
                    updatedAt = r.UpdatedAt
                }).ToList();
                return Results.Json(new { roles, total = roles.Count });
            });

            endpoints.MapPost("/admin/api/roles", (HttpContext context, RoleSaveRequest req) =>
            {
                UserRecord current = CurrentUser(context);
                if (current == null) { return Unauthorized(); }
                if (!CanManageUsers(current)) { return Forbidden(); }
                if (req == null) { return Fail("请求体为空"); }

                try
                {
                    UserStore.CreateRole(req.Code, req.Name, req.Description, req.Permissions, req.Enabled);
                    WriteLog(context, current, current.Username, current.DisplayName,
                        "role.create", "新增角色", "成功", "新增角色 " + (req.Code ?? ""));
                    return Results.Json(new { success = true, message = "已创建" });
                }
                catch (Exception ex)
                {
                    WriteLog(context, current, current.Username, current.DisplayName,
                        "role.create", "新增角色", "失败", (req.Code ?? "") + "：" + ex.Message);
                    return Fail(ex.Message);
                }
            });

            endpoints.MapPut("/admin/api/roles/{code}", (HttpContext context, string code, RoleSaveRequest req) =>
            {
                UserRecord current = CurrentUser(context);
                if (current == null) { return Unauthorized(); }
                if (!CanManageUsers(current)) { return Forbidden(); }
                if (req == null) { return Fail("请求体为空"); }

                try
                {
                    UserStore.UpdateRole(code, req.Name, req.Description, req.Permissions, req.Enabled);
                    WriteLog(context, current, current.Username, current.DisplayName,
                        "role.update", "修改角色", "成功", "修改角色 " + code);
                    return Results.Json(new { success = true, message = "已保存" });
                }
                catch (Exception ex)
                {
                    WriteLog(context, current, current.Username, current.DisplayName,
                        "role.update", "修改角色", "失败", code + "：" + ex.Message);
                    return Fail(ex.Message);
                }
            });

            endpoints.MapDelete("/admin/api/roles/{code}", (HttpContext context, string code) =>
            {
                UserRecord current = CurrentUser(context);
                if (current == null) { return Unauthorized(); }
                if (!CanManageUsers(current)) { return Forbidden(); }

                try
                {
                    UserStore.DeleteRole(code);
                    WriteLog(context, current, current.Username, current.DisplayName,
                        "role.delete", "删除角色", "成功", "删除角色 " + code);
                    return Results.Json(new { success = true, message = "已删除" });
                }
                catch (Exception ex)
                {
                    WriteLog(context, current, current.Username, current.DisplayName,
                        "role.delete", "删除角色", "失败", code + "：" + ex.Message);
                    return Fail(ex.Message);
                }
            });

            /* ---------------- 权限项 / 系统操作日志 ---------------- */

            endpoints.MapGet("/admin/api/permissions", (HttpContext context) =>
            {
                UserRecord current = CurrentUser(context);
                if (current == null) { return Unauthorized(); }
                if (!CanViewRoles(current)) { return Forbidden(); }

                var items = UserStore.PermissionItems.Select(p => new { path = p.Path, name = p.Name, group = p.Group }).ToList();
                return Results.Json(new { items, total = items.Count });
            });

            endpoints.MapGet("/admin/api/syslogs", (HttpContext context, string keyword, string action, string result,
                string startDate, string endDate, int? page, int? pageSize) =>
            {
                UserRecord current = CurrentUser(context);
                if (current == null) { return Unauthorized(); }
                if (!CanViewSysLogs(current)) { return Forbidden(); }

                int total;
                var logs = SystemLogStore.Query(keyword, action, result, startDate, endDate,
                    page.GetValueOrDefault(1), pageSize.GetValueOrDefault(20), out total);
                return Results.Json(new
                {
                    logs,
                    total,
                    page = page.GetValueOrDefault(1),
                    pageSize = pageSize.GetValueOrDefault(20),
                    serverTime = DateTime.Now.ToString(TimeFmt)
                });
            });

            endpoints.MapGet("/admin/api/syslogs/actions", (HttpContext context) =>
            {
                UserRecord current = CurrentUser(context);
                if (current == null) { return Unauthorized(); }
                if (!CanViewSysLogs(current)) { return Forbidden(); }
                return Results.Json(new { actions = SystemLogStore.LoadActions() });
            });
        }

        /* ---------------- 辅助 ---------------- */

        private static UserRecord CurrentUser(HttpContext context)
        {
            UserRecord user = UserStore.GetSessionUser(TokenOf(context));
            if (user == null)
            {
                user = WebAdminSessionBridge.TryGetUser(context);
            }
            return user;
        }

        private static string TokenOf(HttpContext context)
        {
            string token = "";
            if (context.Request.Cookies.TryGetValue(UserStore.CookieName, out string value))
            {
                token = value ?? "";
            }
            return token;
        }

        private static bool CanManageUsers(UserRecord user)
        {
            if (UserStore.IsAdmin(user)) { return true; }
            RoleRecord role = UserStore.GetRole(user.RoleCode);
            return UserStore.HasPermission(role, "/pages/user-manage.html");
        }

        /// <summary>能否查看角色清单 / 权限项：角色管理页与用户管理页（角色下拉）都需要</summary>
        private static bool CanViewRoles(UserRecord user)
        {
            if (UserStore.IsAdmin(user)) { return true; }
            RoleRecord role = UserStore.GetRole(user.RoleCode);
            return UserStore.HasPermission(role, "/pages/role-manage.html")
                || UserStore.HasPermission(role, "/pages/user-manage.html");
        }

        /// <summary>能否查看系统操作日志（对应「操作日志」菜单权限）</summary>
        private static bool CanViewSysLogs(UserRecord user)
        {
            if (UserStore.IsAdmin(user)) { return true; }
            RoleRecord role = UserStore.GetRole(user.RoleCode);
            return UserStore.HasPermission(role, "/pages/sys-logs.html");
        }

        private static object ToUserDto(UserRecord user, bool includePermissions)
        {
            return new
            {
                id = user.Id,
                username = user.Username,
                displayName = string.IsNullOrEmpty(user.DisplayName) ? user.Username : user.DisplayName,
                roleCode = user.RoleCode,
                roleName = user.RoleName,
                enabled = user.Enabled,
                createdAt = user.CreatedAt,
                lastLoginAt = user.LastLoginAt,
                permissions = includePermissions ? PermissionListOf(UserStore.GetRole(user.RoleCode), UserStore.IsAdmin(user)) : null
            };
        }

        private static List<string> PermissionListOf(RoleRecord role, bool isAdmin)
        {
            if (isAdmin) { return UserStore.PermissionItems.Select(p => p.Path).ToList(); }
            string perms = role == null ? "" : (role.Permissions ?? "");
            if (perms.Trim() == "*") { return UserStore.PermissionItems.Select(p => p.Path).ToList(); }
            return perms.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        }

        private static string ClientIp(HttpContext context)
        {
            string forwarded = context.Request.Headers["X-Forwarded-For"].ToString();
            if (!string.IsNullOrEmpty(forwarded))
            {
                int comma = forwarded.IndexOf(',');
                return (comma > 0 ? forwarded.Substring(0, comma) : forwarded).Trim();
            }
            return context.Connection.RemoteIpAddress == null ? "" : context.Connection.RemoteIpAddress.ToString();
        }

        private static string UserAgent(HttpContext context)
        {
            return context.Request.Headers["User-Agent"].ToString();
        }

        private static void WriteLog(HttpContext context, UserRecord user, string username, string displayName,
            string action, string actionName, string result, string detail)
        {
            try
            {
                SystemLogStore.Add(new SystemLogEntry
                {
                    Time = DateTime.Now.ToString(TimeFmt),
                    UserId = user == null ? 0 : user.Id,
                    Username = username,
                    DisplayName = displayName,
                    Action = action,
                    ActionName = actionName,
                    Result = result,
                    Detail = detail,
                    Ip = ClientIp(context),
                    UserAgent = UserAgent(context)
                });
            }
            catch
            {
                // 日志失败不能影响接口
            }
        }

        private static IResult Unauthorized()
        {
            return Results.Json(new { success = false, message = "未登录或会话已过期" },
                statusCode: StatusCodes.Status401Unauthorized);
        }

        private static IResult Forbidden()
        {
            return Results.Json(new { success = false, message = "没有操作权限" },
                statusCode: StatusCodes.Status403Forbidden);
        }

        private static IResult Fail(string message)
        {
            return Results.Json(new { success = false, message = message ?? "操作失败" });
        }
    }
}
