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
    /// <para>读写都在内存缓存上完成（SIP 回调线程只做内存操作），磁盘/数据库写入由后台单线程队列执行。</para>
    /// <para>持久化后端可注入：控制台部署时由服务端注入 SQLite 后端（gb28181.db 的 gb_live_session 表，
    /// 统一备份与迁移）；未注入时保持原先的 JSON 文件方式（独立使用 / 测试场景）。</para>
    /// </summary>
    public static class LiveSessionStore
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

        /// <summary>持久化后端：由宿主进程注入（null = 使用 JSON 文件）</summary>
        public interface IPersistBackend
        {
            /// <summary>启动时读取全部历史记录（超期过滤由调用方负责）</summary>
            List<Record> Load();

            void Upsert(Record record);

            void Remove(string callId);
        }

        /// <summary>超过该时长的记录视为设备早已自行释放，不再补发 BYE</summary>
        private const int MaxAgeHours = 24;

        private static readonly object _sync = new object();
        private static readonly List<Record> _cache = new List<Record>();
        /// <summary>已删除的 CallId（防止库里的残留记录在重启合并时被“复活”）；进程重启后失效，属可接受的残留窗口</summary>
        private static readonly HashSet<string> _removedCallIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Channel<Action> _writeQueue =
            Channel.CreateUnbounded<Action>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = true
            });
        private static readonly ILog logger = AppState.logger;
        private static IPersistBackend _backend;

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
            // 后台单线程持久化：SIP 回调线程不能阻塞在 I/O 上
            _ = Task.Run(WriteLoopAsync);
        }

        /// <summary>宿主进程注入 SQLite 后端；以数据库为准合并一次（旧 JSON 数据由后端导入），
        /// 保留注入前已产生的内存记录，避免启动早期窗口内的新会话被丢弃。</summary>
        public static void SetBackend(IPersistBackend backend)
        {
            if (backend == null) { return; }
            lock (_sync)
            {
                _backend = backend;
                try
                {
                    List<Record> loaded = backend.Load() ?? new List<Record>();
                    DateTime limit = DateTime.Now.AddHours(-MaxAgeHours);
                    loaded = loaded.Where(r => r != null && !string.IsNullOrEmpty(r.CallId) && r.Created > limit).ToList();

                    // 以内存缓存为准（更新），仅把库里有、缓存里没有、且未被删除过的记录补进来
                    var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (Record r in _cache) { known.Add(r.CallId); }
                    foreach (Record r in loaded)
                    {
                        if (known.Add(r.CallId) && !_removedCallIds.Contains(r.CallId))
                        {
                            _cache.Add(r);
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger?.Warn("LiveSessionStore: 从数据库加载记录失败 " + ex.Message);
                }
            }
        }

        private static async Task WriteLoopAsync()
        {
            while (await _writeQueue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (_writeQueue.Reader.TryRead(out Action action))
                {
                    try
                    {
                        action();
                    }
                    catch (Exception ex)
                    {
                        logger?.Warn("LiveSessionStore: 持久化记录失败 " + ex.Message);
                    }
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

        private static List<Record> Snapshot()
        {
            lock (_sync)
            {
                return new List<Record>(_cache);
            }
        }

        /// <summary>JSON 兜底：原子写盘，先写临时文件再替换</summary>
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

        private static void QueueWrite(Action action)
        {
            _writeQueue.Writer.TryWrite(action);
        }

        public static void Upsert(Record record)
        {
            if (record == null || string.IsNullOrEmpty(record.CallId))
            {
                return;
            }

            lock (_sync)
            {
                _cache.RemoveAll(r => string.Equals(r.CallId, record.CallId, StringComparison.OrdinalIgnoreCase));
                _cache.Add(record);
                _removedCallIds.Remove(record.CallId);
            }

            IPersistBackend backend = _backend;
            if (backend != null)
            {
                Record clone = Clone(record);
                QueueWrite(() => backend.Upsert(clone));
            }
            else
            {
                QueueWrite(() => SaveToDisk(Snapshot()));
            }
        }

        public static void Remove(string callId)
        {
            if (string.IsNullOrEmpty(callId))
            {
                return;
            }

            bool changed;
            lock (_sync)
            {
                changed = _cache.RemoveAll(r => string.Equals(r.CallId, callId, StringComparison.OrdinalIgnoreCase)) > 0;
                if (changed) { _removedCallIds.Add(callId); }
            }
            if (!changed) { return; }

            IPersistBackend backend = _backend;
            if (backend != null)
            {
                string id = callId;
                QueueWrite(() => backend.Remove(id));
            }
            else
            {
                QueueWrite(() => SaveToDisk(Snapshot()));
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

        private static Record Clone(Record record)
        {
            return new Record
            {
                DeviceId = record.DeviceId,
                CallId = record.CallId,
                CSeq = record.CSeq,
                FromTag = record.FromTag,
                ToTag = record.ToTag,
                Created = record.Created
            };
        }
    }
}
