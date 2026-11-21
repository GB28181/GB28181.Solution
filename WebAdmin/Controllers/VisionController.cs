using WebAdmin.Services;
using Microsoft.AspNetCore.Mvc;

namespace WebAdmin.Controllers;

/// <summary>视频内容识别相关页面（能力入口 + 车牌/人数/人脸/文字/水表各自独立页面）。</summary>
public sealed class VisionController : ControllerBase
{
    private readonly PageContentService _pages;

    public VisionController(PageContentService pages)
    {
        _pages = pages;
    }

    [HttpGet("/pages/videovision.html")]
    public IActionResult Index() => _pages.Get("pages/videovision.html");

    [HttpGet("/pages/vision-plate.html")]
    public IActionResult Plate() => _pages.Get("pages/vision-plate.html");

    [HttpGet("/pages/vision-people.html")]
    public IActionResult People() => _pages.Get("pages/vision-people.html");

    [HttpGet("/pages/vision-intrusion.html")]
    public IActionResult Intrusion() => _pages.Get("pages/vision-intrusion.html");

    [HttpGet("/pages/face-library.html")]
    public IActionResult FaceLibrary() => _pages.Get("pages/face-library.html");

    [HttpGet("/pages/face-record.html")]
    public IActionResult FaceRecord() => _pages.Get("pages/face-record.html");

    [HttpGet("/pages/vision-face.html")]
    public IActionResult Face() => _pages.Get("pages/vision-face.html");

    [HttpGet("/pages/vision-ocr.html")]
    public IActionResult Ocr() => _pages.Get("pages/vision-ocr.html");

    [HttpGet("/pages/vision-meter.html")]
    public IActionResult Meter() => _pages.Get("pages/vision-meter.html");
}
