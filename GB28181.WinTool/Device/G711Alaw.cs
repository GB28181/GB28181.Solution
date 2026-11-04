using System;

namespace GB28181.WinTool.Device
{
    /// <summary>
    /// G.711 A-law 编码（纯 C#）：把 16-bit 线性 PCM（小端）编码为 8-bit A-law。
    /// 用于麦克风采集后打包进 GB28181 PS 流（内置流媒体按 PSM 0x90 识别为 G711A）。
    /// </summary>
    public static class G711Alaw
    {
        private static readonly byte[] ALAW_TABLE = BuildTable();

        private static byte[] BuildTable()
        {
            var table = new byte[65536];
            for (int i = 0; i < 65536; i++)
            {
                table[i] = EncodeOne((short)(ushort)i);
            }
            return table;
        }

        private static byte EncodeOne(short pcm)
        {
            int sign = (pcm >> 8) & 0x80;
            int value = sign != 0 ? -pcm : pcm;
            int compressed;

            if (value >= 256)
            {
                int exponent = 7;
                for (int exp = 7; exp > 0; exp--)
                {
                    if ((value >> (exp + 3)) != 0)
                    {
                        exponent = exp;
                        break;
                    }
                }
                compressed = (exponent << 4) | ((value >> (exponent + 3)) & 0x0F);
            }
            else
            {
                compressed = value >> 4;
            }

            return (byte)(sign | (compressed ^ 0x55));
        }

        /// <summary>把 16-bit 小端 PCM 字节流编码为 A-law 字节流（两倍压缩）</summary>
        public static byte[] Encode(byte[] pcm16Le)
        {
            if (pcm16Le == null || pcm16Le.Length == 0)
            {
                return Array.Empty<byte>();
            }
            var output = new byte[pcm16Le.Length / 2];
            for (int i = 0, j = 0; i + 1 < pcm16Le.Length; i += 2, j++)
            {
                short sample = (short)(pcm16Le[i] | (pcm16Le[i + 1] << 8));
                output[j] = ALAW_TABLE[sample & 0xFFFF];
            }
            return output;
        }
    }
}
