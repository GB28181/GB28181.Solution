using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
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
        private const int FrameIdleTimeoutSeconds = 30;
        /// <summary>
        /// 对外映射的 UDP 媒体端口区间（FastTunnel 已按 1:1 映射 23000-23050，TCP/UDP 都在）。
        /// 超出区间的端口公网不可达，浏览器 ICE 永远连不上：表现为「15 秒未连通」后页面反复重建播放器。
        /// 区间内偶数端口共 26 个（23000、23002 … 23050），即内置 WebRTC 的最大并发路数。
        /// </summary>
        private const int MappedPortLow = 23000;
        private const int MappedPortHigh = 23050;
        /// <summary>单个 RTP 包承载的最大 NAL/FU-A 载荷（避免 IP 分片）。</summary>
        private const int RtpPayloadMax = 1200;
        /// <summary>与 addTrack 声明的 H.264 payload type 保持一致。</summary>
        private const int DefaultVideoPayloadType = 102;

        private static readonly object PortLock = new object();
        private static readonly HashSet<int> UsedPorts = new HashSet<int>();
        /// <summary>活跃会话表：映射区间内端口用满时回收最老的会话，避免端口被残留会话长期占死。</summary>
        private static readonly ConcurrentDictionary<Guid, WebRtcPlaySession> ActiveSessions =
            new ConcurrentDictionary<Guid, WebRtcPlaySession>();

        private readonly Guid _id = Guid.NewGuid();
        private readonly long _createdTicks = Environment.TickCount64;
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
        /// <summary>已发送的视频帧数（排障用：区分「没有新帧」与「发了但浏览器没解出来」）。</summary>
        private long _framesSent;
        /// <summary>上次响应 PLI/FIR 关键帧请求的时间戳（毫秒），用于限频。</summary>
        private long _lastKeyFrameRequestMs;
        /// <summary>码率节奏窗口起点（Stopwatch 时间戳）与窗口内发送帧数。</summary>
        private long _rateWindowStartTicks;
        private int _rateWindowFrames;
        /// <summary>当前 RTP 时间戳步长（90kHz）：按实测帧率换算，保证时间轴与真实时间同速前进。</summary>
        private uint _rtpFrameDuration = 3600;
        /// <summary>自己维护的 RTP 时间戳（绕过 SIPSorcery 的 SendVideo 后需要自行递增）。</summary>
        private uint _rtpTimestamp;
        /// <summary>answer SDP 里协商出来的视频 payload type（浏览器可能不采用我们声明的 102）。</summary>
        private int _videoPayloadType = DefaultVideoPayloadType;
        private int _nalLogLeft = 1;
        /// <summary>浏览器 NACK / 关键帧请求计数（排障：区分丢包与时间轴问题）。</summary>
        private long _nackCount;
        private long _keyFrameRequestCount;
        private long _lastFeedbackLogMs;
        /// <summary>是否还在等首个关键帧：此前收到的 P 帧没有参考帧，发出去只会让浏览器停在绿屏</summary>
        private volatile bool _awaitKeyFrame = true;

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
                // 并发播放时在区间内按 +2 顺延，用满后回绕到区间起点，空闲端口从小到大复用。
                RTCPeerConnection pc = null;
                Exception lastError = null;
                // 只用映射区间内的端口（26 个偶数端口）。
                // 区间内都被占用时，回收最老的会话再试：已关闭的页面/残留会话常常要过几十秒
                // 才真正释放端口，而分到区间外的端口公网不可达，浏览器 ICE 永远连不上。
                int slotCount = (MappedPortHigh - MappedPortLow) / 2 + 1;
                int preferred = Math.Min(Math.Max(mediaPort, MappedPortLow), MappedPortHigh);
                if ((preferred & 1) != 0 && preferred < MappedPortHigh)
                {
                    preferred++;
                }
                int startSlot = (preferred - MappedPortLow) / 2;
                for (int round = 0; round < 4 && pc == null; round++)
                {
                    for (int i = 0; i < slotCount; i++)
                    {
                        int bindPort = MappedPortLow + ((startSlot + i) % slotCount) * 2;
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
                    if (pc == null && !EvictOldestSession())
                    {
                        break;
                    }
                }

                if (pc == null)
                {
                    throw new InvalidOperationException("WebRTC 媒体端口不可用："
                        + (lastError != null ? lastError.Message : "无空闲端口"));
                }
                if (MediaPort != mediaPort)
                {
                    _log.Warn("内置流媒体：首选媒体端口 " + mediaPort + " 被占用，本次使用备用端口 " + MediaPort);
                }
                _pc = pc;
                ActiveSessions[_id] = this;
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

                // 浏览器丢包/解码失败时会发 RTCP PLI/FIR 请求关键帧。SIPSorcery 只把 RTCP
                // 抛成事件，不会自己补帧；不响应的话浏览器只能等设备的下一个 I 帧（GOP 常 10 秒级），
                // 表现就是画面周期性冻结/绿屏，直到下一个关键帧才恢复。
                _pc.OnReceiveReport += OnReceiveReport;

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
                _videoPayloadType = ParseVideoPayloadType(AnswerSdp, DefaultVideoPayloadType);

                _ = Task.Run(PumpAsync);
            }
            catch
            {
                ActiveSessions.TryRemove(_id, out _);
                ReleasePort(BindPort);
                try { _pc?.close(); } catch { }
                throw;
            }
        }

        public void Enqueue(byte[] frame, bool isKeyFrame)
        {
            if (Volatile.Read(ref _disposed) != 0 || frame == null)
            {
                return;
            }
            // 新会话接入时流往往已在 GOP 中间：首个关键帧之前的 P 帧没有参考帧，
            // 发给浏览器也解不出来（表现为长时间绿屏），直接丢掉等关键帧
            if (_awaitKeyFrame && !isKeyFrame)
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
                    _awaitKeyFrame = false;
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
                                  + FrameIdleTimeoutSeconds + " 秒没有视频帧，关闭（本会话已发 "
                                  + Interlocked.Read(ref _framesSent) + " 帧）");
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
            if (_rateWindowStartTicks == 0)
            {
                _rateWindowStartTicks = now;
            }
            _rateWindowFrames++;
            double windowSeconds = (now - _rateWindowStartTicks) / (double)Stopwatch.Frequency;
            // 每 2 秒按实际到达帧率重算一次时间戳步长。
            // 不能用「上一帧到这一帧的发送间隔」：PS 解复用常把一批帧一次交付，
            // 帧率会被压成七八十帧/秒、随后又出现大空档，累计下来 RTP 时间轴比真实时间慢几倍，
            // 浏览器抖动缓冲越积越多，表现为 OSD 落后十来秒、周期性卡住再跳帧。
            if (windowSeconds >= 2.0)
            {
                double fps = _rateWindowFrames / windowSeconds;
                if (fps >= 5 && fps <= 60)
                {
                    _rtpFrameDuration = (uint)Math.Min(9000, Math.Max(900, 90000.0 / fps));
                }
                _rateWindowStartTicks = now;
                _rateWindowFrames = 0;
            }
            _lastSendTicks = now;
            SendH264Rtp(annexB, _rtpTimestamp);
            _rtpTimestamp += _rtpFrameDuration;
            Interlocked.Increment(ref _framesSent);
        }

        /// <summary>从 answer SDP 的 m=video 行取实际协商的 payload type。</summary>
        private static int ParseVideoPayloadType(string sdp, int fallback)
        {
            if (string.IsNullOrEmpty(sdp))
            {
                return fallback;
            }
            foreach (var line in sdp.Replace("\r\n", "\n").Split('\n'))
            {
                if (!line.StartsWith("m=video", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var parts = line.Split(' ');
                int pt;
                if (parts.Length > 3 && int.TryParse(parts[3], out pt))
                {
                    return pt;
                }
            }
            return fallback;
        }

        /// <summary>
        /// 自己做 H.264 RTP 打包（RFC 6184 FU-A），不再走 SIPSorcery 的 SendVideo。
        ///
        /// 原实现用 pc.SendVideo：浏览器统计出现「packetsReceived 持续增长、framesReceived 长时间不涨」
        /// 的现象（约 7 秒一停、每次停到下一个 I 帧），说明部分帧在分包/标记位上没有被浏览器组装成完整帧。
        /// 这里显式控制每个 NAL 的起始码切分、FU-A 的 S/E 标志和整帧最后一包的 marker，
        /// 保证一帧的所有 RTP 包连续、可组装。
        /// </summary>
        private void SendH264Rtp(byte[] annexB, uint timestamp)
        {
            int i = 0;
            int len = annexB.Length;
            int nalCount = 0;
            var nalDesc = _nalLogLeft > 0 ? new StringBuilder() : null;
            // 逐个 NAL 发送，最后一个 NAL 的最后一包置 marker=1
            int nalStart = -1;
            while (i < len)
            {
                if (i + 3 < len && annexB[i] == 0 && annexB[i + 1] == 0 && annexB[i + 2] == 0 && annexB[i + 3] == 1)
                {
                    if (nalStart >= 0)
                    {
                        SendNal(annexB, nalStart, i, timestamp, 0);
                        nalCount++;
                        if (nalDesc != null) { nalDesc.Append((annexB[nalStart] & 0x1F) + ":" + (i - nalStart) + " "); }
                    }
                    i += 4;
                    nalStart = i;
                    continue;
                }
                if (i + 2 < len && annexB[i] == 0 && annexB[i + 1] == 0 && annexB[i + 2] == 1)
                {
                    if (nalStart >= 0)
                    {
                        SendNal(annexB, nalStart, i, timestamp, 0);
                        nalCount++;
                        if (nalDesc != null) { nalDesc.Append((annexB[nalStart] & 0x1F) + ":" + (i - nalStart) + " "); }
                    }
                    i += 3;
                    nalStart = i;
                    continue;
                }
                i++;
            }
            if (nalStart >= 0 && nalStart < len)
            {
                SendNal(annexB, nalStart, len, timestamp, 1);
                nalCount++;
                if (nalDesc != null) { nalDesc.Append((annexB[nalStart] & 0x1F) + ":" + (len - nalStart) + " "); }
            }
            if (_nalLogLeft > 0)
            {
                _nalLogLeft--;
                _log.Debug("内置流媒体：WebRTC 会话 " + _id.ToString("N") + " 首帧打包 pt=" + _videoPayloadType
                           + " 字节=" + len + " NAL=" + nalCount + " [" + nalDesc + "]");
            }
        }

        /// <summary>发送一个 NAL：≤1200 字节走单 NAL 包，超过则 FU-A 分片；isLastNal 决定整帧 marker。</summary>
        private void SendNal(byte[] buf, int start, int end, uint timestamp, int isLastNal)
        {
            int nalLen = end - start;
            if (nalLen <= 0)
            {
                return;
            }
            if (nalLen <= RtpPayloadMax)
            {
                var payload = new byte[nalLen];
                Buffer.BlockCopy(buf, start, payload, 0, nalLen);
                _pc.SendRtpRaw(SDPMediaTypesEnum.video, payload, timestamp, isLastNal, _videoPayloadType);
                return;
            }

            byte nalHeader = buf[start];
            byte indicator = (byte)((nalHeader & 0xE0) | 28);   // FU-A
            byte nalType = (byte)(nalHeader & 0x1F);
            int pos = start + 1;
            while (pos < end)
            {
                int size = Math.Min(RtpPayloadMax, end - pos);
                bool first = pos == start + 1;
                bool last = pos + size >= end;
                var payload = new byte[size + 2];
                payload[0] = indicator;
                payload[1] = (byte)((first ? 0x80 : 0) | (last ? 0x40 : 0) | nalType);
                Buffer.BlockCopy(buf, pos, payload, 2, size);
                _pc.SendRtpRaw(SDPMediaTypesEnum.video, payload, timestamp,
                    (isLastNal != 0 && last) ? 1 : 0, _videoPayloadType);
                pos += size;
            }
        }

        /// <summary>每 5 秒输出一次 NACK/关键帧请求计数，用于判断卡顿是否由 RTP 丢包引起。</summary>
        private void LogFeedbackStats()
        {
            long now = Environment.TickCount64;
            long last = Interlocked.Read(ref _lastFeedbackLogMs);
            if (now - last < 5000)
            {
                return;
            }
            Interlocked.Exchange(ref _lastFeedbackLogMs, now);
            _log.Debug("内置流媒体：WebRTC 会话 " + _id.ToString("N") + " 反馈统计 NACK="
                       + Interlocked.Read(ref _nackCount) + " 关键帧请求="
                       + Interlocked.Read(ref _keyFrameRequestCount) + " 已发帧="
                       + Interlocked.Read(ref _framesSent));
        }

        /// <summary>
        /// 响应浏览器 RTCP PLI/FIR：立即补发最近一个关键帧。
        /// 不做这件事时，互联网/隧道链路上丢一个 RTP 包，浏览器就要等设备下一个 I 帧
        /// （实测 GOP 约 10 秒），期间画面冻结或绿屏，页面看门狗会不断重建播放器。
        /// </summary>
        private void OnReceiveReport(System.Net.IPEndPoint ep, SDPMediaTypesEnum media, RTCPCompoundPacket compound)
        {
            if (media != SDPMediaTypesEnum.video || compound?.Feedback?.Header == null)
            {
                return;
            }
            var header = compound.Feedback.Header;

            // 排障统计：浏览器发 NACK 说明有 RTP 丢包（SIPSorcery 不支持重传），
            // 丢的又是 I 帧的包时浏览器只能等下一个 I 帧（本设备约 12 秒 GOP）。
            if (header.FeedbackMessageType == RTCPFeedbackTypesEnum.NACK)
            {
                Interlocked.Increment(ref _nackCount);
                LogFeedbackStats();
                return;
            }
            if (header.PayloadFeedbackMessageType != PSFBFeedbackTypesEnum.PLI
                && header.PayloadFeedbackMessageType != PSFBFeedbackTypesEnum.FIR)
            {
                return;
            }
            Interlocked.Increment(ref _keyFrameRequestCount);
            LogFeedbackStats();

            long now = Environment.TickCount64;
            long last = Interlocked.Read(ref _lastKeyFrameRequestMs);
            if (now - last < 300)
            {
                return;
            }
            Interlocked.Exchange(ref _lastKeyFrameRequestMs, now);

            var keyFrame = _stream.GetLastKeyFrame();
            if (keyFrame == null || keyFrame.Length == 0)
            {
                // 还没有可信的关键帧（流刚接入、首个 I 帧可能是残缺帧），向设备再要一次，
                // 第一次请求若设备没响应，这里可以补发请求（内部有 3 秒节流）
                _stream.RequestDeviceKeyFrame();
                _log.Debug("内置流媒体：WebRTC 会话 " + _id.ToString("N") + " 请求关键帧，但当前还没有缓存 I 帧");
                return;
            }
            // 入队而不是直接发送：发送线程只此一处，避免与正常帧并发写同一个 RTP 发送器
            if (_frames.Writer.TryWrite(MediaFrame.Video(keyFrame)))
            {
                _awaitKeyFrame = false;
                _log.Debug("内置流媒体：WebRTC 会话 " + _id.ToString("N") + " 收到 "
                           + header.PayloadFeedbackMessageType + "，补发关键帧 " + keyFrame.Length + " 字节");
            }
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

        /// <summary>回收最老的会话（释放其媒体端口）。没有可回收的会话时返回 false。</summary>
        private static bool EvictOldestSession()
        {
            WebRtcPlaySession oldest = null;
            foreach (var s in ActiveSessions.Values)
            {
                if (oldest == null || s._createdTicks < oldest._createdTicks)
                {
                    oldest = s;
                }
            }
            if (oldest == null)
            {
                return false;
            }
            oldest.Dispose();
            return true;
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
            ActiveSessions.TryRemove(_id, out _);
            ReleasePort(BindPort);
            _stream.RemoveSession(_id);
            _frames.Writer.TryComplete();
            _log.Info("内置流媒体：WebRTC 会话关闭 " + _id.ToString("N"));
        }
    }
}
