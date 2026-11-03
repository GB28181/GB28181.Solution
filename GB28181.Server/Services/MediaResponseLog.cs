using System;
using System.Collections.Generic;

namespace GB28181.Server.Services
{
    /// <summary>
    /// 一条流媒体服务器响应记录（平台调用流媒体 HTTP API 后得到的结果）。
    /// </summary>
    public sealed class MediaResponseRecord
    {
        public string Time { get; set; }
        public string ServerId { get; set; }
        public string ServerName { get; set; }
        public string ServerType { get; set; }
        /// <summary>操作：状态探测 / 获取流列表</summary>
        public string Action { get; set; }
        public string Endpoint { get; set; }
        public bool Success { get; set; }
        public int LatencyMs { get; set; }
        public string Detail { get; set; }
    }

    /// <summary>
    /// 流媒体服务器响应记录（进程内环形缓冲，只保留最近 <see cref="MaxEntries"/> 条）。
    ///
    /// 记录点放在平台真正发出 HTTP 请求的地方（MediaServerStore 的探测与流列表），
    /// 不额外发起请求，也不阻塞调用线程。
    /// </summary>
    public static class MediaResponseLog
    {
        private const int MaxEntries = 1000;

        private static readonly object _sync = new object();
        private static readonly List<MediaResponseRecord> _entries = new List<MediaResponseRecord>();

        public static void Record(string serverId, string serverName, string serverType,
            string action, string endpoint, bool success, int latencyMs, string detail)
        {
            var entry = new MediaResponseRecord
            {
                Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ServerId = serverId ?? "",
                ServerName = serverName ?? "",
                ServerType = serverType ?? "",
                Action = action ?? "",
                Endpoint = endpoint ?? "",
                Success = success,
                LatencyMs = latencyMs,
                Detail = detail ?? ""
            };

            lock (_sync)
            {
                _entries.Add(entry);
                if (_entries.Count > MaxEntries)
                {
                    _entries.RemoveRange(0, _entries.Count - MaxEntries);
                }
            }
        }

        /// <summary>最近的响应记录（新的在前）</summary>
        public static List<MediaResponseRecord> Query(int limit)
        {
            if (limit <= 0 || limit > MaxEntries) { limit = 200; }
            lock (_sync)
            {
                int skip = Math.Max(0, _entries.Count - limit);
                var list = _entries.GetRange(skip, _entries.Count - skip);
                list.Reverse();
                return list;
            }
        }

        public static int Count
        {
            get { lock (_sync) { return _entries.Count; } }
        }
    }
}
