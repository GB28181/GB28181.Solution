using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Servers;
using GB28181.Servers.SIPMessages;
using GB28181.Sys.XML;
using Microsoft.Extensions.Hosting;

namespace GB28181.Server.Data
{
    /// <summary>
    /// 设备/通道/注册记录的持久化后台任务。
    ///
    /// SIP 线程只负责把事件塞进内存队列（注册/注销事件、目录应答），
    /// 真正的 SQLite 写入都在这个后台循环里做，避免磁盘 IO 卡住 SIP 收发。
    /// 设备在线状态没有事件可订阅，按 5 秒一次的周期与内存快照做差异比对，只写变化的行。
    /// </summary>
    public sealed class DevicePersistenceService : BackgroundService
    {
        private static readonly ILog logger = LogManager.GetLogger("Persistence");

        private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);

        /// <summary>队列上限：磁盘长时间不可写时丢最旧的，不能无界增长</summary>
        private const int MaxPending = 200;

        /// <summary>信令追溯单独给更大的上限（消息量比注册多一个量级）</summary>
        private const int MaxPendingTrace = 2000;

        /// <summary>信令追溯默认保留天数（可在系统配置里调整）</summary>
        private const int DefaultTraceRetentionDays = 7;

        /// <summary>注册流水默认保留天数（可在系统配置里调整）</summary>
        private const int DefaultRegistrationRetentionDays = 30;

        /// <summary>清理间隔：不必每 5 秒都扫一遍表</summary>
        private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

        /// <summary>点播会话最长存活时间：超过即视为异常残会话，强制收尾</summary>
        private static readonly TimeSpan MaxSessionAge = TimeSpan.FromHours(24);

        /// <summary>
        /// 保活核对宽限期：会话开始后的这段时间不查保活，避免「先登记、后写库」的时序把正常会话误判为已结束。
        /// 所有登记点都是先 SetKeepAlive 再 RecordStart，这里只是额外保险。
        /// </summary>
        private static readonly TimeSpan KeepAliveGrace = TimeSpan.FromSeconds(30);

        /// <summary>分页目录「到齐」后的静默期：期间又有分页到达就顺延，避免把后续分页里的通道误删</summary>
        private static readonly TimeSpan CatalogSettle = TimeSpan.FromSeconds(10);

        /// <summary>一轮目录累积的最长跨度：超过就丢弃重来（防止跨轮次混拼）</summary>
        private static readonly TimeSpan CatalogCycleMax = TimeSpan.FromMinutes(10);

        /// <summary>一台设备本轮目录的分页累积结果</summary>
        private sealed class CatalogSync
        {
            public readonly Dictionary<string, Catalog.Item> Items =
                new Dictionary<string, Catalog.Item>(StringComparer.OrdinalIgnoreCase);
            public int SumNum;
            public DateTime FirstPageAt;
            public DateTime DeleteAt;
            public bool Complete;
        }

        private sealed class RegistrationEvent
        {
            public string DeviceId;
            public string RemoteEP;
            public bool Unregistered;
            public string ReportedVersion;
            public string EffectiveVersion;
            public string EffectiveVersionSource;
            public DateTime OccurredAt;
        }

        private sealed class TraceEvent
        {
            public string DeviceId;
            public string RemoteEP;
            public string OccurredAt;
            public string Direction;
            public string Method;
            public string CmdType;
            public string Summary;
        }

        private readonly ISipMessageCore _sipCore;
        private readonly ISIPServiceDirector _director;
        private readonly ConcurrentQueue<RegistrationEvent> _registrations = new ConcurrentQueue<RegistrationEvent>();
        private readonly ConcurrentQueue<TraceEvent> _traces = new ConcurrentQueue<TraceEvent>();
        private readonly ConcurrentQueue<Catalog> _catalogs = new ConcurrentQueue<Catalog>();

        /// <summary>设备编码 → 本轮目录的分页累积（判断目录是否已完整，用于差集删除通道）</summary>
        private readonly Dictionary<string, CatalogSync> _catalogSyncs =
            new Dictionary<string, CatalogSync>(StringComparer.OrdinalIgnoreCase);
        private readonly object _catalogSyncLock = new object();

        /// <summary>当前仍处于 PLAYING 的会话（sessionId → 会话），用于离线/超时对账</summary>
        private readonly Dictionary<string, ActivePlaySession> _activeSessions =
            new Dictionary<string, ActivePlaySession>(StringComparer.Ordinal);

        private DateTime _lastPrune = DateTime.MinValue;

        /// <summary>上次已落库的设备状态签名（deviceId → remoteEP|online|时间戳），用于避免每 5 秒全量重写</summary>
        private readonly Dictionary<string, string> _lastWritten =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public DevicePersistenceService(ISipMessageCore sipCore, ISIPServiceDirector director)
        {
            _sipCore = sipCore;
            _director = director;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                GbDatabase.Ensure();
                RestoreDevices();
                CloseOrphanedSessions();

                // 注册结果由 SIP 注册器回调，目录由 SIP 消息核心回调；两者都只入队
                DeviceCommRegistry.RegistrationChanged += OnRegistrationChanged;
                DeviceCommRegistry.CommEntryAdded += OnCommEntryAdded;
                if (_sipCore != null)
                {
                    _sipCore.OnCatalogReceived += OnCatalogReceived;
                }

                SyncDevices();
                logger.Info("设备持久化已启动（SQLite: " + GbDatabase.DbPath + "）");
            }
            catch (Exception ex)
            {
                logger.Error("设备持久化初始化失败：" + ex.Message);
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    SyncDevices();
                    DrainRegistrations();
                    DrainTraces();
                    DrainCatalogs();
                    DrainPlaySessions();
                    ReconcilePlaySessions();
                    PruneIfDue();
                }
                catch (Exception ex)
                {
                    logger.Error("设备持久化写入异常：" + ex.Message);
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

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            DeviceCommRegistry.RegistrationChanged -= OnRegistrationChanged;
            DeviceCommRegistry.CommEntryAdded -= OnCommEntryAdded;
            if (_sipCore != null)
            {
                _sipCore.OnCatalogReceived -= OnCatalogReceived;
            }
            // 退出前尽量把队列里剩下的写完，避免最后一次注册/目录丢失
            try
            {
                DrainRegistrations();
                DrainTraces();
                DrainCatalogs();
                DrainPlaySessions();
                // 进程退出后这些点播不可能还有媒体流，统一标记结束
                EndAllActiveSessions("SERVER_STOP");
            }
            catch (Exception ex)
            {
                logger.Error("设备持久化退出前写入异常：" + ex.Message);
            }
            await base.StopAsync(cancellationToken);
        }

        // ------------------------------------------------------------ 回填

        /// <summary>把库里的设备历史回填到内存注册表，重启后控制台仍有「最后注册/最后心跳」</summary>
        private void RestoreDevices()
        {
            List<PersistedDevice> devices = DeviceRepository.LoadDevices();
            foreach (PersistedDevice d in devices)
            {
                DateTime.TryParse(d.OnlineSince, out DateTime onlineSince);
                DeviceCommRegistry.Restore(d.DeviceId, d.RemoteEp, d.LastRegister, d.LastKeepalive, d.LastMessage,
                    d.ReportedVersion, d.EffectiveVersion, d.EffectiveVersionSource, onlineSince);
            }
            if (devices.Count > 0)
            {
                logger.Info("已从持久化库回填 " + devices.Count + " 台设备历史");
            }
        }

        // ------------------------------------------------------------ 事件入队

        private void OnRegistrationChanged(string deviceId, string remoteEP, bool unregistered,
            string reportedVersion, string effectiveVersion, string effectiveVersionSource)
        {
            if (string.IsNullOrEmpty(deviceId)) { return; }
            _registrations.Enqueue(new RegistrationEvent
            {
                DeviceId = deviceId,
                RemoteEP = remoteEP,
                Unregistered = unregistered,
                ReportedVersion = reportedVersion ?? "",
                EffectiveVersion = effectiveVersion ?? "",
                EffectiveVersionSource = effectiveVersionSource ?? "",
                OccurredAt = DateTime.Now
            });
            Trim(_registrations);
        }

        private void OnCatalogReceived(Catalog catalog)
        {
            if (catalog == null || string.IsNullOrEmpty(catalog.DeviceID)) { return; }
            _catalogs.Enqueue(catalog);
            Trim(_catalogs);
        }

        /// <summary>SIP 层每记一条设备通讯日志就入队一次（含心跳节流后的条目）</summary>
        private void OnCommEntryAdded(string deviceId, string remoteEP, DeviceCommEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(deviceId)) { return; }
            _traces.Enqueue(new TraceEvent
            {
                DeviceId = deviceId,
                RemoteEP = remoteEP,
                OccurredAt = entry.Time,
                Direction = entry.Direction,
                Method = entry.Method,
                CmdType = entry.CmdType,
                Summary = entry.Summary
            });
            while (_traces.Count > MaxPendingTrace)
            {
                TraceEvent ignored;
                if (!_traces.TryDequeue(out ignored)) { break; }
            }
        }

        private static void Trim<T>(ConcurrentQueue<T> queue)
        {
            while (queue.Count > MaxPending)
            {
                T ignored;
                if (!queue.TryDequeue(out ignored)) { break; }
            }
        }

        // ------------------------------------------------------------ 落库

        private void DrainRegistrations()
        {
            RegistrationEvent item;
            while (_registrations.TryDequeue(out item))
            {
                DeviceRepository.AddRegistration(item.DeviceId, item.RemoteEP, item.Unregistered ? "UNREGISTER" : "REGISTER", item.OccurredAt);
                // 注册成功时把本次解析出的协议版本落到设备行（注销时不需要）
                if (!item.Unregistered)
                {
                    DeviceRepository.UpdateDeviceVersion(item.DeviceId, item.ReportedVersion, item.EffectiveVersion, item.EffectiveVersionSource);
                }
            }
        }

        private void DrainCatalogs()
        {
            Catalog catalog;
            while (_catalogs.TryDequeue(out catalog))
            {
                List<Catalog.Item> items = catalog.DeviceList != null ? catalog.DeviceList.Items : null;
                DeviceRepository.UpsertChannels(catalog.DeviceID, items);
                TrackCatalogPage(catalog, items);
            }
            FlushCatalogDeletions();
        }

        /// <summary>
        /// 累积一台设备本轮目录的分页，判断本次目录是否已经完整：
        /// 设备上报的 SumNum 条通道全部到齐，并且最后一页到达后静默 <see cref="CatalogSettle"/> 无新分页，
        /// 才按差集删除数据库里已不存在的通道——分页目录未到齐就删除会把后续分页的通道误删。
        /// </summary>
        private void TrackCatalogPage(Catalog catalog, List<Catalog.Item> items)
        {
            if (catalog == null || string.IsNullOrEmpty(catalog.DeviceID) || items == null || items.Count == 0)
            {
                // 空目录（含 SumNum=0）无法与「应答解析失败」区分，不做删除
                return;
            }

            DateTime now = DateTime.Now;
            lock (_catalogSyncLock)
            {
                CatalogSync sync;
                if (!_catalogSyncs.TryGetValue(catalog.DeviceID, out sync)
                    || now - sync.FirstPageAt > CatalogCycleMax)
                {
                    sync = new CatalogSync { FirstPageAt = now };
                    _catalogSyncs[catalog.DeviceID] = sync;
                }

                foreach (Catalog.Item item in items)
                {
                    if (item != null && !string.IsNullOrEmpty(item.DeviceID))
                    {
                        sync.Items[item.DeviceID] = item;
                    }
                }
                if (catalog.SumNum > 0) { sync.SumNum = catalog.SumNum; }

                if (sync.SumNum > 0 && sync.Items.Count >= sync.SumNum)
                {
                    sync.Complete = true;
                    // 静默期内又有分页到达就顺延，给后续分页留足到达时间
                    sync.DeleteAt = now + CatalogSettle;
                }
            }
        }

        /// <summary>对已完整且过了静默期的目录做差集删除，并同步清理内存侧缓存与通道节点。</summary>
        private void FlushCatalogDeletions()
        {
            var due = new List<KeyValuePair<string, CatalogSync>>();
            var stale = new List<string>();
            DateTime now = DateTime.Now;
            lock (_catalogSyncLock)
            {
                foreach (KeyValuePair<string, CatalogSync> kv in _catalogSyncs)
                {
                    if (kv.Value.Complete)
                    {
                        if (now >= kv.Value.DeleteAt) { due.Add(kv); }
                    }
                    else if (now - kv.Value.FirstPageAt > CatalogCycleMax)
                    {
                        // 分页始终到不齐（设备把嵌套节点算进 SumNum、目录被截断、设备中途掉线等），
                        // 本轮不可能再做差集删除，直接丢弃，避免条目常驻内存
                        stale.Add(kv.Key);
                    }
                }
                foreach (KeyValuePair<string, CatalogSync> kv in due)
                {
                    _catalogSyncs.Remove(kv.Key);
                }
                foreach (string key in stale)
                {
                    _catalogSyncs.Remove(key);
                }
            }
            if (stale.Count > 0)
            {
                logger.Debug("目录分页超过 " + CatalogCycleMax.TotalMinutes + " 分钟仍未到齐，已丢弃累积结果："
                             + string.Join(",", stale));
            }
            if (due.Count == 0) { return; }

            foreach (KeyValuePair<string, CatalogSync> kv in due)
            {
                string deviceId = kv.Key;
                CatalogSync sync = kv.Value;
                try
                {
                    List<string> keep = new List<string>(sync.Items.Keys);
                    // 目录缓存是按页累加的，先按本次完整目录重建，避免已删通道继续出现在接口返回里
                    if (_director != null)
                    {
                        _director.SetCatalogSnapshot(deviceId, new List<Catalog.Item>(sync.Items.Values));
                    }
                    List<string> removed = DeviceRepository.MarkChannelsDeleted(deviceId, keep);
                    if (removed.Count == 0) { continue; }

                    if (_director != null) { _director.RemoveChannelNodes(deviceId, removed); }
                    logger.Info("目录刷新：设备 " + deviceId + " 的 " + removed.Count
                                + " 个通道已不在目录中，已标记删除（" + string.Join(",", removed) + "）");
                }
                catch (Exception ex)
                {
                    logger.Warn("目录差集删除失败（" + deviceId + "）：" + ex.Message);
                }
            }
        }

        private void DrainTraces()
        {
            TraceEvent item;
            while (_traces.TryDequeue(out item))
            {
                DeviceRepository.AddTrace(item.DeviceId, item.RemoteEP, item.OccurredAt,
                    item.Direction, item.Method, item.CmdType, item.Summary);
            }
        }

        /// <summary>按配置的保留期清理信令追溯与注册流水，每小时最多执行一次。</summary>
        private void PruneIfDue()
        {
            DateTime now = DateTime.Now;
            if (now - _lastPrune < PruneInterval) { return; }
            _lastPrune = now;

            int traceDays = ReadConfigInt("sipTraceRetentionDays", DefaultTraceRetentionDays);
            int removed = DeviceRepository.PruneTrace(traceDays);
            if (removed > 0)
            {
                logger.Info("已清理 " + removed + " 条超过 " + traceDays + " 天的 SIP 追溯");
            }

            int registrationDays = ReadConfigInt("registrationRetentionDays", DefaultRegistrationRetentionDays);
            int removedReg = DeviceRepository.PruneRegistration(registrationDays);
            if (removedReg > 0)
            {
                logger.Info("已清理 " + removedReg + " 条超过 " + registrationDays + " 天的注册流水");
            }

            // 日志保留期在页面上改过值时以数据库为准（appsettings.json 只作为首次启动的默认值）
            int logDays = ReadConfigInt("logRetentionDays", GB28181.Logger4Net.FileLogger.RetentionDays);
            GB28181.Logger4Net.FileLogger.RetentionDays = logDays;
            int logMb = ReadConfigInt("logMaxFileSizeMB", GB28181.Logger4Net.FileLogger.MaxFileSizeBytes / (1024 * 1024));
            if (logMb > 0)
            {
                GB28181.Logger4Net.FileLogger.MaxFileSizeBytes = logMb * 1024 * 1024;
            }
            int removedLogs = GB28181.Logger4Net.FileLogger.CleanupExpiredLogs();
            if (removedLogs > 0)
            {
                logger.Info("已清理 " + removedLogs + " 个超过 " + logDays + " 天的日志文件");
            }
        }

        /// <summary>读取系统配置整数；未设置或非法时用默认值</summary>
        private static int ReadConfigInt(string key, int defaultValue)
        {
            string value = DeviceRepository.GetConfig(key, "");
            int result;
            if (int.TryParse(value, out result) && result >= 0)
            {
                return result;
            }
            return defaultValue;
        }

        // ------------------------------------------------------------ 点播会话

        /// <summary>
        /// 上次进程留下的 PLAYING 会话不可能还有媒体流（SIP 会话状态在内存里，重启即丢），
        /// 启动时统一按 SERVER_RESTART 收尾，避免库里永远挂着“正在播放”的假会话。
        /// </summary>
        private void CloseOrphanedSessions()
        {
            List<ActivePlaySession> sessions = DeviceRepository.LoadActivePlaySessions();
            foreach (ActivePlaySession s in sessions)
            {
                DeviceRepository.EndPlaySession(s.SessionId, "SERVER_RESTART");
                _director.RemoveKeepAlive(s.DeviceId + "," + s.SessionId);
            }
            if (sessions.Count > 0)
            {
                logger.Info("启动收尾 " + sessions.Count + " 条残留点播会话");
            }
        }

        /// <summary>消费点播开始/结束事件：开始写库并进入对账集合，结束更新状态并移出</summary>
        private void DrainPlaySessions()
        {
            PlaySessionEvent item;
            while (PlaySessionRecorder.TryDequeue(out item))
            {
                if (item.Stop)
                {
                    DeviceRepository.EndPlaySession(item.SessionId, item.EndReason);
                    _activeSessions.Remove(item.SessionId);
                    continue;
                }

                DeviceRepository.AddPlaySession(item.SessionId, item.DeviceId, item.BusinessType,
                    item.MediaIp, item.MediaPort, item.Ssrc, item.StartedAt);
                _activeSessions[item.SessionId] = new ActivePlaySession
                {
                    SessionId = item.SessionId,
                    DeviceId = item.DeviceId,
                    BusinessType = item.BusinessType,
                    MediaIp = item.MediaIp,
                    MediaPort = item.MediaPort,
                    Ssrc = item.Ssrc,
                    StartedAt = item.StartedAt
                };
            }
        }

        /// <summary>
        /// 会话对账：设备已离线、SIP 侧保活已被摘除、或存活超过 <see cref="MaxSessionAge"/> 的会话
        /// 判定为僵尸会话，写结束标记并从 SIP 保活表摘除。
        /// 保活核对覆盖 SIP 层自行清理会话的情况（设备重连/注销时补发 BYE、设备侧主动挂断），
        /// 这些路径清掉的是内存会话，不会回写播放会话状态，不核对库里就会一直挂着 PLAYING。
        /// 设备编码不在注册表里（未知状态）不做离线判定，避免误杀。
        /// </summary>
        private void ReconcilePlaySessions()
        {
            if (_activeSessions.Count == 0) { return; }

            var online = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (DeviceRuntimeInfo info in DeviceCommRegistry.Snapshot())
            {
                online[info.DeviceId] = info.Online;
            }

            DateTime now = DateTime.Now;
            List<string> expired = null;
            foreach (ActivePlaySession s in _activeSessions.Values)
            {
                string reason = null;
                bool isOnline;
                if (online.TryGetValue(s.DeviceId, out isOnline) && !isOnline)
                {
                    reason = "DEVICE_OFFLINE";
                }
                else if (now - s.StartedAt > KeepAliveGrace && _director != null
                         && !_director.ContainsKeepAlive(s.DeviceId + "," + s.SessionId))
                {
                    reason = "SESSION_CLOSED";
                }
                else if (now - s.StartedAt > MaxSessionAge)
                {
                    reason = "TIMEOUT";
                }
                if (reason == null) { continue; }

                DeviceRepository.EndPlaySession(s.SessionId, reason);
                _director?.RemoveKeepAlive(s.DeviceId + "," + s.SessionId);
                logger.Info("点播会话回收 " + s.SessionId + "（设备 " + s.DeviceId + "，原因 " + reason + "）");

                if (expired == null) { expired = new List<string>(); }
                expired.Add(s.SessionId);
            }

            // 遍历中不能删字典，收尾后再移出
            if (expired != null)
            {
                foreach (string sessionId in expired)
                {
                    _activeSessions.Remove(sessionId);
                }
            }
        }

        /// <summary>把所有在账会话标记结束（仅用于进程退出）</summary>
        private void EndAllActiveSessions(string reason)
        {
            if (_activeSessions.Count == 0) { return; }
            foreach (ActivePlaySession s in _activeSessions.Values)
            {
                DeviceRepository.EndPlaySession(s.SessionId, reason);
            }
            logger.Info("退出前收尾 " + _activeSessions.Count + " 条点播会话");
            _activeSessions.Clear();
        }

        /// <summary>与上次写入的签名比对，只落库有变化的设备</summary>
        private void SyncDevices()
        {
            List<DeviceRuntimeInfo> snapshot = DeviceCommRegistry.Snapshot();
            foreach (DeviceRuntimeInfo info in snapshot)
            {
                string signature = (info.RemoteEP ?? "") + "|" + (info.Online ? "1" : "0") + "|"
                    + info.LastRegister + "|" + info.LastKeepalive + "|" + info.LastMessage;

                string previous;
                if (_lastWritten.TryGetValue(info.DeviceId, out previous) && previous == signature)
                {
                    continue;
                }

                DeviceRepository.UpsertDevice(info);
                _lastWritten[info.DeviceId] = signature;
            }
        }
    }
}
