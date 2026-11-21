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

    [HttpGet("/pages/device-map.html")]
    public IActionResult Map() => _pages.Get("pages/device-map.html");

    [HttpGet("/pages/device-info.html")]
    public IActionResult Info() => _pages.Get("pages/device-info.html");

    [HttpGet("/pages/channel-detail.html")]
    public IActionResult ChannelDetail() => _pages.Get("pages/channel-detail.html");

    [HttpGet("/pages/device-log.html")]
    public IActionResult Log() => _pages.Get("pages/device-log.html");

    [HttpGet("/pages/device-alarm.html")]
    public IActionResult Alarm() => _pages.Get("pages/device-alarm.html");
}
