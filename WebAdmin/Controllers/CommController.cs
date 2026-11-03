using GB28181.WebAdmin.Services;
using Microsoft.AspNetCore.Mvc;

namespace GB28181.WebAdmin.Controllers;

/// <summary>通讯记录页（设备 SIP 通讯 + 流媒体服务器响应）。</summary>
public sealed class CommController : ControllerBase
{
    private readonly PageContentService _pages;

    public CommController(PageContentService pages)
    {
        _pages = pages;
    }

    [HttpGet("/pages/comm.html")]
    public IActionResult Index() => _pages.Get("pages/comm.html");
}
