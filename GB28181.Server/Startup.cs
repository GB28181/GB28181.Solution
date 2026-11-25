using System.Globalization;
using System.Linq;
using GB28181.BuiltInMedia;
using GB28181.Cache;
using GB28181.Config;
using GB28181.Logger4Net;
using GB28181.Server.Main;
using GB28181.Server.Message;
using GB28181.Server.Settings;
using GB28181.Server.WebAdmin;
using GB28181.Server.WebAdmin.Security;
using GB28181.Servers;
using GB28181.Servers.SIPMessages;
using GB28181.Servers.SIPMonitor;
using GB28181.Service.Protos.DeviceCatalog;
using GB28181.Service.Protos.DeviceEvent;
using GB28181.Service.Protos.DeviceFeature;
using GB28181.Service.Protos.MediaServer;
using GB28181.Service.Protos.PlatformConfig;
using GB28181.Service.Protos.Ptz;
using GB28181.Service.Protos.Video;
using GB28181.Service.Protos.VideoRecord;
using GB28181.Sys.Model;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerUI;

namespace GB28181.Service
{
    public class Startup
    {

        public IConfiguration Configuration { get; }
        private readonly IWebHostEnvironment _env;

        public Startup(IConfiguration configuration, IWebHostEnvironment env)
        {
            Configuration = configuration;
            _env = env;
        }

        // This method gets called by the runtime. Use this method to add services to the container.
        // For more information on how to configure your application, visit https://go.microsoft.com/fwlink/?LinkID=398940
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton(Configuration);
            services.Configure<DbConfig>(Configuration.GetSection("DbConfig"));
            services.AddSingleton<IMainProcess, MainProcess>();
            services.AddHostedService<GBService>();
            // 流媒体服务器状态定时探查：间隔由 Config/schedule.db 的 probe_schedule 表驱动
            services.AddHostedService<GB28181.Server.BackgroundJobs.MediaProbeScheduler>();
            // 点播会话心跳超时清扫：播放页关掉后心跳消失，超时主动向设备停流
            services.AddHostedService<GB28181.Server.BackgroundJobs.LiveSessionHeartbeatReaper>();
            // 设备离线自动建客服工单（在线→离线跃变，30 分钟内同设备不重复）
            services.AddHostedService<GB28181.Server.BackgroundJobs.WorkOrderAutoService>();
            // 设备/通道/注册记录持久化（SQLite: Config/gb28181.db），重启后控制台仍有历史
            services.AddHostedService<GB28181.Server.Data.DevicePersistenceService>();
            // 监控后台（WebAdmin）专用接口的服务层；接口挂在 /admin/api，与 /v1 公开接口分开
            services.AddSingleton<GB28181.Server.WebAdmin.WebAdminChannelRefreshService>();
            // 视频内容识别任务管理（按通道维度单任务，OpenCV 检测 / AI 大模型识别）
            services.AddSingleton<VideoVision.Detection.VisionInferencePool>();
            services.AddSingleton<VideoVision.Pipeline.VisionTaskManager>();
            // 内置流媒体（RTP 收流 + PS→H264 + WebRTC 应答）：使用独立端口
            // （默认 8038/tcp、9010/udp、22807/udp），可与 ZLMediaKit 同时运行
            services.AddHostedService<BuiltInMediaService>();
            // 录像按 file/{设备码}/{通道码}/{日期}/video 分目录落盘；解析不到通道时退回录像根目录
            BuiltInMediaHooks.SetRecordSubDirResolver(streamName =>
            {
                uint ssrc;
                if (!uint.TryParse(streamName, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ssrc))
                {
                    return "";
                }

                // 点播会话入库与首包 RTP 存在先后竞争，查不到时短暂重试，避免首个文件落到根目录
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    string deviceId;
                    string channelId;
                    if (GB28181.Server.Data.DeviceRepository.ResolveSsrcChannel(ssrc, out deviceId, out channelId))
                    {
                        return GB28181.Server.Services.FileStorage.VideoSubDir(deviceId, channelId, System.DateTime.Now);
                    }
                    System.Threading.Thread.Sleep(400);
                }
                return "";
            });
            services.AddGrpc();

            //添加grpchttpapi的引用
            services.AddGrpcHttpApi();

            // /open/api RESTful 接口（OpenApi/Controllers/*，统一 RespResult 返回体）
            services.AddControllers();


            services.AddSingleton<ILog, Logger>()
                            .AddSingleton<ISipStorage, SipStorage>()
                            .AddSingleton<MediaEventSource>()
                            .AddSingleton<MessageHub>()
                            .AddSingleton<CatalogEventsProc>()
                            .AddSingleton<AlarmEventsProc>()
                            .AddSingleton<DeviceEventsProc>()
                            // 必须是单例：它既是各接口共享的会话/设备缓存（会话保活、目录通知队列、
                            // 设备异步上报结果都要跨请求可见），又在构造函数里订阅 SIPMessageCore
                            // 的事件；用 Scoped 会导致每个请求新增一批事件处理器且永不退订。
                            .AddSingleton<ISIPServiceDirector, SIPServiceDirector>()
                            .AddTransient<ISIPMonitorCore, SIPMonitorCore>()
                            .AddSingleton<ISipMessageCore, SIPMessageCore>()
                            // 事务引擎必须单例：SIPTransport 的所有进行中事务都挂在它上面，
                            // 用 Transient 会让入站消息和事务清理操作不同的实例。
                            .AddSingleton<ISIPTransactionEngine, SIPTransactionEngine>()
                            // 必须显式传 queueIncoming=true：
                            // 直接 AddSingleton<ISIPTransport, SIPTransport>() 时，DI 会选中
                            // SIPTransport(ISIPTransactionEngine, bool queueIncoming = false) 这个重载，
                            // 结果 m_queueIncoming=false → 入站处理线程（ProcessInMessage）不启动 →
                            // RemoveExpiredTransactions() 永不执行 → 事务只增不减，累计到
                            // MaxReliableTranismissionsCount(5000) 后所有 SIP 请求（含点播 INVITE）
                            // 报 “Pending transactions list is full.”（实测约 4.8 小时后复现）。
                            .AddSingleton<ISIPTransport>(sp => new SIPTransport(
                                sp.GetRequiredService<ISIPTransactionEngine>(), true))
                            .AddSingleton<ISIPRegistrarCore, SIPRegistrarCore>()
                            .AddSingleton<IMemoCache<Camera>, DeviceObjectCache>()
                            .AddScoped<VideoSession.VideoSessionBase, SSMediaSessionImpl>()
                            .AddScoped<PtzControl.PtzControlBase, PtzControlImpl>()
                            .AddScoped<DeviceCatalog.DeviceCatalogBase, DeviceCatalogImpl>()
                            .AddScoped<DeviceFeature.DeviceFeatureBase, DeviceFeatureImpl>()
                            .AddScoped<DeviceEvent.DeviceEventBase, DeviceEventImpl>()
                            .AddScoped<MediaServer.MediaServerBase, MediaServerImpl>()
                            // 注意：这里必须写全名定位——platform 的 proto 服务类
                            // GB28181.Service.Protos.PlatformConfig.PlatformConfig 与既有的
                            // GB28181.Config.PlatformConfig 同名，简写会触发 CS0104 二义性错误。
                            .AddScoped<GB28181.Service.Protos.PlatformConfig.PlatformConfig.PlatformConfigBase,
                                       GB28181.Service.Protos.PlatformConfig.PlatformConfigImpl>()
                            .AddScoped<VideoOnDemand.VideoOnDemandBase, VideoOnDemandImpl>();

            services.AddSwaggerGen(c =>
            {
                c.SwaggerDoc("v1", new OpenApiInfo { Title = "gRPC HTTP API Example", Version = "v1" });
                // 不同 proto 包下存在同名消息（如 DeviceFeature.Instance / DeviceCatalog.Instance），
                // Swashbuckle 默认以类型名作为 schemaId，重名会抛 SwaggerGeneratorException，
                // 使 /swagger/v1/swagger.json 直接 500。改用全名（含命名空间）避免冲突。
                c.CustomSchemaIds(type => type.FullName ?? type.Name);
            });
            services.AddGrpcSwagger();

        }

        // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            // 与物联后台（WebAdmin）会话打通：注入后台 Cookie 校验所需的配置
            GB28181.Server.WebAdmin.Security.WebAdminSessionBridge.Initialize(Configuration);

            // 平台接入配置以数据库为准（state 挂载卷，重建容器不丢）：
            // SIP 初始化仍读 Config/gb28181.xml，这里在启动前把库里的值回写到文件。
            try
            {
                GB28181.Server.OpenApi.Core.PlatformConfigStore.ApplyToFile();
            }
            catch (System.Exception ex)
            {
                GB28181.Logger4Net.LogManager.GetLogger("RpcServer")
                    .Warn("启动时回写平台配置失败: " + ex.Message);
            }

            // 流媒体服务器清单同理：数据库为准，回写 Config/mediaServers.json 供 BuiltInMedia 启动读取。
            try
            {
                GB28181.Server.OpenApi.Core.MediaServerStore.ApplyToFile();
            }
            catch (System.Exception ex)
            {
                GB28181.Logger4Net.LogManager.GetLogger("RpcServer")
                    .Warn("启动时回写流媒体清单失败: " + ex.Message);
            }

            // 点播会话记录并入主库 gb28181.db（与设备/账号/配置统一备份迁移）；
            // 旧的 state/live_sessions.json 会在后端首次加载时自动导入。
            try
            {
                GB28181.Servers.SIPMonitor.LiveSessionStore.SetBackend(
                    new GB28181.Server.Data.SqliteLiveSessionBackend());
            }
            catch (System.Exception ex)
            {
                GB28181.Logger4Net.LogManager.GetLogger("RpcServer")
                    .Warn("注入会话记录 SQLite 后端失败（回退 JSON 文件）: " + ex.Message);
            }

            // 通道编码 → 设备编码 的兜底解析：服务刚重启时目录缓存为空，
            // 若不注入这条解析，按通道编码点播 / 云台会误报「设备未注册或不可寻址」。
            try
            {
                ISIPServiceDirector director =
                    app.ApplicationServices.GetService(typeof(ISIPServiceDirector)) as ISIPServiceDirector;
                if (director != null)
                {
                    director.SetChannelDeviceResolver(
                        channelId => GB28181.Server.Data.DeviceRepository.ResolveDeviceOfChannel(channelId));
                    // 录像检索「查 NVR 编码 = 查其所有通道」：目录缓存为空时用持久化通道表兜底展开
                    director.SetDeviceChannelResolver(
                        deviceId => GB28181.Server.Data.DeviceRepository
                            .LoadChannels(deviceId)
                            .Select(c => c.ChannelId)
                            .ToList());
                }
            }
            catch (System.Exception ex)
            {
                GB28181.Logger4Net.LogManager.GetLogger("RpcServer")
                    .Warn("注册通道归属解析器失败: " + ex.Message);
            }

            // 后台定时探查是静态入口，启动时把单例点播会话管理器交给流媒体服务，
            // 供「切换服务器 / 服务器掉线恢复」时清空实时点播复用缓存。
            MediaServerImpl.SetSipServiceDirector(
                app.ApplicationServices.GetService(typeof(ISIPServiceDirector)) as ISIPServiceDirector);

            // 内置流媒体有新观看端接入时，主动让设备产生一个关键帧：
            // 流通常在 GOP 中间，只能等设备自己的 I 帧间隔（常见 3~12 秒），期间浏览器是绿屏。
            BuiltInMediaHooks.SetKeyFrameRequester(streamName =>
            {
                var keyFrameLog = GB28181.Logger4Net.LogManager.GetLogger("RpcServer");
                uint ssrc;
                if (!uint.TryParse(streamName, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ssrc))
                {
                    keyFrameLog.Warn("内置流媒体：流名 " + streamName + " 不是 SSRC，无法请求关键帧");
                    return false;
                }
                string deviceId;
                string channelId;
                if (!GB28181.Server.Data.DeviceRepository.ResolveSsrcChannel(ssrc, out deviceId, out channelId))
                {
                    keyFrameLog.Warn("内置流媒体：SSRC " + streamName
                                     + " 在点播会话里查不到通道，无法请求关键帧");
                    return false;
                }
                var director =
                    app.ApplicationServices.GetService(typeof(ISIPServiceDirector)) as ISIPServiceDirector;
                var monitor = director?.GetTargetMonitorService(channelId);
                if (monitor == null)
                {
                    keyFrameLog.Warn("内置流媒体：通道 " + channelId
                                     + " 没有可用的 SIP 监控实例，无法请求关键帧");
                    return false;
                }
                try
                {
                    monitor.MakeKeyFrameRequest(channelId);
                }
                catch (System.Exception ex)
                {
                    keyFrameLog.Warn("内置流媒体：关键帧请求异常（通道 " + channelId + "）：" + ex.Message);
                    return false;
                }
                keyFrameLog.Info("内置流媒体：请设备 " + deviceId + " 立即发送关键帧（通道 " + channelId + "）");
                return true;
            });

            if (env.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }
            else
            {
                app.UseExceptionHandler("/Error");
                app.UseHsts();
            }
            app.UseRequestLocalization(new RequestLocalizationOptions
            {
                DefaultRequestCulture = new RequestCulture("zh-CN"),
                // Formatting numbers, dates, etc.
                SupportedCultures = new[] { new CultureInfo("en-US"), new CultureInfo("zh-CN") }
            });
            // app.UseHttpsRedirection();

            // 控制台前端已迁至 WebAdmin/web，由 WebAdmin 独立托管；
            // 服务端只提供 gRPC / REST / Swagger，不再托管静态页面。
            app.UseSwagger();
            app.UseSwaggerUI(options =>
            {
                options.SwaggerEndpoint("/swagger/v1/swagger.json", "gRPC HTTP API Example V1");
                options.DisplayOperationId();
                options.DisplayRequestDuration();
                options.DocExpansion(DocExpansion.Full);
                options.EnableDeepLinking();
                options.EnableFilter();
                options.ShowExtensions();
                options.EnableValidator();
            });

            app.UseRouting();

            // 操作日志：记录控制台对 /open/v1/* 的调用流水（旁路，不改变业务行为）
            app.UseMiddleware<GB28181.Server.WebAdmin.OperationLogMiddleware>();

            // 控制台接口鉴权：/admin/api/* 需登录（登录/登出等 auth 接口自行判断）
            app.UseMiddleware<GB28181.Server.WebAdmin.Security.ConsoleAuthMiddleware>();

            // app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGrpcService<PtzControlImpl>();
                endpoints.MapGrpcService<DeviceFeatureImpl>();
                endpoints.MapGrpcService<DeviceEventImpl>();
                endpoints.MapGrpcService<MediaServerImpl>();
                endpoints.MapGrpcService<PlatformConfigImpl>();
                endpoints.MapGrpcService<DeviceCatalogImpl>();
                endpoints.MapGrpcService<VideoOnDemandImpl>();
                endpoints.MapGrpcService<SSMediaSessionImpl>();
                //endpoints.MapGrpcService<DeviceManageImpl>(); // 没有加载
                // /open/api RESTful 接口（OpenApi/Controllers/*）
                endpoints.MapControllers();
                // 监控后台接口：/admin/api/*，仅服务控制台页面
                endpoints.MapWebAdminApi();
                // 控制台账号 / 角色 / 系统操作日志
                endpoints.MapSecurityApi();
                endpoints.MapGet("/", async context =>
                {
                    await context.Response.WriteAsync("Communication with gRPC endpoints must be made through a gRPC client. To learn how to create a client, visit: https://go.microsoft.com/fwlink/?linkid=2086909");
                });
            });
        }
    }
}
