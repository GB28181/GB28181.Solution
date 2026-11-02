using GB28181.WebAdmin.Middleware;
using GB28181.WebAdmin.Services;

// 监控后台（GB28181.WebAdmin）只做前端宿主：
//   页面由 Controllers 输出（HTML 在 Pages/），静态资源在 web/，
//   接口调用统一由 Services/BackendProxyService 转发到 GB28181.Server。
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    WebRootPath = "web"
});

builder.Services.AddSingleton(BackendOptions.FromConfiguration(builder.Configuration));
builder.Services.AddSingleton<BackendProxyService>();
builder.Services.AddSingleton<PageContentService>();
builder.Services.AddControllers();

builder.Services.AddHttpClient("proxy", client =>
{
    // 目录查询等接口服务端最多等待 10 秒，这里留足余量
    client.Timeout = TimeSpan.FromSeconds(120);
});

var app = builder.Build();

// 接口路径（/v1、/swagger、/admin/api）先走代理，其余交给静态资源与 Controller
app.UseMiddleware<BackendProxyMiddleware>();

app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        // 控制台是运维页面，避免浏览器缓存旧版本
        ctx.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
    }
});

app.MapControllers();

app.Run();
