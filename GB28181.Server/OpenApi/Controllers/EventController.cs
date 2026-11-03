using System;
using GB28181.Server.OpenApi.Models;
using GB28181.Servers;
using GB28181.Sys.XML;
using Microsoft.AspNetCore.Mvc;

namespace GB28181.Server.OpenApi.Controllers
{
    /// <summary>
    /// 事件/报警 RESTful 接口（/open/api/event/*）。
    /// 对应 gRPC 服务 DeviceEvent（DeviceEventImpl）：订阅类（报警/事件/移动位置）、拉取类（报警/语音广播/移动位置）、下发类（语音广播通知）。
    /// 业务逻辑与 DeviceEventImpl 保持一致：门面 ISIPServiceDirector 下发 SIP 指令或从内存上报队列逐条取。
    /// </summary>
    [ApiController]
    [Route("open/api/event")]
    public class EventController : ControllerBase
    {
        private readonly ISIPServiceDirector _sipServiceDirector;

        public EventController(ISIPServiceDirector sipServiceDirector)
        {
            _sipServiceDirector = sipServiceDirector;
        }

        /// <summary>报警订阅：向设备下发报警订阅（SIP SUBSCRIBE，Event=presence，报警优先级 1-4）。</summary>
        [HttpPost("alarm-subscribe")]
        public RespResultData AlarmSubscribe([FromBody] EventDeviceRequest req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
            {
                return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
            }
            // 报警订阅要靠设备注册时记录的对端地址下发，缺了它无法发请求
            var monitor = _sipServiceDirector.GetTargetMonitorService(req.Deviceid);
            if (monitor == null)
            {
                return RespResult.Faild("设备未注册或不可寻址: " + req.Deviceid, ResponseCode.NOT_FOUND);
            }
            if (monitor.RemoteEndPoint == null)
            {
                return RespResult.Faild("设备对端地址未知，无法下发报警订阅: " + req.Deviceid, ResponseCode.NOT_FOUND);
            }
            return RunOnMonitor(req.Deviceid, "AlarmSubscribe",
                m => m.DeviceAlarmSubscribe(m.RemoteEndPoint, req.Deviceid));
        }

        /// <summary>事件订阅：向设备下发事件订阅（SIP SUBSCRIBE，CommandType=Alarm，报警优先级 0-0）。</summary>
        [HttpPost("event-subscribe")]
        public RespResultData EventSubscribe([FromBody] EventDeviceRequest req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
            {
                return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
            }
            return RunOnMonitor(req.Deviceid, "EventSubscribe", monitor => monitor.DeviceEventSubscribe());
        }

        /// <summary>拉取一条报警上报：从服务端内存报警队列每次取一条；队列为空时 has_alarm=false。</summary>
        [HttpPost("alarm-notify")]
        public RespResultData AlarmNotify()
        {
            try
            {
                Alarm alarm = null;
                int pending = 0;
                lock (_sipServiceDirector.Alarms)
                {
                    if (_sipServiceDirector.Alarms.Count > 0)
                    {
                        alarm = _sipServiceDirector.Alarms.Dequeue();
                    }
                    pending = _sipServiceDirector.Alarms.Count;
                }

                if (alarm == null)
                {
                    return RespResult.Sucess(new { hasAlarm = false, pending = 0 });
                }
                return RespResult.Sucess(new
                {
                    hasAlarm = true,
                    pending,
                    alarm = new
                    {
                        deviceId = alarm.DeviceID ?? string.Empty,
                        sn = alarm.SN,
                        alarmPriority = alarm.AlarmPriority ?? string.Empty,
                        alarmMethod = alarm.AlarmMethod ?? string.Empty,
                        alarmTime = alarm.AlarmTime ?? string.Empty,
                        alarmDescription = alarm.AlarmDescription ?? string.Empty,
                        longitude = alarm.Longitude,
                        latitude = alarm.Latitude,
                        alarmType = alarm.InfoEx == null ? string.Empty : (alarm.InfoEx.AlarmType ?? string.Empty)
                    }
                });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>拉取一条语音广播通知：从服务端内存语音广播队列每次取一条。</summary>
        [HttpPost("voice-broadcast-notify")]
        public RespResultData VoiceBroadcastNotify()
        {
            try
            {
                VoiceBroadcastNotify item = null;
                int pending = 0;
                lock (_sipServiceDirector.VoiceBroadcasts)
                {
                    if (_sipServiceDirector.VoiceBroadcasts.Count > 0)
                    {
                        item = _sipServiceDirector.VoiceBroadcasts.Dequeue();
                    }
                    pending = _sipServiceDirector.VoiceBroadcasts.Count;
                }

                if (item == null)
                {
                    return RespResult.Sucess(new { hasItem = false, pending = 0 });
                }
                return RespResult.Sucess(new
                {
                    hasItem = true,
                    pending,
                    sn = item.SN,
                    sourceId = item.SourceID ?? string.Empty,
                    targetId = item.TargetID ?? string.Empty
                });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>移动位置订阅/取消订阅：is_stop=true 时 Interval=0 表示取消订阅。</summary>
        [HttpPost("mobile-position-subscribe")]
        public RespResultData MobilePositionSubscribe([FromBody] EventMobilePositionRequest req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
            {
                return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
            }
            return RunOnMonitor(req.Deviceid, "MobilePositionSubscribe",
                monitor => monitor.MobilePositionQueryRequest(req.Interval, req.IsStop));
        }

        /// <summary>拉取一条移动位置上报：从服务端内存移动位置队列每次取一条。</summary>
        [HttpPost("mobile-position-notify")]
        public RespResultData MobilePositionNotify()
        {
            try
            {
                MobilePositionNotify position = null;
                int pending = 0;
                lock (_sipServiceDirector.MobilePositions)
                {
                    if (_sipServiceDirector.MobilePositions.Count > 0)
                    {
                        position = _sipServiceDirector.MobilePositions.Dequeue();
                    }
                    pending = _sipServiceDirector.MobilePositions.Count;
                }

                if (position == null)
                {
                    return RespResult.Sucess(new { hasItem = false, pending = 0 });
                }
                return RespResult.Sucess(new
                {
                    hasItem = true,
                    pending,
                    sn = position.SN,
                    deviceId = position.DeviceID ?? string.Empty,
                    time = position.Time ?? string.Empty,
                    longitude = position.Longitude,
                    latitude = position.Latitude,
                    speed = position.Speed,
                    direction = position.Direction,
                    altitude = position.Altitude
                });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>语音广播通知下发：向设备下发语音广播通知（CmdType=Broadcast），平台只负责这条信令。</summary>
        [HttpPost("audio-publish-notify")]
        public RespResultData AudioPublishNotify([FromBody] EventDeviceRequest req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
            {
                return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
            }
            return RunOnMonitor(req.Deviceid, "AudioPublishNotify", monitor => monitor.AudioPublishNotify());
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
    }

    // ============================================================ 请求 DTO

    /// <summary>仅含设备编码的通用事件请求。</summary>
    public class EventDeviceRequest
    {
        public string Deviceid { get; set; }
    }

    /// <summary>移动位置订阅请求（interval 上报周期秒，is_stop=true 取消订阅）。</summary>
    public class EventMobilePositionRequest
    {
        public string Deviceid { get; set; }
        public int Interval { get; set; }
        public bool IsStop { get; set; }
    }
}
