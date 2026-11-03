using GB28181.WebAdmin.Services;
using Microsoft.AspNetCore.Mvc;

namespace GB28181.WebAdmin.Controllers;

/// <summary>帮助文档页面。</summary>
public sealed class WikiController : ControllerBase
{
    private readonly PageContentService _pages;

    public WikiController(PageContentService pages)
    {
        _pages = pages;
    }

    [HttpGet("/wiki/")]
    [HttpGet("/wiki/index.html")]
    public IActionResult Index() => _pages.Get("wiki/index.html");

    [HttpGet("/wiki/manual.html")]
    public IActionResult Manual() => _pages.Get("wiki/manual.html");

    [HttpGet("/wiki/quickstart.html")]
    public IActionResult Quickstart() => _pages.Get("wiki/quickstart.html");

    [HttpGet("/wiki/api.html")]
    public IActionResult Api() => _pages.Get("wiki/api.html");

    [HttpGet("/wiki/api-doc.html")]
    public IActionResult ApiDoc() => _pages.Get("wiki/api-doc.html");
}
