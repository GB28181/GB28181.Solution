using System;

namespace GB28181.WinTool.Device
{
    /// <summary>
    /// 最小 GB28181 PS（Program Stream）打包器：把一帧 H.264 ES 打包成
    /// pack 头 + System Header + 若干 PES 的 PS 流片段。
    ///
    /// 格式与 ffmpeg mpeg muxer 输出一致（实测比对）：
    ///   - pack 头：MPEG-1 风格 12 字节（'0010' 前导），内置流媒体与 ffmpeg 均识别；
    ///   - 无 PSM（ffmpeg 不写，内置流媒体按 NAL 兜底推断 H.264）；
    ///   - PES：stream_id=0xE2，MPEG-1 风格头（'0010' 前缀 + 5 字节 PTS，无 DTS）。
    /// </summary>
    public static class PsPackager
    {
        /// <summary>单 PES 载荷上限：packet_len 为 16 位（5+载荷 ≤ 65535）</summary>
        private const int PesPayloadMax = 30000;

        /// <summary>
        /// 打包一帧 H.264 ES 为 PS 片段（含 PSM，声明视频 0x1B + 音频 0x90）。
        /// </summary>
        /// <param name="es">H.264 裸流（Annex-B，带起始码；关键帧通常含 SPS/PPS）</param>
        /// <param name="pts90k">显示时间戳（90kHz 时钟）</param>
        /// <returns>PS 字节流</returns>
        public static byte[] PackVideoFrame(byte[] es, long pts90k)
        {
            if (es == null || es.Length == 0)
            {
                return Array.Empty<byte>();
            }

            var packHeader = PackHeader();
            var sysHeader = SysHeader();
            var psm = PsmHeader();
            var pesList = PackPesList(es, pts90k);

            int total = packHeader.Length + sysHeader.Length + psm.Length;
            foreach (var pes in pesList)
            {
                total += pes.Length;
            }

            var outBuf = new byte[total];
            int pos = 0;
            Array.Copy(packHeader, 0, outBuf, pos, packHeader.Length);
            pos += packHeader.Length;
            Array.Copy(sysHeader, 0, outBuf, pos, sysHeader.Length);
            pos += sysHeader.Length;
            Array.Copy(psm, 0, outBuf, pos, psm.Length);
            pos += psm.Length;
            foreach (var pes in pesList)
            {
                Array.Copy(pes, 0, outBuf, pos, pes.Length);
                pos += pes.Length;
            }
            return outBuf;
        }

        /// <summary>
        /// 打包一段 G.711 A-law 音频为 PS 片段（含 PSM，声明视频 0x1B + 音频 0x90）。
        /// </summary>
        /// <param name="alaw">G.711 A-law 数据</param>
        /// <param name="pts90k">显示时间戳（90kHz 时钟）</param>
        /// <returns>PS 字节流</returns>
        public static byte[] PackAudioFrame(byte[] alaw, long pts90k)
        {
            if (alaw == null || alaw.Length == 0)
            {
                return Array.Empty<byte>();
            }

            var packHeader = PackHeader();
            var sysHeader = SysHeader();
            var psm = PsmHeader();
            var pes = PackAudioPes(alaw, pts90k);

            var outBuf = new byte[packHeader.Length + sysHeader.Length + psm.Length + pes.Length];
            int pos = 0;
            Array.Copy(packHeader, 0, outBuf, pos, packHeader.Length);
            pos += packHeader.Length;
            Array.Copy(sysHeader, 0, outBuf, pos, sysHeader.Length);
            pos += sysHeader.Length;
            Array.Copy(psm, 0, outBuf, pos, psm.Length);
            pos += psm.Length;
            Array.Copy(pes, 0, outBuf, pos, pes.Length);
            return outBuf;
        }

        /// <summary>pack 头：00 00 01 BA + 8 字节 MPEG-1 风格（与 ffmpeg mpeg muxer 输出一致）</summary>
        private static byte[] PackHeader()
        {
            // 固定模板（SCR=0）：'0010' + SCR[32..30](0) + marker + SCR[29..15](0) + marker
            // + SCR[14..0](0) + marker + SCR_ext(0) + marker + mux_rate
            return new byte[]
            {
                0x00, 0x00, 0x01, 0xBA,
                0x21, 0x00, 0x01, 0x00, 0x01, 0xC3, 0x33, 0x67
            };
        }

        /// <summary>System Header：00 00 01 BB + length(9) + 9 字节（与 ffmpeg 输出一致）</summary>
        private static byte[] SysHeader()
        {
            return new byte[]
            {
                0x00, 0x00, 0x01, 0xBB,
                0x00, 0x09,
                0xC3, 0x33, 0x67, 0x00, 0x21, 0xFF, 0xE2, 0xE0, 0xE6
            };
        }

        /// <summary>
        /// PSM：00 00 01 BC，声明视频（0x1B/0xE0）与音频（0x90/0xC0）。
        /// 音频必须靠 PSM 声明（G.711 无同步字可识别），内置流媒体按 0x90 识别为 G711A。
        /// </summary>
        private static byte[] PsmHeader()
        {
            // 载荷：1(current/version) + 1(reserved/marker) + 2(infoLen=0)
            //     + 2(mapLen=8) + 4(video entry) + 4(audio entry) + 4(CRC)
            return new byte[]
            {
                0x00, 0x00, 0x01, 0xBC,
                0x00, 0x12,                       // program_stream_map_length = 18
                0xC0,                             // current_next=1, version=0
                0x80,                             // reserved + marker
                0x00, 0x00,                       // program_stream_info_length = 0
                0x00, 0x08,                       // elementary_stream_map_length = 8
                0x1B, 0xE0, 0x00, 0x00,           // video: H.264, stream_id 0xE0
                0x90, 0xC0, 0x00, 0x00,           // audio: G711A, stream_id 0xC0
                0x2E, 0xB9, 0x0F, 0x3D            // CRC（解复用器不校验）
            };
        }

        /// <summary>把 ES 分片为多个 PES（每片 ≤ PesPayloadMax），MPEG-1 风格 PES 头（仅 PTS）</summary>
        private static byte[][] PackPesList(byte[] es, long pts90k)
        {
            int sliceCount = (es.Length + PesPayloadMax - 1) / PesPayloadMax;
            var list = new byte[sliceCount][];

            int offset = 0;
            for (int i = 0; i < sliceCount; i++)
            {
                int sliceLen = Math.Min(PesPayloadMax, es.Length - offset);
                list[i] = PackPes(0xE2, es, offset, sliceLen, pts90k);
                offset += sliceLen;
            }
            return list;
        }

        /// <summary>打包一个音频 PES（stream_id 0xC0，G.711 A-law）</summary>
        private static byte[] PackAudioPes(byte[] alaw, long pts90k)
        {
            return PackPes(0xC0, alaw, 0, alaw.Length, pts90k);
        }

        /// <summary>打包一个 PES：起始码 + stream_id + packet_len + PTS(5) + payload（MPEG-1 风格，仅 PTS）</summary>
        private static byte[] PackPes(byte streamId, byte[] data, int offset, int length, long pts90k)
        {
            var pes = new byte[11 + length];
            pes[0] = 0x00; pes[1] = 0x00; pes[2] = 0x01; pes[3] = streamId;
            int packetLen = 5 + length; // PTS(5) + payload
            pes[4] = (byte)(packetLen >> 8);
            pes[5] = (byte)packetLen;
            WritePts(pes, 6, pts90k);
            Array.Copy(data, offset, pes, 11, length);
            return pes;
        }

        /// <summary>写 33 位 PTS（5 字节，'0010' 前缀 + 3+1+15+1+15+1 编码，ISO 13818-1）</summary>
        private static void WritePts(byte[] buf, int offset, long pts)
        {
            uint v = (uint)(pts & 0x1FFFFFFFF);
            buf[offset] = (byte)((0x02 << 4) | ((v >> 30) & 0x07) << 1 | 0x01);
            buf[offset + 1] = (byte)((v >> 22) & 0xFF);
            buf[offset + 2] = (byte)(((v >> 15) & 0x7F) << 1 | 0x01);
            buf[offset + 3] = (byte)((v >> 7) & 0xFF);
            buf[offset + 4] = (byte)((v & 0x7F) << 1 | 0x01);
        }
    }
}
