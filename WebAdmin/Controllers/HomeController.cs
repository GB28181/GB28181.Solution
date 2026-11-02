using GB28181.WebAdmin.Services;
using Microsoft.AspNetCore.Mvc;

namespace GB28181.WebAdmin.Controllers;

/// <summary>监控后台入口页：首页跳转、主框架、接口接入说明。</summary>
public sealed class HomeController : ControllerBase
{
    private readonly PageContentService _pages;

    public HomeController(PageContentService pages)
    {
        _pages = pages;
    }

    [HttpGet("/")]
    [HttpGet("/index.html")]
    public IActionResult Index() => _pages.Get("index.html");

    [HttpGet("/main.html")]
    public IActionResult Main() => _pages.Get("main.html");

    [HttpGet("/index.grpc-api.html")]
    public IActionResult GrpcApi() => _pages.Get("index.grpc-api.html");
}
