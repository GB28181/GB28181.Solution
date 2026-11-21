using WebAdmin.Middleware;
using WebAdmin.Services;

// 监控后台（WebAdmin）只做前端宿主：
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
    // 目录查询等接口服务端最多等待 10 秒，这里留足余量；
    // 图像识别调大模型可能耗时 1~3 分钟（模型配置超时最长 300s），代理超时需大于它，否则会提前返回 502
    client.Timeout = TimeSpan.FromSeconds(330);
})
// 关闭 HttpClient 自带的 Cookie 容器：代理只应原样透传浏览器送来的 Cookie。
// 否则登录响应里的 Set-Cookie: gb_console=... 会被代理自动收下，之后每个经代理的请求都会被
// 追加这条「最后一次登录」的 Cookie，导致服务端把任何访问者都识别成最后登录的那个用户。
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false });

// 登录态校验：页面导航时带 Cookie 问一次服务端，超时要短，避免拖慢页面
builder.Services.AddHttpClient("authCheck", client =>
{
    client.Timeout = TimeSpan.FromSeconds(5);
})
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false });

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

// 未登录访问页面统一跳登录页（接口由反代与服务端各自鉴权）
app.UseMiddleware<AuthGateMiddleware>();

app.MapControllers();

app.Run();
