using WebAdmin.Services;
using Microsoft.AspNetCore.Mvc;

namespace WebAdmin.Controllers;

/// <summary>停车场业务页面：车牌识别记录、月保车辆、临保车辆、进出记录。</summary>
public sealed class ParkingController : ControllerBase
{
    private readonly PageContentService _pages;

    public ParkingController(PageContentService pages)
    {
        _pages = pages;
    }

    [HttpGet("/pages/plate-record.html")]
    public IActionResult PlateRecord() => _pages.Get("pages/plate-record.html");

    [HttpGet("/pages/parking-monthly.html")]
    public IActionResult Monthly() => _pages.Get("pages/parking-monthly.html");

    [HttpGet("/pages/parking-temp.html")]
    public IActionResult Temp() => _pages.Get("pages/parking-temp.html");

    [HttpGet("/pages/parking-access.html")]
    public IActionResult Access() => _pages.Get("pages/parking-access.html");
}
