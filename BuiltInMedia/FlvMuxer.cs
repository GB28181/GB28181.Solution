using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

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
        /// <summary>是否已开始输出图像帧：新观看端从 GOP 中间接入时，首个关键帧之前的 P 帧解不出来，直接丢掉</summary>
        private bool _started;
        private uint _lastTimestamp;
        /// <summary>上一帧的源 PTS（90kHz），-1 表示未知；用于按 PTS 差分得到真实帧间隔</summary>
        private long _lastPts90k = -1;

        /// <summary>
        /// 视频 tag 的时间戳步长（毫秒），由调用方按流实测帧率设置（默认 25fps=40ms）。
        /// 必须用帧间隔而不是固定 1ms：新观看端接入时会把整段 GOP 一次性补发出去，
        /// 若按 1ms/帧递增，2 秒的 GOP 会被压成几十毫秒的时间轴，播放端表现为瞬间快进。
        /// </summary>
        public int VideoStepMs { get; set; } = 40;

        /// <summary>FLV 时间戳（毫秒）：保证单调递增（stepMs 为相对上一帧的最小步进）。</summary>
        private uint NextTimestamp(int stepMs)
        {
            uint wall = (uint)(Environment.TickCount64 - _startTicks);
            uint next = _lastTimestamp + (uint)Math.Max(1, stepMs);
            _lastTimestamp = next > wall ? next : wall;
            return _lastTimestamp;
        }

        public FlvMuxer(byte[] sps, byte[] pps)
        {
            _sps = sps;
            _pps = pps;
        }

        /// <summary>
        /// FLV 头：版本 1，flags 按实际音轨写（0x01 仅视频 / 0x05 音频+视频），数据偏移 9，然后 PreviousTagSize0。
        /// 无音轨的流必须写 0x01：flv.js 会按 flags 认定有音轨并一直等音频首帧元数据，
        /// MSE 永远不初始化，表现为 readyState 恒为 0 且不报错。
        /// </summary>
        public static byte[] BuildHeader(bool hasAudio)
        {
            var header = new byte[13];
            header[0] = (byte)'F';
            header[1] = (byte)'L';
            header[2] = (byte)'V';
            header[3] = 0x01;
            header[4] = (byte)(hasAudio ? 0x05 : 0x01);
            header[5] = 0;
            header[6] = 0;
            header[7] = 0;
            header[8] = 9;
            return header;
        }

        /// <summary>
        /// 生成 onMetaData 脚本 tag（紧跟在 FLV 头之后发送）。
        /// flv.js 的 FLVDemuxer 只有在收到 onMetaData 后，MediaInfo 的
        /// duration / metadata / hasKeyframesIndex 才非空、isComplete() 才成立，
        /// 才会回调 onMediaInfo 创建 MSE；缺这个 tag 时现象就是「解析完
        /// AVCDecoderConfigurationRecord 后一直不出图，且不报任何错」。
        /// ZLMediaKit / SRS 的 FLV 输出同样会带这个头。
        /// </summary>
        public static byte[] BuildMetadataTag(int width, int height, int fps, bool hasAudio)
        {
            using (var body = new MemoryStream(256))
            {
                WriteAmfString(body, "@setDataFrame");
                WriteAmfString(body, "onMetaData");

                body.WriteByte(0x08);                 // AMF0 ECMA array
                long countPos = body.Position;
                WriteUInt32(body, 0);                 // 字段个数占位，最后回填
                int count = 0;

                count += WriteAmfNumberProp(body, "duration", 0);
                count += WriteAmfNumberProp(body, "width", Math.Max(0, width));
                count += WriteAmfNumberProp(body, "height", Math.Max(0, height));
                count += WriteAmfNumberProp(body, "framerate", fps > 0 ? fps : 25);
                count += WriteAmfNumberProp(body, "videocodecid", 7);          // AVC
                if (hasAudio)
                {
                    count += WriteAmfNumberProp(body, "audiocodecid", 10);     // AAC
                    count += WriteAmfNumberProp(body, "audiosamplerate", 44100);
                    count += WriteAmfNumberProp(body, "audiosamplesize", 16);
                    count += WriteAmfBoolProp(body, "stereo", true);
                }
                count += WriteAmfBoolProp(body, "hasVideo", true);
                count += WriteAmfBoolProp(body, "hasAudio", hasAudio);

                body.WriteByte(0);
                body.WriteByte(0);
                body.WriteByte(0x09);                 // object end marker

                var payload = body.ToArray();
                var pos = countPos;
                payload[pos] = (byte)(count >> 24);
                payload[pos + 1] = (byte)(count >> 16);
                payload[pos + 2] = (byte)(count >> 8);
                payload[pos + 3] = (byte)count;

                return BuildScriptTag(payload);
            }
        }

        private static int WriteAmfNumberProp(Stream body, string name, double value)
        {
            WriteAmfString(body, name);
            body.WriteByte(0x00);                     // AMF0 number
            Span<byte> buf = stackalloc byte[8];
            WriteDoubleBigEndian(buf, value);
            body.Write(buf);
            return 1;
        }

        private static int WriteAmfBoolProp(Stream body, string name, bool value)
        {
            WriteAmfString(body, name);
            body.WriteByte(0x01);                     // AMF0 boolean
            body.WriteByte((byte)(value ? 1 : 0));
            return 1;
        }

        private static void WriteAmfString(Stream body, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            body.WriteByte(0x02);                     // AMF0 string
            body.WriteByte((byte)(bytes.Length >> 8));
            body.WriteByte((byte)bytes.Length);
            body.Write(bytes, 0, bytes.Length);
        }

        private static void WriteUInt32(Stream body, uint value)
        {
            body.WriteByte((byte)(value >> 24));
            body.WriteByte((byte)(value >> 16));
            body.WriteByte((byte)(value >> 8));
            body.WriteByte((byte)value);
        }

        /// <summary>AMF0 number 使用 IEEE754 双精度、大端字节序（不能用 BitConverter，小端机器会写反）。</summary>
        private static void WriteDoubleBigEndian(Span<byte> dest, double value)
        {
            long bits = BitConverter.DoubleToInt64Bits(value);
            for (int i = 0; i < 8; i++)
            {
                dest[i] = (byte)(bits >> (56 - i * 8));
            }
        }

        /// <summary>脚本 tag：TagType=18，时间戳固定 0（不参与音视频时间轴）。</summary>
        private static byte[] BuildScriptTag(byte[] payload)
        {
            var tag = new byte[11 + payload.Length + 4];
            tag[0] = 18;
            tag[1] = (byte)(payload.Length >> 16);
            tag[2] = (byte)(payload.Length >> 8);
            tag[3] = (byte)payload.Length;
            // 时间戳与时间戳扩展位均为 0
            Buffer.BlockCopy(payload, 0, tag, 11, payload.Length);

            int prevSizePos = 11 + payload.Length;
            int prevSize = 11 + payload.Length;
            tag[prevSizePos] = (byte)(prevSize >> 24);
            tag[prevSizePos + 1] = (byte)(prevSize >> 16);
            tag[prevSizePos + 2] = (byte)(prevSize >> 8);
            tag[prevSizePos + 3] = (byte)prevSize;
            return tag;
        }

        /// <summary>
        /// 把一帧 Annex-B 转成待发送的 FLV video tag 列表：
        /// 首次会带上 AVC sequence header；返回空列表表示本帧暂不可发送。
        /// pts90k 为源 PES PTS（90kHz），-1 表示未知；可用时按相邻帧 PTS 之差推进时间戳。
        /// </summary>
        public List<byte[]> BuildFrame(byte[] annexB, long pts90k = -1)
        {
            // 优先用源 PTS 差分得到帧间隔（毫秒），让 FLV 与 WebRTC 共用同一时间轴；
            // PTS 缺失或异常（非递增 / 跨度超出 1ms..1s）时回退到按实测帧率设置的步长。
            int stepMs = VideoStepMs;
            if (pts90k >= 0)
            {
                if (_lastPts90k >= 0)
                {
                    long dMs = (pts90k - _lastPts90k) / 90;
                    if (dMs >= 1 && dMs <= 1000)
                    {
                        stepMs = (int)dMs;
                    }
                }
                _lastPts90k = pts90k;
            }

            var tags = new List<byte[]>(2);
            var nals = new List<byte[]>(8);
            SplitAnnexB(annexB, nals);
            if (nals.Count == 0)
            {
                return tags;
            }

            bool keyFrame = false;
            bool configChanged = false;
            for (int i = 0; i < nals.Count; i++)
            {
                int type = nals[i][0] & 0x1F;
                if (type == 7)
                {
                    if (_sps == null)
                    {
                        _sps = nals[i];
                    }
                    else if (!NalEquals(_sps, nals[i]))
                    {
                        // 推流端热切换分辨率/编码参数会导致 SPS 变化，需要重发 sequence header
                        _sps = nals[i];
                        configChanged = true;
                    }
                }
                else if (type == 8)
                {
                    if (_pps == null)
                    {
                        _pps = nals[i];
                    }
                    else if (!NalEquals(_pps, nals[i]))
                    {
                        _pps = nals[i];
                        configChanged = true;
                    }
                }
                else if (type == 5)
                {
                    keyFrame = true;
                }
            }

            if (!_configSent || configChanged)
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

            if (!_started)
            {
                // 首个关键帧之前不做输出：浏览器拿到没有参考帧的 P 帧只能丢弃，
                // 画面会停在绿屏，等设备下一个 I 帧才恢复。宁可不出帧，减少无效流量。
                if (!keyFrame)
                {
                    return tags;
                }
                _started = true;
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

            tags.Add(BuildVideoTag(body, stepMs));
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

            return BuildVideoTag(body, VideoStepMs);
        }

        /// <summary>
        /// 把一段音频打成 FLV audio tag。codec 为 FLV SoundFormat：
        /// 7=G711A，8=G711U（8kHz mono PCM 原始），2=MP2/MP3（帧数据）。
        /// 兼容旧调用：返回拆分后的第一个 tag（MP2 可能多帧）。
        /// </summary>
        public byte[] BuildAudioTag(byte codec, byte[] pcm)
        {
            var tags = BuildAudioTags(codec, pcm);
            return tags.Count > 0 ? tags[0] : null;
        }

        /// <summary>
        /// 把一段音频打成 FLV audio tag 列表。MP2 码流按单帧拆分（FLV 规范要求
        /// 一个音频 tag 只含一个音频帧，多帧塞进一个 tag 会让解析器/播放器错位重同步，
        /// 表现为音频流异常甚至无声）；G.711 是原始 PCM，整段作为一个 tag。
        /// </summary>
        public List<byte[]> BuildAudioTags(byte codec, byte[] pcm)
        {
            var tags = new List<byte[]>();
            if (pcm == null || pcm.Length == 0)
            {
                return tags;
            }
            if (codec != PsVideoDemuxer.CodecMp2)
            {
                var tag = BuildAudioTagRaw(codec, pcm, NextTimestamp(1));
                if (tag != null)
                {
                    tags.Add(tag);
                }
                return tags;
            }

            int pos = 0;
            while (pos + 4 <= pcm.Length)
            {
                int len = MpegAudioFrameLength(pcm, pos);
                if (len <= 0)
                {
                    // 帧头残片：逐字节前移找下一个同步字
                    pos++;
                    continue;
                }
                if (pos + len > pcm.Length)
                {
                    // 帧不完整：留到下次（PsH264 已按完整帧下发，正常情况下不会到这）
                    break;
                }
                var frame = new byte[len];
                Buffer.BlockCopy(pcm, pos, frame, 0, len);
                var tag = BuildAudioTagRaw(codec, frame, NextTimestamp(26));
                if (tag != null)
                {
                    tags.Add(tag);
                }
                pos += len;
            }
            return tags;
        }

        private byte[] BuildAudioTagRaw(byte codec, byte[] pcm, uint timestamp)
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

        /// <summary>
        /// 从 ADTS 帧头构造 AAC sequence header tag（FLV SoundFormat=10 + AACPacketType=0
        /// + audioSpecificConfig）。每路 FLV 输出在第一个 raw AAC 帧之前必须发一次；
        /// 头不合法返回 null（调用方应跳过，等待下一帧）。
        /// </summary>
        public byte[] BuildAacSequenceHeaderTag(byte[] adtsFrame)
        {
            if (adtsFrame == null || adtsFrame.Length < 7
                || adtsFrame[0] != 0xFF || (adtsFrame[1] & 0xF6) != 0xF0)
            {
                return null;
            }
            int profile = (adtsFrame[2] >> 6) & 0x03;          // 0=AAC-LC
            int freqIdx = (adtsFrame[2] >> 2) & 0x0F;
            int channels = ((adtsFrame[2] & 0x01) << 2) | ((adtsFrame[3] >> 6) & 0x03);
            int aot = profile + 1;                             // audioObjectType = profile+1
            ushort cfg = (ushort)((aot << 11) | (freqIdx << 7) | (channels << 3));
            var config = new byte[] { (byte)(cfg >> 8), (byte)(cfg & 0xFF) };

            var body = new byte[2 + config.Length];
            body[0] = 0xAF;                                    // SoundFormat=10(AAC) 44k 16bit stereo
            body[1] = 0;                                       // AACPacketType = sequence header
            Buffer.BlockCopy(config, 0, body, 2, config.Length);
            return BuildAudioTagCore(body, NextTimestamp(1));
        }

        /// <summary>把一帧 AAC ADTS 打成 FLV audio tag（剥离 ADTS 头，SoundFormat=10 + AACPacketType=1）。</summary>
        public byte[] BuildAacAudioTag(byte[] adtsFrame)
        {
            if (adtsFrame == null || adtsFrame.Length < 7
                || adtsFrame[0] != 0xFF || (adtsFrame[1] & 0xF6) != 0xF0)
            {
                return null;
            }
            // protection_absent=1 时无 CRC，ADTS 头固定 7 字节；=0 时头尾各带 2 字节 CRC，共 9 字节
            int headerLen = (adtsFrame[1] & 0x01) == 1 ? 7 : 9;
            var raw = new byte[adtsFrame.Length - headerLen];
            Buffer.BlockCopy(adtsFrame, headerLen, raw, 0, raw.Length);

            var body = new byte[2 + raw.Length];
            body[0] = 0xAF;
            body[1] = 1;                                       // AACPacketType = raw
            Buffer.BlockCopy(raw, 0, body, 2, raw.Length);
            return BuildAudioTagCore(body, NextTimestamp(23));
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

        private byte[] BuildVideoTag(byte[] body, int stepMs)
        {
            uint timestamp = NextTimestamp(stepMs);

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

        private static readonly int[] BitrateMpeg1Layer1 = { 0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448 };
        private static readonly int[] BitrateMpeg1Layer2 = { 0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384 };
        private static readonly int[] BitrateMpeg1Layer3 = { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320 };
        private static readonly int[] BitrateMpeg2Layer1 = { 0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256 };
        private static readonly int[] BitrateMpeg2Layer23 = { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 };

        /// <summary>按 MPEG 音频帧头算帧长；不是合法帧头返回 0。与 PsH264 逻辑一致（byte[] 版本）。</summary>
        private static int MpegAudioFrameLength(byte[] data, int i)
        {
            if (i + 4 > data.Length)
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
            return layer == 1 ? (144 * bitrate / sampleRate + padding) * 3 : 0;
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

        /// <summary>比较两个 NAL（忽略起始码与尾部 0 填充），用于判断 SPS/PPS 是否变化。</summary>
        private static bool NalEquals(byte[] a, byte[] b)
        {
            if (ReferenceEquals(a, b))
            {
                return true;
            }
            if (a == null || b == null)
            {
                return false;
            }
            var x = StripStartCode(a);
            var y = StripStartCode(b);
            int xl = x.Length;
            while (xl > 0 && x[xl - 1] == 0)
            {
                xl--;
            }
            int yl = y.Length;
            while (yl > 0 && y[yl - 1] == 0)
            {
                yl--;
            }
            if (xl != yl)
            {
                return false;
            }
            for (int i = 0; i < xl; i++)
            {
                if (x[i] != y[i])
                {
                    return false;
                }
            }
            return true;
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
