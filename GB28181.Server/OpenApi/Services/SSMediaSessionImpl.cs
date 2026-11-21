using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Server.Data;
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

                // 同一通道只向设备要一路流：已有存活会话时直接复用，不再发 INVITE。
                // 平台内的多观众 / 多协议播放由流媒体服务器分发，不需要设备重复推流。
                // ReserveLiveSession 同时承担并发占位：同通道两个并发请求不会各发一路 INVITE。
                LiveSessionInfo live = _sipServiceDirector.ReserveLiveSession(request.Gbid, out bool canNegotiate);
                if (live != null)
                {
                    /* 复用前必须校验媒体接收地址：切换流媒体服务器（内置 9010 ↔ ZLM 9000）或改收流端口后，
                       设备仍在往旧地址推流；此时复用会让新服务器上一路流都没有（表现为黑屏）。
                       只有接收地址一致才复用，否则结束旧会话重新协商。 */
                    bool sameTarget = string.Equals(live.RecvIp ?? string.Empty, request.Ipaddr ?? string.Empty,
                                                    StringComparison.OrdinalIgnoreCase)
                                      && live.RecvPort == request.Port;
                    if (!sameTarget)
                    {
                        logger.Info("StartLive: 媒体接收地址已变化（" + live.RecvIp + ":" + live.RecvPort + " → "
                                    + request.Ipaddr + ":" + request.Port + "），结束旧会话后重新协商，通道=" + request.Gbid);
                        if (_sipServiceDirector.Stop(request.Gbid, live.SessionId))
                        {
                            PlaySessionRecorder.RecordStop(live.SessionId, "BYE");
                        }
                        // 无论设备是否应答 BYE，都要摘掉缓存，否则下次仍然被复用
                        _sipServiceDirector.RemoveLiveSession(request.Gbid, live.SessionId);
                        // 重新占位；并发情况下若另一路刚好协商完成，则直接复用它的结果
                        live = _sipServiceDirector.ReserveLiveSession(request.Gbid, out canNegotiate);
                    }
                    else
                    {
                        logger.Info("StartLive: 复用已有会话，通道=" + request.Gbid + "，sessionid=" + live.SessionId);
                    }

                    if (live != null)
                    {
                        return Task.FromResult(new StartLiveReply
                        {
                            Ipaddr = live.Ipaddr,
                            Port = live.Port,
                            Ssrc = live.Ssrc,
                            Hdr = new Header { Sessionid = live.SessionId, Sequence = live.Sequence },
                            Status = new Status { Code = 200, Msg = "Reuse Existing Session" }
                        });
                    }
                }
                if (!canNegotiate)
                {
                    // 同通道另一个请求正在建立会话，等待超时：直接失败，避免重复要流
                    logger.Warn("StartLive: 同通道会话正在建立中，请稍后重试: " + request.Gbid);
                    return Task.FromResult(new StartLiveReply
                    {
                        Status = new Status { Code = 408, Msg = "同通道会话正在建立中，请稍后重试: " + request.Gbid }
                    });
                }

                var reqeustProcessResult = _sipServiceDirector.RealVideoReq(request.Gbid, new int[] { request.Port },
                    request.Ipaddr, request.StreamProfile);
                if (reqeustProcessResult == null)
                {
                    _sipServiceDirector.AbortLiveSession(request.Gbid);
                    return Task.FromResult(new StartLiveReply
                    {
                        Status = new Status
                        {
                            Code = 404,
                            Msg = "设备未应答或拒绝了点播请求（超时或回非 2xx，常见原因：超过最大并发路数）: " + request.Gbid
                        }
                    });
                }

                // SIP 侧已在 WaitRequestResult 内限定超时，这里再兜一层，避免异常信息外泄
                reqeustProcessResult.Wait(System.TimeSpan.FromSeconds(25));
                if (reqeustProcessResult.IsFaulted || !reqeustProcessResult.IsCompleted)
                {
                    _sipServiceDirector.AbortLiveSession(request.Gbid);
                    logger.Warn("StartLive: 等待设备响应失败或超时: " + request.Gbid);
                    return Task.FromResult(new StartLiveReply
                    {
                        Status = new Status { Code = 408, Msg = "等待设备响应失败或超时: " + request.Gbid }
                    });
                }

                //get the response .
                if (reqeustProcessResult.Result == null)
                {
                    // RealVideoReq 超时/回非 2xx 时返回 null（Task 本身是成功完成的）
                    _sipServiceDirector.AbortLiveSession(request.Gbid);
                    logger.Warn("StartLive: 设备未应答点播请求（超时或回非 2xx）: " + request.Gbid);
                    return Task.FromResult(new StartLiveReply
                    {
                        Status = new Status { Code = 408, Msg = "设备未应答点播请求（超时或回非 2xx）: " + request.Gbid }
                    });
                }
                var resReply = new StartLiveReply()
                {
                    Ipaddr = reqeustProcessResult.Result.Item1,
                    Port = reqeustProcessResult.Result.Item2,
                    Hdr = GetHeaderBySipHeader(reqeustProcessResult.Result.Item3),
                    // 设备 200 OK 里如果回了 y=SSRC，控制台可直接用它拼 ZLM 播放地址
                    Ssrc = _sipServiceDirector.GetSessionSsrc(request.Gbid),
                    Status = new Status()
                    {
                        Code = 200,
                        Msg = "Request Successful!"
                    }
                };
                //add Video Session Alive
                TrackSession(request.Gbid, resReply.Hdr.Sessionid, "LIVE", resReply.Ipaddr, resReply.Port);
                // 记住这一路会话，后续同通道点播直接复用（把占位替换为真实会话信息）
                _sipServiceDirector.CompleteLiveSession(request.Gbid, new LiveSessionInfo
                {
                    SessionId = resReply.Hdr == null ? null : resReply.Hdr.Sessionid,
                    Ipaddr = resReply.Ipaddr,
                    Port = resReply.Port,
                    Ssrc = resReply.Ssrc,
                    Sequence = resReply.Hdr == null ? 0 : resReply.Hdr.Sequence,
                    LastUsed = DateTime.Now,
                    // 记下本次下发给设备的媒体接收地址，后续复用前据此判断是否需要重新协商
                    RecvIp = request.Ipaddr,
                    RecvPort = request.Port
                });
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

                switch (request.BusinessType)
                {
                    case BusinessType.BtLiveplay:
                        tf = _sipServiceDirector.Stop(request.Gbid, request.Hdr.Sessionid);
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
                if (tf)
                {
                    // 只有真正停掉的会话才写结束标记；保活记录由 director 在 Stop 内摘除
                    PlaySessionRecorder.RecordStop(request.Hdr.Sessionid, "BYE");
                    // 停掉的是当前复用的实时会话时，同步清掉缓存，下次点播才会重新协商
                    _sipServiceDirector.RemoveLiveSession(request.Gbid, request.Hdr.Sessionid);
                }
                msg = tf ? "Stop Successful!" : "Stop Failed!";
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
