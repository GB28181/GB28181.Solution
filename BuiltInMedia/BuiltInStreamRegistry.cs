using System;
using System.Buffers;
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
        /// <summary>是否录像（配置关闭时完全不建录像会话，省磁盘 IO）</summary>
        private readonly bool _recordEnabled;
        /// <summary>是否允许 HEVC 软转码（配置关闭时 HEVC 流只告警不启 ffmpeg，省 CPU）</summary>
        private readonly bool _transcodeEnabled;
        private bool _transcodeDisabledLogged;
        private HlsSession _hls;
        private RecordSession _record;

        /// <summary>GOP 缓存上限：超过则丢弃整个缓存，避免异常码流把内存堆满</summary>
        private const int MaxGopFrames = 600;
        private const long MaxGopBytes = 16L * 1024 * 1024;

        private readonly long _createTicks = Environment.TickCount64;
        private byte[] _lastKeyFrame;
        /// <summary>已收到的关键帧数量：只有第 2 个及之后的关键帧才可能是完整的</summary>
        private int _keyFrameCount;
        /// <summary>
        /// GOP 缓存：自最近一个「可信关键帧」起的全部视频帧，新观看端接入时整体补发，实现秒开。
        /// 只缓存视频帧（音频由 GetLastAudioChunk / GetLastAudioAacChunk 单独补发）。
        /// </summary>
        private readonly List<MediaFrame> _gopCache = new List<MediaFrame>();
        private bool _gopActive;
        private long _gopBytes;
        /// <summary>实测视频帧率（每 2 秒按到达帧数重算；0 表示未知），用于换算 FLV 时间戳步长</summary>
        private volatile int _measuredFps;
        private long _fpsWindowStartTicks;
        private int _fpsWindowFrames;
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

        public BuiltInStream(uint ssrc, ILog log, Func<string> recordDirResolver,
            bool recordEnabled = true, bool transcodeEnabled = true)
        {
            Ssrc = ssrc;
            _log = log;
            _recordDirResolver = recordDirResolver;
            _recordEnabled = recordEnabled;
            _transcodeEnabled = transcodeEnabled;
            // ZLM 的流名就是 SSRC 的 8 位大写十六进制
            Name = ssrc.ToString("X8");
            CreateStamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            LastRtpTicks = _createTicks;
        }

        /// <summary>是否检测到音频轨（FLV SoundFormat：7=G711A，8=G711U），0 表示无。</summary>
        public byte AudioFormat => _audioFormat;

        /// <summary>由 SPS 解析出的画面宽（像素），未知为 0；供 getMediaList 返回真实尺寸。</summary>
        public int VideoWidth => _assembler.Width;

        /// <summary>由 SPS 解析出的画面高（像素），未知为 0。</summary>
        public int VideoHeight => _assembler.Height;

        /// <summary>SPS VUI 声明的帧率，未知为 0（为 0 时调用方回退到实测帧率）。</summary>
        public int SpsFps => _assembler.SpsFps;

        /// <summary>实测视频帧率（每 2 秒重算，0 表示未知）。</summary>
        public int MeasuredFps => _measuredFps;

        /// <summary>是否已收到可信关键帧（可正常解码）：getMediaList 的 ready 依据此判断。</summary>
        public bool VideoReady
        {
            get
            {
                lock (_sync)
                {
                    return _lastKeyFrame != null && _lastKeyFrame.Length > 0;
                }
            }
        }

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
            Feed(psPayload, 0, psPayload == null ? 0 : psPayload.Length);
        }

        /// <summary>吃收流缓冲区的一段（offset/count），省掉每包一份载荷数组的分配与拷贝。</summary>
        public void Feed(byte[] psPayload, int offset, int count)
        {
            LastRtpTicks = Environment.TickCount64;
            // 收到 RTP 即开始录像（首关键帧到达后才会真正建文件）；配置关闭录像时跳过
            if (_recordEnabled && !_recordStarted && !_recordClosed)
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
            _demuxer.Feed(psPayload, offset, count,
                (es, pts) => RouteVideo(es, pts),
                OnAudioFrame);
        }

        /// <summary>
        /// 视频 ES 路由：H.264 直通既有组帧链路；HEVC 起 ffmpeg 转码成 H.264 后
        /// 回填同一个组帧器，下游 WebRTC/FLV/HLS/录像无需感知编码切换。
        /// PSM 缺失时用 NAL 头兜底推断（VPS 是 HEVC 独有类型，判定可靠）。
        /// </summary>
        private void RouteVideo(byte[] es, long pts)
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
                if (!_transcodeEnabled)
                {
                    if (!_transcodeDisabledLogged)
                    {
                        _transcodeDisabledLogged = true;
                        _log.Warn("内置流媒体：流 " + Name
                                  + " 为 HEVC，但配置已关闭转码（TranscodeEnabled=false），该流无法播放");
                    }
                    return;
                }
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
                        _gopCache.Clear();
                        _gopBytes = 0;
                        _gopActive = false;
                    }
                }
                EnsureTranscoder().Feed(es);
                return;
            }

            // H.264 或无法判定：保持既有直通行为
            _assembler.Feed(es, pts, OnFrame);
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

        private void OnFrame(byte[] frame, bool isKeyFrame, long pts)
        {
            WebRtcPlaySession[] sessions;
            HttpFlvSession[] flvSessions;
            WebSocketFlvSession[] wsFlvSessions;
            HlsSession hls;
            RecordSession record;
            bool needKeyFrame;
            long now = Environment.TickCount64;
            lock (_sync)
            {
                UpdateMeasuredFps(now);
                if (isKeyFrame)
                {
                    _keyFrameCount++;
                    // 任何关键帧都可作为 GOP 缓存起点：IDR 自带 SPS/PPS、本身可独立解码，
                    // 新观看端补发后即可出图。此前「流已运行超过 3 秒的首个关键帧不缓存」会让
                    // I 帧间隔 12.7 秒的通道在起播后最长十几秒才建立缓存，期间接入的播放器
                    // 只能干等下一个 I 帧，表现为长时间停在「等待关键帧」。
                    if (_keyFrameCount == 1 && now - _createTicks > KeyFrameTrustWindowMs)
                    {
                        _log.Debug("内置流媒体：流 " + Name + " 首个关键帧为 GOP 中间接入（流已运行 "
                                   + AliveSeconds + " 秒，" + frame.Length + " 字节），仍作为缓存起点");
                    }
                    _lastKeyFrame = frame;
                    // 以关键帧为起点重建 GOP 缓存，供新观看端整体补发实现秒开；
                    // 同时保留每帧 PTS，补发时按源时间轴推进时间戳（不会快进/压扁）
                    _gopCache.Clear();
                    _gopBytes = 0;
                    _gopCache.Add(MediaFrame.Video(frame, pts));
                    _gopBytes += frame.Length;
                    _gopActive = true;
                }
                else if (_gopActive)
                {
                    if (_gopCache.Count >= MaxGopFrames || _gopBytes + frame.Length > MaxGopBytes)
                    {
                        // 设备长时间不发 I 帧导致 GOP 过长：丢弃缓存并退回「等下一个关键帧」，
                        // 避免内存无限增长与超长回放
                        _gopActive = false;
                        _gopCache.Clear();
                        _gopBytes = 0;
                        _log.Warn("内置流媒体：流 " + Name + " GOP 缓存超过上限，本轮不提供秒开");
                    }
                    else
                    {
                        _gopCache.Add(MediaFrame.Video(frame, pts));
                        _gopBytes += frame.Length;
                    }
                }
                sessions = _sessions.Values.ToArray();
                flvSessions = _flvSessions.Values.ToArray();
                wsFlvSessions = _wsFlvSessions.Values.ToArray();
                hls = _hls;
                record = _record;
                // HLS 的切片必须落在关键帧上：首个切片要等「开始切片后的下一个关键帧」才能封片，
                // 只靠摄像机自然的 I 帧间隔（实测 12.7 秒）会让 HLS 起播等十几秒。
                // 因此 HLS 还没有任何切片时也按 3 秒节流催关键帧，把首个切片压到 3~4 秒。
                needKeyFrame = !_gopActive || (hls != null && !hls.HasSegment);
            }

            // 还没有可解码的关键帧时持续重试 IFameCmd（RequestDeviceKeyFrame 内部 3 秒节流）：
            // 会话建立时那一次请求可能正好赶上 SIP 会话刚创建、设备还没开始推流，
            // 或设备忽略了单次请求；只请求一次会让播放器干等一整个 I 帧间隔（实测 12.7 秒）。
            // 实测设备对 IFameCmd 的响应约 0.5 秒，重试能把起播稳定压到 1 秒以内。
            if (needKeyFrame
                && (sessions.Length + flvSessions.Length + wsFlvSessions.Length > 0 || hls != null))
            {
                RequestDeviceKeyFrame();
            }

            foreach (var s in sessions)
            {
                s.Enqueue(frame, isKeyFrame, pts);
            }
            foreach (var s in flvSessions)
            {
                s.EnqueueVideo(frame, pts);
            }
            foreach (var s in wsFlvSessions)
            {
                s.EnqueueVideo(frame, pts);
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

        /// <summary>GOP 缓存快照：从最近可信关键帧起的视频帧，新观看端接入时整体补发实现秒开；无缓存返回空。</summary>
        public List<MediaFrame> GetGopCache()
        {
            lock (_sync)
            {
                if (!_gopActive || _gopCache.Count == 0)
                {
                    return new List<MediaFrame>();
                }
                return new List<MediaFrame>(_gopCache);
            }
        }

        /// <summary>FLV 视频时间戳步长（毫秒）：按实测帧率换算，未测出时按 25fps。详见 UpdateMeasuredFps。</summary>
        public int GetVideoStepMs()
        {
            int fps = _measuredFps;
            if (fps < 5 || fps > 60)
            {
                return 40;
            }
            return Math.Max(1, (int)Math.Round(1000.0 / fps));
        }

        /// <summary>
        /// 按视频帧到达速率估算帧率（每 2 秒重算一次）。
        /// 用到达速率而非「上一帧到这一帧的间隔」：PS 解复用常把一批帧一次交付，
        /// 若按瞬时间隔算会把帧率算得极高，FLV 时间戳被压扁，播放端表现为快进/抖动。
        /// </summary>
        private void UpdateMeasuredFps(long now)
        {
            if (_fpsWindowStartTicks == 0)
            {
                _fpsWindowStartTicks = now;
            }
            _fpsWindowFrames++;
            long elapsed = now - _fpsWindowStartTicks;
            if (elapsed >= 2000)
            {
                double fps = _fpsWindowFrames * 1000.0 / elapsed;
                if (fps >= 5 && fps <= 60)
                {
                    _measuredFps = (int)Math.Round(fps);
                }
                _fpsWindowStartTicks = now;
                _fpsWindowFrames = 0;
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
        private bool _recordEnabled = true;
        private bool _transcodeEnabled = true;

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

        /// <summary>
        /// 观看端数量查询器：入参是 SSRC，返回当前正在看这一路的人数。
        /// 服务启动时由内置流媒体注册，供「停止点播时如果还有别人在看，就不断开设备流」判断使用。
        /// </summary>
        internal static Func<uint, int> ViewerCountProbe;

        /// <summary>
        /// 流存活查询器：入参是 SSRC 与允许的最大静默毫秒数，返回最近是否有 RTP。
        /// 流不存在时返回 null（未知），供「复用点播会话前先确认设备还在推流」判断使用。
        /// </summary>
        internal static Func<uint, int, bool?> StreamAliveProbe;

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
                bool sent = requester(streamName);
                // 每个流最多每 3 秒一条，便于排查「请求了但设备不响应」的情况
                LogManager.GetLogger("RpcServer")
                    .Debug("内置流媒体：关键帧请求 SSRC=" + streamName + " 结果=" + (sent ? "已下发" : "未下发"));
            }
            catch
            {
                // 关键帧请求只是加速首帧，失败不影响正常播放，不能影响收流线程
            }
        }

        /// <summary>配置录像目录与会话开关（由服务启动时注入；目录缺省时取 AppContext.BaseDirectory/recordings）。</summary>
        public void Configure(ILog log, Func<string> recordDirResolver,
            bool recordEnabled = true, bool transcodeEnabled = true)
        {
            _log = log;
            _recordDirResolver = recordDirResolver;
            _recordEnabled = recordEnabled;
            _transcodeEnabled = transcodeEnabled;
        }

        public BuiltInStream GetOrCreate(uint ssrc)
        {
            var log = _log;
            var resolver = _recordDirResolver;
            bool recordEnabled = _recordEnabled;
            bool transcodeEnabled = _transcodeEnabled;
            if (log == null)
            {
                log = Logger4Net.LogManager.GetLogger("RpcServer");
            }
            return _streams.GetOrAdd(ssrc.ToString("X8"),
                key => new BuiltInStream(ssrc, log, () => BuildRecordDir(resolver, key),
                    recordEnabled, transcodeEnabled));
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

        /// <summary>某路流当前的观看端数量（HTTP-FLV / WS-FLV / WebRTC / HLS），0 表示没人看。</summary>
        public int ViewerCountOf(uint ssrc)
        {
            BuiltInStream stream;
            return _streams.TryGetValue(ssrc.ToString("X8"), out stream) ? stream.ReaderCount : 0;
        }

        /// <summary>
        /// 某路流最近 maxAgeMs 毫秒内是否收到过 RTP（判断设备是否仍在往这里推流）。
        /// 流不存在时返回 null，由调用方决定按「无法判断」还是「已停推」处理。
        /// </summary>
        public bool? IsStreamAlive(uint ssrc, int maxAgeMs)
        {
            BuiltInStream stream;
            if (!_streams.TryGetValue(ssrc.ToString("X8"), out stream))
            {
                return null;
            }
            return Environment.TickCount64 - stream.LastRtpTicks <= maxAgeMs;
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
        private TcpListener _tcp;
        private CancellationTokenSource _cts;
        private Task _loop;
        private Task _acceptLoop;

        /// <summary>收包缓冲：所有 RTP 包共用一块，避免 UdpClient.ReceiveAsync 每包 new byte[]。</summary>
        private readonly byte[] _recvBuffer = new byte[64 * 1024];
        private readonly EndPoint _recvFrom = new IPEndPoint(IPAddress.Any, 0);

        /// <summary>乱序缓存的轮询间隔（毫秒）：出现空洞时以此粒度检查是否需要跳过丢失包</summary>
        private const int ReorderTickMs = 20;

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

            // 同一端口号再起一个 TCP 监听：SDP 配 StreamProtocol=Tcp、a=setup:passive 时，
            // 设备会主动连到平台的媒体端口推 RTP（TCP/UDP 端口空间独立，不冲突）。
            try
            {
                var tcp = new TcpListener(IPAddress.Any, port);
                tcp.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                tcp.Start(64);
                _tcp = tcp;
                _acceptLoop = Task.Run(() => AcceptLoopAsync(tcp, _cts.Token));
                _log.Info("内置流媒体：RTP 收流已监听 tcp/" + port + "（setup:passive）");
            }
            catch (Exception ex)
            {
                _log.Warn("内置流媒体：TCP 收流监听 " + port + " 失败，仅 UDP 可用：" + ex.Message);
            }
        }

        private async Task ReceiveLoop(CancellationToken ct)
        {
            // 每路 SSRC 一个乱序缓存：按 RTP 序号排队后再交付，避免乱序打乱 PS 起始码导致花屏
            var buffers = new Dictionary<uint, RtpReorderBuffer>();
            bool hasPending = false;
            int packetCounter = 0;
            // 跨轮次保留在途接收：短超时轮询补发乱序包时不能丢弃已发出的 Receive，
            // 否则每轮都会被扔掉一个包（原实现每 20ms 丢一包，间歇性花屏/卡顿）。
            Task<SocketReceiveFromResult> pendingRecv = null;
            while (!ct.IsCancellationRequested)
            {
                int length;
                try
                {
                    var socket = _udp?.Client;
                    if (socket == null)
                    {
                        break;
                    }
                    if (pendingRecv == null)
                    {
                        pendingRecv = socket.ReceiveFromAsync(_recvBuffer.AsMemory(), SocketFlags.None, _recvFrom, ct).AsTask();
                    }
                    if (hasPending)
                    {
                        // 有乱序包在等空洞：用短促超时轮询，既能按时补发，又不影响正常收包
                        var tick = Task.Delay(ReorderTickMs, ct);
                        var finished = await Task.WhenAny(pendingRecv, tick).ConfigureAwait(false);
                        if (finished != pendingRecv)
                        {
                            hasPending = FlushStale(buffers);
                            continue;
                        }
                    }
                    var received = await pendingRecv.ConfigureAwait(false);
                    pendingRecv = null;
                    length = received.ReceivedBytes;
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
                    pendingRecv = null;
                    _log.Warn("内置流媒体：接收 RTP 失败 " + ex.Message);
                    continue;
                }

                uint ssrc = 0;
                try
                {
                    if (!FeedPacket(buffers, _recvBuffer, length, out ssrc))
                    {
                        continue;
                    }
                    hasPending = AnyPending(buffers);

                    // 顺带定期清理长期无流量的乱序缓存，避免长时间运行后字典无限增长
                    if ((++packetCounter & 0xFF) == 0)
                    {
                        EvictIdleBuffers(buffers);
                    }
                }
                catch (Exception ex)
                {
                    _log.Warn("内置流媒体：解析流 " + ssrc.ToString("X8") + " 失败 " + ex.Message);
                }
            }
        }

        /// <summary>解出 RTP 头并把载荷交给对应流的乱序缓存；返回 false 表示不是有效 RTP 包。</summary>
        private bool FeedPacket(Dictionary<uint, RtpReorderBuffer> buffers, byte[] packet, int length, out uint ssrc)
        {
            if (!TryGetPayload(packet, length, out ssrc, out ushort seq, out int payloadOffset, out int payloadLength))
            {
                return false;
            }
            if (!buffers.TryGetValue(ssrc, out var rb))
            {
                rb = new RtpReorderBuffer(_registry.GetOrCreate(ssrc));
                buffers[ssrc] = rb;
            }
            rb.Push(seq, packet, payloadOffset, payloadLength, Environment.TickCount64);
            return true;
        }

        /// <summary>接受设备的 TCP 推流连接（a=setup:passive），每条连接独立收发。</summary>
        private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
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
                    _log.Warn("内置流媒体：TCP 接受连接失败：" + ex.Message);
                    continue;
                }
                _ = Task.Run(() => TcpReceiveLoopAsync(client, ct));
            }
        }

        /// <summary>
        /// 一路 TCP 收流：按 GB28181 要求的 RFC4571 分帧（2 字节大端长度 + RTP 包）读取；
        /// 兼容少数设备沿用 RTSP 风格的 '$'(0x24) + channel + 2 字节长度 头。
        /// TCP 是有序流，乱序缓存仍保留，用于兜底设备内部乱序与缺包。
        /// </summary>
        private async Task TcpReceiveLoopAsync(TcpClient client, CancellationToken ct)
        {
            var buffers = new Dictionary<uint, RtpReorderBuffer>();
            var packet = new byte[64 * 1024];
            var header = new byte[4];
            int packetCounter = 0;
            string peer = "?";
            try
            {
                peer = client.Client.RemoteEndPoint?.ToString() ?? "?";
                client.NoDelay = true;
                using (client)
                using (var stream = client.GetStream())
                {
                    _log.Info("内置流媒体：TCP 收流连接建立 " + peer);
                    while (!ct.IsCancellationRequested)
                    {
                        if (!await ReadExactAsync(stream, header, 2, ct).ConfigureAwait(false))
                        {
                            break;
                        }
                        int length;
                        if (header[0] == 0x24)
                        {
                            // '$' + channel + 2 字节长度
                            if (!await ReadExactAsync(stream, header, 2, ct).ConfigureAwait(false))
                            {
                                break;
                            }
                            length = (header[0] << 8) | header[1];
                        }
                        else
                        {
                            length = (header[0] << 8) | header[1];
                        }

                        if (length <= 0 || length > packet.Length)
                        {
                            _log.Warn("内置流媒体：TCP 收流帧长度异常 " + length + "（" + peer + "），断开该连接");
                            break;
                        }
                        if (!await ReadExactAsync(stream, packet, length, ct).ConfigureAwait(false))
                        {
                            break;
                        }

                        if (TryGetPayload(packet, length, out uint ssrc, out ushort seq,
                                out int payloadOffset, out int payloadLength))
                        {
                            if (!buffers.TryGetValue(ssrc, out var rb))
                            {
                                rb = new RtpReorderBuffer(_registry.GetOrCreate(ssrc));
                                buffers[ssrc] = rb;
                            }
                            rb.PushOrdered(seq, packet, payloadOffset, payloadLength, Environment.TickCount64);
                            if ((++packetCounter & 0xFF) == 0)
                            {
                                EvictIdleBuffers(buffers);
                            }
                        }
                        else
                        {
                            _log.Debug("内置流媒体：TCP 收流 " + peer + " 收到非 RTP 包，已忽略");
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 服务停止
            }
            catch (ObjectDisposedException)
            {
                // 服务停止
            }
            catch (Exception ex)
            {
                _log.Warn("内置流媒体：TCP 收流 " + peer + " 中断：" + ex.Message);
            }
            finally
            {
                // 连接断开：TCP 有序交付，没有待排包；这里只负责日志与清理
                _log.Info("内置流媒体：TCP 收流连接关闭 " + peer);
            }
        }

        /// <summary>从网络流读满 count 字节；对端关闭返回 false。</summary>
        private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, int count, CancellationToken ct)
        {
            int read = 0;
            while (read < count)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(read, count - read), ct).ConfigureAwait(false);
                if (n <= 0)
                {
                    return false;
                }
                read += n;
            }
            return true;
        }

        private static bool AnyPending(Dictionary<uint, RtpReorderBuffer> buffers)
        {
            foreach (var kv in buffers)
            {
                if (kv.Value.HasPending)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool FlushStale(Dictionary<uint, RtpReorderBuffer> buffers)
        {
            long now = Environment.TickCount64;
            bool any = false;
            foreach (var kv in buffers)
            {
                if (kv.Value.FlushStale(now))
                {
                    any = true;
                }
            }
            return any;
        }

        private static void EvictIdleBuffers(Dictionary<uint, RtpReorderBuffer> buffers)
        {
            if (buffers.Count == 0)
            {
                return;
            }
            long now = Environment.TickCount64;
            List<uint> dead = null;
            foreach (var kv in buffers)
            {
                if (now - kv.Value.LastPushTicks > 60_000)
                {
                    (dead ??= new List<uint>()).Add(kv.Key);
                }
            }
            if (dead != null)
            {
                foreach (var key in dead)
                {
                    if (buffers.TryGetValue(key, out var rb))
                    {
                        // 待排包是从 ArrayPool 租的，丢弃前必须归还
                        rb.DiscardPending();
                    }
                    buffers.Remove(key);
                }
            }
        }

        /// <summary>去掉 RTP 头（含 CSRC / 扩展头），返回 PS 载荷在 packet 中的偏移与长度、SSRC 与 RTP 序号。
        /// 不做拷贝：调用方直接把 offset/length 交给 PS 解复用（解复用会把字节收进自己的缓冲）。</summary>
        internal static bool TryGetPayload(byte[] packet, int packetLength, out uint ssrc, out ushort seq,
            out int payloadOffset, out int payloadLength)
        {
            ssrc = 0;
            seq = 0;
            payloadOffset = 0;
            payloadLength = 0;
            if (packet == null || packetLength < 12 || packetLength > packet.Length)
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
                if (packetLength < offset + 4)
                {
                    return false;
                }
                int extWords = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(offset + 2, 2));
                offset += 4 + extWords * 4;
            }
            if (offset >= packetLength)
            {
                return false;
            }

            ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(8, 4));
            seq = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2, 2));
            payloadOffset = offset;
            payloadLength = packetLength - offset;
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
            try
            {
                _tcp?.Stop();
            }
            catch
            {
                // ignore
            }
            _udp = null;
            _tcp = null;
            _cts = null;
            _loop = null;
            _acceptLoop = null;
        }

        public void Dispose()
        {
            Stop();
        }
    }

    /// <summary>
    /// 单路 RTP 乱序缓存（对应 ZLM/SRS 的 RTP sort buffer）：
    /// 按 RTP 序号排队后再交付给 PS 解复用，只在出现空洞时短暂等待，
    /// 避免 UDP 乱序把 PS 起始码打乱导致花屏/音频噪声。只由收流线程使用，无需加锁。
    /// </summary>
    internal sealed class RtpReorderBuffer
    {
        /// <summary>乱序窗口：最多缓存多少个待排包</summary>
        private const int WindowSize = 64;
        /// <summary>出现空洞后最多等多久（毫秒）才跳过丢失包继续交付</summary>
        private const int MaxHoldMs = 40;

        /// <summary>待排包：数据从 ArrayPool 租用并拷贝（收流缓冲会被下一个包覆盖），交付后归还。</summary>
        private struct PendingPacket
        {
            public byte[] Buffer;
            public int Length;
        }

        private readonly BuiltInStream _stream;
        private readonly Dictionary<int, PendingPacket> _pending = new Dictionary<int, PendingPacket>();
        private int _nextSeq = -1;
        private long _lastAdvanceTicks;

        public RtpReorderBuffer(BuiltInStream stream)
        {
            _stream = stream;
        }

        /// <summary>最近一次收到包的时间，供收流线程清理长期无流量的缓存</summary>
        public long LastPushTicks { get; private set; }

        public bool HasPending => _pending.Count > 0;

        public void Push(ushort seq, byte[] payload, int offset, int length, long now)
        {
            LastPushTicks = now;
            int s = seq;
            if (_nextSeq < 0)
            {
                _nextSeq = s;
                _lastAdvanceTicks = now;
            }

            // 有符号差值：正常递增与 65535→0 回绕都能得到正确的前后关系
            int delta = (short)(s - _nextSeq);
            if (delta < 0)
            {
                // 迟到/重复包：补进去只会打乱 PS 时间轴，直接丢弃
                return;
            }
            if (delta == 0)
            {
                Emit(payload, offset, length, now);
                _nextSeq = (s + 1) & 0xFFFF;
                DrainPending(now);
                return;
            }
            if (delta > WindowSize * 4)
            {
                // 序号大幅跳变：多半是设备重启/换流，以当前包为基准重新对齐，避免把整段都当乱序缓存
                ClearPending();
                Emit(payload, offset, length, now);
                _nextSeq = (s + 1) & 0xFFFF;
                return;
            }

            if (_pending.Count >= WindowSize)
            {
                // 待排包过多：不再等空洞，跳过并交付最小的待排包
                SkipHoleAndDrain(now);
            }
            if (_pending.TryGetValue(s, out var old))
            {
                ArrayPool<byte>.Shared.Return(old.Buffer);
            }
            var buf = ArrayPool<byte>.Shared.Rent(length);
            Buffer.BlockCopy(payload, offset, buf, 0, length);
            _pending[s] = new PendingPacket { Buffer = buf, Length = length };
        }

        /// <summary>
        /// TCP 收流专用：TCP 是有序流，收到即交付，序号跳变（设备重连/丢包）时直接对齐。
        /// 不能复用「等空洞」逻辑：设备跳号后每个包都会白等一个重排超时，吞吐会被压到几十包/秒。
        /// </summary>
        public void PushOrdered(ushort seq, byte[] payload, int offset, int length, long now)
        {
            LastPushTicks = now;
            Emit(payload, offset, length, now);
            _nextSeq = (seq + 1) & 0xFFFF;
        }

        /// <summary>丢弃待排包并归还缓冲（清理长期无流量的 SSRC 时调用）。</summary>
        public void DiscardPending()
        {
            ClearPending();
        }

        /// <summary>空洞超时后跳过丢失包继续交付（由收流线程定时调用）；返回是否仍有待排包。</summary>
        public bool FlushStale(long now)
        {
            if (_pending.Count > 0 && now - _lastAdvanceTicks > MaxHoldMs)
            {
                SkipHoleAndDrain(now);
            }
            return _pending.Count > 0;
        }

        private void Emit(byte[] payload, int offset, int length, long now)
        {
            _lastAdvanceTicks = now;
            _stream.Feed(payload, offset, length);
        }

        private void DrainPending(long now)
        {
            while (_pending.TryGetValue(_nextSeq, out var p))
            {
                _pending.Remove(_nextSeq);
                _lastAdvanceTicks = now;
                _stream.Feed(p.Buffer, 0, p.Length);
                ArrayPool<byte>.Shared.Return(p.Buffer);
                _nextSeq = (_nextSeq + 1) & 0xFFFF;
            }
        }

        /// <summary>丢弃全部待排包（租用的缓冲必须归还，否则 ArrayPool 会被掏空）。</summary>
        private void ClearPending()
        {
            foreach (var kv in _pending)
            {
                ArrayPool<byte>.Shared.Return(kv.Value.Buffer);
            }
            _pending.Clear();
        }

        private void SkipHoleAndDrain(long now)
        {
            // 找到最小的待排序号，跳过中间空洞，从它开始按序交付
            int min = int.MaxValue;
            foreach (var kv in _pending)
            {
                if (kv.Key < min)
                {
                    min = kv.Key;
                }
            }
            if (min == int.MaxValue)
            {
                return;
            }
            _nextSeq = min;
            DrainPending(now);
        }
    }
}
