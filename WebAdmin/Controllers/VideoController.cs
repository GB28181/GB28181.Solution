using WebAdmin.Services;
using Microsoft.AspNetCore.Mvc;

namespace WebAdmin.Controllers;

/// <summary>视频相关页面：视频广场、录像回放。</summary>
public sealed class VideoController : ControllerBase
{
    private readonly PageContentService _pages;

    public VideoController(PageContentService pages)
    {
        _pages = pages;
    }

    [HttpGet("/pages/video-square.html")]
    public IActionResult Square() => _pages.Get("pages/video-square.html");

    [HttpGet("/pages/playback.html")]
    public IActionResult Playback() => _pages.Get("pages/playback.html");

    [HttpGet("/pages/cloud-record.html")]
    public IActionResult CloudRecord() => _pages.Get("pages/cloud-record.html");

    [HttpGet("/pages/play-record.html")]
    public IActionResult PlayRecord() => _pages.Get("pages/play-record.html");

    [HttpGet("/pages/live-wall.html")]
    public IActionResult LiveWall() => _pages.Get("pages/live-wall.html");
}
