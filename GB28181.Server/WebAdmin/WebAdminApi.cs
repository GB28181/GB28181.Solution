using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GB28181.Server.Data;
using GB28181.Server.OpenApi.Core;
using GB28181.Server.Services;
using GB28181.Server.WebAdmin.Security;
using GB28181.Servers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace GB28181.Server.WebAdmin
{
    /// <summary>
    /// 监控后台（WebAdmin）专用接口，统一挂在 /admin/api 下。
    ///
    /// 与对外公开的 /v1/{Service}/{Method}（gRPC-HTTP 转码）严格分开：
    ///  - /v1 是对接方契约，改动必须动 proto；
    ///  - /admin/api 只服务控制台页面，可随前端一起调整，不对外承诺。
    /// </summary>
    public static class WebAdminApi
    {
        public static void MapWebAdminApi(this IEndpointRouteBuilder endpoints)
        {
            // 设备列表：以 gb_device 数据表为清单主体，内存注册表只覆盖实时状态
            endpoints.MapGet("/admin/api/devices", () =>
            {
                Dictionary<string, int> channelCounts = DeviceRepository.GetChannelCounts();
                Dictionary<string, DeviceProfile> profiles = DeviceProfileRepository.LoadProfiles();
                Dictionary<long, string> locationNames = DeviceProfileRepository.LoadLocations()
                    .ToDictionary(l => l.Id, l => l.Name);
                List<PersistedDevice> persisted = DeviceRepository.LoadDevices();
                Dictionary<string, DeviceRuntimeInfo> runtime = DeviceCommRegistry.Snapshot()
                    .ToDictionary(d => d.DeviceId ?? "", d => d, StringComparer.OrdinalIgnoreCase);

                var rows = new List<DeviceRow>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (PersistedDevice device in persisted)
                {
                    if (string.IsNullOrEmpty(device.DeviceId)) { continue; }
                    runtime.TryGetValue(device.DeviceId, out DeviceRuntimeInfo live);
                    rows.Add(BuildDeviceRow(device, live, profiles, locationNames, channelCounts));
                    seen.Add(device.DeviceId);
                }

                // 刚注册、还没来得及落库的设备也显示，避免列表短暂缺一台
                foreach (DeviceRuntimeInfo live in runtime.Values)
                {
                    if (live == null || string.IsNullOrEmpty(live.DeviceId) || seen.Contains(live.DeviceId)) { continue; }
                    rows.Add(BuildDeviceRow(null, live, profiles, locationNames, channelCounts));
                }

                var devices = rows
                    .OrderByDescending(d => d.Online)
                    .ThenBy(d => d.DeviceId, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                return Results.Json(new { devices, total = devices.Count });
            });

            // 删除设备：移除内存注册表 + 设备/通道/注册/信令/点播记录。
            // GB28181 设备是自注册的：若设备仍在线并继续心跳，会在下一次心跳后重新出现。
            endpoints.MapDelete("/admin/api/devices/{deviceId}", (HttpContext context, string deviceId) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/device.html");
                if (denied != null) { return denied; }
                if (string.IsNullOrWhiteSpace(deviceId))
                {
                    return Results.Json(new { success = false, message = "缺少设备编码" });
                }

                bool online = DeviceCommRegistry.Snapshot().Any(d =>
                    string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase) && d.Online);
                bool removed = DeviceCommRegistry.Remove(deviceId);
                int rows = DeviceRepository.DeleteDevice(deviceId);

                return Results.Json(new
                {
                    success = true,
                    removed,
                    rows,
                    online,
                    message = online
                        ? "已删除；设备仍在线，下一次心跳后可能重新注册"
                        : "已删除"
                });
            });

            // 通道列表：直接读 gb_channel，不向设备发指令
            // includeVirtual=1 时返回全部通道（设备管理页按设备展开用），默认过滤虚拟设备
            endpoints.MapGet("/admin/api/channels", (bool? includeVirtual) =>
            {
                List<PersistedChannel> channels = DeviceRepository.LoadChannels("");
                // 视频广场只展示普通设备，虚拟设备统一归入「模拟设备」模块
                Dictionary<string, DeviceProfile> profiles = DeviceProfileRepository.LoadProfiles();
                channels = channels.FindAll(c =>
                {
                    if (includeVirtual == true) { return true; }
                    DeviceProfile p;
                    if (string.IsNullOrEmpty(c.DeviceId) || !profiles.TryGetValue(c.DeviceId, out p) || p == null)
                    {
                        return true;
                    }

                    string form = p.Form;
                    if (string.IsNullOrEmpty(form))
                    {
                        form = (p.Tags ?? "").IndexOf("虚拟设备", StringComparison.Ordinal) >= 0 ? "virtual" : "normal";
                    }
                    return !string.Equals(form, "virtual", StringComparison.OrdinalIgnoreCase);
                });
                string updatedAt = "";
                foreach (PersistedChannel c in channels)
                {
                    if (string.CompareOrdinal(c.UpdatedAt, updatedAt) > 0)
                    {
                        updatedAt = c.UpdatedAt;
                    }
                }

                var result = channels.Select(c => new
                {
                    channelId = c.ChannelId ?? "",
                    deviceId = c.DeviceId ?? "",
                    name = c.Name ?? "",
                    manufacturer = c.Manufacturer ?? "",
                    model = c.Model ?? "",
                    owner = c.Owner ?? "",
                    civilCode = c.CivilCode ?? "",
                    address = c.Address ?? "",
                    parentId = c.ParentId ?? "",
                    status = c.Status ?? "",
                    longitude = c.Longitude,
                    latitude = c.Latitude,
                    updatedAt = c.UpdatedAt ?? "",
                    hasCover = !string.IsNullOrEmpty(c.CoverUpdatedAt),
                    coverUpdatedAt = c.CoverUpdatedAt ?? ""
                }).ToList();

                return Results.Json(new { channels = result, total = result.Count, updatedAt });
            });

            // 视频广场「刷新目录」：向在线设备下发 Catalog 查询
            endpoints.MapPost("/admin/api/channels/refresh", async (
                HttpContext context,
                WebAdminChannelRefreshService refreshService,
                CancellationToken cancellationToken) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/device.html");
                if (denied != null) { return denied; }
                ChannelRefreshOutcome result = await refreshService.RefreshAsync(cancellationToken);
                return Results.Json(result);
            });

            // ---------------- 通道：控制台编辑名称 / 封面图 ----------------
            // 名称写 gb_channel.alias，设备重新上报目录时只更新 name，所以自定义名称不会被覆盖
            endpoints.MapPost("/admin/api/channels/{channelId}/profile", (HttpContext context, string channelId, ChannelProfileRequest req) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/device.html");
                if (denied != null) { return denied; }
                try
                {
                    bool updated = DeviceRepository.UpdateChannelAlias(channelId, req == null ? "" : req.Name);
                    if (!updated)
                    {
                        return Results.Json(new { success = false, message = "通道不存在: " + channelId });
                    }
                    return Results.Json(new { success = true, message = "已保存" });
                }
                catch (Exception ex)
                {
                    return Results.Json(new { success = false, message = ex.Message });
                }
            });

            // 通道封面：详情页「截图封面」把截图的 base64 传上来，按通道存一行
            endpoints.MapPost("/admin/api/channels/{channelId}/cover", (HttpContext context, string channelId, ChannelCoverRequest req) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/device.html");
                if (denied != null) { return denied; }
                try
                {
                    if (req == null || string.IsNullOrWhiteSpace(req.Image))
                    {
                        return Results.Json(new { success = false, message = "缺少封面图内容" });
                    }

                    string format = (req.Format ?? "jpg").Trim().ToLowerInvariant();
                    string contentType = format == "png" ? "image/png" : "image/jpeg";
                    byte[] data = Convert.FromBase64String(StripDataUrl(req.Image));
                    if (data.Length == 0)
                    {
                        return Results.Json(new { success = false, message = "封面图内容为空" });
                    }
                    if (data.Length > MaxCoverBytes)
                    {
                        return Results.Json(new { success = false, message = "封面图过大（上限 2MB）" });
                    }

                    DeviceRepository.SaveChannelCover(channelId, contentType, data);
                    // 同时按 file/{设备码}/{通道码}/{日期}/image 存一份，便于集中查看
                    string imageFile = "";
                    try { imageFile = SaveChannelImageFile(channelId, format, data); }
                    catch { imageFile = ""; }
                    return Results.Json(new
                    {
                        success = true,
                        message = "封面已更新",
                        file = imageFile,
                        updatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                    });
                }
                catch (FormatException)
                {
                    return Results.Json(new { success = false, message = "封面图不是合法的 base64 数据" });
                }
                catch (Exception ex)
                {
                    return Results.Json(new { success = false, message = ex.Message });
                }
            });

            // 截图下载：页面上点「截图下载」时把同一张图按 file/{设备码}/{通道码}/{日期}/image 落盘一份
            endpoints.MapPost("/admin/api/channels/{channelId}/snapshot", (HttpContext context, string channelId, ChannelCoverRequest req) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/device.html");
                if (denied != null) { return denied; }
                try
                {
                    if (req == null || string.IsNullOrWhiteSpace(req.Image))
                    {
                        return Results.Json(new { success = false, message = "缺少截图内容" });
                    }

                    string format = (req.Format ?? "jpg").Trim().ToLowerInvariant();
                    byte[] data = Convert.FromBase64String(StripDataUrl(req.Image));
                    if (data.Length == 0)
                    {
                        return Results.Json(new { success = false, message = "截图内容为空" });
                    }
                    if (data.Length > MaxCoverBytes)
                    {
                        return Results.Json(new { success = false, message = "截图过大（上限 2MB）" });
                    }

                    string file = SaveChannelImageFile(channelId, format, data);
                    return Results.Json(new { success = true, message = "截图已保存", file });
                }
                catch (FormatException)
                {
                    return Results.Json(new { success = false, message = "截图不是合法的 base64 数据" });
                }
                catch (Exception ex)
                {
                    return Results.Json(new { success = false, message = ex.Message });
                }
            });

            // 通道卡片直接 <img src> 拉封面；同源请求会自动带上登录 Cookie
            endpoints.MapGet("/admin/api/channels/{channelId}/cover", (HttpContext context, string channelId) =>
            {
                // 设备管理页和视频广场都会展示封面，任一页面权限即可读取
                IResult denied = RequirePagePermission(context, "/pages/device.html", "/pages/video-square.html");
                if (denied != null) { return denied; }

                string contentType;
                byte[] data = DeviceRepository.LoadChannelCover(channelId, out contentType);
                if (data == null || data.Length == 0)
                {
                    return Results.NotFound();
                }

                context.Response.Headers["Cache-Control"] = "private, max-age=300";
                return Results.File(data, string.IsNullOrEmpty(contentType) ? "image/jpeg" : contentType);
            });

            // 通讯记录：设备 SIP 通讯（全部设备合并）+ 流媒体服务器响应，供页面实时轮询
            endpoints.MapGet("/admin/api/comm/logs", (int? limit) =>
            {
                int take = limit.GetValueOrDefault(300);
                if (take <= 0) { take = 300; }
                if (take > 1000) { take = 1000; }

                return Results.Json(new
                {
                    deviceLogs = DeviceCommRegistry.QueryAll(take),
                    mediaLogs = MediaResponseLog.Query(take),
                    serverTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                });
            });

            // 操作日志：控制台调用平台接口的流水（可按设备 / 通道 / 关键字过滤）
            endpoints.MapGet("/admin/api/oplogs", (string deviceId, string channelId, string keyword, int? limit) =>
            {
                int take = limit.GetValueOrDefault(200);
                return Results.Json(new
                {
                    logs = OperationLogStore.Query(deviceId, channelId, keyword, take),
                    total = OperationLogStore.Count(),
                    serverTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                });
            });

            // 系统配置「数据保留期」：信令追溯 / 注册流水的清理天数（0 = 不清理）
            endpoints.MapGet("/admin/api/system-settings", () =>
            {
                return Results.Json(new
                {
                    sipTraceRetentionDays = ReadConfigInt("sipTraceRetentionDays", 7),
                    registrationRetentionDays = ReadConfigInt("registrationRetentionDays", 30)
                });
            });

            endpoints.MapPost("/admin/api/system-settings", (HttpContext context, SystemSettingRequest req) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/platform.html");
                if (denied != null) { return denied; }
                if (req == null)
                {
                    return Results.Json(new { success = false, message = "请求体为空" });
                }
                if (req.SipTraceRetentionDays.HasValue)
                {
                    DeviceRepository.SetConfig("sipTraceRetentionDays", req.SipTraceRetentionDays.Value.ToString());
                }
                if (req.RegistrationRetentionDays.HasValue)
                {
                    DeviceRepository.SetConfig("registrationRetentionDays", req.RegistrationRetentionDays.Value.ToString());
                }
                return Results.Json(new { success = true, message = "已保存" });
            });

            // ---------------- 设备位置树 ----------------
            endpoints.MapGet("/admin/api/locations", () =>
            {
                List<LocationRecord> locations = DeviceProfileRepository.LoadLocations();
                var list = locations.Select(l => new
                {
                    id = l.Id,
                    parentId = l.ParentId,
                    name = l.Name,
                    sortOrder = l.SortOrder
                }).ToList();
                return Results.Json(new { locations = list, total = list.Count });
            });

            endpoints.MapPost("/admin/api/locations", (HttpContext context, LocationRequest req) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/device.html");
                if (denied != null) { return denied; }
                if (req == null) { return Results.Json(new { success = false, message = "请求体为空" }); }
                try
                {
                    long id = DeviceProfileRepository.SaveLocation(req.Id, req.ParentId, req.Name);
                    return Results.Json(new { success = true, id, message = "已保存" });
                }
                catch (Exception ex)
                {
                    return Results.Json(new { success = false, message = ex.Message });
                }
            });

            endpoints.MapDelete("/admin/api/locations/{id:long}", (HttpContext context, long id) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/device.html");
                if (denied != null) { return denied; }
                try
                {
                    int removed = DeviceProfileRepository.DeleteLocation(id);
                    return Results.Json(new
                    {
                        success = true,
                        removed,
                        message = removed > 0
                            ? "已删除 " + removed + " 个位置，相关设备已移到「未设位置」"
                            : "位置不存在"
                    });
                }
                catch (Exception ex)
                {
                    return Results.Json(new { success = false, message = ex.Message });
                }
            });

            // ---------------- 设备扩展信息（名称 / 所属位置 / 标签） ----------------
            endpoints.MapPost("/admin/api/devices/{deviceId}/profile", (HttpContext context, string deviceId, DeviceProfileRequest req) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/device.html");
                if (denied != null) { return denied; }
                try
                {
                    DeviceProfileRepository.UpdateProfile(deviceId,
                        req == null ? "" : req.Alias,
                        req == null ? (long?)null : req.LocationId,
                        req == null ? "" : req.Tags,
                        req == null ? "" : req.DeviceForm);
                    return Results.Json(new { success = true, message = "已保存" });
                }
                catch (Exception ex)
                {
                    return Results.Json(new { success = false, message = ex.Message });
                }
            });

            // 给模拟器生成的设备批量打「虚拟设备」标签（通道名形如 Channel 1/2 的设备）
            endpoints.MapPost("/admin/api/devices/tag-virtual", (HttpContext context) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/device.html");
                if (denied != null) { return denied; }
                try
                {
                    int changed = DeviceProfileRepository.TagSimulatedDevices();
                    return Results.Json(new
                    {
                        success = true,
                        changed,
                        message = changed > 0 ? "已为 " + changed + " 台模拟设备打上「虚拟设备」标签" : "没有需要打标的模拟设备"
                    });
                }
                catch (Exception ex)
                {
                    return Results.Json(new { success = false, message = ex.Message });
                }
            });

            // ---------------- 云录像：录像计划 ----------------
            // 一个通道一条计划；slots 为 7×48 的 0/1 串（周一至周日 × 30 分钟）
            endpoints.MapGet("/admin/api/record-plans", (HttpContext context, string channelId) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/device.html");
                if (denied != null) { return denied; }
                if (!string.IsNullOrWhiteSpace(channelId))
                {
                    RecordPlanRecord plan = RecordPlanRepository.Load(channelId);
                    return Results.Json(new { success = true, plan = plan == null ? null : ToPlanJson(plan) });
                }
                var plans = RecordPlanRepository.LoadAll().Select(ToPlanJson).ToList();
                return Results.Json(new { success = true, plans, total = plans.Count });
            });

            endpoints.MapPost("/admin/api/record-plans", (HttpContext context, RecordPlanRequest req) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/device.html");
                if (denied != null) { return denied; }
                if (req == null || string.IsNullOrWhiteSpace(req.ChannelId))
                {
                    return Results.Json(new { success = false, message = "缺少通道编码" });
                }
                if (!string.IsNullOrEmpty(req.Slots) && req.Slots.Length > RecordPlanRepository.SlotCount)
                {
                    return Results.Json(new { success = false, message = "时段数据超出长度限制" });
                }
                try
                {
                    RecordPlanRepository.Save(new RecordPlanRecord
                    {
                        ChannelId = req.ChannelId.Trim(),
                        DeviceId = (req.DeviceId ?? "").Trim(),
                        Name = string.IsNullOrWhiteSpace(req.Name) ? "默认录像计划" : req.Name.Trim(),
                        Enabled = req.Enabled ?? true,
                        Description = req.Description ?? "",
                        Slots = req.Slots ?? ""
                    });
                    return Results.Json(new { success = true, message = "录像计划已保存" });
                }
                catch (Exception ex)
                {
                    return Results.Json(new { success = false, message = ex.Message });
                }
            });

            endpoints.MapDelete("/admin/api/record-plans/{channelId}", (HttpContext context, string channelId) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/device.html");
                if (denied != null) { return denied; }
                int removed = RecordPlanRepository.Delete(channelId);
                return Results.Json(new
                {
                    success = true,
                    removed,
                    message = removed > 0 ? "已删除录像计划" : "该通道还没有录像计划"
                });
            });

            // ---------------- 云录像：录像记录 ----------------
            // 直接扫描内置流媒体的落盘目录，按文件名 SSRC 关联点播会话得到设备 / 通道
            endpoints.MapGet("/admin/api/recordings", (HttpContext context, string channelId, string deviceId,
                string keyword, string date, int? page, int? pageSize) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/device.html");
                if (denied != null) { return denied; }

                int pageNo = page.GetValueOrDefault(1);
                int size = pageSize.GetValueOrDefault(20);
                if (pageNo <= 0) { pageNo = 1; }
                if (size <= 0) { size = 20; }
                if (size > 200) { size = 200; }

                CloudRecordQuery result = CloudRecordService.Query(channelId, deviceId, keyword, date, pageNo, size);
                var records = result.Items.Select(x => new
                {
                    fileName = x.FileName,
                    channelId = x.ChannelId,
                    channelName = x.ChannelName,
                    deviceId = x.DeviceId,
                    deviceName = x.DeviceName,
                    node = x.Node,
                    startTime = x.StartTime.ToString("yyyy-MM-dd HH:mm:ss"),
                    duration = x.DurationSeconds,
                    size = x.SizeBytes,
                    recording = x.Recording
                }).ToList();

                return Results.Json(new
                {
                    records,
                    total = result.Total,
                    totalBytes = result.TotalBytes,
                    totalDuration = result.TotalDuration,
                    recordDir = result.RecordDir,
                    node = result.Node,
                    page = pageNo,
                    pageSize = size
                });
            });

            endpoints.MapGet("/admin/api/recordings/{fileName}/download", (HttpContext context, string fileName) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/device.html");
                if (denied != null) { return denied; }
                string path = CloudRecordService.ResolveFile(fileName);
                if (path == null)
                {
                    return Results.Json(new { success = false, message = "录像文件不存在" },
                        statusCode: StatusCodes.Status404NotFound);
                }
                return Results.File(path, "video/mp2t", fileName);
            });

            // ---------------- 系统管理：设备级联（SIP 上级绑定） ----------------
            // 本平台以「本平台 ID」向配置的上级平台发起 REGISTER，注册状态回写数据库
            endpoints.MapGet("/admin/api/cascade/platforms", (HttpContext context) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/cascade.html");
                if (denied != null) { return denied; }

                List<CascadePlatformRecord> platforms = CascadePlatformRepository.LoadAll();
                var rows = platforms.Select(x => new
                {
                    id = x.Id,
                    name = x.Name,
                    upperId = x.UpperId,
                    upperDomain = x.UpperDomain,
                    upperAddr = x.UpperAddr,
                    upperPort = x.UpperPort,
                    transport = x.Transport,
                    authUser = x.AuthUser,
                    hasPassword = !string.IsNullOrEmpty(x.AuthPassword),
                    localId = x.LocalId,
                    localIp = x.LocalIp,
                    localPort = x.LocalPort,
                    sharedChannels = x.SharedChannelList(),
                    shareAll = string.IsNullOrWhiteSpace(x.SharedChannels),
                    enabled = x.Enabled,
                    registerExpiry = x.RegisterExpiry,
                    heartbeatInterval = x.HeartbeatInterval,
                    state = x.State,
                    lastError = x.LastError,
                    lastRegisterAt = x.LastRegisterAt,
                    updatedAt = x.UpdatedAt
                }).ToList();

                return Results.Json(new { platforms = rows, total = rows.Count });
            });

            // 本平台 SIP 身份（向导第二步预填）
            endpoints.MapGet("/admin/api/cascade/local", (HttpContext context) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/cascade.html");
                if (denied != null) { return denied; }

                PlatformConfigData cfg = PlatformConfigStore.Load();
                return Results.Json(new
                {
                    localId = cfg != null ? (cfg.LocalId ?? "") : "",
                    localIp = cfg != null ? (cfg.LocalIp ?? "") : "",
                    localPort = cfg != null ? cfg.LocalPort : 0,
                    msgProtocol = cfg != null ? (cfg.MsgProtocol ?? "UDP") : "UDP"
                });
            });

            endpoints.MapPost("/admin/api/cascade/platforms", (HttpContext context, CascadePlatformRequest req) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/cascade.html");
                if (denied != null) { return denied; }
                if (req == null) { return Results.Json(new { success = false, message = "请求体为空" }); }

                try
                {
                    CascadePlatformRecord record;
                    if (req.Id.HasValue && req.Id.Value > 0)
                    {
                        record = CascadePlatformRepository.Load(req.Id.Value);
                        if (record == null)
                        {
                            return Results.Json(new { success = false, message = "上级平台不存在" });
                        }
                    }
                    else
                    {
                        record = new CascadePlatformRecord();
                    }

                    record.Name = req.Name;
                    record.UpperId = req.UpperId;
                    record.UpperDomain = req.UpperDomain;
                    record.UpperAddr = req.UpperAddr;
                    record.UpperPort = req.UpperPort.GetValueOrDefault(5060);
                    record.Transport = string.Equals(req.Transport, "TCP", StringComparison.OrdinalIgnoreCase) ? "TCP" : "UDP";
                    record.AuthUser = req.AuthUser ?? "";
                    // 密码留空表示沿用原密码（编辑时不强制重填）
                    if (!string.IsNullOrEmpty(req.AuthPassword)) { record.AuthPassword = req.AuthPassword; }
                    record.LocalId = req.LocalId ?? "";
                    record.LocalIp = req.LocalIp ?? "";
                    record.LocalPort = req.LocalPort.GetValueOrDefault(0);
                    record.SharedChannels = NormalizeChannels(req.SharedChannels);
                    record.Enabled = req.Enabled.GetValueOrDefault(true);
                    record.RegisterExpiry = req.RegisterExpiry.GetValueOrDefault(3600);
                    record.HeartbeatInterval = req.HeartbeatInterval.GetValueOrDefault(60);

                    long id = CascadePlatformRepository.Save(record);
                    CascadeService.Reload();
                    return Results.Json(new { success = true, id, message = "上级平台已保存" });
                }
                catch (Exception ex)
                {
                    return Results.Json(new { success = false, message = ex.Message });
                }
            });

            endpoints.MapPost("/admin/api/cascade/platforms/{id:long}/enabled", (HttpContext context, long id, bool? enabled) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/cascade.html");
                if (denied != null) { return denied; }
                CascadePlatformRecord record = CascadePlatformRepository.Load(id);
                if (record == null)
                {
                    return Results.Json(new { success = false, message = "上级平台不存在" });
                }
                bool on = enabled.GetValueOrDefault(!record.Enabled);
                CascadePlatformRepository.UpdateEnabled(id, on);
                CascadeService.Reload();
                return Results.Json(new { success = true, enabled = on, message = on ? "已启用" : "已停用" });
            });

            endpoints.MapPost("/admin/api/cascade/platforms/{id:long}/restart", (HttpContext context, long id) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/cascade.html");
                if (denied != null) { return denied; }
                if (CascadePlatformRepository.Load(id) == null)
                {
                    return Results.Json(new { success = false, message = "上级平台不存在" });
                }
                CascadeService.Restart(id);
                return Results.Json(new { success = true, message = "已重新发起注册" });
            });

            endpoints.MapDelete("/admin/api/cascade/platforms/{id:long}", (HttpContext context, long id) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/cascade.html");
                if (denied != null) { return denied; }
                int removed = CascadePlatformRepository.Delete(id);
                CascadeService.Reload();
                return Results.Json(new
                {
                    success = true,
                    removed,
                    message = removed > 0 ? "已删除上级平台" : "上级平台不存在"
                });
            });

            /* ------------------------- 设备预警（报警记录 + 订阅） ------------------------- */

            endpoints.MapGet("/admin/api/alarms", (HttpContext context, string deviceId, string type, string keyword,
                int? limit, int? offset) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/device.html");
                if (denied != null) { return denied; }

                int take = Math.Clamp(limit.GetValueOrDefault(20), 1, 200);
                int skip = Math.Max(0, offset.GetValueOrDefault(0));
                AlarmQueryResult page = AlarmRecordRepository.Query(deviceId, type ?? "", keyword ?? "", take, skip);
                return Results.Json(new
                {
                    records = page.Records.Select(r => new
                    {
                        id = r.Id,
                        deviceId = r.DeviceId,
                        alarmTime = r.AlarmTime,
                        priority = r.Priority,
                        method = r.Method,
                        alarmType = r.AlarmType,
                        description = r.Description,
                        longitude = r.Longitude,
                        latitude = r.Latitude,
                        createdAt = r.CreatedAt
                    }),
                    total = page.Total,
                    today = page.TodayCount,
                    lastAlarmTime = page.LastAlarmTime,
                    limit = take,
                    offset = skip
                });
            });

            endpoints.MapGet("/admin/api/alarms/subscription", (HttpContext context, string deviceId) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/device.html");
                if (denied != null) { return denied; }
                AlarmSubscription sub = AlarmRecordRepository.GetSubscription(deviceId);
                return Results.Json(new
                {
                    deviceId = sub.DeviceId,
                    enabled = sub.Enabled,
                    lastError = sub.LastError,
                    updatedAt = sub.UpdatedAt
                });
            });

            endpoints.MapPost("/admin/api/alarms/subscription", (HttpContext context, ISIPServiceDirector director,
                AlarmSubscriptionRequest req) =>
            {
                IResult denied = RequirePagePermission(context, "/pages/device.html");
                if (denied != null) { return denied; }

                string deviceId = (req.DeviceId ?? "").Trim();
                if (deviceId.Length == 0)
                {
                    return Results.Json(new { success = false, message = "缺少 deviceId" });
                }

                bool enabled = req.Enabled;
                bool pushed = false;
                string error = "";
                string message;
                if (enabled)
                {
                    try
                    {
                        ISIPMonitorCore monitor = director.GetTargetMonitorService(deviceId);
                        if (monitor == null)
                        {
                            error = "设备未注册或不可寻址，订阅已保存，设备上线后可重新订阅";
                        }
                        else if (monitor.RemoteEndPoint == null)
                        {
                            error = "设备对端地址未知，订阅已保存但未下发";
                        }
                        else
                        {
                            monitor.DeviceAlarmSubscribe(monitor.RemoteEndPoint, deviceId);
                            pushed = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        error = "下发报警订阅失败: " + ex.Message;
                    }
                    message = pushed ? "已向设备下发报警订阅" : error;
                }
                else
                {
                    // SIP 订阅没有取消接口，这里只记录页面开关；设备侧订阅到期后自动失效
                    message = "已关闭订阅开关（设备侧订阅到期后自动失效）";
                }

                AlarmRecordRepository.SetSubscription(deviceId, enabled, error);
                return Results.Json(new { success = true, enabled, pushed, message });
            });
        }

        private static string NormalizeChannels(string channels)
        {
            if (string.IsNullOrWhiteSpace(channels)) { return ""; }
            var parts = channels.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<string>();
            foreach (string part in parts)
            {
                string item = part.Trim();
                if (item.Length > 0 && seen.Add(item)) { list.Add(item); }
            }
            return string.Join(",", list);
        }

        /// <summary>录像计划的接口输出（slots 原样返回，页面按位解析）</summary>
        private static object ToPlanJson(RecordPlanRecord plan)
        {
            return new
            {
                channelId = plan.ChannelId,
                deviceId = plan.DeviceId,
                name = plan.Name,
                enabled = plan.Enabled,
                description = plan.Description,
                slots = plan.Slots,
                updatedAt = plan.UpdatedAt
            };
        }

        /// <summary>
        /// 写接口的页面权限校验：超级管理员直接放行；其它角色须具备对应菜单权限（如设备管理页）。
        /// 未登录返回 401，无权限返回 403；通过返回 null。
        /// </summary>
        private static IResult RequirePagePermission(HttpContext context, string pagePath, params string[] altPagePaths)
        {
            UserRecord user = null;
            if (context.Request.Cookies.TryGetValue(UserStore.CookieName, out string token))
            {
                user = UserStore.GetSessionUser(token);
            }
            if (user == null)
            {
                return Results.Json(new { success = false, message = "未登录或会话已过期" },
                    statusCode: StatusCodes.Status401Unauthorized);
            }
            if (UserStore.IsAdmin(user)) { return null; }

            RoleRecord role = UserStore.GetRole(user.RoleCode);
            if (UserStore.HasPermission(role, pagePath)) { return null; }
            if (altPagePaths != null)
            {
                foreach (string alt in altPagePaths)
                {
                    if (!string.IsNullOrEmpty(alt) && UserStore.HasPermission(role, alt)) { return null; }
                }
            }
            return Results.Json(new { success = false, message = "没有操作权限" },
                statusCode: StatusCodes.Status403Forbidden);
        }

        /// <summary>
        /// 组装一行设备：数据表提供清单与持久化字段，内存注册表（live）覆盖实时在线/心跳/日志。
        /// </summary>
        private static DeviceRow BuildDeviceRow(PersistedDevice persisted, DeviceRuntimeInfo live,
            Dictionary<string, DeviceProfile> profiles, Dictionary<long, string> locationNames,
            Dictionary<string, int> channelCounts)
        {
            string deviceId = persisted?.DeviceId ?? live?.DeviceId ?? "";
            profiles.TryGetValue(deviceId, out DeviceProfile profile);

            string locationName = "";
            if (profile != null && profile.LocationId.HasValue)
            {
                locationNames.TryGetValue(profile.LocationId.Value, out locationName);
            }

            string form = profile?.Form;
            if (string.IsNullOrEmpty(form))
            {
                // 迁移前的历史行按标签兜底，避免设备形态显示为空
                form = (profile?.Tags ?? "").IndexOf("虚拟设备", StringComparison.Ordinal) >= 0 ? "virtual" : "normal";
            }

            return new DeviceRow
            {
                DeviceId = deviceId,
                Alias = profile?.Alias ?? "",
                LocationId = profile?.LocationId,
                LocationName = locationName ?? "",
                Tags = profile?.Tags ?? "",
                DeviceForm = form,
                RemoteEp = live != null ? (live.RemoteEP ?? "") : (persisted?.RemoteEp ?? ""),
                Online = live != null ? live.Online : (persisted != null && persisted.Online),
                LastRegister = live != null ? (live.LastRegister ?? "") : FmtTime(persisted?.LastRegister),
                FirstRegister = persisted?.FirstRegister ?? "",
                LastKeepalive = live != null ? (live.LastKeepalive ?? "") : FmtTime(persisted?.LastKeepalive),
                LastMessage = live != null ? (live.LastMessage ?? "") : FmtTime(persisted?.LastMessage),
                OnlineSince = live != null ? (live.OnlineSince ?? "") : (persisted?.OnlineSince ?? ""),
                LogCount = live?.LogCount ?? 0,
                ChannelCount = channelCounts.TryGetValue(deviceId, out int count) ? count : 0,
                ReportedVersion = live != null && !string.IsNullOrEmpty(live.ReportedVersion)
                    ? live.ReportedVersion : (persisted?.ReportedVersion ?? ""),
                EffectiveVersion = live != null && !string.IsNullOrEmpty(live.EffectiveVersion)
                    ? live.EffectiveVersion : (persisted?.EffectiveVersion ?? ""),
                EffectiveVersionSource = live != null && !string.IsNullOrEmpty(live.EffectiveVersionSource)
                    ? live.EffectiveVersionSource : (persisted?.EffectiveVersionSource ?? "")
            };
        }

        private static string FmtTime(DateTime? value)
        {
            if (!value.HasValue || value.Value == DateTime.MinValue) { return ""; }
            return value.Value.ToString("yyyy-MM-dd HH:mm:ss");
        }

        /// <summary>控制台设备列表的一行（JSON 序列化为 camelCase）。</summary>
        private sealed class DeviceRow
        {
            public string DeviceId { get; set; }
            public string Alias { get; set; }
            public long? LocationId { get; set; }
            public string LocationName { get; set; }
            public string Tags { get; set; }
            /// <summary>设备形态：normal=普通设备，virtual=虚拟设备</summary>
            public string DeviceForm { get; set; }
            public string RemoteEp { get; set; }
            public bool Online { get; set; }
            public string LastRegister { get; set; }
            public string FirstRegister { get; set; }
            public string LastKeepalive { get; set; }
            public string LastMessage { get; set; }
            public string OnlineSince { get; set; }
            public int LogCount { get; set; }
            public int ChannelCount { get; set; }
            public string ReportedVersion { get; set; }
            public string EffectiveVersion { get; set; }
            public string EffectiveVersionSource { get; set; }
        }

        /// <summary>读取系统配置整数；未设置或非法时用默认值</summary>
        private static int ReadConfigInt(string key, int defaultValue)
        {
            string value = DeviceRepository.GetConfig(key, "");
            int result;
            if (int.TryParse(value, out result) && result >= 0)
            {
                return result;
            }
            return defaultValue;
        }

        /// <summary>通道封面图大小上限：2MB（720p 的 JPEG 快照约 100~300KB）</summary>
        private const int MaxCoverBytes = 2 * 1024 * 1024;

        /// <summary>把截图按 file/{设备码}/{通道码}/{日期}/image 存一份，返回相对路径</summary>
        private static string SaveChannelImageFile(string channelId, string format, byte[] data)
        {
            string deviceId = DeviceRepository.GetChannelDeviceId(channelId);
            string path = FileStorage.SaveChannelImage(deviceId, channelId, format, data);
            return FileStorage.ToRelative(path);
        }

        /// <summary>兼容前端直接传 dataURL（data:image/jpeg;base64,xxx），只取逗号后面的内容</summary>
        private static string StripDataUrl(string image)
        {
            if (string.IsNullOrEmpty(image)) { return ""; }
            int index = image.IndexOf("base64,", StringComparison.OrdinalIgnoreCase);
            return index >= 0 ? image.Substring(index + 7) : image;
        }
    }

    /// <summary>数据保留期配置请求体；只提交有值的字段</summary>
    public sealed record SystemSettingRequest(int? SipTraceRetentionDays, int? RegistrationRetentionDays);

    /// <summary>位置新增 / 编辑请求体（id=0 表示新增，parentId 为空表示根节点）</summary>
    public sealed record LocationRequest(long Id, long? ParentId, string Name);

    /// <summary>设备扩展信息请求体：名称 / 所属位置 / 标签 / 设备形态</summary>
    public sealed record DeviceProfileRequest(string Alias, long? LocationId, string Tags, string DeviceForm);

    /// <summary>通道名称编辑请求体；name 传空表示恢复成设备目录上报的名称</summary>
    public sealed record ChannelProfileRequest(string Name);

    /// <summary>通道封面保存请求体：image 为 base64（允许带 dataURL 前缀），format 为 jpg / png</summary>
    public sealed record ChannelCoverRequest(string Image, string Format);

    /// <summary>云录像计划请求体：slots 为 7×48 的 0/1 串</summary>
    public sealed record RecordPlanRequest(string ChannelId, string DeviceId, string Name,
        bool? Enabled, string Description, string Slots);

    /// <summary>设备级联：新增 / 编辑上级平台</summary>
    public sealed record CascadePlatformRequest(long? Id, string Name, string UpperId, string UpperDomain,
        string UpperAddr, int? UpperPort, string Transport, string AuthUser, string AuthPassword,
        string LocalId, string LocalIp, int? LocalPort, string SharedChannels, bool? Enabled,
        int? RegisterExpiry, int? HeartbeatInterval);

    /// <summary>报警订阅开关请求</summary>
    public sealed record AlarmSubscriptionRequest(string DeviceId, bool Enabled);
}
