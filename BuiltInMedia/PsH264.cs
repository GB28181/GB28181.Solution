using System;
using System.Collections.Generic;

namespace GB28181.BuiltInMedia
{
    /// <summary>
    /// 最小 GB28181 PS（Program Stream）解复用器：从 RTP 载荷中提取视频 PES 的 H.264 ES
    /// 与音频 PES 的 G.711 ES。不做完整 PS 语义解析，只按标准起始码切分
    /// pack / system / map / PES，足以处理摄像头推流。
    /// </summary>
    internal sealed class PsVideoDemuxer
    {
        /// <summary>音频 PES 里解析到的 codec（映射为 FLV SoundFormat：2=MP2/MP3，7=G711A，8=G711U）。</summary>
        internal const byte CodecNone = 0;
        internal const byte CodecMp2 = 2;
        internal const byte CodecG711A = 7;
        internal const byte CodecG711U = 8;

        private readonly List<byte> _buf = new List<byte>(16 * 1024);
        private byte _audioFormat = CodecNone;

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
                                _audioFormat = CodecMp2;
                                off = sync;
                            }
                        }
                        if (total > off)
                        {
                            var es = new byte[total - off];
                            _buf.CopyTo(off, es, 0, es.Length);
                            onAudio(es, pts, _audioFormat);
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

        /// <summary>
        /// 解析 Program Stream Map（0xBC）载荷：遍历 elementary stream map，
        /// 找到第一个音频流（stream_id 0xC0~0xDF），按其 stream_type 判定 codec。
        /// </summary>
        private void ParsePsMap(int total)
        {
            // 载荷布局：current_next(1)+version/reserved(2)+marker(1) = 3 字节，
            // program_stream_info_length(2)，然后 elementary_stream_map。
            int pos = 6 + 5;
            if (pos + 2 > total)
            {
                return;
            }
            int infoLen = (_buf[6 + 3] << 8) | _buf[6 + 4];
            pos += infoLen;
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
                if (streamId >= 0xC0 && streamId <= 0xDF && _audioFormat == CodecNone)
                {
                    // 常见音频流映射：0x90=G711A，0x91=G711U，0x03=MPEG 音频（MP2/MP3）
                    if (streamType == 0x90)
                    {
                        _audioFormat = CodecG711A;
                    }
                    else if (streamType == 0x91)
                    {
                        _audioFormat = CodecG711U;
                    }
                    else if (streamType == 0x03)
                    {
                        _audioFormat = CodecMp2;
                    }
                }
                pos += 4 + esInfoLen;
            }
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

            // MPEG-1：时间戳类型在字节 6 的高 4 位（0x02=PTS，0x03=PTS+DTS，0x0F=无）
            int type = (c >> 4) & 0x0F;
            if (type == 0x02 || type == 0x03)
            {
                pts = ParseTimestamp(pos + 1);
                pos += 5;
                if (type == 0x03)
                {
                    // 带 DTS：跳过 5 字节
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
                if (_hasVcl)
                {
                    Flush(onFrame);
                }

                if (type == 5)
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
