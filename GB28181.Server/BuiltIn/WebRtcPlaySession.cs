using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace GB28181.Server.BuiltIn
{
    /// <summary>
    /// 一路 WebRTC 播放会话：应答浏览器的 offer（type=play），把内置流里的 H.264 帧
    /// 通过 SIPSorcery 打包成 RTP 发送。接口形态与 ZLMediaKit 的 /index/api/webrtc 一致。
    /// </summary>
    internal sealed class WebRtcPlaySession : IDisposable
    {
        private const uint RtpUnitsPerSecond = 90000;
        private const int MaxPortSlots = 16;
        private const int FrameIdleTimeoutSeconds = 30;

        private static readonly object PortLock = new object();
        private static readonly HashSet<int> UsedPorts = new HashSet<int>();

        private readonly Guid _id = Guid.NewGuid();
        private readonly BuiltInStream _stream;
        private readonly ILog _log;
        private readonly RTCPeerConnection _pc;
        private readonly Channel<byte[]> _frames;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly TaskCompletionSource<bool> _connected =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        private long _lastSendTicks;
        private int _disposed;

        public Guid Id => _id;
        public string AnswerSdp { get; private set; }

        /// <summary>本会话实际使用的 WebRTC 媒体端口（首选媒体端口，被占用时顺延 2 位）。</summary>
        public int MediaPort { get; private set; }

        public WebRtcPlaySession(string offerSdp, BuiltInStream stream, IEnumerable<string> candidateIps,
            int mediaPort, ILog log)
        {
            _stream = stream;
            _log = log;
            _frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(60)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleWriter = false,
                SingleReader = true
            });

            try
            {
                var config = new RTCConfiguration
                {
                    // 多网卡时把所有本机地址都纳入候选
                    X_ICEIncludeAllInterfaceAddresses = true
                };

                // SIPSorcery v3 的 RTCPeerConnection 实际会绑定 bindPort + 2（首条通道）；
                // 传 mediaPort - 2 得到对外端口 mediaPort（默认 22805，与 ZLM 一致）。
                // 并发播放时按 +2 顺延端口，避免固定端口被占用导致后续播放 -500；
                // 空闲端口按从小到大的顺序复用，单个观看者始终拿到 22805。
                RTCPeerConnection pc = null;
                Exception lastError = null;
                for (int i = 0; i < MaxPortSlots; i++)
                {
                    int port = mediaPort + i * 2;
                    if (port > 65535)
                    {
                        break;
                    }
                    if (!TryReservePort(port))
                    {
                        continue;
                    }

                    try
                    {
                        pc = new RTCPeerConnection(config, port - 2);
                        MediaPort = port;
                        break;
                    }
                    catch (Exception ex)
                    {
                        ReleasePort(port);
                        lastError = ex;
                    }
                }

                if (pc == null)
                {
                    throw new InvalidOperationException("WebRTC 媒体端口不可用："
                        + (lastError != null ? lastError.Message : "无空闲端口"));
                }
                _pc = pc;
                _pc.addTrack(new MediaStreamTrack(
                    new VideoFormat(VideoCodecsEnum.H264, 102, (int)RtpUnitsPerSecond,
                        "packetization-mode=1;profile-level-id=42e01f;level-asymmetry-allowed=1"),
                    MediaStreamStatusEnum.SendOnly));

                _pc.onconnectionstatechange += state =>
                {
                    if (state == RTCPeerConnectionState.connected)
                    {
                        _connected.TrySetResult(true);
                    }
                    else if (state == RTCPeerConnectionState.failed || state == RTCPeerConnectionState.closed)
                    {
                        Dispose();
                    }
                    else if (state == RTCPeerConnectionState.disconnected)
                    {
                        // 浏览器关闭后不一定会立刻发 DTLS close，断开态持续 10 秒就回收，
                        // 避免会话长期占着媒体端口让下一次播放拿不到端口。
                        _ = CloseAfterDelayAsync(TimeSpan.FromSeconds(10));
                    }
                };

                var result = _pc.setRemoteDescription(new RTCSessionDescriptionInit
                {
                    type = RTCSdpType.offer,
                    sdp = offerSdp
                });
                if (result != SetDescriptionResultEnum.OK)
                {
                    throw new InvalidOperationException("WebRTC 协商失败：" + result);
                }

                var answer = _pc.createAnswer(null);
                _pc.setLocalDescription(answer).GetAwaiter().GetResult();
                AnswerSdp = InjectCandidates(answer.sdp, candidateIps, MediaPort);

                _ = Task.Run(PumpAsync);
            }
            catch
            {
                try { _pc?.close(); } catch { }
                throw;
            }
        }

        public void Enqueue(byte[] frame)
        {
            if (Volatile.Read(ref _disposed) != 0 || frame == null)
            {
                return;
            }
            _frames.Writer.TryWrite(frame);
        }

        private async Task PumpAsync()
        {
            try
            {
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, timeout.Token))
                {
                    if (!await WaitConnectedAsync(linked.Token).ConfigureAwait(false))
                    {
                        _log.Warn("内置流媒体：WebRTC 会话 " + _id.ToString("N") + " 15 秒未连通，关闭");
                        return;
                    }
                }

                // 丢弃协商期间积压的帧，先补发最近关键帧，保证浏览器能立即解码
                while (_frames.Reader.TryRead(out _))
                {
                }
                var keyFrame = _stream.GetLastKeyFrame();
                if (keyFrame != null)
                {
                    SendFrame(keyFrame);
                }

                while (!_cts.IsCancellationRequested)
                {
                    var readTask = _frames.Reader.ReadAsync(_cts.Token).AsTask();
                    var idle = Task.Delay(TimeSpan.FromSeconds(FrameIdleTimeoutSeconds), _cts.Token);
                    var finished = await Task.WhenAny(readTask, idle).ConfigureAwait(false);
                    if (finished == idle)
                    {
                        _log.Warn("内置流媒体：WebRTC 会话 " + _id.ToString("N") + " "
                                  + FrameIdleTimeoutSeconds + " 秒没有视频帧，关闭");
                        return;
                    }
                    SendFrame(await readTask.ConfigureAwait(false));
                }
            }
            catch (OperationCanceledException)
            {
                // 正常关闭
            }
            catch (Exception ex)
            {
                _log.Warn("内置流媒体：WebRTC 推流失败 " + ex.Message);
            }
            finally
            {
                Dispose();
            }
        }

        private async Task<bool> WaitConnectedAsync(CancellationToken ct)
        {
            var delay = Task.Delay(Timeout.Infinite, ct);
            var completed = await Task.WhenAny(_connected.Task, delay).ConfigureAwait(false);
            return completed == _connected.Task && await _connected.Task.ConfigureAwait(false);
        }

        private void SendFrame(byte[] annexB)
        {
            long now = Stopwatch.GetTimestamp();
            uint duration = 3600;
            if (_lastSendTicks != 0)
            {
                double ms = (now - _lastSendTicks) * 1000.0 / Stopwatch.Frequency;
                duration = (uint)Math.Min(9000, Math.Max(900, ms * RtpUnitsPerSecond / 1000.0));
            }
            _lastSendTicks = now;
            _pc.SendVideo(duration, annexB);
        }

        /// <summary>
        /// 在 answer 的 video 段中注入本机/公网候选。
        /// 服务器在 NAT/frp 后时，SIPSorcery 自行收集到的候选端口不是映射端口，
        /// 这里用请求的 Host 头（浏览器实际访问的公网 IP）+ 固定媒体端口补齐。
        /// </summary>
        private static string InjectCandidates(string sdp, IEnumerable<string> ips, int port)
        {
            var sb = new StringBuilder(sdp ?? string.Empty);
            if (sb.Length == 0)
            {
                return sdp;
            }
            if (!sdp.EndsWith("\r\n"))
            {
                sb.Append("\r\n");
            }

            int idx = 1;
            foreach (var ip in ips.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct())
            {
                sb.Append("a=candidate:").Append(idx++).Append(" 1 udp 2130706431 ")
                  .Append(ip).Append(' ').Append(port).Append(" typ host\r\n");
            }
            sb.Append("a=end-of-candidates\r\n");
            return sb.ToString();
        }

        private static bool TryReservePort(int port)
        {
            lock (PortLock)
            {
                return UsedPorts.Add(port);
            }
        }

        private static void ReleasePort(int port)
        {
            if (port <= 0)
            {
                return;
            }
            lock (PortLock)
            {
                UsedPorts.Remove(port);
            }
        }

        private async Task CloseAfterDelayAsync(TimeSpan delay)
        {
            try
            {
                await Task.Delay(delay, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            Dispose();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            try { _cts.Cancel(); } catch { }
            try { _pc?.close(); } catch { }
            ReleasePort(MediaPort);
            _stream.RemoveSession(_id);
            _frames.Writer.TryComplete();
            _log.Info("内置流媒体：WebRTC 会话关闭 " + _id.ToString("N"));
        }
    }
}
