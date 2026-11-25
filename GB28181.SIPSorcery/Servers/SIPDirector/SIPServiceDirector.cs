
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading.Tasks;
using GB28181.Cache;
using GB28181.Logger4Net;
using GB28181.Net;
using GB28181.Servers.SIPMessages;
using GB28181.Sys;
using GB28181.Sys.XML;
using SIPSorcery.SIP;

namespace GB28181.Servers
{
    public class SIPServiceDirector : ISIPServiceDirector
    {
        private static ILog logger = AppState.logger;
        private ISipMessageCore _sipCoreMessageService;

        // 设备异步上报结果缓存：统一走 AppCache（IMemoryCache，滑动过期自动清理），
        // 解决原字典「只增不减、无过期」的缓存泄漏问题。
        private const string CacheGroupCatalog = "catalog";        // 设备目录（较大，保留更久）
        private const string CacheGroupStatus = "status";          // 设备状态
        private const string CacheGroupRecordInfo = "recordinfo";  // 录像检索结果
        private const string CacheGroupDeviceInfo = "deviceinfo";  // 设备信息查询结果
        private const string CacheGroupPreset = "preset";          // 预置位查询结果
        private const string CacheGroupConfig = "deviceconfig";    // 配置查询（ConfigDownload）结果
        private const string CacheGroupSsrc = "ssrc";              // 点播时设备回应的 SSRC
        private const string CacheGroupMediaFormats = "mediaformats"; // 点播时设备协商出的 SDP 媒体格式列表（payload 类型）
        private const string CacheGroupKeepAlive = "keepalive";    // 点播会话保活
        private const int CacheSlidingSeconds = 60;                // 上报结果类缓存：60 秒滑动过期
        private const int CatalogCacheSlidingSeconds = 600;        // 目录缓存：10 分钟滑动过期
        private const int SsrcCacheSlidingSeconds = 1800;          // SSRC：30 分钟（供控制台拼播放地址）
        private const int KeepAliveSlidingSeconds = 600;            // 会话保活窗口：10 分钟（前端 30 秒保活一次）
        // 说明：窗口过短（如 60s）会在用户直接关闭页面（未点停止）后，下次点播把仍在推流的
        // 旧会话判定失效、重新向设备要流，造成同通道两路流；10 分钟既贴近旧的「永久复用」
        // 行为（覆盖常见的短时重开场景），又仍有界自动清理，消除原「只增不减」泄漏。

        private Queue<NotifyCatalog.Item> _NotifyCatalogItem = new Queue<NotifyCatalog.Item>();
        public Queue<NotifyCatalog.Item> NotifyCatalogItem => _NotifyCatalogItem;

        // 录像检索聚合缓存合并锁：多通道（NVR）查询的多个异步响应会并发合并到同一聚合缓存，
        // AppCache 的 Get/Set 非原子，读-改-写必须加锁串行化。
        private readonly object _recordAggregateLock = new object();

        // 进行中的录像检索：请求编码 → (目标通道集合, 发起时间)。
        // 接口侧轮询缓存时据此判断「所有目标通道是否都已响应」，避免拿到第一条响应就提前返回，
        // 导致「查 NVR 编码」只返回一个通道的录像。
        private readonly Dictionary<string, (HashSet<string> channels, DateTime created)> _recordQueryPending =
            new Dictionary<string, (HashSet<string>, DateTime)>();

        /// <summary>设备编码 → 通道编码列表 的解析器（由服务端启动时注入持久化通道表；可为 null）</summary>
        private Func<string, List<string>> _deviceChannelResolver;

        /// <summary>注入「设备编码 → 通道编码列表」解析器（持久化通道表兜底，目录缓存为空时也能下发多通道检索）</summary>
        public void SetDeviceChannelResolver(Func<string, List<string>> resolver)
        {
            _deviceChannelResolver = resolver;
        }

        #region 设备异步上报结果缓存（AppCache）
        // 设备回响应时写入，REST 接口按设备编码读取；滑动过期自动清理，无需手动移除。

        public bool TryGetCatalog(string deviceId, out Catalog catalog)
        {
            return AppCache.TryGet(AppCache.MakeKey(CacheGroupCatalog, deviceId ?? ""), out catalog);
        }

        public bool TryGetDeviceStatus(string deviceId, out DeviceStatus status)
        {
            return AppCache.TryGet(AppCache.MakeKey(CacheGroupStatus, deviceId ?? ""), out status);
        }

        public bool TryGetRecordInfo(string deviceId, out RecordInfo info)
        {
            return AppCache.TryGet(AppCache.MakeKey(CacheGroupRecordInfo, deviceId ?? ""), out info);
        }

        public bool TryGetDeviceInfo(string deviceId, out DeviceInfo info)
        {
            return AppCache.TryGet(AppCache.MakeKey(CacheGroupDeviceInfo, deviceId ?? ""), out info);
        }

        public void RemoveDeviceInfo(string deviceId)
        {
            AppCache.Remove(AppCache.MakeKey(CacheGroupDeviceInfo, deviceId ?? ""));
        }

        public bool TryGetPresetInfo(string deviceId, out PresetInfo info)
        {
            return AppCache.TryGet(AppCache.MakeKey(CacheGroupPreset, deviceId ?? ""), out info);
        }

        public void RemovePresetInfo(string deviceId)
        {
            AppCache.Remove(AppCache.MakeKey(CacheGroupPreset, deviceId ?? ""));
        }

        public bool TryGetDeviceConfig(string deviceId, out DeviceConfigDownload config)
        {
            return AppCache.TryGet(AppCache.MakeKey(CacheGroupConfig, deviceId ?? ""), out config);
        }

        public void RemoveDeviceConfig(string deviceId)
        {
            AppCache.Remove(AppCache.MakeKey(CacheGroupConfig, deviceId ?? ""));
        }

        /// <summary>保活记录：最后一次心跳时间 + 业务类型 + 是否收到过心跳</summary>
        private sealed class KeepAliveEntry
        {
            public DateTime LastSeen;
            public int BusinessType;    // 0=实时 1=回放 2=下载
            public bool HeartbeatSeen;  // 收到过 KeepAlive 才参与超时停流
        }

        public void SetKeepAlive(string key)
        {
            SetKeepAlive(key, -1);
        }

        public void SetKeepAlive(string key, int businessType)
        {
            if (string.IsNullOrEmpty(key)) { return; }
            string cacheKey = AppCache.MakeKey(CacheGroupKeepAlive, key);
            if (!AppCache.TryGet<KeepAliveEntry>(cacheKey, out KeepAliveEntry entry) || entry == null)
            {
                entry = new KeepAliveEntry { BusinessType = businessType < 0 ? 0 : businessType };
            }
            entry.LastSeen = DateTime.Now;
            if (businessType >= 0)
            {
                entry.BusinessType = businessType;
            }
            else
            {
                // 不带业务类型的调用来自 KeepAlive 接口：说明客户端确实在心跳
                entry.HeartbeatSeen = true;
            }
            AppCache.Set(cacheKey, entry, TimeSpan.FromSeconds(KeepAliveSlidingSeconds));
        }

        public bool ContainsKeepAlive(string key)
        {
            if (string.IsNullOrEmpty(key)) { return false; }
            return AppCache.ContainsKey(AppCache.MakeKey(CacheGroupKeepAlive, key));
        }

        /// <summary>摘掉保活记录；返回是否存在（供调用方判断会话是否曾被跟踪）。</summary>
        public bool RemoveKeepAlive(string key)
        {
            if (string.IsNullOrEmpty(key)) { return false; }
            var cacheKey = AppCache.MakeKey(CacheGroupKeepAlive, key);
            bool existed = AppCache.ContainsKey(cacheKey);
            AppCache.Remove(cacheKey);
            return existed;
        }

        public void RemoveKeepAliveByDevice(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId)) { return; }
            AppCache.RemoveByPrefix(AppCache.MakeKey(CacheGroupKeepAlive, deviceId + ","));
        }

        public IEnumerable<KeyValuePair<string, DateTime>> GetAllKeepAlive()
        {
            foreach (var kv in AppCache.GetAll<KeepAliveEntry>(AppCache.MakeKey(CacheGroupKeepAlive, "")))
            {
                string rawKey = kv.Key.Substring(CacheGroupKeepAlive.Length + 1);
                yield return new KeyValuePair<string, DateTime>(rawKey, kv.Value.LastSeen);
            }
        }

        public IEnumerable<KeepAliveInfo> GetAllKeepAliveInfo()
        {
            foreach (var kv in AppCache.GetAll<KeepAliveEntry>(AppCache.MakeKey(CacheGroupKeepAlive, "")))
            {
                yield return new KeepAliveInfo
                {
                    Key = kv.Key.Substring(CacheGroupKeepAlive.Length + 1),
                    LastSeen = kv.Value.LastSeen,
                    BusinessType = kv.Value.BusinessType,
                    HeartbeatSeen = kv.Value.HeartbeatSeen
                };
            }
        }
        #endregion

        #region 实时点播会话复用缓存
        // 通道编码 → 最近一次实时点播会话（跨请求共享，必须是 Singleton 上的实例字段，
        // 不能放在 Scoped 的 SSMediaSessionImpl 里——那是每次 gRPC 调用一个实例）。
        private const int LiveReuseWindowSeconds = 3600;
        private const int LiveNegotiationTimeoutMs = 3000;
        private const int LiveNegotiationPlaceholderSeconds = 30;

        private sealed class LiveSessionState
        {
            public LiveSessionInfo Info;   // 协商完成后非空
            public bool Negotiating;       // 正在发 INVITE 协商（占位）
            public DateTime ExpiresAt;     // 占位过期时间
        }

        private readonly object _liveLock = new object();
        private readonly Dictionary<string, LiveSessionState> _liveSessions =
            new Dictionary<string, LiveSessionState>(StringComparer.OrdinalIgnoreCase);

        /// <summary>点播成功后登记复用会话（StartLive 成功后调用）。</summary>
        public void MarkLiveSession(string gbid, LiveSessionInfo info)
        {
            if (string.IsNullOrEmpty(gbid) || info == null || string.IsNullOrEmpty(info.SessionId))
            {
                return;
            }
            lock (_liveLock)
            {
                _liveSessions[gbid] = new LiveSessionState { Info = info, Negotiating = false };
            }
        }

        /// <summary>StartLive 进入协商前的复用检查 + 并发占位（防止同通道同时发两路 INVITE）。</summary>
        public LiveSessionInfo ReserveLiveSession(string gbid, out bool canNegotiate)
        {
            canNegotiate = false;
            if (string.IsNullOrEmpty(gbid))
            {
                return null;
            }

            while (true)
            {
                bool needWait = false;
                lock (_liveLock)
                {
                    DateTime now = DateTime.Now;
                    LiveSessionState st;
                    if (!_liveSessions.TryGetValue(gbid, out st))
                    {
                        // 没有记录：占位后开始协商
                        _liveSessions[gbid] = new LiveSessionState
                        {
                            Negotiating = true,
                            ExpiresAt = now.AddSeconds(LiveNegotiationPlaceholderSeconds)
                        };
                        canNegotiate = true;
                        return null;
                    }

                    if (st.Negotiating)
                    {
                        if (st.ExpiresAt < now)
                        {
                            // 占位已过期（上次协商失败没清掉）：接管，重新协商
                            st.ExpiresAt = now.AddSeconds(LiveNegotiationPlaceholderSeconds);
                            canNegotiate = true;
                            return null;
                        }
                        // 同通道另一个请求正在协商：锁外等待其完成
                        needWait = true;
                    }
                    else if (IsLiveReusable(gbid, st.Info, now))
                    {
                        st.Info.LastUsed = now;
                        return st.Info;
                    }
                    else
                    {
                        // 记录已过期/设备侧会话已失效：移除后重新协商
                        _liveSessions.Remove(gbid);
                        _liveSessions[gbid] = new LiveSessionState
                        {
                            Negotiating = true,
                            ExpiresAt = now.AddSeconds(LiveNegotiationPlaceholderSeconds)
                        };
                        canNegotiate = true;
                        return null;
                    }
                }

                if (!needWait)
                {
                    continue;
                }

                // 锁外等待对方协商完成（最多 3 秒）：长时间等待不能持有 _liveLock，
                // 否则协商完成方调用 CompleteLiveSession/AbortLiveSession 会被阻塞。
                LiveSessionInfo info = WaitForLiveNegotiation(gbid);
                if (info != null)
                {
                    return info;
                }

                // 等待超时后重查一次：占位已被移除（对方失败/取消）则接管重新协商；
                // 对方仍在协商则按「正在建立会话」失败。
                lock (_liveLock)
                {
                    DateTime now = DateTime.Now;
                    LiveSessionState current;
                    if (!_liveSessions.TryGetValue(gbid, out current))
                    {
                        _liveSessions[gbid] = new LiveSessionState
                        {
                            Negotiating = true,
                            ExpiresAt = now.AddSeconds(LiveNegotiationPlaceholderSeconds)
                        };
                        canNegotiate = true;
                        return null;
                    }
                    if (!current.Negotiating && IsLiveReusable(gbid, current.Info, now))
                    {
                        current.Info.LastUsed = now;
                        return current.Info;
                    }
                    if (!current.Negotiating)
                    {
                        // 对方已协商完成但会话不可复用：回到循环顶部重新占位协商
                        continue;
                    }
                }
                return null;   // 对方仍在协商且超时：调用方报「正在建立会话」
            }
        }

        /// <summary>锁外等待同通道正在协商的会话完成（超时返回 null）。</summary>
        private LiveSessionInfo WaitForLiveNegotiation(string gbid)
        {
            var deadline = DateTime.Now.AddMilliseconds(LiveNegotiationTimeoutMs);
            while (DateTime.Now < deadline)
            {
                lock (_liveLock)
                {
                    LiveSessionState st;
                    if (!_liveSessions.TryGetValue(gbid, out st))
                    {
                        return null;   // 占位被移除（对方失败/取消）
                    }
                    if (!st.Negotiating)
                    {
                        return IsLiveReusable(gbid, st.Info, DateTime.Now) ? st.Info : null;
                    }
                }
                System.Threading.Thread.Sleep(50);
            }
            return null;       // 对方仍在协商且超时：让调用方报「正在建立会话」
        }

        /// <summary>会话是否可直接复用：sessionId 非空、未超过复用窗口、平台保活表里仍在。</summary>
        private bool IsLiveReusable(string gbid, LiveSessionInfo info, DateTime now)
        {
            if (info == null || string.IsNullOrEmpty(info.SessionId))
            {
                return false;
            }
            if ((now - info.LastUsed).TotalSeconds > LiveReuseWindowSeconds)
            {
                return false;
            }
            return ContainsKeepAlive(KeyOfSession(gbid, info.SessionId));
        }

        /// <summary>协商成功后把占位替换为真实会话信息。</summary>
        public void CompleteLiveSession(string gbid, LiveSessionInfo info)
        {
            lock (_liveLock)
            {
                LiveSessionState st;
                if (_liveSessions.TryGetValue(gbid, out st) && st.Negotiating)
                {
                    info.CreatedAt = DateTime.Now;
                    st.Info = info;
                    st.Negotiating = false;
                    st.ExpiresAt = DateTime.Now;
                }
            }
        }

        /// <summary>协商失败/取消：清除占位，让后续请求重新协商。</summary>
        public void AbortLiveSession(string gbid)
        {
            lock (_liveLock)
            {
                LiveSessionState st;
                if (_liveSessions.TryGetValue(gbid, out st) && st.Negotiating)
                {
                    _liveSessions.Remove(gbid);
                }
            }
        }

        /// <summary>停止会话后清理复用缓存（按 sessionId 精确匹配）。</summary>
        public void RemoveLiveSession(string gbid, string sessionId)
        {
            lock (_liveLock)
            {
                LiveSessionState st;
                if (_liveSessions.TryGetValue(gbid, out st))
                {
                    if (string.IsNullOrEmpty(sessionId)
                        || st.Info == null
                        || string.Equals(st.Info.SessionId, sessionId, StringComparison.OrdinalIgnoreCase))
                    {
                        _liveSessions.Remove(gbid);
                    }
                }
            }
        }

        /// <summary>
        /// 只读地取实时点播会话缓存（不触发协商、不改变占用状态）。
        /// 给「停止点播前先看看这一路还有没有别的观看端」用。
        /// </summary>
        public bool TryGetLiveSession(string gbid, out LiveSessionInfo info)
        {
            info = null;
            if (string.IsNullOrEmpty(gbid))
            {
                return false;
            }
            lock (_liveLock)
            {
                LiveSessionState st;
                if (_liveSessions.TryGetValue(gbid, out st) && st != null && st.Info != null)
                {
                    info = st.Info;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 清空实时点播会话复用缓存。切换流媒体服务器、或当前服务器从离线恢复后，
        /// 旧会话对应的设备推流通常已经断了，继续复用只会让页面一直找不到流。
        /// 先清缓存再补发 BYE，下一次 StartLive 会重新向设备发 INVITE。
        /// </summary>
        public void ClearLiveSessions(bool sendBye)
        {
            List<KeyValuePair<string, LiveSessionState>> sessions;
            lock (_liveLock)
            {
                if (_liveSessions.Count == 0)
                {
                    return;
                }
                sessions = _liveSessions.ToList();
                _liveSessions.Clear();
            }

            logger.Info("实时点播复用缓存已清空，共 " + sessions.Count + " 路"
                        + (sendBye ? "，并向设备补发 BYE" : ""));

            if (!sendBye)
            {
                return;
            }

            foreach (var kv in sessions)
            {
                var info = kv.Value?.Info;
                if (info == null || string.IsNullOrEmpty(info.SessionId))
                {
                    continue;
                }
                try
                {
                    Stop(kv.Key, info.SessionId);
                }
                catch (Exception ex)
                {
                    logger.Warn("清空点播会话时发送 BYE 失败: " + kv.Key + ", " + ex.Message);
                }
            }
        }

        /// <summary>
        /// 只清理某台设备（含其名下所有通道）的实时点播复用缓存与保活记录。
        /// 摄像头重启 / 主动注销 / 离线后重新上线时调用：设备侧会话已经不存在，
        /// 继续复用只会让新的点播拿到死流名；sendBye=true 时顺带补发 BYE 释放可能残留的会话。
        /// </summary>
        public void ClearLiveSessionsOfDevice(string deviceId, bool sendBye)
        {
            if (string.IsNullOrEmpty(deviceId))
            {
                return;
            }

            // 保活键是「gbid,sessionid」：先按设备归属挑出要处理的会话
            var keys = new List<string>();
            foreach (KeepAliveInfo info in GetAllKeepAliveInfo())
            {
                if (info == null || string.IsNullOrEmpty(info.Key)) { continue; }
                string[] parts = info.Key.Split(',');
                if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0) { continue; }
                if (BelongsToDevice(parts[0], deviceId)) { keys.Add(info.Key); }
            }

            foreach (string key in keys)
            {
                string[] parts = key.Split(',');
                if (sendBye)
                {
                    try
                    {
                        Stop(parts[0], parts[1]);
                    }
                    catch (Exception ex)
                    {
                        logger.Warn("设备重连/注销清理会话失败: " + key + "，" + ex.Message);
                    }
                }
                // Stop 在设备不可寻址时会提前返回，这里兜底摘掉本地记录；
                // 落盘记录也一起删掉，避免设备已经重启后下次进程重启又补发一条无意义 BYE。
                RemoveKeepAlive(key);
                RemoveLiveSession(parts[0], parts[1]);
                SIPMonitor.LiveSessionStore.Remove(parts[1]);
            }

            // 没有保活记录（第三方调用方不保活 / 协商占位）的缓存也一并清掉
            List<string> gbids;
            lock (_liveLock)
            {
                gbids = _liveSessions.Keys.ToList();
            }
            int placeholders = 0;
            foreach (string gbid in gbids)
            {
                if (!BelongsToDevice(gbid, deviceId)) { continue; }
                lock (_liveLock)
                {
                    if (_liveSessions.Remove(gbid)) { placeholders++; }
                }
            }

            if (keys.Count > 0 || placeholders > 0)
            {
                logger.Info("设备重连/注销：已清理 " + deviceId + " 的实时点播会话 "
                            + keys.Count + " 路" + (sendBye ? "（补发 BYE）" : "")
                            + (placeholders > 0 ? "，复用缓存 " + placeholders + " 条" : ""));
            }
        }

        /// <summary>gbid 是否属于该设备：等于设备编码，或是其名下通道。</summary>
        private bool BelongsToDevice(string gbid, string deviceId)
        {
            if (string.IsNullOrEmpty(gbid)) { return false; }
            if (string.Equals(gbid, deviceId, StringComparison.OrdinalIgnoreCase)) { return true; }
            string parent = ResolveChannelParent(gbid);
            return !string.IsNullOrEmpty(parent)
                   && string.Equals(parent, deviceId, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 设备侧会话结束通知（设备主动 BYE / MediaStatus 结束通知）：
        /// 同步清理保活表与复用缓存，避免复用死会话导致再次点播黑屏。
        /// callId 为空时按整设备清理。
        /// </summary>
        private void HandleLiveSessionClosed(string deviceId, string callId)
        {
            if (string.IsNullOrEmpty(deviceId))
            {
                return;
            }

            if (string.IsNullOrEmpty(callId))
            {
                // 整设备：清掉该设备所有保活记录与复用会话（含其名下通道）。
                // 运行在 SIP 收包线程上，清理涉及目录反查，放到线程池避免阻塞信令。
                System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        ClearLiveSessionsOfDevice(deviceId, false);
                    }
                    catch (Exception ex)
                    {
                        logger.Warn("HandleLiveSessionClosed " + deviceId + ": " + ex.Message);
                    }
                });
                return;
            }
            else
            {
                // 精确到会话：只清该 CallId 对应的保活记录
                RemoveKeepAlive(KeyOfSession(deviceId, callId));
                RemoveLiveSession(deviceId, callId);
            }
        }

        private static string KeyOfSession(string gbid, string sessionId)
        {
            return (gbid ?? "") + "," + (sessionId ?? "");
        }
        #endregion

        // 设备主动上报（报警/语音广播）：队列式缓存，等接口来拉取
        private const int MaxPendingReports = 200;
        private readonly Queue<Alarm> _alarmQueue = new Queue<Alarm>();
        public Queue<Alarm> Alarms => _alarmQueue;
        private readonly Queue<VoiceBroadcastNotify> _voiceBroadcastQueue = new Queue<VoiceBroadcastNotify>();
        public Queue<VoiceBroadcastNotify> VoiceBroadcasts => _voiceBroadcastQueue;
        private readonly Queue<MobilePositionNotify> _mobilePositionQueue = new Queue<MobilePositionNotify>();
        public Queue<MobilePositionNotify> MobilePositions => _mobilePositionQueue;

        public SIPServiceDirector(ISipMessageCore sipCoreMessageService)
        {
            _sipCoreMessageService = sipCoreMessageService;
            _sipCoreMessageService.OnCatalogReceived += _sipCoreMessageService_OnCatalogReceived;
            _sipCoreMessageService.OnNotifyCatalogReceived += _sipCoreMessageService_OnNotifyCatalogReceived;
            //_sipCoreMessageService.OnAlarmReceived += _sipCoreMessageService_OnAlarmReceived;
            _sipCoreMessageService.OnDeviceStatusReceived += _sipCoreMessageService_OnDeviceStatusReceived;
            _sipCoreMessageService.OnRecordInfoReceived += _sipCoreMessageService_OnRecordInfoReceived;
            _sipCoreMessageService.OnDeviceInfoReceived += _sipCoreMessageService_OnDeviceInfoReceived;
            _sipCoreMessageService.OnPresetQueryReceived += _sipCoreMessageService_OnPresetQueryReceived;
            _sipCoreMessageService.OnDeviceConfigDownloadReceived += _sipCoreMessageService_OnDeviceConfigDownloadReceived;
            _sipCoreMessageService.OnAlarmReceived += _sipCoreMessageService_OnAlarmReceived;
            _sipCoreMessageService.OnVoiceBroadcaseReceived += _sipCoreMessageService_OnVoiceBroadcaseReceived;
            _sipCoreMessageService.OnMobilePositionReceived += _sipCoreMessageService_OnMobilePositionReceived;
            // 设备侧会话结束（主动 BYE / MediaStatus）：清理保活表与实时会话复用缓存，
            // 避免复用检查命中死会话（再次点播黑屏）。
            _sipCoreMessageService.OnLiveSessionClosed += HandleLiveSessionClosed;
            // 设备离线后重新上线（摄像头重启 / 断网恢复）：设备侧会话已经不存在，
            // 作废平台侧复用缓存并补发 BYE，避免新点播复用死会话。
            _sipCoreMessageService.OnDeviceReconnected += HandleDeviceReconnected;
            // 设备主动注销（REGISTER expires=0）：同上，立刻清掉该设备的会话缓存。
            DeviceCommRegistry.RegistrationChanged += HandleDeviceRegistrationChanged;
        }

        /// <summary>设备重连：清掉该设备所有通道的实时会话缓存，并补发 BYE 释放设备侧残留会话。</summary>
        private void HandleDeviceReconnected(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId)) { return; }
            try
            {
                ClearLiveSessionsOfDevice(deviceId, true);
            }
            catch (Exception ex)
            {
                logger.Warn("HandleDeviceReconnected " + deviceId + ": " + ex.Message);
            }
        }

        /// <summary>设备注册结果：主动注销时清理会话；正常注册不处理（避免每次刷新注册都误停流）。</summary>
        private void HandleDeviceRegistrationChanged(string deviceId, string remoteEP, bool unregistered,
            string reportedVersion, string effectiveVersion, string effectiveVersionSource)
        {
            if (!unregistered || string.IsNullOrEmpty(deviceId)) { return; }
            // 注册回调在 SIP 注册线程上，清理涉及目录反查与 BYE 发送，放到线程池
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    ClearLiveSessionsOfDevice(deviceId, true);
                }
                catch (Exception ex)
                {
                    logger.Warn("HandleDeviceRegistrationChanged " + deviceId + ": " + ex.Message);
                }
            });
        }

        #region 设备异步上报结果缓存

        /// <summary>设备信息查询响应</summary>
        private void _sipCoreMessageService_OnDeviceInfoReceived(SIPEndPoint remoteEP, DeviceInfo device)
        {
            if (device == null || string.IsNullOrEmpty(device.DeviceID))
            {
                return;
            }
            AppCache.Set(AppCache.MakeKey(CacheGroupDeviceInfo, device.DeviceID), device,
                TimeSpan.FromSeconds(CacheSlidingSeconds));
        }

        /// <summary>预置位查询响应</summary>
        private void _sipCoreMessageService_OnPresetQueryReceived(SIPEndPoint remoteEP, PresetInfo preset)
        {
            if (preset == null || string.IsNullOrEmpty(preset.DeviceID))
            {
                return;
            }
            AppCache.Set(AppCache.MakeKey(CacheGroupPreset, preset.DeviceID), preset,
                TimeSpan.FromSeconds(CacheSlidingSeconds));
        }

        /// <summary>设备配置查询（ConfigDownload）响应</summary>
        private void _sipCoreMessageService_OnDeviceConfigDownloadReceived(SIPEndPoint remoteEP, DeviceConfigDownload config)
        {
            if (config == null || string.IsNullOrEmpty(config.DeviceID))
            {
                return;
            }
            AppCache.Set(AppCache.MakeKey(CacheGroupConfig, config.DeviceID), config,
                TimeSpan.FromSeconds(CacheSlidingSeconds));
        }

        /// <summary>设备报警上报（入队，供接口拉取；超过上限丢最旧的，避免无界增长）</summary>
        private void _sipCoreMessageService_OnAlarmReceived(Alarm alarm)
        {
            if (alarm == null)
            {
                return;
            }
            lock (_alarmQueue)
            {
                if (_alarmQueue.Count >= MaxPendingReports)
                {
                    _alarmQueue.Dequeue();
                }
                _alarmQueue.Enqueue(alarm);
            }
        }

        /// <summary>语音广播通知（入队，供接口拉取）</summary>
        private void _sipCoreMessageService_OnVoiceBroadcaseReceived(VoiceBroadcastNotify voice)
        {
            if (voice == null)
            {
                return;
            }
            lock (_voiceBroadcastQueue)
            {
                if (_voiceBroadcastQueue.Count >= MaxPendingReports)
                {
                    _voiceBroadcastQueue.Dequeue();
                }
                _voiceBroadcastQueue.Enqueue(voice);
            }
        }

        /// <summary>移动设备位置数据上报（入队，供接口拉取）</summary>
        private void _sipCoreMessageService_OnMobilePositionReceived(SIPEndPoint remoteEP, MobilePositionNotify position)
        {
            if (position == null)
            {
                return;
            }
            lock (_mobilePositionQueue)
            {
                if (_mobilePositionQueue.Count >= MaxPendingReports)
                {
                    _mobilePositionQueue.Dequeue();
                }
                _mobilePositionQueue.Enqueue(position);
            }
        }

        #endregion

        //#region 报警通知
        //private void _sipCoreMessageService_OnAlarmReceived(Alarm obj)
        //{
        //    var msg = "DeviceID:" + obj.DeviceID +
        //      "\r\nSN:" + obj.SN +
        //      "\r\nCmdType:" + obj.CmdType +
        //      "\r\nAlarmPriority:" + obj.AlarmPriority +
        //      "\r\nAlarmMethod:" + obj.AlarmMethod +
        //      "\r\nAlarmTime:" + obj.AlarmTime +
        //      "\r\nAlarmDescription:" + obj.AlarmDescription;
        //    new Action(() =>
        //    {
        //        _sipCoreMessageService.NodeMonitorService[obj.DeviceID].AlarmResponse(obj);
        //    }).Invoke();
        //}
        //#endregion

        #region 实时视频流
        public ISIPMonitorCore GetTargetMonitorService(string gbid)
        {
            if (_sipCoreMessageService == null)
            {
                throw new NullReferenceException("instance not exist!");
            }
            if (string.IsNullOrWhiteSpace(gbid))
            {
                return null;
            }
            if (_sipCoreMessageService.NodeMonitorService.ContainsKey(gbid))
            {
                return _sipCoreMessageService.NodeMonitorService[gbid];
            }
            // gbid 可能是通道编码而非注册设备（多通道设备：通道 ID 与设备 ID 不同）。
            // 注册表 key 只有设备 ID，这里从目录缓存反查通道所属的父设备再返回其 monitor，
            // 使 StartLive/Stop 等接口对“通道 ID”与“设备 ID”统一可寻址。
            string parent = ResolveChannelParent(gbid);
            if (parent != null
                && _sipCoreMessageService.NodeMonitorService.TryGetValue(parent, out ISIPMonitorCore monitor))
            {
                return monitor;
            }
            return null;
        }

        /// <summary>
        /// 设备（或通道所属设备）当前是否在线。
        /// 节点只代表「注册过」，掉线后节点依然保留，因此用 DeviceCommRegistry 的在线判定。
        /// </summary>
        public bool IsDeviceOnline(string gbid)
        {
            ISIPMonitorCore monitor = GetTargetMonitorService(gbid);
            if (monitor == null)
            {
                return false;
            }
            // 通道节点挂在设备节点下（ParentDeviceId=设备编码）；设备节点自身 ParentDeviceId 为空。
            // 分级目录下通道的 ParentID 可能是中间节点（分组 / 下级平台编码），
            // 平台并不会为这些编码登记运行状态，所以逐级向上找到真正在线的那一级。
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ISIPMonitorCore node = monitor;
            while (node != null)
            {
                string id = string.IsNullOrEmpty(node.ParentDeviceId) ? node.DeviceId : node.ParentDeviceId;
                if (string.IsNullOrEmpty(id) || !visited.Add(id))
                {
                    return false;
                }
                if (DeviceCommRegistry.IsOnline(id))
                {
                    return true;
                }
                if (string.IsNullOrEmpty(node.ParentDeviceId))
                {
                    return false;
                }
                ISIPMonitorCore parent;
                node = _sipCoreMessageService.NodeMonitorService.TryGetValue(node.ParentDeviceId, out parent)
                    ? parent
                    : null;
            }
            return false;
        }

        /// <summary>
        /// 通道编码 → 父设备编码。
        /// 先遍历目录缓存（SIP 上报）；缓存未命中（典型：服务重启后还没查过目录）时，
        /// 用服务端注入的持久化解析器兜底，避免按通道编码点播/控制报「设备未注册」。
        /// </summary>
        private string ResolveChannelParent(string channelId)
        {
            foreach (string deviceId in _sipCoreMessageService.NodeMonitorService.Keys)
            {
                Catalog catalog;
                if (!TryGetCatalog(deviceId, out catalog) || catalog?.DeviceList?.Items == null)
                {
                    continue;
                }
                foreach (var item in catalog.DeviceList.Items)
                {
                    if (item != null
                        && string.Equals(item.DeviceID, channelId, StringComparison.OrdinalIgnoreCase))
                    {
                        return deviceId;
                    }
                }
            }

            Func<string, string> resolver = _channelDeviceResolver;
            if (resolver != null)
            {
                try
                {
                    string parent = resolver(channelId);
                    if (!string.IsNullOrEmpty(parent)) { return parent; }
                }
                catch (Exception ex)
                {
                    logger.Warn("ResolveChannelParent 兜底解析失败: " + ex.Message);
                }
            }
            return null;
        }

        /// <summary>通道 → 设备 的持久化兜底解析器（由服务端在启动时注入；可为 null）</summary>
        private Func<string, string> _channelDeviceResolver;

        public void SetChannelDeviceResolver(Func<string, string> resolver)
        {
            _channelDeviceResolver = resolver;
        }
        /// <summary>
        /// Real Video Request
        /// </summary>
        /// <param name="gbid"></param>
        /// <param name="mediaPort"></param>
        /// <param name="receiveIP"></param>
        /// <returns></returns>
        public Task<Tuple<string, int, GB28181.SIPHeader, ProtocolType>> RealVideoReq(string gbid, int[] mediaPort, string receiveIP)
        {
            return RealVideoReq(gbid, mediaPort, receiveIP, 0);
        }

        /// <summary>
        /// Real Video Request（可指定码流类型：0=主码流，1=子码流…）。
        /// 非 0 时 INVITE SDP 追加 a=streamprofile / a=streamnumber，由设备决定是否支持。
        /// </summary>
        public async Task<Tuple<string, int, GB28181.SIPHeader, ProtocolType>> RealVideoReq(string gbid, int[] mediaPort, string receiveIP, int streamProfile)
        {
            logger.Debug("Make video request started.");
            var target = GetTargetMonitorService(gbid);
            if (target == null)
            {
                return null;
            }

            Func<Tuple<SIPRequest, SIPResponse>> negotiate = () =>
            {
                // gbid 可能是通道编码（多通道设备）：INVITE 的 Request-URI/To 与 Subject 都用该通道编码，
                // 海康等 NVR 对「To=设备编码 + Subject=通道」的 INVITE 会回 400。
                var sent = target.RealVideoReq(mediaPort, receiveIP, true, gbid, streamProfile);
                return target.WaitRequestResult(sent.Item2);
            };

            var taskResult = await Task.Factory.StartNew(negotiate);
            if (taskResult == null || !TryValidateMediaResponse("RealVideoReq", gbid, taskResult))
            {
                // 设备未应答/被拒（超时、无 SDP、486 并发占满等）：最常见原因是设备侧残留
                // 着平台已不跟踪的“幽灵会话”，并发路数被占满导致新 INVITE 被拒。
                // 先按落盘记录补发 BYE 释放设备侧会话，再重试一次，避免用户反复点播都被拒。
                logger.Warn("RealVideoReq 首次未应答，清理设备侧残留会话后重试: " + gbid);
                try
                {
                    target.RestorePendingSessions();
                }
                catch (Exception ex)
                {
                    logger.Warn("RealVideoReq 清理残留会话失败: " + ex.Message);
                }
                await Task.Delay(1500).ConfigureAwait(false);
                taskResult = await Task.Factory.StartNew(negotiate);
                if (taskResult == null || !TryValidateMediaResponse("RealVideoReq 重试", gbid, taskResult))
                {
                    return null;
                }
            }
            var ipaddress = _sipCoreMessageService.GetReceiveIP(taskResult.Item2.Body);
            var port = _sipCoreMessageService.GetReceivePort(taskResult.Item2.Body, SDPMediaTypesEnum.video);
            var header = taskResult.Item1.Header;
            // 记住设备应答里的 SSRC（y=），供 StartLive 返回给控制台拼播放地址
            try
            {
                uint ssrc = _sipCoreMessageService.GetSSRC(taskResult.Item2.Body);
                if (ssrc > 0)
                {
                    AppCache.Set(AppCache.MakeKey(CacheGroupSsrc, gbid), ssrc,
                        TimeSpan.FromSeconds(SsrcCacheSlidingSeconds));
                }
            }
            catch (Exception ex)
            {
                logger.Warn("RealVideoReq 解析 SSRC 失败: " + ex.Message);
            }
            // 解析设备应答里的 f= 媒体源描述，留痕便于排障（不影响点播结果）
            try
            {
                string fSource = _sipCoreMessageService.GetMediaSource(taskResult.Item2.Body);
                if (!string.IsNullOrEmpty(fSource))
                {
                    logger.Debug("RealVideoReq 设备应答 f=: " + fSource + ", device=" + gbid);
                }
            }
            catch (Exception ex)
            {
                logger.Warn("RealVideoReq 解析 f= 失败: " + ex.Message);
            }
            // 记录设备实际协商出的媒体格式（payload 类型列表），供流媒体/播放侧选择编码
            try
            {
                List<int> formats = _sipCoreMessageService.GetMediaFormats(taskResult.Item2.Body);
                if (formats.Count > 0)
                {
                    logger.Debug("RealVideoReq 设备协商格式: " + string.Join(",", formats) + ", device=" + gbid);
                    AppCache.Set(AppCache.MakeKey(CacheGroupMediaFormats, gbid), formats,
                        TimeSpan.FromSeconds(SsrcCacheSlidingSeconds));
                }
            }
            catch (Exception ex)
            {
                logger.Warn("RealVideoReq 解析协商格式失败: " + ex.Message);
            }
            return Tuple.Create(ipaddress, port, header, ProtocolType.Udp);
        }

        /// <summary>最近一次点播时设备回应的 SSRC（0 表示设备没在 SDP 里给 y=）</summary>
        public uint GetSessionSsrc(string gbid)
        {
            if (string.IsNullOrEmpty(gbid)) { return 0; }
            return AppCache.TryGet(AppCache.MakeKey(CacheGroupSsrc, gbid), out uint ssrc) ? ssrc : 0;
        }
        /// <summary>
        /// StartPlayback
        /// </summary>
        /// <param name="beginTime"></param>
        /// <param name="endTime"></param>
        /// <param name="gbid"></param>
        /// <param name="mediaPort"></param>
        /// <param name="receiveIP"></param>
        /// <returns></returns>
        public async Task<Tuple<string, int, GB28181.SIPHeader, ProtocolType>> BackVideoReq(string gbid, int[] mediaPort, string receiveIP, ulong beginTime, ulong endTime)
        {
            logger.Debug("BackVideoReq started.");
            // 与录像检索同规则：gbid 可能是通道编码，目录处理会把通道也建成 monitor，
            // 其 DeviceId 是通道编码，直接用会让 INVITE 的 To URI 变成通道编码，
            // 海康等 NVR 按自身编码匹配不到而回 400。To 必须用父设备（注册设备）编码，
            // 回放目标通道编码（gbid）走 Subject / SDP u= 字段。
            var target = GetTargetMonitorService(gbid);
            if (target != null && !string.Equals(target.DeviceId, gbid, StringComparison.OrdinalIgnoreCase))
            {
                string parentId = ResolveChannelParent(gbid);
                if (parentId != null)
                {
                    var parent = GetTargetMonitorService(parentId);
                    if (parent != null)
                    {
                        target = parent;
                    }
                }
            }
            if (target == null)
            {
                return null;
            }
            var taskResult = await Task.Factory.StartNew(() =>
            {
                var sent = target.BackVideoReq(beginTime, endTime, mediaPort, receiveIP, true, gbid);
                var result = target.WaitRequestResult(sent.Item2);
                return result;
            });
            // 同上：超时返回 null，需判空
            if (taskResult == null)
            {
                logger.Warn("BackVideoReq 超时，未收到设备 SIP 响应: " + gbid);
                return null;
            }
            if (!TryValidateMediaResponse("BackVideoReq", gbid, taskResult))
            {
                return null;
            }
            var ipaddress = _sipCoreMessageService.GetReceiveIP(taskResult.Item2.Body);
            var port = _sipCoreMessageService.GetReceivePort(taskResult.Item2.Body, SDPMediaTypesEnum.video);
            var header = taskResult.Item1.Header;
            RememberSsrc(gbid, taskResult.Item2.Body);
            // 回放/下载设备应答里的 f= 媒体源描述留痕（不影响结果）
            try
            {
                string fSource = _sipCoreMessageService.GetMediaSource(taskResult.Item2.Body);
                if (!string.IsNullOrEmpty(fSource))
                {
                    logger.Debug("BackVideoReq 设备应答 f=: " + fSource + ", device=" + gbid);
                }
            }
            catch (Exception ex)
            {
                logger.Warn("BackVideoReq 解析 f= 失败: " + ex.Message);
            }
            return Tuple.Create(ipaddress, port, header, ProtocolType.Udp);
        }
        /// <summary>
        /// stop real Request
        /// </summary>
        /// <param name="gbid"></param>
        /// <returns></returns>
        public bool Stop(string gbid, string sessionid)
        {
            string key = (gbid ?? "") + "," + (sessionid ?? "");
            // 先摘掉保活记录：SIP 侧会话可能已被设备清理，不摘会一直留在表里（滑动过期兜底）
            bool tracked = RemoveKeepAlive(key);

            var target = GetTargetMonitorService(gbid);
            if (target == null)
            {
                return false;
            }
            bool sent = target.ByeVideoReq(sessionid);
            if (sent)
            {
                logger.Debug("Video request stopped.");
            }
            else
            {
                logger.Warn("SIP 会话不存在，可能已被设备侧清理: " + key);
            }
            // 保活表里登记过就说明这是一次真实点播；两者都没有则该停止请求无意义
            return sent || tracked;
        }
        #endregion

        #region 设备目录
        private readonly object _catalogLock = new object();

        /// <summary>
        /// 目录查询响应：设备回目录后写入缓存，REST 接口按设备编码读取。
        /// 多通道 NVR 的目录按页返回（SumNum 为总通道数，每页数条）：逐页响应到达时合并
        /// 缓存（按通道编码去重追加），避免后一页覆盖前一页导致通道列表不完整。
        /// </summary>
        private void _sipCoreMessageService_OnCatalogReceived(Catalog obj)
        {
            if (obj == null || string.IsNullOrEmpty(obj.DeviceID))
            {
                return;
            }
            var key = AppCache.MakeKey(CacheGroupCatalog, obj.DeviceID);
            var expiry = TimeSpan.FromSeconds(CatalogCacheSlidingSeconds);
            lock (_catalogLock)
            {
                if (AppCache.TryGet(key, out Catalog existing) && existing?.DeviceList?.Items != null)
                {
                    var seen = new HashSet<string>(existing.DeviceList.Items
                        .Where(i => i != null && !string.IsNullOrEmpty(i.DeviceID))
                        .Select(i => i.DeviceID));
                    foreach (var it in obj.DeviceList?.Items ?? new List<Catalog.Item>())
                    {
                        if (it == null || string.IsNullOrEmpty(it.DeviceID) || !seen.Add(it.DeviceID))
                        {
                            continue;
                        }
                        existing.DeviceList.Items.Add(it);
                    }
                    existing.SumNum = obj.SumNum;
                    AppCache.Set(key, existing, expiry);
                }
                else
                {
                    AppCache.Set(key, obj, expiry);
                }
            }
        }
        /// <summary>
        /// Device Catalog Query
        /// </summary>
        /// <param name="deviceId"></param>
        public void DeviceCatalogQuery(string deviceId)
        {
            logger.Debug("Device Catalog Query started.");
            _sipCoreMessageService.DeviceCatalogQuery(deviceId);
        }
        /// <summary>
        /// Device Catalog Subscribe
        /// </summary>
        /// <param name="deviceId"></param>
        public void DeviceCatalogSubscribe(string deviceId)
        {
            logger.Debug("Device Catalog Subscribe started.");
            _sipCoreMessageService.DeviceCatalogSubscribe(deviceId);
        }

        /// <summary>
        /// 用一次完整目录覆盖缓存：按页累加的缓存不会自动剔除设备侧已删除的通道，
        /// 分页全部到齐后由上层（持久化服务）用真实目录重建。
        /// </summary>
        public void SetCatalogSnapshot(string deviceId, List<Catalog.Item> items)
        {
            if (string.IsNullOrEmpty(deviceId) || items == null) { return; }
            var snapshot = new Catalog
            {
                DeviceID = deviceId,
                SumNum = items.Count,
                DeviceList = new Catalog.DevList()
            };
            foreach (Catalog.Item item in items)
            {
                if (item != null) { snapshot.DeviceList.Items.Add(item); }
            }
            lock (_catalogLock)
            {
                AppCache.Set(AppCache.MakeKey(CacheGroupCatalog, deviceId), snapshot,
                    TimeSpan.FromSeconds(CatalogCacheSlidingSeconds));
            }
        }

        /// <summary>
        /// 删除某设备名下已从目录中消失的通道节点：这些通道在设备侧已不存在，
        /// 留着只会让点播/控制打到一个永远没响应的编码上。
        /// </summary>
        public void RemoveChannelNodes(string deviceId, ICollection<string> channelIds)
        {
            if (string.IsNullOrEmpty(deviceId) || channelIds == null || channelIds.Count == 0) { return; }
            var nodes = _sipCoreMessageService.NodeMonitorService;
            if (nodes == null) { return; }

            int removed = 0;
            foreach (string channelId in channelIds)
            {
                if (string.IsNullOrEmpty(channelId)
                    || string.Equals(channelId, deviceId, StringComparison.OrdinalIgnoreCase))
                {
                    // 设备自身的节点不能删（删了设备就不可控了）
                    continue;
                }
                ISIPMonitorCore node;
                if (!nodes.TryGetValue(channelId, out node) || node == null) { continue; }
                // 必须确认节点确实挂在本设备下：通道编码在极端配置下可能与别的设备编码相同，
                // 那种编码对应的是设备节点（ParentDeviceId 为空），删了这台设备就不可控了。
                if (!string.Equals(node.ParentDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (nodes.TryRemove(channelId, out _)) { removed++; }
            }
            if (removed > 0)
            {
                logger.Info("目录刷新：设备 " + deviceId + " 已移除 " + removed + " 个已不存在的通道节点");
            }
        }

        /// <summary>
        /// Notify Catalog Received
        /// </summary>
        /// <param name="obj"></param>
        private void _sipCoreMessageService_OnNotifyCatalogReceived(NotifyCatalog obj)
        {
            if (obj.DeviceList == null)
            {
                return;
            }
            // 注意：不能用 Delegate.BeginInvoke —— .NET Core/.NET 5+ 会抛
            // PlatformNotSupportedException，异常被吞掉后通知永远进不了队列
            // （表现就是「订阅成功但拉不到目录变更通知」）。
            System.Threading.Tasks.Task.Run(() =>
            {
                if (obj.DeviceList == null || obj.DeviceList.Items == null) { return; }
                foreach (var item in obj.DeviceList.Items)
                {
                    NotifyCatalogItem.Enqueue(item);
                }
            });
        }
        #endregion

        #region 设备转动
        /// <summary>
        /// PTZ Control
        /// </summary>
        /// <param name="ptzCommand"></param>
        /// <param name="speed"></param>
        /// <param name="deviceid"></param>
        public void PtzControl(SIPMonitor.PTZCommand ptzCommand, int speed, string deviceid)
        {
            // 不能按 NodeMonitorService 的 key 精确匹配：通道编码未必已建节点（服务重启后
            // 目录还没查过就是这种情况），精确匹配会静默丢指令——接口返回 OK 但设备毫无反应。
            // 统一走 GetTargetMonitorService：通道节点存在就用通道，不存在回落到父设备节点，
            // 报文 DeviceID 仍保持请求的通道编码。
            var monitor = GetTargetMonitorService(deviceid);
            if (monitor == null)
            {
                logger.Warn("PtzControl: 设备未注册或不可寻址: " + deviceid);
                return;
            }
            monitor.PtzContrl(ptzCommand, speed, deviceid);
        }
        #endregion
        #region 设备状态
        private void _sipCoreMessageService_OnDeviceStatusReceived(SIPEndPoint arg1, DeviceStatus arg2)
        {
            if (arg2 == null || string.IsNullOrEmpty(arg2.DeviceID))
            {
                return;
            }
            AppCache.Set(AppCache.MakeKey(CacheGroupStatus, arg2.DeviceID), arg2,
                TimeSpan.FromSeconds(CacheSlidingSeconds));
        }
        /// <summary>
        /// Device Status Query
        /// </summary>
        /// <param name="deviceid"></param>
        public void DeviceStateQuery(string deviceid)
        {
            _sipCoreMessageService.DeviceStateQuery(deviceid);
        }
        #endregion
        #region 录像点播
        private void _sipCoreMessageService_OnRecordInfoReceived(RecordInfo obj)
        {
            if (obj == null || string.IsNullOrEmpty(obj.DeviceID))
            {
                return;
            }
            var expiry = TimeSpan.FromSeconds(CacheSlidingSeconds);
            var items = obj.RecordItems?.Items;
            lock (_recordAggregateLock)
            {
                if (items != null && items.Count > 0)
                {
                    // 录像检索结果按「录像项编码 / 其父设备（NVR）编码 / 响应自身编码」三个 key 去重合并。
                    // 不能用「覆盖写」：多通道（NVR）查询时各通道响应陆续到达，覆盖会把先到的通道录像丢掉
                    // （响应顶层 DeviceID 常是设备编码，与聚合 key 冲突）。
                    foreach (var it in items)
                    {
                        if (it == null || string.IsNullOrEmpty(it.DeviceID)) { continue; }
                        var targets = new HashSet<string> { it.DeviceID };
                        if (!string.Equals(it.DeviceID, obj.DeviceID, StringComparison.OrdinalIgnoreCase))
                        {
                            targets.Add(obj.DeviceID);
                        }
                        string parent = ResolveChannelParent(it.DeviceID);
                        if (!string.IsNullOrEmpty(parent))
                        {
                            targets.Add(parent);
                        }
                        foreach (string t in targets)
                        {
                            MergeRecordItemToKey(it, obj.Name, t, expiry);
                        }
                    }
                }
                else
                {
                    // 空响应（该通道该时段无录像，RecordList 为空）：设备通常把查询编码回显到顶层
                    // DeviceID。必须写缓存并标记已响应，否则接口会误判「设备未响应录像检索」，
                    // 而真实情况只是「该时段没有录像」。
                    AppCache.Set(AppCache.MakeKey(CacheGroupRecordInfo, obj.DeviceID), obj, expiry);
                }

                // 标记本次响应涉及的通道为「已响应」，供接口判断聚合是否完成
                MarkRecordChannelsResponded(obj);
            }
        }

        /// <summary>
        /// 把一条录像项合并到指定编码的检索结果缓存（去重合并，不覆盖已有内容），
        /// 使「查设备/NVR 编码」能返回所有通道异步响应的汇总结果。
        /// 按 通道+起止时间 去重。
        /// </summary>
        private void MergeRecordItemToKey(RecordInfo.Item item, string name, string keyDeviceId, TimeSpan expiry)
        {
            if (string.IsNullOrWhiteSpace(keyDeviceId)) { return; }
            var key = AppCache.MakeKey(CacheGroupRecordInfo, keyDeviceId);
            if (AppCache.TryGet(key, out RecordInfo agg) && agg?.RecordItems?.Items != null)
            {
                var existingKeys = new HashSet<string>(agg.RecordItems.Items
                    .Where(x => x != null)
                    .Select(x => x.DeviceID + "|" + x.StartTime + "|" + x.EndTime));
                string sig = item.DeviceID + "|" + item.StartTime + "|" + item.EndTime;
                if (existingKeys.Add(sig))
                {
                    agg.RecordItems.Items.Add(item);
                    agg.SumNum = agg.RecordItems.Items.Count;
                }
                AppCache.Set(key, agg, expiry);
            }
            else
            {
                var fresh = new RecordInfo
                {
                    DeviceID = keyDeviceId,
                    Name = name,
                    RecordItems = new RecordInfo.RecordList()
                };
                fresh.RecordItems.Items.Add(item);
                fresh.SumNum = 1;
                AppCache.Set(key, fresh, expiry);
            }
        }

        /// <summary>
        /// 把本次录像检索响应涉及的通道标记为「已响应」：
        /// - 有录像项：按录像项编码处理（== 请求编码则移除；是通道则从父设备 pending 移除）；
        /// - 空响应（该通道该时段无录像）：真机通常把查询编码回显到顶层 DeviceID，
        ///   按顶层编码移除对应 pending，避免接口等满超时误报「设备未响应」。
        /// 注意：有录像项的响应顶层 DeviceID 可能是设备编码（不是通道），不能据此移除整个 pending。
        /// </summary>
        private void MarkRecordChannelsResponded(RecordInfo obj)
        {
            var items = obj?.RecordItems?.Items;
            if (items == null || items.Count == 0)
            {
                // 空响应：顶层 DeviceID 即查询目标（真机回显）或父设备编码
                if (string.IsNullOrEmpty(obj?.DeviceID)) { return; }
                if (_recordQueryPending.ContainsKey(obj.DeviceID))
                {
                    _recordQueryPending.Remove(obj.DeviceID);
                    return;
                }
                string parent0 = ResolveChannelParent(obj.DeviceID);
                if (!string.IsNullOrEmpty(parent0)
                    && _recordQueryPending.TryGetValue(parent0, out var entry0))
                {
                    entry0.channels.Remove(obj.DeviceID);
                    if (entry0.channels.Count == 0)
                    {
                        _recordQueryPending.Remove(parent0);
                    }
                }
                return;
            }

            foreach (var it in items)
            {
                if (it == null || string.IsNullOrEmpty(it.DeviceID)) { continue; }
                if (_recordQueryPending.ContainsKey(it.DeviceID))
                {
                    _recordQueryPending.Remove(it.DeviceID);
                    continue;
                }
                string parent = ResolveChannelParent(it.DeviceID);
                if (!string.IsNullOrEmpty(parent)
                    && _recordQueryPending.TryGetValue(parent, out var entry))
                {
                    entry.channels.Remove(it.DeviceID);
                    if (entry.channels.Count == 0)
                    {
                        _recordQueryPending.Remove(parent);
                    }
                }
            }
        }

        /// <summary>
        /// History Record File Query
        /// <para>多通道设备（NVR）：按「查 NVR 编码 = 查其所有通道」语义解析目标通道列表，
        /// 逐通道向设备下发检索（报文 DeviceID=通道编码），响应异步回传并按请求编码聚合缓存。</para>
        /// </summary>
        /// <param name="deviceId">请求编码：NVR 编码（自动展开所有通道）或通道编码（单通道查询）</param>
        public int RecordFileQuery(string deviceId, DateTime startTime, DateTime endTime, string type)
        {
            var channels = ResolveRecordQueryTargets(deviceId);
            if (channels.Count == 0)
            {
                logger.Warn("RecordFileQuery: 无法解析查询目标（设备未注册且无通道目录/落库）: " + deviceId);
                return 0;
            }

            // 清掉上一次的聚合结果，避免旧录像与新响应混淆（缓存滑动过期，旧条目可能仍在）；
            // 登记本次查询的目标通道集合，供接口判断「聚合完成」（所有目标通道都已响应）。
            lock (_recordAggregateLock)
            {
                AppCache.Remove(AppCache.MakeKey(CacheGroupRecordInfo, deviceId));
                _recordQueryPending[deviceId] = (new HashSet<string>(channels), DateTime.Now);
            }

            // 父设备 monitor 只解析一次：遍历通道都向它下发。
            // 注意不能用 GetTargetMonitorService(channelId)：目录处理会把通道也建成 monitor，
            // 其 DeviceId 是通道编码，RecordFileQueryFor 用 DeviceId 拼 To URI 会导致
            // 真实 NVR（海康等）按自身编码匹配不到而静默丢弃，检索超时。
            // 必须用注册设备编码的父设备 monitor（To=设备编码、报文 DeviceID=通道编码）。
            var parent = ResolveRecordParentMonitor(deviceId, channels);
            if (parent == null)
            {
                logger.Warn("RecordFileQuery: 无法解析父设备 monitor（设备未注册且无目录/落库）: " + deviceId);
                return 0;
            }

            int sent = 0;
            foreach (string channelId in channels)
            {
                try
                {
                    parent.RecordFileQueryFor(startTime, endTime, type, channelId);
                    sent++;
                }
                catch (Exception ex)
                {
                    logger.Error("RecordFileQuery 下发异常: " + channelId + ": " + ex.Message);
                }
            }
            logger.Debug("RecordFileQuery: 已向 " + sent + "/" + channels.Count + " 个通道下发检索: " + deviceId);
            return sent;
        }

        /// <summary>
        /// 解析录像检索的父设备 monitor（注册设备编码）：
        /// 请求编码本身是注册设备 → 直接用；是通道编码 → 反查父设备；
        /// 仍无 → 从目标通道列表反查任一台父设备。保证 To URI 用设备编码。
        /// </summary>
        private ISIPMonitorCore ResolveRecordParentMonitor(string deviceId, List<string> channels)
        {
            ISIPMonitorCore parent = GetTargetMonitorService(deviceId);
            if (parent != null)
            {
                return parent;
            }
            string parentId = ResolveChannelParent(deviceId);
            if (parentId != null)
            {
                parent = GetTargetMonitorService(parentId);
                if (parent != null)
                {
                    return parent;
                }
            }
            foreach (string ch in channels)
            {
                string pid = ResolveChannelParent(ch);
                if (pid == null) { continue; }
                parent = GetTargetMonitorService(pid);
                if (parent != null)
                {
                    return parent;
                }
            }
            return null;
        }

        /// <summary>
        /// 解析录像检索目标通道列表：
        /// 1) 目录缓存里该设备（NVR）目录下的 Device 类型通道；
        /// 2) 持久化通道表（启动时注入的解析器）——与目录缓存合并。
        ///    多通道 NVR 的目录按页返回，内存目录缓存可能不全，落库通道（每次目录
        ///    查询/订阅都 upsert）更完整，两者并集保证查 NVR 编码时所有通道都被查询；
        /// 3) 仍为空则把请求编码本身当查询目标（单通道设备 / 直接查通道编码）。
        /// </summary>
        private List<string> ResolveRecordQueryTargets(string deviceId)
        {
            var list = new List<string>();
            if (TryGetCatalog(deviceId, out Catalog catalog) && catalog?.DeviceList?.Items != null)
            {
                foreach (var it in catalog.DeviceList.Items)
                {
                    if (it == null || string.IsNullOrEmpty(it.DeviceID)) { continue; }
                    if (DevType.GetCataType(it.DeviceID) == DevCataType.Device)
                    {
                        list.Add(it.DeviceID);
                    }
                }
            }
            if (_deviceChannelResolver != null)
            {
                try
                {
                    var fromDb = _deviceChannelResolver(deviceId);
                    if (fromDb != null)
                    {
                        list.AddRange(fromDb.Where(id => !string.IsNullOrWhiteSpace(id)));
                    }
                }
                catch (Exception ex)
                {
                    logger.Warn("ResolveRecordQueryTargets 持久化通道解析失败: " + ex.Message);
                }
            }
            list = list.Distinct().ToList();
            if (list.Count == 0 && GetTargetMonitorService(deviceId) != null)
            {
                list.Add(deviceId);
            }
            return list;
        }

        /// <summary>
        /// 判断一次录像检索是否已完成（所有目标通道都已响应，或发起已超时）。
        /// 无进行中查询记录时返回 true（避免接口无谓等待）。30 秒兜底防 pending 泄漏。
        /// </summary>
        public bool RecordQueryDone(string deviceId)
        {
            lock (_recordAggregateLock)
            {
                if (_recordQueryPending.TryGetValue(deviceId, out var entry))
                {
                    if (entry.channels.Count == 0
                        || DateTime.Now - entry.created > TimeSpan.FromSeconds(30))
                    {
                        _recordQueryPending.Remove(deviceId);
                        return true;
                    }
                    return false;
                }
                return true;
            }
        }

        public async Task<Tuple<string, int, GB28181.SIPHeader, ProtocolType>> VideoDownloadReq(DateTime beginTime, DateTime endTime, string gbid, int[] mediaPort, string receiveIP)
        {
            logger.Debug("Video Download Request started.");
            var target = GetTargetMonitorService(gbid);
            if (target == null)
            {
                return null;
            }
            var taskResult = await Task.Factory.StartNew(() =>
            {
                var sent = target.VideoDownloadReq(beginTime, endTime, mediaPort, receiveIP, true);
                var result = target.WaitRequestResult(sent.Item2);
                return result;
            });
            // 同上：超时返回 null，需判空
            if (taskResult == null)
            {
                logger.Warn("VideoDownloadReq 超时，未收到设备 SIP 响应: " + gbid);
                return null;
            }
            if (!TryValidateMediaResponse("VideoDownloadReq", gbid, taskResult))
            {
                return null;
            }
            var ipaddress = _sipCoreMessageService.GetReceiveIP(taskResult.Item2.Body);
            var port = _sipCoreMessageService.GetReceivePort(taskResult.Item2.Body, SDPMediaTypesEnum.video);
            var header = taskResult.Item1.Header;
            RememberSsrc(gbid, taskResult.Item2.Body);
            // 回放/下载设备应答里的 f= 媒体源描述留痕（不影响结果）
            try
            {
                string fSource = _sipCoreMessageService.GetMediaSource(taskResult.Item2.Body);
                if (!string.IsNullOrEmpty(fSource))
                {
                    logger.Debug("BackVideoReq 设备应答 f=: " + fSource + ", device=" + gbid);
                }
            }
            catch (Exception ex)
            {
                logger.Warn("BackVideoReq 解析 f= 失败: " + ex.Message);
            }
            return Tuple.Create(ipaddress, port, header, ProtocolType.Udp);
        }

        /// <summary>
        /// 校验设备 SIP 响应里确实带了 SDP：设备回 400/488 等拒绝响应时 Body 为空，
        /// 直接拿 Body 去解析会抛 NullReferenceException，被上层吞成 code=0，看不出真实原因。
        /// </summary>
        private bool TryValidateMediaResponse(string operation, string gbid, Tuple<SIPRequest, SIPResponse> taskResult)
        {
            if (taskResult.Item2 == null)
            {
                logger.Warn(operation + ": 设备无 SIP 响应，未返回 SDP: " + gbid);
                return false;
            }
            if (string.IsNullOrEmpty(taskResult.Item2.Body))
            {
                logger.Warn(operation + ": 设备未返回 SDP（SIP " + taskResult.Item2.StatusCode + " "
                    + taskResult.Item2.ReasonPhrase + "），可能已超过设备最大并发路数或被拒绝: " + gbid);
                return false;
            }
            return true;
        }

        /// <summary>记住设备在 200 OK SDP 里回的 SSRC（y=），回放/下载同样要落进会话表</summary>
        private void RememberSsrc(string gbid, string sdp)
        {
            try
            {
                uint ssrc = _sipCoreMessageService.GetSSRC(sdp);
                if (ssrc > 0)
                {
                    AppCache.Set(AppCache.MakeKey(CacheGroupSsrc, gbid), ssrc,
                        TimeSpan.FromSeconds(SsrcCacheSlidingSeconds));
                }
            }
            catch (Exception ex)
            {
                logger.Warn("解析 SSRC 失败: " + ex.Message);
            }
        }

        /// <summary>
        /// BackVideoStop
        /// </summary>
        /// <param name="gbid"></param>
        /// <param name="sessionid"></param>
        /// <returns></returns>
        public bool BackVideoStopPlayingControlReq(string gbid, string sessionid)
        {
            string key = (gbid ?? "") + "," + (sessionid ?? "");
            bool tracked = RemoveKeepAlive(key);

            var target = GetTargetMonitorService(gbid);

            if (target == null)
            {
                return false;
            }
            bool sent = target.BackVideoStopPlayingControlReq(sessionid);
            logger.Debug("BackVideoStopPlayingControlReq stopped.");
            return sent || tracked;
        }
        /// <summary>
        /// BackVideoSpeed
        /// </summary>
        /// <param name="gbid"></param>
        /// <param name="sessionid"></param>
        /// <param name="scale"></param>
        /// <returns></returns>
        public bool BackVideoPlaySpeedControlReq(string gbid, string sessionid, float scale)
        {
            var target = GetTargetMonitorService(gbid);

            if (target == null)
            {
                return false;
            }
            target.BackVideoPlaySpeedControlReq(sessionid, scale);
            logger.Debug("BackVideoPlaySpeedControlReq stopped.");
            return true;
        }
        /// <summary>
        /// BackVideoPause
        /// </summary>
        /// <param name="gbid"></param>
        /// <param name="sessionid"></param>
        /// <returns></returns>
        public bool BackVideoPauseControlReq(string gbid, string sessionid)
        {
            var target = GetTargetMonitorService(gbid);

            if (target == null)
            {
                return false;
            }
            target.BackVideoPauseControlReq(sessionid);
            logger.Debug("BackVideoPauseControlReq stopped.");
            return true;
        }
        /// <summary>
        /// BackVideoContinue
        /// </summary>
        /// <param name="gbid"></param>
        /// <param name="sessionid"></param>
        /// <returns></returns>
        public bool BackVideoContinuePlayingControlReq(string gbid, string sessionid)
        {
            var target = GetTargetMonitorService(gbid);

            if (target == null)
            {
                return false;
            }
            target.BackVideoContinuePlayingControlReq(sessionid);
            logger.Debug("BackVideoContinuePlayingControlReq stopped.");
            return true;
        }
        /// <summary>
        /// BackVideoPosition
        /// </summary>
        /// <param name="gbid"></param>
        /// <param name="sessionid"></param>
        /// <param name="range"></param>
        /// <returns></returns>
        public bool BackVideoPlayPositionControlReq(string gbid, string sessionid, long time)
        {
            var target = GetTargetMonitorService(gbid);

            if (target == null)
            {
                return false;
            }
            target.BackVideoPlayPositionControlReq(sessionid, time);
            logger.Debug("BackVideoPlayPositionControlReq stopped.");
            return true;
        }
        #endregion
    }
}
