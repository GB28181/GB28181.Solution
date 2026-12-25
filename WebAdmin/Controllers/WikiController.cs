using WebAdmin.Services;
using Microsoft.AspNetCore.Mvc;

namespace WebAdmin.Controllers;

/// <summary>帮助文档页面。</summary>
public sealed class WikiController : ControllerBase
{
    private readonly PageContentService _pages;

    public WikiController(PageContentService pages)
    {
        _pages = pages;
    }

    [HttpGet("/wiki/")]
    [HttpGet("/wiki/index.html")]
    public IActionResult Index() => _pages.Get("wiki/index.html");

    [HttpGet("/wiki/manual.html")]
    public IActionResult Manual() => _pages.Get("wiki/manual.html");

    [HttpGet("/wiki/quickstart.html")]
    public IActionResult Quickstart() => _pages.Get("wiki/quickstart.html");

    [HttpGet("/wiki/api-doc.html")]
    public IActionResult ApiDoc() => _pages.Get("wiki/api-doc.html");

    [HttpGet("/wiki/developer.html")]
    public IActionResult Developer() => _pages.Get("wiki/developer.html");

    [HttpGet("/wiki/developer-api.html")]
    public IActionResult DeveloperApi() => _pages.Get("wiki/developer-api.html");

    [HttpGet("/wiki/developer-tutorial-01.html")]
    public IActionResult DeveloperTutorial01() => _pages.Get("wiki/developer-tutorial-01.html");

    [HttpGet("/wiki/developer-tutorial-02.html")]
    public IActionResult DeveloperTutorial02() => _pages.Get("wiki/developer-tutorial-02.html");

    [HttpGet("/wiki/developer-tutorial-03.html")]
    public IActionResult DeveloperTutorial03() => _pages.Get("wiki/developer-tutorial-03.html");

    [HttpGet("/wiki/developer-examples.html")]
    public IActionResult DeveloperExamples() => _pages.Get("wiki/developer-examples.html");
}
