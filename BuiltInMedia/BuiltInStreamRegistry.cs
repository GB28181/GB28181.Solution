using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using GB28181.Logger4Net;

namespace GB28181.BuiltInMedia
{
    /// <summary>一路内置媒体流：负责 PS 解复用、帧组装、缓存关键帧并分发给 WebRTC/FLV/HLS 会话，同时落盘录像。</summary>
    internal sealed class BuiltInStream
    {
        /// <summary>流建立后多久内收到的关键帧算「从码流起点接入」（完整可信），超过则视为 GOP 中间接入</summary>
        private const int KeyFrameTrustWindowMs = 3000;

        private readonly object _sync = new object();
        private readonly PsVideoDemuxer _demuxer = new PsVideoDemuxer();
        private readonly H264FrameAssembler _assembler = new H264FrameAssembler();
        private readonly Dictionary<Guid, WebRtcPlaySession> _sessions = new Dictionary<Guid, WebRtcPlaySession>();
        private readonly Dictionary<Guid, HttpFlvSession> _flvSessions = new Dictionary<Guid, HttpFlvSession>();
        private readonly Dictionary<Guid, WebSocketFlvSession> _wsFlvSessions = new Dictionary<Guid, WebSocketFlvSession>();
        private readonly ILog _log;
        private readonly Func<string> _recordDirResolver;
        private HlsSession _hls;
        private RecordSession _record;

        private readonly long _createTicks = Environment.TickCount64;
        private byte[] _lastKeyFrame;
        /// <summary>已收到的关键帧数量：只有第 2 个及之后的关键帧才可能是完整的</summary>
        private int _keyFrameCount;
        /// <summary>上次向设备请求关键帧的时间（毫秒）：多个观看端同时打开时不必重复发 SIP</summary>
        private long _lastKeyFrameRequestTicks;
        private AudioChunk _lastAudio;
        private AudioChunk _lastAac;
        private volatile byte _audioFormat;
        private bool _recordStarted;
        private bool _recordClosed;
        private bool _hevcStarted;
        private HevcToH264Transcoder _hevc;
        private AudioAacTranscoder _aac;

        public uint Ssrc { get; }
        public string Name { get; }
        public long CreateStamp { get; }
        public long LastRtpTicks;

        public BuiltInStream(uint ssrc, ILog log, Func<string> recordDirResolver)
        {
            Ssrc = ssrc;
            _log = log;
            _recordDirResolver = recordDirResolver;
            // ZLM 的流名就是 SSRC 的 8 位大写十六进制
            Name = ssrc.ToString("X8");
            CreateStamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            LastRtpTicks = _createTicks;
        }

        /// <summary>是否检测到音频轨（FLV SoundFormat：7=G711A，8=G711U），0 表示无。</summary>
        public byte AudioFormat => _audioFormat;

        public int AliveSeconds => (int)((Environment.TickCount64 - _createTicks) / 1000);

        public int ReaderCount
        {
            get
            {
                lock (_sync)
                {
                    return _sessions.Count + _flvSessions.Count + _wsFlvSessions.Count
                           + (_hls != null ? 1 : 0);
                }
            }
        }

        public void Feed(byte[] psPayload)
        {
            LastRtpTicks = Environment.TickCount64;
            // 收到 RTP 即开始录像（首关键帧到达后才会真正建文件）
            if (!_recordStarted && !_recordClosed)
            {
                lock (_sync)
                {
                    if (!_recordStarted && !_recordClosed)
                    {
                        _recordStarted = true;
                        _record = new RecordSession(this, _log, _recordDirResolver);
                        _record.Start();
                    }
                }
            }
            _demuxer.Feed(psPayload,
                es => RouteVideo(es, OnFrame),
                OnAudioFrame);
        }

        /// <summary>
        /// 视频 ES 路由：H.264 直通既有组帧链路；HEVC 起 ffmpeg 转码成 H.264 后
        /// 回填同一个组帧器，下游 WebRTC/FLV/HLS/录像无需感知编码切换。
        /// PSM 缺失时用 NAL 头兜底推断（VPS 是 HEVC 独有类型，判定可靠）。
        /// </summary>
        private void RouteVideo(byte[] es, Action<byte[], bool> onFrame)
        {
            var codec = _demuxer.VideoCodec;
            if (codec == VideoCodecKind.None)
            {
                codec = PsVideoDemuxer.InferVideoCodec(es);
                if (codec == VideoCodecKind.Hevc)
                {
                    _demuxer.MarkHevc();
                }
            }

            if (codec == VideoCodecKind.Hevc)
            {
                if (!_hevcStarted)
                {
                    _hevcStarted = true;
                    _log.Warn("内置流媒体：流 " + Name + " 判定为 HEVC（PSM=" + _demuxer.VideoCodec
                              + "，ES 头=" + HexPrefix(es, 16) + "），启动转码");
                    // 丢弃此前误按 H.264 组出的残留帧与关键帧缓存，
                    // 避免把 HEVC 字节当 H.264 直通导致的坏帧发给观看端
                    _assembler.Reset();
                    lock (_sync)
                    {
                        _lastKeyFrame = null;
                        _keyFrameCount = 0;
                    }
                }
                EnsureTranscoder().Feed(es);
                return;
            }

            // H.264 或无法判定：保持既有直通行为
            _assembler.Feed(es, onFrame);
        }

        private static string HexPrefix(byte[] data, int n)
        {
            if (data == null || data.Length == 0)
            {
                return "<empty>";
            }
            var sb = new System.Text.StringBuilder();
            int len = Math.Min(n, data.Length);
            for (int i = 0; i < len; i++)
            {
                sb.Append(data[i].ToString("X2"));
            }
            return sb.ToString();
        }

        private HevcToH264Transcoder EnsureTranscoder()
        {
            var t = _hevc;
            if (t != null)
            {
                return t;
            }
            lock (_sync)
            {
                t = _hevc;
                if (t == null)
                {
                    t = new HevcToH264Transcoder(_log, Name, _assembler, OnFrame);
                    _hevc = t;
                }
            }
            return t;
        }

        /// <summary>最近解析到的 SPS/PPS（Annex-B，带起始码），FLV 解码配置需要。</summary>
        public void GetParameterSets(out byte[] sps, out byte[] pps)
        {
            sps = _assembler.LastSps;
            pps = _assembler.LastPps;
        }

        private void OnFrame(byte[] frame, bool isKeyFrame)
        {
            WebRtcPlaySession[] sessions;
            HttpFlvSession[] flvSessions;
            WebSocketFlvSession[] wsFlvSessions;
            HlsSession hls;
            RecordSession record;
            lock (_sync)
            {
                if (isKeyFrame)
                {
                    _keyFrameCount++;
                    // 流刚建立时收到的第一个关键帧是设备从码流起点推过来的，完整、可解码；
                    // 若流已经跑了一段时间才遇到第一个关键帧，说明观看端是从 GOP 中间接入的，
                    // 这一帧可能缺前面的 slice（补发会让浏览器解码失败、停在绿屏），不缓存。
                    // 后一种情况由会话建立时的「请求设备关键帧」负责尽快拿到新的完整 I 帧。
                    bool fromStreamStart = Environment.TickCount64 - _createTicks <= KeyFrameTrustWindowMs;
                    if (_keyFrameCount >= 2 || fromStreamStart)
                    {
                        _lastKeyFrame = frame;
                    }
                    else
                    {
                        _log.Debug("内置流媒体：流 " + Name + " 收到首个关键帧，" + frame.Length
                                   + " 字节（流已运行 " + AliveSeconds + " 秒，可能是 GOP 中间接入的残缺帧，暂不缓存）");
                    }
                }
                sessions = _sessions.Values.ToArray();
                flvSessions = _flvSessions.Values.ToArray();
                wsFlvSessions = _wsFlvSessions.Values.ToArray();
                hls = _hls;
                record = _record;
            }

            foreach (var s in sessions)
            {
                s.Enqueue(frame, isKeyFrame);
            }
            foreach (var s in flvSessions)
            {
                s.EnqueueVideo(frame);
            }
            foreach (var s in wsFlvSessions)
            {
                s.EnqueueVideo(frame);
            }
            if (hls != null)
            {
                hls.Enqueue(frame);
            }
            if (record != null)
            {
                record.EnqueueVideo(frame);
            }
        }

        /// <summary>
        /// PS 里解析出的一整段音频（G.711 PCM 原始 / MP2 ES）。
        /// 分发策略：WebRTC 与录像保持原始音频（G.711 直通、录像落盘原始格式）；
        /// FLV/HLS 统一转 AAC（G.711/MP2 → ffmpeg → AAC ADTS）。
        /// </summary>
        private void OnAudioFrame(byte[] pcm, long pts, byte codec)
        {
            if (pcm == null || pcm.Length == 0)
            {
                return;
            }

            _audioFormat = codec;
            var chunk = new AudioChunk(pcm, codec);
            WebRtcPlaySession[] rtcSessions;
            HttpFlvSession[] flvSessions;
            WebSocketFlvSession[] wsFlvSessions;
            RecordSession record;
            lock (_sync)
            {
                _lastAudio = chunk;
                rtcSessions = _sessions.Values.ToArray();
                flvSessions = _flvSessions.Values.ToArray();
                wsFlvSessions = _wsFlvSessions.Values.ToArray();
                record = _record;
            }

            foreach (var s in rtcSessions)
            {
                s.EnqueueAudioRaw(pcm, codec);
            }
            if (record != null)
            {
                record.EnqueueAudio(pcm, codec);
            }

            if (codec == PsVideoDemuxer.CodecG711A
                || codec == PsVideoDemuxer.CodecG711U
                || codec == PsVideoDemuxer.CodecMp2)
            {
                AudioAacTranscoder aac;
                lock (_sync)
                {
                    if (_aac == null)
                    {
                        _aac = new AudioAacTranscoder(_log, Name, codec, OnAacFrame);
                    }
                    aac = _aac;
                }
                aac?.Feed(pcm);
            }
        }

        /// <summary>AAC 转码输出（ADTS 帧）：缓存最近一帧并分发给 FLV/HLS 会话。</summary>
        private void OnAacFrame(byte[] adts, long pts90)
        {
            if (adts == null || adts.Length == 0)
            {
                return;
            }
            var chunk = new AudioChunk(adts, PsVideoDemuxer.CodecAac);
            HttpFlvSession[] flvSessions;
            WebSocketFlvSession[] wsFlvSessions;
            HlsSession hls;
            lock (_sync)
            {
                _lastAac = chunk;
                flvSessions = _flvSessions.Values.ToArray();
                wsFlvSessions = _wsFlvSessions.Values.ToArray();
                hls = _hls;
            }
            foreach (var s in flvSessions)
            {
                s.EnqueueAudioAac(adts);
            }
            foreach (var s in wsFlvSessions)
            {
                s.EnqueueAudioAac(adts);
            }
            hls?.EnqueueAudioAac(adts, pts90);
        }

        public byte[] GetLastKeyFrame()
        {
            lock (_sync)
            {
                return _lastKeyFrame;
            }
        }

        /// <summary>
        /// 截图：把最近一个关键帧解码成 JPEG；失败（无关键帧/ffmpeg 不可用/超时）返回 null。
        /// timeoutMs 是「等关键帧」的上限（与 ZLM getSnap 的 timeout 语义一致）：
        /// H.265 通道要先等设备 I 帧、再等 ffmpeg 转出首个 H.264 关键帧，实测 10s 级，
        /// 不能一发现缓存为空就返回失败。
        /// </summary>
        public byte[] CaptureSnapshot(ILog log, int timeoutMs = 4000)
        {
            int waitMs = Math.Max(1000, Math.Min(timeoutMs, 20000));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            byte[] keyFrame = GetLastKeyFrame();
            while ((keyFrame == null || keyFrame.Length == 0) && sw.ElapsedMilliseconds < waitMs)
            {
                Thread.Sleep(100);
                keyFrame = GetLastKeyFrame();
            }

            if (keyFrame == null || keyFrame.Length == 0)
            {
                return null;
            }

            return SnapshotCapturer.Capture(keyFrame, log, waitMs);
        }

        /// <summary>最近一帧音频（供新观看者开播即有声），无音频时返回 null。</summary>
        public AudioChunk GetLastAudioChunk()
        {
            lock (_sync)
            {
                return _lastAudio;
            }
        }

        /// <summary>最近一帧 AAC ADTS（供新 FLV/HLS 观看者开播即有声），无 AAC 时返回 null。</summary>
        public AudioChunk GetLastAudioAacChunk()
        {
            lock (_sync)
            {
                return _lastAac;
            }
        }

        public void AddSession(WebRtcPlaySession session)
        {
            lock (_sync)
            {
                _sessions[session.Id] = session;
            }
            RequestDeviceKeyFrame();
        }

        public void RemoveSession(Guid id)
        {
            lock (_sync)
            {
                _sessions.Remove(id);
            }
        }

        public void AddFlvSession(HttpFlvSession session)
        {
            lock (_sync)
            {
                _flvSessions[session.Id] = session;
            }
            RequestDeviceKeyFrame();
        }

        public void RemoveFlvSession(Guid id)
        {
            lock (_sync)
            {
                _flvSessions.Remove(id);
            }
        }

        public void AddWsSession(WebSocketFlvSession session)
        {
            lock (_sync)
            {
                _wsFlvSessions[session.Id] = session;
            }
            RequestDeviceKeyFrame();
        }

        public void RemoveWsSession(Guid id)
        {
            lock (_sync)
            {
                _wsFlvSessions.Remove(id);
            }
        }

        public HlsSession GetHls()
        {
            lock (_sync)
            {
                return _hls;
            }
        }

        /// <summary>获取（必要时创建）该流的 HLS 切片器；所有观看者共享同一个实例。</summary>
        public HlsSession EnsureHls(ILog log)
        {
            HlsSession created;
            lock (_sync)
            {
                if (_hls != null && _hls.IsRunning)
                {
                    return _hls;
                }
                created = new HlsSession(this, log);
                _hls = created;
            }
            created.Start();
            RequestDeviceKeyFrame();
            return created;
        }

        /// <summary>
        /// 请设备立即产生一个关键帧（GB28181 DeviceControl/IFameCmd=Send）。
        /// 新观看端接入时流往往已在 GOP 中间，只靠设备自己的 I 帧间隔要等半个 GOP（常见 3~12 秒），
        /// 期间浏览器只能显示绿屏；主动要一个 I 帧通常 1 秒内就能出画。
        /// 同一路流 3 秒内只请求一次，多个观看端同时打开时不重复发 SIP。
        /// </summary>
        internal void RequestDeviceKeyFrame()
        {
            long now = Environment.TickCount64;
            long last = Interlocked.Read(ref _lastKeyFrameRequestTicks);
            if (now - last < 3000)
            {
                return;
            }
            if (Interlocked.CompareExchange(ref _lastKeyFrameRequestTicks, now, last) != last)
            {
                return;
            }
            BuiltInStreamRegistry.RequestKeyFrame(Name);
        }

        /// <summary>切片器自行退出时摘除引用（由切片器自己调用，不再回调 Dispose）。</summary>
        public void DetachHls(Guid id)
        {
            lock (_sync)
            {
                if (_hls != null && _hls.Id == id)
                {
                    _hls = null;
                }
            }
        }

        public void CloseSessions()
        {
            WebRtcPlaySession[] sessions;
            HttpFlvSession[] flvSessions;
            WebSocketFlvSession[] wsFlvSessions;
            HlsSession hls;
            RecordSession record;
            HevcToH264Transcoder hevc;
            AudioAacTranscoder aac;
            lock (_sync)
            {
                sessions = _sessions.Values.ToArray();
                flvSessions = _flvSessions.Values.ToArray();
                wsFlvSessions = _wsFlvSessions.Values.ToArray();
                hls = _hls;
                record = _record;
                hevc = _hevc;
                aac = _aac;
                _sessions.Clear();
                _flvSessions.Clear();
                _wsFlvSessions.Clear();
                _hls = null;
                _record = null;
                _hevc = null;
                _aac = null;
                _recordStarted = false;
                _recordClosed = true;
            }
            foreach (var s in sessions)
            {
                s.Dispose();
            }
            foreach (var s in flvSessions)
            {
                s.Dispose();
            }
            foreach (var s in wsFlvSessions)
            {
                s.Dispose();
            }
            hls?.Dispose();
            record?.Dispose();
            hevc?.Dispose();
            aac?.Dispose();
        }
    }

    /// <summary>进程内流注册表（按 SSRC 十六进制索引），内置流媒体与探测接口共用。</summary>
    internal sealed class BuiltInStreamRegistry
    {
        private readonly ConcurrentDictionary<string, BuiltInStream> _streams =
            new ConcurrentDictionary<string, BuiltInStream>(StringComparer.OrdinalIgnoreCase);

        private ILog _log;
        private Func<string> _recordDirResolver;

        /// <summary>
        /// 录像子目录解析器：入参是流名（SSRC 8 位十六进制），返回相对录像根目录的子路径，
        /// 例如「设备码/通道码/20261106/video」；返回空表示直接写到根目录。
        /// 由宿主（GB28181.Server）启动时注入，用于按设备/通道/日期分目录落盘。
        /// </summary>
        internal static Func<string, string> StreamSubDirResolver;

        /// <summary>
        /// 关键帧请求器：入参是流名（SSRC 8 位十六进制），返回是否已向设备发出请求。
        /// 由宿主（GB28181.Server）启动时注入，内部按 SSRC 反查通道编码后下发
        /// GB28181 DeviceControl/IFameCmd=Send，让设备立刻产生一个 I 帧。
        /// </summary>
        internal static Func<string, bool> KeyFrameRequester;

        /// <summary>请求设备立即产生关键帧；未注入实现时静默跳过。</summary>
        internal static void RequestKeyFrame(string streamName)
        {
            var requester = KeyFrameRequester;
            if (requester == null || string.IsNullOrEmpty(streamName))
            {
                return;
            }
            try
            {
                requester(streamName);
            }
            catch
            {
                // 关键帧请求只是加速首帧，失败不影响正常播放，不能影响收流线程
            }
        }

        /// <summary>配置录像目录（由服务启动时注入；目录缺省时取 AppContext.BaseDirectory/recordings）。</summary>
        public void Configure(ILog log, Func<string> recordDirResolver)
        {
            _log = log;
            _recordDirResolver = recordDirResolver;
        }

        public BuiltInStream GetOrCreate(uint ssrc)
        {
            var log = _log;
            var resolver = _recordDirResolver;
            if (log == null)
            {
                log = Logger4Net.LogManager.GetLogger("RpcServer");
            }
            return _streams.GetOrAdd(ssrc.ToString("X8"),
                key => new BuiltInStream(ssrc, log, () => BuildRecordDir(resolver, key)));
        }

        /// <summary>录像目录 = 根目录 + 按设备/通道/日期生成的子目录（子目录缺失时退回根目录）。</summary>
        private static string BuildRecordDir(Func<string> rootResolver, string streamName)
        {
            string root = rootResolver == null ? "" : (rootResolver() ?? "");
            string sub = "";
            try
            {
                var hook = StreamSubDirResolver;
                if (hook != null)
                {
                    sub = (hook(streamName) ?? "").Trim().Trim('/', '\\');
                }
            }
            catch
            {
                sub = "";
            }
            if (string.IsNullOrEmpty(sub)) { return root; }
            root = string.IsNullOrWhiteSpace(root) ? "file" : root;
            return Path.Combine(root, sub);
        }

        public BuiltInStream Find(string streamName)
        {
            if (string.IsNullOrWhiteSpace(streamName))
            {
                return null;
            }
            BuiltInStream stream;
            return _streams.TryGetValue(streamName.Trim(), out stream) ? stream : null;
        }

        /// <summary>清理 60 秒没有 RTP 的流（设备停止推流后从列表消失）。</summary>
        public List<BuiltInStream> Snapshot()
        {
            Sweep();
            return _streams.Values.OrderByDescending(x => x.CreateStamp).ToList();
        }

        /// <summary>
        /// 回收空闲流：60 秒没有 RTP 就摘除并关闭会话/录像文件。
        /// 由服务定时调用（不能只依赖 getMediaList 被轮询，否则停止推流后录像文件永远不封）。
        /// </summary>
        public void Sweep()
        {
            long now = Environment.TickCount64;
            foreach (var kv in _streams.ToArray())
            {
                if (now - kv.Value.LastRtpTicks > 60_000 && _streams.TryRemove(kv.Key, out var removed))
                {
                    removed.CloseSessions();
                }
            }
        }

        public void Clear()
        {
            foreach (var kv in _streams.ToArray())
            {
                if (_streams.TryRemove(kv.Key, out var removed))
                {
                    removed.CloseSessions();
                }
            }
        }
    }

    /// <summary>RTP 收流（UDP），端口与 ZLM 的 rtp_proxy.port 保持一致（本环境 9000）。</summary>
    internal sealed class BuiltInRtpServer : IDisposable
    {
        private readonly BuiltInStreamRegistry _registry;
        private readonly ILog _log;

        private UdpClient _udp;
        private CancellationTokenSource _cts;
        private Task _loop;

        public int Port { get; private set; }

        public BuiltInRtpServer(BuiltInStreamRegistry registry, ILog log)
        {
            _registry = registry;
            _log = log;
        }

        public void Start(int port)
        {
            Stop();
            var udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));
            udp.Client.ReceiveBufferSize = 4 * 1024 * 1024;

            _udp = udp;
            Port = port;
            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => ReceiveLoop(_cts.Token));
            _log.Info("内置流媒体：RTP 收流已监听 udp/" + port);
        }

        private async Task ReceiveLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult result;
                try
                {
                    result = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _log.Warn("内置流媒体：接收 RTP 失败 " + ex.Message);
                    continue;
                }

                uint ssrc;
                byte[] payload;
                if (!TryGetPayload(result.Buffer, out ssrc, out payload))
                {
                    continue;
                }

                try
                {
                    _registry.GetOrCreate(ssrc).Feed(payload);
                }
                catch (Exception ex)
                {
                    _log.Warn("内置流媒体：解析流 " + ssrc.ToString("X8") + " 失败 " + ex.Message);
                }
            }
        }

        /// <summary>去掉 RTP 头（含 CSRC / 扩展头），返回 PS 载荷与 SSRC。</summary>
        internal static bool TryGetPayload(byte[] packet, out uint ssrc, out byte[] payload)
        {
            ssrc = 0;
            payload = null;
            if (packet == null || packet.Length < 12)
            {
                return false;
            }
            if ((packet[0] >> 6) != 2)
            {
                return false;
            }

            int csrcCount = packet[0] & 0x0F;
            int offset = 12 + csrcCount * 4;
            bool hasExtension = (packet[0] & 0x10) != 0;
            if (hasExtension)
            {
                if (packet.Length < offset + 4)
                {
                    return false;
                }
                int extWords = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(offset + 2, 2));
                offset += 4 + extWords * 4;
            }
            if (offset >= packet.Length)
            {
                return false;
            }

            ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(8, 4));
            payload = new byte[packet.Length - offset];
            Buffer.BlockCopy(packet, offset, payload, 0, payload.Length);
            return true;
        }

        public void Stop()
        {
            try
            {
                _cts?.Cancel();
            }
            catch
            {
                // ignore
            }
            try
            {
                _udp?.Close();
            }
            catch
            {
                // ignore
            }
            _udp = null;
            _cts = null;
            _loop = null;
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
