using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using GB28181.Logger4Net;

namespace GB28181.BuiltInMedia
{
    /// <summary>
    /// 一路流的 HLS 切片器（不是每个观看者一个实例）：
    /// 把 H.264 帧封装成 MPEG-TS，按关键帧切成 2 秒左右的切片，
    /// 所有观看者共享同一组切片与播放列表，人数增加不额外占用 CPU/带宽。
    /// </summary>
    internal sealed class HlsSession : IDisposable
    {
        private const int IdleTimeoutSeconds = 30;      // 无播放请求自动停止
        private const int MaxQueuedFrames = 240;
        private const int MaxSegments = 6;              // 保留最近 6 片（约 12 秒）
        private const int TargetSegmentMs = 2000;       // 至少 2 秒切一刀，必须落在关键帧
        private const int FirstSegmentWaitMs = 8000;    // 等首个关键帧 + 2 秒切片，太短会返回空清单

        private readonly Guid _id = Guid.NewGuid();
        private readonly BuiltInStream _stream;
        private readonly ILog _log;
        private readonly Channel<byte[]> _frames;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly object _sync = new object();
        private readonly List<HlsSegment> _segments = new List<HlsSegment>(MaxSegments + 2);
        private readonly TaskCompletionSource<bool> _firstSegment =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        private MemoryStream _current = new MemoryStream();
        private MpegTsMuxer _muxer = new MpegTsMuxer();
        private long _lastAccessTicks = Environment.TickCount64;
        private long _startTicks = Environment.TickCount64;
        private long _segmentStartMs = -1;
        private int _nextIndex = 1;
        private int _disposed;
        private volatile bool _running;

        public Guid Id => _id;
        public bool IsRunning => _running;

        /// <summary>是否已切出至少一个切片（起播前为 false，此时需要向设备催关键帧）。</summary>
        public bool HasSegment
        {
            get
            {
                lock (_sync)
                {
                    return _segments.Count > 0;
                }
            }
        }

        public HlsSession(BuiltInStream stream, ILog log)
        {
            _stream = stream;
            _log = log;
            _frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(MaxQueuedFrames)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleWriter = false,
                SingleReader = true
            });
        }

        public void Start()
        {
            _running = true;
            _ = Task.Run(RunAsync);
            _log.Info("内置流媒体：HLS 切片器启动 " + _id.ToString("N") + "，stream=" + _stream.Name);
        }

        public void Enqueue(byte[] frame)
        {
            if (!_running || Volatile.Read(ref _disposed) != 0 || frame == null)
            {
                return;
            }
            _frames.Writer.TryWrite(frame);
        }

        /// <summary>AAC ADTS 音频帧（统一转码后分发）：直接写入当前切片；切片未开始（等首关键帧）时丢弃。</summary>
        public void EnqueueAudioAac(byte[] adts, long pts90)
        {
            if (!_running || Volatile.Read(ref _disposed) != 0 || adts == null)
            {
                return;
            }
            lock (_sync)
            {
                if (_disposed != 0 || _current == null)
                {
                    return;
                }
                _muxer.WriteAudioFrame(_current, adts, pts90, PsVideoDemuxer.CodecAac);
            }
        }

        /// <summary>播放列表/切片被请求时刷新活跃时间，避免观看中被回收。</summary>
        public void Touch()
        {
            Interlocked.Exchange(ref _lastAccessTicks, Environment.TickCount64);
        }

        private async Task RunAsync()
        {
            var lastIdleCheck = Environment.TickCount64;
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    long now = Environment.TickCount64;
                    if (now - lastIdleCheck >= 1000)
                    {
                        lastIdleCheck = now;
                        if (now - Interlocked.Read(ref _lastAccessTicks) > IdleTimeoutSeconds * 1000)
                        {
                            _log.Info("内置流媒体：HLS 切片器 " + _id.ToString("N")
                                      + " " + IdleTimeoutSeconds + " 秒无播放请求，关闭");
                            break;
                        }
                    }

                    byte[] frame;
                    using (var readCts = new CancellationTokenSource())
                    {
                        readCts.CancelAfter(TimeSpan.FromSeconds(1));
                        try
                        {
                            frame = await _frames.Reader.ReadAsync(readCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            continue;
                        }
                    }

                    WriteFrame(frame);
                }
            }
            catch (OperationCanceledException)
            {
                // 服务停止
            }
            catch (ChannelClosedException)
            {
                // 流被关闭（切换/停止流媒体）
            }
            catch (ObjectDisposedException)
            {
                // 服务停止
            }
            catch (Exception ex)
            {
                _log.Warn("内置流媒体：HLS 切片失败 " + ex.Message);
            }
            finally
            {
                Dispose();
            }
        }

        private void WriteFrame(byte[] frame)
        {
            bool keyFrame = IsKeyFrame(frame);
            long ptsMs = Environment.TickCount64 - _startTicks;

            lock (_sync)
            {
                if (_disposed != 0)
                {
                    return;
                }

                if (_segmentStartMs < 0)
                {
                    // 从关键帧开始切，保证每个切片都能独立解码
                    if (!keyFrame)
                    {
                        return;
                    }
                    StartSegment(ptsMs);
                }
                else if (keyFrame && ptsMs - _segmentStartMs >= TargetSegmentMs)
                {
                    FinishSegment(ptsMs);
                    StartSegment(ptsMs);
                }

                _muxer.WriteFrame(_current, frame, ptsMs * 90);
            }
        }

        private void StartSegment(long ptsMs)
        {
            _segmentStartMs = ptsMs;
            _current = new MemoryStream();
            _muxer = new MpegTsMuxer();
            _muxer.WritePatPmt(_current);
        }

        private void FinishSegment(long ptsMs)
        {
            long durationMs = ptsMs - _segmentStartMs;
            if (durationMs <= 0 || _current.Length <= 0)
            {
                return;
            }

            var data = _current.ToArray();
            _segments.Add(new HlsSegment(_nextIndex++, durationMs / 1000.0, data));
            while (_segments.Count > MaxSegments)
            {
                _segments.RemoveAt(0);
            }
            _firstSegment.TrySetResult(true);
        }

        public async Task<bool> WaitForPlaylistReadyAsync(CancellationToken ct)
        {
            lock (_sync)
            {
                if (_segments.Count > 0)
                {
                    return true;
                }
            }

            var delay = Task.Delay(FirstSegmentWaitMs, ct);
            try
            {
                await Task.WhenAny(_firstSegment.Task, delay).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            lock (_sync)
            {
                return _segments.Count > 0;
            }
        }

        public string BuildPlaylist()
        {
            lock (_sync)
            {
                double maxDuration = 0;
                foreach (var s in _segments)
                {
                    if (s.Duration > maxDuration)
                    {
                        maxDuration = s.Duration;
                    }
                }
                int target = (int)Math.Max(1, Math.Ceiling(maxDuration));

                var sb = new StringBuilder();
                sb.Append("#EXTM3U\n");
                sb.Append("#EXT-X-VERSION:3\n");
                sb.Append("#EXT-X-TARGETDURATION:").Append(target).Append('\n');
                sb.Append("#EXT-X-MEDIA-SEQUENCE:")
                  .Append(_segments.Count > 0 ? _segments[0].Index : _nextIndex)
                  .Append('\n');
                foreach (var s in _segments)
                {
                    sb.Append("#EXTINF:")
                      .Append(s.Duration.ToString("0.000", CultureInfo.InvariantCulture))
                      .Append(",\n");
                    sb.Append("hls-").Append(s.Index).Append(".ts\n");
                }
                return sb.ToString();
            }
        }

        public byte[] GetSegment(int index)
        {
            lock (_sync)
            {
                foreach (var s in _segments)
                {
                    if (s.Index == index)
                    {
                        return s.Data;
                    }
                }
                return null;
            }
        }

        private static bool IsKeyFrame(byte[] data)
        {
            int i = 0;
            while (i + 3 < data.Length)
            {
                int prefix;
                if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
                {
                    prefix = 3;
                }
                else if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1)
                {
                    prefix = 4;
                }
                else
                {
                    i++;
                    continue;
                }

                int nalStart = i + prefix;
                if (nalStart >= data.Length)
                {
                    return false;
                }
                if ((data[nalStart] & 0x1F) == 5)
                {
                    return true;
                }
                i = nalStart;
            }
            return false;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            _running = false;
            try { _cts.Cancel(); } catch { }
            _frames.Writer.TryComplete();
            _stream.DetachHls(_id);
            lock (_sync)
            {
                _segments.Clear();
                _current = new MemoryStream();
            }
            _log.Info("内置流媒体：HLS 切片器关闭 " + _id.ToString("N"));
        }

        private sealed class HlsSegment
        {
            public int Index { get; }
            public double Duration { get; }
            public byte[] Data { get; }

            public HlsSegment(int index, double duration, byte[] data)
            {
                Index = index;
                Duration = duration;
                Data = data;
            }
        }
    }

    /// <summary>
    /// 最小 MPEG-TS 封装：PAT + PMT（H.264 + 可选 G.711 音频）+ 视频/音频 PES。
    /// 每个切片开头写一次 PAT/PMT，播放器按切片独立加载即可解出 H.264。
    /// audioFormat 为 FLV SoundFormat 编码（7=G711A，8=G711U），null 表示纯视频流。
    /// </summary>
    internal sealed class MpegTsMuxer
    {
        private const int PidPmt = 0x1000;
        private const int PidVideo = 0x0100;
        private const int PidAudio = 0x0101;

        private byte _audioFormat;
        private bool _hasAudio;

        private int _ccPmtPid;
        private int _ccPmt;
        private int _ccVideo;
        private int _ccAudio;
        private long _lastVideoPts90;
        private long _lastAudioPts90;

        public MpegTsMuxer(byte? audioFormat = null)
        {
            _audioFormat = audioFormat ?? 0;
            _hasAudio = IsAudioFormat(_audioFormat);
        }

        private static bool IsAudioFormat(byte format)
        {
            return format == PsVideoDemuxer.CodecG711A
                   || format == PsVideoDemuxer.CodecG711U
                   || format == PsVideoDemuxer.CodecMp2
                   || format == PsVideoDemuxer.CodecAac;
        }

        public void WritePatPmt(Stream output)
        {
            var pat = BuildPat();
            var pmt = BuildPmt();
            // PUSI=1 的 PSI 包首字节必须是 pointer_field（0 表示 section 紧跟其后）；
            // 否则 ffprobe 等解析器会把 section 首字节当 pointer_field 读取，
            // 只有以 0x00 开头的 PAT 碰巧能解析，以 0x02 开头的 PMT 会解析失败。
            WritePatPmtPacket(output, 0, ref _ccPmtPid, pat);
            WritePatPmtPacket(output, PidPmt, ref _ccPmt, pmt);
        }

        private void WritePatPmtPacket(Stream output, int pid, ref int cc, byte[] section)
        {
            // pointer_field(1) + section，包内剩余空间用 adaptation field 填充
            var buf = new byte[1 + section.Length];
            buf[0] = 0x00;                      // pointer_field = 0
            Buffer.BlockCopy(section, 0, buf, 1, section.Length);
            WritePacket(output, pid, ref cc, true, buf, 0, buf.Length, null);
        }

        public void WriteFrame(Stream output, byte[] annexB, long pts90)
        {
            if (pts90 - _lastVideoPts90 < 1800)
            {
                // 相邻帧至少间隔 20ms（1/50 时间基的一帧）：摄像头/模拟器在
                // RTP 批处理时会把多帧挤到同一毫秒，直接写会导致 MPEG-TS 里
                // DTS 重复，ffmpeg/播放器报 non monotonically increasing
                pts90 = _lastVideoPts90 + 1800;
            }
            _lastVideoPts90 = pts90;

            var pes = BuildVideoPes(annexB, pts90);
            int offset = 0;
            bool first = true;
            while (offset < pes.Length)
            {
                int capacity = first ? 176 : 184;   // 首包带 PCR（adaptation field 7 字节）
                int count = Math.Min(capacity, pes.Length - offset);
                WritePacket(output, PidVideo, ref _ccVideo, first, pes, offset, count, first ? pts90 : (long?)null);
                offset += count;
                first = false;
            }
        }

        /// <summary>
        /// 写一个音频 PES。codec 为刚解析出的音频格式：首块音频可能晚于首关键帧到达，
        /// 此时补写一份带音频的 PAT/PMT 再继续写音频（录像不再因为音频晚到而永久丢音轨）。
        /// </summary>
        public void WriteAudioFrame(Stream output, byte[] pcm, long pts90, byte codec = 0)
        {
            if (pcm == null || pcm.Length == 0)
            {
                return;
            }
            if (!_hasAudio)
            {
                byte format = codec != 0 ? codec : _audioFormat;
                if (!IsAudioFormat(format))
                {
                    // 格式未知：宁可先不写音频，也不要在 PMT 里声明错误的 codec
                    return;
                }
                _audioFormat = format;
                _hasAudio = true;
                WritePatPmt(output);
            }
            if (pts90 - _lastAudioPts90 < 1800)
            {
                pts90 = _lastAudioPts90 + 1800;
            }
            _lastAudioPts90 = pts90;

            var pes = BuildAudioPes(pcm, pts90);
            int offset = 0;
            bool first = true;
            while (offset < pes.Length)
            {
                int capacity = first ? 184 : 184;
                int count = Math.Min(capacity, pes.Length - offset);
                WritePacket(output, PidAudio, ref _ccAudio, first, pes, offset, count, null);
                offset += count;
                first = false;
            }
        }

        private static byte[] BuildPat()
        {
            var section = new byte[16];
            section[0] = 0x00;              // table_id = PAT
            section[1] = 0xB0;              // section_syntax_indicator=1, 0, 11
            section[2] = 0x0D;              // section_length = 13
            section[3] = 0x00;              // transport_stream_id
            section[4] = 0x01;
            section[5] = 0xC1;              // version=0, current_next=1
            section[6] = 0x00;              // section_number
            section[7] = 0x00;              // last_section_number
            section[8] = 0x00;              // program_number = 1
            section[9] = 0x01;
            section[10] = 0xE0 | (PidPmt >> 8); // reserved 111 + PMT PID 高 5 位
            section[11] = (byte)(PidPmt & 0xFF);
            FillCrc32(section, 12);
            return section;
        }

        private byte[] BuildPmt()
        {
            int sectionLength = _hasAudio ? 18 + 5 : 18;
            // section_length 占 2 字节（高 4 位与 0xB0 共用），不能额外多写一个字节，
            // 否则 PMT 头部整体错位，hls.js/mux.js 会解析失败（Found no media）。
            var section = new byte[3 + sectionLength];
            int i = 0;
            section[i++] = 0x02;                                  // table_id = PMT
            section[i++] = (byte)(0xB0 | ((sectionLength >> 8) & 0x0F));
            section[i++] = (byte)(sectionLength & 0xFF);
            section[i++] = 0x00;              // program_number = 1
            section[i++] = 0x01;
            section[i++] = 0xC1;
            section[i++] = 0x00;
            section[i++] = 0x00;
            section[i++] = 0xE0 | (PidVideo >> 8); // PCR_PID = 视频 PID，reserved 111
            section[i++] = (byte)(PidVideo & 0xFF);
            section[i++] = 0xF0;             // program_info_length = 0，reserved 1111
            section[i++] = 0x00;
            // 视频流
            section[i++] = 0x1B;             // stream_type = H.264
            section[i++] = 0xE0 | (PidVideo >> 8);
            section[i++] = (byte)(PidVideo & 0xFF);
            section[i++] = 0xF0;             // ES_info_length = 0
            section[i++] = 0x00;
            if (_hasAudio)
            {
                // 音频流：0x0F=AAC（ADTS），0x03=MP2/MP3，0x90=G711A，0x91=G711U。
                // 不能用 0x81/0x83：0x81 在 MPEG-TS 里是 ATSC AC-3，ffprobe/播放器会按 AC-3 解码。
                byte streamType = _audioFormat == PsVideoDemuxer.CodecAac ? (byte)0x0F
                    : _audioFormat == PsVideoDemuxer.CodecMp2 ? (byte)0x03
                    : _audioFormat == PsVideoDemuxer.CodecG711A ? (byte)0x90 : (byte)0x91;
                section[i++] = streamType;
                section[i++] = 0xE0 | (PidAudio >> 8);
                section[i++] = (byte)(PidAudio & 0xFF);
                section[i++] = 0xF0;         // ES_info_length = 0
                section[i++] = 0x00;
            }
            FillCrc32(section, i);
            return section;
        }

        private static byte[] BuildVideoPes(byte[] annexB, long pts90)
        {
            var pes = new byte[19 + annexB.Length];
            pes[0] = 0x00;
            pes[1] = 0x00;
            pes[2] = 0x01;
            pes[3] = 0xE0;                  // stream_id = 视频
            pes[4] = 0x00;                  // PES_packet_length = 0（视频允许未知长度）
            pes[5] = 0x00;
            pes[6] = 0x84;                  // '10' + data_alignment_indicator
            pes[7] = 0xC0;                  // PTS + DTS
            pes[8] = 0x0A;                  // PES header 数据长度
            WriteTimestamp(pes, 9, 0x03, pts90);   // PTS
            WriteTimestamp(pes, 14, 0x01, pts90);  // DTS（无 B 帧，与 PTS 相同）
            Buffer.BlockCopy(annexB, 0, pes, 19, annexB.Length);
            return pes;
        }

        private static byte[] BuildAudioPes(byte[] pcm, long pts90)
        {
            // G.711 无 DTS 概念，只带 PTS；PES_packet_length 填真实长度。
            // 长度语义：PES_packet_length 之后的所有字节数 = flags(1) + flags2(1)
            // + header_data_length(1) + PTS(5) + ES 载荷。
            var pes = new byte[14 + pcm.Length];
            pes[0] = 0x00;
            pes[1] = 0x00;
            pes[2] = 0x01;
            pes[3] = 0xC0;                  // stream_id = 音频
            int len = 8 + pcm.Length;
            pes[4] = (byte)(len >> 8);
            pes[5] = (byte)len;
            pes[6] = 0x80;                  // '10' + 无 alignment
            pes[7] = 0x80;                  // PTS only
            pes[8] = 0x05;                  // PES header 数据长度
            WriteTimestamp(pes, 9, 0x02, pts90);
            Buffer.BlockCopy(pcm, 0, pes, 14, pcm.Length);
            return pes;
        }

        private static void WriteTimestamp(byte[] target, int offset, int prefix, long ts)
        {
            long v = ts & 0x1FFFFFFFFL;
            target[offset] = (byte)((prefix << 4) | (int)((v >> 30) & 0x07));
            target[offset + 1] = (byte)((v >> 22) & 0xFF);
            target[offset + 2] = (byte)((((v >> 15) & 0x7F) << 1) | 0x01);
            target[offset + 3] = (byte)((v >> 7) & 0xFF);
            target[offset + 4] = (byte)(((v & 0x7F) << 1) | 0x01);
        }

        /// <summary>写一个 188 字节 TS 包；count 小于容量时用自适应字段填充。</summary>
        private static void WritePacket(Stream output, int pid, ref int cc, bool pusi,
                                        byte[] data, int offset, int count, long? pcr90)
        {
            var packet = new byte[188];
            packet[0] = 0x47;
            packet[1] = (byte)((pusi ? 0x40 : 0x00) | ((pid >> 8) & 0x1F));
            packet[2] = (byte)(pid & 0xFF);

            int afLen = 183 - count;
            if (pcr90.HasValue && afLen < 7)
            {
                afLen = 7;
            }

            int payloadStart;
            if (afLen > 0)
            {
                payloadStart = 5 + afLen;
                packet[3] = (byte)(0x30 | (cc & 0x0F));   // adaptation + payload
                packet[4] = (byte)afLen;
                if (pcr90.HasValue)
                {
                    packet[5] = 0x10;                // PCR_flag
                    WritePcr(packet, 6, pcr90.Value);
                    int pos = 12;
                    while (pos < 5 + afLen)
                    {
                        packet[pos++] = 0xFF;
                    }
                }
                else
                {
                    packet[5] = 0x00;
                    int pos = 6;
                    while (pos < 5 + afLen)
                    {
                        packet[pos++] = 0xFF;
                    }
                }
            }
            else
            {
                payloadStart = 4;
                packet[3] = (byte)(0x10 | (cc & 0x0F));   // payload only
            }

            Buffer.BlockCopy(data, offset, packet, payloadStart, count);
            cc = (cc + 1) & 0x0F;
            output.Write(packet, 0, packet.Length);
        }

        private static void WritePcr(byte[] packet, int offset, long pcrBase)
        {
            long b = pcrBase & 0x1FFFFFFFFL;
            packet[offset] = (byte)(b >> 25);
            packet[offset + 1] = (byte)(b >> 17);
            packet[offset + 2] = (byte)(b >> 9);
            packet[offset + 3] = (byte)(b >> 1);
            packet[offset + 4] = (byte)(((b & 1) << 7) | 0x7E);
            packet[offset + 5] = 0x00;
        }

        private static void FillCrc32(byte[] data, int length)
        {
            uint crc = 0xFFFFFFFF;
            for (int i = 0; i < length; i++)
            {
                crc ^= (uint)data[i] << 24;
                for (int bit = 0; bit < 8; bit++)
                {
                    crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
                }
            }
            data[length] = (byte)(crc >> 24);
            data[length + 1] = (byte)(crc >> 16);
            data[length + 2] = (byte)(crc >> 8);
            data[length + 3] = (byte)crc;
        }
    }
}
