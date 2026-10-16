using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Servers;
using GB28181.Server.Utils;
using Grpc.Core;

namespace GB28181.Service.Protos.Video
{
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

        public override Task<KeepAliveReply> KeepAlive(KeepAliveRequest request, ServerCallContext context)
        {
            foreach (Dictionary<string, DateTime> dict in _sipServiceDirector.VideoSessionAlive)
            {
                if (dict.ContainsKey(request.Gbid + "," + request.Hdr.Sessionid))
                {
                    dict[request.Gbid + "," + request.Hdr.Sessionid] = DateTime.Now;
                }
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

                var reqeustProcessResult = _sipServiceDirector.RealVideoReq(request.Gbid, new int[] { request.Port }, request.Ipaddr);
                if (reqeustProcessResult == null)
                {
                    return Task.FromResult(new StartLiveReply
                    {
                        Status = new Status { Code = 404, Msg = "点播请求未能发出: " + request.Gbid }
                    });
                }

                // SIP 侧已在 WaitRequestResult 内限定超时，这里再兜一层，避免异常信息外泄
                reqeustProcessResult.Wait(System.TimeSpan.FromSeconds(25));
                if (reqeustProcessResult.IsFaulted || !reqeustProcessResult.IsCompleted)
                {
                    logger.Warn("StartLive: 等待设备响应失败或超时: " + request.Gbid);
                    return Task.FromResult(new StartLiveReply
                    {
                        Status = new Status { Code = 408, Msg = "等待设备响应失败或超时: " + request.Gbid }
                    });
                }

                //get the response .
                var resReply = new StartLiveReply()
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
                Dictionary<string, DateTime> _Dictionary = new Dictionary<string, DateTime>
                {
                    { request.Gbid + ',' + resReply.Hdr.Sessionid, DateTime.Now }
                };
                _sipServiceDirector.VideoSessionAlive.Add(_Dictionary);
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
                var resReply = new StartPlaybackReply()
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
                Dictionary<string, DateTime> _Dictionary = new Dictionary<string, DateTime>
                {
                    { request.Gbid + ',' + resReply.Hdr.Sessionid, DateTime.Now }
                };
                _sipServiceDirector.VideoSessionAlive.Add(_Dictionary);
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
                Dictionary<string, DateTime> _Dictionary = new Dictionary<string, DateTime>
                {
                    { request.Gbid + ',' + resReply.Hdr.Sessionid, DateTime.Now }
                };
                _sipServiceDirector.VideoSessionAlive.Add(_Dictionary);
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
