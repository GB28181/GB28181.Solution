using WebAdmin.Services;
using Microsoft.AspNetCore.Mvc;

namespace WebAdmin.Controllers;

/// <summary>客服工单相关页面。</summary>
public sealed class WorkOrderController : ControllerBase
{
    private readonly PageContentService _pages;

    public WorkOrderController(PageContentService pages)
    {
        _pages = pages;
    }

    [HttpGet("/pages/work-order.html")]
    public IActionResult List() => _pages.Get("pages/work-order.html");
}
