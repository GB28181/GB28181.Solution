using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GB28181.Server.Data;
using GB28181.Server.Services;
using GB28181.Server.WebAdmin.Security;
using GB28181.Servers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace GB28181.Server.WebAdmin
{
    /// <summary>
    /// 监控后台（GB28181.WebAdmin）专用接口，统一挂在 /admin/api 下。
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
            endpoints.MapGet("/admin/api/channels", () =>
            {
                List<PersistedChannel> channels = DeviceRepository.LoadChannels("");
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
                    updatedAt = c.UpdatedAt ?? ""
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
                        req == null ? "" : req.Tags);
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
        }

        /// <summary>
        /// 写接口的页面权限校验：超级管理员直接放行；其它角色须具备对应菜单权限（如设备管理页）。
        /// 未登录返回 401，无权限返回 403；通过返回 null。
        /// </summary>
        private static IResult RequirePagePermission(HttpContext context, string pagePath)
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
            return UserStore.HasPermission(role, pagePath)
                ? null
                : Results.Json(new { success = false, message = "没有操作权限" },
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

            return new DeviceRow
            {
                DeviceId = deviceId,
                Alias = profile?.Alias ?? "",
                LocationId = profile?.LocationId,
                LocationName = locationName ?? "",
                Tags = profile?.Tags ?? "",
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
    }

    /// <summary>数据保留期配置请求体；只提交有值的字段</summary>
    public sealed record SystemSettingRequest(int? SipTraceRetentionDays, int? RegistrationRetentionDays);

    /// <summary>位置新增 / 编辑请求体（id=0 表示新增，parentId 为空表示根节点）</summary>
    public sealed record LocationRequest(long Id, long? ParentId, string Name);

    /// <summary>设备扩展信息请求体：名称 / 所属位置 / 标签</summary>
    public sealed record DeviceProfileRequest(string Alias, long? LocationId, string Tags);
}
