using System.Net;

namespace GB28181.Server.OpenApi.Core
{
    /// <summary>
    /// 决定「让设备把 RTP 推到哪里」。
    /// 同网段设备用流媒体服务器的内网收流地址；经隧道/公网 NAT 接入的设备（SIP 源地址是回环或公网地址）
    /// 路由不到平台内网地址，必须改用配置的对外收流地址（ExternalMediaIp）。
    /// </summary>
    public static class RtpReceiveIp
    {
        /// <param name="server">当前流媒体服务器配置</param>
        /// <param name="requestedIp">调用方指定的接收地址（一般为控制台地址）</param>
        /// <param name="deviceHost">设备 SIP 报文的源地址（设备注册时的 RemoteEndPoint，形如 host:port）</param>
        public static string Choose(MediaServerDto server, string requestedIp, string deviceHost)
        {
            string requested = string.IsNullOrWhiteSpace(requestedIp)
                ? (server == null ? string.Empty : (server.MediaIp ?? string.Empty).Trim())
                : requestedIp;
            string external = server == null ? null : (server.ExternalMediaIp ?? string.Empty).Trim();
            if (external.Length == 0)
            {
                return requested;
            }

            IPAddress addr;
            if (!IPAddress.TryParse(HostPart(deviceHost), out addr))
            {
                return requested;
            }

            return IsLanSource(addr) ? requested : external;
        }

        /// <summary>从 host:port 取出 IP 部分（SIPEndPoint.ToHost() 带端口）</summary>
        private static string HostPart(string endpoint)
        {
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                return null;
            }
            string s = endpoint.Trim();
            if (s.StartsWith("["))
            {
                int end = s.IndexOf(']');
                return end > 0 ? s.Substring(1, end - 1) : s;
            }
            int colon = s.LastIndexOf(':');
            // 只按端口切一次：确保切出来的是合法 IP，否则原样返回（兼容不带端口的 IPv6）
            if (colon > 0 && IPAddress.TryParse(s.Substring(0, colon), out IPAddress _))
            {
                return s.Substring(0, colon);
            }
            return s;
        }

        /// <summary>设备 SIP 源地址是否位于平台所在内网（可直接路由到内网收流地址）</summary>
        private static bool IsLanSource(IPAddress addr)
        {
            // 回环说明报文是隧道（frp/fasttunnel）转发进来的，真实设备在公网另一侧
            if (IPAddress.IsLoopback(addr))
            {
                return false;
            }
            byte[] b = addr.GetAddressBytes();
            if (b.Length != 4)
            {
                return false;
            }
            return b[0] == 10
                   || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                   || (b[0] == 192 && b[1] == 168);
        }
    }
}
