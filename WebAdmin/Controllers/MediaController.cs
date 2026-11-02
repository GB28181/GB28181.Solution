using GB28181.WebAdmin.Services;
using Microsoft.AspNetCore.Mvc;

namespace GB28181.WebAdmin.Controllers;

/// <summary>流媒体服务器相关页面。</summary>
public sealed class MediaController : ControllerBase
{
    private readonly PageContentService _pages;

    public MediaController(PageContentService pages)
    {
        _pages = pages;
    }

    [HttpGet("/pages/media.html")]
    public IActionResult Index() => _pages.Get("pages/media.html");

    [HttpGet("/pages/media-edit.html")]
    public IActionResult Edit() => _pages.Get("pages/media-edit.html");
}
