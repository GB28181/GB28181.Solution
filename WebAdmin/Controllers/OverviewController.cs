using GB28181.WebAdmin.Services;
using Microsoft.AspNetCore.Mvc;

namespace GB28181.WebAdmin.Controllers;

/// <summary>总览页。</summary>
public sealed class OverviewController : ControllerBase
{
    private readonly PageContentService _pages;

    public OverviewController(PageContentService pages)
    {
        _pages = pages;
    }

    [HttpGet("/pages/overview.html")]
    public IActionResult Index() => _pages.Get("pages/overview.html");
}
