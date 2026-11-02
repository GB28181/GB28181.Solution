using GB28181.WebAdmin.Services;
using Microsoft.AspNetCore.Mvc;

namespace GB28181.WebAdmin.Controllers;

/// <summary>视频相关页面：视频广场、实时预览、录像回放。</summary>
public sealed class VideoController : ControllerBase
{
    private readonly PageContentService _pages;

    public VideoController(PageContentService pages)
    {
        _pages = pages;
    }

    [HttpGet("/pages/video-square.html")]
    public IActionResult Square() => _pages.Get("pages/video-square.html");

    [HttpGet("/pages/live.html")]
    public IActionResult Live() => _pages.Get("pages/live.html");

    [HttpGet("/pages/playback.html")]
    public IActionResult Playback() => _pages.Get("pages/playback.html");
}
