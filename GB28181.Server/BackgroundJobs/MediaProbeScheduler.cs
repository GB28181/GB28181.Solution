using System;
using System.Threading;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Server.OpenApi.Core;
using GB28181.Service.Protos.MediaServer;
using Microsoft.Extensions.Hosting;

namespace GB28181.Server.BackgroundJobs
{
    /// <summary>
    /// 流媒体服务器状态定时探查。
    ///
    /// 参考 GuPiaoWebServer 的 BackgroundJobs：用一个纯 BackgroundService 轮询，
    /// 不引入 Quartz / Hangfire。区别在于「多久探一次」不是写死的 cron，而是由
    /// SQLite 表 probe_schedule 驱动 —— 每台服务器一行，页面上新增/修改服务器时
    /// 设置探查间隔（0 = 关闭），后台每 5 秒检查一次到期项即可。
    /// </summary>
    public sealed class MediaProbeScheduler : BackgroundService
    {
        private static readonly ILog logger = LogManager.GetLogger("RpcServer");

        /// <summary>旧数据（升级前已存在的服务器）补的默认间隔</summary>
        private const int DefaultIntervalSeconds = 30;

        /// <summary>扫描周期：比最快允许的探查间隔小即可，不需要很精确</summary>
        private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                MediaProbeSchedule.EnsureCreated();
                // 升级兼容：表里没有的服务器补一行默认计划（已存在的不覆盖）
                foreach (var id in MediaServerStore.GetServerIds())
                {
                    MediaProbeSchedule.EnsureRow(id, DefaultIntervalSeconds);
                }
                logger.Info("流媒体服务器定时探查已启动（表 probe_schedule，默认 " + DefaultIntervalSeconds + " 秒）");
            }
            catch (Exception ex)
            {
                logger.Error("流媒体服务器定时探查初始化失败：" + ex.Message);
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var due = MediaProbeSchedule.GetDueIds();
                    foreach (var id in due)
                    {
                        if (stoppingToken.IsCancellationRequested) break;

                        // 探测本身是 async 网络调用（HttpClient 超时 4 秒）
                        var item = await MediaServerStore.ProbeByIdAsync(id);
                        if (item == null)
                        {
                            // 配置已删除，计划行也清掉
                            MediaProbeSchedule.Remove(id);
                            continue;
                        }
                        // 探测本身已写入状态缓存；计划行由 Probe 内部 MarkRun 记录
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.Error("流媒体服务器定时探查异常：" + ex.Message);
                }

                try
                {
                    await Task.Delay(Tick, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}
