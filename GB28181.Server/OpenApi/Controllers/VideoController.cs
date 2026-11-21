using System;
using GB28181.Server.Data;
using GB28181.Server.OpenApi.Core;
using GB28181.Server.OpenApi.Models;
using GB28181.Server.Utils;
using GB28181.Servers;
using GB28181.Service;
using Microsoft.AspNetCore.Mvc;

namespace GB28181.Server.OpenApi.Controllers
{
    /// <summary>
    /// 视频会话 RESTful 接口（/open/api/video/*）。
    /// 对应 gRPC 服务 VideoSession（SSMediaSessionImpl）：实时点播、录像回放、录像下载、停止会话、回放控制、会话保活。
    /// 业务逻辑与 SSMediaSessionImpl 保持一致：门面 ISIPServiceDirector 下发 SIP 指令 + 轮询等待 + 超时兜底。
    /// </summary>
    [ApiController]
    [Route("open/api/video")]
    public class VideoController : ControllerBase
    {
        private readonly MediaEventSource _eventSource;
        private readonly ISIPServiceDirector _sipServiceDirector;

        public VideoController(MediaEventSource eventSource, ISIPServiceDirector sipServiceDirector)
        {
            _eventSource = eventSource;
            _sipServiceDirector = sipServiceDirector;
        }

        /// <summary>实时点播：向设备下发 INVITE 并协商媒体通道，返回媒体接收地址与会话信息。</summary>
        [HttpPost("live")]
        public RespResultData Live([FromBody] VideoLiveRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Gbid))
                {
                    return RespResult.Faild("缺少 gbid", ResponseCode.DATA_ERROR);
                }
                _eventSource?.FileLivePlayRequestEvent(null, null);

                // 设备必须先注册（在 NodeMonitorService 中可寻址），否则后续必然空引用
                var monitor = _sipServiceDirector.GetTargetMonitorService(req.Gbid);
                if (monitor == null)
                {
                    return RespResult.Faild("设备未注册或不可寻址: " + req.Gbid, ResponseCode.NOT_FOUND);
                }
                // 远端（经隧道/公网 NAT 接入）设备到不了平台内网地址，换成对外收流地址
                string recvIp = ResolveRecvIp(monitor.RemoteEndPoint == null ? null : monitor.RemoteEndPoint.ToHost(), req.Ipaddr);

                // 同一通道只向设备要一路流：已有存活会话时直接复用，不再发 INVITE。
                // 但复用前必须校验媒体接收地址：切换流媒体服务器/改收流端口后设备仍在往旧地址推流，
                // 复用会让新服务器上一路流都没有（表现为黑屏），此时结束旧会话重新协商。
                LiveSessionInfo live = _sipServiceDirector.ReserveLiveSession(req.Gbid, out bool canNegotiate);
                if (live != null)
                {
                    bool sameTarget = string.Equals(live.RecvIp ?? string.Empty, recvIp ?? string.Empty,
                                                    StringComparison.OrdinalIgnoreCase)
                                      && live.RecvPort == req.Port;
                    if (!sameTarget)
                    {
                        if (_sipServiceDirector.Stop(req.Gbid, live.SessionId))
                        {
                            PlaySessionRecorder.RecordStop(live.SessionId, "BYE");
                        }
                        _sipServiceDirector.RemoveLiveSession(req.Gbid, live.SessionId);
                        live = _sipServiceDirector.ReserveLiveSession(req.Gbid, out canNegotiate);
                    }
                    if (live != null)
                    {
                        return RespResult.Sucess(new
                        {
                            ipaddr = live.Ipaddr,
                            port = live.Port,
                            ssrc = live.Ssrc,
                            sessionid = live.SessionId,
                            sequence = live.Sequence,
                            status = new { code = 200, msg = "Reuse Existing Session" }
                        });
                    }
                }
                if (!canNegotiate)
                {
                    // 同通道另一个请求正在建立会话，等待超时：直接失败，避免重复要流
                    return RespResult.Faild("同通道会话正在建立中，请稍后重试: " + req.Gbid, "408");
                }

                var task = _sipServiceDirector.RealVideoReq(req.Gbid, new[] { req.Port }, recvIp, req.StreamProfile);
                if (task == null)
                {
                    _sipServiceDirector.AbortLiveSession(req.Gbid);
                    return RespResult.Faild("设备未应答或拒绝了点播请求（超时或回非 2xx，常见原因：超过最大并发路数）: " + req.Gbid, ResponseCode.NOT_FOUND);
                }

                // SIP 侧已在 WaitRequestResult 内限定超时，这里再兜一层
                task.Wait(TimeSpan.FromSeconds(25));
                if (task.IsFaulted || !task.IsCompleted)
                {
                    _sipServiceDirector.AbortLiveSession(req.Gbid);
                    return RespResult.Faild("等待设备响应失败或超时: " + req.Gbid, "408");
                }
                if (task.Result == null)
                {
                    // RealVideoReq 超时/回非 2xx 时返回 null（Task 本身是成功完成的）
                    _sipServiceDirector.AbortLiveSession(req.Gbid);
                    return RespResult.Faild("设备未应答点播请求（超时或回非 2xx）: " + req.Gbid, "408");
                }

                string mediaIp = task.Result.Item1;
                int mediaPort = task.Result.Item2;
                GB28181.SIPHeader sipHeader = task.Result.Item3;
                string sessionId = sipHeader == null ? "" : sipHeader.CallId;
                int sequence = sipHeader == null ? 0 : sipHeader.CSeq;
                // 设备 200 OK 里如果回了 y=SSRC，调用方可直接用它拼 ZLM 播放地址
                uint ssrc = _sipServiceDirector.GetSessionSsrc(req.Gbid);

                //add Video Session Alive
                TrackSession(req.Gbid, sessionId, "LIVE", mediaIp, mediaPort, ssrc);
                // 记住这一路会话，后续同通道点播直接复用（把占位替换为真实会话信息）
                _sipServiceDirector.CompleteLiveSession(req.Gbid, new LiveSessionInfo
                {
                    SessionId = sessionId,
                    Ipaddr = mediaIp,
                    Port = mediaPort,
                    Ssrc = ssrc,
                    Sequence = sequence,
                    LastUsed = DateTime.Now,
                    // 记下本次下发给设备的媒体接收地址，复用前据此判断是否需要重新协商
                    RecvIp = recvIp,
                    RecvPort = req.Port
                });
                return RespResult.Sucess(new
                {
                    ipaddr = mediaIp,
                    port = mediaPort,
                    ssrc,
                    sessionid = sessionId,
                    sequence,
                    status = new { code = 200, msg = "Request Successful!" }
                });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>录像回放：按指定时间段向设备下发回放 INVITE，返回媒体接收地址与会话信息。</summary>
        [HttpPost("playback")]
        public RespResultData Playback([FromBody] VideoPlaybackRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Gbid))
                {
                    return RespResult.Faild("缺少 gbid", ResponseCode.DATA_ERROR);
                }
                _eventSource?.FilePlaybackRequestEvent(null, null);

                var monitor = _sipServiceDirector.GetTargetMonitorService(req.Gbid);
                if (monitor == null)
                {
                    return RespResult.Faild("设备未注册或不可寻址: " + req.Gbid, ResponseCode.NOT_FOUND);
                }
                string recvIp = ResolveRecvIp(monitor.RemoteEndPoint == null ? null : monitor.RemoteEndPoint.ToHost(), req.Ipaddr);

                // 时间参数统一解析：既接受 Unix 秒，也接受日期时间字符串
                ulong beginSeconds, endSeconds;
                try
                {
                    beginSeconds = GbTimeHelper.ToUnixSeconds(req.BeginTime);
                    endSeconds = GbTimeHelper.ToUnixSeconds(req.EndTime);
                }
                catch (FormatException ex)
                {
                    return RespResult.Faild(ex.Message, ResponseCode.DATA_ERROR);
                }

                var task = _sipServiceDirector.BackVideoReq(
                    req.Gbid, new[] { req.Port }, recvIp, beginSeconds, endSeconds);
                if (task == null)
                {
                    return RespResult.Faild("回放请求未能发出: " + req.Gbid, ResponseCode.NOT_FOUND);
                }

                task.Wait(TimeSpan.FromSeconds(25));
                if (task.IsFaulted || !task.IsCompleted)
                {
                    return RespResult.Faild("等待设备响应失败或超时: " + req.Gbid, "408");
                }
                if (task.Result == null)
                {
                    return RespResult.Faild("设备未应答回放请求（超时或回非 2xx）: " + req.Gbid, "408");
                }

                string mediaIp = task.Result.Item1;
                int mediaPort = task.Result.Item2;
                GB28181.SIPHeader sipHeader = task.Result.Item3;
                string sessionId = sipHeader == null ? "" : sipHeader.CallId;
                int sequence = sipHeader == null ? 0 : sipHeader.CSeq;
                //add Video Session Alive
                TrackSession(req.Gbid, sessionId, "PLAYBACK", mediaIp, mediaPort, _sipServiceDirector.GetSessionSsrc(req.Gbid));
                return RespResult.Sucess(new
                {
                    ipaddr = mediaIp,
                    port = mediaPort,
                    sessionid = sessionId,
                    sequence,
                    status = new { code = 200, msg = "Request Successful!" }
                });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>录像下载：按指定时间段向设备下发下载 INVITE，媒体流由流媒体服务器接收落盘。</summary>
        [HttpPost("download")]
        public RespResultData Download([FromBody] VideoDownloadRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Gbid))
                {
                    return RespResult.Faild("缺少 gbid", ResponseCode.DATA_ERROR);
                }

                // 与回放同样的前置校验：设备必须已注册
                var monitor = _sipServiceDirector.GetTargetMonitorService(req.Gbid);
                if (monitor == null)
                {
                    return RespResult.Faild("设备未注册或不可寻址: " + req.Gbid, ResponseCode.NOT_FOUND);
                }
                string recvIp = ResolveRecvIp(monitor.RemoteEndPoint == null ? null : monitor.RemoteEndPoint.ToHost(), req.Ipaddr);

                // 时间参数统一解析：既接受 Unix 秒，也接受日期时间字符串
                DateTime beginTime, endTime;
                try
                {
                    beginTime = GbTimeHelper.ToLocalDateTime(req.BeginTime);
                    endTime = GbTimeHelper.ToLocalDateTime(req.EndTime);
                }
                catch (FormatException ex)
                {
                    return RespResult.Faild(ex.Message, ResponseCode.DATA_ERROR);
                }

                var task = _sipServiceDirector.VideoDownloadReq(
                    beginTime, endTime, req.Gbid, new[] { req.Port }, recvIp);
                if (task == null)
                {
                    return RespResult.Faild("下载请求未能发出: " + req.Gbid, ResponseCode.NOT_FOUND);
                }

                task.Wait(TimeSpan.FromSeconds(25));
                if (task.IsFaulted || !task.IsCompleted)
                {
                    return RespResult.Faild("等待设备响应失败或超时: " + req.Gbid, "408");
                }
                if (task.Result == null)
                {
                    return RespResult.Faild("设备未应答下载请求（超时或回非 2xx）: " + req.Gbid, "408");
                }

                string mediaIp = task.Result.Item1;
                int mediaPort = task.Result.Item2;
                GB28181.SIPHeader sipHeader = task.Result.Item3;
                string sessionId = sipHeader == null ? "" : sipHeader.CallId;
                int sequence = sipHeader == null ? 0 : sipHeader.CSeq;
                //add Video Session Alive
                TrackSession(req.Gbid, sessionId, "DOWNLOAD", mediaIp, mediaPort, _sipServiceDirector.GetSessionSsrc(req.Gbid));
                return RespResult.Sucess(new
                {
                    ipaddr = mediaIp,
                    port = mediaPort,
                    sessionid = sessionId,
                    sequence,
                    status = new { code = 200, msg = "Request Successful!" }
                });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>停止会话：按业务类型终止会话（0=实时，1=回放，2=下载）。</summary>
        [HttpPost("stop")]
        public RespResultData Stop([FromBody] VideoStopRequest req)
        {
            bool tf = false;
            try
            {
                // gbid / sessionid 是定位会话的必需参数
                if (req == null || string.IsNullOrWhiteSpace(req.Gbid))
                {
                    return RespResult.Faild("缺少 gbid", ResponseCode.DATA_ERROR);
                }
                if (string.IsNullOrWhiteSpace(req.Sessionid))
                {
                    return RespResult.Faild("缺少会话标识(sessionid)", ResponseCode.DATA_ERROR);
                }

                switch (req.BusinessType)
                {
                    case 1: // 回放：通过停止播放控制停止
                        tf = _sipServiceDirector.BackVideoStopPlayingControlReq(req.Gbid, req.Sessionid);
                        break;
                    case 2: // 下载与实时一样用 BYE 终止（会话由 CallId 定位）
                    default:
                        tf = _sipServiceDirector.Stop(req.Gbid, req.Sessionid);
                        break;
                }
                if (tf)
                {
                    // 只有真正停掉的会话才写结束标记；保活记录由 director 在 Stop 内摘除
                    PlaySessionRecorder.RecordStop(req.Sessionid, "BYE");
                    // 停掉的是当前复用的实时会话时，同步清掉缓存，下次点播才会重新协商
                    _sipServiceDirector.RemoveLiveSession(req.Gbid, req.Sessionid);
                }
                if (!tf)
                {
                    return RespResult.Faild("Stop Failed!", ResponseCode.NOT_FOUND);
                }
                return RespResult.Sucess(new { status = new { code = 200, msg = "Stop Successful!" } });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>回放控制：0=暂停，1=继续，2=定位，3=倍速；其余类型兜底走 BYE 停止。</summary>
        [HttpPost("playback-control")]
        public RespResultData PlaybackControl([FromBody] VideoPlaybackControlRequest req)
        {
            bool tf = false;
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Gbid))
                {
                    return RespResult.Faild("缺少 gbid", ResponseCode.DATA_ERROR);
                }
                if (string.IsNullOrWhiteSpace(req.Sessionid))
                {
                    return RespResult.Faild("缺少会话标识(sessionid)", ResponseCode.DATA_ERROR);
                }

                switch (req.PlaybackType)
                {
                    case 2: // 定位
                        tf = _sipServiceDirector.BackVideoPlayPositionControlReq(req.Gbid, req.Sessionid, req.StartTime);
                        break;
                    case 0: // 暂停
                        tf = _sipServiceDirector.BackVideoPauseControlReq(req.Gbid, req.Sessionid);
                        break;
                    case 1: // 继续
                        tf = _sipServiceDirector.BackVideoContinuePlayingControlReq(req.Gbid, req.Sessionid);
                        break;
                    case 3: // 倍速
                        tf = _sipServiceDirector.BackVideoPlaySpeedControlReq(req.Gbid, req.Sessionid, req.Scale);
                        break;
                    default:
                        tf = _sipServiceDirector.Stop(req.Gbid, req.Sessionid);
                        break;
                }
                if (!tf)
                {
                    return RespResult.Faild("PlaybackControl Failed!", ResponseCode.NOT_FOUND);
                }
                return RespResult.Sucess(new { status = new { code = 200, msg = "PlaybackControl Successful!" } });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>会话保活：刷新指定会话在保活列表中的心跳时间，避免会话被判定为超时。</summary>
        [HttpPost("keepalive")]
        public RespResultData KeepAlive([FromBody] VideoKeepAliveRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Gbid) || string.IsNullOrWhiteSpace(req.Sessionid))
                {
                    return RespResult.Faild("缺少 gbid 或 sessionid", ResponseCode.DATA_ERROR);
                }
                string key = req.Gbid + "," + req.Sessionid;
                // 只刷新已登记的会话：SetKeepAlive 只对已登记记录刷新，不会给任意传参凭空造一条保活记录
                if (_sipServiceDirector.ContainsKeepAlive(key))
                {
                    _sipServiceDirector.SetKeepAlive(key);
                }
                return RespResult.Sucess(new { status = new { code = 200, msg = "KeepAlive Successful!" } });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>点播成功后的登记：内存保活表 + 待落库的会话记录。</summary>
        private void TrackSession(string gbid, string sessionId, string businessType, string mediaIp, int mediaPort, uint ssrc)
        {
            if (string.IsNullOrEmpty(sessionId))
            {
                return;
            }
            _sipServiceDirector.SetKeepAlive(gbid + "," + sessionId, BusinessTypeOf(businessType));
            PlaySessionRecorder.RecordStart(gbid, sessionId, businessType, mediaIp, mediaPort, ssrc);
        }

        /// <summary>业务类型字符串 → 保活表用的数值（0=实时 1=回放 2=下载）</summary>
        private static int BusinessTypeOf(string businessType)
        {
            switch ((businessType ?? string.Empty).ToUpperInvariant())
            {
                case "PLAYBACK": return 1;
                case "DOWNLOAD": return 2;
                default: return 0;
            }
        }

        /// <summary>
        /// 下发给设备的 RTP 接收地址：同网段设备用调用方给的地址，
        /// 经隧道/公网 NAT 接入的设备改用流媒体服务器配置的对外地址。
        /// </summary>
        private static string ResolveRecvIp(string deviceHost, string requestedIp)
        {
            MediaServerDto server = MediaServerStore.GetActiveAsync().GetAwaiter().GetResult();
            string ip = RtpReceiveIp.Choose(server, requestedIp, deviceHost);
            GB28181.Logger4Net.LogManager.GetLogger("OpenApi").Debug("ResolveRecvIp: deviceHost=" + (deviceHost ?? "<null>")
                + ", requested=" + requestedIp
                + ", external=" + (server == null ? "<null>" : server.ExternalMediaIp)
                + " => " + ip);
            return ip;
        }
    }

    // ============================================================ 请求 DTO

    /// <summary>实时点播请求（字段沿用 proto StartLiveRequest：gbid/ipaddr/port/trans_proto）。</summary>
    public class VideoLiveRequest
    {
        public string Gbid { get; set; }
        public string Ipaddr { get; set; }
        public int Port { get; set; }
        public int TransProto { get; set; }
        /// <summary>码流类型：0=主码流，1=子码流（SDP 下发 a=streamprofile / a=streamnumber）</summary>
        public int StreamProfile { get; set; }
    }

    /// <summary>录像回放请求（字段沿用 proto StartPlaybackRequest：gbid/ipaddr/port/begin_time/end_time）。</summary>
    public class VideoPlaybackRequest
    {
        public string Gbid { get; set; }
        public string Ipaddr { get; set; }
        public int Port { get; set; }
        public string BeginTime { get; set; }
        public string EndTime { get; set; }
        public int TransProto { get; set; }
    }

    /// <summary>录像下载请求（字段沿用 proto StartDownloadRequest）。</summary>
    public class VideoDownloadRequest
    {
        public string Gbid { get; set; }
        public string Ipaddr { get; set; }
        public int Port { get; set; }
        public string BeginTime { get; set; }
        public string EndTime { get; set; }
        public int TransProto { get; set; }
    }

    /// <summary>停止会话请求（business_type：0=实时，1=回放，2=下载）。</summary>
    public class VideoStopRequest
    {
        public string Gbid { get; set; }
        public string Sessionid { get; set; }
        public int BusinessType { get; set; }
    }

    /// <summary>回放控制请求（playback_type：0=暂停，1=继续，2=定位，3=倍速）。</summary>
    public class VideoPlaybackControlRequest
    {
        public string Gbid { get; set; }
        public string Sessionid { get; set; }
        public int PlaybackType { get; set; }
        public float Scale { get; set; }
        public long StartTime { get; set; }
    }

    /// <summary>会话保活请求。</summary>
    public class VideoKeepAliveRequest
    {
        public string Gbid { get; set; }
        public string Sessionid { get; set; }
    }
}
