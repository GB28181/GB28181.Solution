using System;
using System.Collections.Generic;
using System.Threading;
using GB28181.Server.Data;
using GB28181.Server.OpenApi.Models;
using GB28181.Servers;
using GB28181.Sys.XML;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;

namespace GB28181.Server.OpenApi.Controllers
{
    /// <summary>
    /// 设备能力/控制 RESTful 接口（/open/api/device/*）。
    /// 对应 gRPC 服务 DeviceFeature（DeviceFeatureImpl）：设备状态/信息/配置查询、重启、布防/撤防、报警复位、已注册设备列表、通讯日志。
    /// 业务逻辑与 DeviceFeatureImpl 保持一致：门面 ISIPServiceDirector 下发 SIP 指令 + 轮询异步上报缓存 + 超时兜底。
    /// </summary>
    [ApiController]
    [Route("open/api/device")]
    public class DeviceController : ControllerBase
    {
        /// <summary>状态等待上限（秒）。设备状态是异步上报的，超时即返回失败，避免请求被永久挂住</summary>
        private const int StatusWaitSeconds = 10;

        private readonly ISIPServiceDirector _sipServiceDirector;

        public DeviceController(ISIPServiceDirector sipServiceDirector)
        {
            _sipServiceDirector = sipServiceDirector;
        }

        /// <summary>已注册设备列表（GET）：SIP 层记录到的设备（REGISTER/心跳），内存态，重启后清空。</summary>
        [HttpGet("devices")]
        public RespResultData Devices()
        {
            try
            {
                var list = new List<object>();
                foreach (var d in DeviceCommRegistry.Snapshot())
                {
                    list.Add(new
                    {
                        deviceId = d.DeviceId,
                        remoteEp = d.RemoteEP,
                        online = d.Online,
                        lastRegister = d.LastRegister,
                        lastKeepalive = d.LastKeepalive,
                        lastMessage = d.LastMessage,
                        logCount = d.LogCount,
                        channelCount = GetCachedChannelCount(d.DeviceId),
                        reportedVersion = d.ReportedVersion,
                        effectiveVersion = d.EffectiveVersion,
                        effectiveVersionSource = d.EffectiveVersionSource
                    });
                }
                return RespResult.Sucess(new { devices = list, total = list.Count });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>设备状态查询：下发查询后等待设备异步应答（最多 10 秒）。</summary>
        [HttpPost("state")]
        public RespResultData State([FromBody] DeviceIdRequestDto req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
                {
                    return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
                }

                _sipServiceDirector.DeviceStateQuery(req.Deviceid);
                DeviceStatus deviceStatus = null;
                DateTime statusDeadline = DateTime.Now.AddSeconds(StatusWaitSeconds);
                while (deviceStatus == null && DateTime.Now < statusDeadline)
                {
                    _sipServiceDirector.TryGetDeviceStatus(req.Deviceid, out deviceStatus);
                    if (deviceStatus == null)
                    {
                        Thread.Sleep(500);
                    }
                }

                if (deviceStatus == null)
                {
                    return RespResult.Faild("未获取到设备状态：设备未注册 / 不可寻址，或 10 秒内未应答（可先调用目录查询建立通道后重试）", ResponseCode.NOT_FOUND);
                }
                return RespResult.Sucess(new
                {
                    cmdType = deviceStatus.CmdType.ToString(),
                    sn = deviceStatus.SN,
                    deviceId = deviceStatus.DeviceID,
                    result = deviceStatus.Result,
                    online = deviceStatus.Online,
                    status = deviceStatus.Status,
                    reason = deviceStatus.Reason
                });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>设备信息查询：下发查询后等待设备异步上报结果（最多 10 秒）。</summary>
        [HttpPost("info")]
        public RespResultData Info([FromBody] DeviceIdRequestDto req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
                {
                    return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
                }
                var monitor = _sipServiceDirector.GetTargetMonitorService(req.Deviceid);
                if (monitor == null)
                {
                    return RespResult.Faild("设备未注册或不可寻址: " + req.Deviceid, ResponseCode.NOT_FOUND);
                }

                // 清除旧缓存，等待设备本次查询的异步上报结果
                _sipServiceDirector.RemoveDeviceInfo(req.Deviceid);
                monitor.DeviceInfoQuery();

                DeviceInfo info = null;
                DateTime deadline = DateTime.Now.AddSeconds(StatusWaitSeconds);
                while (info == null && DateTime.Now < deadline)
                {
                    _sipServiceDirector.TryGetDeviceInfo(req.Deviceid, out info);
                    if (info == null)
                    {
                        Thread.Sleep(500);
                    }
                }

                if (info == null)
                {
                    return RespResult.Faild("等待设备返回设备信息超时", "408");
                }
                return RespResult.Sucess(new
                {
                    success = true,
                    message = "OK",
                    deviceInfo = new
                    {
                        deviceId = info.DeviceID ?? string.Empty,
                        deviceName = info.DeviceName ?? string.Empty,
                        result = info.Result ?? string.Empty,
                        manufacturer = info.Manufacturer ?? string.Empty,
                        model = info.Model ?? string.Empty,
                        firmware = info.Firmware ?? string.Empty,
                        channel = info.Channel
                    }
                });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>设备重启：下发重启指令（Control/TeleBoot=Boot），仅下发不等待结果。</summary>
        [HttpPost("reboot")]
        public RespResultData Reboot([FromBody] DeviceIdRequestDto req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
            {
                return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
            }
            return RunOnMonitor(req.Deviceid, "DeviceReboot", monitor => monitor.DeviceReboot());
        }

        /// <summary>设备配置查询：下发配置查询（config_type 留空默认 BasicParam），等待设备回传配置（最多 10 秒）。</summary>
        [HttpPost("config-query")]
        public RespResultData ConfigQuery([FromBody] DeviceConfigQueryRequestDto req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
                {
                    return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
                }
                var monitor = _sipServiceDirector.GetTargetMonitorService(req.Deviceid);
                if (monitor == null)
                {
                    return RespResult.Faild("设备未注册或不可寻址: " + req.Deviceid, ResponseCode.NOT_FOUND);
                }

                string configType = string.IsNullOrEmpty(req.ConfigType) ? "BasicParam" : req.ConfigType;

                // 清除旧缓存，等待设备本次查询的异步上报结果
                _sipServiceDirector.RemoveDeviceConfig(req.Deviceid);
                monitor.DeviceConfigQuery(configType);

                DeviceConfigDownload config = null;
                DateTime deadline = DateTime.Now.AddSeconds(StatusWaitSeconds);
                while (config == null && DateTime.Now < deadline)
                {
                    _sipServiceDirector.TryGetDeviceConfig(req.Deviceid, out config);
                    if (config == null)
                    {
                        Thread.Sleep(500);
                    }
                }

                if (config == null)
                {
                    return RespResult.Faild("等待设备返回配置超时", "408");
                }
                return RespResult.Sucess(new
                {
                    success = true,
                    message = "OK",
                    configJson = JsonConvert.SerializeObject(config)
                });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>设备配置下发：向设备下发基本参数配置（名称/注册有效期/心跳周期/心跳次数），仅下发不等待结果。</summary>
        [HttpPost("config-set")]
        public RespResultData ConfigSet([FromBody] DeviceConfigSetRequestDto req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
            {
                return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
            }
            return RunOnMonitor(req.Deviceid, "DeviceConfigSet",
                monitor => monitor.DeviceConfig(req.DevName, req.Expiration, req.HeartBeatInterval, req.HeartBeatCount));
        }

        /// <summary>布防：让设备进入布防状态（报警上报生效）。</summary>
        [HttpPost("guard-set")]
        public RespResultData GuardSet([FromBody] DeviceIdRequestDto req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
            {
                return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
            }
            return RunOnMonitor(req.Deviceid, "GuardSet", monitor => monitor.DeviceControlSetGuard());
        }

        /// <summary>撤防：解除布防状态（停止报警上报）。</summary>
        [HttpPost("guard-reset")]
        public RespResultData GuardReset([FromBody] DeviceIdRequestDto req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
            {
                return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
            }
            return RunOnMonitor(req.Deviceid, "GuardReset", monitor => monitor.DeviceControlResetGuard());
        }

        /// <summary>报警复位：清除设备当前报警状态。</summary>
        [HttpPost("alarm-reset")]
        public RespResultData AlarmReset([FromBody] DeviceIdRequestDto req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
            {
                return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
            }
            return RunOnMonitor(req.Deviceid, "AlarmReset", monitor => monitor.DeviceControlResetAlarm());
        }

        /// <summary>设备通讯日志：返回平台与该设备之间最近的 SIP 收发记录（新的在前）。</summary>
        [HttpPost("comm-log")]
        public RespResultData CommLog([FromBody] DeviceCommLogRequestDto req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
                {
                    return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
                }
                int limit = req.Limit;
                var items = new List<object>();
                foreach (var e in DeviceCommRegistry.Query(req.Deviceid, limit))
                {
                    items.Add(ToLogItem(e));
                }
                int total = DeviceCommRegistry.CountOf(req.Deviceid);

                if (items.Count == 0)
                {
                    // 内存日志重启即清空：回落到持久化的 SIP 追溯，仍能看到历史。
                    foreach (var e in DeviceRepository.QueryTrace(req.Deviceid, limit))
                    {
                        items.Add(ToLogItem(e));
                    }
                    total = items.Count;
                }
                return RespResult.Sucess(new { items, total });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>统一的“取设备监控实例 → 下发指令”包装，含未注册校验与异常兜底。</summary>
        private RespResultData RunOnMonitor(string deviceid, string operation, Action<ISIPMonitorCore> action)
        {
            try
            {
                var monitor = _sipServiceDirector.GetTargetMonitorService(deviceid);
                if (monitor == null)
                {
                    return RespResult.Faild("设备未注册或不可寻址: " + deviceid, ResponseCode.NOT_FOUND);
                }
                action(monitor);
                return RespResult.Sucess(new { success = true, message = "OK" });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>
        /// 取平台已缓存的设备目录通道数。目录只在设备查询/订阅过之后才有缓存，
        /// 未缓存时回落到持久化表（gb_channel），重启后通道数不会突然变 0。
        /// </summary>
        private int GetCachedChannelCount(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId)) { return 0; }
            if (_sipServiceDirector.TryGetCatalog(deviceId, out Catalog catalog) && catalog != null)
            {
                if (catalog.SumNum > 0)
                {
                    return catalog.SumNum;
                }
                int count = catalog.DeviceList != null ? catalog.DeviceList.Items.Count : 0;
                if (count > 0)
                {
                    return count;
                }
            }
            return DeviceRepository.CountChannels(deviceId);
        }

        private static object ToLogItem(DeviceCommEntry e)
        {
            return new
            {
                time = e.Time,
                direction = e.Direction,
                method = e.Method,
                cmdType = e.CmdType,
                summary = e.Summary
            };
        }
    }

    // ============================================================ 请求 DTO

    /// <summary>仅含设备编码的通用请求（状态/信息/重启/布防/撤防/报警复位）。</summary>
    public class DeviceIdRequestDto
    {
        public string Deviceid { get; set; }
    }

    /// <summary>设备配置查询请求。</summary>
    public class DeviceConfigQueryRequestDto
    {
        public string Deviceid { get; set; }
        public string ConfigType { get; set; }
    }

    /// <summary>设备配置下发请求（基本参数）。</summary>
    public class DeviceConfigSetRequestDto
    {
        public string Deviceid { get; set; }
        public string DevName { get; set; }
        public int Expiration { get; set; }
        public int HeartBeatInterval { get; set; }
        public int HeartBeatCount { get; set; }
    }

    /// <summary>设备通讯日志请求（limit 默认 100，上限 300）。</summary>
    public class DeviceCommLogRequestDto
    {
        public string Deviceid { get; set; }
        public int Limit { get; set; }
    }
}
