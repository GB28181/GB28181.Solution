using GB28181.WebAdmin.Services;
using Microsoft.AspNetCore.Mvc;

namespace GB28181.WebAdmin.Controllers;

/// <summary>事件 / 报警页。</summary>
public sealed class EventController : ControllerBase
{
    private readonly PageContentService _pages;

    public EventController(PageContentService pages)
    {
        _pages = pages;
    }

    [HttpGet("/pages/event.html")]
    public IActionResult Index() => _pages.Get("pages/event.html");
}
