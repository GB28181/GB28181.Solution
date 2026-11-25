using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using Microsoft.Extensions.Hosting;
using Newtonsoft.Json.Linq;

namespace GB28181.BuiltInMedia
{
    /// <summary>
    /// 内置流媒体托管服务：读取 Config/mediaServers.json 中 type=builtin 的配置，
    /// 启动独立端口的 RTP 收流 + HTTP/WebRTC 信令（默认 8038/tcp、9010/udp、23007/udp），
    /// 与 ZLMediaKit（8037/9000/22805）互不冲突，可同时运行。
    /// </summary>
    public sealed class BuiltInMediaService : BackgroundService
    {
        /// <summary>缺省 WebRTC 媒体端口（本地绑定与对外通告同一端口，SIPSorcery 要求偶数）</summary>
        public const int DefaultWebRtcPort = 23046;

        private static readonly ILog logger = LogManager.GetLogger("RpcServer");
        private static readonly BuiltInStreamRegistry Registry = new BuiltInStreamRegistry();

        private BuiltInRtpServer _rtp;
        private BuiltInHttpServer _http;
        private string _signature;

        private static string ConfigPath =>
            Path.Combine(AppContext.BaseDirectory, "Config", "mediaServers.json");

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            logger.Info("内置流媒体服务已启动（独立端口，可与第三方流媒体同时运行）");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    Apply(ReadBuiltinConfig());
                    // 定时回收空闲流：停止推流 60 秒后关闭会话并封录像文件
                    Registry.Sweep();
                }
                catch (Exception ex)
                {
                    logger.Warn("内置流媒体：启动/切换失败 " + ex.Message);
                }

                try
                {
                    await Task.Delay(5000, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            StopAll();
        }

        private sealed class BuiltInConfig
        {
            public int HttpPort;
            public int RtpPort;
            public int WebRtcPort;
            public int WebRtcPortHigh;
            public string MediaIp;
            public string Signature;
            public string RecordDir;
            /// <summary>是否录像（缺省开启）：关闭后只做实时分发，不落盘、不占磁盘</summary>
            public bool RecordEnabled;
            /// <summary>是否允许 HEVC 软转码（缺省开启）：关闭后 HEVC 流只记录告警，不启 ffmpeg 占 CPU</summary>
            public bool TranscodeEnabled;
        }

        private static BuiltInConfig ReadBuiltinConfig()
        {
            if (!File.Exists(ConfigPath))
            {
                return null;
            }

            var store = JObject.Parse(File.ReadAllText(ConfigPath));
            string activeId = (string)store["ActiveId"];
            var servers = store["Servers"] as JArray;
            if (servers == null || servers.Count == 0)
            {
                return null;
            }

            // 内置流媒体已改用独立端口，不再要求它必须是「当前使用」才启动：
            // 只要清单里存在 type=builtin 的项就常驻运行，与 ZLM 互不冲突。
            var builtins = servers.OfType<JObject>()
                .Where(x => string.Equals(((string)x["Type"] ?? string.Empty).Trim(),
                    "builtin", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (builtins.Count == 0)
            {
                return null;
            }
            var server = builtins.FirstOrDefault(x =>
                             string.Equals((string)x["Id"], activeId, StringComparison.OrdinalIgnoreCase))
                         ?? builtins[0];

            string apiBase = (string)server["ApiBase"] ?? string.Empty;
            int httpPort = 8038;
            Uri uri;
            if (Uri.TryCreate(apiBase, UriKind.Absolute, out uri) && uri.Port > 0)
            {
                httpPort = uri.Port;
            }

            int rtpPort = (int?)server["RtpPort"] ?? 9010;
            if (rtpPort <= 0)
            {
                rtpPort = 9010;
            }

            // WebRTC 媒体端口：本地绑定与对外通告是同一个端口（rtcp-mux 单端口），
            // SIPSorcery 要求偶数。WebRtcPort 是区间起点，WebRtcPortHigh 是区间终点（可配置扩容），
            // 区间内偶数端口数量即最大并发路数；区间必须与端口转发/隧道映射一致，否则公网不可达。
            int webRtcPort = (int?)server["WebRtcPort"] ?? DefaultWebRtcPort;
            if (webRtcPort <= 0)
            {
                webRtcPort = DefaultWebRtcPort;
            }
            if (webRtcPort % 2 != 0)
            {
                webRtcPort += 1;
            }
            int webRtcPortHigh = (int?)server["WebRtcPortHigh"] ?? (webRtcPort + 100);
            if (webRtcPortHigh < webRtcPort)
            {
                webRtcPortHigh = webRtcPort;
            }
            if (webRtcPortHigh % 2 != 0)
            {
                webRtcPortHigh += 1;
            }
            if (webRtcPortHigh > 65534)
            {
                webRtcPortHigh = 65534;
            }

            string mediaIp = ((string)server["MediaIp"] ?? string.Empty).Trim();
            string recordDir = ((string)server["RecordDir"] ?? string.Empty).Trim();
            // 会话级开关（缺省全开，与既有行为一致）：显存/CPU/磁盘吃紧的设备上可关掉录像或转码
            bool recordEnabled = (bool?)server["RecordEnabled"] ?? true;
            bool transcodeEnabled = (bool?)server["TranscodeEnabled"] ?? true;
            string signature = string.Join("|", httpPort, rtpPort, mediaIp, webRtcPort, webRtcPortHigh,
                recordEnabled, transcodeEnabled);

            return new BuiltInConfig
            {
                HttpPort = httpPort,
                RtpPort = rtpPort,
                WebRtcPort = webRtcPort,
                WebRtcPortHigh = webRtcPortHigh,
                MediaIp = mediaIp,
                RecordDir = recordDir,
                RecordEnabled = recordEnabled,
                TranscodeEnabled = transcodeEnabled,
                Signature = signature
            };
        }

        private void Apply(BuiltInConfig cfg)
        {
            if (cfg == null)
            {
                if (_signature != null)
                {
                    logger.Info("内置流媒体：清单中没有 type=builtin 的配置，停止内置服务");
                }
                StopAll();
                return;
            }

            if (string.Equals(_signature, cfg.Signature, StringComparison.Ordinal))
            {
                return;
            }

            StopAll();
            try
            {
                Registry.Configure(logger, () => cfg.RecordDir, cfg.RecordEnabled, cfg.TranscodeEnabled);
                // 供「停止点播时如果还有别人在看，就保留设备流」判断使用
                BuiltInStreamRegistry.ViewerCountProbe = Registry.ViewerCountOf;
                // 供「复用点播会话前先确认设备还在推流」判断使用
                BuiltInStreamRegistry.StreamAliveProbe = Registry.IsStreamAlive;

                _rtp = new BuiltInRtpServer(Registry, logger);
                _rtp.Start(cfg.RtpPort);

                _http = new BuiltInHttpServer(Registry, logger, cfg.MediaIp, cfg.RtpPort,
                    cfg.WebRtcPort, cfg.WebRtcPortHigh);
                _http.Start(cfg.HttpPort);

                _signature = cfg.Signature;
                logger.Info("内置流媒体已就绪：HTTP/信令 tcp/" + cfg.HttpPort
                            + "，RTP 收流 udp/" + cfg.RtpPort
                            + "，WebRTC 媒体 udp/" + cfg.WebRtcPort + "-" + cfg.WebRtcPortHigh
                            + "（最大并发 " + ((cfg.WebRtcPortHigh - cfg.WebRtcPort) / 2 + 1) + " 路）"
                            + "，录像目录 " + (string.IsNullOrEmpty(cfg.RecordDir) ? "默认(应用目录/file)" : cfg.RecordDir)
                            + "，录像" + (cfg.RecordEnabled ? "开启" : "关闭")
                            + "，HEVC 转码" + (cfg.TranscodeEnabled ? "开启" : "关闭")
                            + "，对外候选 IP " + (string.IsNullOrEmpty(cfg.MediaIp) ? "跟随访问地址" : cfg.MediaIp));
            }
            catch (Exception)
            {
                StopAll();
                throw;
            }
        }

        private void StopAll()
        {
            if (_http != null)
            {
                _http.Dispose();
                _http = null;
            }
            if (_rtp != null)
            {
                _rtp.Dispose();
                _rtp = null;
            }
            if (_signature != null)
            {
                Registry.Clear();
            }
            _signature = null;
        }
    }

    /// <summary>
    /// 内置流媒体的宿主扩展点：GB28181.Server 用它在启动时注入「流 → 录像子目录」解析器，
    /// 让录像落到 file/{设备码}/{通道码}/{日期}/video 下。
    /// </summary>
    public static class BuiltInMediaHooks
    {
        /// <summary>参数为流名（SSRC 8 位大写十六进制），返回形如「设备码/通道码/20261106/video」的相对子路径。</summary>
        public static void SetRecordSubDirResolver(Func<string, string> resolver)
        {
            BuiltInStreamRegistry.StreamSubDirResolver = resolver;
        }

        /// <summary>
        /// 参数为流名（SSRC 8 位大写十六进制），返回是否已向设备发出关键帧请求。
        /// 新观看端接入时调用，用于把「等设备下一个 I 帧」的几秒绿屏缩短到 1 秒内。
        /// </summary>
        public static void SetKeyFrameRequester(Func<string, bool> requester)
        {
            BuiltInStreamRegistry.KeyFrameRequester = requester;
        }

        /// <summary>
        /// 取某路流当前的观看端数量（HTTP-FLV / WS-FLV / WebRTC / HLS）。
        /// 未启用内置流媒体或流不存在时返回 0，调用方按「没人看」处理。
        /// </summary>
        public static int GetViewerCount(uint ssrc)
        {
            var probe = BuiltInStreamRegistry.ViewerCountProbe;
            return probe == null ? 0 : probe(ssrc);
        }

        /// <summary>
        /// 某路流最近 maxAgeMs 毫秒内是否收到过 RTP。
        /// 内置流媒体未启用时返回 null（无法判断，调用方不要据此否定复用）；
        /// 已启用但查不到该流时返回 false（设备侧多半早已停推，缓存会话属于死会话）。
        /// </summary>
        public static bool? IsStreamAlive(uint ssrc, int maxAgeMs)
        {
            var probe = BuiltInStreamRegistry.StreamAliveProbe;
            if (probe == null)
            {
                return null;
            }
            return probe(ssrc, maxAgeMs) ?? false;
        }
    }
}
