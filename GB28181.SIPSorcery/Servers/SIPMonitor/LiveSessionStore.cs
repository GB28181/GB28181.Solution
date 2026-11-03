using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Channels;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Sys;

namespace GB28181.Servers.SIPMonitor
{
    /// <summary>
    /// 实时点播会话的落盘记录。
    /// <para>目的：服务端进程重启后，设备侧仍挂着之前的会话；只要平台还留着 Call-ID / To-Tag，
    /// 就能补发 BYE 把设备侧会话释放掉，避免设备并发路数被占满、再次点播被拒（400/486）。</para>
    /// <para>读写都在内存缓存上完成（SIP 回调线程只做内存操作），磁盘写入由后台单线程队列执行，
    /// 并用「临时文件 + 原子替换」避免写一半崩溃损坏整个文件。</para>
    /// </summary>
    internal static class LiveSessionStore
    {
        public sealed class Record
        {
            public string DeviceId { get; set; }
            public string CallId { get; set; }
            public int CSeq { get; set; }
            public string FromTag { get; set; }
            public string ToTag { get; set; }
            public DateTime Created { get; set; }
        }

        /// <summary>超过该时长的记录视为设备早已自行释放，不再补发 BYE</summary>
        private const int MaxAgeHours = 24;

        private static readonly object _sync = new object();
        private static readonly List<Record> _cache = new List<Record>();
        private static readonly Channel<List<Record>> _writeQueue =
            Channel.CreateUnbounded<List<Record>>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = true
            });
        private static readonly ILog logger = AppState.logger;

        static LiveSessionStore()
        {
            try
            {
                _cache.AddRange(LoadFromDisk());
            }
            catch (Exception ex)
            {
                logger?.Warn("LiveSessionStore: 加载历史记录失败 " + ex.Message);
            }
            // 后台单线程写盘：SIP 回调线程不能阻塞在文件 I/O 上
            _ = Task.Run(WriteLoopAsync);
        }

        private static async Task WriteLoopAsync()
        {
            while (await _writeQueue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                // 只写最新一份快照（前面的已被后面的覆盖），避免中间态反复写盘
                List<Record> snapshot = null;
                while (_writeQueue.Reader.TryRead(out var next))
                {
                    snapshot = next;
                }
                if (snapshot != null)
                {
                    SaveToDisk(snapshot);
                }
            }
        }

        private static string FilePath
        {
            get
            {
                string dir = Path.Combine(AppContext.BaseDirectory, "state");
                try
                {
                    if (!Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                }
                catch
                {
                    // 目录不可写时退化为「记录失败但不影响点播」
                }
                return Path.Combine(dir, "live_sessions.json");
            }
        }

        private static List<Record> LoadFromDisk()
        {
            string path = FilePath;
            if (!File.Exists(path))
            {
                return new List<Record>();
            }

            var list = JsonSerializer.Deserialize<List<Record>>(File.ReadAllText(path));
            if (list == null)
            {
                return new List<Record>();
            }

            DateTime limit = DateTime.Now.AddHours(-MaxAgeHours);
            return list.Where(r => r != null && !string.IsNullOrEmpty(r.CallId) && r.Created > limit).ToList();
        }

        /// <summary>原子写盘：先写临时文件再替换，避免进程崩溃时损坏整个记录文件。</summary>
        private static void SaveToDisk(List<Record> list)
        {
            try
            {
                string path = FilePath;
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(list));
                File.Move(tmp, path, true);
            }
            catch (Exception ex)
            {
                logger?.Warn("LiveSessionStore: 写入记录失败 " + ex.Message);
            }
        }

        private static void QueueWrite(List<Record> snapshot)
        {
            _writeQueue.Writer.TryWrite(snapshot);
        }

        public static void Upsert(Record record)
        {
            if (record == null || string.IsNullOrEmpty(record.CallId))
            {
                return;
            }

            List<Record> snapshot;
            lock (_sync)
            {
                _cache.RemoveAll(r => string.Equals(r.CallId, record.CallId, StringComparison.OrdinalIgnoreCase));
                _cache.Add(record);
                snapshot = new List<Record>(_cache);
            }
            QueueWrite(snapshot);
        }

        public static void Remove(string callId)
        {
            if (string.IsNullOrEmpty(callId))
            {
                return;
            }

            List<Record> snapshot = null;
            lock (_sync)
            {
                if (_cache.RemoveAll(r => string.Equals(r.CallId, callId, StringComparison.OrdinalIgnoreCase)) > 0)
                {
                    snapshot = new List<Record>(_cache);
                }
            }
            if (snapshot != null)
            {
                QueueWrite(snapshot);
            }
        }

        public static List<Record> GetByDevice(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId))
            {
                return new List<Record>();
            }

            lock (_sync)
            {
                return _cache
                    .Where(r => string.Equals(r.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
        }

        /// <summary>按 Call-Id 查记录；找不到返回 null。供内存会话缓存缺失时重建 BYE 用。</summary>
        public static Record GetByCallId(string callId)
        {
            if (string.IsNullOrEmpty(callId))
            {
                return null;
            }

            lock (_sync)
            {
                return _cache.FirstOrDefault(r =>
                    string.Equals(r.CallId, callId, StringComparison.OrdinalIgnoreCase));
            }
        }
    }
}
