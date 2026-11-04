using GB28181.WebAdmin.Services;
using Microsoft.AspNetCore.Mvc;

namespace GB28181.WebAdmin.Controllers;

/// <summary>视频内容识别相关页面（OpenCV 检测 / AI 大模型识别）。</summary>
public sealed class VisionController : ControllerBase
{
    private readonly PageContentService _pages;

    public VisionController(PageContentService pages)
    {
        _pages = pages;
    }

    [HttpGet("/pages/videovision.html")]
    public IActionResult Index() => _pages.Get("pages/videovision.html");
}
