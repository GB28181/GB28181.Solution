using WebAdmin.Services;
using Microsoft.AspNetCore.Mvc;

namespace WebAdmin.Controllers;

/// <summary>设备管理相关页面。</summary>
public sealed class DeviceController : ControllerBase
{
    private readonly PageContentService _pages;

    public DeviceController(PageContentService pages)
    {
        _pages = pages;
    }

    [HttpGet("/pages/device.html")]
    public IActionResult List() => _pages.Get("pages/device.html");

    [HttpGet("/pages/device-detail.html")]
    public IActionResult Detail() => _pages.Get("pages/device-detail.html");

    [HttpGet("/pages/device-log.html")]
    public IActionResult Log() => _pages.Get("pages/device-log.html");

    [HttpGet("/pages/device-alarm.html")]
    public IActionResult Alarm() => _pages.Get("pages/device-alarm.html");
}
