using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Servers;

namespace GB28181.Server.WebAdmin
{
    /// <summary>
    /// 监控后台「视频广场 → 刷新目录」：向在线设备下发 Catalog 查询，等目录落库后返回通道统计。
    /// 只服务于 /admin/api，不参与对外 /v1 接口。
    /// </summary>
    public sealed class WebAdminChannelRefreshService
    {
        /// <summary>等设备应答目录的上限；超时也返回当前已落库结果</summary>
        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(6);

        private readonly ISIPServiceDirector _director;
        private readonly ILog _logger;

        public WebAdminChannelRefreshService(ISIPServiceDirector director, ILog logger)
        {
            _director = director;
            _logger = logger;
        }

        public async Task<ChannelRefreshOutcome> RefreshAsync(CancellationToken cancellationToken)
        {
            List<DeviceRuntimeInfo> online = DeviceCommRegistry.Snapshot()
                .Where(d => d.Online)
                .ToList();

            if (online.Count == 0)
            {
                return ChannelRefreshOutcome.Fail("没有在线设备，未查询目录");
            }

            string baseline = GB28181.Server.Data.DeviceRepository.GetChannelStats().UpdatedAt;
            int sent = 0;
            foreach (DeviceRuntimeInfo device in online)
            {
                try
                {
                    _director.DeviceCatalogQuery(device.DeviceId);
                    sent++;
                }
                catch (Exception ex)
                {
                    _logger.Warn("监控后台刷新目录：下发查询失败 " + device.DeviceId + "，" + ex.Message);
                }
            }

            if (sent == 0)
            {
                return ChannelRefreshOutcome.Fail("目录查询下发失败，请检查设备状态");
            }

            // 目录由设备异步上报、DevicePersistenceService 异步落库；
            // 轮询 updated_at，尽量让页面刷新时能看到新结果，超时也不阻塞。
            DateTime deadline = DateTime.UtcNow.Add(WaitTimeout);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(300, cancellationToken).ConfigureAwait(false);
                if (string.CompareOrdinal(GB28181.Server.Data.DeviceRepository.GetChannelStats().UpdatedAt, baseline) > 0)
                {
                    break;
                }
            }

            GB28181.Server.Data.ChannelStats stats = GB28181.Server.Data.DeviceRepository.GetChannelStats();
            return ChannelRefreshOutcome.Ok(sent, stats.Count, stats.UpdatedAt,
                "已向 " + sent + " 台在线设备下发目录查询，当前通道 " + stats.Count + " 个");
        }
    }

    public sealed record ChannelRefreshOutcome(
        bool Success,
        int TotalDevices,
        int TotalChannels,
        string UpdatedAt,
        string Message)
    {
        public static ChannelRefreshOutcome Ok(int totalDevices, int totalChannels, string updatedAt, string message) =>
            new(true, totalDevices, totalChannels, updatedAt, message);

        public static ChannelRefreshOutcome Fail(string message) =>
            new(false, 0, 0, "", message);
    }
}
