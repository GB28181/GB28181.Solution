using System;
using System.Collections.Generic;

namespace GB28181.Server.BuiltIn
{
    /// <summary>
    /// 最小 GB28181 PS（Program Stream）解复用器：从 RTP 载荷中提取视频 PES 的 H.264 ES。
    /// 不做完整 PS 语义解析，只按标准起始码切分 pack / system / map / PES，足以处理摄像头推流。
    /// </summary>
    internal sealed class PsVideoDemuxer
    {
        private readonly List<byte> _buf = new List<byte>(16 * 1024);

        public void Feed(byte[] payload, Action<byte[]> onEs)
        {
            if (payload == null || payload.Length == 0)
            {
                return;
            }

            _buf.AddRange(payload);
            Process(onEs);

            // 异常流保护：长时间找不到起始码时丢弃陈旧数据，避免内存无限增长
            if (_buf.Count > 4 * 1024 * 1024)
            {
                _buf.RemoveRange(0, _buf.Count - 64 * 1024);
            }
        }

        private void Process(Action<byte[]> onEs)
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
                    // MPEG-2 pack header：14 字节 + stuffing（低 3 位）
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

                if (sid == 0xBB || sid == 0xBC || sid == 0xBD || sid == 0xBE || sid == 0xBF)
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

                if (sid == 0xE0 || (sid >= 0xC0 && sid <= 0xDF))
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

                    if (sid == 0xE0)
                    {
                        int off = GetPesPayloadOffset(total);
                        if (total > off)
                        {
                            var es = new byte[total - off];
                            _buf.CopyTo(off, es, 0, es.Length);
                            onEs(es);
                        }
                    }

                    _buf.RemoveRange(0, total);
                    continue;
                }

                // 未知起始码：跳过该前缀继续寻找
                _buf.RemoveRange(0, 4);
            }
        }

        private int GetPesPayloadOffset(int total)
        {
            // MPEG-2 PES：byte6 的 '10' 标记 + header_data_length（byte8）
            if (total >= 9 && (_buf[6] & 0xC0) == 0x80)
            {
                int off = 9 + _buf[8];
                return Math.Min(off, total);
            }
            // MPEG-1 或异常：从 6 开始，后续 NAL 扫描会跳过填充字节
            return Math.Min(6, total);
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
                _sps = Prefix(nal);
                _nals.Add(_sps);
                _frameHasSps = true;
                return;
            }
            if (type == 8)
            {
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
