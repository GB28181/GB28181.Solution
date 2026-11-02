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
    /// 内置流媒体托管服务：读取 Config/mediaServers.json，仅当「当前使用」的服务器
    /// type=builtin 时启动内置的 RTP 收流 + HTTP/WebRTC 信令；
    /// 切换到其它第三方流媒体时自动释放端口，保证内置与第三方不会同时占用 9000/8037/22805。
    /// </summary>
    public sealed class BuiltInMediaService : BackgroundService
    {
        /// <summary>WebRTC 媒体端口，与 ZLM 保持一致（对外映射 22805/udp）</summary>
        public const int WebRtcMediaPort = 22805;

        private static readonly ILog logger = LogManager.GetLogger("RpcServer");
        private static readonly BuiltInStreamRegistry Registry = new BuiltInStreamRegistry();

        private BuiltInRtpServer _rtp;
        private BuiltInHttpServer _http;
        private string _signature;

        private static string ConfigPath =>
            Path.Combine(AppContext.BaseDirectory, "Config", "mediaServers.json");

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            logger.Info("内置流媒体服务已启动（等待激活 type=builtin 的配置）");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    Apply(ReadActiveBuiltIn());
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
            public string MediaIp;
            public string Signature;
            public string RecordDir;
        }

        private static BuiltInConfig ReadActiveBuiltIn()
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

            var server = servers.OfType<JObject>()
                .FirstOrDefault(x => string.Equals((string)x["Id"], activeId, StringComparison.OrdinalIgnoreCase))
                ?? servers.OfType<JObject>().FirstOrDefault();
            if (server == null)
            {
                return null;
            }

            string type = ((string)server["Type"] ?? string.Empty).Trim().ToLowerInvariant();
            if (type != "builtin")
            {
                return null;
            }

            string apiBase = (string)server["ApiBase"] ?? string.Empty;
            int httpPort = 8037;
            Uri uri;
            if (Uri.TryCreate(apiBase, UriKind.Absolute, out uri) && uri.Port > 0)
            {
                httpPort = uri.Port;
            }

            int rtpPort = (int?)server["RtpPort"] ?? 9000;
            if (rtpPort <= 0)
            {
                rtpPort = 9000;
            }

            string mediaIp = ((string)server["MediaIp"] ?? string.Empty).Trim();
            string recordDir = ((string)server["RecordDir"] ?? string.Empty).Trim();
            string signature = string.Join("|", httpPort, rtpPort, mediaIp, WebRtcMediaPort);

            return new BuiltInConfig
            {
                HttpPort = httpPort,
                RtpPort = rtpPort,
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
                    logger.Info("内置流媒体：当前使用第三方流媒体，停止内置服务");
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

                _http = new BuiltInHttpServer(Registry, logger, cfg.MediaIp, cfg.RtpPort, WebRtcMediaPort);
                _http.Start(cfg.HttpPort);

                _signature = cfg.Signature;
                logger.Info("内置流媒体已就绪：HTTP/信令 tcp/" + cfg.HttpPort
                            + "，RTP 收流 udp/" + cfg.RtpPort
                            + "，WebRTC 媒体 udp/" + WebRtcMediaPort
                            + "，录像目录 " + (string.IsNullOrEmpty(cfg.RecordDir) ? "默认(应用目录/recordings)" : cfg.RecordDir)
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
}
