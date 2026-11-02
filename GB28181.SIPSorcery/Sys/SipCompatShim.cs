using System;
using System.Buffers.Binary;

namespace SIPSorcery.Sys
{
    /// <summary>
    /// 兼容垫片：SIPSorcery 10.x 已移除 6.x 的内部工具类 NetConvert / SafeXML，
    /// 而 GB28181.SIPSorcery 中从 6.x 复制的 RTP/RTCP/SIPAssets 代码仍引用它们。
    /// 这里按 6.x 语义重新实现（网络字节序大端），与官方新版 API 完全等价，
    /// 用于平滑升级到 NuGet 版 SIPSorcery，后续可逐步迁移到标准库调用。
    /// </summary>
    public static class NetConvert
    {
        public static UInt16 DoReverseEndian(UInt16 x) => BinaryPrimitives.ReverseEndianness(x);
        public static uint DoReverseEndian(uint x) => BinaryPrimitives.ReverseEndianness(x);
        public static ulong DoReverseEndian(ulong x) => BinaryPrimitives.ReverseEndianness(x);
        public static int DoReverseEndian(int x) => BinaryPrimitives.ReverseEndianness(x);

        public static ushort ParseUInt16(byte[] buffer, int posn) =>
            BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(posn, 2));

        public static uint ParseUInt32(byte[] buffer, int posn) =>
            BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(posn, 4));

        public static ulong ParseUInt64(byte[] buffer, int posn) =>
            BinaryPrimitives.ReadUInt64BigEndian(buffer.AsSpan(posn, 8));

        public static void ToBuffer(ushort val, byte[] buffer, int posn) =>
            BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(posn, 2), val);

        public static byte[] GetBytes(ushort val)
        {
            var b = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(b, val);
            return b;
        }

        public static void ToBuffer(uint val, byte[] buffer, int posn) =>
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(posn, 4), val);

        public static byte[] GetBytes(uint val)
        {
            var b = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, val);
            return b;
        }

        public static void ToBuffer(ulong val, byte[] buffer, int posn) =>
            BinaryPrimitives.WriteUInt64BigEndian(buffer.AsSpan(posn, 8), val);

        public static byte[] GetBytes(ulong val)
        {
            var b = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(b, val);
            return b;
        }

        public static uint EndianFlip(uint val) => BinaryPrimitives.ReverseEndianness(val);
    }

    /// <summary>把 XML 特殊字符转义为安全等价字符（与 sipsorcery 6.x 语义一致）。</summary>
    public class SafeXML
    {
        public static string MakeSafeXML(string xmlString)
        {
            if (xmlString != null && xmlString.Trim().Length > 0)
            {
                xmlString = System.Text.RegularExpressions.Regex.Replace(xmlString, "&", "&amp;");
                xmlString = System.Text.RegularExpressions.Regex.Replace(xmlString, "<", "&lt;");
                xmlString = System.Text.RegularExpressions.Regex.Replace(xmlString, ">", "&gt;");

                char[] xmlChars = xmlString.ToCharArray();
                for (int index = 0; index < xmlChars.Length; index++)
                {
                    int xmlCharVal = Convert.ToInt32(xmlChars[index]);
                    if (xmlCharVal < 32 && xmlCharVal != 10 && xmlCharVal != 13)
                    {
                        xmlChars[index] = ' ';
                    }
                }
                return new string(xmlChars);
            }
            else
            {
                return null;
            }
        }
    }
}
