using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Server.Data;
using GB28181.Servers;
using Microsoft.Extensions.Hosting;

namespace GB28181.Server.BackgroundJobs
{
    /// <summary>
    /// 设备离线自动建工单：每 30 秒对比一次在线状态，发现「在线 → 离线」跃变时
    /// 生成一条来源为「自动」的客服工单（同设备 30 分钟内已有未完成工单则不重复建）。
    /// 首次扫描只记录状态，不为启动前就已离线的设备刷工单。
    /// </summary>
    public sealed class WorkOrderAutoService : BackgroundService
    {
        private static readonly ILog logger = LogManager.GetLogger("RpcServer");
        private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);
        private const int DedupeMinutes = 30;

        private readonly Dictionary<string, bool> _lastOnline =
            new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        /// <summary>本进程启动时间：只有启动后还收到过消息的设备，离线跃变才算真实掉线</summary>
        private DateTime _startedAt = DateTime.Now;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _startedAt = DateTime.Now;
            // 等 SIP 注册/心跳采集起来，避免把启动瞬间的「未知」当成离线跃变
            try { await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken); }
            catch (OperationCanceledException) { return; }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    Scan();
                }
                catch (Exception ex)
                {
                    logger.Warn("设备离线自动建单扫描失败: " + ex.Message);
                }

                try { await Task.Delay(Tick, stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }

        private void Scan()
        {
            List<DeviceRuntimeInfo> devices = DeviceCommRegistry.Snapshot();
            Dictionary<string, DeviceProfile> profiles = DeviceProfileRepository.LoadProfiles();

            foreach (DeviceRuntimeInfo device in devices)
            {
                string id = device.DeviceId ?? "";
                if (id.Length == 0) { continue; }

                bool previous;
                bool firstSeen = !_lastOnline.TryGetValue(id, out previous);
                _lastOnline[id] = device.Online;
                // 只在「上一次在线、这一次离线」时建单；首次扫描与持续离线都跳过
                if (firstSeen || !previous || device.Online) { continue; }

                /* 启动时寄存器会从数据库恢复上次的注册/心跳时间，长期离线的设备会先被判为在线、
                   再因超时变离线，从而误刷工单。只有本进程启动后仍收到过消息（注册/心跳/其他）
                   的设备，才认为这次「在线→离线」是真实掉线。 */
                if (!SeenAliveSinceStart(device)) { continue; }

                DeviceProfile profile;
                profiles.TryGetValue(id, out profile);
                // 虚拟设备不参与真实在线判定，跳过
                if (profile != null && string.Equals(profile.Form, "virtual", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string name = profile != null && !string.IsNullOrWhiteSpace(profile.Alias)
                    ? profile.Alias.Trim() : id;
                string content = "设备 " + id + " 于 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") +
                    " 判定离线（超过注册/心跳阈值未收到消息）。\n请检查设备供电、网络与 SIP 注册状态。";
                long orderId = WorkOrderRepository.CreateAutoOrder("设备离线：" + name, "设备故障", "高",
                    id, name, content, DedupeMinutes);
                if (orderId > 0)
                {
                    logger.Info("设备离线已自动建单: " + id + " → 工单 #" + orderId);
                }
            }
        }

        /// <summary>本进程启动后是否收到过该设备的注册 / 心跳 / 其他消息</summary>
        private bool SeenAliveSinceStart(DeviceRuntimeInfo device)
        {
            return Parse(device.LastRegister) >= _startedAt
                || Parse(device.LastKeepalive) >= _startedAt
                || Parse(device.LastMessage) >= _startedAt;
        }

        private static DateTime Parse(string value)
        {
            DateTime parsed;
            return DateTime.TryParse(value, out parsed) ? parsed : DateTime.MinValue;
        }
    }
}
