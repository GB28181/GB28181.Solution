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
            public string MediaIp;
            public string Signature;
            public string RecordDir;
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
            // SIPSorcery 要求偶数，落在公网已开放的 23000-23050 区间。
            int webRtcPort = (int?)server["WebRtcPort"] ?? DefaultWebRtcPort;
            if (webRtcPort <= 0)
            {
                webRtcPort = DefaultWebRtcPort;
            }
            if (webRtcPort % 2 != 0)
            {
                webRtcPort += 1;
            }

            string mediaIp = ((string)server["MediaIp"] ?? string.Empty).Trim();
            string recordDir = ((string)server["RecordDir"] ?? string.Empty).Trim();
            string signature = string.Join("|", httpPort, rtpPort, mediaIp, webRtcPort);

            return new BuiltInConfig
            {
                HttpPort = httpPort,
                RtpPort = rtpPort,
                WebRtcPort = webRtcPort,
                MediaIp = mediaIp,
                RecordDir = recordDir,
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
                Registry.Configure(logger, () => cfg.RecordDir);

                _rtp = new BuiltInRtpServer(Registry, logger);
                _rtp.Start(cfg.RtpPort);

                _http = new BuiltInHttpServer(Registry, logger, cfg.MediaIp, cfg.RtpPort, cfg.WebRtcPort);
                _http.Start(cfg.HttpPort);

                _signature = cfg.Signature;
                logger.Info("内置流媒体已就绪：HTTP/信令 tcp/" + cfg.HttpPort
                            + "，RTP 收流 udp/" + cfg.RtpPort
                            + "，WebRTC 媒体 udp/" + cfg.WebRtcPort
                            + "，录像目录 " + (string.IsNullOrEmpty(cfg.RecordDir) ? "默认(应用目录/file)" : cfg.RecordDir)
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
    }
}
