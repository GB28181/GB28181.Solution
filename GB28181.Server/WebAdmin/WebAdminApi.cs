using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GB28181.Server.Data;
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
            // 设备列表：SIP 注册表（内存）+ 已落库的通道数
            endpoints.MapGet("/admin/api/devices", () =>
            {
                Dictionary<string, int> channelCounts = DeviceRepository.GetChannelCounts();
                var devices = DeviceCommRegistry.Snapshot()
                    .OrderByDescending(d => d.Online)
                    .ThenBy(d => d.DeviceId, StringComparer.OrdinalIgnoreCase)
                    .Select(d => new
                    {
                        deviceId = d.DeviceId ?? "",
                        remoteEp = d.RemoteEP ?? "",
                        online = d.Online,
                        lastRegister = d.LastRegister ?? "",
                        lastKeepalive = d.LastKeepalive ?? "",
                        lastMessage = d.LastMessage ?? "",
                        logCount = d.LogCount,
                        channelCount = channelCounts.TryGetValue(d.DeviceId ?? "", out int count) ? count : 0,
                        reportedVersion = d.ReportedVersion ?? "",
                        effectiveVersion = d.EffectiveVersion ?? "",
                        effectiveVersionSource = d.EffectiveVersionSource ?? ""
                    })
                    .ToList();

                return Results.Json(new { devices, total = devices.Count });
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
                WebAdminChannelRefreshService refreshService,
                CancellationToken cancellationToken) =>
            {
                ChannelRefreshOutcome result = await refreshService.RefreshAsync(cancellationToken);
                return Results.Json(result);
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

            endpoints.MapPost("/admin/api/system-settings", (SystemSettingRequest req) =>
            {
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
}
