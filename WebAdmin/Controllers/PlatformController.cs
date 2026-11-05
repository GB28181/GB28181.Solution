using WebAdmin.Services;
using Microsoft.AspNetCore.Mvc;

namespace WebAdmin.Controllers;

/// <summary>平台配置页。</summary>
public sealed class PlatformController : ControllerBase
{
    private readonly PageContentService _pages;

    public PlatformController(PageContentService pages)
    {
        _pages = pages;
    }

    [HttpGet("/pages/platform.html")]
    public IActionResult Index() => _pages.Get("pages/platform.html");

    [HttpGet("/pages/cascade.html")]
    public IActionResult Cascade() => _pages.Get("pages/cascade.html");
}
