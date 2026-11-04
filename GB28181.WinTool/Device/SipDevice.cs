using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace GB28181.WinTool.Device
{
    /// <summary>
    /// 国标（GB28181）设备侧 SIP 信令客户端：向平台 REGISTER 注册、周期心跳、
    /// 应答平台的点播 INVITE（200 OK + SDP），并处理 ACK / BYE / CANCEL。
    /// 实现参考 Simulator 已验证的设备侧信令（独立 UDP socket，不依赖 SIPSorcery）。
    /// </summary>
    public sealed class SipDevice : IDisposable
    {
        private const string Crlf = "\r\n";

        private readonly object _dialogGate = new object();
        private readonly Dictionary<string, string> _toTags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Encoding _encoding;
        private readonly Random _rnd = new Random();

        private Socket _socket;
        private volatile bool _running;
        private Thread _receiveThread;
        private Thread _registerThread;
        private Thread _keepaliveThread;
        private string _callId;
        private string _fromTag;
        private long _cseq;
        private IPEndPoint _platform;

        private long _registerCount;
        private long _keepaliveCount;
        private long _requestCount;
        private long _inviteCount;
        private uint _ssrc;

        /// <summary>事件：日志输出</summary>
        public event Action<string> OnLog;

        /// <summary>事件：注册状态变化（true=已注册）</summary>
        public event Action<bool> OnRegisterChanged;

        /// <summary>事件：平台点播开始（参数：平台收流地址 IP、端口、会话 SSRC），应开始推流</summary>
        public event Action<IPEndPoint, uint> OnInviteStart;

        /// <summary>事件：平台点播结束（BYE/CANCEL），应停止推流</summary>
        public event Action OnInviteStop;

        // ============================================================ 配置

        public string DeviceId { get; set; }
        /// <summary>通道编码（平台点播的目标；单通道设备通常等于设备编码）</summary>
        public string ChannelId { get; set; }
        /// <summary>平台编码（REGISTER/MESSAGE 的 From/To domain；留空则用平台地址作 domain）</summary>
        public string PlatformId { get; set; }
        public string PlatformHost { get; set; }
        public int PlatformPort { get; set; } = 5060;
        public string LocalIp { get; set; } = "127.0.0.1";
        public int LocalPort { get; set; } = 5061;
        /// <summary>SDP 里通告的媒体地址（本机对外可达 IP）</summary>
        public string MediaIp { get; set; }
        /// <summary>SDP 里通告的媒体发送端口</summary>
        public int MediaPort { get; set; } = 20000;
        /// <summary>推流 SSRC；0=启动时自动生成（10 位十进制）</summary>
        public uint Ssrc { get { return _ssrc; } set { _ssrc = value; } }
        public int KeepaliveInterval { get; set; } = 5;
        public int ExpiresSeconds { get; set; } = 3600;
        /// <summary>报文编码（默认 GB2312，个别平台要求 UTF-8）</summary>
        public string BodyEncodingName { get; set; } = "GB2312";

        public bool Running => _running;
        public long RegisterCount => Interlocked.Read(ref _registerCount);
        public long KeepaliveCount => Interlocked.Read(ref _keepaliveCount);
        public long RequestCount => Interlocked.Read(ref _requestCount);
        public long InviteCount => Interlocked.Read(ref _inviteCount);

        public SipDevice()
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                _encoding = Encoding.GetEncoding(BodyEncodingName);
            }
            catch
            {
                _encoding = Encoding.UTF8;
            }
        }

        // ============================================================ 生命周期

        public bool Start()
        {
            if (_running)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(DeviceId)
                || string.IsNullOrWhiteSpace(PlatformHost)
                || !IPAddress.TryParse(LocalIp, out _))
            {
                Log("启动失败：设备编码 / 平台地址 / 本机 IP 配置无效");
                return false;
            }

            if (string.IsNullOrWhiteSpace(ChannelId))
            {
                ChannelId = DeviceId;
            }

            if (string.IsNullOrWhiteSpace(MediaIp))
            {
                MediaIp = LocalIp;
            }
            if (_ssrc == 0)
            {
                _ssrc = (uint)_rnd.Next(100000000, int.MaxValue);
            }

            _platform = new IPEndPoint(IPAddress.Parse(PlatformHost), PlatformPort);
            _callId = Guid.NewGuid().ToString("N") + "@" + LocalIp;
            _fromTag = _rnd.Next(0x10000000, 0x7FFFFFFF).ToString("x8");
            _running = true;

            try
            {
                _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                _socket.Bind(new IPEndPoint(IPAddress.Parse(LocalIp), LocalPort));
                _socket.ReceiveTimeout = 1000;
            }
            catch (Exception ex)
            {
                _running = false;
                Log("SIP 通道绑定失败：" + ex.Message);
                return false;
            }

            _receiveThread = new Thread(ReceiveLoop) { IsBackground = true, Name = "sip-recv" };
            _receiveThread.Start();

            _registerThread = new Thread(RegisterLoop) { IsBackground = true, Name = "sip-reg" };
            _registerThread.Start();

            _keepaliveThread = new Thread(KeepaliveLoop) { IsBackground = true, Name = "sip-ka" };
            _keepaliveThread.Start();

            Log("SIP 设备已启动：本机 " + LocalIp + ":" + LocalPort
                + "，平台 " + PlatformHost + ":" + PlatformPort
                + "，设备编码 " + DeviceId + "，媒体 " + MediaIp + ":" + MediaPort
                + "，SSRC=" + _ssrc);
            return true;
        }

        public void Stop()
        {
            if (!_running)
            {
                return;
            }
            _running = false;

            try
            {
                _receiveThread?.Join(800);
                _registerThread?.Join(800);
                _keepaliveThread?.Join(800);
            }
            catch
            {
                // 忽略
            }
            _receiveThread = _registerThread = _keepaliveThread = null;

            try
            {
                _socket?.Close();
            }
            catch
            {
                // 忽略
            }
            _socket = null;
            Log("SIP 设备已停止");
        }

        public void Dispose()
        {
            Stop();
        }

        // ============================================================ 接收与分发

        private void ReceiveLoop()
        {
            var buffer = new byte[65535];
            while (_running)
            {
                try
                {
                    EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    int length = _socket.ReceiveFrom(buffer, ref remote);
                    if (length <= 0)
                    {
                        continue;
                    }
                    var data = new byte[length];
                    Array.Copy(buffer, data, length);
                    Handle(data, (IPEndPoint)remote);
                }
                catch (SocketException ex)
                {
                    if (ex.SocketErrorCode == SocketError.TimedOut)
                    {
                        continue;
                    }
                    if (!_running)
                    {
                        return;
                    }
                    Log("接收异常：" + ex.SocketErrorCode);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Log("处理消息异常：" + ex.Message);
                }
            }
        }

        private void Handle(byte[] data, IPEndPoint remote)
        {
            var message = SipMessage.Parse(data);

            if (message.IsResponse)
            {
                Log("<<< 响应 " + message.StartLine);
                if (message.StatusCode == 401 || message.StatusCode == 407)
                {
                    Log("平台要求鉴权（401/407）：本客户端不实现摘要认证，请把平台 Authentication 设为 false");
                }
                else if (message.StatusCode >= 200 && message.StatusCode < 300)
                {
                    OnRegisterChanged?.Invoke(true);
                }
                return;
            }

            // 只信任配置的平台端点
            if (!remote.Equals(_platform))
            {
                Log("忽略非平台来源的报文：" + remote + "（配置的平台是 " + _platform + "）");
                return;
            }

            Interlocked.Increment(ref _requestCount);
            Log("<<< " + message.Method + " from " + remote);

            switch (message.Method)
            {
                case "REGISTER":
                    SendResponse(message, 200, "OK", null, true);
                    break;

                case "MESSAGE":
                    HandleMessage(message);
                    break;

                case "INVITE":
                    HandleInvite(message);
                    break;

                case "ACK":
                    Log("收到 ACK，点播链路建立完成");
                    break;

                case "BYE":
                case "CANCEL":
                    SendResponse(message, 200, "OK", null, false);
                    Log("收到 " + message.Method + "，停止推流");
                    OnInviteStop?.Invoke();
                    break;

                case "OPTIONS":
                    SendResponse(message, 200, "OK", null, true);
                    break;

                default:
                    SendResponse(message, 200, "OK", null, false);
                    break;
            }
        }

        /// <summary>响应平台 MESSAGE 查询：Catalog（上报通道）/ DeviceStatus（在线状态）</summary>
        private void HandleMessage(SipMessage message)
        {
            var body = message.BodyText(_encoding);
            var cmdType = SipMessage.Element(body, "CmdType");
            var sn = SipMessage.Element(body, "SN");
            if (string.IsNullOrEmpty(sn))
            {
                sn = "1";
            }
            // 平台按请求里的 DeviceID 匹配结果，通常为设备编码；个别平台用通道编码，原样回显
            var reqDeviceId = SipMessage.Element(body, "DeviceID");
            if (string.IsNullOrEmpty(reqDeviceId))
            {
                reqDeviceId = DeviceId;
            }

            Log("MESSAGE CmdType=" + (string.IsNullOrEmpty(cmdType) ? "(空)" : cmdType) + " SN=" + sn);

            switch (cmdType)
            {
                case "Catalog":
                    // 单通道设备：上报自身为一个 ON 通道，平台据此建通道后即可点播
                    SendResponse(message, 200, "OK", null, false);
                    SendRequest("MESSAGE", BuildCatalogXml(sn, reqDeviceId), false, null);
                    break;

                case "DeviceStatus":
                    SendResponse(message, 200, "OK", null, false);
                    SendRequest("MESSAGE", BuildDeviceStatusXml(sn, reqDeviceId), false, null);
                    break;

                default:
                    SendResponse(message, 200, "OK", null, false);
                    break;
            }
        }

        /// <summary>目录应答（单通道）</summary>
        private string BuildCatalogXml(string sn, string deviceId)
        {
            return "<?xml version=\"1.0\"?>\r\n"
                + "<Response>\r\n"
                + "<CmdType>Catalog</CmdType>\r\n"
                + "<SN>" + sn + "</SN>\r\n"
                + "<DeviceID>" + deviceId + "</DeviceID>\r\n"
                + "<SumNum>1</SumNum>\r\n"
                + "<DeviceList>\r\n"
                + "<Item>\r\n"
                + "<DeviceID>" + ChannelId + "</DeviceID>\r\n"
                + "<Name>WinTool 采集推流</Name>\r\n"
                + "<Manufacturer>GB28181.WinTool</Manufacturer>\r\n"
                + "<Model>WinTool</Model>\r\n"
                + "<Owner>本机</Owner>\r\n"
                + "<CivilCode/>\r\n"
                + "<Address>本机</Address>\r\n"
                + "<Parental>0</Parental>\r\n"
                + "<ParentID>" + deviceId + "</ParentID>\r\n"
                + "<SafetyWay>0</SafetyWay>\r\n"
                + "<RegisterWay>1</RegisterWay>\r\n"
                + "<Secrecy>0</Secrecy>\r\n"
                + "<IPAddress>" + MediaIp + "</IPAddress>\r\n"
                + "<Port>" + MediaPort + "</Port>\r\n"
                + "<Status>ON</Status>\r\n"
                + "<Longitude/>\r\n"
                + "<Latitude/>\r\n"
                + "<PTZType>0</PTZType>\r\n"
                + "</Item>\r\n"
                + "</DeviceList>\r\n"
                + "</Response>";
        }

        /// <summary>设备状态应答（在线）</summary>
        private string BuildDeviceStatusXml(string sn, string deviceId)
        {
            return "<?xml version=\"1.0\"?>\r\n"
                + "<Response>\r\n"
                + "<CmdType>DeviceStatus</CmdType>\r\n"
                + "<SN>" + sn + "</SN>\r\n"
                + "<DeviceID>" + deviceId + "</DeviceID>\r\n"
                + "<Result>OK</Result>\r\n"
                + "<Online>ON</Online>\r\n"
                + "<Status>1</Status>\r\n"
                + "</Response>";
        }

        /// <summary>应答平台点播 INVITE：100 Trying + 200 OK（SDP），并触发推流回调</summary>
        private void HandleInvite(SipMessage message)
        {
            Interlocked.Increment(ref _inviteCount);
            SendResponse(message, 100, "Trying", null, false);

            var body = message.BodyText(_encoding);
            var (ip, port) = ParseRemoteSdp(body);
            if (string.IsNullOrEmpty(ip) || port <= 0)
            {
                Log("INVITE 的 SDP 中没有可用的收流地址，拒绝点播");
                SendResponse(message, 400, "Bad Request", null, false);
                return;
            }

            // 会话 SSRC：优先取平台 INVITE 的 y=，保证与平台侧一致；取不到才用本地配置
            uint ssrc = ParseSsrc(body);
            if (ssrc == 0)
            {
                ssrc = _ssrc;
            }

            Log("INVITE 点播：平台收流 " + ip + ":" + port + "，会话 SSRC=" + ssrc
                + "，应答媒体 " + MediaIp + ":" + MediaPort);
            SendResponse(message, 200, "OK", BuildSdp(ssrc), true);

            OnInviteStart?.Invoke(new IPEndPoint(IPAddress.Parse(ip), port), ssrc);
        }

        // ============================================================ 发送

        private void SendResponse(SipMessage request, int code, string reason, string body, bool addContact)
        {
            var bodyBytes = EncodeBody(body);
            var lines = new List<string> { "SIP/2.0 " + code + " " + reason };

            foreach (var header in request.HeaderList)
            {
                if (string.Equals(header.Key, "Via", StringComparison.OrdinalIgnoreCase))
                {
                    lines.Add("Via: " + header.Value);
                }
            }
            if (lines.Count == 1 && !string.IsNullOrEmpty(request["Via"]))
            {
                lines.Add("Via: " + request["Via"]);
            }

            lines.Add("From: " + request["From"]);

            var to = request["To"];
            if (to.IndexOf("tag=", StringComparison.OrdinalIgnoreCase) < 0)
            {
                to = to + ";tag=" + ToTag(request["Call-ID"]);
            }
            lines.Add("To: " + to);

            lines.Add("Call-ID: " + request["Call-ID"]);
            lines.Add("CSeq: " + request["CSeq"]);
            if (addContact)
            {
                lines.Add("Contact: <" + ContactUri() + ">");
            }
            lines.Add("User-Agent: " + Banner());

            if (!string.IsNullOrEmpty(body))
            {
                lines.Add("Content-Type: " + (body.StartsWith("v=") ? "application/sdp" : "Application/MANSCDP+xml"));
            }

            lines.Add("Content-Length: " + bodyBytes.Length);
            lines.Add("");
            lines.Add("");

            var head = Encoding.Latin1.GetBytes(string.Join(Crlf, lines));
            var packet = new byte[head.Length + bodyBytes.Length];
            Array.Copy(head, packet, head.Length);
            Array.Copy(bodyBytes, 0, packet, head.Length, bodyBytes.Length);
            Send(packet);

            Log(">>> 响应 " + code + " " + reason + "（" + bodyBytes.Length + " 字节）");
        }

        private void SendRequest(string method, string body, bool contact, int? expires)
        {
            var bodyBytes = EncodeBody(body);
            // GB28181 规范：From/To 的 domain 为平台编码；未配置时回退平台地址
            string domain = string.IsNullOrWhiteSpace(PlatformId) ? PlatformHost : PlatformId.Trim();
            var lines = new List<string>
            {
                method + " sip:" + domain + "@" + PlatformHost + ":" + PlatformPort + " SIP/2.0",
                "Via: SIP/2.0/UDP " + LocalIp + ":" + LocalPort + ";rport;branch=z9hG4bK" + Guid.NewGuid().ToString("N"),
                "From: <sip:" + DeviceId + "@" + domain + ">;tag=" + _fromTag,
                "To: <sip:" + DeviceId + "@" + domain + ">",
                "Call-ID: " + _callId,
                "CSeq: " + Interlocked.Increment(ref _cseq) + " " + method
            };

            if (contact)
            {
                lines.Add("Contact: <" + ContactUri() + ">");
            }
            if (expires.HasValue)
            {
                lines.Add("Expires: " + expires.Value);
            }
            lines.Add("Max-Forwards: 70");
            lines.Add("User-Agent: " + Banner());

            if (bodyBytes.Length > 0)
            {
                lines.Add("Content-Type: Application/MANSCDP+xml");
            }

            lines.Add("Content-Length: " + bodyBytes.Length);
            lines.Add("");
            lines.Add("");

            var head = Encoding.Latin1.GetBytes(string.Join(Crlf, lines));
            var packet = new byte[head.Length + bodyBytes.Length];
            Array.Copy(head, packet, head.Length);
            Array.Copy(bodyBytes, 0, packet, head.Length, bodyBytes.Length);
            Send(packet);

            Log(">>> 请求 " + method + "（" + bodyBytes.Length + " 字节）");
        }

        private void Send(byte[] packet)
        {
            try
            {
                _socket.SendTo(packet, _platform);
            }
            catch (Exception ex)
            {
                Log("发送失败：" + ex.Message);
            }
        }

        private string ContactUri()
        {
            return "sip:" + DeviceId + "@" + LocalIp + ":" + LocalPort;
        }

        private string ToTag(string callId)
        {
            lock (_dialogGate)
            {
                if (!_toTags.TryGetValue(callId ?? "", out var tag))
                {
                    tag = _rnd.Next(0x10000000, 0x7FFFFFFF).ToString("x8");
                    _toTags[callId ?? ""] = tag;
                }
                return tag;
            }
        }

        private byte[] EncodeBody(string body)
        {
            if (string.IsNullOrEmpty(body))
            {
                return Array.Empty<byte>();
            }
            try
            {
                return _encoding.GetBytes(body);
            }
            catch
            {
                return Encoding.UTF8.GetBytes(body);
            }
        }

        private static string Banner()
        {
            return "GB28181.WinTool/1.0";
        }

        // ============================================================ SDP 与周期任务

        /// <summary>200 OK 的 SDP（answer）：通告本机媒体地址与发送端口</summary>
        private string BuildSdp(uint ssrc)
        {
            return "v=0" + Crlf +
                   "o=" + DeviceId + " 0 0 IN IP4 " + MediaIp + Crlf +
                   "s=Play" + Crlf +
                   "c=IN IP4 " + MediaIp + Crlf +
                   "t=0 0" + Crlf +
                   "m=video " + MediaPort + " RTP/AVP 96" + Crlf +
                   "a=sendonly" + Crlf +
                   "a=rtpmap:96 PS/90000" + Crlf +
                   "y=" + ssrc;
        }

        /// <summary>从平台 INVITE 的 SDP 中取收流地址（c=）与端口（m=video）</summary>
        private static (string Ip, int Port) ParseRemoteSdp(string sdp)
        {
            string ip = null;
            int port = 0;
            if (string.IsNullOrEmpty(sdp))
            {
                return (ip, port);
            }

            foreach (var raw in sdp.Replace("\r", "").Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("c=", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3)
                    {
                        ip = parts[2];
                    }
                }
                else if (line.StartsWith("m=video", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && int.TryParse(parts[1], out var value))
                    {
                        port = value;
                    }
                }
            }
            return (ip, port);
        }

        /// <summary>从 SDP 的 y= 行解析 SSRC（10 位十进制），解析失败返回 0</summary>
        private static uint ParseSsrc(string sdp)
        {
            if (string.IsNullOrEmpty(sdp))
            {
                return 0;
            }
            foreach (var raw in sdp.Replace("\r", "").Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("y=", StringComparison.Ordinal) && line.Length > 2)
                {
                    if (uint.TryParse(line.Substring(2).Trim(), out var ssrc))
                    {
                        return ssrc;
                    }
                }
            }
            return 0;
        }

        private void RegisterLoop()
        {
            while (_running)
            {
                try
                {
                    SendRequest("REGISTER", "", true, ExpiresSeconds);
                    Interlocked.Increment(ref _registerCount);
                }
                catch (Exception ex)
                {
                    Log("注册发送失败：" + ex.Message);
                }
                SleepInterruptible(ExpiresSeconds < 60 ? ExpiresSeconds : Math.Min(ExpiresSeconds / 2, 3600));
            }
        }

        private void KeepaliveLoop()
        {
            while (_running)
            {
                SleepInterruptible(KeepaliveInterval);
                if (!_running)
                {
                    return;
                }
                try
                {
                    SendRequest("MESSAGE", BuildKeepalive(), false, null);
                    Interlocked.Increment(ref _keepaliveCount);
                }
                catch (Exception ex)
                {
                    Log("心跳发送失败：" + ex.Message);
                }
            }
        }

        /// <summary>构造 Keepalive 心跳报文（GB/T 28181 附录 D）</summary>
        private string BuildKeepalive()
        {
            int sn = (int)(Interlocked.Increment(ref _cseq) % 1000000) + 1;
            return "<?xml version=\"1.0\"?>\r\n"
                + "<Notify>\r\n"
                + "<CmdType>Keepalive</CmdType>\r\n"
                + "<SN>" + sn + "</SN>\r\n"
                + "<DeviceID>" + DeviceId + "</DeviceID>\r\n"
                + "<Status>OK</Status>\r\n"
                + "</Notify>";
        }
        private void SleepInterruptible(int seconds)
        {
            for (int i = 0; i < Math.Max(1, seconds); i++)
            {
                if (!_running)
                {
                    return;
                }
                Thread.Sleep(1000);
            }
        }

        private void Log(string msg)
        {
            OnLog?.Invoke(msg);
        }
    }
}
