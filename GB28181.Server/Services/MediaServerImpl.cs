using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using Grpc.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GB28181.Service.Protos.MediaServer
{
    /// <summary>
    /// 流媒体服务器配置服务。
    ///
    /// 背景：本平台只负责 SIP 信令，设备把 PS/RTP 流发到「流媒体服务器」，
    /// 再由它转出 WebRTC / FLV / HLS 供浏览器播放。不同项目的流媒体服务器
    /// 可能不同（ZLMediaKit、SRS……），因此这里把接入信息做成可维护的清单：
    ///   - 支持多台、多种类型（zlm / srs / custom）
    ///   - 可指定「当前使用」的一台
    ///   - 可探测运行状态（在线、版本、流数、客户端数、耗时）
    /// 配置持久化在 Config/mediaServers.json。
    /// </summary>
    public class MediaServerImpl : MediaServer.MediaServerBase
    {
        private static ILog logger = LogManager.GetLogger("RpcServer");

        private static readonly object _lock = new object();
        private static readonly HttpClient _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(4)
        };

        private static string ConfigPath
        {
            get { return Path.Combine(AppContext.BaseDirectory, "Config", "mediaServers.json"); }
        }

        public MediaServerImpl()
        {
            // 首次运行（文件不存在）时写入一份默认清单，保证页面开箱有内容
            lock (_lock)
            {
                if (!File.Exists(ConfigPath))
                {
                    SaveStore(new Store
                    {
                        ActiveId = "zlm-local",
                        Servers = new List<ServerConfig>
                        {
                            new ServerConfig
                            {
                                Id = "zlm-local", Name = "ZLMediaKit（本机）", Type = "zlm",
                                ApiBase = "http://127.0.0.1", Secret = "035c73f7-bb6b-4889-a715-d9eb2d1925cc",
                                MediaIp = "127.0.0.1", RtpPort = 9000,
                                PlayBase = "http://127.0.0.1", App = "rtp", Active = true,
                                Remark = "GB28181 收流（UDP PS/RTP）+ WebRTC/FLV/HLS 播放"
                            },
                            new ServerConfig
                            {
                                Id = "srs-local", Name = "SRS（本机）", Type = "srs",
                                ApiBase = "http://127.0.0.1:11985", Secret = "",
                                MediaIp = "127.0.0.1", RtpPort = 0,
                                PlayBase = "http://127.0.0.1:18080", App = "live", Active = false,
                                Remark = "SRS 6：FLV/HLS/WebRTC 播放与分发（GB28181 收流需 SRS 自身作为 SIP 服务器）"
                            }
                        }
                    });
                }
            }
        }

        // ============================================================ 接口实现

        public override Task<MediaServerListReply> ListMediaServers(MediaServerEmpty request, ServerCallContext context)
        {
            lock (_lock)
            {
                var store = LoadStore();
                var reply = new MediaServerListReply();
                foreach (var s in store.Servers)
                {
                    reply.Servers.Add(ToItem(s));
                }
                reply.Active = reply.Servers.FirstOrDefault(x => x.Id == store.ActiveId);
                return Task.FromResult(reply);
            }
        }

        public override Task<MediaServerItem> GetActiveMediaServer(MediaServerEmpty request, ServerCallContext context)
        {
            lock (_lock)
            {
                var store = LoadStore();
                var s = store.Servers.FirstOrDefault(x => x.Id == store.ActiveId)
                        ?? store.Servers.FirstOrDefault();
                return Task.FromResult(s == null ? new MediaServerItem() : ToItem(s));
            }
        }

        public override Task<MediaServerItem> ProbeMediaServer(MediaServerIdRequest request, ServerCallContext context)
        {
            ServerConfig cfg;
            lock (_lock)
            {
                cfg = LoadStore().Servers.FirstOrDefault(x => x.Id == request.Id);
            }
            if (cfg == null)
            {
                return Task.FromResult(new MediaServerItem { Id = request.Id, Online = false, Message = "服务器不存在" });
            }
            return Task.FromResult(Probe(cfg));
        }

        public override Task<MediaServerListReply> ProbeAllMediaServers(MediaServerEmpty request, ServerCallContext context)
        {
            var reply = new MediaServerListReply();
            string activeId;
            List<ServerConfig> servers;
            lock (_lock)
            {
                var store = LoadStore();
                activeId = store.ActiveId;
                servers = store.Servers.ToList();
            }

            // 探测会走网络，放在锁外并发执行
            var tasks = servers.Select(s => Task.Run(() => Probe(s))).ToArray();
            Task.WaitAll(tasks, TimeSpan.FromSeconds(12));
            foreach (var t in tasks)
            {
                var item = t.Status == TaskStatus.RanToCompletion
                    ? t.Result
                    : new MediaServerItem { Online = false, Message = "探测超时" };
                reply.Servers.Add(item);
            }
            reply.Active = reply.Servers.FirstOrDefault(x => x.Id == activeId);
            return Task.FromResult(reply);
        }

        public override Task<MediaServerOpReply> SaveMediaServer(MediaServerItem request, ServerCallContext context)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(request.Name))
                {
                    return Task.FromResult(new MediaServerOpReply { Success = false, Message = "请填写名称" });
                }
                if (string.IsNullOrWhiteSpace(request.ApiBase))
                {
                    return Task.FromResult(new MediaServerOpReply { Success = false, Message = "请填写 API 地址" });
                }

                lock (_lock)
                {
                    var store = LoadStore();
                    var cfg = string.IsNullOrWhiteSpace(request.Id)
                        ? null
                        : store.Servers.FirstOrDefault(x => x.Id == request.Id);

                    bool isNew = cfg == null;
                    if (isNew)
                    {
                        cfg = new ServerConfig { Id = "ms-" + Guid.NewGuid().ToString("N").Substring(0, 8) };
                        store.Servers.Add(cfg);
                    }

                    cfg.Name = request.Name.Trim();
                    cfg.Type = string.IsNullOrWhiteSpace(request.Type) ? "custom" : request.Type.Trim().ToLowerInvariant();
                    cfg.ApiBase = request.ApiBase.Trim().TrimEnd('/');
                    cfg.Secret = (request.Secret ?? string.Empty).Trim();
                    cfg.MediaIp = (request.MediaIp ?? string.Empty).Trim();
                    cfg.RtpPort = request.RtpPort;
                    cfg.PlayBase = (request.PlayBase ?? string.Empty).Trim().TrimEnd('/');
                    cfg.App = (request.App ?? string.Empty).Trim();
                    cfg.Remark = (request.Remark ?? string.Empty).Trim();

                    // 第一台自动成为当前使用；不在这里改 active（避免误切换）
                    if (store.Servers.Count == 1 || string.IsNullOrEmpty(store.ActiveId))
                    {
                        store.ActiveId = cfg.Id;
                    }

                    SyncActiveFlag(store);
                    SaveStore(store);
                    return Task.FromResult(new MediaServerOpReply { Success = true, Message = isNew ? "已新增" : "已保存" });
                }
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC SaveMediaServer: " + ex.Message);
                return Task.FromResult(new MediaServerOpReply { Success = false, Message = ex.Message });
            }
        }

        public override Task<MediaServerOpReply> DeleteMediaServer(MediaServerIdRequest request, ServerCallContext context)
        {
            try
            {
                lock (_lock)
                {
                    var store = LoadStore();
                    var cfg = store.Servers.FirstOrDefault(x => x.Id == request.Id);
                    if (cfg == null)
                    {
                        return Task.FromResult(new MediaServerOpReply { Success = false, Message = "服务器不存在" });
                    }
                    store.Servers.Remove(cfg);
                    if (store.ActiveId == cfg.Id)
                    {
                        store.ActiveId = store.Servers.Count > 0 ? store.Servers[0].Id : string.Empty;
                    }
                    SyncActiveFlag(store);
                    SaveStore(store);
                    return Task.FromResult(new MediaServerOpReply { Success = true, Message = "已删除" });
                }
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC DeleteMediaServer: " + ex.Message);
                return Task.FromResult(new MediaServerOpReply { Success = false, Message = ex.Message });
            }
        }

        public override Task<MediaServerOpReply> SetActiveMediaServer(MediaServerIdRequest request, ServerCallContext context)
        {
            try
            {
                lock (_lock)
                {
                    var store = LoadStore();
                    if (store.Servers.All(x => x.Id != request.Id))
                    {
                        return Task.FromResult(new MediaServerOpReply { Success = false, Message = "服务器不存在" });
                    }
                    store.ActiveId = request.Id;
                    SyncActiveFlag(store);
                    SaveStore(store);
                    return Task.FromResult(new MediaServerOpReply { Success = true, Message = "已切换当前流媒体服务器" });
                }
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC SetActiveMediaServer: " + ex.Message);
                return Task.FromResult(new MediaServerOpReply { Success = false, Message = ex.Message });
            }
        }

        // ============================================================ 探测

        private MediaServerItem Probe(ServerConfig s)
        {
            var item = ToItem(s);
            var sw = Stopwatch.StartNew();
            try
            {
                switch ((s.Type ?? "custom").ToLowerInvariant())
                {
                    case "zlm":
                        ProbeZlm(s, item);
                        break;
                    case "srs":
                        ProbeSrs(s, item);
                        break;
                    default:
                        ProbeGeneric(s, item);
                        break;
                }
            }
            catch (Exception ex)
            {
                item.Online = false;
                item.Message = "探测失败：" + ex.Message;
            }
            sw.Stop();
            item.LatencyMs = (int)sw.ElapsedMilliseconds;
            return item;
        }

        /// <summary>ZLMediaKit：/index/api/getMediaList 需要 secret</summary>
        private void ProbeZlm(ServerConfig s, MediaServerItem item)
        {
            string url = s.ApiBase + "/index/api/getMediaList?secret=" + Uri.EscapeDataString(s.Secret ?? "");
            string body = _http.GetStringAsync(url).GetAwaiter().GetResult();
            var jo = JObject.Parse(body);
            int code = (int?)jo["code"] ?? -1;
            if (code != 0)
            {
                item.Online = false;
                item.Message = (string)jo["msg"] ?? ("ZLMediaKit 返回 code=" + code + "（请检查 API 密钥）");
                return;
            }

            var data = jo["data"] as JArray;
            item.Online = true;
            item.Streams = data == null ? 0 : data.Count;
            int readers = 0;
            if (data != null)
            {
                foreach (var m in data)
                {
                    readers += (int?)m["totalReaderCount"] ?? (int?)m["readerCount"] ?? 0;
                }
            }
            item.Clients = readers;
            item.Message = "在线（ZLMediaKit）";
        }

        /// <summary>SRS：/api/v1/versions + /api/v1/summaries，均无需鉴权</summary>
        private void ProbeSrs(ServerConfig s, MediaServerItem item)
        {
            string body = _http.GetStringAsync(s.ApiBase + "/api/v1/versions").GetAwaiter().GetResult();
            var jo = JObject.Parse(body);
            if (((int?)jo["code"] ?? -1) != 0)
            {
                item.Online = false;
                item.Message = (string)jo["msg"] ?? "SRS 未返回版本信息";
                return;
            }
            item.Version = (string)(jo["data"]?["version"]) ?? "";
            item.Online = true;

            try
            {
                string sum = _http.GetStringAsync(s.ApiBase + "/api/v1/summaries").GetAwaiter().GetResult();
                var js = JObject.Parse(sum);
                if (((int?)js["code"] ?? -1) == 0)
                {
                    item.Streams = (int?)js["data"]?["streams"] ?? 0;
                    item.Clients = (int?)js["data"]?["clients"] ?? 0;
                }
            }
            catch (Exception ex)
            {
                logger.Warn("ProbeSrs summaries 失败: " + ex.Message);
            }
            item.Message = "在线（SRS）";
        }

        /// <summary>其它类型：能连通即可</summary>
        private void ProbeGeneric(ServerConfig s, MediaServerItem item)
        {
            var resp = _http.GetAsync(s.ApiBase).GetAwaiter().GetResult();
            item.Online = true;
            item.Message = "在线（HTTP " + (int)resp.StatusCode + "）";
        }

        // ============================================================ 存储

        private class ServerConfig
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public string Type { get; set; }
            public string ApiBase { get; set; }
            public string Secret { get; set; }
            public string MediaIp { get; set; }
            public int RtpPort { get; set; }
            public string PlayBase { get; set; }
            public string App { get; set; }
            public bool Active { get; set; }
            public string Remark { get; set; }
        }

        private class Store
        {
            public string ActiveId { get; set; }
            public List<ServerConfig> Servers { get; set; }
        }

        /// <summary>调用方必须已持有 _lock</summary>
        private static Store LoadStore()
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    var store = JsonConvert.DeserializeObject<Store>(File.ReadAllText(ConfigPath));
                    if (store != null)
                    {
                        store.Servers = store.Servers ?? new List<ServerConfig>();
                        return store;
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Warn("读取 mediaServers.json 失败，使用空清单: " + ex.Message);
            }
            return new Store { ActiveId = string.Empty, Servers = new List<ServerConfig>() };
        }

        private static void SaveStore(Store store)
        {
            var dir = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllText(ConfigPath, JsonConvert.SerializeObject(store, Formatting.Indented));
        }

        private static void SyncActiveFlag(Store store)
        {
            foreach (var s in store.Servers)
            {
                s.Active = s.Id == store.ActiveId;
            }
        }

        private static MediaServerItem ToItem(ServerConfig s)
        {
            return new MediaServerItem
            {
                Id = s.Id ?? string.Empty,
                Name = s.Name ?? string.Empty,
                Type = s.Type ?? string.Empty,
                ApiBase = s.ApiBase ?? string.Empty,
                Secret = s.Secret ?? string.Empty,
                MediaIp = s.MediaIp ?? string.Empty,
                RtpPort = s.RtpPort,
                PlayBase = s.PlayBase ?? string.Empty,
                App = s.App ?? string.Empty,
                Active = s.Active,
                Remark = s.Remark ?? string.Empty
            };
        }
    }
}
