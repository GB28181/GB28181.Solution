using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GB28181.BuiltInMedia
{
    /// <summary>
    /// 极简 HTTP 服务（默认 8037），实现与 ZLMediaKit 同形的接口：
    ///   GET  /index/api/getMediaList?secret=...
    ///   GET  /index/api/getServerConfig?secret=...
    ///   POST /index/api/webrtc?app=rtp&amp;stream=&lt;SSRC十六进制&gt;&amp;type=play
    /// 浏览器页面无需改动即可直接播放内置流。
    /// </summary>
    internal sealed class BuiltInHttpServer : IDisposable
    {
        private readonly BuiltInStreamRegistry _registry;
        private readonly ILog _log;
        private readonly string _mediaIp;
        private readonly int _rtpPort;
        private readonly int _webRtcPortLow;
        private readonly int _webRtcPortHigh;

        private TcpListener _listener;
        private CancellationTokenSource _cts;
        private Task _acceptLoop;

        public int Port { get; private set; }

        public BuiltInHttpServer(BuiltInStreamRegistry registry, ILog log, string mediaIp, int rtpPort,
            int webRtcPortLow, int webRtcPortHigh)
        {
            _registry = registry;
            _log = log;
            _mediaIp = mediaIp;
            _rtpPort = rtpPort;
            _webRtcPortLow = webRtcPortLow;
            _webRtcPortHigh = webRtcPortHigh;
        }

        public void Start(int port)
        {
            Stop();
            var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            _listener = listener;
            Port = port;
            _cts = new CancellationTokenSource();
            _acceptLoop = Task.Run(() => AcceptLoop(_cts.Token));
            _log.Info("内置流媒体：HTTP/WebRTC 信令已监听 tcp/" + port);
        }

        private async Task AcceptLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _log.Warn("内置流媒体：接受连接失败 " + ex.Message);
                    continue;
                }

                _ = Task.Run(() => HandleClientAsync(client, ct));
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            try
            {
                using (client)
                {
                    client.NoDelay = true;
                    using var stream = client.GetStream();
                    var req = await HttpRequest.ReadAsync(stream, ct).ConfigureAwait(false);
                    if (req == null)
                    {
                        return;
                    }

                    if (string.Equals(req.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
                    {
                        await WriteResponseAsync(stream, 204, null, ct).ConfigureAwait(false);
                        return;
                    }

                    // WebSocket-FLV：ws://host:8037/rtp/<SSRC十六进制>.live.flv
                    string wsFlvName;
                    if (IsWebSocketUpgrade(req) && TryParseFlvStream(req.Path, out wsFlvName))
                    {
                        var wsStream = _registry.Find(wsFlvName);
                        if (wsStream == null)
                        {
                            await WriteResponseAsync(stream, 404,
                                new JObject { ["code"] = -400, ["msg"] = "stream not found" }.ToString(Formatting.None),
                                ct).ConfigureAwait(false);
                            return;
                        }

                        string wsKey = req.Headers.TryGetValue("Sec-WebSocket-Key", out var key) ? key : null;
                        if (!await AcceptWebSocketAsync(stream, wsKey, ct).ConfigureAwait(false))
                        {
                            await WriteResponseAsync(stream, 400,
                                new JObject { ["code"] = -400, ["msg"] = "invalid websocket handshake" }.ToString(Formatting.None),
                                ct).ConfigureAwait(false);
                            return;
                        }

                        var wsSession = new WebSocketFlvSession(wsStream, stream, _log);
                        wsStream.AddWsSession(wsSession);
                        _log.Info("内置流媒体：WS-FLV 会话建立 " + wsSession.Id.ToString("N")
                                  + "，stream=" + wsStream.Name);
                        try
                        {
                            await wsSession.RunAsync(ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            wsSession.Dispose();
                        }
                        return;
                    }

                    // HTTP-FLV：/rtp/<SSRC十六进制>.live.flv（与 ZLM 的路径一致），也兼容 .flv
                    string flvName;
                    if (string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase)
                        && TryParseFlvStream(req.Path, out flvName))
                    {
                        var flvStream = _registry.Find(flvName);
                        if (flvStream == null)
                        {
                            await WriteResponseAsync(stream, 404,
                                new JObject { ["code"] = -400, ["msg"] = "stream not found" }.ToString(Formatting.None),
                                ct).ConfigureAwait(false);
                            return;
                        }

                        var session = new HttpFlvSession(flvStream, stream, _log);
                        flvStream.AddFlvSession(session);
                        _log.Info("内置流媒体：FLV 会话建立 " + session.Id.ToString("N") + "，stream=" + flvStream.Name);

                        bool headersSent = false;
                        try
                        {
                            await WriteFlvHeadersAsync(stream, ct).ConfigureAwait(false);
                            headersSent = true;
                            await session.RunAsync(ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            if (headersSent)
                            {
                                await session.WriteTrailerAsync().ConfigureAwait(false);
                            }
                            session.Dispose();
                        }
                        return;
                    }

                    // HLS：/rtp/<SSRC十六进制>/hls.m3u8 与 /rtp/<SSRC十六进制>/hls-<序号>.ts（与 ZLM 路径一致）
                    string hlsName;
                    int hlsSegment;
                    if (string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase)
                        && TryParseHlsPath(req.Path, out hlsName, out hlsSegment))
                    {
                        var hlsStream = _registry.Find(hlsName);
                        if (hlsStream == null)
                        {
                            await WriteResponseAsync(stream, 404,
                                new JObject { ["code"] = -400, ["msg"] = "stream not found" }.ToString(Formatting.None),
                                ct).ConfigureAwait(false);
                            return;
                        }

                        if (hlsSegment < 0)
                        {
                            // 播放列表：首个请求触发切片器（所有观看者共享）
                            var hls = hlsStream.EnsureHls(_log);
                            hls.Touch();
                            // 还没切出第一片时不返回空清单（hls.js 会直接判 levelEmptyError 放弃），
                            // 改为 503，让播放器按重试策略再来问一次。
                            if (!await hls.WaitForPlaylistReadyAsync(ct).ConfigureAwait(false))
                            {
                                await WriteResponseAsync(stream, 503,
                                    new JObject { ["code"] = -503, ["msg"] = "hls not ready" }.ToString(Formatting.None),
                                    ct).ConfigureAwait(false);
                                return;
                            }
                            var playlist = Encoding.UTF8.GetBytes(hls.BuildPlaylist());
                            await WriteBodyAsync(stream, 200, "application/vnd.apple.mpegurl",
                                playlist, "no-cache", ct).ConfigureAwait(false);
                            return;
                        }

                        var segments = hlsStream.GetHls();
                        if (segments == null)
                        {
                            await WriteResponseAsync(stream, 404,
                                new JObject { ["code"] = -400, ["msg"] = "hls not started" }.ToString(Formatting.None),
                                ct).ConfigureAwait(false);
                            return;
                        }
                        segments.Touch();
                        var data = segments.GetSegment(hlsSegment);
                        if (data == null)
                        {
                            await WriteResponseAsync(stream, 404,
                                new JObject { ["code"] = -400, ["msg"] = "segment not found" }.ToString(Formatting.None),
                                ct).ConfigureAwait(false);
                            return;
                        }
                        await WriteBodyAsync(stream, 200, "video/mp2t", data, "max-age=10", ct).ConfigureAwait(false);
                        return;
                    }

                    // 截图：GET /index/api/getSnap?stream=<SSRC十六进制>&timeout=<毫秒>
                    // （与 ZLM 相同的路径；内置实现直接返回 JPEG 图片流，方便 <img> / 下载直接用）
                    if (string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(req.Path, "/index/api/getSnap", StringComparison.OrdinalIgnoreCase))
                    {
                        var snapName = req.Query("stream");
                        var snapStream = _registry.Find(snapName);
                        if (snapStream == null)
                        {
                            await WriteResponseAsync(stream, 404,
                                new JObject { ["code"] = -400, ["msg"] = "stream not found" }.ToString(Formatting.None),
                                ct).ConfigureAwait(false);
                            return;
                        }

                        int timeout = 4000;
                        int.TryParse(req.Query("timeout") ?? string.Empty, out timeout);
                        var jpeg = snapStream.CaptureSnapshot(_log, timeout);
                        if (jpeg == null || jpeg.Length == 0)
                        {
                            await WriteResponseAsync(stream, 500,
                                new JObject { ["code"] = -500, ["msg"] = "no frame yet or ffmpeg unavailable" }.ToString(Formatting.None),
                                ct).ConfigureAwait(false);
                            return;
                        }

                        await WriteBodyAsync(stream, 200, "image/jpeg", jpeg, "no-cache", ct).ConfigureAwait(false);
                        _log.Info("内置流媒体：截图完成 stream=" + snapStream.Name + "，JPEG " + jpeg.Length + " 字节");
                        return;
                    }

                    string json;
                    int status = 200;

                    if (string.Equals(req.Path, "/index/api/getMediaList", StringComparison.OrdinalIgnoreCase))
                    {
                        json = BuildMediaList();
                    }
                    else if (string.Equals(req.Path, "/index/api/getServerConfig", StringComparison.OrdinalIgnoreCase))
                    {
                        json = BuildServerConfig();
                    }
                    else if (string.Equals(req.Path, "/index/api/webrtc", StringComparison.OrdinalIgnoreCase)
                             && string.Equals(req.Method, "POST", StringComparison.OrdinalIgnoreCase))
                    {
                        json = HandleWebRtc(req);
                    }
                    else
                    {
                        status = 404;
                        json = new JObject { ["code"] = -404, ["msg"] = "not found" }.ToString(Formatting.None);
                    }

                    await WriteResponseAsync(stream, status, json, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _log.Warn("内置流媒体：处理 HTTP 请求失败 " + ex.Message);
            }
        }

        private string BuildMediaList()
        {
            var data = new JArray();
            foreach (var s in _registry.Snapshot())
            {
                int fps = s.SpsFps > 0 ? s.SpsFps : s.MeasuredFps;
                var tracks = new JArray();
                tracks.Add(new JObject
                {
                    ["codec_type"] = 0,
                    ["codec_id"] = 1,
                    ["codec_id_name"] = "H264",
                    ["width"] = s.VideoWidth,
                    ["height"] = s.VideoHeight,
                    ["fps"] = fps,
                    // ready 以「是否已收到可解码的关键帧」为准（ZLM 同义），
                    // 便于前端在推流刚建立、尚未出 I 帧时提示「等待关键帧」而不是直接播放黑屏
                    ["ready"] = s.VideoReady
                });
                if (s.AudioFormat != 0)
                {
                    byte fmt = s.AudioFormat;
                    tracks.Add(new JObject
                    {
                        ["codec_type"] = 1,
                        ["codec_id"] = fmt == PsVideoDemuxer.CodecMp2 ? 2 : (fmt == 7 ? 7 : 8),
                        ["codec_id_name"] = fmt == PsVideoDemuxer.CodecMp2 ? "MP2/MP3"
                            : fmt == 7 ? "G711A" : "G711U",
                        ["sample_rate"] = fmt == PsVideoDemuxer.CodecMp2 ? 44100 : 8000,
                        ["channels"] = fmt == PsVideoDemuxer.CodecMp2 ? 2 : 1,
                        ["ready"] = true
                    });
                }
                data.Add(new JObject
                {
                    ["app"] = "rtp",
                    ["stream"] = s.Name,
                    ["schema"] = "rtsp",
                    ["aliveSecond"] = s.AliveSeconds,
                    ["createStamp"] = s.CreateStamp,
                    ["totalReaderCount"] = s.ReaderCount,
                    ["readerCount"] = s.ReaderCount,
                    ["tracks"] = tracks
                });
            }
            return new JObject { ["code"] = 0, ["data"] = data }.ToString(Formatting.None);
        }

        private string BuildServerConfig()
        {
            return new JObject
            {
                ["code"] = 0,
                ["data"] = new JArray(new JObject
                {
                    // 供平台探测区分：内置流媒体与 ZLM 端口重叠且接口同形，
                    // 只有这个标记能证明当前 8037 上跑的是内置服务而不是 ZLM。
                    ["general.mediaServerId"] = "builtin",
                    ["api.secret"] = string.Empty,
                    ["rtp_proxy.port"] = _rtpPort.ToString(),
                    ["http.port"] = Port.ToString(),
                    ["rtc.port"] = _webRtcPortLow.ToString()
                })
            }.ToString(Formatting.None);
        }

        private string HandleWebRtc(HttpRequest req)
        {
            string app = req.Query("app") ?? "rtp";
            string streamName = req.Query("stream") ?? string.Empty;
            string type = req.Query("type") ?? "play";

            if (!string.Equals(type, "play", StringComparison.OrdinalIgnoreCase))
            {
                return new JObject { ["code"] = -400, ["msg"] = "unsupported type" }.ToString(Formatting.None);
            }

            var stream = _registry.Find(streamName);
            if (stream == null)
            {
                return new JObject { ["code"] = -400, ["msg"] = "stream not found" }.ToString(Formatting.None);
            }

            if (req.Body == null || req.Body.Length == 0)
            {
                return new JObject { ["code"] = -400, ["msg"] = "empty sdp" }.ToString(Formatting.None);
            }

            try
            {
                var candidates = BuildCandidateIps(req.HostHeader);
                var session = new WebRtcPlaySession(Encoding.UTF8.GetString(req.Body), stream, candidates,
                    _webRtcPortLow, _webRtcPortHigh, _log);
                stream.AddSession(session);
                _log.Info("内置流媒体：WebRTC 会话建立 " + session.Id.ToString("N")
                          + "，app=" + app + " stream=" + stream.Name
                          + " 媒体端口=" + session.MediaPort + "（本地绑定 " + session.BindPort + "）"
                          + " 候选=" + string.Join(",", candidates));

                return new JObject
                {
                    ["code"] = 0,
                    ["id"] = session.Id.ToString("N"),
                    ["sdp"] = session.AnswerSdp
                }.ToString(Formatting.None);
            }
            catch (Exception ex)
            {
                _log.Warn("内置流媒体：WebRTC 应答失败 " + ex.Message);
                return new JObject { ["code"] = -500, ["msg"] = ex.Message }.ToString(Formatting.None);
            }
        }

        /// <summary>
        /// WebRTC 候选地址：Host 头（浏览器实际访问的地址，外网时即公网 IP）优先，
        /// 其次配置里的收流 IP；两者都拿不到可用地址时才回退到全部本机 IPv4
        /// （避免把 docker/虚拟网卡等浏览器不可达的地址混进候选）。
        /// </summary>
        private List<string> BuildCandidateIps(string hostHeader)
        {
            var list = new List<string>();

            void Add(string ip)
            {
                IPAddress addr;
                if (string.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip.Trim(), out addr))
                {
                    return;
                }
                if (addr.AddressFamily != AddressFamily.InterNetwork || addr.Equals(IPAddress.Loopback))
                {
                    return;
                }
                if (!list.Contains(addr.ToString()))
                {
                    list.Add(addr.ToString());
                }
            }

            string host = hostHeader;
            if (!string.IsNullOrEmpty(host))
            {
                int colon = host.LastIndexOf(':');
                if (colon > 0 && host.IndexOf(']') < 0)
                {
                    host = host.Substring(0, colon);
                }
                Add(host);
                if (!IPAddress.TryParse(host, out _))
                {
                    // 域名访问时解析出公网地址
                    try
                    {
                        foreach (var ip in Dns.GetHostAddresses(host))
                        {
                            Add(ip.ToString());
                        }
                    }
                    catch
                    {
                        // ignore
                    }
                }
            }

            Add(_mediaIp);

            // Host 头与配置的收流 IP 都没有拿到可用地址时才回退到全部本机网卡：
            // 本机通常有 docker/虚拟网卡（172.x、192.168.x 网桥），这些地址浏览器不可达，
            // 混进候选会让 ICE 先去做无效连通性检查，拖慢甚至卡住 WebRTC 建立。
            if (list.Count == 0)
            {
                try
                {
                    foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (ni.OperationalStatus != OperationalStatus.Up)
                        {
                            continue;
                        }
                        foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                        {
                            Add(ua.Address.ToString());
                        }
                    }
                }
                catch
                {
                    // ignore
                }
            }

            return list;
        }

        /// <summary>是否 WebSocket 升级请求（Upgrade: websocket + Connection: Upgrade）。</summary>
        private static bool IsWebSocketUpgrade(HttpRequest req)
        {
            if (!req.Headers.TryGetValue("Upgrade", out var upgrade)
                || !string.Equals(upgrade, "websocket", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return req.Headers.TryGetValue("Connection", out var connection)
                   && connection.IndexOf("upgrade", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>完成 WebSocket 握手（101）；Sec-WebSocket-Key 缺失时返回 false。</summary>
        private static async Task<bool> AcceptWebSocketAsync(NetworkStream stream, string key, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return false;
            }

            string accept;
            using (var sha1 = SHA1.Create())
            {
                var hash = sha1.ComputeHash(Encoding.ASCII.GetBytes(
                    key.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"));
                accept = Convert.ToBase64String(hash);
            }

            var head = new StringBuilder();
            head.Append("HTTP/1.1 101 Switching Protocols\r\n");
            head.Append("Upgrade: websocket\r\n");
            head.Append("Connection: Upgrade\r\n");
            head.Append("Sec-WebSocket-Accept: ").Append(accept).Append("\r\n");
            head.Append("\r\n");

            var data = Encoding.ASCII.GetBytes(head.ToString());
            await stream.WriteAsync(data, 0, data.Length, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            return true;
        }

        /// <summary>识别 HTTP-FLV 路径：/{app}/{stream}.live.flv 或 /{app}/{stream}.flv。</summary>
        private static bool TryParseFlvStream(string path, out string streamName)
        {
            streamName = null;
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            const string liveSuffix = ".live.flv";
            const string plainSuffix = ".flv";
            string file;
            if (path.EndsWith(liveSuffix, StringComparison.OrdinalIgnoreCase))
            {
                file = path.Substring(0, path.Length - liveSuffix.Length);
            }
            else if (path.EndsWith(plainSuffix, StringComparison.OrdinalIgnoreCase))
            {
                file = path.Substring(0, path.Length - plainSuffix.Length);
            }
            else
            {
                return false;
            }

            int slash = file.LastIndexOf('/');
            streamName = slash >= 0 ? file.Substring(slash + 1) : file;
            return streamName.Length > 0;
        }

        /// <summary>
        /// 识别 HLS 路径：/{app}/{stream}/hls.m3u8（或 index.m3u8）返回 segment = -1；
        /// /{app}/{stream}/hls-&lt;n&gt;.ts 返回对应切片序号。
        /// </summary>
        private static bool TryParseHlsPath(string path, out string streamName, out int segmentIndex)
        {
            streamName = null;
            segmentIndex = -1;
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            int slash = path.LastIndexOf('/');
            if (slash <= 0 || slash >= path.Length - 1)
            {
                return false;
            }

            string file = path.Substring(slash + 1);
            string parent = path.Substring(0, slash);
            int prev = parent.LastIndexOf('/');
            streamName = prev >= 0 ? parent.Substring(prev + 1) : parent;
            if (streamName.Length == 0)
            {
                return false;
            }

            if (string.Equals(file, "hls.m3u8", StringComparison.OrdinalIgnoreCase)
                || string.Equals(file, "index.m3u8", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            const string prefix = "hls-";
            const string suffix = ".ts";
            if (file.Length > prefix.Length + suffix.Length
                && file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && file.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                string number = file.Substring(prefix.Length, file.Length - prefix.Length - suffix.Length);
                if (int.TryParse(number, out segmentIndex) && segmentIndex > 0)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>带 Content-Length 的普通响应（HLS 播放列表/切片）。</summary>
        private static async Task WriteBodyAsync(NetworkStream stream, int status, string contentType,
                                                 byte[] body, string cacheControl, CancellationToken ct)
        {
            var head = new StringBuilder();
            head.Append("HTTP/1.1 ").Append(status).Append(' ').Append(StatusText(status)).Append("\r\n");
            head.Append("Content-Type: ").Append(contentType).Append("\r\n");
            head.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            head.Append("Access-Control-Allow-Origin: *\r\n");
            head.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
            head.Append("Access-Control-Allow-Headers: Content-Type\r\n");
            head.Append("Cache-Control: ").Append(cacheControl).Append("\r\n");
            head.Append("Connection: close\r\n");
            head.Append("\r\n");

            var headBytes = Encoding.UTF8.GetBytes(head.ToString());
            await stream.WriteAsync(headBytes, 0, headBytes.Length, ct).ConfigureAwait(false);
            await stream.WriteAsync(body, 0, body.Length, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        private static async Task WriteFlvHeadersAsync(NetworkStream stream, CancellationToken ct)
        {
            var head = new StringBuilder();
            head.Append("HTTP/1.1 200 OK\r\n");
            head.Append("Content-Type: video/x-flv\r\n");
            head.Append("Transfer-Encoding: chunked\r\n");
            head.Append("Access-Control-Allow-Origin: *\r\n");
            head.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
            head.Append("Access-Control-Allow-Headers: Content-Type\r\n");
            head.Append("Cache-Control: no-cache\r\n");
            head.Append("Connection: close\r\n");
            head.Append("\r\n");

            var bytes = Encoding.UTF8.GetBytes(head.ToString());
            await stream.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        private static async Task WriteResponseAsync(NetworkStream stream, int status, string json, CancellationToken ct)
        {
            var head = new StringBuilder();
            head.Append("HTTP/1.1 ").Append(status).Append(' ').Append(StatusText(status)).Append("\r\n");
            head.Append("Access-Control-Allow-Origin: *\r\n");
            head.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
            head.Append("Access-Control-Allow-Headers: Content-Type\r\n");
            head.Append("Cache-Control: no-cache\r\n");
            head.Append("Connection: close\r\n");

            byte[] body = Array.Empty<byte>();
            if (json != null)
            {
                body = Encoding.UTF8.GetBytes(json);
                head.Append("Content-Type: application/json; charset=utf-8\r\n");
                head.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            }
            head.Append("\r\n");

            var headBytes = Encoding.UTF8.GetBytes(head.ToString());
            await stream.WriteAsync(headBytes, 0, headBytes.Length, ct).ConfigureAwait(false);
            if (body.Length > 0)
            {
                await stream.WriteAsync(body, 0, body.Length, ct).ConfigureAwait(false);
            }
        }

        private static string StatusText(int status)
        {
            switch (status)
            {
                case 204: return "No Content";
                case 400: return "Bad Request";
                case 404: return "Not Found";
                default: return "OK";
            }
        }

        public void Stop()
        {
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            _listener = null;
            _cts = null;
            _acceptLoop = null;
        }

        public void Dispose()
        {
            Stop();
        }

        /// <summary>极简 HTTP 请求（只支持 Content-Length，浏览器 fetch 均满足）。</summary>
        private sealed class HttpRequest
        {
            public string Method { get; private set; }
            public string Path { get; private set; }
            public Dictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public byte[] Body { get; private set; }
            public string HostHeader => Headers.TryGetValue("Host", out var h) ? h : string.Empty;

            private string _query;

            public string Query(string key)
            {
                if (string.IsNullOrEmpty(_query))
                {
                    return null;
                }
                foreach (var part in _query.Split('&'))
                {
                    int eq = part.IndexOf('=');
                    string k = eq >= 0 ? part.Substring(0, eq) : part;
                    string v = eq >= 0 ? part.Substring(eq + 1) : string.Empty;
                    if (string.Equals(Uri.UnescapeDataString(k.Replace('+', ' ')), key, StringComparison.OrdinalIgnoreCase))
                    {
                        return Uri.UnescapeDataString(v.Replace('+', ' '));
                    }
                }
                return null;
            }

            public static async Task<HttpRequest> ReadAsync(NetworkStream stream, CancellationToken ct)
            {
                var buffer = new byte[8192];
                using var ms = new MemoryStream();
                int headerEnd = -1;
                int contentLength = 0;

                while (ms.Length < 1024 * 1024)
                {
                    int n = await stream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
                    if (n <= 0)
                    {
                        break;
                    }
                    ms.Write(buffer, 0, n);

                    if (headerEnd < 0)
                    {
                        headerEnd = FindHeaderEnd(ms.ToArray());
                        if (headerEnd > 0)
                        {
                            contentLength = ParseContentLength(ms.ToArray(), headerEnd);
                        }
                    }
                    if (headerEnd > 0 && ms.Length >= headerEnd + contentLength)
                    {
                        break;
                    }
                }

                var all = ms.ToArray();
                if (headerEnd <= 0 || all.Length < headerEnd)
                {
                    return null;
                }

                var text = Encoding.UTF8.GetString(all, 0, headerEnd);
                var lines = text.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0)
                {
                    return null;
                }

                var parts = lines[0].Split(' ');
                if (parts.Length < 2)
                {
                    return null;
                }

                var req = new HttpRequest { Method = parts[0].ToUpperInvariant() };
                var target = parts[1];
                int q = target.IndexOf('?');
                req.Path = q >= 0 ? target.Substring(0, q) : target;
                req._query = q >= 0 ? target.Substring(q + 1) : null;

                for (int i = 1; i < lines.Length; i++)
                {
                    int colon = lines[i].IndexOf(':');
                    if (colon <= 0)
                    {
                        continue;
                    }
                    req.Headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
                }

                int bodyLen = Math.Min(contentLength, all.Length - headerEnd);
                if (bodyLen > 0)
                {
                    req.Body = new byte[bodyLen];
                    Buffer.BlockCopy(all, headerEnd, req.Body, 0, bodyLen);
                }
                else
                {
                    req.Body = Array.Empty<byte>();
                }
                return req;
            }

            private static int FindHeaderEnd(byte[] bytes)
            {
                for (int i = 0; i + 3 < bytes.Length; i++)
                {
                    if (bytes[i] == 13 && bytes[i + 1] == 10 && bytes[i + 2] == 13 && bytes[i + 3] == 10)
                    {
                        return i + 4;
                    }
                }
                return -1;
            }

            private static int ParseContentLength(byte[] bytes, int headerEnd)
            {
                var text = Encoding.UTF8.GetString(bytes, 0, headerEnd);
                foreach (var line in text.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    int v;
                    if (int.TryParse(line.Substring("Content-Length:".Length).Trim(), out v))
                    {
                        return Math.Max(0, v);
                    }
                }
                return 0;
            }
        }
    }
}
