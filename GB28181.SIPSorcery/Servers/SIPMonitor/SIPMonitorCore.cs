using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using GB28181.App;
using GB28181.Config;
using GB28181.Logger4Net;
using GB28181.Net;
using GB28181.Protocol;
using GB28181.Servers;
using GB28181.Servers.SIPMessages;
using GB28181.Sys;
using GB28181.Sys.XML;
using SIPSorcery.SIP;

namespace GB28181.Servers.SIPMonitor
{
    /// <summary>
    /// sip监控核心服务，每一个接入节点都有一个监控服务实例
    /// </summary>
    public class SIPMonitorCore : ISIPMonitorCore
    {
        #region 私有字段
        private static ILog logger = AppState.logger;

        //concurent requet/reply
        private ConcurrentDictionary<string, SIPRequest> _syncRequestContext = new ConcurrentDictionary<string, SIPRequest>();
        /// <summary>
        /// 按 Call-ID 隔离的响应等待器：AckRequest 收到 200 OK 时完成对应 CallId 的 TCS，
        /// 多个并发点播（同一设备多通道）各自等待自己的响应，不再共享单个 AutoResetEvent。
        /// </summary>
        private readonly ConcurrentDictionary<string, TaskCompletionSource<Tuple<SIPRequest, SIPResponse>>> _responseWaiters =
            new ConcurrentDictionary<string, TaskCompletionSource<Tuple<SIPRequest, SIPResponse>>>(StringComparer.Ordinal);
        private ISipMessageCore _sipMsgCoreService;
        /// <summary>
        /// 远程终结点
        /// </summary>
        public SIPEndPoint RemoteEndPoint { get; set; }
        /// <summary>
        /// 通道节点所属的父设备编码（设备节点为 null）
        /// </summary>
        public string ParentDeviceId { get; set; }
        /// <summary>
        /// rtp数据通道
        /// </summary>
        // RTP wil be established from other place 
        //  private Channel _channel;
        public string DeviceId { get; set; }

        private SIPRequest _reqSession;
        private int[] _mediaPort;
        //  private SIPContactHeader _contact;
        private string _toTag;
        /// <summary>按 Call-ID 记录各会话的 To-Tag，避免多路点播共用 _toTag 时发错 BYE</summary>
        private ConcurrentDictionary<string, string> _toTags = new ConcurrentDictionary<string, string>();
        //  private SIPViaSet _via;
        private int _recordTotal = -1;

        /// <summary>等待设备 SIP 响应的上限（秒），避免无响应时永久阻塞</summary>
        private const int WaitResultSeconds = 15;
        /// <summary>关键帧请求最小间隔（毫秒）：防止页面高频点击导致编码器频繁插 I 帧</summary>
        private const int KeyFrameRequestMinIntervalMs = 1000;
        /// <summary>上次关键帧请求时间（Environment.TickCount64），用于 1 秒节流</summary>
        private long _lastKeyFrameRequestTicks;
        //   private DevStatus _Status;
        private SIPAccount _sipAccount;

        private ISIPTransport _sipTransport;

        #endregion

        #region 事件回调
        /// <summary>
        /// 视频流回调
        /// </summary>
        public event Action<RTPFrame> OnStreamReady;
        #endregion

        #region 初始化监控
        //public SIPMonitorCore(ISipMessageCore sipMsgCoreService, ISIPTransport sipTransport, ISipAccountStorage sipAccountStorage)
        public SIPMonitorCore(ISipMessageCore sipMessageCore, ISIPTransport sipTransport, ISipStorage sipAccountStorage)
        {
            _sipMsgCoreService = sipMessageCore;
            _sipTransport = sipTransport;
            _sipAccount = sipAccountStorage.GetLocalSipAccout();
        }

        #endregion

        #region 实时视频

        /// <summary>
        /// 实时视频请求
        /// </summary>
        /// <param name="deviceId">设备编码</param>
        public void RealVideoReq()
        {
            //_mediaPort = _msgCore.SetMediaPort();
            //string localIp = _msgCore.LocalEP.Address.ToString();
            //string fromTag = CallProperties.CreateNewTag();
            //int cSeq = CallHelpers.CreateNewCSeq();
            //string callId = CallProperties.CreateNewCallId();

            //SIPURI remoteUri = new SIPURI(_deviceId, _remoteEP.ToHost(), "");
            //SIPURI localUri = new SIPURI(_msgCore.LocalSIPId, _msgCore.LocalEP.ToHost(), "");
            //SIPFromHeader from = new SIPFromHeader(null, localUri, fromTag);
            //SIPToHeader to = new SIPToHeader(null, remoteUri, null);
            //SIPRequest realReq = _msgCore.Transport.GetRequest(SIPMethodsEnum.INVITE, remoteUri);
            //SIPContactHeader contactHeader = new SIPContactHeader(null, localUri);
            //realReq.Header.Contact.Clear();
            //realReq.Header.Contact.Add(contactHeader);

            //realReq.Header.Allow = null;
            //realReq.Header.From = from;
            //realReq.Header.To = to;
            //realReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            //realReq.Header.CSeq = cSeq;
            //realReq.Header.CallId = callId;
            //realReq.Header.Subject = SetSubject();
            //realReq.Header.ContentType = "application/sdp";

            //realReq.Body = SetMediaReq(localIp, _mediaPort);
            //_msgCore.SendReliableRequest(_remoteEP, realReq);
            //_reqSession = realReq;
        }


        /// <summary>
        /// 实时视频请求；返回 (CSeq, CallId)。needResult=true 时按 CallId 登记等待器，
        /// 供 <see cref="WaitRequestResult(string)"/> 精确等待本会话的 200 OK。
        /// </summary>
        /// <param name="mediaPort">接收Port</param>
        /// <param name="receiveIP">接收IP</param>
        public Tuple<int, string> RealVideoReq(int[] mediaPort, string receiveIP, bool needResult)
        {
            return RealVideoReq(mediaPort, receiveIP, needResult, null);
        }

        /// <summary>
        /// 实时视频请求（指定 Subject 目标编码）；返回 (CSeq, CallId)。
        /// needResult=true 时按 CallId 登记等待器，供 <see cref="WaitRequestResult(string)"/>
        /// 精确等待本会话的 200 OK。
        /// </summary>
        /// <param name="mediaPort">接收Port</param>
        /// <param name="receiveIP">接收IP</param>
        /// <param name="subjectId">INVITE Subject 里的目标编码：多通道设备传通道 ID（缺省用 DeviceId）。
        /// To URI 始终用 DeviceId（注册的设备编码），Subject 指定要推的通道。</param>
        public Tuple<int, string> RealVideoReq(int[] mediaPort, string receiveIP, bool needResult, string subjectId)
        {
            return RealVideoReq(mediaPort, receiveIP, needResult, subjectId, 0);
        }

        /// <summary>
        /// 实时视频请求（指定 Subject + 码流类型）；streamProfile 非 0 时 SDP 追加码流选择属性。
        /// </summary>
        public Tuple<int, string> RealVideoReq(int[] mediaPort, string receiveIP, bool needResult, string subjectId, int streamProfile)
        {
            _mediaPort = mediaPort;
            //  _mediaPort = _msgCore.SetMediaPort();
            //  string localIp = _msgCore.LocalEP.Address.ToString();
            string fromTag = CallProperties.CreateNewTag();
            int cSeq = CallHelpers.CreateNewCSeq();
            string callId = CallProperties.CreateNewCallId();
            logger.Debug("RealVideoReq: DeviceId=" + DeviceId + " Subject=" + (subjectId ?? DeviceId)
                + " StreamProfile=" + streamProfile);
            // NVR 场景 To/Request-URI 用通道编码：海康等 NVR 对「To=设备编码 + Subject=通道」的
            // INVITE 直接回 400，必须把点播目标放在 Request-URI/To 上（与 Subject 保持一致）。
            SIPURI remoteUri = new SIPURI(subjectId ?? DeviceId, RemoteSipHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, fromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, null);
            SIPRequest sipRequest = _sipTransport.GetRequest(SIPMethodsEnum.INVITE, remoteUri);
            var contactHeader = new SIPContactHeader(null, localUri);
            sipRequest.Header.Contact.Clear();
            sipRequest.Header.Contact.Add(contactHeader);

            sipRequest.Header.Allow = null;
            sipRequest.Header.From = from;
            sipRequest.Header.To = to;
            sipRequest.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            sipRequest.Header.CSeq = cSeq;
            sipRequest.Header.CallId = callId;
            sipRequest.Header.Subject = SetSubject(subjectId ?? DeviceId);
            sipRequest.Header.ContentType = SIPHeader.ContentTypes.Application_SDP;
            sipRequest.Body = SetMediaReq(receiveIP, mediaPort, streamProfile);
            _sipMsgCoreService.SendReliableRequest(RemoteEndPoint, sipRequest);
            _reqSession = sipRequest;
            if (needResult)
            {
                _syncRequestContext.TryAdd(callId, sipRequest);
                // 发送前注册等待器，避免设备 200 OK 先于注册到达而丢失结果
                _responseWaiters[callId] = new TaskCompletionSource<Tuple<SIPRequest, SIPResponse>>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }
            return Tuple.Create(cSeq, callId);
        }



        /// <summary>
        /// 确认接收视频请求
        /// </summary>
        /// <param name="toTag">toTag</param>
        /// <returns></returns>
        //   public void AckRequest(string toTag, string ip, int port)
        public void AckRequest(SIPResponse response)
        {
            if (response == null || response.Header == null)
            {
                logger.Warn("AckRequest: 收到空响应，忽略。DeviceId=" + DeviceId);
                return;
            }

            // 同一设备可能同时有多路点播，必须按响应里的 Call-ID 找回对应的 INVITE，
            // 不能依赖"最后一次请求"字段 _reqSession，否则并发时会给错误的对话发 ACK。
            SIPRequest session = _reqSession;
            if (!string.IsNullOrEmpty(response.Header.CallId)
                && _syncRequestContext.TryGetValue(response.Header.CallId, out SIPRequest matchedSession))
            {
                session = matchedSession;
            }
            if (session == null)
            {
                logger.Warn("AckRequest: 找不到与该响应匹配的请求，忽略。DeviceId=" + DeviceId + ", CallId=" + response.Header.CallId);
                return;
            }

            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            // ACK 的 Request-URI 必须与 INVITE 一致：多通道 NVR 点播时是通道编码，用 DeviceId 会让设备不认这条对话
            SIPURI remoteUri = new SIPURI(session.Header.To.ToURI.User, RemoteEndPoint.ToHost(), "");
            SIPRequest ackReq = _sipTransport.GetRequest(SIPMethodsEnum.ACK, remoteUri);
            SIPFromHeader from = session.Header.From;
            SIPToHeader to = session.Header.To;
            to.ToTag = response.Header.To.ToTag;
            var header = new SIPHeader(from, to, session.Header.CSeq, session.Header.CallId)
            {
                CSeqMethod = SIPMethodsEnum.ACK,
                Contact = session.Header.Contact,
                // 会话表里存的请求可能没有保留 Via，回退到 GetRequest 生成的那条，避免 ACK 缺 Via 被设备丢弃
                Vias = HasVias(session.Header.Vias) ? session.Header.Vias : ackReq.Header.Vias,
                UserAgent = GBSIPConstants.SIP_USERAGENT_STRING,
                Allow = null
            };
            ackReq.Header = header;
            _toTag = response.Header.To.ToTag;
            if (!string.IsNullOrEmpty(response.Header.CallId))
            {
                _toTags[response.Header.CallId] = response.Header.To.ToTag;
                // 落盘记录这次点播的对话信息，进程重启后据此补发 BYE 释放设备侧会话
                PersistSession(session, response.Header.To.ToTag);
            }

            if (_syncRequestContext.ContainsKey(response.Header.CallId))
            {

                SIPRequest request = _syncRequestContext[response.Header.CallId];

                var targetValue = new Tuple<SIPRequest, SIPResponse>(request, response);
                // 完成对应 CallId 的等待者：并发点播各自唤醒自己的等待线程，
                // 不再通过单个 AutoResetEvent 广播（避免唤醒错等待者 / 拿错响应）。
                if (_responseWaiters.TryGetValue(response.Header.CallId, out TaskCompletionSource<Tuple<SIPRequest, SIPResponse>> waiter))
                {
                    waiter.TrySetResult(targetValue);
                }

            }
            _sipMsgCoreService.SendRequest(RemoteEndPoint, ackReq);
        }

        /// <summary>
        /// 设备对点播请求回终态失败响应（如 400/486/488）时，按 CallId 立即完成等待器，
        /// 让 WaitRequestResult 快速返回（而非等满 WaitResultSeconds），
        /// 同时保留失败响应供调用方区分「设备拒绝」与「超时」。
        /// </summary>
        public void FailRequest(SIPResponse response)
        {
            if (response == null || response.Header == null || string.IsNullOrEmpty(response.Header.CallId))
            {
                return;
            }
            string callId = response.Header.CallId;
            if (!_responseWaiters.TryGetValue(callId, out TaskCompletionSource<Tuple<SIPRequest, SIPResponse>> waiter))
            {
                return;   // 非点播等待（订阅/目录等），无需处理
            }
            _syncRequestContext.TryGetValue(callId, out SIPRequest session);
            waiter.TrySetResult(new Tuple<SIPRequest, SIPResponse>(session, response));
            logger.Warn("设备拒绝请求：status=" + (int)response.Status + "，CallId=" + callId + "，DeviceId=" + DeviceId);
        }

        /// <summary>
        /// 该节点是否持有指定 CallId 的点播会话。
        /// 多通道 NVR 的 INVITE To/Request-URI 用通道编码（不在设备注册表里），
        /// 响应到达时无法按 To 用户找到节点，需按 CallId 反查。
        /// </summary>
        public bool HasSession(string callId)
        {
            return !string.IsNullOrEmpty(callId)
                && (_syncRequestContext.ContainsKey(callId) || _responseWaiters.ContainsKey(callId));
        }

        private FileStream m_fs;
        //private void RtpChannel_OnFrameReady(RTPFrame frame)
        //{
        //    OnStreamReady?.Invoke(frame);
        //    //foreach (var item in frame.FramePackets)
        //    //{
        //    //    logger.Debug("Seq:" + item.Header.SequenceNumber + "----Timestamp:" + item.Header.Timestamp + "-----Length:" + item.Payload.Length);
        //    //}
        //    //byte[] buffer = frame.GetFramePayload();
        //    //if (this.m_fs == null)
        //    //{
        //    //    this.m_fs = new FileStream("D:\\" + _deviceId + ".h264", FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite, 8 * 1024);
        //    //}
        //    //m_fs.Write(buffer, 0, buffer.Length);
        //    //m_fs.Flush();

        //    //PsToH264(buffer);
        //}

        /// <summary>
        /// 结束实时视频请求
        /// </summary>
        public void ByeVideoReq()
        {
            // 设备结束推流（MediaStatus 通知）或平台主动清理：不依赖"最后一次请求"字段 _reqSession，
            // 遍历当前设备所有挂起会话逐个发 BYE 释放。原实现只对最后请求发 BYE，
            // 同一设备多路并发（多通道同时点播）时会漏释放其它会话。
            foreach (var kv in _syncRequestContext.ToArray())
            {
                try
                {
                    if (ByeVideoReq(kv.Key))
                    {
                        logger.Info("ByeVideoReq(全部释放): 已释放会话 " + kv.Key + "，DeviceId=" + DeviceId);
                    }
                }
                catch (Exception ex)
                {
                    logger.Warn("ByeVideoReq(全部释放): 会话 " + kv.Key + " 释放失败 " + ex.Message);
                }
            }
        }
        public bool ByeVideoReq(string sessionid)
        {
            try
            {
                if (_syncRequestContext.Keys.Contains(sessionid))
                {
                    SIPRequest reqSession = _syncRequestContext[sessionid];
                    if (reqSession != null)
                    {
                        SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
                        // 与 INVITE 保持一致：多通道 NVR 的会话 Request-URI 是通道编码
                        SIPURI remoteUri = new SIPURI(reqSession.Header.To.ToURI.User, RemoteEndPoint.ToHost(), "");
                        SIPFromHeader from = reqSession.Header.From;
                        SIPToHeader to = reqSession.Header.To;
                        // 优先用该会话自己的 To-Tag，避免并发点播时串到其他对话
                        to.ToTag = _toTags.TryGetValue(sessionid, out string sessionToTag) ? sessionToTag : _toTag;
                        SIPRequest byeReq = _sipTransport.GetRequest(SIPMethodsEnum.BYE, remoteUri);
                        SIPHeader header = new SIPHeader(from, to, reqSession.Header.CSeq + 1, reqSession.Header.CallId)
                        {
                            CSeqMethod = SIPMethodsEnum.BYE,
                            // 缺失 Via 会导致事务创建失败、BYE 发不出去，设备侧会话一直挂着（表现为再次点播被拒）
                            Vias = HasVias(reqSession.Header.Vias) ? reqSession.Header.Vias : byeReq.Header.Vias,
                            UserAgent = GBSIPConstants.SIP_USERAGENT_STRING,
                            Contact = reqSession.Header.Contact
                        };
                        byeReq.Header = header;
                        Stop();
                        // 同无参 BYE：事务方式会对 Via 做校验，缺失时 BYE 直接发不出去，改为直发
                        _sipMsgCoreService.SendRequest(RemoteEndPoint, byeReq);
                        _syncRequestContext.TryRemove(sessionid, out reqSession);
                        _toTags.TryRemove(sessionid, out string _);
                        LiveSessionStore.Remove(sessionid);
                        return true;
                    }
                }

                // 内存会话缓存没有该会话（进程重启过、或会话被提前清理）：
                // 从落盘记录重建 BYE，把设备侧还挂着的会话释放掉。
                // 否则设备并发路数被这些“幽灵会话”占满，新的点播 INVITE 会被拒（408/486）。
                LiveSessionStore.Record rec = LiveSessionStore.GetByCallId(sessionid);
                if (rec == null || string.IsNullOrEmpty(rec.CallId))
                {
                    return false;
                }
                SIPURI recLocal = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
                SIPURI recRemote = new SIPURI(DeviceId, RemoteEndPoint.ToHost(), "");
                SIPFromHeader recFrom = new SIPFromHeader(null, recLocal, rec.FromTag);
                SIPToHeader recTo = new SIPToHeader(null, recRemote, rec.ToTag);
                SIPRequest recBye = _sipTransport.GetRequest(SIPMethodsEnum.BYE, recRemote);
                recBye.Header = new SIPHeader(recFrom, recTo, rec.CSeq + 1, rec.CallId)
                {
                    CSeqMethod = SIPMethodsEnum.BYE,
                    Vias = recBye.Header.Vias,
                    UserAgent = GBSIPConstants.SIP_USERAGENT_STRING
                };
                _sipMsgCoreService.SendRequest(RemoteEndPoint, recBye);
                LiveSessionStore.Remove(sessionid);
                logger.Info("ByeVideoReq: 按落盘记录补发 BYE 释放设备侧会话，DeviceId=" + DeviceId
                            + "，CallId=" + rec.CallId);
                return true;
            }
            catch (Exception ex)
            {
                logger.Error("ByeVideoReq: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 判断 Via 头是否可用。SIPSorcery 创建事务时要求请求带 Via，
        /// 会话表里存下来的 SIP 请求可能已没有 Via，复制过去会让 BYE/ACK 发不出去。
        /// </summary>
        private static bool HasVias(SIPViaSet vias)
        {
            return vias != null && vias.Length > 0;
        }

        /// <summary>把点播对话（Call-ID / CSeq / To-Tag）落盘，供进程重启后补发 BYE</summary>
        private void PersistSession(SIPRequest session, string toTag)
        {
            try
            {
                if (session == null || session.Header == null || string.IsNullOrEmpty(session.Header.CallId))
                {
                    return;
                }

                LiveSessionStore.Upsert(new LiveSessionStore.Record
                {
                    DeviceId = DeviceId,
                    CallId = session.Header.CallId,
                    CSeq = session.Header.CSeq,
                    FromTag = session.Header.From == null ? null : session.Header.From.FromTag,
                    ToTag = toTag,
                    Created = DateTime.Now
                });
            }
            catch (Exception ex)
            {
                logger.Warn("PersistSession: 记录点播会话失败 " + ex.Message);
            }
        }

        /// <summary>
        /// 设备重新注册后调用：对上次进程遗留、还没释放的实时会话补发 BYE。
        /// 没有这一步，设备侧会一直占着并发路数，新点播会被拒绝（常见 400 / 486）。
        /// </summary>
        public void RestorePendingSessions()
        {
            if (RemoteEndPoint == null || string.IsNullOrEmpty(DeviceId))
            {
                return;
            }

            foreach (LiveSessionStore.Record record in LiveSessionStore.GetByDevice(DeviceId))
            {
                // 内存中仍在跟踪的会话说明平台这边会话还活着（页面可能正在看）：
                // 跳过，只清理“内存已无但落盘记录还在”的幽灵会话，避免误伤正常播放。
                if (_syncRequestContext.ContainsKey(record.CallId))
                {
                    continue;
                }
                try
                {
                    SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
                    SIPURI remoteUri = new SIPURI(DeviceId, RemoteEndPoint.ToHost(), "");
                    SIPFromHeader from = new SIPFromHeader(null, localUri, record.FromTag);
                    SIPToHeader to = new SIPToHeader(null, remoteUri, record.ToTag);
                    SIPRequest byeReq = _sipTransport.GetRequest(SIPMethodsEnum.BYE, remoteUri);
                    byeReq.Header = new SIPHeader(from, to, record.CSeq + 1, record.CallId)
                    {
                        CSeqMethod = SIPMethodsEnum.BYE,
                        Vias = byeReq.Header.Vias,
                        UserAgent = GBSIPConstants.SIP_USERAGENT_STRING
                    };

                    _sipMsgCoreService.SendRequest(RemoteEndPoint, byeReq);
                    LiveSessionStore.Remove(record.CallId);
                    logger.Info("重启收尾：补发 BYE 释放设备侧会话，DeviceId=" + DeviceId + "，CallId=" + record.CallId);
                }
                catch (Exception ex)
                {
                    logger.Warn("重启收尾：补发 BYE 失败 " + DeviceId + " / " + record.CallId + "：" + ex.Message);
                }
            }
        }

        /// <summary>
        /// 停止计时器/关闭RTP通道
        /// </summary>
        public void Stop()
        {
            //if (_channel != null)
            //{
            //    _channel.OnFrameReady -= RtpChannel_OnFrameReady;
            //    _channel.Stop();
            //}
            if (m_fs != null)
            {
                m_fs.Close();
                m_fs = null;
            }
        }

        /// <summary>
        /// 设置媒体参数请求(实时)
        /// </summary>
        /// <param name="receiveIp">接收端ip地址</param>
        /// <param name="mediaPort">rtp/rtcp媒体端口(10000/10001)</param>
        /// <returns></returns>
        private string SetMediaReq(string receiveIp, int[] mediaPort)
        {
            return SetMediaReq(receiveIp, mediaPort, 0);
        }

        /// <summary>
        /// 点播 SDP；streamProfile 非 0 时追加码流选择属性：
        /// a=streamprofile（大华等）/ a=streamnumber（海康等），0 为主码流时保持原报文不变。
        /// </summary>
        private string SetMediaReq(string receiveIp, int[] mediaPort, int streamProfile)
        {
            var sdpConn = new SDPConnectionInformation(receiveIp);

            var sdp = new SDP
            {
                Version = 0,
                SessionId = "0",
                Username = _sipMsgCoreService.LocalSIPId,
                SessionName = CommandType.Play.ToString(),
                Connection = sdpConn,
                Timing = "0 0",
                Address = receiveIp
            };

            List<SDPMediaFormat> videoFormats = GetVideoMediaFormats();
            SDPMediaAnnouncement media = new SDPMediaAnnouncement
            {
                Media = SDPMediaTypesEnum.video
            };
            foreach (SDPMediaFormat fmt in videoFormats)
            {
                media.MediaFormats.Add(fmt);
            }
            media.AddExtra("a=recvonly");

            // 码流选择（GB28181 扩展）：不同厂家用的属性名不同，同时下发兼容性最好
            if (streamProfile > 0)
            {
                media.AddExtra("a=streamprofile:" + streamProfile);
                media.AddExtra("a=streamnumber:" + streamProfile);
            }

            if (_sipAccount.StreamProtocol == ProtocolType.Tcp)
            {
                media.Transport = "TCP/RTP/AVP";
                media.AddExtra("a=setup:" + _sipAccount.TcpMode);
                media.AddExtra("a=connection:new");
            }

            //media.AddExtra("y=0123456789");
            //设置ssrc值
            string ssrc = "0" + GetRandomNumber(100000000, 999999999);
            media.AddExtra("y=" + ssrc);
            foreach (SDPMediaFormat fmt in videoFormats)
            {
                media.AddFormatParameterAttribute(fmt.FormatID, fmt.Name);
            }
            media.Port = mediaPort[0];

            sdp.Media.Add(media);

            return sdp.ToString();
        }
        //定义随机数产生函数
        public static int GetRandomNumber(int min, int max)
        {
            int rtn = 0;
            Random r = new Random();
            byte[] buffer = Guid.NewGuid().ToByteArray();
            int iSeed = BitConverter.ToInt32(buffer, 0);
            r = new Random(iSeed);
            rtn = r.Next(min, max + 1);
            return rtn;
        }

        /// <summary>
        /// 按设备有效协议版本生成点播/回放/下载 SDP 的视频格式列表：
        /// 2016 → PS + H264（保持既有行为）；2022 → 追加 H.265（载荷类型 99，封装在 PS 流内）。
        /// 以设备实际解析版本（X-GB-Ver 上报优先）为准，而不是平台配置，符合"能力优先于版本"策略。
        /// </summary>
        private List<SDPMediaFormat> GetVideoMediaFormats()
        {
            var formats = new List<SDPMediaFormat>
            {
                new SDPMediaFormat(SDPMediaFormatsEnum.PS) { IsStandardAttribute = false },
                new SDPMediaFormat(SDPMediaFormatsEnum.H264) { IsStandardAttribute = false }
            };
            string effective = DeviceCommRegistry.EffectiveVersionOf(DeviceId);
            if (effective == GbProtocol.Version2022)
            {
                formats.Add(new SDPMediaFormat(SDPMediaFormatsEnum.H265) { IsStandardAttribute = false });
            }
            return formats;
        }
        /// <summary>
        /// 设置sip主题
        /// </summary>
        /// <returns></returns>
        private string SetSubject(string id)
        {
            return id + ":" + 0 + "," + _sipMsgCoreService.LocalSIPId + ":" + new Random().Next(100, ushort.MaxValue);
        }

        /// <summary>
        /// INVITE 请求 Request-URI / To 的 host：优先用平台 SIP 域（LocalSIPId 前 10 位）。
        /// 隧道/NAT 接入的设备（如经 FastTunnel 转发）其 RemoteEndPoint 是隧道本地端口
        /// （如 127.0.0.1:43869），直接拿它做 URI host 会被海康等设备判为「非本机」而回 400；
        /// SIP 域是设备注册时使用的域，兼容性最好。发送地址仍用 RemoteEndPoint，与 URI host 无关。
        /// </summary>
        private string RemoteSipHost()
        {
            string id = _sipMsgCoreService.LocalSIPId;
            if (!string.IsNullOrEmpty(id) && id.Length >= 10)
            {
                return id.Substring(0, 10);
            }
            return RemoteEndPoint.ToHost();
        }
        #endregion

        #region 录像点播

        public void RecordQueryTotal(int recordTotal)
        {
            _recordTotal = recordTotal;
        }

        /// <summary>
        /// 录像文件查询
        /// </summary>
        /// <param name="startTime">开始时间</param>
        /// <param name="endTime">结束时间</param>
        public int RecordFileQuery(DateTime startTime, DateTime endTime, string type)
        {
            return RecordFileQueryFor(startTime, endTime, type, DeviceId);
        }

        /// <summary>
        /// 录像文件查询（指定查询目标编码）。
        /// 多通道设备（NVR）场景：To URI 仍用本设备编码（DeviceId），报文 XML DeviceID 用
        /// queryDeviceId（通道编码），否则 NVR 因「查自身编码」而返回空录像列表。
        /// 注意：只下发不等待，响应结果经 OnRecordInfoReceived 缓存回传，由接口侧轮询读取。
        /// </summary>
        /// <param name="startTime">开始时间</param>
        /// <param name="endTime">结束时间</param>
        /// <param name="queryDeviceId">查询目标（录像所属通道/设备编码）；为空时用 DeviceId</param>
        public int RecordFileQueryFor(DateTime startTime, DateTime endTime, string type, string queryDeviceId)
        {

            this.Stop();

            string targetId = string.IsNullOrWhiteSpace(queryDeviceId) ? DeviceId : queryDeviceId;
            SIPURI remoteUri = new SIPURI(DeviceId, RemoteEndPoint.ToHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, CallProperties.CreateNewTag());
            SIPToHeader to = new SIPToHeader(null, remoteUri, CallProperties.CreateNewTag());
            SIPRequest recordFileReq = _sipTransport.GetRequest(SIPMethodsEnum.MESSAGE, remoteUri);
            SIPContactHeader contactHeader = new SIPContactHeader(null, localUri);
            recordFileReq.Header.Contact.Clear();
            recordFileReq.Header.Contact.Add(contactHeader);

            recordFileReq.Header.Allow = null;
            recordFileReq.Header.From = from;
            recordFileReq.Header.To = to;
            recordFileReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            recordFileReq.Header.CSeq = CallHelpers.CreateNewCSeq();
            recordFileReq.Header.CallId = CallProperties.CreateNewCallId();
            recordFileReq.Header.ContentType = "application/MANSCDP+xml";

            string bTime = startTime.ToString("yyyy-MM-ddTHH:mm:ss");
            string eTime = endTime.ToString("yyyy-MM-ddTHH:mm:ss");
            RecordQuery record = new RecordQuery()
            {
                DeviceID = targetId,
                SN = new Random().Next(1, 3000),
                CmdType = CommandType.RecordInfo,
                Secrecy = 0,
                StartTime = bTime,
                EndTime = eTime,
                Type = type
            };

            _recordTotal = -1;
            string xmlBody = RecordQuery.Instance.Save<RecordQuery>(record);
            recordFileReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(RemoteEndPoint, recordFileReq);

            return _recordTotal;
        }
        /// <summary>
        /// 录像点播视频请求(回放)
        /// </summary>
        /// <param name="beginTime">开始时间</param>
        /// <param name="endTime">结束时间</param>
        /// <param name="subjectId">回放目标通道编码（多通道 NVR 必须指定；缺省用 DeviceId）。
        /// To URI 仍用 DeviceId（注册的设备编码），Subject 与 SDP u= 用该通道编码，
        /// 否则海康等 NVR 会回 400 Bad Request。</param>
        public void BackVideoReq(DateTime beginTime, DateTime endTime, string subjectId = null)
        {
            _mediaPort = _sipMsgCoreService.SetMediaPort();

            uint startTime = TimeConvert.DateToTimeStamp(beginTime);
            uint stopTime = TimeConvert.DateToTimeStamp(endTime);

            string localIp = _sipMsgCoreService.LocalEP.Address.ToString();
            string fromTag = CallProperties.CreateNewTag();
            int cSeq = CallHelpers.CreateNewCSeq();
            string callId = CallProperties.CreateNewCallId();
            logger.Debug("BackVideoReq: DeviceId=" + DeviceId);
            SIPURI remoteUri = new SIPURI(DeviceId, RemoteSipHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, fromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, null);
            SIPRequest backReq = _sipTransport.GetRequest(SIPMethodsEnum.INVITE, remoteUri);
            SIPContactHeader contactHeader = new SIPContactHeader(null, localUri);
            backReq.Header.Contact.Clear();
            backReq.Header.Contact.Add(contactHeader);

            backReq.Header.Allow = null;
            backReq.Header.From = from;
            backReq.Header.To = to;
            backReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            backReq.Header.CSeq = cSeq;
            backReq.Header.CallId = callId;
            backReq.Header.Subject = SetSubject(subjectId ?? DeviceId);
            backReq.Header.ContentType = "application/sdp";

            backReq.Body = SetMediaReq(localIp, _mediaPort, startTime, stopTime, subjectId);
            _sipMsgCoreService.SendRequest(RemoteEndPoint, backReq);
            _reqSession = backReq;
        }
        public Tuple<int, string> BackVideoReq(ulong beginTime, ulong endTime, int[] mediaPort, string receiveIP, bool needResult = false, string subjectId = null)
        {
            //_mediaPort = _sipMsgCoreService.SetMediaPort();

            ulong startTime = beginTime;
            ulong stopTime = endTime;

            //string localIp = _sipMsgCoreService.LocalEP.Address.ToString();
            string fromTag = CallProperties.CreateNewTag();
            int cSeq = CallHelpers.CreateNewCSeq();
            string callId = CallProperties.CreateNewCallId();

            SIPURI remoteUri = new SIPURI(subjectId ?? DeviceId, RemoteSipHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, fromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, null);
            SIPRequest backReq = _sipTransport.GetRequest(SIPMethodsEnum.INVITE, remoteUri);
            SIPContactHeader contactHeader = new SIPContactHeader(null, localUri);
            backReq.Header.Contact.Clear();
            backReq.Header.Contact.Add(contactHeader);

            backReq.Header.Allow = null;
            backReq.Header.From = from;
            backReq.Header.To = to;
            backReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            backReq.Header.CSeq = cSeq;
            backReq.Header.CallId = callId;
            backReq.Header.Subject = SetSubject(subjectId ?? DeviceId);
            backReq.Header.ContentType = "application/sdp";

            backReq.Body = SetMediaReq(receiveIP, mediaPort, startTime, stopTime, subjectId);
            _sipMsgCoreService.SendRequest(RemoteEndPoint, backReq);
            _reqSession = backReq;

            if (needResult)
            {
                _syncRequestContext.TryAdd(callId, backReq);
                // 发送前注册等待器，避免设备 200 OK 先于注册到达而丢失结果
                _responseWaiters[callId] = new TaskCompletionSource<Tuple<SIPRequest, SIPResponse>>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }
            return Tuple.Create(cSeq, callId);
        }

        /// <summary>
        /// 录像文件下载
        /// </summary>
        /// <param name="beginTime">开始时间</param>
        /// <param name="endTime">结束时间</param>
        public void VideoDownloadReq(DateTime beginTime, DateTime endTime)
        {
            _mediaPort = _sipMsgCoreService.SetMediaPort();

            uint startTime = TimeConvert.DateToTimeStamp(beginTime);
            uint stopTime = TimeConvert.DateToTimeStamp(endTime);


            string localIp = _sipMsgCoreService.LocalEP.Address.ToString();
            string fromTag = CallProperties.CreateNewTag();
            int cSeq = CallHelpers.CreateNewCSeq();
            string callId = CallProperties.CreateNewCallId();

            SIPURI remoteUri = new SIPURI(DeviceId, RemoteSipHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, fromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, null);
            SIPRequest backReq = _sipTransport.GetRequest(SIPMethodsEnum.INVITE, remoteUri);
            SIPContactHeader contactHeader = new SIPContactHeader(null, localUri);
            backReq.Header.Contact.Clear();
            backReq.Header.Contact.Add(contactHeader);

            backReq.Header.Allow = null;
            backReq.Header.From = from;
            backReq.Header.To = to;
            backReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            backReq.Header.CSeq = cSeq;
            backReq.Header.CallId = callId;
            backReq.Header.Subject = SetSubject(DeviceId);
            backReq.Header.ContentType = "application/sdp";


            backReq.Body = SetMediaDownloadReq(localIp, _mediaPort, startTime, stopTime);
            _sipMsgCoreService.SendRequest(RemoteEndPoint, backReq);
            _reqSession = backReq;

            //SIPRequest realReq = VideoDownloadReq(_mediaPort, startTime, stopTime);
            //_msgCore.SendRequest(_remoteEP, realReq);
            //_realTask = new TaskTiming(realReq, _msgCore.Transport);
            //_msgCore.SendRequestTimeout += _realTask.MessageSendRequestTimeout;
            //_realTask.OnCloseRTPChannel += Task_OnCloseRTPChannel;
            //_realTask.Start();
        }
        public Tuple<int, string> VideoDownloadReq(DateTime beginTime, DateTime endTime, int[] mediaPort, string receiveIP, bool needResult = false)
        {
            //_mediaPort = _sipMsgCoreService.SetMediaPort();

            uint startTime = (UInt32)(beginTime - new DateTime(1970, 1, 1, 0, 0, 0, 0)).TotalSeconds;
            uint stopTime = (UInt32)(endTime - new DateTime(1970, 1, 1, 0, 0, 0, 0)).TotalSeconds;


            //string localIp = _sipMsgCoreService.LocalEP.Address.ToString();
            string fromTag = CallProperties.CreateNewTag();
            int cSeq = CallHelpers.CreateNewCSeq();
            string callId = CallProperties.CreateNewCallId();

            SIPURI remoteUri = new SIPURI(DeviceId, RemoteSipHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, fromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, null);
            SIPRequest backReq = _sipTransport.GetRequest(SIPMethodsEnum.INVITE, remoteUri);
            SIPContactHeader contactHeader = new SIPContactHeader(null, localUri);
            backReq.Header.Contact.Clear();
            backReq.Header.Contact.Add(contactHeader);

            backReq.Header.Allow = null;
            backReq.Header.From = from;
            backReq.Header.To = to;
            backReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            backReq.Header.CSeq = cSeq;
            backReq.Header.CallId = callId;
            backReq.Header.Subject = SetSubject(DeviceId);
            backReq.Header.ContentType = "application/sdp";


            backReq.Body = SetMediaDownloadReq(receiveIP, mediaPort, startTime, stopTime);
            _sipMsgCoreService.SendRequest(RemoteEndPoint, backReq);
            _reqSession = backReq;

            if (needResult)
            {
                _syncRequestContext.TryAdd(callId, backReq);
                // 发送前注册等待器，避免设备 200 OK 先于注册到达而丢失结果
                _responseWaiters[callId] = new TaskCompletionSource<Tuple<SIPRequest, SIPResponse>>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }
            return Tuple.Create(cSeq, callId);
        }


        /// <summary>
        /// 设置媒体参数请求(回放)
        /// </summary>
        /// <param name="localIp">本地ip</param>
        /// <param name="mediaPort">rtp/rtcp媒体端口(10000/10001)</param>
        /// <param name="startTime">录像开始时间</param>
        /// <param name="stopTime">录像结束数据</param>
        /// <returns></returns>
        private string SetMediaReq(string localIp, int[] mediaPort, ulong startTime, ulong stopTime, string subjectId = null)
        {
            SIPAccount account = SipStorage.Instance.Accounts.FirstOrDefault();

            // 优先使用调用方传入的媒体接收地址/端口（接口契约中的 ipaddr / port）；
            // 仅在调用方未提供时才回退到平台配置里的流媒体服务器。
            // 原实现无条件使用 account.MediaIP / account.MediaPort，把入参完全忽略，
            // 导致“回放流被固定打到一个地址”，与接口声明不符。
            string mediaIp = !string.IsNullOrWhiteSpace(localIp)
                ? localIp
                : (account != null && account.MediaIP != null ? account.MediaIP.ToString() : null);
            if (string.IsNullOrWhiteSpace(mediaIp))
            {
                throw new InvalidOperationException("回放缺少媒体接收地址：调用未传 ipaddr，且平台配置中也没有 MediaIP");
            }

            int mediaPortValue = (mediaPort != null && mediaPort.Length > 0 && mediaPort[0] > 0)
                ? mediaPort[0]
                : (account != null ? account.MediaPort : 0);
            if (mediaPortValue <= 0)
            {
                throw new InvalidOperationException("回放缺少媒体接收端口：调用未传 port，且平台配置中也没有 MediaPort");
            }

            var sdpConn = new SDPConnectionInformation(mediaIp);

            SDP sdp = new SDP
            {
                Version = 0,
                SessionId = "0",
                Username = _sipMsgCoreService.LocalSIPId,
                SessionName = CommandType.Playback.ToString(),
                Connection = sdpConn,
                Timing = startTime + " " + stopTime,
                Address = mediaIp,
                // u= 必须用回放目标通道编码（多通道 NVR 靠它定位录像通道），
                // 用设备编码会让海康等 NVR 回 400 Bad Request。
                URI = (subjectId ?? DeviceId) + ":" + 0
            };

            List<SDPMediaFormat> videoFormats = GetVideoMediaFormats();
            SDPMediaAnnouncement media = new SDPMediaAnnouncement
            {
                Media = SDPMediaTypesEnum.video
            };

            foreach (SDPMediaFormat fmt in videoFormats)
            {
                media.MediaFormats.Add(fmt);
            }
            media.AddExtra("a=recvonly");
            if (_sipAccount.StreamProtocol == ProtocolType.Tcp)
            {
                media.Transport = "TCP/RTP/AVP";
                media.AddExtra("a=setup:" + _sipAccount.TcpMode);
                media.AddExtra("a=connection:new");
            }
            foreach (SDPMediaFormat fmt in videoFormats)
            {
                media.AddFormatParameterAttribute(fmt.FormatID, fmt.Name);
            }
            // SSRC（y=）与实时点播保持一致：设备按 y= 值发流，流媒体按同一 SSRC 建流
            string ssrc = "0" + GetRandomNumber(100000000, 999999999);
            media.AddExtra("y=" + ssrc);
            media.Port = mediaPortValue;

            sdp.Media.Add(media);

            string sdpText = sdp.ToString();
            // 便于核对回放流的实际接收地址/端口（与入参 ipaddr/port 是否一致）
            logger.Debug("回放 SDP（接收 " + mediaIp + ":" + mediaPortValue + "）: " +
                         sdpText.Replace("\r\n", " | ").Replace("\n", " | "));
            return sdpText;
        }

        /// <summary>
        /// 录像文件下载
        /// </summary>
        /// <param name="localIp">本地ip</param>
        /// <param name="mediaPort">rtp/rtcp媒体端口(10000/10001)</param>
        /// <param name="startTime">录像开始时间</param>
        /// <param name="stopTime">录像结束数据</param>
        /// <returns></returns>
        private string SetMediaDownloadReq(string localIp, int[] mediaPort, uint startTime, uint stopTime)
        {
            SDPConnectionInformation sdpConn = new SDPConnectionInformation(localIp);

            SDP sdp = new SDP
            {
                Version = 0,
                SessionId = "0",
                Username = _sipMsgCoreService.LocalSIPId,
                SessionName = CommandType.Download.ToString(),
                Connection = sdpConn,
                Timing = startTime + " " + stopTime,
                Address = localIp,
                URI = DeviceId + ":" + 3
            };

            List<SDPMediaFormat> videoFormats = GetVideoMediaFormats();
            SDPMediaAnnouncement media = new SDPMediaAnnouncement
            {
                Media = SDPMediaTypesEnum.video
            };

            foreach (SDPMediaFormat fmt in videoFormats)
            {
                media.MediaFormats.Add(fmt);
            }
            media.AddExtra("a=recvonly");
            if (_sipAccount.StreamProtocol == ProtocolType.Tcp)
            {
                media.Transport = "TCP/RTP/AVP";
                media.AddExtra("a=setup:" + _sipAccount.TcpMode);
                media.AddExtra("a=connection:new");
            }

            // SSRC（y=）与实时点播一致：下载流也按 y= 值发流/建流
            string ssrc = "0" + GetRandomNumber(100000000, 999999999);
            media.AddExtra("y=" + ssrc);
            media.AddExtra("a=downloadspeed:" + "2");
            // 鉴权下载尚未启用；启用时再补 a=username/a=password
            // 媒体源描述 f=：v=视频/2=等级/4=时区///a=音频，见 GB/T 28181 附录（下载 SDP 完整性要求）
            media.AddExtra("f=v/2/4///a///");
            foreach (SDPMediaFormat fmt in videoFormats)
            {
                media.AddFormatParameterAttribute(fmt.FormatID, fmt.Name);
            }
            media.Port = mediaPort[0];

            sdp.Media.Add(media);

            return sdp.ToString();
        }

        /// <summary>
        /// 结束录像点播视频请求
        /// </summary>
        /// <returns></returns>
        public void BackVideoStopPlayingControlReq()
        {
            if (_reqSession == null)
            {
                return;
            }
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPURI remoteUri = new SIPURI(DeviceId, RemoteEndPoint.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, _reqSession.Header.From.FromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, _reqSession.Header.To.ToTag);
            SIPRequest byeReq = _sipTransport.GetRequest(SIPMethodsEnum.BYE, remoteUri);
            SIPHeader header = new SIPHeader(from, to, _reqSession.Header.CSeq, _reqSession.Header.CallId)
            {
                CSeqMethod = byeReq.Header.CSeqMethod,
                Vias = byeReq.Header.Vias,
                MaxForwards = byeReq.Header.MaxForwards,
                UserAgent = GBSIPConstants.SIP_USERAGENT_STRING
            };
            byeReq.Header.From = from;
            byeReq.Header = header;
            this.Stop();
            _sipMsgCoreService.SendRequest(RemoteEndPoint, byeReq);
        }
        public bool BackVideoStopPlayingControlReq(string sessionid)
        {
            try
            {
                if (!_syncRequestContext.Keys.Contains(sessionid)) return false;
                SIPRequest reqSession = _syncRequestContext[sessionid];
                if (reqSession == null)
                {
                    return false;
                }
                SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
                SIPURI remoteUri = new SIPURI(DeviceId, RemoteEndPoint.ToHost(), "");
                SIPFromHeader from = new SIPFromHeader(null, localUri, reqSession.Header.From.FromTag);
                SIPToHeader to = new SIPToHeader(null, remoteUri, reqSession.Header.To.ToTag);
                SIPRequest byeReq = _sipTransport.GetRequest(SIPMethodsEnum.BYE, remoteUri);
                SIPHeader header = new SIPHeader(from, to, reqSession.Header.CSeq, reqSession.Header.CallId)
                {
                    CSeqMethod = byeReq.Header.CSeqMethod,
                    Vias = byeReq.Header.Vias,
                    MaxForwards = byeReq.Header.MaxForwards,
                    UserAgent = GBSIPConstants.SIP_USERAGENT_STRING
                };
                byeReq.Header.From = from;
                byeReq.Header = header;
                this.Stop();
                _sipMsgCoreService.SendRequest(RemoteEndPoint, byeReq);
                _syncRequestContext.TryRemove(sessionid, out reqSession);
                _toTags.TryRemove(sessionid, out string _);
                LiveSessionStore.Remove(sessionid);
                return true;
            }
            catch (Exception ex)
            {
                logger.Error("BackVideoStopPlayingControlReq: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 控制录像点播播放速度
        /// </summary>
        /// <param name="range"></param>
        /// <returns></returns>
        public bool BackVideoPlaySpeedControlReq(string range)
        {
            _mediaPort = _sipMsgCoreService.SetMediaPort();

            string localIp = _sipMsgCoreService.LocalEP.Address.ToString();
            string fromTag = CallProperties.CreateNewTag();
            int cSeq = CallHelpers.CreateNewCSeq();
            string callId = CallProperties.CreateNewCallId();

            SIPRequest realReq = BackVideoPlaySpeedControlReq(localIp, _mediaPort, range, fromTag, cSeq, callId);
            _sipMsgCoreService.SendRequest(RemoteEndPoint, realReq);
            return true;
        }
        public bool BackVideoPlaySpeedControlReq(string sessionid, float scale)
        {
            try
            {
                //_mediaPort = _sipMsgCoreService.SetMediaPort();
                //uint time = TimeConvert.DateToTimeStamp(range);
                //string localIp = _sipMsgCoreService.LocalEP.Address.ToString();
                string fromTag = CallProperties.CreateNewTag();
                int cSeq = CallHelpers.CreateNewCSeq();
                string callId = CallProperties.CreateNewCallId();
                SIPRequest realReq = BackVideoPlaySpeedControlReq(sessionid, scale, fromTag, cSeq, callId);
                _sipMsgCoreService.SendRequest(RemoteEndPoint, realReq);
                return true;
            }
            catch (Exception ex)
            {
                logger.Error("BackVideoPlaySpeedControlReq: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 控制录像点播播放速度
        /// </summary>
        /// <param name="localIp">本地ip</param>
        /// <param name="mediaPort">端口号</param>
        /// <param name="scale">播放速率</param>
        /// <param name="Time">时间范围</param>
        /// <param name="fromTag">from tag</param>
        /// <param name="cSeq">序号</param>
        /// <param name="callId">呼叫编号</param>
        /// <returns></returns>

        private SIPRequest BackVideoPlaySpeedControlReq(string localIp, int[] mediaPort, string scale, string fromTag, int cSeq, string callId)
        {
            SIPURI remoteUri = new SIPURI(DeviceId, RemoteEndPoint.ToHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, _reqSession.Header.From.FromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, _reqSession.Header.To.ToTag);
            SIPRequest backReq = _sipTransport.GetRequest(SIPMethodsEnum.INFO, remoteUri);
            SIPContactHeader contactHeader = new SIPContactHeader(null, localUri);
            backReq.Header.Contact.Clear();
            backReq.Header.Contact.Add(contactHeader);

            backReq.Header.Allow = null;
            backReq.Header.From = from;
            backReq.Header.To = to;
            backReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            backReq.Header.CSeq = _reqSession.Header.CSeq + 1;
            backReq.Header.CallId = _reqSession.Header.CallId;
            backReq.Header.Subject = SetSubject(DeviceId);
            backReq.Header.ContentType = "Application/MANSRTSP";

            backReq.Body = SetMediaControlReq(localIp, mediaPort, scale, cSeq);
            _reqSession = backReq;
            return backReq;
        }
        private SIPRequest BackVideoPlaySpeedControlReq(string sessionid, float scale, string fromTag, int cSeq, string callId)
        {
            if (!_syncRequestContext.Keys.Contains(sessionid)) return null;
            SIPRequest reqSession = _syncRequestContext[sessionid];
            if (reqSession == null)
            {
                return null;
            }
            SIPURI remoteUri = new SIPURI(DeviceId, RemoteEndPoint.ToHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, reqSession.Header.From.FromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, reqSession.Header.To.ToTag);
            SIPRequest backReq = _sipTransport.GetRequest(SIPMethodsEnum.INFO, remoteUri);
            SIPContactHeader contactHeader = new SIPContactHeader(null, localUri);
            backReq.Header.Contact.Clear();
            backReq.Header.Contact.Add(contactHeader);
            backReq.Header.Allow = null;
            backReq.Header.From = from;
            backReq.Header.To = to;
            backReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            backReq.Header.CSeq = cSeq;
            backReq.Header.CallId = callId;
            backReq.Header.Subject = SetSubject(DeviceId);
            backReq.Header.ContentType = "Application/MANSRTSP";
            backReq.Body = SetMediaSpeedReq(scale, cSeq);
            _reqSession = backReq;
            return backReq;
        }
        /// <summary>
        /// 设置媒体参数请求(快放/慢放)
        /// </summary>
        /// <param name="localIp">本地ip</param>
        /// <param name="mediaPort">rtp/rtcp媒体端口(10000/10001)</param>
        /// <param name="scale">播放速率(0.25,0.5,1,2,4)</param>
        /// <returns></returns>
        private string SetMediaControlReq(string localIp, int[] mediaPort, string scale, int cseq)
        {
            string str =
                "PLAY MANSRTSP/1.0\r\n" +
                "CSeq: 3\r\n" +
                "Scale: " + scale + "\r\n";
            return str;
        }
        private string SetMediaSpeedReq(float scale, int cseq)
        {
            string str =
                "PLAY MANSRTSP/1.0\r\n" +
                "CSeq: " + cseq + "\r\n" +
                "Scale: " + scale + "\r\n";
            return str;
        }

        /// <summary>
        /// 设置媒体参数请求(回放 播放速率)
        /// </summary>
        /// <param name="localIp">本地ip</param>
        /// <param name="mediaPort">rtp/rtcp媒体端口(10000/10001)</param>
        /// <param name="scale">播放速率</param>
        /// <param name="Time">时间范围</param>
        /// <returns></returns>
        private string SetMediaReq(string localIp, int[] mediaPort, int Time, string scale = "1")
        {

            //uint time = TimeConvert.DateToTimeStamp(default(DateTime));
            string str = string.Empty;
            str += "PLAY MANSRTSP/1.0" + "\r\n";
            str += "CSeq: 2" + "\r\n";
            str += "Scale: " + scale + "\r\n";
            //if (Time == 0 || time == Time)
            //{
            //    str += "Range: npt=now-" + "\r\n";
            //}
            //else
            //{
            str += "Range: npt=" + Time + "- " + "\r\n";
            //}
            return str;
        }
        /// <summary>
        /// 恢复录像播放
        /// </summary>
        public void BackVideoContinuePlayingControlReq()
        {
            if (_mediaPort == null)
            {
                _mediaPort = _sipMsgCoreService.SetMediaPort();
            }

            string localIp = _sipMsgCoreService.LocalEP.Address.ToString();
            string fromTag = CallProperties.CreateNewTag();
            int cSeq = CallHelpers.CreateNewCSeq();
            string callId = CallProperties.CreateNewCallId();
            //this.Stop();
            SIPRequest realReq = BackVideoContinuePlayingControlReq(localIp, _mediaPort, fromTag, cSeq, callId);
            _sipMsgCoreService.SendRequest(RemoteEndPoint, realReq);
        }
        public bool BackVideoContinuePlayingControlReq(string sessionid)
        {
            try
            {
                //if (_mediaPort == null)
                //{
                //    _mediaPort = _sipMsgCoreService.SetMediaPort();
                //}
                string localIp = _sipMsgCoreService.LocalEP.Address.ToString();
                string fromTag = CallProperties.CreateNewTag();
                int cSeq = CallHelpers.CreateNewCSeq();
                string callId = CallProperties.CreateNewCallId();
                //this.Stop();
                SIPRequest realReq = BackVideoContinuePlayingControlReq(sessionid, fromTag, cSeq, callId);
                _sipMsgCoreService.SendRequest(RemoteEndPoint, realReq);
                return false;
            }
            catch (Exception ex)
            {
                logger.Error("BackVideoContinuePlayingControlReq: " + ex.Message);
                return true;
            }
        }
        /// <summary>
        /// 恢复录像播放
        /// </summary>
        /// <param name="localIp">本地ip</param>
        /// <param name="mediaPort">端口号</param>
        /// <param name="fromTag">from tag</param>
        /// <param name="cSeq">序号</param>
        /// <param name="callId">呼叫编号</param>
        /// <returns></returns>
        public SIPRequest BackVideoContinuePlayingControlReq(string localIp, int[] mediaPort, string fromTag, int cSeq, string callId)
        {
            SIPURI remoteUri = new SIPURI(DeviceId, RemoteEndPoint.ToHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, _reqSession.Header.From.FromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, _reqSession.Header.To.ToTag);
            SIPRequest backReq = _sipTransport.GetRequest(SIPMethodsEnum.INFO, remoteUri);
            SIPContactHeader contactHeader = new SIPContactHeader(null, localUri);
            backReq.Header.Contact.Clear();
            backReq.Header.Contact.Add(contactHeader);

            backReq.Header.Allow = null;
            backReq.Header.From = from;
            backReq.Header.To = to;
            backReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            backReq.Header.CSeq = _reqSession.Header.CSeq + 1;
            backReq.Header.CallId = _reqSession.Header.CallId;
            //backReq.Header.Subject = SetSubject();
            backReq.Header.ContentType = "Application/MANSRTSP";

            backReq.Body = SetMediaResumeReq(cSeq);
            _reqSession = backReq;
            return backReq;
        }
        public SIPRequest BackVideoContinuePlayingControlReq(string sessionid, string fromTag, int cSeq, string callId)
        {
            if (!_syncRequestContext.Keys.Contains(sessionid)) return null;
            SIPRequest reqSession = _syncRequestContext[sessionid];
            if (reqSession == null)
            {
                return null;
            }
            SIPURI remoteUri = new SIPURI(DeviceId, RemoteEndPoint.ToHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, reqSession.Header.From.FromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, reqSession.Header.To.ToTag);
            SIPRequest backReq = _sipTransport.GetRequest(SIPMethodsEnum.INFO, remoteUri);
            SIPContactHeader contactHeader = new SIPContactHeader(null, localUri);
            backReq.Header.Contact.Clear();
            backReq.Header.Contact.Add(contactHeader);
            backReq.Header.Allow = null;
            backReq.Header.From = from;
            backReq.Header.To = to;
            backReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            backReq.Header.CSeq = reqSession.Header.CSeq + 1;
            backReq.Header.CallId = reqSession.Header.CallId;
            //backReq.Header.Subject = SetSubject();
            backReq.Header.ContentType = "Application/MANSRTSP";
            backReq.Body = SetMediaResumeReq(cSeq);
            _reqSession = backReq;
            return backReq;
        }
        /// <summary>
        /// 设置录像恢复播放包体信息
        /// </summary>
        /// <returns></returns>
        private string SetMediaResumeReq(int cseq)
        {
            string str =
                "PLAY MANSRTSP/1.0\r\n" +
                "CSeq: 2\r\n" +
                //"Scale: 1.0\r\n"+
                "Range: npt=now-\r\n";
            return str;
        }
        /// <summary>
        /// 暂停录像播放
        /// </summary>
        public void BackVideoPauseControlReq()
        {
            if (_mediaPort == null)
            {
                _mediaPort = _sipMsgCoreService.SetMediaPort();

            }

            string localIp = _sipMsgCoreService.LocalEP.Address.ToString();
            string fromTag = CallProperties.CreateNewTag();
            int cSeq = CallHelpers.CreateNewCSeq();
            string callId = CallProperties.CreateNewCallId();
            SIPRequest realReq = BackVideoPauseControlReq(localIp, _mediaPort, fromTag, cSeq, callId);
            _sipMsgCoreService.SendRequest(RemoteEndPoint, realReq);
        }
        public bool BackVideoPauseControlReq(string sessionid)
        {
            try
            {
                //if (_mediaPort == null)
                //{
                //    _mediaPort = _sipMsgCoreService.SetMediaPort();
                //}
                //string localIp = _sipMsgCoreService.LocalEP.Address.ToString();
                string fromTag = CallProperties.CreateNewTag();
                int cSeq = CallHelpers.CreateNewCSeq();
                string callId = CallProperties.CreateNewCallId();
                SIPRequest realReq = BackVideoPauseControlReq(sessionid, fromTag, cSeq, callId);
                _sipMsgCoreService.SendRequest(RemoteEndPoint, realReq);
                return true;
            }
            catch (Exception ex)
            {
                logger.Error("BackVideoPauseControlReq: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 暂停录像播放
        /// </summary>
        /// <param name="localIp">本地ip</param>
        /// <param name="mediaPort">端口号</param>
        /// <param name="fromTag">from tag</param>
        /// <param name="cSeq">序号</param>
        /// <param name="callId">呼叫编号</param>
        /// <returns></returns>
        public SIPRequest BackVideoPauseControlReq(string localIp, int[] mediaPort, string fromTag, int cSeq, string callId)
        {
            SIPURI remoteUri = new SIPURI(DeviceId, RemoteEndPoint.ToHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, _reqSession.Header.From.FromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, _reqSession.Header.To.ToTag);
            SIPRequest backReq = _sipTransport.GetRequest(SIPMethodsEnum.INFO, remoteUri);
            SIPContactHeader contactHeader = new SIPContactHeader(null, localUri);
            backReq.Header.Contact.Clear();
            backReq.Header.Contact.Add(contactHeader);

            backReq.Header.Allow = null;
            backReq.Header.From = from;
            backReq.Header.To = to;
            backReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            //backReq.Header.Vias = _reqSession.Header.Vias;
            backReq.Header.CSeq = _reqSession.Header.CSeq + 1;
            backReq.Header.CallId = _reqSession.Header.CallId;
            //backReq.Header.Subject = SetSubject();
            backReq.Header.ContentType = "Application/MANSRTSP";

            backReq.Body = SetMediaPauseReq(_reqSession.Header.CSeq);
            _reqSession = backReq;
            return backReq;
        }
        public SIPRequest BackVideoPauseControlReq(string sessionid, string fromTag, int cSeq, string callId)
        {
            if (!_syncRequestContext.Keys.Contains(sessionid)) return null;
            SIPRequest reqSession = _syncRequestContext[sessionid];
            if (reqSession == null)
            {
                return null;
            }
            SIPURI remoteUri = new SIPURI(DeviceId, RemoteEndPoint.ToHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, reqSession.Header.From.FromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, reqSession.Header.To.ToTag);
            SIPRequest backReq = _sipTransport.GetRequest(SIPMethodsEnum.INFO, remoteUri);
            SIPContactHeader contactHeader = new SIPContactHeader(null, localUri);
            backReq.Header.Contact.Clear();
            backReq.Header.Contact.Add(contactHeader);
            backReq.Header.Allow = null;
            backReq.Header.From = from;
            backReq.Header.To = to;
            backReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            //backReq.Header.Vias = _reqSession.Header.Vias;
            backReq.Header.CSeq = _reqSession.Header.CSeq + 1;
            backReq.Header.CallId = _reqSession.Header.CallId;
            //backReq.Header.Subject = SetSubject();
            backReq.Header.ContentType = "Application/MANSRTSP";
            backReq.Body = SetMediaPauseReq(reqSession.Header.CSeq);
            _reqSession = backReq;
            return backReq;
        }

        /// <summary>
        /// 设置录像暂停包体信息
        /// </summary>
        /// <returns></returns>
        private string SetMediaPauseReq(int cseq)
        {
            string str =
                "PAUSE MANSRTSP/1.0\r\n" +
                "CSeq: 1\r\n" +
                //"Scale: 1.0\r\n"+
                "PauseTime: now\r\n";
            return str;
        }

        /// <summary>
        /// 停止/开启录像(录像控制手动录像)
        /// </summary>
        /// <param name="isRecord">true: 开始录像  false：停止录像</param>
        public void DeviceControlRecord(bool isRecord)
        {
            SIPRequest recordControlReq = QueryItems(RemoteEndPoint, DeviceId);
            Control catalog = new Control()
            {
                CommandType = CommandType.DeviceControl,
                DeviceID = DeviceId,
                SN = new Random().Next(1, ushort.MaxValue),
                RecordCmd = isRecord ? "Record" : "StopRecord"
            };
            string xmlBody = Control.Instance.Save<Control>(catalog);
            recordControlReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(RemoteEndPoint, recordControlReq);
        }
        #endregion

        /// <summary>
        /// 控制录像随机拖拽
        /// </summary>
        /// <param name="range">时间范围</param>
        public bool BackVideoPlayPositionControlReq(int range)
        {
            _mediaPort = _sipMsgCoreService.SetMediaPort();
            //uint time = TimeConvert.DateToTimeStamp(range);
            string localIp = _sipMsgCoreService.LocalEP.Address.ToString();
            string fromTag = CallProperties.CreateNewTag();
            int cSeq = CallHelpers.CreateNewCSeq();
            string callId = CallProperties.CreateNewCallId();

            SIPRequest realReq = BackVideoPlayPositionControlReq(localIp, _mediaPort, range, fromTag, cSeq, callId);
            _sipMsgCoreService.SendRequest(RemoteEndPoint, realReq);
            return true;
        }
        public bool BackVideoPlayPositionControlReq(string sessionid, long time)
        {
            try
            {
                //_mediaPort = _sipMsgCoreService.SetMediaPort();
                //uint time = TimeConvert.DateToTimeStamp(range);
                string localIp = _sipMsgCoreService.LocalEP.Address.ToString();
                string fromTag = CallProperties.CreateNewTag();
                int cSeq = CallHelpers.CreateNewCSeq();
                string callId = CallProperties.CreateNewCallId();

                SIPRequest realReq = BackVideoPlayPositionControlReq(sessionid, time, fromTag, cSeq, callId);
                _sipMsgCoreService.SendRequest(RemoteEndPoint, realReq);
                return true;
            }
            catch (Exception ex)
            {
                logger.Error("BackVideoPlayPositionControlReq: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 控制录像随机拖拽
        /// </summary>
        /// <param name="localIp">本地ip</param>
        /// <param name="mediaPort">端口号</param>
        /// <param name="scale">播放速率</param>
        /// <param name="Time">时间范围</param>
        /// <param name="fromTag">from tag</param>
        /// <param name="cSeq">序号</param>
        /// <param name="callId">呼叫编号</param>
        /// <returns></returns>
        private SIPRequest BackVideoPlayPositionControlReq(string localIp, int[] mediaPort, int Time, string fromTag, int cSeq, string callId)
        {
            SIPURI remoteUri = new SIPURI(DeviceId, RemoteEndPoint.ToHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, _reqSession.Header.From.FromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, _reqSession.Header.To.ToTag);
            SIPRequest backReq = _sipTransport.GetRequest(SIPMethodsEnum.INFO, remoteUri);
            SIPContactHeader contactHeader = new SIPContactHeader(null, localUri);
            backReq.Header.Contact.Clear();
            backReq.Header.Contact.Add(contactHeader);

            backReq.Header.Allow = null;
            backReq.Header.From = from;
            backReq.Header.To = to;
            backReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            backReq.Header.CSeq = _reqSession.Header.CSeq + 1;
            backReq.Header.CallId = _reqSession.Header.CallId;
            backReq.Header.Subject = SetSubject(DeviceId);
            backReq.Header.ContentType = SIPHeader.ContentTypes.Application_MANSRTSP;

            backReq.Body = SetMediaReq(localIp, mediaPort, Time, cSeq);
            _reqSession = backReq;
            return backReq;
        }
        private SIPRequest BackVideoPlayPositionControlReq(string sessionid, long time, string fromTag, int cSeq, string callId)
        {
            if (!_syncRequestContext.Keys.Contains(sessionid)) return null;
            SIPRequest reqSession = _syncRequestContext[sessionid];
            if (reqSession == null)
            {
                return null;
            }
            SIPURI remoteUri = new SIPURI(DeviceId, RemoteEndPoint.ToHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, reqSession.Header.From.FromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, reqSession.Header.To.ToTag);
            SIPRequest backReq = _sipTransport.GetRequest(SIPMethodsEnum.INFO, remoteUri);
            SIPContactHeader contactHeader = new SIPContactHeader(null, localUri);
            backReq.Header.Contact.Clear();
            backReq.Header.Contact.Add(contactHeader);
            backReq.Header.Allow = null;
            backReq.Header.From = from;
            backReq.Header.To = to;
            backReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            backReq.Header.CSeq = reqSession.Header.CSeq + 1;
            backReq.Header.CallId = reqSession.Header.CallId;
            backReq.Header.Subject = SetSubject(DeviceId);
            backReq.Header.ContentType = SIPHeader.ContentTypes.Application_MANSRTSP;
            backReq.Body = SetMediaPositionReq(time, cSeq);
            _reqSession = backReq;
            return backReq;
        }

        /// <summary>
        /// 控制录像随机拖拽
        /// </summary>
        /// <param name="localIp">本地ip</param>
        /// <param name="mediaPort">rtp/rtcp媒体端口(10000/10001)</param>
        /// <param name="Time">时间点(0到终点时间)</param>
        /// <returns></returns>
        private string SetMediaReq(string localIp, int[] mediaPort, int Time, int cseq)
        {
            string str =
                "PLAY MANSRTSP/1.0\r\n" +
                "CSeq: " + cseq + "\r\n" +
                "Range: npt=" + Time + "-\r\n";
            return str;
        }
        private string SetMediaPositionReq(long time, int cseq)
        {
            string str =
                "PLAY MANSRTSP/1.0\r\n" +
                "CSeq: " + cseq + "\r\n" +
                "Range: npt=" + time + "-\r\n";
            return str;
        }

        #region PTZ云台控制

        /// <summary>
        /// PTZ云台控制
        /// </summary>
        /// <param name="ucommand">控制命令</param>
        /// <param name="dwSpeed">速度</param>
        /// <param name="targetDeviceId">报文目标编码（通道编码）；为空时用节点自身 DeviceId</param>
        public void PtzContrl(PTZCommand ucommand, int dwSpeed, string targetDeviceId = null)
        {
            string fromTag = CallProperties.CreateNewTag();
            string toTag = CallProperties.CreateNewTag();
            int cSeq = CallHelpers.CreateNewCSeq();
            string callId = CallProperties.CreateNewCallId();
            logger.Debug("PtzContrl() start to PTZRequest.");
            SIPRequest ptzReq = PTZRequest(fromTag, toTag, cSeq, callId);
            string cmdStr = GetPtzCmd(ucommand, dwSpeed);

            PTZControl ptz = new PTZControl()
            {
                CommandType = CommandType.DeviceControl,
                DeviceID = string.IsNullOrEmpty(targetDeviceId) ? DeviceId : targetDeviceId,
                SN = 11,//new Random().Next(9999),
                PTZCmd = cmdStr
            };
            string xmlBody = PTZControl.Instance.Save<PTZControl>(ptz);
            ptzReq.Body = xmlBody;
            //logger.Debug("PtzContrl() start to SendRequest...");
            _sipMsgCoreService.SendRequest(RemoteEndPoint, ptzReq);

        }

        /// <summary>
        /// PTZ云台控制请求
        /// </summary>
        /// <returns></returns>
        private SIPRequest PTZRequest(string fromTag, string toTag, int cSeq, string callId)
        {
            SIPURI remoteUri = new SIPURI(DeviceId, RemoteEndPoint.ToHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, fromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, toTag);
            SIPRequest ptzReq = _sipTransport.GetRequest(SIPMethodsEnum.MESSAGE, remoteUri);
            //logger.Debug("PtzContrl() .PTZRequest() .GetRequest() ended.");
            ptzReq.Header.From = from;
            ptzReq.Header.Contact = null;
            ptzReq.Header.Allow = null;
            ptzReq.Header.To = to;
            ptzReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            ptzReq.Header.CSeq = cSeq;
            ptzReq.Header.CallId = callId;
            ptzReq.Header.ContentType = "application/MANSCDP+xml";
            return ptzReq;
        }


        /// <summary>
        /// 拼接ptz控制指令
        /// </summary>
        /// <param name="ucommand">控制命令</param>
        /// <param name="dwSpeed">速度</param>
        /// <returns></returns>
        private string GetPtzCmd(PTZCommand ucommand, int dwSpeed)
        {//10进制
            List<int> cmdList = new List<int>(8)
            {
                0xA5,
                0x0F,
                0x01
            };
            switch (ucommand)
            {
                case PTZCommand.Stop:
                    cmdList.Add(00);
                    cmdList.Add(00);
                    cmdList.Add(00);
                    cmdList.Add(00);
                    break;
                case PTZCommand.Up:
                    cmdList.Add(0x08);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(00);
                    break;
                case PTZCommand.Down:
                    cmdList.Add(0x04);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(00);
                    break;
                case PTZCommand.Left:
                    cmdList.Add(0x02);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(00);
                    break;
                case PTZCommand.Right:
                    cmdList.Add(0x01);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(00);
                    break;
                case PTZCommand.UpRight:
                    cmdList.Add(0x09);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(00);
                    break;
                case PTZCommand.DownRight:
                    cmdList.Add(0x05);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(00);
                    break;
                case PTZCommand.UpLeft:
                    cmdList.Add(0x0A);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(00);
                    break;
                case PTZCommand.DownLeft:
                    cmdList.Add(0x06);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(00);
                    break;
                case PTZCommand.Zoom1://镜头放大
                    cmdList.Add(0x10);
                    cmdList.Add(00);
                    cmdList.Add(00);
                    cmdList.Add(dwSpeed << 4);
                    break;
                case PTZCommand.Zoom2://镜头缩小
                    cmdList.Add(0x20);
                    cmdList.Add(00);
                    cmdList.Add(00);
                    cmdList.Add(dwSpeed << 4);
                    break;
                case PTZCommand.Focus1://聚焦+
                    cmdList.Add(0x42);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(00);
                    cmdList.Add(00);
                    break;
                case PTZCommand.Focus2://聚焦—
                    cmdList.Add(0x41);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(00);
                    cmdList.Add(00);
                    break;
                case PTZCommand.Iris1: //光圈open
                    cmdList.Add(0x44);
                    cmdList.Add(00);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(00);
                    break;
                case PTZCommand.Iris2: //光圈close
                    cmdList.Add(0x48);
                    cmdList.Add(00);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(00);
                    break;
                case PTZCommand.SetPreset: //设置预置位
                    cmdList.Add(0x81);
                    cmdList.Add(00);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(00);
                    break;
                case PTZCommand.GetPreset:  //调用预置位
                    cmdList.Add(0x82);
                    cmdList.Add(00);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(00);
                    break;
                case PTZCommand.RemovePreset:   //删除预置位
                    cmdList.Add(0x83);
                    cmdList.Add(00);
                    cmdList.Add(dwSpeed);
                    cmdList.Add(00);
                    break;
                default:
                    break;
            }

            int checkBit = 0;
            foreach (int cmdItem in cmdList)
            {
                checkBit += cmdItem;
            }
            checkBit = checkBit % 256;
            cmdList.Add(checkBit);

            string cmdStr = string.Empty;
            foreach (var cmdItemStr in cmdList)
            {
                cmdStr += cmdItemStr.ToString("X").PadLeft(2, '0'); //10进制转换为16进制
            }
            return cmdStr;
        }
        #endregion

        #region 拉框放大/缩小
        public void DragZoomContrl(DragZoomSet zoom, bool isIn, string targetDeviceId = null)
        {
            string fromTag = CallProperties.CreateNewTag();
            string toTag = CallProperties.CreateNewTag();
            int cSeq = CallHelpers.CreateNewCSeq();
            string callId = CallProperties.CreateNewCallId();
            string targetId = string.IsNullOrEmpty(targetDeviceId) ? DeviceId : targetDeviceId;
            SIPRequest catalogReq = ZoomRequest(fromTag, toTag, cSeq, callId, targetId);

            DragZoom ptz = new DragZoom()
            {
                CommandType = CommandType.DeviceControl,
                DeviceID = targetId,
                SN = new Random().Next(9999)
            };
            if (isIn)
            {
                DragZoomSet DragZoomIn = new DragZoomSet()
                {
                    Width = 720,
                    Length = 1280,
                    MidPointX = 614,
                    MidPointY = 333,
                    LengthX = 841,
                    LengthY = 366
                };
                ptz.DragZoomIn = DragZoomIn;
            }
            else
            {
                DragZoomSet DragZoomOut = new DragZoomSet()
                {
                    Width = 720,
                    Length = 1280,
                    MidPointX = 731,
                    MidPointY = 426,
                    LengthX = 471,
                    LengthY = 323
                };
                ptz.DragZoomOut = DragZoomOut;
            }
            string xmlBody = DragZoom.Instance.Save<DragZoom>(ptz);
            catalogReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(RemoteEndPoint, catalogReq);

        }

        private SIPRequest ZoomRequest(string fromTag, string toTag, int cSeq, string callId, string targetDeviceId)
        {
            SIPURI remoteUri = new SIPURI(targetDeviceId, RemoteEndPoint.ToHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, fromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, toTag);
            SIPRequest catalogReq = _sipTransport.GetRequest(SIPMethodsEnum.MESSAGE, remoteUri);
            catalogReq.Header.From = from;
            catalogReq.Header.Contact = null;
            catalogReq.Header.Allow = null;
            catalogReq.Header.To = to;
            catalogReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            catalogReq.Header.CSeq = cSeq;
            catalogReq.Header.CallId = callId;
            catalogReq.Header.ContentType = "application/MANSCDP+xml";
            return catalogReq;
        }
        #endregion

        #region 看守位控制
        /// <summary>
        /// 看守位设置 ture：开启 false：关闭
        /// </summary>
        public void HomePositionControl(bool isEnabled, string targetDeviceId = null)
        {
            string fromTag = CallProperties.CreateNewTag();
            int cSeq = CallHelpers.CreateNewCSeq();
            string callId = CallProperties.CreateNewCallId();
            string targetId = string.IsNullOrEmpty(targetDeviceId) ? DeviceId : targetDeviceId;

            SIPURI remoteUri = new SIPURI(targetId, RemoteEndPoint.ToHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, fromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, null);
            SIPRequest presetReq = _sipTransport.GetRequest(SIPMethodsEnum.MESSAGE, remoteUri);
            presetReq.Header.From = from;
            //presetReq.Header.Contact = null;
            presetReq.Header.Allow = null;
            presetReq.Header.To = to;
            presetReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            presetReq.Header.CSeq = cSeq;
            presetReq.Header.CallId = callId;
            presetReq.Header.ContentType = "Application/MANSCDP+xml";
            HomePositionCmd cmd = new HomePositionCmd()
            {
                CommandType = CommandType.DeviceControl,
                DeviceID = targetId,
                SN = new Random().Next(9999),
                HomePosition = new HomePositionSet()
                {
                    Enabled = isEnabled ? 1 : 0,
                    ResetTime = 10,
                    PresetIndex = 24
                }
            };
            string xmlBody = HomePositionCmd.Instance.Save<HomePositionCmd>(cmd);
            presetReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(RemoteEndPoint, presetReq);
        }
        #endregion

        #region 其他功能

        /// <summary>
        /// 设备预置位查询
        /// </summary>
        public void DevicePresetQuery(string targetDeviceId = null)
        {
            string targetId = string.IsNullOrEmpty(targetDeviceId) ? DeviceId : targetDeviceId;
            SIPRequest presetQuery = QueryItems(RemoteEndPoint, targetId);
            PresetQuery preset = new PresetQuery()
            {
                CmdType = CommandType.PresetQuery,
                DeviceID = targetId,
                SN = new Random().Next(1, ushort.MaxValue)
            };
            string xmlBody = PresetQuery.Instance.Save<PresetQuery>(preset);
            presetQuery.Body = xmlBody;
            _sipMsgCoreService.SendRequest(RemoteEndPoint, presetQuery);
        }

        /// <summary>
        /// 系统设备配置查询
        /// 查询配置参数类型，可查询的配置类型包括：
        /// 1，基本参数配置：BasicParam,
        /// 2，视频参数范围：VideoParamOpt
        /// 3，SVAC编码配置：SVACEncodeConfig
        /// 4，SVAC解码配置：SVACDecodeConfig
        /// 可同时查询多个配置类型，各类型以“/”分割
        /// 可返回与查询SN值相同的多个响应，每个响应对应一个配置类型
        /// <param name="configType">配置类型参数</param>
        /// </summary>
        public void DeviceConfigQuery(string configType)
        {
            SIPRequest stateReq = QueryItems(RemoteEndPoint, DeviceId);
            DeviceConfigType config = new DeviceConfigType()
            {
                CommandType = CommandType.ConfigDownload,
                DeviceID = DeviceId,
                SN = new Random().Next(1, ushort.MaxValue),
                ConfigType = configType
            };
            string xmlBody = DeviceConfigType.Instance.Save<DeviceConfigType>(config);
            stateReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(RemoteEndPoint, stateReq);
        }
        /// <summary>
        /// 状态查询
        /// </summary>
        /// <param name="deviceId">目的设备编码</param>
        public void DeviceStateQuery()
        {
            SIPRequest stateReq = QueryItems(RemoteEndPoint, DeviceId);
            CatalogQuery catalog = new CatalogQuery()
            {
                CommandType = CommandType.DeviceStatus,
                DeviceID = DeviceId,
                SN = new Random().Next(1, ushort.MaxValue)
            };
            string xmlBody = CatalogQuery.Instance.Save<CatalogQuery>(catalog);
            stateReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(RemoteEndPoint, stateReq);
        }

        /// <summary>
        /// 设备信息查询
        /// </summary>
        /// <param name="deviceId">目的设备编码</param>
        public void DeviceInfoQuery()
        {
            SIPRequest infoReq = QueryItems(RemoteEndPoint, DeviceId);
            CatalogQuery catalog = new CatalogQuery()
            {
                CommandType = CommandType.DeviceInfo,
                DeviceID = DeviceId,
                SN = new Random().Next(1, ushort.MaxValue)
            };
            string xmlBody = CatalogQuery.Instance.Save<CatalogQuery>(catalog);
            infoReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(RemoteEndPoint, infoReq);
        }

        /// <summary>
        /// 设备重启
        /// </summary>
        /// <param name="deviceId">目的设备编码</param>
        public void DeviceReboot()
        {
            SIPRequest rebootReq = QueryItems(RemoteEndPoint, DeviceId);
            Control catalog = new Control()
            {
                CommandType = CommandType.DeviceControl,
                DeviceID = DeviceId,
                SN = new Random().Next(1, ushort.MaxValue),
                TeleBoot = "Boot"
            };
            string xmlBody = Control.Instance.Save<Control>(catalog);
            rebootReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(RemoteEndPoint, rebootReq);
        }

        /// <summary>
        /// 事件订阅
        /// </summary>
        /// <param name="deviceId">目的设备编码</param>
        public void DeviceEventSubscribe()
        {
            SIPRequest eventSubscribeReq = QueryItems(RemoteEndPoint, DeviceId);
            eventSubscribeReq.Method = SIPMethodsEnum.SUBSCRIBE;
            CatalogQuery catalog = new CatalogQuery()
            {
                CommandType = CommandType.Alarm,
                DeviceID = DeviceId,
                SN = new Random().Next(1, ushort.MaxValue),
                StartAlarmPriority = "0",
                EndAlarmPriority = "0",
                AlarmMethod = "0",
                StartTime = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
                EndTime = DateTime.Now.AddHours(10).ToString("yyyy-MM-ddTHH:mm:ss")
            };
            string xmlBody = CatalogQuery.Instance.Save<CatalogQuery>(catalog);
            eventSubscribeReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(RemoteEndPoint, eventSubscribeReq);
        }
        /// <summary>
        /// 报警订阅
        /// </summary>
        /// <param name="remoteEndPoint"></param>
        /// <param name="deviceid"></param>
        public void DeviceAlarmSubscribe(SIPEndPoint remoteEndPoint, string deviceid)
        {
            SIPRequest eventSubscribeReq = QueryItemsSubscribe(remoteEndPoint, deviceid);
            eventSubscribeReq.Method = SIPMethodsEnum.SUBSCRIBE;
            CatalogQuery catalog = new CatalogQuery()
            {
                CommandType = CommandType.Alarm,
                DeviceID = deviceid,
                SN = new Random().Next(1, ushort.MaxValue),
                StartAlarmPriority = "1",
                EndAlarmPriority = "4",
                AlarmMethod = "0",
                StartTime = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
                EndTime = DateTime.Now.AddHours(10).ToString("yyyy-MM-ddTHH:mm:ss")
            };
            string xmlBody = CatalogQuery.Instance.Save<CatalogQuery>(catalog);
            eventSubscribeReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(remoteEndPoint, eventSubscribeReq);
        }

        /// <summary>
        /// 目录订阅 / 取消订阅（isStop=true 表示退订）。
        /// 原实现是空方法，WinTool 的「目录订阅」按钮点了没有任何反应。
        /// 直接用本监控实例的 RemoteEndPoint 下发：
        /// SIPMessageCore 的"按设备编码"重载是靠 _remoteTransEPs 里存的平台编码匹配的，
        /// 用通道编码去查会匹配不到而静默失败。
        /// </summary>
        public void DeviceCatalogSubscribe(bool isStop)
        {
            _sipMsgCoreService.DeviceCatalogSubscribe(RemoteEndPoint, DeviceId, isStop ? 0 : 60000);
            logger.Debug("DeviceCatalogSubscribe: device=" + DeviceId + ", isStop=" + isStop);
        }

        /// <summary>
        /// 布防
        /// </summary>
        /// <param name="deviceId">目的设备编码</param>
        public void DeviceControlSetGuard()
        {
            SIPRequest catalogReq = QueryItems(RemoteEndPoint, DeviceId);
            Control catalog = new Control()
            {
                CommandType = CommandType.DeviceControl,
                DeviceID = DeviceId,
                SN = new Random().Next(1, ushort.MaxValue),
                GuardCmd = "SetGuard"
            };
            string xmlBody = Control.Instance.Save<Control>(catalog);
            catalogReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(RemoteEndPoint, catalogReq);
        }

        /// <summary>
        /// 撤防
        /// </summary>
        /// <param name="deviceId">目的设备编码</param>
        public void DeviceControlResetGuard()
        {
            SIPRequest catalogReq = QueryItems(RemoteEndPoint, DeviceId);
            Control catalog = new Control()
            {
                CommandType = CommandType.DeviceControl,
                DeviceID = DeviceId,
                SN = new Random().Next(1, ushort.MaxValue),
                GuardCmd = "ResetGuard"
            };
            string xmlBody = Control.Instance.Save<Control>(catalog);
            catalogReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(RemoteEndPoint, catalogReq);
        }

        /// <summary>
        /// 报警应答
        /// </summary>
        /// <param name="alarm"></param>
        public void AlarmResponse(Alarm alarm)
        {
            SIPRequest catalogReq = QueryItems(RemoteEndPoint, DeviceId);
            AlarmInfo alarmInfo = new AlarmInfo()
            {
                CmdType = CommandType.Alarm,
                DeviceID = alarm.DeviceID,
                SN = alarm.SN,
                Result = "OK"
            };
            string xmlBody = Control.Instance.Save<AlarmInfo>(alarmInfo);
            catalogReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(RemoteEndPoint, catalogReq);
        }

        /// <summary>
        /// 报警复位
        /// </summary>
        /// <param name="deviceId">目的设备编码</param>
        public void DeviceControlResetAlarm()
        {
            SIPRequest catalogReq = QueryItems(RemoteEndPoint, DeviceId);
            Control catalog = new Control()
            {
                CommandType = CommandType.DeviceControl,
                DeviceID = DeviceId,
                SN = new Random().Next(1, ushort.MaxValue),
                AlarmCmd = "ResetAlarm"
            };
            string xmlBody = Control.Instance.Save<Control>(catalog);
            catalogReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(RemoteEndPoint, catalogReq);
        }
        /// <summary>
        /// 报警复位
        /// </summary>
        /// <param name="remoteEndPoint"></param>
        /// <param name="deviceid"></param>
        public void DeviceControlResetAlarm(SIPEndPoint remoteEndPoint, string deviceid)
        {
            SIPRequest catalogReq = QueryItems(remoteEndPoint, deviceid);
            Control catalog = new Control()
            {
                CommandType = CommandType.DeviceControl,
                DeviceID = DeviceId,
                SN = new Random().Next(1, ushort.MaxValue),
                AlarmCmd = "ResetAlarm"
            };
            string xmlBody = Control.Instance.Save<Control>(catalog);
            catalogReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(remoteEndPoint, catalogReq);
        }

        /// <summary>
        /// 查询请求
        /// </summary>
        /// <returns></returns>
        private SIPRequest QueryItems(SIPEndPoint remoteEndPoint, string remoteSIPId)
        {
            string fromTag = CallProperties.CreateNewTag();
            string toTag = CallProperties.CreateNewTag();
            int cSeq = CallHelpers.CreateNewCSeq();
            string callId = CallProperties.CreateNewCallId();

            SIPURI remoteUri = new SIPURI(remoteSIPId, remoteEndPoint.ToHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, fromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, null);
            SIPRequest queryReq = _sipTransport.GetRequest(SIPMethodsEnum.MESSAGE, remoteUri);
            queryReq.Header.From = from;
            //queryReq.Header.Contact = null;
            queryReq.Header.Allow = null;
            queryReq.Header.To = to;
            queryReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            queryReq.Header.CSeq = cSeq;
            queryReq.Header.CallId = callId;//_reqSession.Header.CallId; //
            queryReq.Header.ContentType = "Application/MANSCDP+xml";

            return queryReq;
        }
        /// <summary>
        /// 订阅请求
        /// </summary>
        /// <param name="remoteEndPoint"></param>
        /// <param name="remoteSIPId"></param>
        /// <returns></returns>
        private SIPRequest QueryItemsSubscribe(SIPEndPoint remoteEndPoint, string remoteSIPId)
        {
            string fromTag = CallProperties.CreateNewTag();
            string toTag = CallProperties.CreateNewTag();
            int cSeq = CallHelpers.CreateNewCSeq();
            string callId = CallProperties.CreateNewCallId();

            SIPURI remoteUri = new SIPURI(remoteSIPId, remoteEndPoint.ToHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, fromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, null);
            SIPRequest queryReq = _sipTransport.GetRequest(SIPMethodsEnum.SUBSCRIBE, remoteUri);
            queryReq.Header.From = from;
            queryReq.Header.Contact = new List<SIPContactHeader>
            {
                new SIPContactHeader(null, localUri)
            };
            queryReq.Header.Allow = null;
            queryReq.Header.To = to;
            queryReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            queryReq.Header.CSeq = cSeq;
            queryReq.Header.Expires = 90;
            queryReq.Header.Event = "presence";
            queryReq.Header.CallId = callId;
            queryReq.Header.ContentType = "Application/MANSCDP+xml";

            return queryReq;
        }
        #endregion

        #region  语音广播通知

        //语音广播通知
        public void AudioPublishNotify()
        {
            //_mediaPort = _msgCore.SetMediaPort();
            //string localIp = _msgCore.LocalEP.Address.ToString();
            //string fromTag = CallProperties.CreateNewTag();
            //int cSeq = CallHelpers.CreateNewCSeq();
            //string callId = CallProperties.CreateNewCallId();

            //SIPURI remoteUri = new SIPURI(_deviceId, _remoteEP.ToHost(), "");
            //SIPURI localUri = new SIPURI(_msgCore.LocalSIPId, _msgCore.LocalEP.ToHost(), "");
            //SIPFromHeader from = new SIPFromHeader(null, localUri, fromTag);
            //SIPToHeader to = new SIPToHeader(null, remoteUri, null);
            //SIPRequest realReq = _msgCore.Transport.GetRequest(SIPMethodsEnum.INVITE, remoteUri);
            //SIPContactHeader contactHeader = new SIPContactHeader(null, localUri);
            //realReq.Header.Contact.Clear();
            //realReq.Header.Contact.Add(contactHeader);

            //realReq.Header.Allow = null;
            //realReq.Header.From = from;
            //realReq.Header.To = to;
            //realReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            //realReq.Header.CSeq = cSeq;
            //realReq.Header.CallId = callId;
            //realReq.Header.Subject = SetSubject();
            //realReq.Header.ContentType = "application/sdp";

            //realReq.Body = SetMediaReq(localIp, _mediaPort);
            //_msgCore.SendReliableRequest(_remoteEP, realReq);
            //_reqSession = realReq;


            SIPRequest catalogReq = QueryItems(RemoteEndPoint, DeviceId);
            VoiceBroadcastNotify nty = new VoiceBroadcastNotify
            {
                CmdType = CommandType.Broadcast,
                SN = new Random().Next(1, ushort.MaxValue),
                SourceID = _sipAccount.SIPPassword,
                TargetID = DeviceId
            };
            string xmlBody = Control.Instance.Save<VoiceBroadcastNotify>(nty);
            catalogReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(RemoteEndPoint, catalogReq);

        }

        private string callId = string.Empty;
        private string toTag;

        public void Subscribe(SIPResponse response)
        {
            _fromTag = response.Header.From.FromTag;
            _vvia = response.Header.Vias;
            toTag = response.Header.To.ToTag;
        }


        private string _fromTag = string.Empty;
        private int cSeq = CallHelpers.CreateNewCSeq();
        private SIPViaSet _vvia;
        //  private int sn = 1;
        /// <summary>
        /// 移动设备位置数据订阅 / 取消订阅。
        /// 参数语义按参数名 isStop 为准：true=取消订阅，false=订阅
        /// （原 XML 注释写成 "true订阅/false取消订阅"，与参数名相反，已纠正）。
        /// 原实现是空方法（只剩一句 "code conflict" 注释），WinTool 的
        /// 「移动位置数据订阅」「移动位置取消订阅」两个按钮点了都没有任何反应，
        /// 平台侧的 /v1/DeviceEvent/MobilePositionSubscribe 也接到这个方法上。
        /// 报文体按 GB/T 28181-2016 附录 A.2.4.1 构造：&lt;Query&gt; + CmdType/SN/DeviceID/Interval，
        /// 取消订阅时 Interval=0。（仓库里原有的 PositioninfoSubNotify 用的是 Notify 根节点、
        /// 且没有任何调用方，与规范不一致，故这里改用规范的 Query 模型。）
        /// </summary>
        public void MobilePositionQueryRequest(int interval, bool isStop)
        {
            int reportInterval = isStop ? 0 : (interval > 0 ? interval : 10);

            SIPRequest catalogReq = QueryItems(RemoteEndPoint, DeviceId);
            MobilePositionQuery query = new MobilePositionQuery
            {
                CmdType = CommandType.MobilePosition,
                DeviceID = DeviceId,
                SN = new Random().Next(1, ushort.MaxValue),
                Interval = reportInterval
            };
            string xmlBody = MobilePositionQuery.Instance.Save<MobilePositionQuery>(query);
            catalogReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(RemoteEndPoint, catalogReq);

            logger.Debug("MobilePositionQueryRequest: device=" + DeviceId
                + ", interval=" + reportInterval + ", isStop=" + isStop);
        }

        public void PositioninfoSubNotify()
        {
            //_mediaPort = _msgCore.SetMediaPort();
            //string localIp = _msgCore.LocalEP.Address.ToString();
            //string fromTag = CallProperties.CreateNewTag();
            //int cSeq = CallHelpers.CreateNewCSeq();
            //string callId = CallProperties.CreateNewCallId();

            //SIPURI remoteUri = new SIPURI(_deviceId, _remoteEP.ToHost(), "");
            //SIPURI localUri = new SIPURI(_msgCore.LocalSIPId, _msgCore.LocalEP.ToHost(), "");
            //SIPFromHeader from = new SIPFromHeader(null, localUri, fromTag);
            //SIPToHeader to = new SIPToHeader(null, remoteUri, null);
            //SIPRequest realReq = _msgCore.Transport.GetRequest(SIPMethodsEnum.INVITE, remoteUri);
            //SIPContactHeader contactHeader = new SIPContactHeader(null, localUri);
            //realReq.Header.Contact.Clear();
            //realReq.Header.Contact.Add(contactHeader);

            //realReq.Header.Allow = null;
            //realReq.Header.From = from;
            //realReq.Header.To = to;
            //realReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            //realReq.Header.CSeq = cSeq;
            //realReq.Header.CallId = callId;
            //realReq.Header.Subject = SetSubject();
            //realReq.Header.ContentType = "application/sdp";

            //realReq.Body = SetMediaReq(localIp, _mediaPort);
            //_msgCore.SendReliableRequest(_remoteEP, realReq);
            //_reqSession = realReq;


            SIPRequest catalogReq = QueryItems(RemoteEndPoint, DeviceId);
            PositionInfoSubNotify nty = new PositionInfoSubNotify
            {
                CmdType = CommandType.MobilePosition,
                DeviceID = DeviceId,
                SN = new Random().Next(1, ushort.MaxValue),
            };
            string xmlBody = Control.Instance.Save(nty);
            catalogReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(RemoteEndPoint, catalogReq);

        }
        #endregion

        #region 设备配置

        /// <summary>
        /// UTF8转换成GB2312
        /// </summary>
        /// <param name="text"></param>
        /// <returns></returns>
        public static string Gb2312_gbk(string text)
        {
            //声明字符集   
            System.Text.Encoding gbk, gb2312;
            //utf8   
            gbk = System.Text.Encoding.GetEncoding("gb2312");
            //gb2312   
            gb2312 = System.Text.Encoding.GetEncoding("gbk");
            byte[] utf;
            utf = gbk.GetBytes(text);
            utf = System.Text.Encoding.Convert(gbk, gb2312, utf);
            //返回转换后的字符   
            return gb2312.GetString(utf);
        }
        /// 设备配置
        /// </summary>
        /// <param name="devName">设备名称</param>
        /// <param name="expiration">注册过期时间</param>
        /// <param name="hearBeatInterval">心跳间隔时间</param>
        /// <param name="heartBeatCount">心跳超时次数</param>
        public void DeviceConfig(string devName, int expiration, int hearBeatInterval, int heartBeatCount)
        {
            SIPRequest configReq = QueryItems(RemoteEndPoint, DeviceId);

            DeviceConfig config = new DeviceConfig()
            {
                CommandType = CommandType.DeviceConfig,
                DeviceID = DeviceId,
                SN = new Random().Next(1, ushort.MaxValue),
                BasicParam = new DeviceParam()
                {
                    Name = devName,
                    Expiration = expiration,
                    HeartBeatInterval = hearBeatInterval,
                    HeartBeatCount = heartBeatCount
                }
            };
            string xmlBody = GB28181.Sys.XML.DeviceConfig.Instance.Save<DeviceConfig>(config);
            configReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(RemoteEndPoint, configReq);
        }
        #endregion

        /// <summary>
        /// 请求设备立即产生一个关键帧（GB28181 DeviceControl/IFameCmd=Send）。
        /// 1 秒内只发一次：高频点击会让编码器频繁插 I 帧、码率抖动，且设备普遍不保证请求速率。
        /// 元素名随协议版本变化（2016=IFameCmd、2022=IFrameCmd），通道节点取父设备的实际版本。
        /// </summary>
        public void MakeKeyFrameRequest(string targetDeviceId = null)
        {
            long now = Environment.TickCount64;
            long last = Interlocked.Read(ref _lastKeyFrameRequestTicks);
            if (now - last < KeyFrameRequestMinIntervalMs)
            {
                return;
            }
            if (Interlocked.CompareExchange(ref _lastKeyFrameRequestTicks, now, last) != last)
            {
                return;
            }

            string fromTag = CallProperties.CreateNewTag();
            int cSeq = CallHelpers.CreateNewCSeq();
            string callId = CallProperties.CreateNewCallId();
            string targetId = string.IsNullOrEmpty(targetDeviceId) ? DeviceId : targetDeviceId;

            SIPURI remoteUri = new SIPURI(targetId, RemoteEndPoint.ToHost(), "");
            SIPURI localUri = new SIPURI(_sipMsgCoreService.LocalSIPId, _sipMsgCoreService.LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, fromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, null);
            SIPRequest presetReq = _sipTransport.GetRequest(SIPMethodsEnum.MESSAGE, remoteUri);
            presetReq.Header.From = from;
            presetReq.Header.Contact = null;
            presetReq.Header.Allow = null;
            presetReq.Header.To = to;
            presetReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            presetReq.Header.CSeq = cSeq;
            presetReq.Header.CallId = callId;
            presetReq.Header.ContentType = "application/MANSCDP+xml";
            KeyFrameCmd cmd = new KeyFrameCmd()
            {
                CommandType = CommandType.DeviceControl,
                DeviceID = targetId,
                SN = new Random().Next(9999),
                IFameCmd = "Send"
            };
            // 通道节点自己没有 REGISTER，版本按父设备（NVR/IPC）解析；未知版本按 2016 兼容
            string version = DeviceCommRegistry.EffectiveVersionOf(targetId);
            if (string.IsNullOrEmpty(version) && !string.IsNullOrEmpty(ParentDeviceId))
            {
                version = DeviceCommRegistry.EffectiveVersionOf(ParentDeviceId);
            }
            string xmlBody = KeyFrameCmd.Save(cmd, GbProtocol.ProfileFor(version).IFrameElement);
            presetReq.Body = xmlBody;
            _sipMsgCoreService.SendRequest(RemoteEndPoint, presetReq);
        }

        //Wait Result of the Operation
        /// <summary>
        /// 等待本次操作对应的 SIP 响应（由 AckRequest 按 CallId 完成等待器）。
        /// 原实现用单 AutoResetEvent + 队列，同一设备并发多会话会唤醒错等待者 / 拿错响应；
        /// 现按 CallId 精确等待，超时返回 null，由调用方按“未收到响应”处理。
        /// </summary>
        public Tuple<SIPRequest, SIPResponse> WaitRequestResult(string callId)
        {
            TaskCompletionSource<Tuple<SIPRequest, SIPResponse>> tcs;
            if (string.IsNullOrEmpty(callId) || !_responseWaiters.TryGetValue(callId, out tcs))
            {
                logger.Warn("WaitRequestResult: 找不到等待器（CallId 缺失或未登记），DeviceId=" + DeviceId);
                return null;
            }

            Task<Tuple<SIPRequest, SIPResponse>> task = tcs.Task;
            if (!task.Wait(TimeSpan.FromSeconds(WaitResultSeconds)))
            {
                logger.Warn("WaitRequestResult 超时（" + WaitResultSeconds + "s），未收到设备 SIP 响应: " + DeviceId);
                _responseWaiters.TryRemove(callId, out _);
                return null;
            }

            _responseWaiters.TryRemove(callId, out _);
            return task.IsCompletedSuccessfully ? task.Result : null;
        }
    }
}
