using WebAdmin.Services;
using Microsoft.AspNetCore.Mvc;

namespace WebAdmin.Controllers;

/// <summary>登录页与系统管理下的账号 / 角色 / 操作日志页面。</summary>
public sealed class SecurityController : ControllerBase
{
    private readonly PageContentService _pages;

    public SecurityController(PageContentService pages)
    {
        _pages = pages;
    }

    [HttpGet("/login.html")]
    [HttpGet("/login")]
    public IActionResult Login() => _pages.Get("login.html");

    [HttpGet("/pages/user-manage.html")]
    public IActionResult UserManage() => _pages.Get("pages/user-manage.html");

    [HttpGet("/pages/role-manage.html")]
    public IActionResult RoleManage() => _pages.Get("pages/role-manage.html");

    [HttpGet("/pages/sys-logs.html")]
    public IActionResult SysLogs() => _pages.Get("pages/sys-logs.html");

    [HttpGet("/pages/model-manage.html")]
    public IActionResult ModelManage() => _pages.Get("pages/model-manage.html");
}
