using System;
using GB28181.Server.Data;
using GB28181.Servers;

namespace GB28181.Server.OpenApi.Services
{
    /// <summary>
    /// 实时点播「获取流」的统一入口（内置复用逻辑）。
    ///
    /// 同一通道只向设备要一路流，观众由流媒体服务器分发。调用方只调一次 Acquire：
    ///  - 已有可用会话 → 直接复用返回；
    ///  - 没有会话 / 收流地址变化 / 设备已停推 → 结束旧会话并重新向设备发 INVITE；
    ///  - 同通道另一个请求正在建立 → 返回 408，由调用方提示稍后重试。
    /// 点播成功后的登记（保活表 + 播放会话落库 + 复用缓存）也在这里统一完成。
    ///
    /// 各入口共用同一份实现：
    ///  - gRPC-HTTP：VideoSession/StartLive（SSMediaSessionImpl）
    ///  - REST：/open/api/video/live（VideoController）
    ///  - 智能分析内部点播（VisionController）
    /// </summary>
    public static class LiveStreamProvider
    {
        /// <summary>新会话宽限期：这段时间内不探测 RTP，避免刚协商完还没收到流就被误判为死会话。</summary>
        private const int NewSessionGraceSeconds = 10;

        /// <summary>等待设备 SIP 应答的上限（秒），SIP 侧已有限时，这里再兜一层。</summary>
        private const int NegotiateTimeoutSeconds = 25;

        /// <summary>获取流的结果（成功时 SessionId/Ipaddr/Port/Ssrc/Sequence 可用）。</summary>
        public class LiveStreamResult
        {
            public bool Success { get; set; }
            /// <summary>true=复用了已有会话；false=本次新协商。</summary>
            public bool Reused { get; set; }
            public string Message { get; set; }
            /// <summary>失败码：0=成功，400=参数错误，404=设备未应答，408=超时/同通道正在建立，500=内部错误。</summary>
            public int ErrorCode { get; set; }
            public string SessionId { get; set; }
            /// <summary>设备 200 OK SDP 里回的媒体地址（流的实际来源）。</summary>
            public string Ipaddr { get; set; }
            public int Port { get; set; }
            public uint Ssrc { get; set; }
            public int Sequence { get; set; }
        }

        /// <summary>
        /// 获取通道的实时流：能复用就复用，不能复用就向设备重新点播。
        /// </summary>
        /// <param name="director">SIP 会话门面</param>
        /// <param name="gbid">通道编码</param>
        /// <param name="recvIp">本次点播使用的媒体接收 IP（调用方已解析成设备可达地址）</param>
        /// <param name="recvPort">本次点播使用的媒体接收端口</param>
        /// <param name="streamProfile">码流类型（0=主码流，1=子码流）</param>
        /// <param name="log">可选的日志回调（由调用方决定日志前缀）</param>
        public static LiveStreamResult Acquire(ISIPServiceDirector director, string gbid, string recvIp,
            int recvPort, int streamProfile = 0, Action<string> log = null)
        {
            var result = new LiveStreamResult();
            void WriteLog(string text)
            {
                if (log != null) { log(text); }
            }

            if (director == null)
            {
                result.ErrorCode = 500;
                result.Message = "内部错误：缺少 SIP 服务";
                return result;
            }
            if (string.IsNullOrWhiteSpace(gbid) || string.IsNullOrWhiteSpace(recvIp) || recvPort <= 0)
            {
                result.ErrorCode = 400;
                result.Message = "缺少通道编码或媒体接收地址";
                return result;
            }

            // 1) 先尝试复用（内部含并发占位：同通道两个并发请求不会各发一路 INVITE）
            if (TryReuse(director, gbid, recvIp, recvPort, out LiveSessionInfo live, out bool canNegotiate, WriteLog))
            {
                result.Success = true;
                result.Reused = true;
                result.Message = "Reuse Existing Session";
                result.SessionId = live.SessionId;
                result.Ipaddr = live.Ipaddr;
                result.Port = live.Port;
                result.Ssrc = live.Ssrc;
                result.Sequence = live.Sequence;
                return result;
            }
            if (!canNegotiate)
            {
                // 同通道另一个请求正在建立会话，等待超时：直接失败，避免重复要流
                result.ErrorCode = 408;
                result.Message = "同通道会话正在建立中，请稍后重试: " + gbid;
                return result;
            }

            // 2) 向设备发 INVITE 协商新媒体通道
            var task = director.RealVideoReq(gbid, new[] { recvPort }, recvIp, streamProfile);
            if (task == null)
            {
                director.AbortLiveSession(gbid);
                result.ErrorCode = 404;
                result.Message = "设备未应答或拒绝了点播请求（超时或回非 2xx，常见原因：超过最大并发路数）: " + gbid;
                return result;
            }

            try
            {
                task.Wait(TimeSpan.FromSeconds(NegotiateTimeoutSeconds));
            }
            catch (AggregateException ex)
            {
                // RealVideoReq 内部异常时 Task 处于 Faulted，Wait 会抛 AggregateException，
                // 这里按协商失败处理，避免异常冒泡成调用方的「未知错误」
                string inner = ex.GetBaseException().Message;
                WriteLog("点播协商异常: " + inner + "，通道=" + gbid);
                director.AbortLiveSession(gbid);
                result.ErrorCode = 500;
                result.Message = "点播协商异常: " + inner;
                return result;
            }
            if (task.IsFaulted || !task.IsCompleted)
            {
                director.AbortLiveSession(gbid);
                result.ErrorCode = 408;
                result.Message = "等待设备响应失败或超时: " + gbid;
                return result;
            }
            if (task.Result == null)
            {
                // RealVideoReq 超时/回非 2xx 时返回 null（Task 本身是成功完成的）
                director.AbortLiveSession(gbid);
                result.ErrorCode = 408;
                result.Message = "设备未应答点播请求（超时或回非 2xx）: " + gbid;
                return result;
            }

            string mediaIp = task.Result.Item1;
            int mediaPort = task.Result.Item2;
            GB28181.SIPHeader sipHeader = task.Result.Item3;
            string sessionId = sipHeader == null ? "" : sipHeader.CallId;
            int sequence = sipHeader == null ? 0 : sipHeader.CSeq;
            // 设备 200 OK 里如果回了 y=SSRC，可直接用它拼播放地址
            uint ssrc = director.GetSessionSsrc(gbid);

            // 3) 登记：内存保活表 + 待落库的播放会话（会话ID 缺失时跳过，避免写入空主键）
            if (!string.IsNullOrEmpty(sessionId))
            {
                director.SetKeepAlive(gbid + "," + sessionId, 0);
                PlaySessionRecorder.RecordStart(gbid, sessionId, "LIVE", mediaIp, mediaPort, ssrc);
            }

            // 4) 记住这一路会话，后续同通道点播直接复用（把占位替换为真实会话信息）
            director.CompleteLiveSession(gbid, new LiveSessionInfo
            {
                SessionId = sessionId,
                Ipaddr = mediaIp,
                Port = mediaPort,
                Ssrc = ssrc,
                Sequence = sequence,
                LastUsed = DateTime.Now,
                // 记下本次下发给设备的媒体接收地址，复用前据此判断是否需要重新协商
                RecvIp = recvIp,
                RecvPort = recvPort
            });

            result.Success = true;
            result.Message = "Request Successful!";
            result.SessionId = sessionId;
            result.Ipaddr = mediaIp;
            result.Port = mediaPort;
            result.Ssrc = ssrc;
            result.Sequence = sequence;
            return result;
        }

        /// <summary>
        /// 尝试复用通道已有的实时会话。
        /// 复用前做两项校验，任一不满足就结束旧会话并重新占位（由 Acquire 重新发 INVITE）：
        ///  1. 媒体接收地址是否与本次一致 —— 切换流媒体服务器/收流端口后，设备仍在往旧地址推流；
        ///  2. 设备是否仍在推流 —— 页面关掉后设备可能已停推但会话缓存还在（最长要等心跳清扫）；
        ///     刚协商完成的新会话还没收到 RTP，处于宽限期内时跳过这项探测。
        /// </summary>
        /// <param name="director">SIP 会话门面</param>
        /// <param name="gbid">通道编码</param>
        /// <param name="recvIp">本次点播使用的媒体接收 IP</param>
        /// <param name="recvPort">本次点播使用的媒体接收端口</param>
        /// <param name="live">可复用的会话；返回 false 时为 null</param>
        /// <param name="canNegotiate">false 表示同通道另一个请求正在建立会话，调用方应直接返回「稍后重试」</param>
        /// <param name="log">可选的日志回调</param>
        private static bool TryReuse(ISIPServiceDirector director, string gbid, string recvIp, int recvPort,
            out LiveSessionInfo live, out bool canNegotiate, Action<string> log)
        {
            // ReserveLiveSession 同时承担并发占位
            live = director.ReserveLiveSession(gbid, out canNegotiate);
            if (live == null) { return false; }

            // 1) 媒体接收地址必须一致，否则新流媒体服务器上一路流都没有（表现为黑屏）
            bool sameTarget = string.Equals(live.RecvIp ?? string.Empty, recvIp ?? string.Empty,
                                            StringComparison.OrdinalIgnoreCase)
                              && live.RecvPort == recvPort;
            if (!sameTarget)
            {
                log?.Invoke("媒体接收地址已变化（" + live.RecvIp + ":" + live.RecvPort + " → "
                            + recvIp + ":" + recvPort + "），结束旧会话后重新协商，通道=" + gbid);
                EndAndRemove(director, gbid, live);
                live = director.ReserveLiveSession(gbid, out canNegotiate);
                return live != null;
            }

            // 2) 设备仍在推流才可复用。SSRC=0（设备 200 OK 未带 y=SSRC）时无法探测，按可复用处理。
            bool fresh = live.CreatedAt != default(DateTime)
                         && (DateTime.Now - live.CreatedAt).TotalSeconds < NewSessionGraceSeconds;
            bool? alive = (live.Ssrc == 0 || fresh)
                ? null
                : GB28181.BuiltInMedia.BuiltInMediaHooks.IsStreamAlive(live.Ssrc, 5000);
            if (alive == false)
            {
                log?.Invoke("会话缓存仍在，但设备已停止推流或流已不存在（SSRC=" + live.Ssrc
                            + "），结束旧会话后重新协商，通道=" + gbid);
                EndAndRemove(director, gbid, live);
                live = director.ReserveLiveSession(gbid, out canNegotiate);
                return live != null;
            }

            log?.Invoke("复用已有会话，通道=" + gbid + "，sessionid=" + live.SessionId);
            return true;
        }

        /// <summary>
        /// 结束设备侧会话并摘掉平台缓存。
        /// 无论设备是否应答 BYE 都要摘缓存，否则下一次点播又复用这条死会话。
        /// </summary>
        private static void EndAndRemove(ISIPServiceDirector director, string gbid, LiveSessionInfo live)
        {
            bool stopped = director.Stop(gbid, live.SessionId);
            // 无论 BYE 是否发出，这条会话都不会再被复用：
            // 成功发出的记 BYE，SIP 会话早已不存在的（设备重连被清理/设备侧已挂断）记 SESSION_CLOSED，
            // 避免库里的播放会话一直停留在 PLAYING
            PlaySessionRecorder.RecordStop(live.SessionId, stopped ? "BYE" : "SESSION_CLOSED");
            director.RemoveLiveSession(gbid, live.SessionId);
        }
    }
}
