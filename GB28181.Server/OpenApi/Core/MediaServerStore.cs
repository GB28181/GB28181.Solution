using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Server.Data;
using GB28181.Server.Services;
using GB28181.Servers;
using GB28181.Service.Protos.MediaServer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GB28181.Server.OpenApi.Core
{
    /// <summary>
    /// 流媒体服务器配置 + 状态探测的唯一共享实现（gRPC 与 RESTful 两个入口共同调用）。
    ///
    /// 背景：本平台只负责 SIP 信令，设备把 PS/RTP 流发到「流媒体服务器」，
    /// 再由它转出 WebRTC / FLV / HLS 供浏览器播放。不同项目的流媒体服务器
    /// 可能不同（ZLMediaKit、SRS、M7S、内部流媒体……），因此这里把接入信息做成可维护的清单：
    ///   - 支持多台、多种类型（zlm / srs / m7s / builtin / custom）
    ///   - 可指定「当前使用」的一台
    ///   - 可探测运行状态（在线、版本、流数、客户端数、耗时）
    /// 配置持久化在服务端数据库（state 挂载卷，键 media_servers）；Config/mediaServers.json 只是镜像，
    /// 供内置流媒体（BuiltInMedia 独立读取文件）与人工查看使用。探测结果缓存在进程内，避免页面刷新后全部显示「未探测」。
    ///
    /// 静态类：后台定时任务 MediaProbeScheduler 直接调用，拿不到 DI 实例。
    /// </summary>
    public static class MediaServerStore
    {
        private static readonly ILog logger = LogManager.GetLogger("RpcServer");

        private static readonly object _lock = new object();

        /// <summary>探测用 HttpClient（超时 4 秒）</summary>
        private static readonly HttpClient _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(4)
        };

        /// <summary>
        /// 最近一次探测结果缓存（进程内）。ListAsync 只读配置、不发起探测，
        /// 若不缓存，页面刷新后会把所有服务器显示成「离线/未探测」。
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, MediaServerDto> _probeCache
            = new System.Collections.Concurrent.ConcurrentDictionary<string, MediaServerDto>(StringComparer.OrdinalIgnoreCase);

        /// <summary>定时探查默认间隔（秒）；导入旧配置或新增时未填时使用</summary>
        private const int DefaultProbeInterval = 30;

        /// <summary>整批探测时单台服务器的最长等待时间（毫秒）</summary>
        private const int ProbeTimeoutMs = 12000;

        /// <summary>
        /// 实时点播会话缓存清理入口。探查逻辑是静态方法（后台任务直接调用），
        /// 因此这里在启动时保存单例引用。
        /// </summary>
        private static ISIPServiceDirector _sipServiceDirector;

        private static string ConfigPath
        {
            get { return Path.Combine(AppContext.BaseDirectory, "Config", "mediaServers.json"); }
        }

        /// <summary>数据库里的配置键（权威数据；json 仅作为兼容与人工查看的镜像）</summary>
        private const string DbConfigKey = "media_servers";

        /// <summary>启动时注入单例点播会话管理器（后台探查是静态入口，拿不到 DI）。</summary>
        public static void SetSipServiceDirector(ISIPServiceDirector director)
        {
            if (director != null)
            {
                _sipServiceDirector = director;
            }
        }

        // ============================================================ 对外方法

        /// <summary>列出全部服务器（不发起网络探测），并标出「当前使用」的一台。</summary>
        public static async Task<MediaServerListResult> ListAsync()
        {
            string activeId;
            List<ServerConfig> servers;
            lock (_lock)
            {
                var store = LoadStore();
                activeId = store.ActiveId;
                servers = store.Servers.ToList();
            }

            // 进程刚启动（或刚部署）时缓存为空：并发探测一次再返回（最多等 5 秒）。
            // 否则页面拿到的全是「未探测」，会被误认为离线。
            if (_probeCache.IsEmpty && servers.Count > 0)
            {
                var probeAll = Task.WhenAll(servers.Select(s => ProbeCoreAsync(s)));
                var completed = await Task.WhenAny(probeAll, Task.Delay(TimeSpan.FromSeconds(5)));
                if (completed == probeAll)
                {
                    try
                    {
                        await probeAll;
                    }
                    catch (Exception ex)
                    {
                        logger.Warn("首次并发探测失败：" + ex.Message);
                    }
                }
            }

            var intervals = MediaProbeSchedule.GetIntervals();
            var result = new MediaServerListResult { Servers = new List<MediaServerDto>() };
            foreach (var s in servers)
            {
                result.Servers.Add(ToDto(s, intervals));
            }
            result.Active = result.Servers.FirstOrDefault(x => x.Id == activeId);
            return result;
        }

        /// <summary>取当前使用的服务器；ActiveId 指向的项不存在时退化为清单第一台，清单为空返回 null。</summary>
        public static Task<MediaServerDto> GetActiveAsync()
        {
            lock (_lock)
            {
                var store = LoadStore();
                var s = store.Servers.FirstOrDefault(x => x.Id == store.ActiveId)
                        ?? store.Servers.FirstOrDefault();
                return Task.FromResult(s == null ? null : ToDto(s, MediaProbeSchedule.GetIntervals()));
            }
        }

        /// <summary>探测单台服务器；id 不存在时返回 online=false、message="服务器不存在"。</summary>
        public static async Task<MediaServerDto> ProbeAsync(string id)
        {
            ServerConfig cfg;
            lock (_lock)
            {
                cfg = LoadStore().Servers.FirstOrDefault(x => x.Id == id);
            }
            if (cfg == null)
            {
                return new MediaServerDto { Id = id, Online = false, Message = "服务器不存在" };
            }
            return await ProbeCoreAsync(cfg);
        }

        /// <summary>并发探测全部服务器，单台最长等 12 秒，超时项标记为「探测超时」。</summary>
        public static async Task<MediaServerListResult> ProbeAllAsync()
        {
            string activeId;
            List<ServerConfig> servers;
            lock (_lock)
            {
                var store = LoadStore();
                activeId = store.ActiveId;
                servers = store.Servers.ToList();
            }

            // 探测会走网络，放在锁外并发执行
            var items = await Task.WhenAll(servers.Select(s => ProbeWithTimeoutAsync(s)));

            var result = new MediaServerListResult { Servers = new List<MediaServerDto>() };
            foreach (var item in items)
            {
                if (!string.IsNullOrEmpty(item.Id))
                {
                    _probeCache[item.Id] = Clone(item);
                }
                result.Servers.Add(item);
            }
            result.Active = result.Servers.FirstOrDefault(x => x.Id == activeId);
            return result;
        }

        /// <summary>新增或修改一台服务器（id 为空视为新增，自动生成 ms-xxxxxxxx）。</summary>
        public static Task<(bool ok, string message)> SaveAsync(MediaServerDto request)
        {
            try
            {
                if (request == null)
                {
                    return Task.FromResult((false, "请求参数为空"));
                }
                if (string.IsNullOrWhiteSpace(request.Name))
                {
                    return Task.FromResult((false, "请填写名称"));
                }
                if (string.IsNullOrWhiteSpace(request.ApiBase))
                {
                    return Task.FromResult((false, "请填写 API 地址"));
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
                    if (isNew || !string.IsNullOrWhiteSpace(request.Secret))
                    {
                        cfg.Secret = (request.Secret ?? string.Empty).Trim();
                    }
                    cfg.MediaIp = (request.MediaIp ?? string.Empty).Trim();
                    if (request.ExternalMediaIp != null)
                    {
                        cfg.ExternalMediaIp = request.ExternalMediaIp.Trim();
                    }
                    cfg.RtpPort = request.RtpPort;
                    // 控制台表单没有 WebRTC 端口字段，0 表示「保持原值」，避免保存时被清掉
                    if (request.WebRtcPort > 0)
                    {
                        cfg.WebRtcPort = request.WebRtcPort;
                    }
                    if (request.WebRtcPortHigh > 0)
                    {
                        cfg.WebRtcPortHigh = request.WebRtcPortHigh;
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
                    MediaServerDto stale;
                    _probeCache.TryRemove(cfg.Id, out stale);
                    // 写入/更新定时探查计划（0 = 关闭该服务器的定时探查）
                    MediaProbeSchedule.Upsert(cfg.Id, request.ProbeIntervalSeconds);
                    // 保存后异步补探一次：既让页面立刻有状态，又不用等下一个定时周期（有意不等待）
                    string savedId = cfg.Id;
                    _ = Task.Run(() => ProbeByIdAsync(savedId));
                    return Task.FromResult((true, isNew ? "已新增" : "已保存"));
                }
            }
            catch (Exception ex)
            {
                logger.Error("Exception SaveMediaServer: " + ex.Message);
                return Task.FromResult((false, ex.Message));
            }
        }

        /// <summary>删除一台服务器；若删除的正是「当前使用」，自动改指向清单第一台。</summary>
        public static Task<(bool ok, string message)> DeleteAsync(string id)
        {
            try
            {
                lock (_lock)
                {
                    var store = LoadStore();
                    var cfg = store.Servers.FirstOrDefault(x => x.Id == id);
                    if (cfg == null)
                    {
                        return Task.FromResult((false, "服务器不存在"));
                    }
                    store.Servers.Remove(cfg);
                    if (store.ActiveId == cfg.Id)
                    {
                        store.ActiveId = store.Servers.Count > 0 ? store.Servers[0].Id : string.Empty;
                    }
                    SyncActiveFlag(store);
                    SaveStore(store);
                    MediaServerDto removed;
                    _probeCache.TryRemove(cfg.Id, out removed);
                    MediaProbeSchedule.Remove(cfg.Id);
                    return Task.FromResult((true, "已删除"));
                }
            }
            catch (Exception ex)
            {
                logger.Error("Exception DeleteMediaServer: " + ex.Message);
                return Task.FromResult((false, ex.Message));
            }
        }

        /// <summary>指定当前使用的服务器（影响后续新建点播所使用的媒体服务器）。</summary>
        public static Task<(bool ok, string message)> SetActiveAsync(string id)
        {
            try
            {
                string previousActiveId;
                lock (_lock)
                {
                    var store = LoadStore();
                    if (store.Servers.All(x => x.Id != id))
                    {
                        return Task.FromResult((false, "服务器不存在"));
                    }
                    previousActiveId = store.ActiveId;
                    store.ActiveId = id;
                    SyncActiveFlag(store);
                    SaveStore(store);
                }

                // 切换收流服务器后，旧会话对应的设备推流已经落到别的服务器（或已中断），
                // 继续复用只会让页面一直找不到流；清空复用缓存并让设备重新推流。
                if (!string.Equals(previousActiveId, id, StringComparison.OrdinalIgnoreCase))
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

                return Task.FromResult((true, "已切换当前流媒体服务器"));
            }
            catch (Exception ex)
            {
                logger.Error("Exception SetActiveMediaServer: " + ex.Message);
                return Task.FromResult((false, ex.Message));
            }
        }

        /// <summary>列出当前服务器上的媒体流（仅 ZLMediaKit / 内置流媒体支持）。</summary>
        public static async Task<MediaStreamListResult> ListStreamsAsync()
        {
            var result = new MediaStreamListResult { Streams = new List<MediaStreamDto>() };
            var sw = Stopwatch.StartNew();
            ServerConfig cfg;
            lock (_lock)
            {
                var store = LoadStore();
                cfg = store.Servers.FirstOrDefault(x => x.Id == store.ActiveId)
                      ?? store.Servers.FirstOrDefault();
            }
            if (cfg == null)
            {
                result.Message = "未配置流媒体服务器";
                sw.Stop();
                MediaResponseLog.Record("", "", "", "获取流列表", "", false, (int)sw.ElapsedMilliseconds, result.Message);
                return result;
            }

            result.Type = (cfg.Type ?? "custom").ToLowerInvariant();
            if (result.Type != "zlm" && result.Type != "builtin")
            {
                result.Message = "当前流媒体服务器类型为 " + result.Type + "，暂不支持列出媒体流（仅 ZLMediaKit / 内置流媒体）";
                sw.Stop();
                MediaResponseLog.Record(cfg.Id, cfg.Name, result.Type, "获取流列表", cfg.ApiBase, false,
                    (int)sw.ElapsedMilliseconds, result.Message);
                return result;
            }

            try
            {
                string url = cfg.ApiBase + "/index/api/getMediaList?secret=" + Uri.EscapeDataString(cfg.Secret ?? "");
                var jo = JObject.Parse(await _http.GetStringAsync(url));
                int code = (int?)jo["code"] ?? -1;
                if (code != 0)
                {
                    result.Message = "ZLMediaKit 返回 code=" + code;
                    sw.Stop();
                    MediaResponseLog.Record(cfg.Id, cfg.Name, result.Type, "获取流列表", cfg.ApiBase, false,
                        (int)sw.ElapsedMilliseconds, result.Message);
                    return result;
                }

                var arr = jo["data"] as JArray ?? new JArray();
                var dedup = new Dictionary<string, MediaStreamDto>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in arr)
                {
                    // ZLM 的轨道信息在 tracks[] 里：codec_type=0 是视频；同一路流会按 schema 重复多条
                    var video = (t["tracks"] as JArray ?? new JArray())
                        .OfType<JObject>()
                        .FirstOrDefault(x => (int?)x["codec_type"] == 0);

                    var item = new MediaStreamDto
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
                    MediaStreamDto old;
                    if (!dedup.TryGetValue(key, out old) || old.CreateStamp < item.CreateStamp)
                    {
                        dedup[key] = item;
                    }
                }

                result.Streams.AddRange(dedup.Values.OrderByDescending(x => x.CreateStamp));
                result.Success = true;
                result.Message = "OK（" + result.Streams.Count + " 条）";
                sw.Stop();
                MediaResponseLog.Record(cfg.Id, cfg.Name, result.Type, "获取流列表", cfg.ApiBase, true,
                    (int)sw.ElapsedMilliseconds, result.Message);
            }
            catch (Exception ex)
            {
                logger.Warn("ListStreams: " + ex.Message);
                result.Message = "查询失败：" + ex.Message;
                sw.Stop();
                MediaResponseLog.Record(cfg.Id, cfg.Name, result.Type, "获取流列表", cfg.ApiBase, false,
                    (int)sw.ElapsedMilliseconds, result.Message);
            }
            return result;
        }

        /// <summary>供后台定时任务调用：清单里全部服务器 id</summary>
        public static List<string> GetServerIds()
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

        /// <summary>供后台定时任务调用：按 id 探测并写缓存/计划表；配置不存在时返回 null</summary>
        public static async Task<MediaServerDto> ProbeByIdAsync(string id)
        {
            ServerConfig cfg;
            lock (_lock)
            {
                cfg = LoadStore()?.Servers?.FirstOrDefault(x => x.Id == id);
            }
            return cfg == null ? null : await ProbeCoreAsync(cfg);
        }

        // ============================================================ 探测

        /// <summary>单台探测 + 12 秒超时保护；超时项也带上 Id/Name，否则「当前使用」匹配不上</summary>
        private static async Task<MediaServerDto> ProbeWithTimeoutAsync(ServerConfig s)
        {
            var task = ProbeCoreAsync(s);
            var completed = await Task.WhenAny(task, Task.Delay(ProbeTimeoutMs));
            if (completed != task)
            {
                MediaResponseLog.Record(s.Id, s.Name, s.Type, "状态探测", s.ApiBase, false, ProbeTimeoutMs, "探测超时");
                return new MediaServerDto
                {
                    Id = s.Id ?? string.Empty,
                    Name = s.Name ?? string.Empty,
                    Online = false,
                    Message = "探测超时"
                };
            }
            return await task;
        }

        /// <summary>探测实现：按类型调用该服务器的 HTTP API 取运行信息</summary>
        private static async Task<MediaServerDto> ProbeCoreAsync(ServerConfig s)
        {
            var item = ToDto(s, MediaProbeSchedule.GetIntervals());
            // ToDto 会合并上一次的探测结果，探测前先清零，避免旧值混进新结果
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
                        await ProbeZlmAsync(s, item);
                        break;
                    case "builtin":
                        // 内置流媒体与 ZLM 的 getMediaList 返回同形结构
                        await ProbeZlmAsync(s, item);
                        if (item.Online)
                        {
                            item.Message = "在线（内置流媒体）";
                        }
                        break;
                    case "srs":
                        await ProbeSrsAsync(s, item);
                        break;
                    case "m7s":
                        await ProbeM7sAsync(s, item);
                        break;
                    default:
                        await ProbeGenericAsync(s, item);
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
            MediaResponseLog.Record(item.Id, item.Name, item.Type, "状态探测", s.ApiBase, item.Online,
                item.LatencyMs, item.Message);
            // 当前使用的服务器从离线恢复：设备侧的旧推流在建连中断时已经停了，
            // 清空复用缓存，让下一次点播重新发 INVITE，避免复用死会话导致黑屏。
            bool recovered = false;
            if (!string.IsNullOrEmpty(item.Id))
            {
                MediaServerDto previous;
                recovered = _probeCache.TryGetValue(item.Id, out previous)
                            && previous != null
                            && !previous.Online
                            && item.Online
                            && IsActiveServer(item.Id);
            }
            // 记住本次结果：ListAsync 下次直接带出，页面刷新不会退回「未探测」
            if (!string.IsNullOrEmpty(item.Id))
            {
                _probeCache[item.Id] = Clone(item);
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
        private static async Task ProbeZlmAsync(ServerConfig s, MediaServerDto item)
        {
            string url = s.ApiBase + "/index/api/getMediaList?secret=" + Uri.EscapeDataString(s.Secret ?? "");
            string body = await _http.GetStringAsync(url);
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
            string mediaServerId = await GetMediaServerIdAsync(s);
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
        private static async Task<string> GetMediaServerIdAsync(ServerConfig s)
        {
            try
            {
                string url = s.ApiBase + "/index/api/getServerConfig?secret=" + Uri.EscapeDataString(s.Secret ?? "");
                var jo = JObject.Parse(await _http.GetStringAsync(url));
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
        private static async Task ProbeSrsAsync(ServerConfig s, MediaServerDto item)
        {
            string body = await _http.GetStringAsync(s.ApiBase + "/api/v1/versions");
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
                string sum = await _http.GetStringAsync(s.ApiBase + "/api/v1/summaries");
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
        private static async Task ProbeM7sAsync(ServerConfig s, MediaServerDto item)
        {
            string version = string.Empty;
            bool ok = false;

            try
            {
                var jo = JObject.Parse(await _http.GetStringAsync(s.ApiBase + "/api/summary"));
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
                    var jo2 = JObject.Parse(await _http.GetStringAsync(s.ApiBase + "/v6/api/system/info"));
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
                    var jv = JObject.Parse(await _http.GetStringAsync(s.ApiBase + "/v6/api/system/info"));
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
                var resp = await _http.GetAsync(s.ApiBase);
                item.Message = "在线（M7S/Monibuca，HTTP " + (int)resp.StatusCode + "）";
            }
            item.Online = true;

            // 流数：优先 V6 REST，其次 V5 兼容接口（后者需管理鉴权，403 时忽略）
            foreach (var path in new[] { "/v6/api/streams", "/api/stream/list" })
            {
                try
                {
                    var jl = JObject.Parse(await _http.GetStringAsync(s.ApiBase + path));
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
        private static async Task ProbeGenericAsync(ServerConfig s, MediaServerDto item)
        {
            var resp = await _http.GetAsync(s.ApiBase);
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
            /// <summary>对外（公网）收流地址：设备经隧道/公网 NAT 接入时，内网地址不可达，改用它</summary>
            public string ExternalMediaIp { get; set; }
            public int RtpPort { get; set; }
            public string PlayBase { get; set; }
            public string App { get; set; }
            public bool Active { get; set; }
            public string Remark { get; set; }
            /// <summary>内置流媒体 WebRTC 对外通告端口（本地绑定 = 端口-1）；第三方忽略</summary>
            public int WebRtcPort { get; set; }
            /// <summary>内置流媒体 WebRTC 媒体端口区间终点（含），与 WebRtcPort 一起决定最大并发路数；0 表示用默认值</summary>
            public int WebRtcPortHigh { get; set; }
            /// <summary>内置流媒体录像根目录（相对路径解析到应用目录下）；第三方忽略</summary>
            public string RecordDir { get; set; }
        }

        private class Store
        {
            public string ActiveId { get; set; }
            public List<ServerConfig> Servers { get; set; }
        }

        /// <summary>调用方必须已持有 _lock</summary>
        private static Store LoadStore()
        {
            EnsureDefaultConfig();

            /* 1) 数据库为准（state 挂载卷，重新发布/重建容器不丢） */
            try
            {
                string json = DeviceRepository.GetConfig(DbConfigKey, "");
                if (!string.IsNullOrWhiteSpace(json))
                {
                    var store = JsonConvert.DeserializeObject<Store>(json);
                    if (store != null)
                    {
                        store.Servers = store.Servers ?? new List<ServerConfig>();
                        return store;
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Warn("读取数据库中的流媒体服务器清单失败: " + ex.Message);
            }

            /* 2) 升级兼容：库里没有时，把 Config/mediaServers.json 导入库，之后以库为准 */
            try
            {
                if (File.Exists(ConfigPath))
                {
                    var store = JsonConvert.DeserializeObject<Store>(File.ReadAllText(ConfigPath));
                    if (store != null)
                    {
                        store.Servers = store.Servers ?? new List<ServerConfig>();
                        try
                        {
                            SaveStore(store);
                            logger.Info("已将 Config/mediaServers.json 导入数据库");
                        }
                        catch (Exception ex)
                        {
                            // 导入失败只影响持久化；已解析的清单仍返回给调用方，避免被当成空清单覆盖
                            logger.Warn("导入 mediaServers.json 到数据库失败（本次仍使用文件清单）: " + ex.Message);
                        }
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

        /// <summary>首次运行（数据库与文件都没有）时写入一份默认清单，保证页面开箱有内容；幂等。</summary>
        private static void EnsureDefaultConfig()
        {
            lock (_lock)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(DeviceRepository.GetConfig(DbConfigKey, ""))) { return; }
                }
                catch
                {
                    // 读库失败时继续按文件判断
                }
                if (File.Exists(ConfigPath))
                {
                    return;
                }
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
                            MediaIp = "127.0.0.1", RtpPort = 9010, WebRtcPort = 23046, WebRtcPortHigh = 23146,
                            PlayBase = "http://127.0.0.1:8038", App = "rtp", Active = true,
                            RecordDir = "file",
                            Remark = "平台内置：独立端口 HTTP 8038 + RTP 9010 + WebRTC 23046-23146，可与 ZLM 同时运行"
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

        private static void SaveStore(Store store)
        {
            string json = JsonConvert.SerializeObject(store, Formatting.Indented);

            // 权威数据落库（state 挂载卷）：重新发布/重建容器都不会被包里的默认值覆盖
            try
            {
                DeviceRepository.SetConfig(DbConfigKey, json);
            }
            catch (Exception ex)
            {
                logger.Error("写入数据库中的流媒体服务器清单失败: " + ex.Message);
                throw;
            }

            // 同时保留一份 json 便于人工查看；文件写失败不影响业务（库里已有）
            WriteConfigFile(json);
        }

        /// <summary>
        /// 启动时把数据库中的清单回写到 Config/mediaServers.json。
        /// BuiltInMedia 是独立程序集、启动时只读该文件，而部署包会带一份默认文件；
        /// 不做这一步的话，重建容器后内置流媒体会沿用包内旧值，和控制台（数据库）不一致。
        /// </summary>
        public static void ApplyToFile()
        {
            lock (_lock)
            {
                var store = LoadStore();
                WriteConfigFile(JsonConvert.SerializeObject(store, Formatting.Indented));
                logger.Info("已将数据库中的流媒体服务器清单同步到 Config/mediaServers.json");
            }
        }

        private static void WriteConfigFile(string json)
        {
            try
            {
                var dir = Path.GetDirectoryName(ConfigPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                File.WriteAllText(ConfigPath, json);
            }
            catch (Exception ex)
            {
                logger.Warn("写入 mediaServers.json 失败（数据库已保存）: " + ex.Message);
            }
        }

        private static void SyncActiveFlag(Store store)
        {
            foreach (var s in store.Servers)
            {
                s.Active = s.Id == store.ActiveId;
            }
        }

        /// <summary>配置项 → 返回对象，并合并最近一次探测结果（从未探测过则保持「未探测」）</summary>
        private static MediaServerDto ToDto(ServerConfig s, Dictionary<string, int> intervals = null)
        {
            var item = new MediaServerDto
            {
                Id = s.Id ?? string.Empty,
                Name = s.Name ?? string.Empty,
                Type = s.Type ?? string.Empty,
                ApiBase = s.ApiBase ?? string.Empty,
                Secret = s.Secret ?? string.Empty,
                MediaIp = s.MediaIp ?? string.Empty,
                ExternalMediaIp = s.ExternalMediaIp ?? string.Empty,
                RtpPort = s.RtpPort,
                PlayBase = s.PlayBase ?? string.Empty,
                App = s.App ?? string.Empty,
                Active = s.Active,
                Remark = s.Remark ?? string.Empty,
                WebRtcPort = s.WebRtcPort,
                WebRtcPortHigh = s.WebRtcPortHigh
            };

            int interval;
            item.ProbeIntervalSeconds =
                (intervals != null && !string.IsNullOrEmpty(item.Id) && intervals.TryGetValue(item.Id, out interval))
                    ? interval
                    : DefaultProbeInterval;
            item.ProbeScheduleEnabled = item.ProbeIntervalSeconds > 0;

            MediaServerDto cached;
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

        /// <summary>公开读取视图：只表示是否已配置密钥，不返回密钥内容。</summary>
        public static MediaServerDto PublicView(MediaServerDto item)
        {
            var result = Clone(item);
            if (result == null) { return null; }
            result.HasSecret = !string.IsNullOrEmpty(item.Secret);
            result.Secret = null;
            return result;
        }

        /// <summary>缓存不能把可变对象直接共享出去（调用方可能改动返回值）</summary>
        private static MediaServerDto Clone(MediaServerDto x)
        {
            if (x == null) return null;
            return new MediaServerDto
            {
                Id = x.Id,
                Name = x.Name,
                Type = x.Type,
                ApiBase = x.ApiBase,
                Secret = x.Secret,
                MediaIp = x.MediaIp,
                ExternalMediaIp = x.ExternalMediaIp,
                RtpPort = x.RtpPort,
                PlayBase = x.PlayBase,
                App = x.App,
                Active = x.Active,
                Remark = x.Remark,
                Online = x.Online,
                Version = x.Version,
                Streams = x.Streams,
                Clients = x.Clients,
                LatencyMs = x.LatencyMs,
                Message = x.Message,
                ProbeIntervalSeconds = x.ProbeIntervalSeconds,
                ProbeScheduleEnabled = x.ProbeScheduleEnabled,
                WebRtcPort = x.WebRtcPort,
                WebRtcPortHigh = x.WebRtcPortHigh
            };
        }
    }

    // ============================================================ 共享 DTO

    /// <summary>流媒体服务器配置 + 运行状态（save 请求只取配置字段）。</summary>
    public class MediaServerDto
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Type { get; set; }
        public string ApiBase { get; set; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public string Secret { get; set; }
        public bool HasSecret { get; set; }
        public string MediaIp { get; set; }
        /// <summary>对外（公网）收流地址；为空表示所有设备都走 MediaIp</summary>
        public string ExternalMediaIp { get; set; }
        public int RtpPort { get; set; }
        public string PlayBase { get; set; }
        public string App { get; set; }
        public bool Active { get; set; }
        public string Remark { get; set; }
        public bool Online { get; set; }
        public string Version { get; set; }
        public int Streams { get; set; }
        public int Clients { get; set; }
        public int LatencyMs { get; set; }
        public string Message { get; set; }
        public int ProbeIntervalSeconds { get; set; }
        public bool ProbeScheduleEnabled { get; set; }
        public int WebRtcPort { get; set; }
        /// <summary>内置流媒体 WebRTC 媒体端口区间终点（含）；0 表示服务器用默认值</summary>
        public int WebRtcPortHigh { get; set; }
    }

    /// <summary>服务器清单 + 当前使用项</summary>
    public class MediaServerListResult
    {
        public MediaServerDto Active { get; set; }
        public List<MediaServerDto> Servers { get; set; }
    }

    /// <summary>媒体流列表结果</summary>
    public class MediaStreamListResult
    {
        public bool Success { get; set; }
        public string Message { get; set; }
        public string Type { get; set; }
        public List<MediaStreamDto> Streams { get; set; }
    }

    /// <summary>一条媒体流（流列表用）。</summary>
    public class MediaStreamDto
    {
        public string App { get; set; }
        public string Stream { get; set; }
        public string Codec { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int AliveSeconds { get; set; }
        public long CreateStamp { get; set; }
    }
}
