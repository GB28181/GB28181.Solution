
using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading.Tasks;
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
        private Dictionary<string, Catalog> _Catalogs = new Dictionary<string, Catalog>();
        /// <summary>通道编码 → 最近一次点播设备回应的 SSRC（y=）</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, uint> _sessionSsrc =
            new System.Collections.Concurrent.ConcurrentDictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Catalog> Catalogs => _Catalogs;
        private Queue<NotifyCatalog.Item> _NotifyCatalogItem = new Queue<NotifyCatalog.Item>();
        public Queue<NotifyCatalog.Item> NotifyCatalogItem => _NotifyCatalogItem;
        private Dictionary<string, DeviceStatus> _DeviceStatuses = new Dictionary<string, DeviceStatus>();
        public Dictionary<string, DeviceStatus> DeviceStatuses => _DeviceStatuses;
        private Dictionary<string, RecordInfo> _RecordInfoes = new Dictionary<string, RecordInfo>();
        public Dictionary<string, RecordInfo> RecordInfoes => _RecordInfoes;
        public System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> VideoSessionAlive => _VideoSessionKeepAlive;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _VideoSessionKeepAlive =
            new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);

        // 设备异步上报的结果缓存：设备回响应时写入，REST 接口按设备编码读取
        private readonly Dictionary<string, DeviceInfo> _deviceInfos = new Dictionary<string, DeviceInfo>();
        public Dictionary<string, DeviceInfo> DeviceInfos => _deviceInfos;
        private readonly Dictionary<string, PresetInfo> _presetInfos = new Dictionary<string, PresetInfo>();
        public Dictionary<string, PresetInfo> PresetInfos => _presetInfos;
        private readonly Dictionary<string, DeviceConfigDownload> _deviceConfigs = new Dictionary<string, DeviceConfigDownload>();
        public Dictionary<string, DeviceConfigDownload> DeviceConfigs => _deviceConfigs;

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
            return _VideoSessionKeepAlive.ContainsKey(KeyOfSession(gbid, info.SessionId));
        }

        /// <summary>协商成功后把占位替换为真实会话信息。</summary>
        public void CompleteLiveSession(string gbid, LiveSessionInfo info)
        {
            lock (_liveLock)
            {
                LiveSessionState st;
                if (_liveSessions.TryGetValue(gbid, out st) && st.Negotiating)
                {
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
                // 整设备：清掉该设备所有保活记录与复用会话
                foreach (var key in _VideoSessionKeepAlive.Keys)
                {
                    if (key.StartsWith(deviceId + ",", StringComparison.OrdinalIgnoreCase))
                    {
                        _VideoSessionKeepAlive.TryRemove(key, out _);
                    }
                }
                lock (_liveLock)
                {
                    _liveSessions.Remove(deviceId);
                }
            }
            else
            {
                // 精确到会话：只清该 CallId 对应的保活记录
                string key = KeyOfSession(deviceId, callId);
                _VideoSessionKeepAlive.TryRemove(key, out _);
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
        }

        #region 设备异步上报结果缓存

        /// <summary>设备信息查询响应</summary>
        private void _sipCoreMessageService_OnDeviceInfoReceived(SIPEndPoint remoteEP, DeviceInfo device)
        {
            if (device == null || string.IsNullOrEmpty(device.DeviceID))
            {
                return;
            }
            lock (_deviceInfos)
            {
                _deviceInfos[device.DeviceID] = device;
            }
        }

        /// <summary>预置位查询响应</summary>
        private void _sipCoreMessageService_OnPresetQueryReceived(SIPEndPoint remoteEP, PresetInfo preset)
        {
            if (preset == null || string.IsNullOrEmpty(preset.DeviceID))
            {
                return;
            }
            lock (_presetInfos)
            {
                _presetInfos[preset.DeviceID] = preset;
            }
        }

        /// <summary>设备配置查询（ConfigDownload）响应</summary>
        private void _sipCoreMessageService_OnDeviceConfigDownloadReceived(SIPEndPoint remoteEP, DeviceConfigDownload config)
        {
            if (config == null || string.IsNullOrEmpty(config.DeviceID))
            {
                return;
            }
            lock (_deviceConfigs)
            {
                _deviceConfigs[config.DeviceID] = config;
            }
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
            if (_sipCoreMessageService.NodeMonitorService.ContainsKey(gbid))
            {
                return _sipCoreMessageService.NodeMonitorService[gbid];
            }
            return null;
        }
        /// <summary>
        /// Real Video Request
        /// </summary>
        /// <param name="gbid"></param>
        /// <param name="mediaPort"></param>
        /// <param name="receiveIP"></param>
        /// <returns></returns>
        public async Task<Tuple<string, int, GB28181.SIPHeader, ProtocolType>> RealVideoReq(string gbid, int[] mediaPort, string receiveIP)
        {
            logger.Debug("Make video request started.");
            var target = GetTargetMonitorService(gbid);
            if (target == null)
            {
                return null;
            }
            var taskResult = await Task.Factory.StartNew(() =>
            {
                var sent = target.RealVideoReq(mediaPort, receiveIP, true);
                var result = target.WaitRequestResult(sent.Item2);
                return result;
            });
            // WaitRequestResult 现在带超时（超时返回 null），必须先判空再解引用
            if (taskResult == null)
            {
                logger.Warn("RealVideoReq 超时，未收到设备 SIP 响应: " + gbid);
                return null;
            }
            if (!TryValidateMediaResponse("RealVideoReq", gbid, taskResult))
            {
                return null;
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
                    _sessionSsrc[gbid] = ssrc;
                }
            }
            catch (Exception ex)
            {
                logger.Warn("RealVideoReq 解析 SSRC 失败: " + ex.Message);
            }
            return Tuple.Create(ipaddress, port, header, ProtocolType.Udp);
        }

        /// <summary>最近一次点播时设备回应的 SSRC（0 表示设备没在 SDP 里给 y=）</summary>
        public uint GetSessionSsrc(string gbid)
        {
            if (string.IsNullOrEmpty(gbid)) { return 0; }
            uint ssrc;
            return _sessionSsrc.TryGetValue(gbid, out ssrc) ? ssrc : 0;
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
            var target = GetTargetMonitorService(gbid);
            if (target == null)
            {
                return null;
            }
            var taskResult = await Task.Factory.StartNew(() =>
            {
                var sent = target.BackVideoReq(beginTime, endTime, mediaPort, receiveIP, true);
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
            // 先摘掉保活记录：SIP 侧会话可能已被设备清理，不摘会一直留在表里（只增不减）
            bool tracked = _VideoSessionKeepAlive.TryRemove(key, out _);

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
        /// <summary>
        /// 目录查询响应：设备回目录后写入缓存，REST 接口按设备编码读取。
        /// 注意：原实现里这段处理逻辑被整段注释、且构造函数中也没有订阅该事件，
        /// 因此 Catalogs 永远为空 —— 目录接口必然超时返回空。
        /// </summary>
        private void _sipCoreMessageService_OnCatalogReceived(Catalog obj)
        {
            if (obj == null || string.IsNullOrEmpty(obj.DeviceID))
            {
                return;
            }

            lock (_Catalogs)
            {
                _Catalogs[obj.DeviceID] = obj;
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
            _sipCoreMessageService.PtzControl(ptzCommand, speed, deviceid);
        }
        #endregion
        #region 设备状态
        private void _sipCoreMessageService_OnDeviceStatusReceived(SIPEndPoint arg1, DeviceStatus arg2)
        {
            if (!DeviceStatuses.ContainsKey(arg2.DeviceID))
            {
                DeviceStatuses.Add(arg2.DeviceID, arg2);
            }
            else
            {
                DeviceStatuses.Remove(arg2.DeviceID);
                DeviceStatuses.Add(arg2.DeviceID, arg2);
            }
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
            // 读取方（gRPC RecordFileQuery）会锁同一个对象，必须保持一致
            lock (_RecordInfoes)
            {
                if (!_RecordInfoes.ContainsKey(obj.DeviceID))
                {
                    _RecordInfoes.Add(obj.DeviceID, obj);
                }
                else
                {
                    _RecordInfoes.Remove(obj.DeviceID);
                    _RecordInfoes.Add(obj.DeviceID, obj);
                }
            }
        }
        /// <summary>
        /// History Record File Query
        /// </summary>
        /// <param name="deviceId"></param>
        /// <param name="startTime"></param>
        /// <param name="endTime"></param>
        /// <param name="type"></param>
        /// <returns></returns>
        public int RecordFileQuery(string deviceId, DateTime startTime, DateTime endTime, string type)
        {
            return _sipCoreMessageService.RecordFileQuery(deviceId, startTime, endTime, type);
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
                    _sessionSsrc[gbid] = ssrc;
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
            bool tracked = _VideoSessionKeepAlive.TryRemove(key, out _);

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
