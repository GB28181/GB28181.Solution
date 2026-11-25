using System;
using GB28181.Server.Data;
using GB28181.Server.OpenApi.Core;
using GB28181.Server.OpenApi.Models;
using GB28181.Server.OpenApi.Services;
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

                // 统一入口：能复用已有会话就直接返回，否则向设备发 INVITE 并登记。
                // 与 gRPC / 智能分析入口共用 LiveStreamProvider，避免多份实现行为走样。
                LiveStreamProvider.LiveStreamResult stream = LiveStreamProvider.Acquire(
                    _sipServiceDirector, req.Gbid, recvIp, req.Port, req.StreamProfile);
                if (!stream.Success)
                {
                    return RespResult.Faild(stream.Message, stream.ErrorCode.ToString());
                }
                return RespResult.Sucess(new
                {
                    ipaddr = stream.Ipaddr,
                    port = stream.Port,
                    ssrc = stream.Ssrc,
                    sessionid = stream.SessionId,
                    sequence = stream.Sequence,
                    status = new { code = 200, msg = stream.Message }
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
