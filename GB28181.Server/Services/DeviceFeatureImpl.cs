using System;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Servers;
using GB28181.Sys.XML;
using Grpc.Core;
using Newtonsoft.Json;

namespace GB28181.Service.Protos.DeviceFeature
{
    /// <summary>
    /// 设备能力/控制服务的 gRPC 实现。
    /// <para>负责接口：DeviceStateQuery、DeviceInfoQuery、DeviceReboot、DeviceConfigQuery、DeviceConfigSet、GuardSet、GuardReset、AlarmReset。</para>
    /// <para>依赖门面：ISIPServiceDirector（取设备监控实例、读写设备异步上报缓存），最终经 SIPMonitorCore 以 SIP 下发/读取。</para>
    /// </summary>
    public class DeviceFeatureImpl : DeviceFeature.DeviceFeatureBase
    {
        private static ILog logger = LogManager.GetLogger("RpcServer");
        private ISIPServiceDirector _sipServiceDirector = null;

        /// <summary>状态等待上限（秒）。设备状态是异步上报的，超时即返回空结果，避免请求被永久挂住</summary>
        private const int StatusWaitSeconds = 10;

        public DeviceFeatureImpl(ISIPServiceDirector sipServiceDirector)
        {
            _sipServiceDirector = sipServiceDirector;
        }

        /// <summary>
        /// <para>接口：<c>DeviceFeature/DeviceStateQuery</c> —— 设备状态查询（REST: POST /v1/DeviceFeature/DeviceStateQuery）</para>
        /// <para>作用：下发设备状态查询，设备异步应答后从 DeviceStatuses 缓存读取。</para>
        /// <para>入参：deviceid 设备/通道编码。</para>
        /// <para>返回：DeviceStateQueryReply；最多等待 10 秒，超时返回空结果（DeviceStatus=null）。</para>
        /// </summary>
        public override Task<DeviceStateQueryReply> DeviceStateQuery(DeviceStateQueryRequest request, ServerCallContext context)
        {
            DeviceStatus _DeviceStatus = null;
            Instance instance = null;
            try
            {
                _sipServiceDirector.DeviceStateQuery(request.Deviceid);
                DateTime statusDeadline = DateTime.Now.AddSeconds(StatusWaitSeconds);
                while (_DeviceStatus == null && DateTime.Now < statusDeadline)
                {
                    foreach (DeviceStatus obj in _sipServiceDirector.DeviceStatuses.Values)
                    {
                        if (request.Deviceid.Equals(obj.DeviceID))
                        {
                            _DeviceStatus = obj;
                            break;
                        }
                    }
                    if (_DeviceStatus == null)
                    {
                        System.Threading.Thread.Sleep(500);
                    }
                }

                if (_DeviceStatus == null)
                {
                    logger.Warn("DeviceStateQuery 超时，未获取到设备状态: " + request.Deviceid);
                    // 不能返回空对象：调用方（控制台 / 集成方）只会看到 {}，无法区分「设备离线」
                    // 与「接口没工作」。这里按「未获取到状态」显式回一个 ERROR 状态的 Instance。
                    return Task.FromResult(new DeviceStateQueryReply
                    {
                        DeviceStatus = new Instance
                        {
                            DeviceID = request.Deviceid,
                            Result = "ERROR",
                            Online = "OFFLINE",
                            Reason = "未获取到设备状态：设备未注册 / 不可寻址，或 10 秒内未应答（可先调用 DeviceCatalogQuery 建立通道后重试）"
                        }
                    });
                }
                string json = JsonConvert.SerializeObject(_DeviceStatus)
                    .Replace("\"SN\":null", "\"SN\":0")
                    .Replace(":null", ":\"null\"");
                instance = JsonConvert.DeserializeObject<Instance>(json);
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC DeviceStateQuery: " + ex.Message);
            }
            return Task.FromResult(new DeviceStateQueryReply { DeviceStatus = instance });
        }

        /// <summary>
        /// <para>接口：<c>DeviceFeature/DeviceInfoQuery</c> —— 设备信息查询（REST: POST /v1/DeviceFeature/DeviceInfoQuery）</para>
        /// <para>作用：下发设备信息查询，设备异步上报结果（OnDeviceInfoReceived），这里下发查询后在超时内等待本次结果。</para>
        /// <para>入参：deviceid 设备/通道编码。</para>
        /// <para>返回：DeviceInfoQueryReply；设备未注册或不可寻址、或等待 10 秒超时未返回时 success=false 且 message 给出原因。</para>
        /// </summary>
        public override Task<DeviceInfoQueryReply> DeviceInfoQuery(DeviceInfoQueryRequest request, ServerCallContext context)
        {
            try
            {
                var monitor = _sipServiceDirector.GetTargetMonitorService(request.Deviceid);
                if (monitor == null)
                {
                    logger.Warn("DeviceInfoQuery: 设备未注册或不可寻址: " + request.Deviceid);
                    return Task.FromResult(new DeviceInfoQueryReply { Success = false, Message = "设备未注册或不可寻址: " + request.Deviceid });
                }

                // 与 SIPServiceDirector 的写入使用同一把锁，避免清缓存时与其写入竞争
                lock (_sipServiceDirector.DeviceInfos)
                {
                    _sipServiceDirector.DeviceInfos.Remove(request.Deviceid);
                }

                monitor.DeviceInfoQuery();

                DeviceInfo info = null;
                DateTime deadline = DateTime.Now.AddSeconds(StatusWaitSeconds);
                while (info == null && DateTime.Now < deadline)
                {
                    lock (_sipServiceDirector.DeviceInfos)
                    {
                        _sipServiceDirector.DeviceInfos.TryGetValue(request.Deviceid, out info);
                    }
                    if (info == null)
                    {
                        System.Threading.Thread.Sleep(500);
                    }
                }

                if (info == null)
                {
                    logger.Warn("DeviceInfoQuery 超时，未获取到设备信息: " + request.Deviceid);
                    return Task.FromResult(new DeviceInfoQueryReply { Success = false, Message = "等待设备返回设备信息超时" });
                }

                return Task.FromResult(new DeviceInfoQueryReply
                {
                    Success = true,
                    Message = "OK",
                    DeviceInfo = new DeviceInfoItem
                    {
                        DeviceID = info.DeviceID ?? string.Empty,
                        DeviceName = info.DeviceName ?? string.Empty,
                        Result = info.Result ?? string.Empty,
                        Manufacturer = info.Manufacturer ?? string.Empty,
                        Model = info.Model ?? string.Empty,
                        Firmware = info.Firmware ?? string.Empty,
                        Channel = info.Channel
                    }
                });
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC DeviceInfoQuery: " + ex.Message);
                return Task.FromResult(new DeviceInfoQueryReply { Success = false, Message = ex.Message });
            }
        }

        /// <summary>
        /// <para>接口：<c>DeviceFeature/DeviceReboot</c> —— 设备重启（REST: POST /v1/DeviceFeature/DeviceReboot）</para>
        /// <para>作用：向设备下发重启指令（Control/TeleBoot=Boot），仅下发不等待结果（立即返回）。</para>
        /// <para>入参：deviceid 设备/通道编码。</para>
        /// <para>返回：DeviceOpReply；success 表示指令是否已下发，设备未注册时 success=false 且 message 给出编码。</para>
        /// </summary>
        public override Task<DeviceOpReply> DeviceReboot(DeviceOpRequest request, ServerCallContext context)
        {
            return RunOnMonitor(request.Deviceid, "DeviceReboot", monitor => monitor.DeviceReboot());
        }

        /// <summary>
        /// <para>接口：<c>DeviceFeature/DeviceConfigQuery</c> —— 设备配置查询（REST: POST /v1/DeviceFeature/DeviceConfigQuery）</para>
        /// <para>作用：下发配置查询（CmdType=ConfigDownload，config_type 留空默认 BasicParam）；设备异步回传 ConfigDownload，这里等待并把配置内容以 JSON 文本返回。</para>
        /// <para>入参：deviceid 设备/通道编码；config_type 配置类型，留空默认 BasicParam。</para>
        /// <para>返回：DeviceConfigQueryReply；设备未注册或等待 10 秒超时未返回时 success=false，成功时 config_json 为配置 JSON 文本。</para>
        /// </summary>
        public override Task<DeviceConfigQueryReply> DeviceConfigQuery(DeviceConfigQueryRequest request, ServerCallContext context)
        {
            try
            {
                var monitor = _sipServiceDirector.GetTargetMonitorService(request.Deviceid);
                if (monitor == null)
                {
                    logger.Warn("DeviceConfigQuery: 设备未注册或不可寻址: " + request.Deviceid);
                    return Task.FromResult(new DeviceConfigQueryReply { Success = false, Message = "设备未注册或不可寻址: " + request.Deviceid });
                }

                string configType = string.IsNullOrEmpty(request.ConfigType) ? "BasicParam" : request.ConfigType;

                lock (_sipServiceDirector.DeviceConfigs)
                {
                    _sipServiceDirector.DeviceConfigs.Remove(request.Deviceid);
                }

                monitor.DeviceConfigQuery(configType);

                DeviceConfigDownload config = null;
                DateTime deadline = DateTime.Now.AddSeconds(StatusWaitSeconds);
                while (config == null && DateTime.Now < deadline)
                {
                    lock (_sipServiceDirector.DeviceConfigs)
                    {
                        _sipServiceDirector.DeviceConfigs.TryGetValue(request.Deviceid, out config);
                    }
                    if (config == null)
                    {
                        System.Threading.Thread.Sleep(500);
                    }
                }

                if (config == null)
                {
                    logger.Warn("DeviceConfigQuery 超时，未获取到设备配置: " + request.Deviceid);
                    return Task.FromResult(new DeviceConfigQueryReply { Success = false, Message = "等待设备返回配置超时" });
                }

                return Task.FromResult(new DeviceConfigQueryReply
                {
                    Success = true,
                    Message = "OK",
                    ConfigJson = JsonConvert.SerializeObject(config)
                });
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC DeviceConfigQuery: " + ex.Message);
                return Task.FromResult(new DeviceConfigQueryReply { Success = false, Message = ex.Message });
            }
        }

        /// <summary>
        /// <para>接口：<c>DeviceFeature/DeviceConfigSet</c> —— 设备配置下发（REST: POST /v1/DeviceFeature/DeviceConfigSet）</para>
        /// <para>作用：向设备下发基本参数配置（名称/注册有效期/心跳周期/心跳次数），仅下发不等待结果。</para>
        /// <para>入参：deviceid 设备/通道编码；dev_name 名称、expiration 注册有效期、heart_beat_interval 心跳周期、heart_beat_count 心跳次数。</para>
        /// <para>返回：DeviceOpReply；success 表示指令是否已下发，设备未注册时 success=false 且 message 给出编码。</para>
        /// </summary>
        public override Task<DeviceOpReply> DeviceConfigSet(DeviceConfigSetRequest request, ServerCallContext context)
        {
            return RunOnMonitor(request.Deviceid, "DeviceConfigSet",
                monitor => monitor.DeviceConfig(request.DevName, request.Expiration, request.HeartBeatInterval, request.HeartBeatCount));
        }

        /// <summary>
        /// <para>接口：<c>DeviceFeature/GuardSet</c> —— 布防（REST: POST /v1/DeviceFeature/GuardSet）</para>
        /// <para>作用：向设备下发布防指令（Control/GuardCmd=SetGuard），让设备进入布防状态（报警上报生效）。</para>
        /// <para>入参：deviceid 设备/通道编码。</para>
        /// <para>返回：DeviceOpReply；success 表示指令是否已下发，设备未注册时 success=false 且 message 给出编码。</para>
        /// </summary>
        public override Task<DeviceOpReply> GuardSet(DeviceOpRequest request, ServerCallContext context)
        {
            return RunOnMonitor(request.Deviceid, "GuardSet", monitor => monitor.DeviceControlSetGuard());
        }

        /// <summary>
        /// <para>接口：<c>DeviceFeature/GuardReset</c> —— 撤防（REST: POST /v1/DeviceFeature/GuardReset）</para>
        /// <para>作用：向设备下发撤防指令（Control/GuardCmd=ResetGuard），解除布防状态（停止报警上报）。</para>
        /// <para>入参：deviceid 设备/通道编码。</para>
        /// <para>返回：DeviceOpReply；success 表示指令是否已下发，设备未注册时 success=false 且 message 给出编码。</para>
        /// </summary>
        public override Task<DeviceOpReply> GuardReset(DeviceOpRequest request, ServerCallContext context)
        {
            return RunOnMonitor(request.Deviceid, "GuardReset", monitor => monitor.DeviceControlResetGuard());
        }

        /// <summary>
        /// <para>接口：<c>DeviceFeature/AlarmReset</c> —— 报警复位（REST: POST /v1/DeviceFeature/AlarmReset）</para>
        /// <para>作用：向设备下发报警复位指令（Control/AlarmCmd=ResetAlarm），清除设备当前报警状态。</para>
        /// <para>入参：deviceid 设备/通道编码。</para>
        /// <para>返回：DeviceOpReply；success 表示指令是否已下发，设备未注册时 success=false 且 message 给出编码。</para>
        /// </summary>
        public override Task<DeviceOpReply> AlarmReset(DeviceOpRequest request, ServerCallContext context)
        {
            return RunOnMonitor(request.Deviceid, "AlarmReset", monitor => monitor.DeviceControlResetAlarm());
        }

        /// <summary>统一的“取设备监控实例 → 下发指令”包装，含未注册校验与异常兜底</summary>
        private Task<DeviceOpReply> RunOnMonitor(string deviceid, string operation, Action<ISIPMonitorCore> action)
        {
            try
            {
                var monitor = _sipServiceDirector.GetTargetMonitorService(deviceid);
                if (monitor == null)
                {
                    logger.Warn(operation + ": 设备未注册或不可寻址: " + deviceid);
                    return Task.FromResult(new DeviceOpReply { Success = false, Message = "设备未注册或不可寻址: " + deviceid });
                }

                action(monitor);
                logger.Debug(operation + ": 指令已下发，device=" + deviceid);
                return Task.FromResult(new DeviceOpReply { Success = true, Message = "OK" });
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC " + operation + ": " + ex.Message);
                return Task.FromResult(new DeviceOpReply { Success = false, Message = ex.Message });
            }
        }

        /// <summary>
        /// <para>接口：<c>DeviceFeature/GetRegisteredDevices</c> —— 已注册设备列表（REST: POST /v1/DeviceFeature/GetRegisteredDevices）</para>
        /// <para>作用：把 SIP 层记录到的设备（REGISTER/心跳）返回给控制台，用来渲染「设备管理」列表。</para>
        /// <para>入参：无。</para>
        /// <para>返回：RegisteredDevicesReply；数据为内存态，服务重启后清空。</para>
        /// </summary>
        public override Task<RegisteredDevicesReply> GetRegisteredDevices(RegisteredDevicesRequest request, ServerCallContext context)
        {
            var reply = new RegisteredDevicesReply();
            try
            {
                foreach (var d in DeviceCommRegistry.Snapshot())
                {
                    reply.Devices.Add(new RegisteredDeviceItem
                    {
                        DeviceId = d.DeviceId,
                        RemoteEp = d.RemoteEP,
                        Online = d.Online,
                        LastRegister = d.LastRegister,
                        LastKeepalive = d.LastKeepalive,
                        LastMessage = d.LastMessage,
                        LogCount = d.LogCount,
                        ChannelCount = GetCachedChannelCount(d.DeviceId)
                    });
                }
                reply.Total = reply.Devices.Count;
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC GetRegisteredDevices: " + ex.Message);
            }
            return Task.FromResult(reply);
        }

        /// <summary>
        /// 取平台已缓存的设备目录通道数。目录只在设备查询/订阅过之后才有缓存，
        /// 未缓存时返回 0（页面显示「—」，不会为此阻塞或打扰设备）。
        /// </summary>
        private int GetCachedChannelCount(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId)) { return 0; }
            var catalogs = _sipServiceDirector.Catalogs;
            if (catalogs != null)
            {
                lock (catalogs)
                {
                    Catalog catalog;
                    if (catalogs.TryGetValue(deviceId, out catalog) && catalog != null)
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
                }
            }
            // 目录缓存是内存态（服务重启后为空）；回落到持久化表，控制台通道数不会突然变 0
            return GB28181.Server.Data.DeviceRepository.CountChannels(deviceId);
        }

        /// <summary>
        /// <para>接口：<c>DeviceFeature/DeviceCommLog</c> —— 设备通讯日志（REST: POST /v1/DeviceFeature/DeviceCommLog）</para>
        /// <para>作用：返回平台与该设备之间最近的 SIP 收发记录（注册/心跳/目录/点播指令等），新的在前。</para>
        /// <para>入参：deviceid 设备编码；limit 最多返回条数（默认 100，上限 300）。</para>
        /// <para>返回：DeviceCommLogReply。</para>
        /// </summary>
        public override Task<DeviceCommLogReply> DeviceCommLog(DeviceCommLogRequest request, ServerCallContext context)
        {
            var reply = new DeviceCommLogReply();
            try
            {
                foreach (var e in GB28181.Servers.DeviceCommRegistry.Query(request.Deviceid, request.Limit))
                {
                    reply.Items.Add(new DeviceCommLogItem
                    {
                        Time = e.Time,
                        Direction = e.Direction,
                        Method = e.Method,
                        CmdType = e.CmdType,
                        Summary = e.Summary
                    });
                }
                reply.Total = GB28181.Servers.DeviceCommRegistry.CountOf(request.Deviceid);

                if (reply.Items.Count == 0)
                {
                    // 内存日志重启即清空：回落到持久化的 SIP 追溯，控制台仍能看到历史。
                    // 只在内存为空时用，避免内存与库的条目重复。
                    foreach (var e in GB28181.Server.Data.DeviceRepository.QueryTrace(request.Deviceid, request.Limit))
                    {
                        reply.Items.Add(new DeviceCommLogItem
                        {
                            Time = e.Time,
                            Direction = e.Direction,
                            Method = e.Method,
                            CmdType = e.CmdType,
                            Summary = e.Summary
                        });
                    }
                    reply.Total = reply.Items.Count;
                }
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC DeviceCommLog: " + ex.Message);
            }
            return Task.FromResult(reply);
        }
    }
}
