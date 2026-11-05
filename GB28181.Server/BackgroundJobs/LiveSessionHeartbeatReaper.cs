using System;
using System.Threading;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Server.Data;
using GB28181.Servers;
using Microsoft.Extensions.Hosting;

namespace GB28181.Server.BackgroundJobs
{
    /// <summary>
    /// 点播会话心跳超时清扫。
    ///
    /// 播放页每 30 秒调用一次 VideoSession/KeepAlive；用户直接关掉页面（没点「停止」）后
    /// 心跳消失，服务端此前只是让保活记录自然过期，并不会通知设备停流，导致设备侧
    /// 会话一直占着并发路数（页面已关、设备还在推流）。这里在心跳超时后主动补发
    /// BYE / 停止回放，把僵尸会话收掉。
    ///
    /// 只清理「曾经收到过心跳」的会话：不调用保活接口的第三方接口调用方保持原有行为，不会被误停。
    /// </summary>
    public sealed class LiveSessionHeartbeatReaper : BackgroundService
    {
        private static readonly ILog logger = LogManager.GetLogger("RpcServer");

        /// <summary>扫描周期</summary>
        private static readonly TimeSpan Tick = TimeSpan.FromSeconds(15);

        /// <summary>心跳超时：前端 30 秒一次，连续 6 次收不到即视为页面已关闭</summary>
        private const int TimeoutSeconds = 180;

        private readonly ISIPServiceDirector _director;

        public LiveSessionHeartbeatReaper(ISIPServiceDirector director)
        {
            _director = director;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            logger.Info("点播会话心跳清扫已启动（每 " + (int)Tick.TotalSeconds + " 秒扫描，超时 "
                + TimeoutSeconds + " 秒自动停流）");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    Reap();
                }
                catch (Exception ex)
                {
                    logger.Error("点播会话心跳清扫异常：" + ex.Message);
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

        private void Reap()
        {
            DateTime now = DateTime.Now;
            foreach (KeepAliveInfo info in _director.GetAllKeepAliveInfo())
            {
                if (info == null || string.IsNullOrEmpty(info.Key) || !info.HeartbeatSeen) { continue; }
                if ((now - info.LastSeen).TotalSeconds < TimeoutSeconds) { continue; }

                string[] parts = info.Key.Split(',');
                if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
                {
                    _director.RemoveKeepAlive(info.Key);
                    continue;
                }

                string gbid = parts[0];
                string sessionId = parts[1];
                bool stopped = false;
                try
                {
                    // 回放走「停止回放」控制；实时/下载走 BYE
                    stopped = info.BusinessType == 1
                        ? _director.BackVideoStopPlayingControlReq(gbid, sessionId)
                        : _director.Stop(gbid, sessionId);
                }
                catch (Exception ex)
                {
                    logger.Warn("心跳超时停流异常: gbid=" + gbid + ", session=" + sessionId + ", " + ex.Message);
                }

                // 无论设备是否应答都清掉本地记录，避免同一僵尸会话被每轮反复清扫。
                _director.RemoveKeepAlive(info.Key);
                _director.RemoveLiveSession(gbid, sessionId);
                PlaySessionRecorder.RecordStop(sessionId, "HeartbeatTimeout");
                logger.Info("心跳超时自动停流: gbid=" + gbid + ", session=" + sessionId
                    + ", business=" + info.BusinessType + ", stopped=" + stopped);
            }
        }
    }
}
