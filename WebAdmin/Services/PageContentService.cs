using Microsoft.AspNetCore.Mvc;

namespace GB28181.WebAdmin.Services;

/// <summary>
/// 页面输出层：HTML 统一放在 Pages/（不在静态根内），只允许通过 Controller 返回。
/// </summary>
public sealed class PageContentService
{
    private readonly string _pagesRoot;

    public PageContentService(IWebHostEnvironment environment)
    {
        _pagesRoot = Path.Combine(environment.ContentRootPath, "Pages");
    }

    public IActionResult Get(string relativePath)
    {
        return new PhysicalFileResult(
            Path.Combine(_pagesRoot, relativePath),
            "text/html; charset=utf-8");
    }
}
