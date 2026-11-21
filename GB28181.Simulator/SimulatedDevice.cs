using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace GB28181.Simulator
{
    /// <summary>
    /// 一台被模拟的国标设备（摄像机 / NVR）。每台设备独占一个 UDP 端口与一套 SIP 会话状态。
    ///
    /// 支持的信令：
    ///   REGISTER（注册 + 周期刷新）、MESSAGE（Keepalive / Catalog / DeviceStatus / DeviceInfo /
    ///   RecordInfo / DeviceControl / ConfigDownload / PresetQuery / MobilePosition 订阅）、
    ///   INVITE（100 Trying + 200 OK + SDP，并按需发 PS/RTP）、ACK、BYE/CANCEL、
    ///   SUBSCRIBE（目录订阅后主动 NOTIFY 一次）、OPTIONS。
    /// </summary>
    internal sealed class SimulatedDevice
    {
        private const string Crlf = "\r\n";

        private readonly SimulatorOptions _options;
        private readonly DeviceOptions _device;
        private readonly Encoding _encoding;
        private readonly string _tag;
        private readonly Socket _socket;
        private readonly uint _ssrc;
        private readonly string _callId;
        private readonly string _fromTag;

        private readonly Dictionary<string, string> _toTags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly object _dialogGate = new object();
        private readonly HashSet<string> _warnedSources = new HashSet<string>(StringComparer.Ordinal);

        private IPEndPoint _platform;
        private volatile bool _running;
        private Thread _receiveThread;
        private Thread _registerThread;
        private Thread _keepaliveThread;
        private Thread _positionThread;
        private Thread _alarmThread;
        private RtpPsStreamer _streamer;
        private bool _positionRunning;
        private int _positionInterval = 10;
        private bool _playbackMode;
        private string _playbackInfo = "";
        private volatile bool _eventSubscribed;
        private Thread _eventThread;

        private int _cseq;
        private int _snSeed = 100;
        private long _registerCount;
        private long _keepaliveCount;
        private long _requestCount;
        private long _inviteCount;
        /// <summary>点播码流轮换游标：每次点播取下一个文件，保证多个示例视频交替出现</summary>
        private int _fileCursor;

        public SimulatedDevice(SimulatorOptions options, DeviceOptions device, Encoding encoding)
        {
            _options = options;
            _device = device;
            _encoding = encoding;
            _tag = device.DeviceId;

            // 单台设备可覆盖报文编码（2022 设备可用 GB18030）
            if (!string.IsNullOrWhiteSpace(device.Encoding))
            {
                try
                {
                    _encoding = Encoding.GetEncoding(device.Encoding.Trim());
                }
                catch (Exception ex)
                {
                    Log.Warn(device.DeviceId, "设备编码 " + device.Encoding + " 不可用，沿用全局 "
                                              + encoding.WebName + "：" + ex.Message);
                }
            }

            if (!uint.TryParse(device.Ssrc, out _ssrc))
            {
                _ssrc = 0x01000001u;
            }

            _callId = Guid.NewGuid().ToString("N") + "@" + options.LocalIp;
            _fromTag = Random.Shared.Next(0x10000000, 0x7FFFFFFF).ToString("x8");
            _platform = new IPEndPoint(IPAddress.Parse(options.Platform.Host), options.Platform.Port);

            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _socket.Bind(new IPEndPoint(IPAddress.Parse(options.LocalIp), device.LocalPort));
            _socket.ReceiveTimeout = 1000;
        }

        public string DeviceId => _device.DeviceId;

        /// <summary>本设备自动上报报警的周期：负数=关闭，0=跟随全局，正数=本设备周期。</summary>
        private int AlarmIntervalSeconds =>
            _device.AlarmIntervalSeconds < 0 ? 0
                : _device.AlarmIntervalSeconds > 0 ? _device.AlarmIntervalSeconds
                : _options.Alarm.AutoIntervalSeconds;

        public void Start()
        {
            _running = true;

            Log.Info(_tag, "设备启动：" + _device.Name + "，本机 " + _options.LocalIp + ":" + _device.LocalPort
                           + "，通道 " + _device.Channels.Count + " 个，SSRC=" + _ssrc);

            _receiveThread = new Thread(ReceiveLoop) { IsBackground = true, Name = "recv-" + _tag };
            _receiveThread.Start();

            _registerThread = new Thread(RegisterLoop) { IsBackground = true, Name = "reg-" + _tag };
            _registerThread.Start();

            _keepaliveThread = new Thread(KeepaliveLoop) { IsBackground = true, Name = "ka-" + _tag };
            _keepaliveThread.Start();

            if (AlarmIntervalSeconds > 0)
            {
                _alarmThread = new Thread(AlarmLoop) { IsBackground = true, Name = "alarm-" + _tag };
                _alarmThread.Start();
            }
        }

        public void Stop()
        {
            _running = false;
            _eventSubscribed = false;
            StopStream("退出");
            StopPositionReport("退出");

            try
            {
                _socket.Close();
            }
            catch
            {
                // 忽略
            }
        }

        public void TriggerAlarm()
        {
            SendAlarm("模拟报警（手动触发）");
        }

        /// <summary>切换移动位置上报，返回切换后的状态</summary>
        public bool TogglePosition()
        {
            if (_positionRunning)
            {
                StopPositionReport("手动停止");
                return false;
            }
            SetPositionReport(10);
            return true;
        }

        public string StatusLine()
        {
            var stream = _streamer == null
                ? "关"
                : ("开 " + _streamer.SentPackets + "包/" + (_streamer.SentBytes / 1024) + "KB");
            var play = _playbackMode
                ? ("回放 " + _playbackInfo + "，倍速 "
                   + (_streamer == null ? "-" : _streamer.Scale.ToString("0.##"))
                   + (_streamer?.IsPaused == true ? "（暂停）" : ""))
                : "实时";
            return _device.DeviceId + " 注册=" + Interlocked.Read(ref _registerCount)
                   + " 心跳=" + Interlocked.Read(ref _keepaliveCount)
                   + " 请求=" + Interlocked.Read(ref _requestCount)
                   + " 点播=" + Interlocked.Read(ref _inviteCount)
                   + " 发流=" + stream
                   + " 模式=" + play
                   + " 位置=" + (_positionRunning ? _positionInterval + "s" : "关");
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
                    Log.Warn(_tag, "接收异常：" + ex.SocketErrorCode);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Log.Error(_tag, "处理消息异常：" + ex.Message);
                }
            }
        }

        private void Handle(byte[] data, IPEndPoint remote)
        {
            var message = SipMessage.Parse(data);

            if (message.IsResponse)
            {
                Log.Info(_tag, "<<< 响应 " + message.StartLine);
                if (message.StatusCode == 401 || message.StatusCode == 407)
                {
                    Log.Warn(_tag, "平台要求鉴权（401/407）：本模拟器不实现摘要认证，请把平台 Authentication 设为 false");
                }
                return;
            }

            // 默认只信任配置的平台端点：现场常有多个模拟器/设备互发报文，
            // 若「收到谁的就认为平台是谁」，注册会被带到错误的对端（表现为注册无响应、目录查不到）。
            // 特殊情况（平台经 NAT/代理换端口回包）可开 allowSourceChange，此时只要同一主机就跟随。
            if (!remote.Equals(_platform))
            {
                if (_options.AllowSourceChange &&
                    string.Equals(remote.Address.ToString(), _platform.Address.ToString(), StringComparison.Ordinal))
                {
                    Log.Warn(_tag, "平台端点变化：" + _platform + " -> " + remote + "（allowSourceChange=true，后续以实际来源为准）");
                    _platform = remote;
                }
                else
                {
                    lock (_warnedSources)
                    {
                        var key = remote.ToString();
                        if (_warnedSources.Add(key))
                        {
                            Log.Warn(_tag, "忽略非平台来源的报文：" + key + "（配置的平台是 " + _platform + "）");
                        }
                    }
                    return;
                }
            }

            Interlocked.Increment(ref _requestCount);
            Log.Recv(_tag, message.Method + " from " + remote);

            switch (message.Method)
            {
                case "REGISTER":
                    SendResponse(message, 200, "OK", "", null, true);
                    break;

                case "MESSAGE":
                    SendResponse(message, 200, "OK");
                    HandleMessage(message);
                    break;

                case "INFO":
                    SendResponse(message, 200, "OK");
                    HandleInfo(message);
                    break;

                case "INVITE":
                    HandleInvite(message);
                    break;

                case "ACK":
                    Log.Info(_tag, "收到 ACK，点播链路建立完成");
                    break;

                case "BYE":
                case "CANCEL":
                    SendResponse(message, 200, "OK");
                    StopStream("收到 " + message.Method);
                    break;

                case "SUBSCRIBE":
                    SendResponse(message, 200, "OK", "", null, true);
                    HandleSubscribe(message);
                    break;

                case "OPTIONS":
                    SendResponse(message, 200, "OK", "", null, true);
                    break;

                default:
                    SendResponse(message, 200, "OK");
                    break;
            }
        }

        private void HandleMessage(SipMessage message)
        {
            var cmd = message.CmdType(_encoding);
            var sn = message.Sn(_encoding);
            // 真实设备会原样回显请求里的 DeviceID（可能是通道编码），平台也按这个编码匹配结果；
            // 这里跟随请求，避免“查通道、回设备编码”导致平台等不到结果。
            var reqDeviceId = message.DeviceId(_encoding);
            if (string.IsNullOrEmpty(reqDeviceId)) { reqDeviceId = _device.DeviceId; }
            Log.Info(_tag, "MESSAGE CmdType=" + (string.IsNullOrEmpty(cmd) ? "(空)" : cmd) + " SN=" + sn);

            switch (cmd)
            {
                case "Catalog":
                    SendRequest("MESSAGE", GbXml.Catalog(_device, sn, _options.Encoding));
                    break;

                case "DeviceStatus":
                    SendRequest("MESSAGE", GbXml.DeviceStatus(reqDeviceId, sn, _options.Encoding));
                    break;

                case "DeviceInfo":
                    SendRequest("MESSAGE", GbXml.DeviceInfo(_device, sn, _options.Encoding, reqDeviceId));
                    break;

                case "RecordInfo":
                    SendRequest("MESSAGE", GbXml.RecordInfo(_device, sn, _options.Encoding, reqDeviceId));
                    break;

                case "ConfigDownload":
                    SendRequest("MESSAGE", GbXml.ConfigDownload(_device, sn, _options.Encoding,
                        _options.ExpiresSeconds, _options.KeepaliveIntervalSeconds, reqDeviceId));
                    break;

                case "PresetQuery":
                    SendRequest("MESSAGE", GbXml.PresetQuery(_device, sn, _options.Encoding, reqDeviceId));
                    break;

                case "MobilePosition":
                    // Interval>0 开始按周期上报；0 或缺失表示停止
                    SetPositionReport(message.IntElement(_encoding, "Interval", 0));
                    break;

                case "DeviceControl":
                    {
                        // 平台在观看端接入后会请求关键帧（IFameCmd=Send），
                        // 预置码流文件只有文件头是 I 帧，回到起点即可立刻给出一帧完整画面
                        string iFrameCmd = message.StringElement(_encoding, "IFameCmd");
                        var streamer = _streamer;
                        if (string.Equals(iFrameCmd, "Send", StringComparison.OrdinalIgnoreCase))
                        {
                            if (streamer != null)
                            {
                                streamer.Seek(0);
                                Log.Info(_tag, "收到关键帧请求（IFameCmd=Send），已回到最近的关键帧");
                            }
                            else
                            {
                                Log.Info(_tag, "收到关键帧请求，但当前没有进行中的媒体会话");
                            }
                            break;
                        }
                        Log.Info(_tag, "收到设备控制指令（云台 / 布防撤防 / 重启等），已回 200 OK");
                        break;
                    }

                default:
                    Log.Info(_tag, "未识别的 CmdType，仅回 200 OK");
                    break;
            }
        }

        private void HandleInvite(SipMessage message)
        {
            Interlocked.Increment(ref _inviteCount);

            SendResponse(message, 100, "Trying");

            var body = message.BodyText(_encoding);
            var session = SessionName(body);
            var sdp = BuildSdp(session);

            // 录像回放 / 下载：平台 SDP 用 s=Playback / s=Download 区分（GB/T 28181 附录 A.2.2）
            bool isPlayback = session.IndexOf("Playback", StringComparison.OrdinalIgnoreCase) >= 0
                              || session.IndexOf("Download", StringComparison.OrdinalIgnoreCase) >= 0;

            Log.Info(_tag, "INVITE s=" + session + "（" + (isPlayback ? "回放/下载" : "实时")
                             + "），应答媒体 " + _options.Media.Ip + ":" + _options.Media.Port);
            SendResponse(message, 200, "OK", sdp, "application/sdp", true);

            _playbackMode = isPlayback;
            _playbackInfo = isPlayback ? FormatTiming(body) : "";

            StartStream(body);
        }

        /// <summary>把回放 INVITE SDP 里的 t= 时间段格式化为可读文本（如「10:00:00 ~ 10:30:00」）。</summary>
        private static string FormatTiming(string sdp)
        {
            var (start, stop) = ParseTiming(sdp);
            if (start == null || stop == null)
            {
                return "";
            }
            string F(DateTime t) => t.ToString("yyyy-MM-dd HH:mm:ss");
            return F(start.Value) + " ~ " + F(stop.Value);
        }

        /// <summary>解析 SDP 的 t=&lt;start&gt; &lt;stop&gt;（Unix 秒时间戳），无法解析时返回 (null, null)。</summary>
        private static (DateTime? Start, DateTime? Stop) ParseTiming(string sdp)
        {
            if (string.IsNullOrEmpty(sdp))
            {
                return (null, null);
            }
            foreach (var raw in sdp.Replace("\r", "").Split('\n'))
            {
                var line = raw.Trim();
                if (!line.StartsWith("t=", StringComparison.Ordinal))
                {
                    continue;
                }
                var parts = line.Substring(2).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2
                    && long.TryParse(parts[0], out var startSec) && long.TryParse(parts[1], out var stopSec))
                {
                    var start = DateTimeOffset.FromUnixTimeSeconds(startSec).LocalDateTime;
                    var stop = DateTimeOffset.FromUnixTimeSeconds(stopSec).LocalDateTime;
                    return (start, stop);
                }
            }
            return (null, null);
        }

        /// <summary>处理回放控制（SIP INFO，Content-Type: Application/MANSRTSP）：暂停/继续/倍速/定位。</summary>
        private void HandleInfo(SipMessage message)
        {
            var streamer = _streamer;
            if (streamer == null)
            {
                Log.Info(_tag, "收到 INFO 控制，但当前没有进行中的媒体会话，仅回 200");
                return;
            }
            if (!_playbackMode)
            {
                Log.Info(_tag, "收到 INFO 控制，但当前会话是实时点播，忽略（仅回 200）");
                return;
            }

            var body = message.BodyText(_encoding);
            var upper = (body ?? "").ToUpperInvariant();

            if (upper.Contains("PAUSE"))
            {
                streamer.Pause();
                Log.Info(_tag, "<<< 回放控制：暂停");
                return;
            }

            if (upper.Contains("PLAY"))
            {
                // 倍速（Scale: 0.5 / 2 / 4 …）
                var scale = ParseHeaderNumber(body, "Scale");
                if (scale.HasValue)
                {
                    streamer.SetScale(scale.Value);
                    Log.Info(_tag, "<<< 回放控制：倍速 " + scale.Value.ToString("0.##"));
                }

                // 定位（Range: npt=&lt;秒&gt;-）或继续（Range: npt=now-）
                var npt = ParseNpt(body);
                if (npt == 0)
                {
                    streamer.Resume();
                    Log.Info(_tag, "<<< 回放控制：继续");
                }
                else if (npt > 0)
                {
                    streamer.Seek(npt.Value);
                }
                else if (!scale.HasValue)
                {
                    // 只有 PLAY 没有附加参数：视为继续
                    streamer.Resume();
                    Log.Info(_tag, "<<< 回放控制：继续（无参数 PLAY）");
                }
                return;
            }

            Log.Info(_tag, "收到未识别的回放控制报文（仅回 200）：" + body);
        }

        /// <summary>解析 MANSRTSP 头部（如 Scale / CSeq），返回数值。</summary>
        private static double? ParseHeaderNumber(string body, string name)
        {
            var idx = body.IndexOf(name + ":", StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return null;
            }
            var value = body.Substring(idx + name.Length + 1).Split('\r', '\n')[0].Trim();
            if (double.TryParse(value, out var number))
            {
                return number;
            }
            return null;
        }

        /// <summary>
        /// 解析 Range: npt=…：npt=now- 返回 0（继续播放）；npt=&lt;秒&gt;- 返回秒数（定位）；
        /// 无法解析返回 -1。
        /// </summary>
        private static double? ParseNpt(string body)
        {
            var idx = body.IndexOf("Range:", StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return null;
            }
            var line = body.Substring(idx + "Range:".Length).Split('\r', '\n')[0];
            int npt = line.IndexOf("npt=", StringComparison.OrdinalIgnoreCase);
            if (npt < 0)
            {
                return null;
            }
            var value = line.Substring(npt + 4).TrimStart();
            if (value.StartsWith("now", StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }
            int dash = value.IndexOf('-');
            var number = dash >= 0 ? value.Substring(0, dash) : value;
            if (double.TryParse(number, out var seconds))
            {
                return seconds;
            }
            return null;
        }

        private void HandleSubscribe(SipMessage message)
        {
            var eventName = message["Event"];
            var body = message.BodyText(_encoding);
            Log.Info(_tag, "订阅 Event=" + (string.IsNullOrEmpty(eventName) ? "(空)" : eventName));

            if (eventName.IndexOf("Catalog", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                // 订阅成功后主动推一次目录变更通知，便于平台侧验证订阅链路
                var sn = NextSn();
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        Thread.Sleep(200);
                        SendRequest("NOTIFY", GbXml.CatalogNotify(_device, sn, _options.Encoding));
                    }
                    catch (Exception ex)
                    {
                        Log.Warn(_tag, "发送目录通知失败：" + ex.Message);
                    }
                });
            }

            // 事件/报警订阅：平台 DeviceEventSubscribe / DeviceAlarmSubscribe 用
            // SUBSCRIBE + 报文体 CmdType=Alarm 的 CatalogQuery（Event 头通常为 presence）
            bool isEventSubscribe =
                eventName.IndexOf("presence", StringComparison.OrdinalIgnoreCase) >= 0
                || eventName.IndexOf("Alarm", StringComparison.OrdinalIgnoreCase) >= 0
                || (body.IndexOf("<CmdType>", StringComparison.OrdinalIgnoreCase) >= 0
                    && body.IndexOf("Alarm", StringComparison.OrdinalIgnoreCase) >= 0);
            if (isEventSubscribe)
            {
                bool cancel = string.Equals(message["Expires"], "0", StringComparison.OrdinalIgnoreCase);
                _eventSubscribed = !cancel;
                Log.Info(_tag, "事件订阅：" + (cancel ? "取消订阅" : "已订阅，开始周期上报事件"));
                if (!cancel)
                {
                    EnsureEventLoop();
                    // 订阅成功立即上报一次事件，便于平台侧验证事件链路
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            Thread.Sleep(200);
                            SendEvent(5, "事件订阅成功，上报一条测试事件");
                        }
                        catch (Exception ex)
                        {
                            Log.Warn(_tag, "事件订阅后上报失败：" + ex.Message);
                        }
                    });
                }
            }
        }

        /// <summary>事件订阅激活后启动周期上报线程（每 15 秒轮换事件类型），已运行则复用。</summary>
        private void EnsureEventLoop()
        {
            var t = _eventThread;
            if (t != null && t.IsAlive)
            {
                return;
            }
            _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "evt-" + _tag };
            _eventThread.Start();
        }

        private void EventLoop()
        {
            int eventType = 4; // 从移动侦测开始轮换
            while (_eventSubscribed && _running)
            {
                SleepInterruptible(15);
                if (!_eventSubscribed || !_running)
                {
                    return;
                }
                SendEvent(eventType, EventDescription(eventType));
                eventType = eventType % 5 + 1;
            }
        }

        // ============================================================ 发送

        private void SendResponse(SipMessage request, int code, string reason, string body = "",
            string contentType = null, bool addContact = false)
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

            if (!string.IsNullOrEmpty(contentType))
            {
                lines.Add("Content-Type: " + contentType);
            }
            else if (bodyBytes.Length > 0)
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

            Log.Send(_tag, "<<< 响应 " + code + " " + reason + "（" + bodyBytes.Length + " 字节）");
        }

        private void SendRequest(string method, string body, string contentType = null, bool contact = false,
            int? expires = null, string eventName = null)
        {
            var bodyBytes = EncodeBody(body);
            var lines = new List<string>
            {
                method + " sip:" + _options.Platform.Id + "@" + _options.Platform.Host + ":" + _options.Platform.Port + " SIP/2.0",
                "Via: SIP/2.0/UDP " + _options.LocalIp + ":" + _device.LocalPort + ";rport;branch=z9hG4bK" + Guid.NewGuid().ToString("N"),
                "From: <sip:" + _device.DeviceId + "@" + _options.Platform.Id + ">;tag=" + _fromTag,
                "To: <sip:" + _device.DeviceId + "@" + _options.Platform.Id + ">",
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
            if (!string.IsNullOrEmpty(eventName))
            {
                lines.Add("Event: " + eventName);
            }

            lines.Add("Max-Forwards: 70");
            lines.Add("User-Agent: " + Banner());

            // GB/T 28181 附录 I：设备在 REGISTER 里声明协议版本，3.0 对应 2022 版
            if (string.Equals(method, "REGISTER", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(_device.GbVersion))
            {
                lines.Add("X-GB-Ver: " + _device.GbVersion.Trim());
            }

            if (!string.IsNullOrEmpty(contentType))
            {
                lines.Add("Content-Type: " + contentType);
            }
            else if (bodyBytes.Length > 0)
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

            Log.Send(_tag, ">>> 请求 " + method + "（" + bodyBytes.Length + " 字节）");
        }

        private void Send(byte[] packet)
        {
            try
            {
                _socket.SendTo(packet, _platform);
            }
            catch (Exception ex)
            {
                Log.Warn(_tag, "发送失败：" + ex.Message);
            }
        }

        private string ContactUri()
        {
            return "sip:" + _device.DeviceId + "@" + _options.LocalIp + ":" + _device.LocalPort;
        }

        private string ToTag(string callId)
        {
            lock (_dialogGate)
            {
                if (!_toTags.TryGetValue(callId ?? "", out var tag))
                {
                    tag = Random.Shared.Next(0x10000000, 0x7FFFFFFF).ToString("x8");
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

        private int NextSn()
        {
            return Interlocked.Increment(ref _snSeed);
        }

        private static string Banner()
        {
            return "SwallowSim/2.0 (GB28181)";
        }

        // ============================================================ SDP 与媒体

        private string BuildSdp(string sessionName)
        {
            return "v=0" + Crlf +
                   "o=" + _device.DeviceId + " 0 0 IN IP4 " + _options.Media.Ip + Crlf +
                   "s=" + (string.IsNullOrEmpty(sessionName) ? "Play" : sessionName) + Crlf +
                   "c=IN IP4 " + _options.Media.Ip + Crlf +
                   "t=0 0" + Crlf +
                   "m=video " + _options.Media.Port + " RTP/AVP " + _options.Media.RtpPayloadType + Crlf +
                   "a=recvonly" + Crlf +
                   "a=rtpmap:" + _options.Media.RtpPayloadType + " PS/90000" + Crlf +
                   "y=" + _ssrc;
        }

        private static string SessionName(string sdp)
        {
            if (string.IsNullOrEmpty(sdp))
            {
                return "Play";
            }
            foreach (var raw in sdp.Replace("\r", "").Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("s=", StringComparison.Ordinal) && line.Length > 2)
                {
                    return line.Substring(2).Trim();
                }
            }
            return "Play";
        }

        private void StartStream(string inviteSdp)
        {
            if (!_options.Stream.Enabled)
            {
                Log.Info(_tag, "发流已关闭（stream.enabled=false / --no-stream），跳过");
                return;
            }

            // 码流文件优先级：设备多文件 > 设备单文件 > 全局多文件 > 全局单文件
            var candidates = new List<string>();
            if (_device.PsFiles != null && _device.PsFiles.Count > 0)
            {
                candidates.AddRange(_device.PsFiles);
            }
            else if (!string.IsNullOrWhiteSpace(_device.PsFile))
            {
                candidates.Add(_device.PsFile);
            }
            else if (_options.Stream.PsFiles != null && _options.Stream.PsFiles.Count > 0)
            {
                candidates.AddRange(_options.Stream.PsFiles);
            }
            else if (!string.IsNullOrWhiteSpace(_options.Stream.PsFile))
            {
                candidates.Add(_options.Stream.PsFile);
            }

            var paths = new List<string>();
            foreach (string file in candidates)
            {
                if (string.IsNullOrWhiteSpace(file)) { continue; }
                string full = Path.IsPathRooted(file) ? file : Path.Combine(AppContext.BaseDirectory, file);
                if (File.Exists(full)) { paths.Add(full); }
                else { Log.Warn(_tag, "PS 码流文件不存在：" + full); }
            }

            if (paths.Count == 0)
            {
                Log.Warn(_tag, "没有可用的 PS 码流文件，本次只跑信令，不出画面");
                return;
            }

            var (ip, port) = ParseRemoteSdp(inviteSdp);
            if (string.IsNullOrEmpty(ip) || port <= 0)
            {
                Log.Warn(_tag, "INVITE 的 SDP 中没有可用的收流地址，跳过发流");
                return;
            }

            StopStream("新的点播请求");

            try
            {
                // 每次点播按顺序轮换到下一个文件；同一会话内固定播放该文件，避免中途切换导致解码器花屏/冻结
                int index = paths.Count > 1 ? _fileCursor++ % paths.Count : 0;
                string selectedPath = paths[index];
                var streamer = new RtpPsStreamer(selectedPath, new IPEndPoint(IPAddress.Parse(ip), port),
                    _ssrc, (byte)_options.Media.RtpPayloadType, _options.Stream.DurationSeconds);
                streamer.Start();
                _streamer = streamer;
                Log.Info(_tag, ">>> 开始发流：目标 " + ip + ":" + port + "，PS 文件 " + paths.Count
                               + " 个（本次轮换：" + Path.GetFileName(selectedPath) + "），"
                               + streamer.FileBytes + " 字节，SSRC=" + _ssrc
                               + "，载荷=" + _options.Media.RtpPayloadType);
            }
            catch (Exception ex)
            {
                Log.Error(_tag, "发起流失败：" + ex.Message);
            }
        }

        private void StopStream(string reason)
        {
            var streamer = _streamer;
            if (streamer == null)
            {
                return;
            }

            _streamer = null;
            streamer.Stop();
            _playbackMode = false;
            _playbackInfo = "";
            Log.Info(_tag, "<<< 停止发流（" + reason + "），已发 " + streamer.SentPackets + " 包 / " + streamer.SentBytes + " 字节");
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

        // ============================================================ 周期任务

        private void RegisterLoop()
        {
            while (_running)
            {
                try
                {
                    SendRequest("REGISTER", "", null, true, _options.ExpiresSeconds);
                    Interlocked.Increment(ref _registerCount);
                }
                catch (Exception ex)
                {
                    Log.Warn(_tag, "注册发送失败：" + ex.Message);
                }

                SleepInterruptible(_options.RegisterIntervalSeconds);
            }
        }

        private void KeepaliveLoop()
        {
            while (_running)
            {
                SleepInterruptible(_options.KeepaliveIntervalSeconds);
                if (!_running)
                {
                    return;
                }

                try
                {
                    SendRequest("MESSAGE", GbXml.Keepalive(_device.DeviceId, NextSn(), _options.Encoding));
                    Interlocked.Increment(ref _keepaliveCount);
                }
                catch (Exception ex)
                {
                    Log.Warn(_tag, "心跳发送失败：" + ex.Message);
                }
            }
        }

        private void AlarmLoop()
        {
            // 周期自动上报，事件类型轮换（视频丢失 → 视频遮挡 → 存储故障 → 移动侦测 → 外部报警）
            int eventType = 1;
            while (_running)
            {
                SleepInterruptible(AlarmIntervalSeconds);
                if (!_running)
                {
                    return;
                }
                SendEvent(eventType, EventDescription(eventType));
                eventType = eventType % 5 + 1;
            }
        }

        /// <summary>手动触发一次外部报警（控制台按键 a）。</summary>
        private void SendAlarm(string description)
        {
            SendEvent(5, description);
        }

        /// <summary>上报一条事件（CmdType=Alarm，带 EventType），优先级随机 1-4。</summary>
        private void SendEvent(int eventType, string description)
        {
            try
            {
                var priority = Random.Shared.Next(1, 5);
                SendRequest("MESSAGE", GbXml.Alarm(_device, NextSn(), _options.Encoding, priority, description, eventType));
                Log.Info(_tag, ">>> 上报事件：" + EventDescription(eventType)
                               + "（优先级=" + priority + "）" + description);
            }
            catch (Exception ex)
            {
                Log.Warn(_tag, "事件上报失败：" + ex.Message);
            }
        }

        /// <summary>GB28181 报警事件类型的中文描述。</summary>
        private static string EventDescription(int eventType)
        {
            switch (eventType)
            {
                case 1: return "视频信号丢失";
                case 2: return "视频遮挡";
                case 3: return "存储介质故障";
                case 4: return "移动侦测";
                default: return "外部报警";
            }
        }

        private void SetPositionReport(int intervalSeconds)
        {
            StopPositionReport("重新订阅");

            if (intervalSeconds <= 0)
            {
                Log.Info(_tag, "移动位置订阅：停止上报（Interval=0）");
                return;
            }

            _positionInterval = Math.Max(1, Math.Min(intervalSeconds, 3600));
            _positionRunning = true;
            _positionThread = new Thread(PositionLoop) { IsBackground = true, Name = "pos-" + _tag };
            _positionThread.Start();
            Log.Info(_tag, "移动位置订阅：每 " + _positionInterval + " 秒上报一次");
        }

        private void StopPositionReport(string reason)
        {
            if (!_positionRunning)
            {
                return;
            }
            _positionRunning = false;
            Log.Info(_tag, "移动位置上报已停止（" + reason + "）");
        }

        private void PositionLoop()
        {
            // 以天安门为基准点缓慢移动，便于在界面上看出坐标在变
            double baseLongitude = 116.397128;
            double baseLatitude = 39.916527;
            int step = 0;

            while (_positionRunning && _running)
            {
                step++;
                double longitude = baseLongitude + step * 0.0001;
                double latitude = baseLatitude + step * 0.00005;
                try
                {
                    SendRequest("MESSAGE", GbXml.MobilePosition(_device, NextSn(), _options.Encoding,
                        longitude, latitude, 12.5, 90, 45));
                }
                catch (Exception ex)
                {
                    Log.Warn(_tag, "位置上报告失败：" + ex.Message);
                }

                SleepInterruptible(_positionInterval);
            }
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
    }
}
