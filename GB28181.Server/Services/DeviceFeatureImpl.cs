using System;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Servers;
using GB28181.Sys.XML;
using Grpc.Core;
using Newtonsoft.Json;

namespace GB28181.Service.Protos.DeviceFeature
{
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
                    return Task.FromResult(new DeviceStateQueryReply());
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
        /// 设备信息查询。设备是异步上报结果的（OnDeviceInfoReceived），
        /// 这里下发查询后在超时内等待本次结果。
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

        /// <summary>设备重启</summary>
        public override Task<DeviceOpReply> DeviceReboot(DeviceOpRequest request, ServerCallContext context)
        {
            return RunOnMonitor(request.Deviceid, "DeviceReboot", monitor => monitor.DeviceReboot());
        }

        /// <summary>
        /// 设备配置查询。设备异步回传 ConfigDownload，这里等待并把配置内容以 JSON 文本返回。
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

        /// <summary>设备配置下发（基本参数：名称/注册有效期/心跳周期/心跳次数）</summary>
        public override Task<DeviceOpReply> DeviceConfigSet(DeviceConfigSetRequest request, ServerCallContext context)
        {
            return RunOnMonitor(request.Deviceid, "DeviceConfigSet",
                monitor => monitor.DeviceConfig(request.DevName, request.Expiration, request.HeartBeatInterval, request.HeartBeatCount));
        }

        /// <summary>布防</summary>
        public override Task<DeviceOpReply> GuardSet(DeviceOpRequest request, ServerCallContext context)
        {
            return RunOnMonitor(request.Deviceid, "GuardSet", monitor => monitor.DeviceControlSetGuard());
        }

        /// <summary>撤防</summary>
        public override Task<DeviceOpReply> GuardReset(DeviceOpRequest request, ServerCallContext context)
        {
            return RunOnMonitor(request.Deviceid, "GuardReset", monitor => monitor.DeviceControlResetGuard());
        }

        /// <summary>报警复位</summary>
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
    }
}
