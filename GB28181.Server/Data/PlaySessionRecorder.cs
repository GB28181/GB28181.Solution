using System;
using System.Collections.Concurrent;

namespace GB28181.Server.Data
{
    /// <summary>点播会话的开始/结束事件（由 gRPC 线程产生，由持久化后台任务消费）</summary>
    internal sealed class PlaySessionEvent
    {
        public string SessionId;
        public string DeviceId;
        public string BusinessType;
        public string MediaIp;
        public int MediaPort;
        public uint Ssrc;
        public DateTime StartedAt;
        /// <summary>false = 开始，true = 结束</summary>
        public bool Stop;
        public string EndReason;
    }

    /// <summary>
    /// 点播会话事件队列。
    ///
    /// gRPC 接口（StartLive/StartPlayback/StartDownload/Stop）成功返回时只入队，
    /// 真正的 SQLite 写在 <see cref="DevicePersistenceService"/> 的周期任务里，
    /// 避免把磁盘 IO 放在处理点播请求的线程上。
    /// 队列有上限：磁盘长时间不可写时丢最旧的，不能无界增长。
    /// </summary>
    internal static class PlaySessionRecorder
    {
        private const int MaxPending = 500;

        private static readonly ConcurrentQueue<PlaySessionEvent> _events = new ConcurrentQueue<PlaySessionEvent>();

        /// <summary>点播成功后调用（实时/回放/下载）</summary>
        internal static void RecordStart(string deviceId, string sessionId, string businessType,
            string mediaIp, int mediaPort, uint ssrc)
        {
            if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(deviceId)) { return; }
            _events.Enqueue(new PlaySessionEvent
            {
                SessionId = sessionId,
                DeviceId = deviceId,
                BusinessType = businessType,
                MediaIp = mediaIp,
                MediaPort = mediaPort,
                Ssrc = ssrc,
                StartedAt = DateTime.Now,
                Stop = false
            });
            Trim();
        }

        /// <summary>停止会话成功后调用</summary>
        internal static void RecordStop(string sessionId, string endReason)
        {
            if (string.IsNullOrEmpty(sessionId)) { return; }
            _events.Enqueue(new PlaySessionEvent
            {
                SessionId = sessionId,
                Stop = true,
                EndReason = endReason
            });
            Trim();
        }

        internal static bool TryDequeue(out PlaySessionEvent item)
        {
            return _events.TryDequeue(out item);
        }

        private static void Trim()
        {
            while (_events.Count > MaxPending)
            {
                PlaySessionEvent ignored;
                if (!_events.TryDequeue(out ignored)) { break; }
            }
        }
    }
}
