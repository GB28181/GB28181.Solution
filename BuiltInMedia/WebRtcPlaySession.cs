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

namespace GB28181.BuiltInMedia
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
        private readonly Channel<MediaFrame> _frames;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly TaskCompletionSource<bool> _connected =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>已协商的音频编码（G711A=PCMA / G711U=PCMU），0 表示本会话无音频轨。</summary>
        private byte _audioCodec;
        private long _lastSendTicks;
        private int _disposed;

        public Guid Id => _id;
        public string AnswerSdp { get; private set; }

        /// <summary>本会话对外通告的 WebRTC 媒体端口（与本地绑定端口一致，rtcp-mux 单端口）。</summary>
        public int MediaPort { get; private set; }

        /// <summary>本会话实际绑定的本地媒体端口（SIPSorcery 要求偶数）。</summary>
        public int BindPort { get; private set; }

        public WebRtcPlaySession(string offerSdp, BuiltInStream stream, IEnumerable<string> candidateIps,
            int mediaPort, ILog log)
        {
            _stream = stream;
            _log = log;
            _frames = Channel.CreateBounded<MediaFrame>(new BoundedChannelOptions(120)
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

                // SIPSorcery v10 的 RTCPeerConnection 直接绑定传入的 bindPort，且内部按
                // requireEvenPort=true 创建套接字，传入奇数端口会直接抛异常。
                // WebRTC 使用 rtcp-mux，单端口即可：本地绑定、对外通告都用同一个偶数端口，
                // 落在公网已开放的 23000-23050 区间（FastTunnel 按端口 1:1 映射到本机）。
                // 并发播放时按 +2 顺延端口（23046、23048、23050…），空闲端口从小到大复用。
                RTCPeerConnection pc = null;
                Exception lastError = null;
                for (int i = 0; i < MaxPortSlots; i++)
                {
                    int bindPort = mediaPort + i * 2;
                    if (bindPort > 65535)
                    {
                        break;
                    }
                    if (!TryReservePort(bindPort))
                    {
                        continue;
                    }

                    try
                    {
                        pc = new RTCPeerConnection(config, bindPort);
                        BindPort = bindPort;
                        MediaPort = bindPort;
                        break;
                    }
                    catch (Exception ex)
                    {
                        ReleasePort(bindPort);
                        lastError = ex;
                    }
                }

                if (pc == null)
                {
                    throw new InvalidOperationException("WebRTC 媒体端口不可用："
                        + (lastError != null ? lastError.Message : "无空闲端口"));
                }
                if (MediaPort != mediaPort)
                {
                    _log.Warn("内置流媒体：首选媒体端口 " + mediaPort + " 被占用，本次使用 " + MediaPort
                              + "（该端口未做外网映射时，仅内网可播放）");
                }
                _pc = pc;
                _pc.addTrack(new MediaStreamTrack(
                    new VideoFormat(VideoCodecsEnum.H264, 102, (int)RtpUnitsPerSecond,
                        "packetization-mode=1;profile-level-id=42e01f;level-asymmetry-allowed=1"),
                    MediaStreamStatusEnum.SendOnly));

                // 音频轨：G.711 直通（浏览器原生支持 PCMA/PCMU）。会话创建时流已
                // 识别出音频编码才加轨；音频晚到（会话创建后才出现首帧音频）的会话无声，
                // 重新播放即可。MP2 源不适用于 WebRTC 音频轨（浏览器不认），不加轨。
                byte streamAudioFormat = _stream.AudioFormat;
                if (streamAudioFormat == PsVideoDemuxer.CodecG711A
                    || streamAudioFormat == PsVideoDemuxer.CodecG711U)
                {
                    _audioCodec = streamAudioFormat;
                    _pc.addTrack(new MediaStreamTrack(
                        new AudioFormat(streamAudioFormat == PsVideoDemuxer.CodecG711A
                                ? AudioCodecsEnum.PCMA : AudioCodecsEnum.PCMU, 8000, 1),
                        MediaStreamStatusEnum.SendOnly));
                }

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
                AnswerSdp = InjectCandidates(answer.sdp, candidateIps, MediaPort, BindPort);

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
            _frames.Writer.TryWrite(MediaFrame.Video(frame));
        }

        /// <summary>原始 G.711 音频（直通 WebRTC 音频轨；与 codec 不匹配的编码会被发送端丢弃）。</summary>
        public void EnqueueAudioRaw(byte[] pcm, byte codec)
        {
            if (Volatile.Read(ref _disposed) != 0 || pcm == null || pcm.Length == 0)
            {
                return;
            }
            _frames.Writer.TryWrite(MediaFrame.Audio(pcm, codec));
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

                // 丢弃协商期间积压的帧，先补发最近关键帧与最近音频，保证浏览器能立即解码/出声
                while (_frames.Reader.TryRead(out _))
                {
                }
                var keyFrame = _stream.GetLastKeyFrame();
                if (keyFrame != null)
                {
                    SendFrame(keyFrame);
                }
                var lastAudio = _stream.GetLastAudioChunk();
                if (lastAudio != null)
                {
                    SendAudioRaw(lastAudio.Data, lastAudio.Codec);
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
                    var media = await readTask.ConfigureAwait(false);
                    if (media.IsVideo)
                    {
                        SendFrame(media.Data);
                    }
                    else
                    {
                        SendAudioRaw(media.Data, media.Codec);
                    }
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

        /// <summary>G.711 音频直通：只发送与本会话已协商编码一致的数据（8kHz，1 字节 = 1 采样）。</summary>
        private void SendAudioRaw(byte[] pcm, byte codec)
        {
            if (_audioCodec == 0 || pcm == null || pcm.Length == 0 || codec != _audioCodec)
            {
                return;
            }
            try
            {
                _pc.SendAudio((uint)Math.Max(1, pcm.Length), pcm);
            }
            catch (Exception ex)
            {
                _log.Warn("内置流媒体：WebRTC 音频发送失败 " + ex.Message);
            }
        }

        /// <summary>
        /// 在 answer 的 video 媒体段中注入本机/公网候选。
        /// 服务器在 NAT/frp 后时，SIPSorcery 自行收集到的候选端口不是映射端口，
        /// 这里用请求的 Host 头（浏览器实际访问的公网 IP）+ 外部媒体端口补齐；
        /// 同时补一份实际绑定端口，保证内网直连（不经过端口映射）也能连通。
        /// 注意：SDP 中 a=candidate 是媒体级属性，必须写进 video 段。
        /// 浏览器同时 offer 音视频时，answer 的最后一段是 audio，
        /// 若追加在整个 SDP 末尾，候选会落到 audio 段，浏览器的 video 段拿不到候选，
        /// 表现为一直转圈、ICE 永远不连通。
        /// </summary>
        private static string InjectCandidates(string sdp, IEnumerable<string> ips, params int[] ports)
        {
            if (string.IsNullOrEmpty(sdp))
            {
                return sdp;
            }

            var lines = sdp.Replace("\r\n", "\n").Split('\n').ToList();
            var candidateIps = ips.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
            var candidatePorts = ports.Where(x => x > 0).Distinct().ToList();

            var candidates = new List<string>();
            int idx = 1;
            foreach (var port in candidatePorts)
            {
                foreach (var ip in candidateIps)
                {
                    candidates.Add("a=candidate:" + idx++ + " 1 udp 2130706431 "
                                   + ip + " " + port + " typ host");
                }
            }
            candidates.Add("a=end-of-candidates");

            int videoStart = lines.FindIndex(l => l.StartsWith("m=video", StringComparison.OrdinalIgnoreCase));
            if (videoStart < 0)
            {
                // 没有 video 段（理论上不会走到），退回追加到末尾
                lines.InsertRange(Math.Max(0, lines.Count - 1), candidates);
                return string.Join("\r\n", lines);
            }

            int videoEnd = videoStart + 1;
            while (videoEnd < lines.Count && !lines[videoEnd].StartsWith("m="))
            {
                videoEnd++;
            }

            // 清掉 video 段里已有的 end-of-candidates，保证候选在它之前生效
            for (int i = videoEnd - 1; i > videoStart; i--)
            {
                if (string.Equals(lines[i].Trim(), "a=end-of-candidates", StringComparison.OrdinalIgnoreCase))
                {
                    lines.RemoveAt(i);
                    videoEnd--;
                }
            }

            lines.InsertRange(videoEnd, candidates);
            return string.Join("\r\n", lines);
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
            ReleasePort(BindPort);
            _stream.RemoveSession(_id);
            _frames.Writer.TryComplete();
            _log.Info("内置流媒体：WebRTC 会话关闭 " + _id.ToString("N"));
        }
    }
}
