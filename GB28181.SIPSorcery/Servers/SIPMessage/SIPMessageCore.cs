using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using GB28181.App;
using GB28181.Cache;
using GB28181.Config;
using GB28181.Logger4Net;
using GB28181.Net;
using GB28181.Net.RTP;
using GB28181.Servers.SIPMonitor;
using GB28181.Sys;
using GB28181.Sys.Model;
using GB28181.Sys.XML;
using SIPSorcery.SIP;

namespace GB28181.Servers.SIPMessages
{

    public struct MonitorKey
    {
        /// <summary>
        /// 设备编码
        /// </summary>
        public string DeviceID { get; set; }

        /// <summary>
        /// 命令类型
        /// </summary>
        public CommandType CmdType { get; set; }

        public override string ToString()
        {
            return this.DeviceID;
        }
    }

    /// <summary>
    /// sip消息核心处理
    /// </summary>
    public class SIPMessageCore : ISipMessageCore
    {
        #region 私有字段
        private static ILog logger = AppState.logger;
        private static string _sipServerAgent = GBSIPConstants.SIP_SERVER_STRING;
        //  private bool _subscribe = false;
        private int MEDIA_PORT_START = 10000;
        private int MEDIA_PORT_END = 12000;
        private ISIPRegistrarCore _registrarCore;
        private ISipStorage _sipAccountStorage;
        private SIPAccount _LocalSipAccount;
        private ServiceStatus _serviceState;
        private SIPRequest _ackRequest;
        private SIPEndPoint _byeRemoteEP;
        private SIPResponse _audioResponse;

        /// <summary>
        /// SIP远端Host的Socket地址(host:Port)和用户名(GBID)
        /// </summary>
        private readonly Dictionary<string, string> _remoteTransEPs = new Dictionary<string, string>();
        /// <summary>
        /// Monitor Service For all Remote Node
        /// </summary>
        private ConcurrentDictionary<string, ISIPMonitorCore> _nodeMonitorService = new ConcurrentDictionary<string, ISIPMonitorCore>();
        public ConcurrentDictionary<string, ISIPMonitorCore> NodeMonitorService => _nodeMonitorService;

        /// <summary>
        /// 每台设备最近一次已处理「重新上线」的时间。
        /// 心跳/注册在重连后 30 秒内会持续满足 JustCameOnline，用它做一次去重，
        /// 避免每一帧心跳都触发一轮会话清理。
        /// </summary>
        private readonly ConcurrentDictionary<string, DateTime> _lastReconnectHandled =
            new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 每台设备最近一次心跳上报的 Status。心跳每 60 秒一次且内容几乎不变，
        /// 只在状态发生变化（如 OK → OFF）时输出日志，避免刷屏。
        /// </summary>
        private readonly ConcurrentDictionary<string, string> _lastKeepAliveStatus =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 本地sip终结点
        /// </summary>
        public SIPEndPoint LocalEP { get; set; }
        /// <summary>
        /// sip传输请求
        /// </summary>
        private ISIPTransport _transport;
        public ISIPTransport Transport => _transport;

        /// <summary>
        /// 本地域的sip编码
        /// </summary>
        public string LocalSIPId { get; set; }

        private Stream _g711Stream;
        private Channel _audioChannel;
        private IPEndPoint _audioRemoteEP;
        private AudioPSAnalyze _psAnalyze = new AudioPSAnalyze();
        private Data_Info_s packer = new Data_Info_s();
        private UInt32 src = 0;//算s64CurPts
        private UInt32 timestamp_increse = (UInt32)(90000.0 / 25);

        private IMemoCache<Camera> _cameraCache = null;

        #endregion

        #region 事件
        /// <summary>
        /// sip服务状态
        /// </summary>
        public event Action<string, ServiceStatus> OnServiceChanged;

        /// <summary>
        /// 录像文件接收
        /// </summary>
        public event Action<RecordInfo> OnRecordInfoReceived;

        /// <summary>
        /// 设备目录接收
        /// </summary>
        public event Action<Catalog> OnCatalogReceived;

        /// <summary>
        /// 设备目录通知
        /// </summary>
        public event Action<NotifyCatalog> OnNotifyCatalogReceived;

        /// <summary>
        /// 语音广播通知
        /// </summary>
        public event Action<VoiceBroadcastNotify> OnVoiceBroadcaseReceived;

        /// <summary>
        /// 报警通知
        /// </summary>
        public event Action<Alarm> OnAlarmReceived;

        /// <summary>
        /// 平台之间心跳接收
        /// </summary>
        public event Action<SIPEndPoint, KeepAlive, string> OnKeepaliveReceived;
        /// <summary>
        /// 设备状态查询接收
        /// </summary>
        public event Action<SIPEndPoint, DeviceStatus> OnDeviceStatusReceived;
        /// <summary>
        /// 设备信息查询接收
        /// </summary>
        public event Action<SIPEndPoint, DeviceInfo> OnDeviceInfoReceived;

        /// <summary>
        /// 设备配置查询接收
        /// </summary>
        public event Action<SIPEndPoint, DeviceConfigDownload> OnDeviceConfigDownloadReceived;
        /// <summary>
        /// 历史媒体发送结束接收
        /// </summary>
        public event Action<SIPEndPoint, MediaStatus> OnMediaStatusReceived;

        /// <summary>
        /// 设备侧媒体会话已结束（收到 MediaStatus 结束通知 / 设备主动 BYE）。
        /// 参数：设备编码 + CallId；CallId 为空表示该设备所有实时会话均已结束。
        /// 由 SIPServiceDirector 订阅，用于清理平台侧的会话保活表与实时会话复用缓存，
        /// 避免复用检查命中已经死掉的会话（表现为再次点播黑屏）。
        /// </summary>
        public event Action<string, string> OnLiveSessionClosed;
        /// <summary>
        /// 设备离线后重新上线（REGISTER / 心跳触发的离线→在线跃变）。
        /// 参数：设备编码。由 SIPServiceDirector 订阅，用于清理死会话复用缓存。
        /// </summary>
        public event Action<string> OnDeviceReconnected;
        /// <summary>
        /// 响应状态码接收
        /// </summary>
        public event Action<SIPResponseStatusCodesEnum, string, SIPEndPoint> OnResponseCodeReceived;

        /// <summary>
        /// 预置位查询接收
        /// </summary>
        public event Action<SIPEndPoint, PresetInfo> OnPresetQueryReceived;

        /// <summary>
        /// 移动设备位置数据上报接收
        /// </summary>
        public event Action<SIPEndPoint, MobilePositionNotify> OnMobilePositionReceived;

        #endregion


        // MessageCore = new SIPMessageCore(m_sipTransport, SIPConstants.SIP_SERVER_STRING);
        public SIPMessageCore(ISIPTransport sipTransport, string sipServerAgentStr)
        {
            _transport = sipTransport;
            _sipServerAgent = sipServerAgentStr;
            // Configure the SIP transport layer.
            _transport.SIPTransportRequestReceived += AddMessageRequest;
            _transport.SIPTransportResponseReceived += AddMessageResponse;

            _cameraCache.OnItemAdded += _cameraCache_OnItemAdded;
        }


        //   public SIPMessageCore(IServiceCollection serviceCollection)
        public SIPMessageCore(
            ISIPRegistrarCore sipRegistrarCore,
            ISIPTransport sipTransport,
            ISipStorage sipAccountStorage,
            IMemoCache<Camera> cameraCache)
        {
            _registrarCore = sipRegistrarCore;
            _transport = sipTransport;
            _sipAccountStorage = sipAccountStorage;

            _LocalSipAccount = _sipAccountStorage.GetLocalSipAccout();

            // Configure the SIP transport layer.
            _transport.SIPTransportRequestReceived += AddMessageRequest;
            _transport.SIPTransportResponseReceived += AddMessageResponse;
            _cameraCache = cameraCache;

            _cameraCache.OnItemAdded += _cameraCache_OnItemAdded;
        }



        public void Initialize(SIPAuthenticateRequestDelegate sipRequestAuthenticator, Dictionary<string, PlatformConfig> _platformList, SIPAccount account)
        {

        }

        private void _cameraCache_OnItemAdded(object arg1, Camera camera)
        {
            try
            {
                var ipaddress = IPAddress.Parse(camera.IPAddress);
                _nodeMonitorService.TryAdd(camera.DeviceID, new SIPMonitorCore(this, _transport, sipAccountStorage: _sipAccountStorage)
                {
                    RemoteEndPoint = new SIPEndPoint(SIPProtocolsEnum.udp, new IPEndPoint(ipaddress, camera.Port)),
                    DeviceId = camera.DeviceID
                });
                //logger.Debug("nodeMonitorService divces counts: " + _nodeMonitorService.Count);
                logger.Debug("_cameraCache_OnItemAdded: [" + camera.DeviceID + "," + camera.IPAddress.ToString() + ":" + camera.Port + "] item initialized.");
            }
            catch (Exception ex)
            {
                logger.Debug("Exception _cameraCache_OnItemAdded: " + ex.Message);
            }
        }

        #region 启动/停止消息主服务(监听注册链接)
        public void Start()
        {
            _serviceState = ServiceStatus.Wait;
            LocalEP = SIPEndPoint.ParseSIPEndPoint(_LocalSipAccount.MsgProtocol + ":" + _LocalSipAccount.LocalIP.ToString() + ":" + _LocalSipAccount.LocalPort);
            LocalSIPId = _LocalSipAccount.LocalID;

            try
            {
                logger.Debug("SIPMessageCore is runing at " + LocalEP.ToString());
                var sipChannels = SIPTransportConfig.ParseSIPChannelsNode(_LocalSipAccount);
                _transport.PerformanceMonitorPrefix = SIPSorceryPerformanceMonitor.REGISTRAR_PREFIX;
                _transport.MsgEncode = _LocalSipAccount.MsgEncode;
                _transport.AddSIPChannel(sipChannels);

            }
            catch (Exception excp)
            {
                logger.Error("Exception Start: " + excp.Message);
            }
        }

        public void Stop()
        {
            foreach (var item in _nodeMonitorService)
            {
                item.Value.Stop();
            }
            LocalEP = null;
            _nodeMonitorService.Clear();
            _nodeMonitorService = null;
            if (_audioChannel != null)
            {
                _audioChannel.Stop();
            }

            try
            {
                logger.Debug("SIP Registrar daemon stopping...");
                logger.Debug("Shutting down SIP Transport.");

                _transport.Shutdown();
                _transport = null;

                logger.Debug("sip message service stopped.");
                logger.Debug("SIP Registrar daemon stopped.");
            }
            catch (Exception excp)
            {
                logger.Error("Exception Stop: " + excp.Message);
            }
        }



        public void PtzControl(PTZCommand ptzcmd, int dwSpeed, string deviceId)
        {
            try
            {
                // 精确匹配只对“已登记的节点编码”有效：通道节点还没建（重启后未查目录）时
                // 这里会匹配不到。上层接口应走 ISIPServiceDirector.PtzControl（会回落到父设备，
                // 并用通道编码作为报文 DeviceID）；这里保留给底层直连调用，同时把丢弃原因记日志，
                // 避免再次出现“接口成功但设备没收到指令”的静默失败。
                if (_nodeMonitorService.TryGetValue(deviceId, out ISIPMonitorCore monitor) && monitor != null)
                {
                    monitor.PtzContrl(ptzcmd, dwSpeed);
                    return;
                }
                logger.Warn("PtzControl: 节点不存在，指令未下发: " + deviceId);
            }
            catch (Exception excp)
            {
                logger.Error("Exception PtzControl: " + excp.Message);
            }
        }
        public void DeviceStateQuery(string deviceId)
        {
            try
            {
                if (_nodeMonitorService.TryGetValue(deviceId, out ISIPMonitorCore monitor) && monitor != null)
                {
                    monitor.DeviceStateQuery();
                    return;
                }
                logger.Warn("DeviceStateQuery: 节点不存在，指令未下发: " + deviceId);
            }
            catch (Exception excp)
            {
                logger.Error("Exception DeviceStateQuery: " + excp.Message);
            }
        }

        public int RecordFileQuery(string deviceId, DateTime startTime, DateTime endTime, string type)
        {
            int RecordTotal = 0;
            try
            {
                logger.Debug("RecordFileQuery started.");

                foreach (var item in _nodeMonitorService.ToArray())
                {
                    if (item.Key.Equals(deviceId))
                    {
                        RecordTotal = item.Value.RecordFileQuery(startTime, endTime, type);
                    }
                }

                logger.Debug("RecordFileQuery halted.");
            }
            catch (Exception excp)
            {
                logger.Error("Exception RecordFileQuery: " + excp.Message);
            }
            return RecordTotal;
        }
        #endregion

        #region 消息处理
        /// <summary>
        /// sip请求消息
        /// </summary>
        /// <param name="localEndPoint">本地终结点</param>
        /// <param name="remoteEndPoint"b>远程终结点</param>
        /// <param name="request">sip请求</param>
        public void AddMessageRequest(SIPEndPoint localEP, SIPEndPoint remoteEP, SIPRequest request)
        {
            // 设备通讯日志：所有「设备→平台」的请求都在这里归户（REGISTER/MESSAGE/INVITE/BYE…）
            // 放在 switch 之前，任何分支提前 return 也不影响记录。
            // fromUser 在方法顶部声明：BYE 分支也要用它做会话结束通知。
            string fromUser = "";
            try
            {
                fromUser = request.Header != null && request.Header.From != null
                    && request.Header.From.FromURI != null
                    ? request.Header.From.FromURI.User : "";
                DeviceCommRegistry.RecordInbound(remoteEP.ToHost(), request.Method.ToString(), request.Body, fromUser);
            }
            catch (Exception ex)
            {
                logger.Warn("DeviceCommRegistry.RecordInbound: " + ex.Message);
            }

            switch (request.Method)
            {
                case SIPMethodsEnum.REGISTER:
                    RegisterHandle(localEP, remoteEP, request);
                    break;
                case SIPMethodsEnum.MESSAGE:
                    MessageHandle(localEP, remoteEP, request);
                    break;
                case SIPMethodsEnum.NOTIFY:
                    NotifyHandle(localEP, remoteEP, request);
                    break;
                case SIPMethodsEnum.BYE:
                    SendResponse(localEP, remoteEP, request);
                    // 设备主动 BYE：设备侧实时会话已释放，平台也要清理保活表与复用缓存，
                    // 否则复用检查会命中死会话、再次点播黑屏。
                    OnLiveSessionClosed?.Invoke(fromUser, request.Header == null ? null : request.Header.CallId);
                    break;
                case SIPMethodsEnum.NONE:
                    break;
                case SIPMethodsEnum.UNKNOWN:
                    break;
                case SIPMethodsEnum.INVITE:
                    InviteHandle(localEP, remoteEP, request);
                    break;
                case SIPMethodsEnum.ACK:
                    AckHandle(localEP, remoteEP, request);
                    break;
                case SIPMethodsEnum.CANCEL:
                    break;
                case SIPMethodsEnum.OPTIONS:
                    break;
                case SIPMethodsEnum.INFO:
                    break;
                case SIPMethodsEnum.SUBSCRIBE:
                    break;
                case SIPMethodsEnum.PUBLISH:
                    break;
                case SIPMethodsEnum.PING:
                    break;
                case SIPMethodsEnum.REFER:
                    break;
                case SIPMethodsEnum.PRACK:
                    break;
                case SIPMethodsEnum.UPDATE:
                    break;
                default:
                    break;
            }
        }

        #region 音频请求处理

        /// <summary>
        ///  Invite请求消息
        /// </summary>
        /// <param name="localEP"></param>
        /// <param name="remoteEP"></param>
        /// <param name="request"></param>
        private void InviteHandle(SIPEndPoint localEP, SIPEndPoint remoteEP, SIPRequest request)
        {
            _byeRemoteEP = remoteEP;
            int[] port = SetMediaPort();
            var trying = GetResponse(localEP, remoteEP, SIPResponseStatusCodesEnum.Trying, "", request);
            _transport.SendResponse(trying);
            //Thread.Sleep(200);
            SIPResponse audioOK = GetResponse(localEP, remoteEP, SIPResponseStatusCodesEnum.Ok, "", request);
            audioOK.Header.ContentType = "application/sdp";
            SIPURI localUri = new SIPURI(LocalSIPId, LocalEP.ToHost(), "");
            SIPContactHeader contact = new SIPContactHeader(null, localUri);
            audioOK.Header.Contact = new List<SIPContactHeader>
            {
                contact
            };
            //SDP
            audioOK.Body = SetMediaAudio(localEP.Address.ToString(), port[0], request.URI.User);
            _audioResponse = audioOK;
            _transport.SendResponse(audioOK);
            int recvPort = GetReceivePort(request.Body, SDPMediaTypesEnum.audio);
            string ip = GetReceiveIP(request.Body);
            _audioRemoteEP = new IPEndPoint(IPAddress.Parse(ip), recvPort);
            if (_audioChannel == null)
            {
                _audioChannel = new UDPChannel(TcpConnectMode.active, IPAddress.Any, port, ProtocolType.Udp, false, recvPort);
            }
            _audioChannel.Start();
        }

        public void AckHandle(SIPEndPoint localEP, SIPEndPoint remoteEP, SIPRequest request)
        {
            _ackRequest = request;
            if (_g711Stream == null)
            {
                try
                {
                    _g711Stream = new FileStream("D:\\audio.g711", FileMode.Open, FileAccess.Read, FileShare.Read);
                }
                catch (Exception ex)
                {
                    // 平台不做音频接收（语音对讲属能力边界）：本地样本文件不可读时跳过，
                    // 避免把 FileNotFoundException 抛到 SIP 分发线程影响其它请求处理。
                    logger.Warn("AckHandle: 音频样本文件不可读（平台未启用音频接收），跳过 " + ex.Message);
                    _g711Stream = null;
                    return;
                }
            }
            new Thread(new ThreadStart(SendRtp)).Start();
        }

        private void SendRtp()
        {
            if (_g711Stream == null)
            {
                return;
            }
            packer.sendSOcket = _audioChannel.SendSocket;
            packer.IFrame = 0;
            packer.u32Ssrc = 0x0857;
            packer.s64CurPts = src;
            packer.remotePoint = _audioRemoteEP;
            int i = 0;
            long offset = 240;
            while (_g711Stream.Length > i)
            {
                byte[] buffer = new byte[240];
                _g711Stream.Read(buffer, 0, buffer.Length);
                _psAnalyze.Gb28181_streampackageForH264(buffer, buffer.Length, packer, 1);
                _g711Stream.Seek(offset, SeekOrigin.Begin);
                Thread.Sleep(5);
                i += buffer.Length;
                offset += buffer.Length;
                src += timestamp_increse;
            }
            ByeVideoReq();
        }

        public void ByeVideoReq()
        {
            if (_audioChannel == null)
            {
                return;
            }

            _audioChannel.Stop();
            _audioChannel = null;

            SIPURI localUri = new SIPURI(_LocalSipAccount.SIPPassword, LocalEP.ToHost(), "");
            SIPURI remoteUri = new SIPURI(_ackRequest.Header.From.FromURI.User, _byeRemoteEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, _ackRequest.Header.To.ToTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, _ackRequest.Header.From.FromTag);
            SIPRequest byeReq = new SIPRequest(SIPMethodsEnum.BYE, localUri);
            SIPHeader header = new SIPHeader(from, to, _ackRequest.Header.CSeq + 1, _ackRequest.Header.CallId)
            {
                CSeqMethod = SIPMethodsEnum.BYE
            };

            SIPViaHeader viaHeader = new SIPViaHeader(LocalEP, CallProperties.CreateBranchId())
            {
                Branch = CallProperties.CreateBranchId(),
                Transport = SIPProtocolsEnum.udp
            };
            SIPViaSet viaSet = new SIPViaSet
            {
                Via = new List<SIPViaHeader>()
            };
            viaSet.Via.Add(viaHeader);
            header.Vias = viaSet;

            header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            header.Contact = _ackRequest.Header.Contact;
            byeReq.Header = header;
            SendRequest(_byeRemoteEP, byeReq);
        }



        private byte[] RtpG711Packet(byte[] buffer, ushort seq, uint timestamp)
        {
            RTPHeader header = new RTPHeader
            {
                Version = 2,
                PaddingFlag = 0,
                HeaderExtensionFlag = 0,
                CSRCCount = 0,
                MarkerBit = 1,
                PayloadType = 0x88,
                SequenceNumber = seq,
                Timestamp = timestamp,
                SyncSource = 0x0857,
            };

            RTPPacket packet = new RTPPacket
            {
                Header = header,
                Payload = buffer
            };
            byte[] newBuffer = new byte[12 + buffer.Length];
            Buffer.BlockCopy(header.GetBytes(), 0, newBuffer, 0, 12);
            Buffer.BlockCopy(buffer, 0, newBuffer, 12, buffer.Length);
            return newBuffer;
        }

        /// <summary>
        /// 设置媒体参数请求(实时)
        /// </summary>
        /// <param name="localIp">本地ip</param>
        /// <param name="mediaPort">rtp/rtcp媒体端口(10000/10001)</param>
        /// <returns></returns>
        private string SetMediaAudio(string localIp, int port, string audioId)
        {
            var sdpConn = new SDPConnectionInformation(localIp);

            var sdp = new SDP
            {
                Version = 0,
                SessionId = "0",
                Username = audioId,
                SessionName = CommandType.Play.ToString(),
                Connection = sdpConn,
                Timing = "0 0",
                Address = localIp
            };

            var psFormat = new SDPMediaFormat(SDPMediaFormatsEnum.PS)
            {
                IsStandardAttribute = false
            };

            var media = new SDPMediaAnnouncement
            {
                Media = SDPMediaTypesEnum.audio
            };

            media.MediaFormats.Add(psFormat);
            media.AddExtra("a=sendonly");
            media.AddExtra("y=0100000002");
            //media.AddExtra("f=v/////a/1/8/1");
            media.AddFormatParameterAttribute(psFormat.FormatID, psFormat.Name);
            media.Port = port;

            sdp.Media.Add(media);

            return sdp.ToString();
        }
        #endregion

        /// <summary>
        /// SIP响应消息
        /// </summary>
        /// <param name="localEP">本地终结点</param>
        /// <param name="remoteEP">远程终结点</param>
        /// <param name="response">sip响应</param>

        public void AddMessageResponse(SIPEndPoint localEP, SIPEndPoint remoteEP, SIPResponse response)
        {
            if (response == null)
            {
                logger.Error("对方回复为空(response == null)");
                return;
            }
            if (response.Status == SIPResponseStatusCodesEnum.Ok)
            {
                //add by zohn on 20180711
                if (response.Header.ContentType == null)
                {
                    //logger.Debug("Received response.Header.ContentType == null, response.Status: " + response.Status + "," + remoteEP);
                    return;
                }

                if (response.Header.CSeqMethod == SIPMethodsEnum.SUBSCRIBE)
                {
                    // 订阅消息：To 可能是通道编码（订阅节点尚未建立）或节点已被清理，
                    // 直接用索引器会抛 KeyNotFoundException 打断整个 SIP 响应回调。
                    if (_nodeMonitorService.TryGetValue(response.Header.To.ToURI.User, out ISIPMonitorCore subMonitor)
                        && subMonitor != null)
                    {
                        subMonitor.Subscribe(response);
                    }
                    else
                    {
                        logger.Warn("SUBSCRIBE 应答找不到对应节点，忽略: " + response.Header.To.ToURI.User);
                    }
                }
                else if (response.Header.ContentType.ToLower() == SIPHeader.ContentTypes.Application_SDP)
                {
                    var cmdType = GetCmdTypeFromSDP(response.Body);

                    if (cmdType == CommandType.Unknown)
                    {
                        OnResponseCodeReceived(response.Status, "接收到未知的SIP消息(application/sdp)", remoteEP);

                    }
                    if (cmdType == CommandType.Download)
                    {
                        cmdType = CommandType.Playback;
                    }
                    lock (_nodeMonitorService)
                    {
                        // string ip = GetReceiveIP(response.Body);
                        // int port = GetReceivePort(response.Body, SDPMediaTypesEnum.video)
                        // 多通道 NVR 的 INVITE To 是通道编码，目录查询也会创建通道节点。
                        // 响应必须优先交给持有该 Call-ID 等待器的发起节点，不能只按 To 命中通道节点。
                        ISIPMonitorCore monitor = _nodeMonitorService.Values.FirstOrDefault(m => m.HasSession(response.Header.CallId));
                        if (monitor == null)
                        {
                            _nodeMonitorService.TryGetValue(response.Header.To.ToURI.User, out monitor);
                        }
                        if (monitor == null)
                        {
                            logger.Warn("找不到点播会话对应的设备节点，忽略 200 OK。To="
                                + response.Header.To.ToURI.User + "，CallId=" + response.Header.CallId);
                        }
                        else
                        {
                            monitor.AckRequest(response);
                        }
                        //  _nodeMonitorService[response.Header.To.ToURI.User].AckRequest(response.Header.To.ToTag, ip, port);

                    }
                }

                OnResponseCodeReceived?.Invoke(response.Status, "对方国标平台返回状态【成功】", remoteEP);
            }
            else
            {
                switch (response.Status)
                {
                    case SIPResponseStatusCodesEnum.BadRequest:             //请求失败
                    case SIPResponseStatusCodesEnum.InternalServerError:    //服务器内部错误
                    case SIPResponseStatusCodesEnum.RequestTerminated:      //请求终止
                    case SIPResponseStatusCodesEnum.CallLegTransactionDoesNotExist: //呼叫/事务不存在
                        OnResponseCodeReceived?.Invoke(response.Status,
                            "对方国标平台返回状态【失败】(" + (int)response.Status + ")", remoteEP);
                        break;
                    case SIPResponseStatusCodesEnum.Trying:                 //等待处理
                        OnResponseCodeReceived?.Invoke(response.Status, "对方国标平台返回状态【正在尝试】", remoteEP);
                        break;
                    default:
                        OnResponseCodeReceived?.Invoke(response.Status,
                            "对方国标平台返回状态【其他】(" + (int)response.Status + ")", remoteEP);
                        break;
                }
            }
            // 终态失败（>=400，如 400/486/488 拒绝点播）：立即按 CallId 完成对应点播等待器，
            // 避免 WaitRequestResult 空等 15 秒超时，让调用方快速拿到「设备拒绝」结果。
            if ((int)response.Status >= 400)
            {
                NotifyRequestFailed(remoteEP, response);
            }
        }

        /// <summary>
        /// 设备回终态失败响应时，把响应路由到对应设备节点，立即完成其点播等待器（失败）。
        /// 找不到节点或非点播等待时静默忽略，不影响订阅/目录等其它请求。
        /// </summary>
        private void NotifyRequestFailed(SIPEndPoint remoteEP, SIPResponse response)
        {
            try
            {
                if (response?.Header?.To?.ToURI?.User == null
                    || _nodeMonitorService == null)
                {
                    return;
                }
                // 多通道 NVR：优先按 Call-ID 找发起会话的节点，避免 To 命中目录通道节点。
                ISIPMonitorCore monitor = _nodeMonitorService.Values.FirstOrDefault(m => m.HasSession(response.Header.CallId));
                if (monitor == null)
                {
                    _nodeMonitorService.TryGetValue(response.Header.To.ToURI.User, out monitor);
                }
                if (monitor == null)
                {
                    return;
                }
                monitor.FailRequest(response);
            }
            catch (Exception ex)
            {
                logger.Warn("NotifyRequestFailed: " + ex.Message);
            }
        }

        public void OnSIPServiceChange(string msg, ServiceStatus state)
        {
            _serviceState = ServiceStatus.Complete;

            try { OnServiceChanged.Invoke(msg, state); }
            catch { }
            //OnServiceChanged?.GetInvocationList().ToList().ForEach((item) =>
            //{
            //    var handler = item as Action<string, ServiceStatus>;
            //    try { handler?.Invoke(msg, state); }
            //    catch { }
            //});

            //foreach (Action<string, ServiceStatus> handler in OnServiceChanged.GetInvocationList())
            //{
            //    try { OnServiceChanged(msg, state); }
            //    catch { continue; }
            //}
        }

        /// <summary>
        /// 确保设备在 NodeMonitorService 中可寻址。
        ///
        /// 背景：这个字典原来只在 REGISTER 经设备缓存事件时补条目，服务重启后：
        ///   - 设备心跳（5~60 秒一次）先到，但没人建条目；
        ///   - 目录查询仍能通（走 _remoteTransEPs），所以页面看起来“在线”；
        ///   - 而状态/信息/配置/布防/订阅这些走 GetTargetMonitorService 的接口全报“设备未注册”。
        /// 这里在收到 REGISTER / 心跳时兜底补一条，重启后最迟一个心跳周期即可恢复全部能力。
        /// </summary>
        private void EnsureNodeMonitor(string deviceId, SIPEndPoint remoteEP)
        {
            if (string.IsNullOrEmpty(deviceId) || remoteEP == null) { return; }
            bool reconnected = false;
            try
            {
                ISIPMonitorCore existing;
                if (_nodeMonitorService.TryGetValue(deviceId, out existing))
                {
                    if (existing != null) { existing.RemoteEndPoint = remoteEP; }
                    SyncChannelEndpoints(deviceId, remoteEP);
                }
                else
                {
                    var newMonitor = new SIPMonitorCore(this, _transport, _sipAccountStorage)
                    {
                        RemoteEndPoint = remoteEP,
                        DeviceId = deviceId
                    };
                    if (_nodeMonitorService.TryAdd(deviceId, newMonitor))
                    {
                        logger.Debug("EnsureNodeMonitor: add " + deviceId + " @" + remoteEP.ToHost());
                        // 设备重新上线后，先释放上次进程遗留的会话
                        newMonitor.RestorePendingSessions();
                    }
                    SyncChannelEndpoints(deviceId, remoteEP);
                }

                // 离线→在线跃变：摄像头重启 / 断网恢复后，设备侧会话已经没了，
                // 平台缓存里的“可复用会话”必须作废，否则新点播会拿到一个没有媒体的流名。
                // 30 秒窗口内只处理一次，避免心跳重复触发。
                if (DeviceCommRegistry.JustCameOnline(deviceId, TimeSpan.FromSeconds(30)))
                {
                    DateTime now = DateTime.Now;
                    DateTime lastHandled;
                    if (!_lastReconnectHandled.TryGetValue(deviceId, out lastHandled)
                        || (now - lastHandled).TotalSeconds > 30)
                    {
                        _lastReconnectHandled[deviceId] = now;
                        reconnected = true;
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Warn("EnsureNodeMonitor " + deviceId + ": " + ex.Message);
            }

            if (reconnected)
            {
                // 清理可能涉及目录反查与 BYE 发送，放到线程池，不能占用 SIP 收包线程
                System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        OnDeviceReconnected?.Invoke(deviceId);
                    }
                    catch (Exception ex)
                    {
                        logger.Warn("OnDeviceReconnected " + deviceId + ": " + ex.Message);
                    }
                });
            }
        }

        /// <summary>
        /// 把父设备的最新注册终点同步给它名下的通道节点。
        ///
        /// 通道节点（目录里 131/132/134/137 类型会被当作 Device 建节点）自己没有 REGISTER，
        /// 终点只在目录应答时赋值一次。设备经 frp/NAT/隧道接入时，每次重建映射的来源端口都会变，
        /// 通道节点就会一直往已失效的端口发 INVITE：设备收不到，平台等满 25 秒报
        /// 「等待设备响应失败或超时」(408)，而设备心跳/目录查询却一切正常。
        /// </summary>
        private void SyncChannelEndpoints(string deviceId, SIPEndPoint remoteEP)
        {
            foreach (var kv in _nodeMonitorService)
            {
                if (string.Equals(kv.Value?.ParentDeviceId, deviceId, StringComparison.OrdinalIgnoreCase)
                    && kv.Value.RemoteEndPoint != remoteEP)
                {
                    kv.Value.RemoteEndPoint = remoteEP;
                }
            }
        }

        /// <summary>
        /// 注册消息处理
        /// </summary>
        /// <param name="localEP">本地终结点</param>
        /// <param name="remoteEP">远程终结点</param>
        /// <param name="request">sip请求</param>
        /// <summary>
        /// 维护「远端地址 → 设备编码」映射。
        ///
        /// 原实现只在键不存在时 Add，导致同一 IP:端口 上的设备被换掉后（测试切模拟器、
        /// 现场换机、设备换端口）映射一直是旧的：目录查询/订阅按设备编码匹配不到，
        /// 表现为“状态/信息能查、目录和订阅没反应”。
        /// 这里改为覆盖写，并清掉该设备在旧地址上的残留。
        /// </summary>
        private void UpdateRemoteTransEP(string remoteHost, string deviceId)
        {
            if (string.IsNullOrEmpty(remoteHost) || string.IsNullOrEmpty(deviceId)) { return; }
            lock (_remoteTransEPs)
            {
                _remoteTransEPs[remoteHost] = deviceId;
                var stale = _remoteTransEPs
                    .Where(kv => kv.Value == deviceId && kv.Key != remoteHost)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var key in stale)
                {
                    _remoteTransEPs.Remove(key);
                }
            }
        }

        private void RegisterHandle(SIPEndPoint localEP, SIPEndPoint remoteEP, SIPRequest request)
        {
            OnSIPServiceChange(remoteEP.ToHost(), ServiceStatus.Complete);
            UpdateRemoteTransEP(remoteEP.ToHost(), request.Header.From.FromURI.User);
            // 服务重启后 REGISTER 先到：立刻让设备可控，不必等目录
            EnsureNodeMonitor(request.Header.From.FromURI.User, remoteEP);
            _registrarCore.AddRegisterRequest(localEP, remoteEP, request);
        }

        /// <summary>
        /// 目录查询响应消息处理
        /// </summary>
        /// <param name="localEP">本地终结点</param>
        /// <param name="remoteEP">远程终结点</param>
        /// <param name="request">sip请求</param>
        /// <param name="catalog">目录结构体</param>
        private void CatalogHandle(SIPEndPoint localEP, SIPEndPoint remoteEP, SIPRequest request, Catalog catalog)
        {
            try
            {
                catalog.DeviceList.Items.FindAll(item => item != null).ForEach(catalogItem =>
                {
                    catalogItem.RemoteEP = remoteEP.ToHost();
                    var devCata = DevType.GetCataType(catalogItem.DeviceID);
                    //logger.Debug("CatalogHandle: DevCataType=" + devCata);
                    if (devCata == DevCataType.Device)
                    {
                        // 摄像机/通道（131/132/134/137）也会被当作 Device 建节点，但它们没有自己的 REGISTER：
                        // 终点必须取父设备（注册设备）的最新地址，不能沿用本次目录报文的来源地址。
                        // 经 frp/NAT/隧道接入时映射端口每次重建都会变，用旧端口发 INVITE 设备收不到（408）。
                        string parentId = catalogItem.ParentID;
                        if (string.IsNullOrEmpty(parentId)
                            || string.Equals(parentId, catalogItem.DeviceID, StringComparison.OrdinalIgnoreCase))
                        {
                            parentId = null;
                        }
                        SIPEndPoint monitorEP = remoteEP;
                        if (parentId != null
                            && _nodeMonitorService.TryGetValue(parentId, out ISIPMonitorCore parentMonitor)
                            && parentMonitor.RemoteEndPoint != null)
                        {
                            monitorEP = parentMonitor.RemoteEndPoint;
                        }
                        else if (!string.IsNullOrEmpty(catalog.DeviceID)
                            && !string.Equals(catalog.DeviceID, catalogItem.DeviceID, StringComparison.OrdinalIgnoreCase)
                            && _nodeMonitorService.TryGetValue(catalog.DeviceID, out ISIPMonitorCore ownerMonitor)
                            && ownerMonitor.RemoteEndPoint != null)
                        {
                            // 部分设备（海康常见）把通道 ParentID 报成平台编码，平台编码并不在
                            // NodeMonitorService 里。此时按本次目录应答的 DeviceID（发起查询的注册设备）认父，
                            // 否则通道节点的 ParentDeviceId 永远匹配不上，父设备换端口后通道仍用旧地址。
                            parentId = catalog.DeviceID;
                            monitorEP = ownerMonitor.RemoteEndPoint;
                        }

                        if (_nodeMonitorService.TryGetValue(catalogItem.DeviceID, out ISIPMonitorCore existedMonitor))
                        {
                            // 已存在（重复上报目录）：只跟随父设备刷新终点，不重建节点
                            if (existedMonitor != null)
                            {
                                // 目录里偶尔会漏报 ParentID：保留上一次已解析出的父设备，
                                // 否则通道终点不再跟随父设备刷新（换端口后又回到 408）。
                                if (parentId != null) { existedMonitor.ParentDeviceId = parentId; }
                                if (parentId != null) { existedMonitor.RemoteEndPoint = monitorEP; }
                            }
                            return;
                        }

                        var newMonitor = new SIPMonitorCore(this, _transport, _sipAccountStorage)
                        {
                            RemoteEndPoint = monitorEP,
                            DeviceId = catalogItem.DeviceID,
                            ParentDeviceId = parentId
                        };
                        if (_nodeMonitorService.TryAdd(catalogItem.DeviceID, newMonitor))
                        {
                            // 上次进程遗留的点播会话，设备侧还挂着：补发 BYE 释放，避免新点播被拒
                            newMonitor.RestorePendingSessions();
                        }
                        logger.Debug("CatalogHandle: nodeMonitorService.Count=" + _nodeMonitorService.Count);
                        logger.Debug("CatalogHandle: nodeMonitorService.TryAdd DeviceId=" + catalogItem.DeviceID);
                    }
                    //   CommandType cmdType = i == 0 ? CommandType.Play : CommandType.Playback;
                });

                OnCatalogReceived?.Invoke(catalog);
            }
            catch (Exception ex)
            {
                logger.Warn("CatalogHandle Exception: " + ex.Message);
            }
        }

        /// <summary>
        /// 心跳消息处理
        /// </summary>
        /// <param name="localEP">本地终结点</param>
        /// <param name="remoteEP">远程终结点</param>
        /// <param name="request">sip请求</param>
        /// <param name="keepAlive">心跳结构体</param>
        private void KeepaliveHandle(SIPEndPoint localEP, SIPEndPoint remoteEP, SIPRequest request, KeepAlive keepAlive)
        {
            //SendResponse(localEP, remoteEP, request);
            OnSIPServiceChange(remoteEP.ToHost(), ServiceStatus.Complete);
            // 心跳也覆盖更新映射：设备换端口 / 端口被别的设备复用时能自愈
            UpdateRemoteTransEP(remoteEP.ToHost(), keepAlive.DeviceID);
            // 心跳兜底：服务重启后设备可能几十分钟才重新 REGISTER，这里保证状态/控制接口可用
            EnsureNodeMonitor(keepAlive.DeviceID, remoteEP);
            //if (!_subscribe)
            //{
            //    DeviceCatalogSubscribe(remoteEP, request.Header.From.FromURI.User);
            //}
            OnKeepaliveReceived?.Invoke(remoteEP, keepAlive, request.Header.From.FromURI.User);
            // _subscribe = true;
            // 心跳内容基本恒定：仅在 Status 变化时输出，避免每 60 秒一条的日志刷屏
            if (!_lastKeepAliveStatus.TryGetValue(keepAlive.DeviceID, out string lastStatus)
                || !string.Equals(lastStatus, keepAlive.Status, StringComparison.Ordinal))
            {
                _lastKeepAliveStatus[keepAlive.DeviceID] = keepAlive.Status;
                logger.Debug("KeepAlive:" + remoteEP.ToHost() + "=====DevID:" + keepAlive.DeviceID + "=====Status:" + keepAlive.Status + "=====SN:" + keepAlive.SN);
            }
        }

        /// <summary>
        /// 录像查询消息处理
        /// </summary>
        /// <param name="localSIPEndPoint">本地终结点</param>
        /// <param name="remoteEndPoint">远程终结点</param>
        /// <param name="response">sip响应</param>
        /// <param name="record">录像xml结构体</param>
        private void RecordInfoHandle(SIPEndPoint localEP, SIPEndPoint remoteEP, SIPRequest request, RecordInfo record)
        {

            // 响应的 DeviceID 可能是通道编码（NVR 的录像项归属通道），而节点表中只有注册设备 /
            // 已注册的通道：用 TryGetValue 防 KeyNotFoundException，避免异常阻断 OnRecordInfoReceived。
            if (_nodeMonitorService.TryGetValue(record.DeviceID, out var monitor))
            {
                monitor.RecordQueryTotal(record.SumNum);
            }
            if (OnRecordInfoReceived != null && record.RecordItems != null)
            {
                OnRecordInfoReceived(record);
            }
        }

        /// <summary>
        /// Message消息处理
        /// </summary>
        /// <param name="localEP">本地终结点</param>
        /// <param name="remoteEP">远程终结点</param>
        /// <param name="request">sip请求</param>
        private void MessageHandle(SIPEndPoint localEP, SIPEndPoint remoteEP, SIPRequest request)
        {
            SendResponse(localEP, remoteEP, request);

            //心跳消息
            KeepAlive keepAlive = KeepAlive.Instance.Read(request.Body);
            if (keepAlive != null && keepAlive.CmdType == CommandType.Keepalive)
            {
                KeepaliveHandle(localEP, remoteEP, request, keepAlive);
                return;
            }


            //设备目录
            Catalog catalog = Catalog.Instance.Read(request.Body);
            if (catalog != null && catalog.CmdType == CommandType.Catalog)
            {
                CatalogHandle(localEP, remoteEP, request, catalog);
                return;
            }

            //录像查询
            RecordInfo record = RecordInfo.Instance.Read(request.Body);
            if (record != null && record.CmdType == CommandType.RecordInfo)
            {
                RecordInfoHandle(localEP, remoteEP, request, record);
                return;
            }

            //媒体通知
            MediaStatus mediaStatus = MediaStatus.Instance.Read(request.Body);
            if (mediaStatus != null && mediaStatus.CmdType == CommandType.MediaStatus)
            {
                // From 可能是通道编码，服务重启后通道节点也可能还没建：
                // 直接索引会抛 KeyNotFoundException，且会中断下面的会话清理通知。
                string mediaFrom = request.Header.From == null ? null : request.Header.From.FromURI.User;
                if (!string.IsNullOrEmpty(mediaFrom)
                    && _nodeMonitorService.TryGetValue(mediaFrom, out ISIPMonitorCore mediaMonitor)
                    && mediaMonitor != null)
                {
                    mediaMonitor.ByeVideoReq();
                }
                else
                {
                    logger.Warn("MediaStatus: 找不到对应节点，跳过本地 BYE 清理: " + mediaFrom);
                }
                // 设备结束推流（实时/回放/下载）：通知平台清理会话复用缓存与保活表。
                // MediaStatus 没有 SessionID 字段，按整设备清理。
                OnLiveSessionClosed?.Invoke(mediaFrom, null);
                //取值121表示历史媒体文件发送结束（回放结束/下载结束）
                //NotifyType未找到相关文档标明所有该类型值，暂时只处理121
                if (mediaStatus.NotifyType.Equals("121"))
                {
                    OnMediaStatusReceived?.Invoke(remoteEP, mediaStatus);
                }
                return;
            }

            //设备状态查询
            DeviceStatus deviceStatus = DeviceStatus.Instance.Read(request.Body);
            if (deviceStatus != null && deviceStatus.CmdType == CommandType.DeviceStatus)
            {
                OnDeviceStatusReceived?.Invoke(remoteEP, deviceStatus);
                return;
            }

            //设备信息查询
            DeviceInfo deviceInfo = DeviceInfo.Instance.Read(request.Body);
            if (deviceInfo != null && deviceInfo.CmdType == CommandType.DeviceInfo)
            {
                OnDeviceInfoReceived?.Invoke(remoteEP, deviceInfo);
                return;
            }

            //设备配置查询
            DeviceConfigDownload devDownload = DeviceConfigDownload.Instance.Read(request.Body);
            if (devDownload != null && devDownload.CmdType == CommandType.ConfigDownload)
            {
                OnDeviceConfigDownloadReceived?.Invoke(remoteEP, devDownload);
            }

            //预置位查询
            PresetInfo preset = PresetInfo.Instance.Read(request.Body);
            if (preset != null && preset.CmdType == CommandType.PresetQuery)
            {
                OnPresetQueryReceived?.Invoke(remoteEP, preset);
            }

            //报警通知
            Alarm alarm = Alarm.Instance.Read(request.Body);
            if (alarm != null && alarm.CmdType == CommandType.Alarm)//单兵上报经纬度
            {
                OnAlarmReceived?.Invoke(alarm);
            }

            //移动设备位置数据通知（GB28181 中设备用 MESSAGE 承载 <Notify><CmdType>MobilePosition</CmdType>）
            MobilePositionNotify mobilePosition = MobilePositionNotify.Instance.Read(request.Body);
            if (mobilePosition != null && mobilePosition.CmdType == CommandType.MobilePosition)
            {
                OnMobilePositionReceived?.Invoke(remoteEP, mobilePosition);
            }
        }

        /// <summary>
        /// 目录订阅通知消息处理
        /// </summary>
        /// <param name="localEP">本地终结点</param>
        /// <param name="remoteEP">远程终结点</param>
        /// <param name="request">sip请求</param>
        private void NotifyHandle(SIPEndPoint localEP, SIPEndPoint remoteEP, SIPRequest request)
        {
            SendResponse(localEP, remoteEP, request);
            //目录推送通知
            NotifyCatalog notify = NotifyCatalog.Instance.Read(request.Body);
            if (notify != null && notify.CmdType == CommandType.Catalog)  //设备目录
            {
                OnNotifyCatalogReceived?.Invoke(notify);
            }

            //语音广播通知
            VoiceBroadcastNotify voice = VoiceBroadcastNotify.Instance.Read(request.Body);
            if (voice != null && voice.CmdType == CommandType.Broadcast)    //语音广播
            {
                OnVoiceBroadcaseReceived?.Invoke(voice);
            }

            //移动设备位置数据通知（CmdType = MobilePosition，设备按订阅周期上报）
            MobilePositionNotify position = MobilePositionNotify.Instance.Read(request.Body);
            if (position != null && position.CmdType == CommandType.MobilePosition)
            {
                OnMobilePositionReceived?.Invoke(remoteEP, position);
            }


        }

        /// <summary>
        /// 发送sip响应消息
        /// </summary>
        /// <param name="localEP">本地终结点</param>
        /// <param name="remoteEP">远程终结点</param>
        /// <param name="request">sip请求</param>
        private void SendResponse(SIPEndPoint localEP, SIPEndPoint remoteEP, SIPRequest request)
        {
            if (_serviceState == ServiceStatus.Wait)
            {
                OnSIPServiceChange(remoteEP.ToHost(), ServiceStatus.Wait);
                return;
            }
            SIPResponse res = GetResponse(localEP, remoteEP, SIPResponseStatusCodesEnum.Ok, "", request);
            _transport.SendResponse(res);
        }

        /// <summary>
        /// 发送sip请求消息
        /// </summary>
        /// <param name="remoteEP">远程终结点</param>
        /// <param name="request">sip请求</param>
        public void SendRequest(SIPEndPoint remoteEP, SIPRequest request)
        {
            if (_serviceState == ServiceStatus.Wait)
            {
                OnSIPServiceChange(remoteEP.ToHost(), ServiceStatus.Wait);
                return;
            }
            try
            {
                DeviceCommRegistry.RecordOutbound(remoteEP.ToHost(), request.Method.ToString(), request.Body);
            }
            catch (Exception ex)
            {
                logger.Warn("DeviceCommRegistry.RecordOutbound: " + ex.Message);
            }
            _transport.SendRequest(remoteEP, request);
        }

        /// <summary>
        /// 发送可靠的sip请求消息
        /// </summary>
        /// <param name="remoteEP">远程终结点</param>
        /// <param name="request">sip请求消息</param>
        public void SendReliableRequest(SIPEndPoint remoteEP, SIPRequest request)
        {
            if (_serviceState == ServiceStatus.Wait)
            {
                OnSIPServiceChange(remoteEP.ToHost(), ServiceStatus.Wait);
                return;
            }
            try
            {
                DeviceCommRegistry.RecordOutbound(remoteEP.ToHost(), request.Method.ToString(), request.Body);
            }
            catch (Exception ex)
            {
                logger.Warn("DeviceCommRegistry.RecordOutbound: " + ex.Message);
            }
            var transaction = _transport.CreateUASTransaction(request, remoteEP, LocalEP, null);
            transaction.TransactionStateChanged += Trans_TransactionStateChanged;
            transaction.SendReliableRequest();
        }

        private void Trans_TransactionStateChanged(SIPTransaction transaction)
        {
            AddMessageResponse(transaction.LocalSIPEndPoint, transaction.RemoteEndPoint, transaction.TransactionFinalResponse);
        }
        #endregion

        #region SDP消息处理

        public string GetReceiveIP(string sdpStr)
        {
            string[] sdpLines = sdpStr.Split('\n');

            var targetLine = sdpLines.FirstOrDefault(line => line.Trim().StartsWith("c="));

            if (targetLine != null)
            {
                var conn = SDPConnectionInformation.ParseConnectionInformation(targetLine);
                return conn.ConnectionAddress;
            }
            return null;
        }

        /// <summary>
        /// 从 SDP 里取 SSRC：GB28181 用 y= 行（10 位十进制）。
        /// 设备的 200 OK 里通常带这个值，流媒体服务器（ZLM）用它做流名。
        /// </summary>
        public uint GetSSRC(string sdpStr)
        {
            if (string.IsNullOrEmpty(sdpStr)) { return 0; }
            foreach (var raw in sdpStr.Replace("\r", "").Split('\n'))
            {
                var line = raw.Trim();
                if (!line.StartsWith("y=")) { continue; }
                uint ssrc;
                if (uint.TryParse(line.Substring(2).Trim(), out ssrc))
                {
                    return ssrc;
                }
            }
            return 0;
        }

        /// <summary>
        /// 从 SDP 里取媒体源描述 f= 行（GB/T 28181 下载/回放 SDP 完整性要求）。
        /// 未找到返回 null；值原样返回，供排障与上层按需解析。
        /// </summary>
        public string GetMediaSource(string sdpStr)
        {
            if (string.IsNullOrEmpty(sdpStr)) { return null; }
            foreach (var raw in sdpStr.Replace("\r", "").Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("f="))
                {
                    return line.Substring(2).Trim();
                }
            }
            return null;
        }

        /// <summary>
        /// 从 SDP 的 m= 行解析媒体格式 payload 列表（如 [96,98,99]；只取第一个媒体行）。
        /// 用于记录设备实际协商出的编码格式（H.264/H.265 等），供流媒体/播放侧选择。
        /// </summary>
        public List<int> GetMediaFormats(string sdpStr)
        {
            var list = new List<int>();
            if (string.IsNullOrEmpty(sdpStr)) { return list; }
            foreach (var raw in sdpStr.Replace("\r", "").Split('\n'))
            {
                var line = raw.Trim();
                if (!line.StartsWith("m=")) { continue; }
                string[] parts = line.Substring(2).Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string p in parts)
                {
                    if (int.TryParse(p, out int id))
                    {
                        list.Add(id);
                    }
                }
                break; // 只取第一个媒体行（视频）
            }
            return list;
        }

        /// <summary>
        /// 获取接收方端口号码
        /// </summary>
        /// <param name="sdpStr">SDP</param>
        /// <returns></returns>
        public int GetReceivePort(string sdpStr, SDPMediaTypesEnum mediaType)
        {
            string[] sdpLines = sdpStr.Split('\n');

            foreach (var line in sdpLines)
            {
                if (line.Trim().StartsWith("m="))
                {
                    Match mediaMatch = Regex.Match(line.Substring(2).Trim(), @"(?<type>\w+)\s+(?<port>\d+)\s+(?<transport>\S+)\s+(?<formats>.*)$");
                    if (mediaMatch.Success)
                    {
                        SDPMediaAnnouncement announcement = new SDPMediaAnnouncement
                        {
                            Media = SDPMediaTypes.GetSDPMediaType(mediaMatch.Result("${type}"))
                        };
                        Int32.TryParse(mediaMatch.Result("${port}"), out announcement.Port);
                        announcement.Transport = mediaMatch.Result("${transport}");
                        announcement.ParseMediaFormats(mediaMatch.Result("${formats}"));
                        if (announcement.Media != mediaType)
                        {
                            continue;
                        }
                        return announcement.Port;
                    }
                }
            }
            return 0;
        }


        private CommandType GetCmdTypeFromSDP(string body)
        {

            var targetCmdType = CommandType.Unknown;
            var textLines = body.Replace("\r", "").Split('\n');

            foreach (var item in textLines)
            {
                var values = item.Split('=');
                if (values.Contains("s"))
                {
                    var tmpstr = values[1].ToLower();
                    if (tmpstr.Contains("back"))
                    {
                        targetCmdType = CommandType.Playback;
                    }
                    else if (tmpstr.Contains("play") || tmpstr.Contains("ipc"))
                    {
                        targetCmdType = CommandType.Play;
                    }

                }
                else if (values.Contains("t"))
                {
                    if (values[1].Replace(" ", "") == "00")
                    {
                        targetCmdType = CommandType.Play;
                    }
                    else
                    {
                        targetCmdType = CommandType.Playback;
                    }
                }
            }
            return targetCmdType;
        }

        /// <summary>
        /// 获取SDP协议中SessionName字段值
        /// </summary>
        /// <param name="body">SDP文本</param>
        /// <returns></returns>
        private string GetSessionName(string body)
        {
            var textLines = body.Replace("\r", "").Split('\n');
            var targetline = textLines.FirstOrDefault(item =>
             {
                 var values = item.Split('=');
                 var tmpstr = values[1].ToLower();
                 return tmpstr.Contains("play") || tmpstr.Contains("download") || tmpstr.Contains("ipc");
             });
            return targetline?.Replace(" ", "");
        }
        #endregion

        #region 响应消息
        private SIPResponse GetResponse(SIPEndPoint localSIPEndPoint, SIPEndPoint remoteEndPoint, SIPResponseStatusCodesEnum responseCode, string reasonPhrase, SIPRequest request)
        {
            try
            {
                //SIPResponse response = new SIPResponse(responseCode, reasonPhrase, localSIPEndPoint);
                var response = new SIPResponse(responseCode, reasonPhrase);

                // 入参可能为 null：响应生成失败会导致入站消息体永远不会被解析，
                // 因此这里全部做兜底并打印告警，便于定位到底哪个成员为空。
                if (localSIPEndPoint == null)
                {
                    logger.Warn("GetResponse: localSIPEndPoint 为空，回退使用 remoteEndPoint");
                    localSIPEndPoint = remoteEndPoint;
                }
                SIPSchemesEnum sipScheme = (localSIPEndPoint.Protocol == SIPProtocolsEnum.tls) ? SIPSchemesEnum.sips : SIPSchemesEnum.sip;

                SIPFromHeader from;
                SIPToHeader to;
                int reqCSeq;
                string reqCallId;
                SIPMethodsEnum reqCSeqMethod;
                SIPViaSet reqVias;

                if (request.Header == null)
                {
                    logger.Warn("GetResponse: request.Header 为空，使用兜底头构造响应（method=" + request.Method + "，uri=" + request.URI + "）");
                    from = new SIPFromHeader(null, new SIPURI(sipScheme, localSIPEndPoint), CallProperties.CreateNewTag());
                    to = new SIPToHeader(null, new SIPURI(sipScheme, localSIPEndPoint), null);
                    reqCSeq = 1;
                    reqCallId = CallProperties.CreateNewCallId();
                    reqCSeqMethod = request.Method;
                    reqVias = new SIPViaSet();
                }
                else
                {
                    from = request.Header.From;
                    if (from == null)
                    {
                        logger.Warn("GetResponse: request.Header.From 为空，使用兜底 From");
                        from = new SIPFromHeader(null, new SIPURI(sipScheme, localSIPEndPoint), CallProperties.CreateNewTag());
                    }
                    else if (from.FromTag == null)
                    {
                        from.FromTag = CallProperties.CreateNewTag();
                    }

                    to = request.Header.To;
                    if (to == null)
                    {
                        logger.Warn("GetResponse: request.Header.To 为空，使用兜底 To");
                        to = new SIPToHeader(null, new SIPURI(sipScheme, localSIPEndPoint), null);
                    }

                    reqCSeq = request.Header.CSeq;
                    reqCallId = string.IsNullOrEmpty(request.Header.CallId) ? CallProperties.CreateNewCallId() : request.Header.CallId;
                    reqCSeqMethod = request.Header.CSeqMethod;
                    reqVias = request.Header.Vias ?? new SIPViaSet();
                }

                response.Header = new SIPHeader(from, to, reqCSeq, reqCallId)
                {
                    CSeqMethod = reqCSeqMethod,
                    Vias = reqVias,
                    Server = GBSIPConstants.SIP_SERVER_STRING,
                    CSeq = reqCSeq
                };

                if (response.Header.To.ToTag == null || response.Header.To.ToTag.Trim().Length == 0)
                {
                    response.Header.To.ToTag = CallProperties.CreateNewTag();
                }

                // 本文件命名空间在 GB28181 下，`new SIPHeader(...)` 实际构造的是派生类 GB28181.SIPHeader，
                // 它的 Vias/From/To 是独立字段；而 SIPResponse.Header 的静态类型是基类
                // SIPSorcery.SIP.SIPHeader，发送时读基类成员 → 为空 → 响应被丢弃
                // （设备收不到心跳 200 OK，EasyGBD 每 20 秒判注册失败并重注册）。
                // 这里把派生字段同步到基类成员。
                if (response.Header is GB28181.SIPHeader gbHeader)
                {
                    gbHeader.SyncToBaseHeader();
                }

                return response;
            }
            catch (Exception excp)
            {
                logger.Error("Exception SIPTransport GetResponse. " + excp.Message + " | stack: " + excp.StackTrace);
                throw;
            }
        }
        #endregion

        #region 目录查询/订阅
        /// <summary>
        /// 设备目录查询
        /// </summary>
        /// <param name="deviceId">目的设备编码</param>
        public void DeviceCatalogQuery()
        {
            lock (_remoteTransEPs)
            {
                foreach (var item in _remoteTransEPs)
                {
                    SIPEndPoint remoteEP = SIPEndPoint.ParseSIPEndPoint("udp:" + item.Key);
                    SIPRequest catalogReq = QueryItems(remoteEP, item.Value);
                    CatalogQuery catalog = new CatalogQuery()
                    {
                        CommandType = CommandType.Catalog,
                        DeviceID = item.Value,
                        SN = new Random().Next(1, ushort.MaxValue)
                    };
                    string xmlBody = CatalogQuery.Instance.Save<CatalogQuery>(catalog);
                    catalogReq.Body = xmlBody;
                    SendRequest(remoteEP, catalogReq);
                }
            }
        }

        /// <summary>
        /// 设备目录查询
        /// </summary>
        /// <param name="deviceId">目的设备编码</param>
        public void DeviceCatalogQuery(string deviceId)
        {
            lock (_remoteTransEPs)
            {
                foreach (var item in _remoteTransEPs)
                {
                    if (item.Value == deviceId)
                    {
                        SIPEndPoint remoteEP = SIPEndPoint.ParseSIPEndPoint("udp:" + item.Key);
                        SIPRequest catalogReq = QueryItems(remoteEP, item.Value);
                        CatalogQuery catalog = new CatalogQuery()
                        {
                            CommandType = CommandType.Catalog,
                            DeviceID = item.Value,
                            SN = new Random().Next(1, ushort.MaxValue)
                        };
                        string xmlBody = CatalogQuery.Instance.Save<CatalogQuery>(catalog);
                        catalogReq.Body = xmlBody;
                        SendRequest(remoteEP, catalogReq);
                    }
                }
            }
        }

        /// <summary>
        /// 查询设备目录请求
        /// </summary>
        /// <returns></returns>
        private SIPRequest QueryItems(SIPEndPoint remoteEndPoint, string remoteSIPId)
        {
            string fromTag = CallProperties.CreateNewTag();
            string toTag = CallProperties.CreateNewTag();
            int cSeq = CallHelpers.CreateNewCSeq();
            string callId = CallProperties.CreateNewCallId();

            SIPURI remoteUri = new SIPURI(remoteSIPId, remoteEndPoint.ToHost(), "");
            SIPURI localUri = new SIPURI(LocalSIPId, LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, fromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, null);
            SIPRequest catalogReq = _transport.GetRequest(SIPMethodsEnum.MESSAGE, remoteUri);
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

        /// <summary>
        /// 目录订阅
        /// </summary>
        /// <param name="deviceId">目的设备编码</param>
        public void DeviceCatalogSubscribe(string deviceId)
        {
            lock (_remoteTransEPs)
            {
                foreach (var item in _remoteTransEPs)
                {
                    if (item.Value == deviceId)
                    {
                        SIPEndPoint remoteEP = SIPEndPoint.ParseSIPEndPoint("udp:" + item.Key);
                        DeviceCatalogSubscribe(remoteEP, deviceId);
                    }
                }
            }
        }

        /// <summary>
        /// 目录订阅
        /// </summary>
        /// <param name="deviceId">目的设备编码</param>
        public void DeviceCatalogSubscribe(SIPEndPoint remoteEP, string remoteID)
        {
            DeviceCatalogSubscribe(remoteEP, remoteID, 60000);
        }

        /// <summary>
        /// 目录订阅 / 退订
        /// </summary>
        /// <param name="expires">订阅有效期（秒）；传 0 表示退订（RFC3265）</param>
        public void DeviceCatalogSubscribe(SIPEndPoint remoteEP, string remoteID, int expires)
        {
            SIPRequest catalogReq = SubscribeCatalog(remoteEP, remoteID, expires);
            CatalogQuery catalog = new CatalogQuery()
            {
                CommandType = CommandType.Catalog,
                DeviceID = remoteID,
                SN = new Random().Next(1, ushort.MaxValue)
                //,
                //StartTime = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
                //EndTime = DateTime.Now.AddYears(1).ToString("yyyy-MM-ddTHH:mm:ss")
            };
            string xmlBody = CatalogQuery.Instance.Save<CatalogQuery>(catalog);
            catalogReq.Body = xmlBody;
            SendRequest(remoteEP, catalogReq);
        }

        /// <summary>
        /// 目录订阅请求
        /// </summary>
        /// <param name="expires">订阅有效期（秒）；传 0 表示退订</param>
        /// <returns></returns>
        private SIPRequest SubscribeCatalog(SIPEndPoint remoteEndPoint, string remoteSIPId, int expires = 60000)
        {
            string fromTag = CallProperties.CreateNewTag();
            int cSeq = CallHelpers.CreateNewCSeq();
            string callId = CallProperties.CreateNewCallId();

            SIPURI remoteUri = new SIPURI(remoteSIPId, remoteEndPoint.ToHost(), "");
            SIPURI localUri = new SIPURI(LocalSIPId, LocalEP.ToHost(), "");
            SIPFromHeader from = new SIPFromHeader(null, localUri, fromTag);
            SIPToHeader to = new SIPToHeader(null, remoteUri, null);
            SIPRequest catalogReq = _transport.GetRequest(SIPMethodsEnum.SUBSCRIBE, remoteUri);

            catalogReq.Header.From = from;
            catalogReq.Header.Contact = new List<SIPContactHeader>
            {
                new SIPContactHeader(null, localUri)
            };
            catalogReq.Header.Allow = null;
            catalogReq.Header.To = to;
            catalogReq.Header.UserAgent = GBSIPConstants.SIP_USERAGENT_STRING;
            catalogReq.Header.Event = "Catalog";//"presence";//"Catalog;id=1894";
            catalogReq.Header.Expires = expires;
            catalogReq.Header.CSeq = cSeq;
            catalogReq.Header.CallId = callId;
            catalogReq.Header.ContentType = "application/MANSCDP+xml";//"Application/MANSCDP+xml"

            return catalogReq;
        }
        #endregion

        #region 移动设备位置数据订阅

        public void MobileDataSubscription(string devID)
        {
            lock (_remoteTransEPs)
            {
                foreach (var item in _remoteTransEPs)
                {
                    SIPEndPoint remoteEP = SIPEndPoint.ParseSIPEndPoint("udp:" + item.Key);
                    SIPRequest eventSubscribeReq = QueryItems(remoteEP, devID);
                    //eventSubscribeReq.Method = SIPMethodsEnum.SUBSCRIBE;
                    CatalogQuery catalog = new CatalogQuery()
                    {
                        CommandType = CommandType.MobilePosition,
                        DeviceID = devID,
                        SN = new Random().Next(1, ushort.MaxValue)
                    };
                    string xmlBody = CatalogQuery.Instance.Save<CatalogQuery>(catalog);
                    eventSubscribeReq.Body = xmlBody;
                    SendRequest(remoteEP, eventSubscribeReq);
                }
            }
        }

        #endregion

        #region 设置媒体流端口号
        /// <summary>
        /// 设置媒体(rtp/rtcp)端口号
        /// </summary>
        /// <returns></returns>
        public int[] SetMediaPort()
        {
            //int[] port = new int[] {10000,10001 };
            //return port;
            var inUseUDPPorts = (from p in IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners() where p.Port >= MEDIA_PORT_START select p.Port).OrderBy(x => x).ToList();

            int rtpPort = 0;
            int rtcpPort = 0;

            if (inUseUDPPorts.Count > 0)
            {
                // Find the first two available for the RTP socket.
                for (int index = MEDIA_PORT_START; index <= MEDIA_PORT_END; index++)
                {
                    if (!inUseUDPPorts.Contains(index))
                    {
                        rtpPort = index;
                        break;
                    }
                }

                // Find the next available for the control socket.
                for (int index = rtpPort + 1; index <= MEDIA_PORT_END; index++)
                {
                    if (!inUseUDPPorts.Contains(index))
                    {
                        rtcpPort = index;
                        break;
                    }
                }
            }
            else
            {
                rtpPort = MEDIA_PORT_START;
                rtcpPort = MEDIA_PORT_START + 1;
            }

            if (MEDIA_PORT_START >= MEDIA_PORT_END)
            {
                MEDIA_PORT_START = 10000;
            }
            MEDIA_PORT_START += 2;
            int[] mediaPort = new int[2];
            mediaPort[0] = rtpPort;
            mediaPort[1] = rtcpPort;
            return mediaPort;
        }
        #endregion
    }
}
