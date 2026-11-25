using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Server.Data;
using GB28181.Server.OpenApi.Services;
using GB28181.Servers;
using GB28181.Server.Utils;
using Grpc.Core;

namespace GB28181.Service.Protos.Video
{
        /// <summary>
        /// <para>实现类：<c>VideoSession</c> 服务（对应 VideoControl.proto），负责实时点播、录像回放、录像下载、停止会话、回放控制、会话保活。</para>
        /// <para>作用：接收 gRPC/HTTP 请求，转交门面 <c>ISIPServiceDirector</c> 向底层 GB28181 设备下发 SIP 指令并返回结果。</para>
        /// <para>依赖：<c>ISIPServiceDirector</c> 服务门面；<c>MediaEventSource</c> 事件源（上报点播/回放事件）。</para>
        /// </summary>
        public class SSMediaSessionImpl : VideoSession.VideoSessionBase
        {
        private static ILog logger = LogManager.GetLogger("RpcServer");
        private MediaEventSource _eventSource = null;
        private ISIPServiceDirector _sipServiceDirector = null;

        public SSMediaSessionImpl(MediaEventSource eventSource, ISIPServiceDirector sipServiceDirector)
        {
            _eventSource = eventSource;
            _sipServiceDirector = sipServiceDirector;
        }

        /// <summary>
        /// <para>接口：<c>VideoSession/KeepAlive</c> —— 会话保活（REST: POST /v1/VideoSession/KeepAlive）</para>
        /// <para>作用：刷新指定会话在 <c>VideoSessionAlive</c> 保活列表中的心跳时间，避免会话被判定为超时。</para>
        /// <para>入参：gbid 设备/通道编码；hdr.sessionid 会话标识（以 gbid,sessionid 组合键匹配）。</para>
        /// <para>返回：KeepAliveReply；status.code=200 成功，msg=KeepAlive Successful!。</para>
        /// </summary>
        public override Task<KeepAliveReply> KeepAlive(KeepAliveRequest request, ServerCallContext context)
        {
            string key = request.Gbid + "," + (request.Hdr == null ? "" : request.Hdr.Sessionid);
            // 只刷新已登记的会话：SetKeepAlive 只对已登记记录刷新，不会给任意传参凭空造一条保活记录
            if (_sipServiceDirector.ContainsKeepAlive(key))
            {
                _sipServiceDirector.SetKeepAlive(key);
            }
            else
            {
                logger.Warn("KeepAlive: 会话未登记: " + key);
            }
            var keepAliveReply = new KeepAliveReply()
            {
                Status = new Status()
                {
                    Code = 200,
                    Msg = "KeepAlive Successful!"
                }
            };
            return Task.FromResult(keepAliveReply);
        }

        /// <summary>
        /// <para>接口：<c>VideoSession/StartLive</c> —— 实时点播（REST: POST /v1/VideoSession/StartLive）</para>
        /// <para>作用：向设备下发 INVITE 并协商媒体通道，返回媒体接收地址与会话信息；成功后将会话加入 VideoSessionAlive 保活列表。</para>
        /// <para>入参：gbid 设备/通道编码；ipaddr/port 媒体接收地址；trans_proto 传输协议（0=TCP，1=UDP）。</para>
        /// <para>返回：StartLiveReply；status.code=200 成功并返回 ipaddr/port/hdr；失败时 status.msg 给出原因（404 设备未注册或点播请求未发出、408 等待设备响应超时（上限 25 秒）、异常时 code=0 且 msg=异常信息）。</para>
        /// </summary>
        public override Task<StartLiveReply> StartLive(StartLiveRequest request, ServerCallContext context)
        {
            try
            {
                logger.Debug("StartLive: request=" + request.ToString());
                _eventSource?.FileLivePlayRequestEvent(request, context);

                // 设备必须先注册（在 NodeMonitorService 中可寻址），否则后续必然空引用
                if (_sipServiceDirector.GetTargetMonitorService(request.Gbid) == null)
                {
                    logger.Warn("StartLive: 设备未注册或不可寻址: " + request.Gbid);
                    return Task.FromResult(new StartLiveReply
                    {
                        Status = new Status { Code = 404, Msg = "设备未注册或不可寻址: " + request.Gbid }
                    });
                }

                // 统一入口：能复用已有会话就直接返回，否则向设备发 INVITE 并登记。
                // gRPC / REST / 智能分析各点播入口共用 LiveStreamProvider，避免多份实现行为走样。
                LiveStreamProvider.LiveStreamResult stream = LiveStreamProvider.Acquire(
                    _sipServiceDirector, request.Gbid, request.Ipaddr, request.Port, request.StreamProfile,
                    text => logger.Info("StartLive: " + text));
                if (!stream.Success)
                {
                    logger.Warn("StartLive: " + stream.Message);
                    return Task.FromResult(new StartLiveReply
                    {
                        Status = new Status { Code = stream.ErrorCode, Msg = stream.Message }
                    });
                }
                var resReply = new StartLiveReply
                {
                    Ipaddr = stream.Ipaddr,
                    Port = stream.Port,
                    Ssrc = stream.Ssrc,
                    Hdr = new Header { Sessionid = stream.SessionId, Sequence = stream.Sequence },
                    Status = new Status { Code = 200, Msg = stream.Message }
                };
                logger.Debug("StartLive: resReply=" + resReply.ToString());
                return Task.FromResult(resReply);
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC StartLive: " + ex.Message);
                var resReply = new StartLiveReply()
                {
                    Status = new Status()
                    {
                        Msg = ex.Message
                    }
                };
                return Task.FromResult(resReply);
            }
        }

        /// <summary>
        /// <para>接口：<c>VideoSession/StartPlayback</c> —— 录像回放（REST: POST /v1/VideoSession/StartPlayback）</para>
        /// <para>作用：按指定时间段向设备下发回放 INVITE，返回媒体接收地址与会话信息；成功后将会话加入 VideoSessionAlive 保活列表。</para>
        /// <para>入参：gbid 设备/通道编码；begin_time/end_time 回放时间段（支持 Unix 秒或日期时间字符串）；ipaddr/port 媒体接收地址；trans_proto 传输协议。</para>
        /// <para>返回：StartPlaybackReply；status.code=200 成功并返回 ipaddr/port/hdr；失败时 status.msg 给出原因（400 时间参数不合法、404 设备未注册或回放请求未发出、408 等待设备响应超时（上限 25 秒）、异常时 code=0）。</para>
        /// </summary>
        public override Task<StartPlaybackReply> StartPlayback(StartPlaybackRequest request, ServerCallContext context)
        {
            try
            {
                logger.Debug("StartPlayback: request=" + request.ToString());
                _eventSource?.FilePlaybackRequestEvent(request, context);

                if (_sipServiceDirector.GetTargetMonitorService(request.Gbid) == null)
                {
                    logger.Warn("StartPlayback: 设备未注册或不可寻址: " + request.Gbid);
                    return Task.FromResult(new StartPlaybackReply
                    {
                        Status = new Status { Code = 404, Msg = "设备未注册或不可寻址: " + request.Gbid }
                    });
                }

                // 时间参数统一解析：既接受 Unix 秒，也接受日期时间字符串
                ulong beginSeconds, endSeconds;
                try
                {
                    beginSeconds = GbTimeHelper.ToUnixSeconds(request.BeginTime);
                    endSeconds = GbTimeHelper.ToUnixSeconds(request.EndTime);
                }
                catch (FormatException ex)
                {
                    logger.Warn("StartPlayback: 时间参数不合法: " + ex.Message);
                    return Task.FromResult(new StartPlaybackReply
                    {
                        Status = new Status { Code = 400, Msg = ex.Message }
                    });
                }

                var reqeustProcessResult = _sipServiceDirector.BackVideoReq(
                    request.Gbid, new int[] { request.Port }, request.Ipaddr, beginSeconds, endSeconds);
                if (reqeustProcessResult == null)
                {
                    return Task.FromResult(new StartPlaybackReply
                    {
                        Status = new Status { Code = 404, Msg = "回放请求未能发出: " + request.Gbid }
                    });
                }

                reqeustProcessResult.Wait(System.TimeSpan.FromSeconds(25));
                if (reqeustProcessResult.IsFaulted || !reqeustProcessResult.IsCompleted)
                {
                    logger.Warn("StartPlayback: 等待设备响应失败或超时: " + request.Gbid);
                    return Task.FromResult(new StartPlaybackReply
                    {
                        Status = new Status { Code = 408, Msg = "等待设备响应失败或超时: " + request.Gbid }
                    });
                }

                //get the response .
                if (reqeustProcessResult.Result == null)
                {
                    logger.Warn("StartPlayback: 设备未应答回放请求（超时或回非 2xx）: " + request.Gbid);
                    return Task.FromResult(new StartPlaybackReply
                    {
                        Status = new Status { Code = 408, Msg = "设备未应答回放请求（超时或回非 2xx）: " + request.Gbid }
                    });
                }
                var resReply = new StartPlaybackReply()
                {
                    Ipaddr = reqeustProcessResult.Result.Item1,
                    Port = reqeustProcessResult.Result.Item2,
                    Hdr = GetHeaderBySipHeader(reqeustProcessResult.Result.Item3),
                    // 回放流在媒体服务器上的流名 = 设备回放 SDP 里 y= 的 SSRC 十六进制
                    Ssrc = _sipServiceDirector.GetSessionSsrc(request.Gbid),
                    Status = new Status()
                    {
                        Code = 200,
                        Msg = "Request Successful!"
                    }
                };
                //add Video Session Alive
                TrackSession(request.Gbid, resReply.Hdr.Sessionid, "PLAYBACK", resReply.Ipaddr, resReply.Port);
                logger.Debug("StartPlayback: resReply=" + resReply.ToString());
                return Task.FromResult(resReply);
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC StartPlayback: " + ex.Message);
                var resReply = new StartPlaybackReply()
                {
                    Status = new Status()
                    {
                        Msg = ex.Message
                    }
                };
                return Task.FromResult(resReply);
            }
        }

        /// <summary>
        /// <para>接口：<c>VideoSession/StartDownload</c> —— 录像下载（REST: POST /v1/VideoSession/StartDownload）</para>
        /// <para>作用：按指定时间段向设备下发下载 INVITE，媒体流由流媒体服务器接收落盘；成功后将会话加入 VideoSessionAlive 保活列表。</para>
        /// <para>入参：gbid 设备/通道编码；begin_time/end_time 下载时间段（支持 Unix 秒或日期时间字符串）；ipaddr/port 媒体接收地址；trans_proto 传输协议。</para>
        /// <para>返回：StartDownloadReply；status.code=200 成功并返回 ipaddr/port/hdr；失败时 status.msg 给出原因（400 时间参数不合法、404 设备未注册或下载请求未发出、408 等待设备响应超时（上限 25 秒）、异常时 code=0）。</para>
        /// </summary>
        public override Task<StartDownloadReply> StartDownload(StartDownloadRequest request, ServerCallContext context)
        {
            try
            {
                logger.Debug("StartDownload: request=" + request.ToString());

                // 与 StartPlayback 同样的前置校验：设备必须已注册
                if (_sipServiceDirector.GetTargetMonitorService(request.Gbid) == null)
                {
                    logger.Warn("StartDownload: 设备未注册或不可寻址: " + request.Gbid);
                    return Task.FromResult(new StartDownloadReply
                    {
                        Status = new Status { Code = 404, Msg = "设备未注册或不可寻址: " + request.Gbid }
                    });
                }

                // 时间参数统一解析：既接受 Unix 秒，也接受日期时间字符串
                DateTime beginTime, endTime;
                try
                {
                    beginTime = GbTimeHelper.ToLocalDateTime(request.BeginTime);
                    endTime = GbTimeHelper.ToLocalDateTime(request.EndTime);
                }
                catch (FormatException ex)
                {
                    logger.Warn("StartDownload: 时间参数不合法: " + ex.Message);
                    return Task.FromResult(new StartDownloadReply
                    {
                        Status = new Status { Code = 400, Msg = ex.Message }
                    });
                }

                var reqeustProcessResult = _sipServiceDirector.VideoDownloadReq(
                    beginTime, endTime, request.Gbid, new int[] { request.Port }, request.Ipaddr);
                if (reqeustProcessResult == null)
                {
                    return Task.FromResult(new StartDownloadReply
                    {
                        Status = new Status { Code = 404, Msg = "下载请求未能发出: " + request.Gbid }
                    });
                }

                reqeustProcessResult.Wait(System.TimeSpan.FromSeconds(25));
                if (reqeustProcessResult.IsFaulted || !reqeustProcessResult.IsCompleted)
                {
                    logger.Warn("StartDownload: 等待设备响应失败或超时: " + request.Gbid);
                    return Task.FromResult(new StartDownloadReply
                    {
                        Status = new Status { Code = 408, Msg = "等待设备响应失败或超时: " + request.Gbid }
                    });
                }

                if (reqeustProcessResult.Result == null)
                {
                    logger.Warn("StartDownload: 设备未应答下载请求（超时或回非 2xx）: " + request.Gbid);
                    return Task.FromResult(new StartDownloadReply
                    {
                        Status = new Status { Code = 408, Msg = "设备未应答下载请求（超时或回非 2xx）: " + request.Gbid }
                    });
                }
                var resReply = new StartDownloadReply()
                {
                    Ipaddr = reqeustProcessResult.Result.Item1,
                    Port = reqeustProcessResult.Result.Item2,
                    Hdr = GetHeaderBySipHeader(reqeustProcessResult.Result.Item3),
                    Status = new Status()
                    {
                        Code = 200,
                        Msg = "Request Successful!"
                    }
                };
                //add Video Session Alive
                TrackSession(request.Gbid, resReply.Hdr.Sessionid, "DOWNLOAD", resReply.Ipaddr, resReply.Port);
                logger.Debug("StartDownload: resReply=" + resReply.ToString());
                return Task.FromResult(resReply);
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC StartDownload: " + ex.Message);
                return Task.FromResult(new StartDownloadReply
                {
                    Status = new Status { Msg = ex.Message }
                });
            }
        }

        //public override Task<VideoDownloadReply> VideoDownload(VideoDownloadRequest request, ServerCallContext context)
        //{
        //    try
        //    {
        //        _eventSource?.VideoDownloadRequestEvent(request, context);
        //        var reqeustProcessResult = _sipServiceDirector.VideoDownloadReq(Convert.ToDateTime(request.BeginTime), Convert.ToDateTime(request.EndTime), request.Gbid, new int[] { request.Port }, request.Ipaddr);

        //        reqeustProcessResult?.Wait(System.TimeSpan.FromSeconds(1));

        //        //get the response .
        //        var resReply = new VideoDownloadReply()
        //        {
        //            Ipaddr = reqeustProcessResult.Result.Item1,
        //            Port = reqeustProcessResult.Result.Item2,
        //            Hdr = GetHeaderBySipHeader(reqeustProcessResult.Result.Item3),
        //            Status = new MediaContract.Status()
        //            {
        //                Code = 200,
        //                Msg = "Request Successful!"
        //            }
        //        };
        //        //add Video Session Alive
        //        Dictionary<string, DateTime> _Dictionary = new Dictionary<string, DateTime>();
        //        _Dictionary.Add(request.Gbid + ',' + resReply.Hdr.Sessionid, DateTime.Now);
        //        _sipServiceDirector.VideoSessionAlive.Add(_Dictionary);
        //        return Task.FromResult(resReply);
        //    }
        //    catch (Exception ex)
        //    {
        //        logger.Error("Exception GRPC VideoDownloadReply: " + ex.Message);
        //        var resReply = new VideoDownloadReply()
        //        {
        //            Status = new MediaContract.Status()
        //            {
        //                Msg = ex.Message
        //            }
        //        };
        //        return Task.FromResult(resReply);
        //    }
        //}

        /// <summary>
        /// <para>接口：<c>VideoSession/Stop</c> —— 停止会话（REST: POST /v1/VideoSession/Stop）</para>
        /// <para>作用：按业务类型终止会话；实时与下载通过 BYE 停止，回放通过停止播放控制，其余类型兜底走 BYE。</para>
        /// <para>入参：gbid 设备/通道编码；business_type 业务类型（0=实时，1=回放，2=下载）；hdr.sessionid 会话标识。</para>
        /// <para>返回：StopReply；status.code=200 成功、404 停止失败；缺少 gbid 或 sessionid 返回 400，异常返回 400 且 msg=异常信息。</para>
        /// </summary>
        public override Task<StopReply> Stop(StopRequest request, ServerCallContext context)
        {
            bool tf = false;
            string msg = "";
            try
            {
                // gbid / sessionid 是定位会话的必需参数。
                // 原实现在缺失时会回退到硬编码设备号 42010000001180000184：
                // 调用方漏传参数不但不报错，反而会去操作一个固定设备，属明显隐患。
                if (string.IsNullOrWhiteSpace(request.Gbid))
                {
                    logger.Warn("Stop: 缺少 gbid");
                    return Task.FromResult(new StopReply
                    {
                        Status = new Status { Code = 400, Msg = "缺少 gbid" }
                    });
                }
                if (request.Hdr == null || string.IsNullOrWhiteSpace(request.Hdr.Sessionid))
                {
                    logger.Warn("Stop: 缺少会话标识(sessionid)");
                    return Task.FromResult(new StopReply
                    {
                        Status = new Status { Code = 400, Msg = "缺少会话标识(sessionid)" }
                    });
                }

                bool keepDeviceStream = false;
                switch (request.BusinessType)
                {
                    case BusinessType.BtLiveplay:
                        // 设备流是平台级共享的：这一路还有别的观看端时，只让调用方自己的播放器停下，
                        // 不下发 BYE。否则一个用户点「停止」会把正在看同一通道的所有人一起掐断。
                        keepDeviceStream = HasOtherViewers(request.Gbid);
                        tf = keepDeviceStream || _sipServiceDirector.Stop(request.Gbid, request.Hdr.Sessionid);
                        break;
                    case BusinessType.BtPlayback:
                        tf = _sipServiceDirector.BackVideoStopPlayingControlReq(request.Gbid, request.Hdr.Sessionid);
                        break;
                    case BusinessType.BtDownload:
                        // 下载与实时一样用 BYE 终止（会话由 CallId 定位）
                        tf = _sipServiceDirector.Stop(request.Gbid, request.Hdr.Sessionid);
                        break;
                    default:
                        tf = _sipServiceDirector.Stop(request.Gbid, request.Hdr.Sessionid);
                        break;
                }
                if (tf && !keepDeviceStream)
                {
                    // 只有真正停掉的会话才写结束标记；保活记录由 director 在 Stop 内摘除
                    PlaySessionRecorder.RecordStop(request.Hdr.Sessionid, "BYE");
                    // 停掉的是当前复用的实时会话时，同步清掉缓存，下次点播才会重新协商
                    _sipServiceDirector.RemoveLiveSession(request.Gbid, request.Hdr.Sessionid);
                }
                msg = keepDeviceStream
                    ? "Stop Successful!（已停止本端播放，其他观看端继续）"
                    : (tf ? "Stop Successful!" : "Stop Failed!");
                var reply = new StopReply()
                {
                    Status = new Status()
                    {
                        // 失败时不能回 200：调用方只看 Code 会把失败当成功
                        Code = tf ? 200 : 404,
                        Msg = msg
                    }
                };
                return Task.FromResult(reply);
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC StopVideo: " + ex.Message);
                var reply = new StopReply()
                {
                    Status = new Status()
                    {
                        Code = 400,
                        Msg = ex.Message
                    }
                };
                return Task.FromResult(reply);
            }
        }

        /// <summary>
        /// 这一路实时流是否还有别的观看端（HTTP-FLV / WS-FLV / WebRTC / HLS）。
        /// 只有内置流媒体能给出准确数字；用外部流媒体时返回 false，保持原来的停止语义。
        /// </summary>
        private bool HasOtherViewers(string gbid)
        {
            LiveSessionInfo live;
            if (!_sipServiceDirector.TryGetLiveSession(gbid, out live) || live.Ssrc == 0)
            {
                return false;
            }
            int viewers = GB28181.BuiltInMedia.BuiltInMediaHooks.GetViewerCount(live.Ssrc);
            if (viewers <= 0)
            {
                return false;
            }
            logger.Info("Stop: 通道 " + gbid + " 还有 " + viewers + " 个观看端，保留设备流（不下发 BYE）");
            return true;
        }

        private Header GetHeaderBySipHeader(GB28181.SIPHeader sipHeader)
        {
            Header header = new Header
            {
                Sequence = sipHeader.CSeq,
                Sessionid = sipHeader.CallId
            };
            //header.Version = sipHeader.CSeq + sipHeader.CallId;
            return header;
        }

        /// <summary>
        /// 点播成功后的登记：内存保活表 + 待落库的会话记录。
        /// 媒体地址取设备在 200 OK SDP 里回给我们的地址（流的实际来源），便于以后按源核对 RTP。
        /// </summary>
        private void TrackSession(string gbid, string sessionId, string businessType, string mediaIp, int mediaPort)
        {
            if (string.IsNullOrEmpty(sessionId))
            {
                logger.Warn("TrackSession: 设备 " + gbid + " 未返回 CallId，跳过会话登记");
                return;
            }
            _sipServiceDirector.SetKeepAlive(gbid + "," + sessionId, BusinessTypeOf(businessType));
            PlaySessionRecorder.RecordStart(gbid, sessionId, businessType, mediaIp, mediaPort,
                _sipServiceDirector.GetSessionSsrc(gbid));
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
        /// <para>接口：<c>VideoSession/PlaybackControl</c> —— 回放控制（REST: POST /v1/VideoSession/PlaybackControl）</para>
        /// <para>作用：对回放会话执行定位、暂停、继续、倍速等控制操作；其余类型兜底走 BYE 停止。</para>
        /// <para>入参：gbid 设备/通道编码；playback_type 控制类型（0=暂停，1=继续，2=定位，3=倍速）；scale 倍速；start_time 定位时间点；hdr.sessionid 会话标识。</para>
        /// <para>返回：PlaybackControlReply；status.code=200 成功、404 控制失败；缺少 gbid 或 sessionid 返回 400，异常返回 400 且 msg=异常信息。</para>
        /// </summary>
        public override Task<PlaybackControlReply> PlaybackControl(PlaybackControlRequest request, ServerCallContext context)
        {
            bool tf = false;
            string msg = "";
            try
            {
                // 同 Stop：缺少 gbid / sessionid 时明确报错，不再回退到硬编码设备号
                if (string.IsNullOrWhiteSpace(request.Gbid))
                {
                    logger.Warn("PlaybackControl: 缺少 gbid");
                    return Task.FromResult(new PlaybackControlReply
                    {
                        Status = new Status { Code = 400, Msg = "缺少 gbid" }
                    });
                }
                if (request.Hdr == null || string.IsNullOrWhiteSpace(request.Hdr.Sessionid))
                {
                    logger.Warn("PlaybackControl: 缺少会话标识(sessionid)");
                    return Task.FromResult(new PlaybackControlReply
                    {
                        Status = new Status { Code = 400, Msg = "缺少会话标识(sessionid)" }
                    });
                }

                switch (request.PlaybackType)
                {
                    case PlaybackControlType.Moveto:
                        tf = _sipServiceDirector.BackVideoPlayPositionControlReq(request.Gbid, request.Hdr.Sessionid, request.StartTime);
                        break;
                    case PlaybackControlType.Pause:
                        tf = _sipServiceDirector.BackVideoPauseControlReq(request.Gbid, request.Hdr.Sessionid);
                        break;
                    case PlaybackControlType.Resume:
                        tf = _sipServiceDirector.BackVideoContinuePlayingControlReq(request.Gbid, request.Hdr.Sessionid);
                        break;
                    case PlaybackControlType.Scale:
                        tf = _sipServiceDirector.BackVideoPlaySpeedControlReq(request.Gbid, request.Hdr.Sessionid, request.Scale);
                        break;
                    default:
                        tf = _sipServiceDirector.Stop(request.Gbid, request.Hdr.Sessionid);
                        break;
                }
                msg = tf ? "PlaybackControl Successful!" : "PlaybackControl Failed!";
                var reply = new PlaybackControlReply()
                {
                    Status = new Status()
                    {
                        // 同上：失败时返回非 200，避免误判
                        Code = tf ? 200 : 404,
                        Msg = msg
                    }
                };
                return Task.FromResult(reply);
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC PlaybackControl: " + ex.Message);
                var reply = new PlaybackControlReply()
                {
                    Status = new Status()
                    {
                        Code = 400,
                        Msg = ex.Message
                    }
                };
                return Task.FromResult(reply);
            }
        }
    }
}
