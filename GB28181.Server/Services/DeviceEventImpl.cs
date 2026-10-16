using System;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Servers;
using GB28181.Sys.XML;
using Grpc.Core;

namespace GB28181.Service.Protos.DeviceEvent
{
    public class DeviceEventImpl : DeviceEvent.DeviceEventBase
    {
        private static ILog logger = LogManager.GetLogger("RpcServer");
        private ISIPServiceDirector _sipServiceDirector = null;

        public DeviceEventImpl(ISIPServiceDirector sipServiceDirector)
        {
            _sipServiceDirector = sipServiceDirector;
        }

        /// <summary>
        /// 报警订阅：让设备把报警上报到本平台。
        /// 设备端点是注册时记录的 RemoteEndPoint（与 MessageHub 的处理方式一致）。
        /// </summary>
        public override Task<DeviceEventOpReply> AlarmSubscribe(DeviceEventRequest request, ServerCallContext context)
        {
            // 报警订阅要靠设备注册时记录的对端地址下发，缺了它无法发请求
            var monitor = _sipServiceDirector.GetTargetMonitorService(request.Deviceid);
            if (monitor == null)
            {
                logger.Warn("AlarmSubscribe: 设备未注册或不可寻址: " + request.Deviceid);
                return Task.FromResult(new DeviceEventOpReply { Success = false, Message = "设备未注册或不可寻址: " + request.Deviceid });
            }
            if (monitor.RemoteEndPoint == null)
            {
                logger.Warn("AlarmSubscribe: 设备对端地址未知: " + request.Deviceid);
                return Task.FromResult(new DeviceEventOpReply { Success = false, Message = "设备对端地址未知，无法下发报警订阅: " + request.Deviceid });
            }

            return RunOnMonitor(request.Deviceid, "AlarmSubscribe",
                m => m.DeviceAlarmSubscribe(m.RemoteEndPoint, request.Deviceid));
        }

        /// <summary>事件订阅（设备事件）</summary>
        public override Task<DeviceEventOpReply> EventSubscribe(DeviceEventRequest request, ServerCallContext context)
        {
            return RunOnMonitor(request.Deviceid, "EventSubscribe", monitor => monitor.DeviceEventSubscribe());
        }

        /// <summary>移动设备位置数据订阅 / 取消订阅</summary>
        public override Task<DeviceEventOpReply> MobilePositionSubscribe(MobilePositionRequest request, ServerCallContext context)
        {
            return RunOnMonitor(request.Deviceid, "MobilePositionSubscribe",
                monitor => monitor.MobilePositionQueryRequest(request.Interval, request.IsStop));
        }

        /// <summary>
        /// 语音广播通知下发：平台通知设备做语音输出（对应 WinTool 的「语音广播通知」）。
        /// 真正的音频采集与传输在设备/流媒体侧，平台只负责这条信令。
        /// </summary>
        public override Task<DeviceEventOpReply> AudioPublishNotify(DeviceEventRequest request, ServerCallContext context)
        {
            return RunOnMonitor(request.Deviceid, "AudioPublishNotify", monitor => monitor.AudioPublishNotify());
        }

        /// <summary>
        /// 拉取一条报警上报。设备上报的报警在 SIPServiceDirector 里排队
        /// （订阅 OnAlarmReceived 入队），这里逐条取走，队列空时 has_alarm=false。
        /// </summary>
        public override Task<AlarmNotifyReply> AlarmNotify(AlarmNotifyRequest request, ServerCallContext context)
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
                    return Task.FromResult(new AlarmNotifyReply { HasAlarm = false, Pending = 0 });
                }

                return Task.FromResult(new AlarmNotifyReply
                {
                    HasAlarm = true,
                    Pending = pending,
                    Alarm = new AlarmItem
                    {
                        DeviceID = alarm.DeviceID ?? string.Empty,
                        SN = alarm.SN,
                        AlarmPriority = alarm.AlarmPriority ?? string.Empty,
                        AlarmMethod = alarm.AlarmMethod ?? string.Empty,
                        AlarmTime = alarm.AlarmTime ?? string.Empty,
                        AlarmDescription = alarm.AlarmDescription ?? string.Empty,
                        Longitude = alarm.Longitude,
                        Latitude = alarm.Latitude,
                        AlarmType = alarm.InfoEx == null ? string.Empty : (alarm.InfoEx.AlarmType ?? string.Empty)
                    }
                });
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC AlarmNotify: " + ex.Message);
                return Task.FromResult(new AlarmNotifyReply { HasAlarm = false });
            }
        }

        /// <summary>拉取一条语音广播通知（队列式）</summary>
        public override Task<VoiceBroadcastNotifyReply> VoiceBroadcastNotify(VoiceBroadcastNotifyRequest request, ServerCallContext context)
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
                    return Task.FromResult(new VoiceBroadcastNotifyReply { HasItem = false, Pending = 0 });
                }

                return Task.FromResult(new VoiceBroadcastNotifyReply
                {
                    HasItem = true,
                    Pending = pending,
                    SN = item.SN,
                    SourceID = item.SourceID ?? string.Empty,
                    TargetID = item.TargetID ?? string.Empty
                });
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC VoiceBroadcastNotify: " + ex.Message);
                return Task.FromResult(new VoiceBroadcastNotifyReply { HasItem = false });
            }
        }

        /// <summary>拉取一条移动设备位置上报（队列式，设备按订阅周期上报）</summary>
        public override Task<MobilePositionNotifyReply> MobilePositionNotify(MobilePositionNotifyRequest request, ServerCallContext context)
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
                    return Task.FromResult(new MobilePositionNotifyReply { HasItem = false, Pending = 0 });
                }

                return Task.FromResult(new MobilePositionNotifyReply
                {
                    HasItem = true,
                    Pending = pending,
                    SN = position.SN,
                    DeviceID = position.DeviceID ?? string.Empty,
                    Time = position.Time ?? string.Empty,
                    Longitude = position.Longitude,
                    Latitude = position.Latitude,
                    Speed = position.Speed,
                    Direction = position.Direction,
                    Altitude = position.Altitude
                });
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC MobilePositionNotify: " + ex.Message);
                return Task.FromResult(new MobilePositionNotifyReply { HasItem = false });
            }
        }

        /// <summary>统一的“取设备监控实例 → 下发指令”包装，含未注册校验与异常兜底</summary>
        private Task<DeviceEventOpReply> RunOnMonitor(string deviceid, string operation, Action<ISIPMonitorCore> action)
        {
            try
            {
                var monitor = _sipServiceDirector.GetTargetMonitorService(deviceid);
                if (monitor == null)
                {
                    logger.Warn(operation + ": 设备未注册或不可寻址: " + deviceid);
                    return Task.FromResult(new DeviceEventOpReply { Success = false, Message = "设备未注册或不可寻址: " + deviceid });
                }

                action(monitor);
                logger.Debug(operation + ": 指令已下发，device=" + deviceid);
                return Task.FromResult(new DeviceEventOpReply { Success = true, Message = "OK" });
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC " + operation + ": " + ex.Message);
                return Task.FromResult(new DeviceEventOpReply { Success = false, Message = ex.Message });
            }
        }
    }
}
