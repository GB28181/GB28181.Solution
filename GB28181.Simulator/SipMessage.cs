using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace GB28181.Simulator
{
    /// <summary>
    /// 极简 SIP 消息解析：只取首行、头部列表/字典与原始消息体。
    /// 国标信令（REGISTER / MESSAGE / INVITE / SUBSCRIBE / NOTIFY / BYE）用这些就够。
    /// </summary>
    public class SipMessage
    {
        public string StartLine { get; private set; } = "";

        /// <summary>按出现顺序保留（Via 可能有多条，应答时必须逐条回填）</summary>
        public List<KeyValuePair<string, string>> HeaderList { get; } = new List<KeyValuePair<string, string>>();

        /// <summary>头部字典（大小写不敏感，同名只保留第一条）</summary>
        public Dictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public byte[] RawBody { get; private set; } = Array.Empty<byte>();

        public bool IsResponse => StartLine.StartsWith("SIP/2.0", StringComparison.Ordinal);

        public string Method
        {
            get
            {
                if (string.IsNullOrEmpty(StartLine))
                {
                    return "";
                }
                var idx = StartLine.IndexOf(' ');
                return (idx > 0 ? StartLine.Substring(0, idx) : StartLine).Trim().ToUpperInvariant();
            }
        }

        public int StatusCode { get; private set; }

        public string this[string name] => Headers.TryGetValue(name, out var value) ? value : "";

        public static SipMessage Parse(byte[] data)
        {
            var message = new SipMessage();
            if (data == null || data.Length == 0)
            {
                return message;
            }

            int split = IndexOf(data, new byte[] { 13, 10, 13, 10 });
            int skip = 4;
            if (split < 0)
            {
                split = IndexOf(data, new byte[] { 10, 10 });
                skip = 2;
            }

            byte[] headBytes;
            if (split >= 0)
            {
                headBytes = new byte[split];
                Array.Copy(data, headBytes, split);
                message.RawBody = new byte[data.Length - split - skip];
                Array.Copy(data, split + skip, message.RawBody, 0, message.RawBody.Length);
            }
            else
            {
                headBytes = data;
            }

            var head = Encoding.Latin1.GetString(headBytes).Replace("\r\n", "\n");
            var lines = head.Split('\n');
            if (lines.Length > 0)
            {
                message.StartLine = lines[0].Trim();
            }

            for (int i = 1; i < lines.Length; i++)
            {
                var line = lines[i];
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }
                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }
                var key = line.Substring(0, colon).Trim();
                var value = line.Substring(colon + 1).Trim();
                message.HeaderList.Add(new KeyValuePair<string, string>(key, value));
                if (!message.Headers.ContainsKey(key))
                {
                    message.Headers[key] = value;
                }
            }

            if (message.IsResponse)
            {
                var parts = message.StartLine.Split(' ');
                if (parts.Length > 1 && int.TryParse(parts[1], out var code))
                {
                    message.StatusCode = code;
                }
            }

            return message;
        }

        public string BodyText(Encoding encoding)
        {
            if (RawBody == null || RawBody.Length == 0)
            {
                return "";
            }
            return encoding.GetString(RawBody);
        }

        public string CmdType(Encoding encoding)
        {
            return Element(BodyText(encoding), "CmdType");
        }

        public string Sn(Encoding encoding)
        {
            var value = Element(BodyText(encoding), "SN");
            return string.IsNullOrEmpty(value) ? "1" : value;
        }

        /// <summary>取报文中的 DeviceID（可能是设备编码，也可能是通道编码）</summary>
        public string DeviceId(Encoding encoding)
        {
            return Element(BodyText(encoding), "DeviceID");
        }

        public int IntElement(Encoding encoding, string name, int fallback)
        {
            var value = Element(BodyText(encoding), name);
            return int.TryParse(value, out var result) ? result : fallback;
        }

        /// <summary>取报文中 &lt;Name&gt;value&lt;/Name&gt; 元素的文本值（缺失返回空串）</summary>
        public string StringElement(Encoding encoding, string name)
        {
            return Element(BodyText(encoding), name);
        }

        /// <summary>取 &lt;Name&gt;value&lt;/Name&gt; 形式元素的值（不区分大小写，忽略空白）</summary>
        private static string Element(string xml, string name)
        {
            if (string.IsNullOrEmpty(xml))
            {
                return "";
            }
            var match = Regex.Match(xml, "<" + name + ">\\s*([^<]*?)\\s*</" + name + ">", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value : "";
        }

        private static int IndexOf(byte[] data, byte[] pattern)
        {
            for (int i = 0; i <= data.Length - pattern.Length; i++)
            {
                bool matched = true;
                for (int j = 0; j < pattern.Length; j++)
                {
                    if (data[i + j] != pattern[j])
                    {
                        matched = false;
                        break;
                    }
                }
                if (matched)
                {
                    return i;
                }
            }
            return -1;
        }
    }
}
