using System;
using System.Collections.Generic;

namespace GB28181.BuiltInMedia
{
    /// <summary>PS 流视频编码（PSM stream_type：0x1B=H.264，0x24=HEVC）。</summary>
    internal enum VideoCodecKind
    {
        None = 0,
        H264 = 1,
        Hevc = 2
    }

    /// <summary>
    /// 最小 GB28181 PS（Program Stream）解复用器：从 RTP 载荷中提取视频 PES 的 H.264/HEVC ES
    /// 与音频 PES 的 G.711 ES。不做完整 PS 语义解析，只按标准起始码切分
    /// pack / system / map / PES，足以处理摄像头推流。
    /// </summary>
    internal sealed class PsVideoDemuxer
    {
        /// <summary>音频 PES 里解析到的 codec（映射为 FLV SoundFormat：2=MP2/MP3，7=G711A，8=G711U）。
        /// 10=AAC 是统一转码后的内部标记（会话内部用，不是 PS 里直接解析出的）。</summary>
        internal const byte CodecNone = 0;
        internal const byte CodecMp2 = 2;
        internal const byte CodecG711A = 7;
        internal const byte CodecG711U = 8;
        internal const byte CodecAac = 10;

        private readonly List<byte> _buf = new List<byte>(16 * 1024);
        private readonly List<byte> _audioCarry = new List<byte>(8 * 1024);
        private byte _audioFormat = CodecNone;
        private bool _audioFromPsm;
        private VideoCodecKind _videoCodec = VideoCodecKind.None;
        private bool _videoFromPsm;

        /// <summary>PSM 解析出的视频编码；PSM 缺失时为 None（由调用方按 NAL 头兜底推断）。</summary>
        public VideoCodecKind VideoCodec => _videoCodec;

        /// <summary>锁死为 HEVC（PSM 权威或调用方 NAL 兜底判定后调用）。</summary>
        public void MarkHevc()
        {
            _videoCodec = VideoCodecKind.Hevc;
        }

        public void Feed(byte[] payload, Action<byte[]> onEs, Action<byte[], long, byte> onAudio)
        {
            if (payload == null || payload.Length == 0)
            {
                return;
            }

            _buf.AddRange(payload);
            Process(onEs, onAudio);

            // 异常流保护：长时间找不到起始码时丢弃陈旧数据，避免内存无限增长
            if (_buf.Count > 4 * 1024 * 1024)
            {
                _buf.RemoveRange(0, _buf.Count - 64 * 1024);
            }
        }

        private void Process(Action<byte[]> onEs, Action<byte[], long, byte> onAudio)
        {
            while (true)
            {
                int start = FindPacketStart();
                if (start < 0)
                {
                    // 起始码可能被拆到下一个 RTP 包，保留尾部几个字节
                    if (_buf.Count > 4)
                    {
                        _buf.RemoveRange(0, _buf.Count - 4);
                    }
                    return;
                }
                if (start > 0)
                {
                    _buf.RemoveRange(0, start);
                }
                if (_buf.Count < 4)
                {
                    return;
                }

                byte sid = _buf[3];
                if (sid == 0xBA)
                {
                    // 打包头有 MPEG-1（固定 12 字节）和 MPEG-2（14 字节 + stuffing）两种；
                    // 按 byte4 的高 2 位区分（MPEG-2 为 '01'），否则会把后续 PES 起始码吞掉。
                    if (_buf.Count < 12)
                    {
                        return;
                    }
                    if ((_buf[4] & 0xC0) != 0x40)
                    {
                        _buf.RemoveRange(0, 12);
                        continue;
                    }
                    if (_buf.Count < 14)
                    {
                        return;
                    }
                    int total = 14 + (_buf[13] & 0x07);
                    if (_buf.Count < total)
                    {
                        return;
                    }
                    _buf.RemoveRange(0, total);
                    continue;
                }

                if (sid == 0xBB || sid == 0xBD || sid == 0xBE || sid == 0xBF)
                {
                    if (_buf.Count < 6)
                    {
                        return;
                    }
                    int total = 6 + ((_buf[4] << 8) | _buf[5]);
                    if (_buf.Count < total)
                    {
                        return;
                    }
                    _buf.RemoveRange(0, total);
                    continue;
                }

                if (sid == 0xBC)
                {
                    // Program Stream Map：解析 elementary stream map，识别音频 codec（0x90=G711A，0x91=G711U）
                    if (_buf.Count < 6)
                    {
                        return;
                    }
                    int total = 6 + ((_buf[4] << 8) | _buf[5]);
                    if (_buf.Count < total)
                    {
                        return;
                    }
                    ParsePsMap(total);
                    _buf.RemoveRange(0, total);
                    continue;
                }

                // 0xE0~0xEF 都是视频 PES（国标常见 0xE0，部分设备用 0xE2）；
                // 0xC0~0xDF 是音频 PES（G.711 等）。
                if ((sid >= 0xE0 && sid <= 0xEF) || (sid >= 0xC0 && sid <= 0xDF))
                {
                    if (_buf.Count < 6)
                    {
                        return;
                    }
                    int pesLen = (_buf[4] << 8) | _buf[5];
                    int total;
                    if (pesLen == 0)
                    {
                        // PES 长度未知（部分摄像头如此）：以下一个包起始码为界
                        int next = FindNextPacketStart(6);
                        if (next < 0)
                        {
                            return;
                        }
                        total = next;
                    }
                    else
                    {
                        total = 6 + pesLen;
                    }

                    if (total <= 6 || _buf.Count < total)
                    {
                        return;
                    }

                    if (sid >= 0xE0 && sid <= 0xEF)
                    {
                        int off = GetPesHeaderInfo(total, out _);
                        if (total > off)
                        {
                            var es = new byte[total - off];
                            _buf.CopyTo(off, es, 0, es.Length);
                            onEs(es);
                        }
                    }
                    else if (onAudio != null)
                    {
                        // 音频：提取 ES 载荷与 PTS（PTS 用于对齐音视频时间线）。
                        // 码流没有 PSM 时，从载荷首帧头识别 codec（MPEG 音频同步字）。
                        int off = GetPesHeaderInfo(total, out long pts);
                        if (_audioFormat == CodecNone)
                        {
                            int sync = FindMpegAudioSync(off, total);
                            if (sync >= 0)
                            {
                                if (_audioFormat != CodecMp2)
                                {
                                    _audioCarry.Clear();
                                }
                                _audioFormat = CodecMp2;
                                _audioFromPsm = false;
                                off = sync;
                            }
                        }
                        // codec 未知（既无 PSM 也识别不出同步字）时丢弃：按未知格式下发只会变成噪声
                        if (_audioFormat != CodecNone && total > off)
                        {
                            EmitAudio(off, total, pts, onAudio);
                        }
                    }

                    _buf.RemoveRange(0, total);
                    continue;
                }

                // 未知起始码：跳过该前缀继续寻找
                _buf.RemoveRange(0, 4);
            }
        }

        /// <summary>最近从 PSM 识别到的音频 codec（FLV SoundFormat 编码），未识别返回 CodecNone。</summary>
        public bool TryGetAudioFormat(out byte format)
        {
            format = _audioFormat;
            return format != CodecNone;
        }

        /// <summary>设置音频格式（PSM 解析结果，权威）；格式变化时清掉帧对齐残留。</summary>
        private void SetAudioFormat(byte format)
        {
            if (_audioFormat != format)
            {
                _audioCarry.Clear();
            }
            _audioFormat = format;
            _audioFromPsm = true;
        }

        /// <summary>输出音频 ES。G.711 是无帧结构的字节流，直接透传；
        /// MP2/MP3 的 PES 载荷可能从帧中间开始（ffmpeg 的 PS 复用器按固定字节数切片），
        /// 这里按帧边界切分后再下发，否则下游 FLV tag / TS PES 都从半帧开始，
        /// 解码器每个包都要丢数据重同步，实测几乎解不出声音。
        /// </summary>
        private void EmitAudio(int off, int total, long pts, Action<byte[], long, byte> onAudio)
        {
            if (_audioFormat != CodecMp2)
            {
                var raw = new byte[total - off];
                _buf.CopyTo(off, raw, 0, raw.Length);
                onAudio(raw, pts, _audioFormat);
                return;
            }

            for (int i = off; i < total; i++)
            {
                _audioCarry.Add(_buf[i]);
            }

            // 先丢弃帧头之前的残片
            int first = 0;
            while (first + 4 <= _audioCarry.Count && MpegAudioFrameLength(_audioCarry, first) == 0)
            {
                first++;
            }
            if (first >= _audioCarry.Count)
            {
                if (_audioCarry.Count > 256 * 1024)
                {
                    _audioCarry.Clear();
                }
                return;
            }
            if (first > 0)
            {
                _audioCarry.RemoveRange(0, first);
            }

            // 逐帧累加，只下发完整帧
            int pos = 0;
            while (true)
            {
                int len = MpegAudioFrameLength(_audioCarry, pos);
                if (len <= 0 || pos + len > _audioCarry.Count)
                {
                    break;
                }
                pos += len;
            }
            if (pos > 0)
            {
                var es = new byte[pos];
                _audioCarry.CopyTo(0, es, 0, pos);
                _audioCarry.RemoveRange(0, pos);
                onAudio(es, pts, _audioFormat);
            }
            if (_audioCarry.Count > 256 * 1024)
            {
                _audioCarry.RemoveRange(0, _audioCarry.Count - 4096);
            }
        }

        private static readonly int[] BitrateMpeg1Layer1 = { 0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448 };
        private static readonly int[] BitrateMpeg1Layer2 = { 0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384 };
        private static readonly int[] BitrateMpeg1Layer3 = { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320 };
        private static readonly int[] BitrateMpeg2Layer1 = { 0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256 };
        private static readonly int[] BitrateMpeg2Layer23 = { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 };

        /// <summary>按 MPEG 音频帧头算帧长；不是合法帧头返回 0。</summary>
        private static int MpegAudioFrameLength(List<byte> data, int i)
        {
            if (i + 4 > data.Count)
            {
                return 0;
            }
            if (data[i] != 0xFF || (data[i + 1] & 0xE0) != 0xE0)
            {
                return 0;
            }

            int version = (data[i + 1] >> 3) & 0x03;   // 3=MPEG1，2=MPEG2，0=MPEG2.5，1=保留
            int layer = (data[i + 1] >> 1) & 0x03;     // 3=LayerI，2=LayerII，1=LayerIII
            int bitrateIdx = (data[i + 2] >> 4) & 0x0F;
            int sampleRateIdx = (data[i + 2] >> 2) & 0x03;
            int padding = (data[i + 2] >> 1) & 0x01;
            if (version == 1 || layer == 0 || bitrateIdx == 0 || bitrateIdx == 0x0F || sampleRateIdx == 3)
            {
                return 0;
            }

            int[] table = version == 3
                ? (layer == 3 ? BitrateMpeg1Layer1 : layer == 2 ? BitrateMpeg1Layer2 : BitrateMpeg1Layer3)
                : (layer == 3 ? BitrateMpeg2Layer1 : BitrateMpeg2Layer23);
            int bitrate = table[bitrateIdx] * 1000;

            int sampleRate = sampleRateIdx == 0 ? 44100 : sampleRateIdx == 1 ? 48000 : 32000;
            if (version == 2)
            {
                sampleRate /= 2;
            }
            else if (version == 0)
            {
                sampleRate /= 4;
            }

            if (layer == 3)
            {
                return (12 * bitrate / sampleRate + padding) * 4;
            }
            if (layer == 2)
            {
                return 144 * bitrate / sampleRate + padding;
            }
            return (version == 3 ? 144 : 72) * bitrate / sampleRate + padding;
        }

        /// <summary>
        /// 解析 Program Stream Map（0xBC）载荷：遍历 elementary stream map，
        /// 识别视频流（0x1B=H.264，0x24=HEVC）与音频流（0x90=G711A，0x91=G711U，0x03=MPEG 音频）。
        /// PSM 载荷布局（ISO 13818-1）：包头 6 字节后依次为
        ///   marker/version(1) + program_stream_info_length(2) + program_stream_info
        ///   + elementary_stream_map_length(2) + stream map（stream_type+stream_id+ES_info_length 各 4 字节）。
        /// </summary>
        private void ParsePsMap(int total)
        {
            // 6(包头：起始码4 + packet_length2) + 1(marker/version) + 2(program_stream_info_length)
            if (total < 9)
            {
                return;
            }
            int infoLen = (_buf[7] << 8) | _buf[8];
            int pos = 6 + 3 + infoLen;
            if (pos + 2 > total)
            {
                return;
            }

            int mapLen = (_buf[pos] << 8) | _buf[pos + 1];
            pos += 2;
            int end = Math.Min(pos + mapLen, total);

            while (pos + 4 <= end)
            {
                int streamType = _buf[pos];
                int streamId = _buf[pos + 1];
                int esInfoLen = (_buf[pos + 2] << 8) | _buf[pos + 3];
                // 视频流编码（PSM 是权威声明）：0x1B=H.264，0x24=HEVC
                if (streamId >= 0xE0 && streamId <= 0xEF && !_videoFromPsm)
                {
                    if (streamType == 0x1B)
                    {
                        _videoCodec = VideoCodecKind.H264;
                        _videoFromPsm = true;
                    }
                    else if (streamType == 0x24)
                    {
                        _videoCodec = VideoCodecKind.Hevc;
                        _videoFromPsm = true;
                    }
                }
                // PSM 是权威声明：即使之前已按同步字猜成 MPEG 音频，也以 PSM 为准纠正一次
                if (streamId >= 0xC0 && streamId <= 0xDF && !_audioFromPsm)
                {
                    // 常见音频流映射：0x90=G711A，0x91=G711U，0x03=MPEG 音频（MP2/MP3）
                    if (streamType == 0x90)
                    {
                        SetAudioFormat(CodecG711A);
                    }
                    else if (streamType == 0x91)
                    {
                        SetAudioFormat(CodecG711U);
                    }
                    else if (streamType == 0x03)
                    {
                        SetAudioFormat(CodecMp2);
                    }
                }
                pos += 4 + esInfoLen;
            }
        }

        /// <summary>
        /// 从 ES 数据块开头的 NAL 头推断视频编码（PSM 缺失时的兜底）。
        /// 只认强证据：VPS（HEVC 类型 32）与 H.264 的 SPS/PPS。
        /// 注意 HEVC 的 SPS/PPS/AUD（0x42/0x44/0x46）与 H.264 的 NAL（SEI 等 0x46、
        /// 已废弃的数据分区 0x42/0x44）字节完全相同，不能据此判定，否则 H.264 流
        /// 会被误判成 HEVC 去转码。无法判定返回 None（调用方按 H.264 直通兜底）。
        /// 只检查数据块开头的起始码：ffmpeg 的 PS 复用器把视频 ES 按固定字节数切 PES，
        /// 后续 PES 载荷可能从 NAL 中间切开（块开头不是起始码），若在块内部扫描起始码，
        /// 会把 slice RBSP 里 emulation prevention 的假起始码（如 00 00 01 40）误当 NAL 头，
        /// 导致 H.264 流被判成 HEVC。
        /// </summary>
        internal static VideoCodecKind InferVideoCodec(byte[] es)
        {
            if (es == null || es.Length < 6)
            {
                return VideoCodecKind.None;
            }
            // 只认数据块开头是 NAL 起始码的情况：00 00 01 xx 或 00 00 00 01 xx
            int nalStart = -1;
            if (es[0] == 0 && es[1] == 0 && es[2] == 1)
            {
                nalStart = 3;
            }
            else if (es[0] == 0 && es[1] == 0 && es[2] == 0 && es[3] == 1)
            {
                nalStart = 4;
            }
            if (nalStart < 0 || nalStart + 1 >= es.Length)
            {
                return VideoCodecKind.None;
            }

            byte b0 = es[nalStart];
            // 只把 HEVC 的 VPS（0x40，nal_unit_type=32 且 layer_id=0）当作强证据。
            // 不能用 (b0 >> 1) & 0x3F == 32：H.264 的普通 P 片 NAL 头是 0x41，
            // 右移后同样是 32，会把所有以 P 片开头的 H.264 流误判成 HEVC。
            if (b0 == 0x40)
            {
                return VideoCodecKind.Hevc;
            }
            if (b0 == 0x67 || b0 == 0x27 || b0 == 0x47)
            {
                // H.264 SPS
                return VideoCodecKind.H264;
            }
            if (b0 == 0x68 || b0 == 0x28)
            {
                // H.264 PPS
                return VideoCodecKind.H264;
            }
            return VideoCodecKind.None;
        }

        private int GetPesHeaderInfo(int total, out long pts)
        {
            // PES 头解析（与 ffmpeg mpegenc.c flush_packet 的写入逻辑对应）：
            //   [6]      前 4 位为时间戳类型：0x02=PTS，0x03=PTS+DTS；0x0F=无时间戳
            //   [7..11]   PTS（5 字节，ffmpeg put_timestamp 编码）
            //   [12..16]  DTS（5 字节，仅 0x03 时存在）
            //   MPEG-2（字节 6 为 0x80，'10' 前导）：flags + header_data_length
            pts = -1;
            int pos = 6;
            while (pos < total && _buf[pos] == 0xFF)
            {
                pos++;
            }
            if (pos >= total)
            {
                return total;
            }

            byte c = _buf[pos];
            if ((c & 0xC0) == 0x80)
            {
                // MPEG-2：c 为 '10'+scrambling+flags，随后 flags + header_data_length
                if (pos + 3 > total)
                {
                    return total;
                }
                byte dtsPtsFlags = _buf[pos + 1];
                int headerLen = _buf[pos + 2];
                pts = (dtsPtsFlags & 0x30) != 0 ? ParseTimestamp(pos + 3) : -1;
                pos += 3;
                if (headerLen > total - pos)
                {
                    return total;
                }
                return pos + headerLen;
            }

            // MPEG-1 风格（ffmpeg 的 PS 复用器即如此）：字节 6 的高 4 位是时间戳类型，
            // 且这 5 字节 PTS 是「前缀位 + 33 位时间戳」整体，从字节 6 开始算：
            //   0x02 = 仅 PTS：字节 6..10，ES 从 pos+5 开始
            //   0x03 = PTS+DTS：PTS 6..10，DTS 11..15，ES 从 pos+10 开始
            //   0x0F = 无时间戳：类型字节之后就是 ES
            int type = (c >> 4) & 0x0F;
            if (type == 0x02 || type == 0x03)
            {
                pts = ParseTimestamp(pos);
                pos += 5;
                if (type == 0x03)
                {
                    pos += 5;
                }
                return Math.Min(pos, total);
            }

            if (c == 0x0F)
            {
                // 无附加时间戳的标记字节，只需跳过这 1 字节
                return Math.Min(pos + 1, total);
            }

            // 其余情况按无附加头处理
            return Math.Min(pos, total);
        }

        /// <summary>从 PES 头提取 33 位 PTS（5 字节编码）。返回 -1 表示无效。</summary>
        private long ParseTimestamp(int offset)
        {
            if (offset + 5 > _buf.Count)
            {
                return -1;
            }
            byte b0 = _buf[offset];
            if ((b0 & 0x01) != 0x01)
            {
                return -1;
            }
            long pts = ((long)(b0 >> 1) & 0x07) << 30;
            pts |= (long)_buf[offset + 1] << 22;
            pts |= (long)((_buf[offset + 2] >> 1) & 0x7F) << 15;
            pts |= (long)_buf[offset + 3] << 7;
            pts |= (long)((_buf[offset + 4] >> 1) & 0x7F);
            return pts;
        }

        /// <summary>
        /// 在音频 PES 载荷区扫描 MPEG 音频同步字（0xFF + 版本/层有效位 + 合法码率/采样率）。
        /// 返回同步字位置；找不到返回 -1。仅在码流没有 PSM 时启用。
        /// </summary>
        private int FindMpegAudioSync(int from, int total)
        {
            int scanEnd = Math.Min(from + 32, total - 4);
            for (int i = Math.Max(from, 0); i < scanEnd; i++)
            {
                if (_buf[i] != 0xFF || (_buf[i + 1] & 0xE0) != 0xE0)
                {
                    continue;
                }
                // 校验帧头字段，防止把 PCM 里偶发的 0xFF 误判成 MPEG 音频
                int bitrateIdx = (_buf[i + 2] >> 4) & 0x0F;
                int srIdx = (_buf[i + 2] >> 2) & 0x03;
                if (bitrateIdx == 0x0F || bitrateIdx == 0 || srIdx == 0x03)
                {
                    continue;
                }
                return i;
            }
            return -1;
        }

        private int FindPacketStart()
        {
            for (int i = 0; i + 3 < _buf.Count; i++)
            {
                if (IsPsStartCode(i))
                {
                    return i;
                }
            }
            return -1;
        }

        private int FindNextPacketStart(int from)
        {
            for (int i = from; i + 3 < _buf.Count; i++)
            {
                if (IsPsStartCode(i))
                {
                    return i;
                }
            }
            return -1;
        }

        private bool IsPsStartCode(int i)
        {
            if (_buf[i] != 0 || _buf[i + 1] != 0 || _buf[i + 2] != 1)
            {
                return false;
            }
            byte sid = _buf[i + 3];
            return sid == 0xBA || sid == 0xBB || sid == 0xBC || sid == 0xBD || sid == 0xBE || sid == 0xBF
                   || (sid >= 0xC0 && sid <= 0xEF);
        }
    }

    /// <summary>
    /// 把 H.264 ES（NAL 序列）组装成「一帧一个字节数组」的 Annex-B 码流，
    /// 并在关键帧前自动补 SPS/PPS（WebRTC 解码必需）。
    /// </summary>
    internal sealed class H264FrameAssembler
    {
        private static readonly byte[] StartCode = { 0, 0, 0, 1 };

        private readonly List<byte> _es = new List<byte>(256 * 1024);
        private readonly List<byte[]> _nals = new List<byte[]>(16);

        private byte[] _sps;
        private byte[] _pps;
        private bool _hasVcl;
        private bool _frameHasIdr;
        private bool _frameHasSps;
        private bool _frameHasPps;

        /// <summary>最近一次解析到的 SPS（Annex-B，带起始码）；FLV 封装需要它来生成解码配置。</summary>
        public byte[] LastSps => _sps;

        /// <summary>最近一次解析到的 PPS（Annex-B，带起始码）。</summary>
        public byte[] LastPps => _pps;

        /// <summary>喂入一段 ES 数据；每凑齐一帧回调 onFrame(frame, isKeyFrame)。</summary>
        public void Feed(byte[] esData, Action<byte[], bool> onFrame)
        {
            if (esData == null || esData.Length == 0)
            {
                return;
            }

            _es.AddRange(esData);
            Process(onFrame);

            if (_es.Count > 2 * 1024 * 1024)
            {
                _es.RemoveRange(0, _es.Count - 4096);
            }
        }

        private void Process(Action<byte[], bool> onFrame)
        {
            while (true)
            {
                int prefixLen;
                int idx = FindStartCode(0, out prefixLen);
                if (idx < 0)
                {
                    if (_es.Count > 4)
                    {
                        _es.RemoveRange(0, _es.Count - 4);
                    }
                    return;
                }
                if (idx > 0)
                {
                    _es.RemoveRange(0, idx);
                }
                if (_es.Count <= prefixLen)
                {
                    return;
                }

                int nextPrefixLen;
                int next = FindStartCode(prefixLen, out nextPrefixLen);
                if (next < 0)
                {
                    // 当前 NAL 还没结束，等下一段 ES
                    return;
                }

                int nalLen = next - prefixLen;
                if (nalLen > 0)
                {
                    var nal = new byte[nalLen];
                    _es.CopyTo(prefixLen, nal, 0, nalLen);
                    ProcessNal(nal, onFrame);
                }
                _es.RemoveRange(0, next);
            }
        }

        private void ProcessNal(byte[] nal, Action<byte[], bool> onFrame)
        {
            int type = nal[0] & 0x1F;

            if (type == 7)
            {
                // SPS 通常紧跟 AUD、出现在下一个关键帧之前：先结束当前帧，
                // 避免参数集被挂到上一帧尾部（会产生“无图像访问单元”告警）
                if (_hasVcl)
                {
                    Flush(onFrame);
                }
                _sps = Prefix(nal);
                _nals.Add(_sps);
                _frameHasSps = true;
                return;
            }
            if (type == 8)
            {
                if (_hasVcl)
                {
                    Flush(onFrame);
                }
                _pps = Prefix(nal);
                _nals.Add(_pps);
                _frameHasPps = true;
                return;
            }
            if (type == 9)
            {
                // AUD 表示新画面开始：上一帧若已有 VCL 则先输出
                if (_hasVcl)
                {
                    Flush(onFrame);
                }
                _nals.Add(Prefix(nal));
                return;
            }
            if (type == 6 || type == 10 || type == 11 || type == 12)
            {
                // SEI / 序列结束 / 填充：归入当前帧；若当前帧已有 VCL，视为下一帧的头部
                if (_hasVcl)
                {
                    Flush(onFrame);
                }
                _nals.Add(Prefix(nal));
                return;
            }

            if (type >= 1 && type <= 5)
            {
                // 一帧可以包含多个 slice（libx264 默认按线程切 slice），
                // 只有 first_mb_in_slice == 0 才是新图像的开始；
                // 否则会把一帧拆成多帧，解码器报 “left block unavailable” 并花屏。
                // 解析失败（-1）按新图像处理，保持与旧行为一致的兜底。
                bool newPicture = ReadFirstMbInSlice(nal) <= 0;
                if (_hasVcl && newPicture)
                {
                    Flush(onFrame);
                }

                if (type == 5 && newPicture)
                {
                    // 关键帧：确保帧首带上 SPS/PPS
                    if (!_frameHasSps && _sps != null)
                    {
                        _nals.Insert(0, _sps);
                        _frameHasSps = true;
                    }
                    if (!_frameHasPps && _pps != null)
                    {
                        _nals.Insert(_frameHasSps ? 1 : 0, _pps);
                        _frameHasPps = true;
                    }
                    _frameHasIdr = true;
                }

                _nals.Add(Prefix(nal));
                _hasVcl = true;
            }
        }

        /// <summary>读取 slice 头部的 first_mb_in_slice（ue(v)）；解析失败返回 -1。</summary>
        private static int ReadFirstMbInSlice(byte[] nal)
        {
            if (nal == null || nal.Length < 2)
            {
                return -1;
            }

            int bitPos = 8;                     // 跳过 1 字节 NAL 头
            int totalBits = nal.Length * 8;
            int leadingZeros = 0;
            while (bitPos < totalBits)
            {
                int bit = (nal[bitPos >> 3] >> (7 - (bitPos & 7))) & 1;
                bitPos++;
                if (bit != 0)
                {
                    break;
                }
                leadingZeros++;
                if (leadingZeros > 31)
                {
                    return -1;
                }
            }

            long value = 1;
            for (int i = 0; i < leadingZeros; i++)
            {
                if (bitPos >= totalBits)
                {
                    return -1;
                }
                int bit = (nal[bitPos >> 3] >> (7 - (bitPos & 7))) & 1;
                bitPos++;
                value = (value << 1) | (uint)bit;
            }
            return (int)(value - 1);
        }

        private void Flush(Action<byte[], bool> onFrame)
        {
            if (_hasVcl && _nals.Count > 0)
            {
                int len = 0;
                foreach (var n in _nals)
                {
                    len += n.Length;
                }
                var frame = new byte[len];
                int offset = 0;
                foreach (var n in _nals)
                {
                    Buffer.BlockCopy(n, 0, frame, offset, n.Length);
                    offset += n.Length;
                }
                onFrame(frame, _frameHasIdr);
            }

            _nals.Clear();
            _hasVcl = false;
            _frameHasIdr = false;
            _frameHasSps = false;
            _frameHasPps = false;
        }

        /// <summary>丢弃尚未组帧的残留 ES 与当前帧状态（编码切换时调用，防止把旧码流误组进新帧）。</summary>
        public void Reset()
        {
            _es.Clear();
            _nals.Clear();
            _hasVcl = false;
            _frameHasIdr = false;
            _frameHasSps = false;
            _frameHasPps = false;
        }

        private int FindStartCode(int from, out int prefixLen)
        {
            prefixLen = 0;
            for (int i = from; i + 3 < _es.Count; i++)
            {
                if (_es[i] != 0 || _es[i + 1] != 0)
                {
                    continue;
                }
                if (_es[i + 2] == 1)
                {
                    prefixLen = 3;
                    return i;
                }
                if (_es[i + 2] == 0 && i + 3 < _es.Count && _es[i + 3] == 1)
                {
                    prefixLen = 4;
                    return i;
                }
            }
            return -1;
        }

        private static byte[] Prefix(byte[] nal)
        {
            var data = new byte[StartCode.Length + nal.Length];
            Buffer.BlockCopy(StartCode, 0, data, 0, StartCode.Length);
            Buffer.BlockCopy(nal, 0, data, StartCode.Length, nal.Length);
            return data;
        }
    }
}
