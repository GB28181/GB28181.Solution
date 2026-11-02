using System;
using System.Collections.Generic;

namespace GB28181.BuiltInMedia
{
    /// <summary>
    /// FLV 视频封装（AVC）：生成 FLV 头、AVC sequence header 与视频 tag。
    /// HTTP-FLV 与 WebSocket-FLV 共用同一套封装逻辑。
    /// </summary>
    internal sealed class FlvMuxer
    {
        private readonly long _startTicks = Environment.TickCount64;

        private byte[] _sps;
        private byte[] _pps;
        private bool _configSent;
        private uint _lastTimestamp;

        public FlvMuxer(byte[] sps, byte[] pps)
        {
            _sps = sps;
            _pps = pps;
        }

        /// <summary>FLV 头：版本 1，标记音频+视频 0x05，数据偏移 9，然后 PreviousTagSize0。</summary>
        public static byte[] BuildHeader()
        {
            var header = new byte[13];
            header[0] = (byte)'F';
            header[1] = (byte)'L';
            header[2] = (byte)'V';
            header[3] = 0x01;
            header[4] = 0x05;
            header[5] = 0;
            header[6] = 0;
            header[7] = 0;
            header[8] = 9;
            return header;
        }

        /// <summary>
        /// 把一帧 Annex-B 转成待发送的 FLV video tag 列表：
        /// 首次会带上 AVC sequence header；返回空列表表示本帧暂不可发送。
        /// </summary>
        public List<byte[]> BuildFrame(byte[] annexB)
        {
            var tags = new List<byte[]>(2);
            var nals = new List<byte[]>(8);
            SplitAnnexB(annexB, nals);
            if (nals.Count == 0)
            {
                return tags;
            }

            bool keyFrame = false;
            for (int i = 0; i < nals.Count; i++)
            {
                int type = nals[i][0] & 0x1F;
                if (type == 7)
                {
                    if (_sps == null)
                    {
                        _sps = nals[i];
                    }
                }
                else if (type == 8)
                {
                    if (_pps == null)
                    {
                        _pps = nals[i];
                    }
                }
                else if (type == 5)
                {
                    keyFrame = true;
                }
            }

            if (!_configSent)
            {
                if (_sps == null || _pps == null)
                {
                    return tags;
                }
                var config = BuildAvcConfigTag();
                if (config == null)
                {
                    // SPS/PPS 不合法，等下一帧再试；此时不能先发视频 tag
                    return tags;
                }
                tags.Add(config);
                _configSent = true;
            }

            // FLV 的 AVC 视频 tag 只放 VCL（SPS/PPS 已在解码配置里），顺带保留 SEI
            int bodyLen = 5;
            for (int i = 0; i < nals.Count; i++)
            {
                int type = nals[i][0] & 0x1F;
                if (type == 7 || type == 8 || type == 9)
                {
                    continue;
                }
                bodyLen += 4 + nals[i].Length;
            }
            if (bodyLen == 5)
            {
                // 本帧只有参数集，没有可显示的图像数据
                return tags;
            }

            var body = new byte[bodyLen];
            body[0] = (byte)(keyFrame ? 0x17 : 0x27);   // FrameType | CodecID(AVC)
            body[1] = 0x01;                              // AVCPacketType = NALU
            body[2] = 0;
            body[3] = 0;
            body[4] = 0;                                 // CompositionTime

            int offset = 5;
            for (int i = 0; i < nals.Count; i++)
            {
                int type = nals[i][0] & 0x1F;
                if (type == 7 || type == 8 || type == 9)
                {
                    continue;
                }
                var nal = nals[i];
                body[offset] = (byte)(nal.Length >> 24);
                body[offset + 1] = (byte)(nal.Length >> 16);
                body[offset + 2] = (byte)(nal.Length >> 8);
                body[offset + 3] = (byte)nal.Length;
                Buffer.BlockCopy(nal, 0, body, offset + 4, nal.Length);
                offset += 4 + nal.Length;
            }

            tags.Add(BuildVideoTag(body));
            return tags;
        }

        private byte[] BuildAvcConfigTag()
        {
            var sps = StripStartCode(_sps);
            var pps = StripStartCode(_pps);
            if (sps.Length < 4 || pps.Length < 2)
            {
                return null;
            }

            // 5 字节视频包头 + 5 字节 AVC 配置字段 + 2(长度)+SPS + 1+2(长度)+PPS
            int bodyLen = 5 + 8 + sps.Length + 3 + pps.Length;
            var body = new byte[bodyLen];
            body[0] = 0x17;          // 关键帧 + AVC
            body[1] = 0x00;          // AVCPacketType = sequence header
            body[2] = 0;
            body[3] = 0;
            body[4] = 0;
            body[5] = 0x01;          // configurationVersion
            body[6] = sps[1];        // AVCProfileIndication
            body[7] = sps[2];        // profile_compatibility
            body[8] = sps[3];        // AVCLevelIndication
            body[9] = 0xFF;          // lengthSizeMinusOne = 3
            body[10] = 0xE1;         // numOfSequenceParameterSets = 1
            body[11] = (byte)(sps.Length >> 8);
            body[12] = (byte)sps.Length;
            Buffer.BlockCopy(sps, 0, body, 13, sps.Length);

            int pos = 13 + sps.Length;
            body[pos] = 0x01;        // numOfPictureParameterSets = 1
            body[pos + 1] = (byte)(pps.Length >> 8);
            body[pos + 2] = (byte)pps.Length;
            Buffer.BlockCopy(pps, 0, body, pos + 3, pps.Length);

            return BuildVideoTag(body);
        }

        /// <summary>
        /// 把一段音频打成 FLV audio tag。codec 为 FLV SoundFormat：
        /// 7=G711A，8=G711U（8kHz mono PCM 原始），2=MP2/MP3（帧数据）。
        /// </summary>
        public byte[] BuildAudioTag(byte codec, byte[] pcm)
        {
            if (pcm == null || pcm.Length == 0)
            {
                return null;
            }
            if (codec != PsVideoDemuxer.CodecMp2
                && codec != PsVideoDemuxer.CodecG711A
                && codec != PsVideoDemuxer.CodecG711U)
            {
                // codec 未知时不能猜：按其它 SoundFormat 打包会让播放器解码成噪声
                return null;
            }

            uint timestamp = (uint)(Environment.TickCount64 - _startTicks);
            if (timestamp <= _lastTimestamp)
            {
                timestamp = _lastTimestamp + 1;
            }
            _lastTimestamp = timestamp;

            // 音频 tag 体只有 1 字节头 + 原始码流。只有 AAC 才在头后多一个 AACPacketType 字节，
            // MP3/MP2 与 G.711 都直接跟码流数据（多插一个字节会让每帧起始偏移 1 字节，
            // 播放器只能靠重同步容错，实测 ffmpeg 生成的 FLV 也没有这个字节）。
            var body = new byte[1 + pcm.Length];
            if (codec == PsVideoDemuxer.CodecMp2)
            {
                // SoundFormat=2(MP3)，SoundRate=3(44kHz)，SoundSize=1(16bit)，SoundType=1
                // MP3 的采样率/声道以帧头为准，这里沿用业界惯例的固定标志位
                body[0] = 0x2F;
            }
            else
            {
                // G.711：SoundFormat 7=A-law / 8=mu-law，SoundRate=0(只占位)，SoundSize=1(16bit)，
                // SoundType=0(mono)；与 ffmpeg 生成的值一致（A-law=0x72，mu-law=0x82）。
                body[0] = (byte)((codec << 4) | 0x02);
            }
            Buffer.BlockCopy(pcm, 0, body, 1, pcm.Length);
            return BuildAudioTagCore(body, timestamp);
        }

        private byte[] BuildAudioTagCore(byte[] body, uint timestamp)
        {
            var tag = new byte[11 + body.Length + 4];
            tag[0] = 8;                                  // TagType = audio
            tag[1] = (byte)(body.Length >> 16);
            tag[2] = (byte)(body.Length >> 8);
            tag[3] = (byte)body.Length;
            tag[4] = (byte)(timestamp >> 16);
            tag[5] = (byte)(timestamp >> 8);
            tag[6] = (byte)timestamp;
            tag[7] = (byte)(timestamp >> 24);            // TimestampExtended
            tag[8] = 0;
            tag[9] = 0;
            tag[10] = 0;                                 // StreamID
            Buffer.BlockCopy(body, 0, tag, 11, body.Length);

            int prevSizePos = 11 + body.Length;
            int prevSize = 11 + body.Length;
            tag[prevSizePos] = (byte)(prevSize >> 24);
            tag[prevSizePos + 1] = (byte)(prevSize >> 16);
            tag[prevSizePos + 2] = (byte)(prevSize >> 8);
            tag[prevSizePos + 3] = (byte)prevSize;

            return tag;
        }

        private byte[] BuildVideoTag(byte[] body)
        {
            uint timestamp = (uint)(Environment.TickCount64 - _startTicks);
            if (timestamp <= _lastTimestamp)
            {
                timestamp = _lastTimestamp + 1;
            }
            _lastTimestamp = timestamp;

            var tag = new byte[11 + body.Length + 4];
            tag[0] = 9;                                  // TagType = video
            tag[1] = (byte)(body.Length >> 16);
            tag[2] = (byte)(body.Length >> 8);
            tag[3] = (byte)body.Length;
            tag[4] = (byte)(timestamp >> 16);
            tag[5] = (byte)(timestamp >> 8);
            tag[6] = (byte)timestamp;
            tag[7] = (byte)(timestamp >> 24);            // TimestampExtended
            tag[8] = 0;
            tag[9] = 0;
            tag[10] = 0;                                 // StreamID
            Buffer.BlockCopy(body, 0, tag, 11, body.Length);

            int prevSizePos = 11 + body.Length;
            int prevSize = 11 + body.Length;
            tag[prevSizePos] = (byte)(prevSize >> 24);
            tag[prevSizePos + 1] = (byte)(prevSize >> 16);
            tag[prevSizePos + 2] = (byte)(prevSize >> 8);
            tag[prevSizePos + 3] = (byte)prevSize;

            return tag;
        }

        private static void SplitAnnexB(byte[] data, List<byte[]> nals)
        {
            int i = 0;
            int nalStart = -1;
            while (i + 3 < data.Length)
            {
                if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
                {
                    if (nalStart >= 0 && i > nalStart)
                    {
                        var nal = new byte[i - nalStart];
                        Buffer.BlockCopy(data, nalStart, nal, 0, nal.Length);
                        nals.Add(nal);
                    }
                    i += 3;
                    nalStart = i;
                    continue;
                }
                if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && i + 3 < data.Length && data[i + 3] == 1)
                {
                    if (nalStart >= 0 && i > nalStart)
                    {
                        var nal = new byte[i - nalStart];
                        Buffer.BlockCopy(data, nalStart, nal, 0, nal.Length);
                        nals.Add(nal);
                    }
                    i += 4;
                    nalStart = i;
                    continue;
                }
                i++;
            }

            if (nalStart >= 0 && nalStart < data.Length)
            {
                var tail = new byte[data.Length - nalStart];
                Buffer.BlockCopy(data, nalStart, tail, 0, tail.Length);
                nals.Add(tail);
            }
        }

        private static byte[] StripStartCode(byte[] nal)
        {
            if (nal == null)
            {
                return Array.Empty<byte>();
            }
            if (nal.Length > 4 && nal[0] == 0 && nal[1] == 0 && nal[2] == 0 && nal[3] == 1)
            {
                var raw = new byte[nal.Length - 4];
                Buffer.BlockCopy(nal, 4, raw, 0, raw.Length);
                return raw;
            }
            if (nal.Length > 3 && nal[0] == 0 && nal[1] == 0 && nal[2] == 1)
            {
                var raw = new byte[nal.Length - 3];
                Buffer.BlockCopy(nal, 3, raw, 0, raw.Length);
                return raw;
            }
            return nal;
        }
    }
}
