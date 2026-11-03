using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Servers;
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
        /// <summary>
        /// <para>实现服务：<c>MediaServer</c>（流媒体服务器配置，7 个接口；REST: POST /v1/MediaServer/*）。</para>
        /// <para>作用：维护「平台接入哪几台流媒体服务器」的清单（支持多台、多种类型 zlm / srs / 自定义），并探测其运行状态；
        /// 配置持久化在服务端 <c>Config/mediaServers.json</c>（首次运行自动生成默认清单）。</para>
        /// <para>为什么要它：平台自身只做 SIP 信令，真正的 PS/RTP 收流与 WebRTC/FLV/HLS 转出由流媒体服务器完成，
        /// 本服务只负责「接入信息的管理与探测」。HttpClient 超时 4 秒；文件读写用 <c>_lock</c> 串行保护。</para>
        /// </summary>
    public class MediaServerImpl : MediaServer.MediaServerBase
    {
        private static ILog logger = LogManager.GetLogger("RpcServer");

        private static readonly object _lock = new object();
        private static readonly HttpClient _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(4)
        };

        /// <summary>
        /// 最近一次探测结果缓存（进程内）。ListMediaServers 只读配置、不发起探测，
        /// 若不缓存，页面刷新后会把所有服务器显示成「离线/未探测」。
        /// static：gRPC 服务是按调用创建的，缓存必须跨请求共享。
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, MediaServerItem> _probeCache
            = new System.Collections.Concurrent.ConcurrentDictionary<string, MediaServerItem>(StringComparer.OrdinalIgnoreCase);

        /// <summary>定时探查默认间隔（秒）；导入旧配置或新增时未填时使用</summary>
        private const int DefaultProbeInterval = 30;

        /// <summary>
        /// 实时点播会话缓存清理入口。探查逻辑是静态方法（后台任务直接调用），
        /// 因此这里在服务实例构造时保存单例引用。
        /// </summary>
        private static ISIPServiceDirector _sipServiceDirector;

        private static string ConfigPath
        {
            get { return Path.Combine(AppContext.BaseDirectory, "Config", "mediaServers.json"); }
        }

        /// <summary>启动时注入单例点播会话管理器（后台探查是静态入口，拿不到 DI）。</summary>
        internal static void SetSipServiceDirector(ISIPServiceDirector director)
        {
            if (director != null)
            {
                _sipServiceDirector = director;
            }
        }

        public MediaServerImpl(ISIPServiceDirector sipServiceDirector)
        {
            _sipServiceDirector = sipServiceDirector;

            // 首次运行（文件不存在）时写入一份默认清单，保证页面开箱有内容
            lock (_lock)
            {
                if (!File.Exists(ConfigPath))
                {
                    SaveStore(new Store
                    {
                        // 默认使用内置流媒体：不依赖第三方也能收流并播放；
                        // 内置流媒体使用独立端口（8038/9010/22807），可与 ZLM 同时运行；
                        // ActiveId 只决定「当前使用」哪一台，不再要求另一台停服。
                        ActiveId = "builtin-local",
                        Servers = new List<ServerConfig>
                        {
                            new ServerConfig
                            {
                                Id = "builtin-local", Name = "内置流媒体（本机）", Type = "builtin",
                                ApiBase = "http://127.0.0.1:8038", Secret = "",
                                MediaIp = "127.0.0.1", RtpPort = 23044, WebRtcPort = 23046,
                                PlayBase = "http://127.0.0.1:8038", App = "rtp", Active = true,
                                Remark = "平台内置：独立端口 HTTP 8038 + RTP 23044 + WebRTC 23046，可与 ZLM 同时运行"
                            },
                            new ServerConfig
                            {
                                Id = "zlm-local", Name = "ZLMediaKit（本机）", Type = "zlm",
                                ApiBase = "http://127.0.0.1:8037", Secret = "035c73f7-bb6b-4889-a715-d9eb2d1925cc",
                                MediaIp = "127.0.0.1", RtpPort = 9000,
                                PlayBase = "http://127.0.0.1:8037", App = "rtp", Active = false,
                                Remark = "第三方：GB28181 收流（UDP PS/RTP）+ WebRTC/FLV/HLS 播放（与内置流媒体端口互斥）"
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

        /// <summary>
        /// <para>接口：<c>MediaServer/ListMediaServers</c> —— 列出全部流媒体服务器（REST: POST /v1/MediaServer/ListMediaServers）</para>
        /// <para>作用：读取已保存的服务器清单（不发起网络探测），并标出「当前使用」的一台。</para>
        /// <para>入参：无（空请求体）。</para>
        /// <para>返回：MediaServerListReply —— servers 清单 + active（当前使用项，无则为空）。</para>
        /// </summary>
        public override Task<MediaServerListReply> ListMediaServers(MediaServerEmpty request, ServerCallContext context)
        {
            string activeId;
            List<ServerConfig> servers;
            lock (_lock)
            {
                var store = LoadStore();
                activeId = store.ActiveId;
                servers = store.Servers.ToList();
            }

            // 进程刚启动（或刚部署）时缓存为空：并发探测一次再返回。
            // 否则页面拿到的全是「未探测」，会被误认为离线。
            if (_probeCache.IsEmpty && servers.Count > 0)
            {
                var tasks = servers.Select(s => Task.Run(() => Probe(s))).ToArray();
                Task.WaitAll(tasks, TimeSpan.FromSeconds(5));
            }

            var intervals = MediaProbeSchedule.GetIntervals();
            var reply = new MediaServerListReply();
            foreach (var s in servers)
            {
                reply.Servers.Add(ToItem(s, intervals));
            }
            reply.Active = reply.Servers.FirstOrDefault(x => x.Id == activeId);
            return Task.FromResult(reply);
        }

        /// <summary>
        /// <para>接口：<c>MediaServer/GetActiveMediaServer</c> —— 取当前使用的流媒体服务器（REST: POST /v1/MediaServer/GetActiveMediaServer）</para>
        /// <para>作用：返回「当前使用」那一台的配置（新建点播时把流发给它）。</para>
        /// <para>入参：无。</para>
        /// <para>返回：MediaServerItem；ActiveId 指向的项不存在时退化为清单第一台，清单为空时返回空对象。</para>
        /// </summary>
        public override Task<MediaServerItem> GetActiveMediaServer(MediaServerEmpty request, ServerCallContext context)
        {
            lock (_lock)
            {
                var store = LoadStore();
                var s = store.Servers.FirstOrDefault(x => x.Id == store.ActiveId)
                        ?? store.Servers.FirstOrDefault();
                return Task.FromResult(s == null ? new MediaServerItem() : ToItem(s, MediaProbeSchedule.GetIntervals()));
            }
        }

        /// <summary>
        /// <para>接口：<c>MediaServer/ListStreams</c> —— 列出当前服务器上的媒体流（REST: POST /v1/MediaServer/ListStreams）</para>
        /// <para>作用：设备的流名由设备自己决定（ZLM 是 SSRC 十六进制），控制台无法预知；
        /// 这里向当前 ZLMediaKit 查一次 getMediaList，页面据此生成可播放地址。</para>
        /// <para>入参：无。</para>
        /// <para>返回：MediaStreamListReply；非 ZLM 类型时 success=false 并说明原因。</para>
        /// </summary>
        public override Task<MediaStreamListReply> ListStreams(MediaServerEmpty request, ServerCallContext context)
        {
            var reply = new MediaStreamListReply();
            ServerConfig cfg;
            lock (_lock)
            {
                var store = LoadStore();
                cfg = store.Servers.FirstOrDefault(x => x.Id == store.ActiveId)
                      ?? store.Servers.FirstOrDefault();
            }
            if (cfg == null)
            {
                reply.Message = "未配置流媒体服务器";
                return Task.FromResult(reply);
            }

            reply.Type = (cfg.Type ?? "custom").ToLowerInvariant();
            if (reply.Type != "zlm" && reply.Type != "builtin")
            {
                reply.Message = "当前流媒体服务器类型为 " + reply.Type + "，暂不支持列出媒体流（仅 ZLMediaKit / 内置流媒体）";
                return Task.FromResult(reply);
            }

            try
            {
                string url = cfg.ApiBase + "/index/api/getMediaList?secret=" + Uri.EscapeDataString(cfg.Secret ?? "");
                var jo = JObject.Parse(_http.GetStringAsync(url).GetAwaiter().GetResult());
                int code = (int?)jo["code"] ?? -1;
                if (code != 0)
                {
                    reply.Message = "ZLMediaKit 返回 code=" + code;
                    return Task.FromResult(reply);
                }

                var arr = jo["data"] as JArray ?? new JArray();
                var dedup = new Dictionary<string, MediaStreamItem>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in arr)
                {
                    // ZLM 的轨道信息在 tracks[] 里：codec_type=0 是视频；同一路流会按 schema 重复多条
                    var video = (t["tracks"] as JArray ?? new JArray())
                        .OfType<JObject>()
                        .FirstOrDefault(x => (int?)x["codec_type"] == 0);

                    var item = new MediaStreamItem
                    {
                        App = (string)t["app"] ?? "",
                        Stream = (string)t["stream"] ?? "",
                        Codec = video == null ? "" : ((string)video["codec_id_name"] ?? ""),
                        Width = video == null ? 0 : ((int?)video["width"] ?? 0),
                        Height = video == null ? 0 : ((int?)video["height"] ?? 0),
                        AliveSeconds = (int?)t["aliveSecond"] ?? 0,
                        CreateStamp = (long?)t["createStamp"] ?? 0
                    };
                    if (string.IsNullOrEmpty(item.Stream)) { continue; }
                    string key = item.App + "/" + item.Stream;
                    // getMediaList 同一路流可能出现多条（不同协议），保留创建时间最新的一条
                    MediaStreamItem old;
                    if (!dedup.TryGetValue(key, out old) || old.CreateStamp < item.CreateStamp)
                    {
                        dedup[key] = item;
                    }
                }

                foreach (var item in dedup.Values.OrderByDescending(x => x.CreateStamp))
                {
                    reply.Streams.Add(item);
                }
                reply.Success = true;
                reply.Message = "OK（" + reply.Streams.Count + " 条）";
            }
            catch (Exception ex)
            {
                logger.Warn("ListStreams: " + ex.Message);
                reply.Message = "查询失败：" + ex.Message;
            }
            return Task.FromResult(reply);
        }

        /// <summary>
        /// <para>接口：<c>MediaServer/ProbeMediaServer</c> —— 探测单台服务器状态（REST: POST /v1/MediaServer/ProbeMediaServer）</para>
        /// <para>作用：按类型调用该服务器的 HTTP API 取运行信息（zlm: /index/api/getMediaList?secret=…；srs: /api/v1/versions；
        /// 其它类型走通用连通性探测），返回在线状态、版本、流数、客户端数与耗时。</para>
        /// <para>入参：id —— 清单里的服务器标识。</para>
        /// <para>返回：MediaServerItem；id 不存在时 online=false、message="服务器不存在"；探测异常时 online=false 且 message 给出原因。</para>
        /// </summary>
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

        /// <summary>
        /// <para>接口：<c>MediaServer/ProbeAllMediaServers</c> —— 探测全部服务器（REST: POST /v1/MediaServer/ProbeAllMediaServers）</para>
        /// <para>作用：并发探测清单里的每一台（探测走网络，刻意放在 _lock 之外），整体最多等 12 秒。</para>
        /// <para>入参：无。</para>
        /// <para>返回：MediaServerListReply；未在 12 秒内完成的项 online=false、message="探测超时"。</para>
        /// </summary>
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
            for (int i = 0; i < tasks.Length; i++)
            {
                var item = tasks[i].Status == TaskStatus.RanToCompletion
                    ? tasks[i].Result
                    // 超时项也要带上 Id/Name，否则「当前使用」匹配不上，页面会显示空
                    : new MediaServerItem
                    {
                        Id = servers[i].Id ?? string.Empty,
                        Name = servers[i].Name ?? string.Empty,
                        Online = false,
                        Message = "探测超时"
                    };
                if (!string.IsNullOrEmpty(item.Id))
                {
                    _probeCache[item.Id] = item.Clone();
                }
                reply.Servers.Add(item);
            }
            reply.Active = reply.Servers.FirstOrDefault(x => x.Id == activeId);
            return Task.FromResult(reply);
        }

        /// <summary>
        /// <para>接口：<c>MediaServer/SaveMediaServer</c> —— 新增或修改一台服务器（REST: POST /v1/MediaServer/SaveMediaServer）</para>
        /// <para>作用：把表单写入清单并持久化到 Config/mediaServers.json；id 为空视为新增（自动生成 ms-xxxxxxxx）。</para>
        /// <para>入参：name / api_base 必填；type（zlm / srs / 其它，缺省 custom）、secret、media_ip、rtp_port、play_base、app、remark 选填。</para>
        /// <para>返回：MediaServerOpReply；校验失败或写盘异常时 success=false 且 message 说明原因；清单为空或没有当前项时，
        /// 新加的第一台自动成为当前使用（已有清单时不会因此误切换）。</para>
        /// </summary>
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
                    // 控制台表单没有 WebRTC 端口字段，0 表示「保持原值」，避免保存时被清掉
                    if (request.WebRtcPort > 0)
                    {
                        cfg.WebRtcPort = request.WebRtcPort;
                    }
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
                    // 配置变了（尤其 API 地址/密钥），旧的探测结果不再可信
                    MediaServerItem stale;
                    _probeCache.TryRemove(cfg.Id, out stale);
                    // 写入/更新定时探查计划（0 = 关闭该服务器的定时探查）
                    MediaProbeSchedule.Upsert(cfg.Id, request.ProbeIntervalSeconds);
                    // 保存后异步补探一次：既让页面立刻有状态，又不用等下一个定时周期
                    string savedId = cfg.Id;
                    _ = Task.Run(() => ProbeById(savedId));
                    return Task.FromResult(new MediaServerOpReply { Success = true, Message = isNew ? "已新增" : "已保存" });
                }
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC SaveMediaServer: " + ex.Message);
                return Task.FromResult(new MediaServerOpReply { Success = false, Message = ex.Message });
            }
        }

        /// <summary>
        /// <para>接口：<c>MediaServer/DeleteMediaServer</c> —— 删除一台服务器（REST: POST /v1/MediaServer/DeleteMediaServer）</para>
        /// <para>作用：从清单中移除并持久化；若删的正是「当前使用」，自动改指向清单第一台（没有则清空 ActiveId）。</para>
        /// <para>入参：id 服务器标识。</para>
        /// <para>返回：MediaServerOpReply；id 不存在时 success=false、message="服务器不存在"。</para>
        /// </summary>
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
                    MediaServerItem removed;
                    _probeCache.TryRemove(cfg.Id, out removed);
                    MediaProbeSchedule.Remove(cfg.Id);
                    return Task.FromResult(new MediaServerOpReply { Success = true, Message = "已删除" });
                }
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC DeleteMediaServer: " + ex.Message);
                return Task.FromResult(new MediaServerOpReply { Success = false, Message = ex.Message });
            }
        }

        /// <summary>
        /// <para>接口：<c>MediaServer/SetActiveMediaServer</c> —— 指定当前使用的服务器（REST: POST /v1/MediaServer/SetActiveMediaServer）</para>
        /// <para>作用：把 ActiveId 切到指定项并持久化，影响后续新建点播所使用的媒体服务器。</para>
        /// <para>入参：id 服务器标识。</para>
        /// <para>返回：MediaServerOpReply；id 不在清单中时 success=false、message="服务器不存在"。</para>
        /// </summary>
        public override Task<MediaServerOpReply> SetActiveMediaServer(MediaServerIdRequest request, ServerCallContext context)
        {
            try
            {
                string previousActiveId;
                lock (_lock)
                {
                    var store = LoadStore();
                    if (store.Servers.All(x => x.Id != request.Id))
                    {
                        return Task.FromResult(new MediaServerOpReply { Success = false, Message = "服务器不存在" });
                    }
                    previousActiveId = store.ActiveId;
                    store.ActiveId = request.Id;
                    SyncActiveFlag(store);
                    SaveStore(store);
                }

                // 切换收流服务器后，旧会话对应的设备推流已经落到别的服务器（或已中断），
                // 继续复用只会让页面一直找不到流；清空复用缓存并让设备重新推流。
                if (!string.Equals(previousActiveId, request.Id, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        _sipServiceDirector?.ClearLiveSessions(true);
                    }
                    catch (Exception ex)
                    {
                        logger.Warn("切换流媒体服务器后清空点播会话失败：" + ex.Message);
                    }
                }

                return Task.FromResult(new MediaServerOpReply { Success = true, Message = "已切换当前流媒体服务器" });
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC SetActiveMediaServer: " + ex.Message);
                return Task.FromResult(new MediaServerOpReply { Success = false, Message = ex.Message });
            }
        }

        // ============================================================ 探测

        /// <summary>供后台定时任务调用：按 id 探测并写缓存/计划表；配置不存在时返回 null</summary>
        internal static MediaServerItem ProbeById(string id)
        {
            ServerConfig cfg;
            lock (_lock)
            {
                cfg = LoadStore()?.Servers?.FirstOrDefault(x => x.Id == id);
            }
            return cfg == null ? null : ProbeCore(cfg);
        }

        /// <summary>供后台定时任务调用：清单里全部服务器 id</summary>
        internal static List<string> GetServerIds()
        {
            lock (_lock)
            {
                var store = LoadStore();
                if (store?.Servers == null)
                {
                    return new List<string>();
                }
                return store.Servers.Select(x => x.Id).Where(x => !string.IsNullOrEmpty(x)).ToList();
            }
        }

        private MediaServerItem Probe(ServerConfig s) => ProbeCore(s);

        /// <summary>探测实现（静态，供实例方法与后台任务复用；ServerConfig 为私有类型，故本方法保持 private）</summary>
        private static MediaServerItem ProbeCore(ServerConfig s)
        {
            var item = ToItem(s, MediaProbeSchedule.GetIntervals());
            // ToItem 会合并上一次的探测结果，探测前先清零，避免旧值混进新结果
            item.Online = false;
            item.Version = string.Empty;
            item.Streams = 0;
            item.Clients = 0;
            item.Message = string.Empty;
            var sw = Stopwatch.StartNew();
            try
            {
                switch ((s.Type ?? "custom").ToLowerInvariant())
                {
                    case "zlm":
                        ProbeZlm(s, item);
                        break;
                    case "builtin":
                        // 内置流媒体与 ZLM 的 getMediaList 返回同形结构
                        ProbeZlm(s, item);
                        if (item.Online)
                        {
                            item.Message = "在线（内置流媒体）";
                        }
                        break;
                    case "srs":
                        ProbeSrs(s, item);
                        break;
                    case "m7s":
                        ProbeM7s(s, item);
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
            // 当前使用的服务器从离线恢复：设备侧的旧推流在建连中断时已经停了，
            // 清空复用缓存，让下一次点播重新发 INVITE，避免复用死会话导致黑屏。
            bool recovered = false;
            if (!string.IsNullOrEmpty(item.Id))
            {
                MediaServerItem previous;
                recovered = _probeCache.TryGetValue(item.Id, out previous)
                            && previous != null
                            && !previous.Online
                            && item.Online
                            && IsActiveServer(item.Id);
            }
            // 记住本次结果：ListMediaServers 下次直接带出，页面刷新不会退回「未探测」
            if (!string.IsNullOrEmpty(item.Id))
            {
                _probeCache[item.Id] = item.Clone();
                // 记录到定时探查计划表（手动探测也会顺延下一次定时探测的时间）
                try
                {
                    MediaProbeSchedule.MarkRun(item.Id, item.Online, item.Message);
                }
                catch (Exception ex)
                {
                    logger.Warn("写探查计划表失败：" + ex.Message);
                }
            }
            if (recovered)
            {
                try
                {
                    logger.Info("流媒体服务器已恢复在线，清空实时点播复用缓存: " + item.Id);
                    _sipServiceDirector?.ClearLiveSessions(true);
                }
                catch (Exception ex)
                {
                    logger.Warn("流媒体服务器恢复后清空点播会话失败：" + ex.Message);
                }
            }
            return item;
        }

        /// <summary>判断某台服务器是否是当前使用项</summary>
        private static bool IsActiveServer(string id)
        {
            try
            {
                lock (_lock)
                {
                    return string.Equals(LoadStore()?.ActiveId, id, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>ZLMediaKit：/index/api/getMediaList 需要 secret</summary>
        private static void ProbeZlm(ServerConfig s, MediaServerItem item)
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

            // 内置流媒体与 ZLM 共用 8037，且 getMediaList 返回同形结构，只看这一个接口
            // 会把停在 8037 上的另一方误判为在线。这里再用 getServerConfig 的
            // general.mediaServerId 确认端口上实际运行的是哪一个。
            string mediaServerId = GetMediaServerId(s);
            if (string.Equals(s.Type, "zlm", StringComparison.OrdinalIgnoreCase)
                && string.Equals(mediaServerId, "builtin", StringComparison.OrdinalIgnoreCase))
            {
                item.Online = false;
                item.Message = "端口被内置流媒体占用，未检测到 ZLMediaKit";
                return;
            }
            if (string.Equals(s.Type, "builtin", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(mediaServerId)
                && !string.Equals(mediaServerId, "builtin", StringComparison.OrdinalIgnoreCase))
            {
                item.Online = false;
                item.Message = "端口被 ZLMediaKit 占用，未检测到内置流媒体";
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

        /// <summary>
        /// 读取 getServerConfig 里的 general.mediaServerId，用于区分 ZLM 与内置流媒体
        /// （两者端口重叠、接口同形）。读取失败返回 null，不影响原有在线判断。
        /// </summary>
        private static string GetMediaServerId(ServerConfig s)
        {
            try
            {
                string url = s.ApiBase + "/index/api/getServerConfig?secret=" + Uri.EscapeDataString(s.Secret ?? "");
                var jo = JObject.Parse(_http.GetStringAsync(url).GetAwaiter().GetResult());
                if (((int?)jo["code"] ?? -1) != 0)
                {
                    return null;
                }
                var data = jo["data"] as JArray;
                var cfg = data?.FirstOrDefault() as JObject;
                return (string)cfg?["general.mediaServerId"];
            }
            catch
            {
                // 部分 ZLM 会限制 getServerConfig 的来源 IP，取不到时保持原有判断
                return null;
            }
        }

        /// <summary>SRS：/api/v1/versions + /api/v1/summaries，均无需鉴权</summary>
        private static void ProbeSrs(ServerConfig s, MediaServerItem item)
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

        /// <summary>M7S (Monibuca)：/api/summary + /api/stream/list（V5 兼容信封），失败退到 /v6/... 与根路径</summary>
        private static void ProbeM7s(ServerConfig s, MediaServerItem item)
        {
            string version = string.Empty;
            bool ok = false;

            try
            {
                var jo = JObject.Parse(_http.GetStringAsync(s.ApiBase + "/api/summary").GetAwaiter().GetResult());
                var dataObj = (jo["data"] as JObject) ?? jo;
                version = (string)dataObj["version"] ?? string.Empty;
                ok = true;
            }
            catch (Exception ex)
            {
                logger.Warn("ProbeM7s /api/summary 失败: " + ex.Message);
            }

            if (!ok)
            {
                try
                {
                    var jo2 = JObject.Parse(_http.GetStringAsync(s.ApiBase + "/v6/api/system/info").GetAwaiter().GetResult());
                    var d2 = (jo2["data"] as JObject) ?? jo2;
                    version = (string)d2["version"] ?? string.Empty;
                    ok = true;
                }
                catch (Exception ex)
                {
                    logger.Warn("ProbeM7s /v6/api/system/info 失败: " + ex.Message);
                }
            }

            // 版本：/api/summary 通常不含版本号，再从 /v6/api/system/info 补一次
            if (string.IsNullOrEmpty(version))
            {
                try
                {
                    var jv = JObject.Parse(_http.GetStringAsync(s.ApiBase + "/v6/api/system/info").GetAwaiter().GetResult());
                    var dv = (jv["data"] as JObject) ?? jv;
                    version = (string)dv["version"] ?? string.Empty;
                }
                catch (Exception ex)
                {
                    logger.Warn("ProbeM7s 版本获取失败: " + ex.Message);
                }
            }

            if (ok)
            {
                item.Version = version;
                item.Message = "在线（M7S/Monibuca）";
            }
            else
            {
                // 兜底：只要 HTTP 能连通就算在线（裁剪镜像可能没有上述接口）
                var resp = _http.GetAsync(s.ApiBase).GetAwaiter().GetResult();
                item.Message = "在线（M7S/Monibuca，HTTP " + (int)resp.StatusCode + "）";
            }
            item.Online = true;

            // 流数：优先 V6 REST，其次 V5 兼容接口（后者需管理鉴权，403 时忽略）
            foreach (var path in new[] { "/v6/api/streams", "/api/stream/list" })
            {
                try
                {
                    var jl = JObject.Parse(_http.GetStringAsync(s.ApiBase + path).GetAwaiter().GetResult());
                    var codeToken = jl["code"];
                    if (codeToken != null && codeToken.Type == JTokenType.Integer && (int)codeToken != 0)
                    {
                        continue;
                    }
                    var d = jl["data"] ?? jl;
                    var arr = d as JArray;
                    if (arr != null) { item.Streams = arr.Count; break; }
                    var obj = d as JObject;
                    if (obj == null) { continue; }
                    var inner = obj["list"] as JArray;
                    if (inner != null) { item.Streams = inner.Count; break; }
                    var totalToken = obj["total"];
                    if (totalToken != null && totalToken.Type == JTokenType.Integer)
                    {
                        item.Streams = (int)totalToken;
                        break;
                    }
                }
                catch (Exception ex)
                {
                    logger.Warn("ProbeM7s " + path + " 失败: " + ex.Message);
                }
            }
        }

        /// <summary>其它类型：能连通即可</summary>
        private static void ProbeGeneric(ServerConfig s, MediaServerItem item)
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
            /// <summary>内置流媒体 WebRTC 对外通告端口（本地绑定 = 端口-1）；第三方忽略</summary>
            public int WebRtcPort { get; set; }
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

        /// <summary>配置项 → 返回对象，并合并最近一次探测结果（从未探测过则保持「未探测」）</summary>
        private static MediaServerItem ToItem(ServerConfig s, Dictionary<string, int> intervals = null)
        {
            var item = new MediaServerItem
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
                Remark = s.Remark ?? string.Empty,
                WebRtcPort = s.WebRtcPort
            };

            int interval;
            item.ProbeIntervalSeconds =
                (intervals != null && !string.IsNullOrEmpty(item.Id) && intervals.TryGetValue(item.Id, out interval))
                    ? interval
                    : DefaultProbeInterval;
            item.ProbeScheduleEnabled = item.ProbeIntervalSeconds > 0;

            MediaServerItem cached;
            if (!string.IsNullOrEmpty(item.Id) && _probeCache.TryGetValue(item.Id, out cached))
            {
                item.Online = cached.Online;
                item.Version = cached.Version;
                item.Streams = cached.Streams;
                item.Clients = cached.Clients;
                item.LatencyMs = cached.LatencyMs;
                item.Message = cached.Message;
            }
            return item;
        }
    }
}
