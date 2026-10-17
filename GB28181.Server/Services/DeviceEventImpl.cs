using System;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Servers;
using GB28181.Sys.XML;
using Grpc.Core;

namespace GB28181.Service.Protos.DeviceEvent
{
    /// <summary>
    /// 事件/报警服务的 gRPC 实现。
    /// <para>负责接口：订阅类 AlarmSubscribe、EventSubscribe、MobilePositionSubscribe；拉取类 AlarmNotify、VoiceBroadcastNotify、MobilePositionNotify；下发类 AudioPublishNotify。</para>
    /// <para>依赖门面：ISIPServiceDirector（取设备监控实例、读取设备上报的内存队列），最终经 SIPMonitorCore 以 SIP 下发或从队列取数据。</para>
    /// </summary>
    public class DeviceEventImpl : DeviceEvent.DeviceEventBase
    {
        private static ILog logger = LogManager.GetLogger("RpcServer");
        private ISIPServiceDirector _sipServiceDirector = null;

        public DeviceEventImpl(ISIPServiceDirector sipServiceDirector)
        {
            _sipServiceDirector = sipServiceDirector;
        }

        /// <summary>
        /// <para>接口：<c>DeviceEvent/AlarmSubscribe</c> —— 报警订阅（REST: POST /v1/DeviceEvent/AlarmSubscribe）</para>
        /// <para>作用：向设备下发报警订阅（SIP SUBSCRIBE，Event=presence，报警优先级 1-4），让设备把报警上报到本平台。</para>
        /// <para>入参：deviceid 设备/通道编码。设备端点是注册时记录的 RemoteEndPoint（与 MessageHub 的处理方式一致）。</para>
        /// <para>返回：DeviceEventOpReply；success 表示是否已下发，设备未注册或对端地址未知时 success=false 且 message 给出原因。</para>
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

        /// <summary>
        /// <para>接口：<c>DeviceEvent/EventSubscribe</c> —— 事件订阅（REST: POST /v1/DeviceEvent/EventSubscribe）</para>
        /// <para>作用：向设备下发事件订阅（SIP SUBSCRIBE，CommandType=Alarm，报警优先级 0-0），订阅设备事件（如移动侦测、视频遮挡等）。</para>
        /// <para>入参：deviceid 设备/通道编码。</para>
        /// <para>返回：DeviceEventOpReply；success 表示是否已下发，设备未注册时 success=false 且 message 给出编码。</para>
        /// </summary>
        public override Task<DeviceEventOpReply> EventSubscribe(DeviceEventRequest request, ServerCallContext context)
        {
            return RunOnMonitor(request.Deviceid, "EventSubscribe", monitor => monitor.DeviceEventSubscribe());
        }

        /// <summary>
        /// <para>接口：<c>DeviceEvent/MobilePositionSubscribe</c> —— 移动位置订阅/取消订阅（REST: POST /v1/DeviceEvent/MobilePositionSubscribe）</para>
        /// <para>作用：向设备下发移动位置订阅或取消订阅（CmdType=MobilePosition），is_stop=true 时 Interval=0 表示取消订阅。</para>
        /// <para>入参：deviceid 设备/通道编码；interval 上报周期（秒，0 用设备默认，实际默认 10）；is_stop true=取消订阅。</para>
        /// <para>返回：DeviceEventOpReply；success 表示是否已下发，设备未注册时 success=false 且 message 给出编码。</para>
        /// </summary>
        public override Task<DeviceEventOpReply> MobilePositionSubscribe(MobilePositionRequest request, ServerCallContext context)
        {
            return RunOnMonitor(request.Deviceid, "MobilePositionSubscribe",
                monitor => monitor.MobilePositionQueryRequest(request.Interval, request.IsStop));
        }

        /// <summary>
        /// <para>接口：<c>DeviceEvent/AudioPublishNotify</c> —— 语音广播通知下发（REST: POST /v1/DeviceEvent/AudioPublishNotify）</para>
        /// <para>作用：向设备下发语音广播通知（CmdType=Broadcast），平台通知设备做语音输出（对应 WinTool 的「语音广播通知」）。</para>
        /// <para>入参：deviceid 设备/通道编码。真正的音频采集与传输在设备/流媒体侧，平台只负责这条信令。</para>
        /// <para>返回：DeviceEventOpReply；success 表示是否已下发，设备未注册时 success=false 且 message 给出编码。</para>
        /// </summary>
        public override Task<DeviceEventOpReply> AudioPublishNotify(DeviceEventRequest request, ServerCallContext context)
        {
            return RunOnMonitor(request.Deviceid, "AudioPublishNotify", monitor => monitor.AudioPublishNotify());
        }

        /// <summary>
        /// <para>接口：<c>DeviceEvent/AlarmNotify</c> —— 拉取一条报警上报（REST: POST /v1/DeviceEvent/AlarmNotify）</para>
        /// <para>作用：从服务端内存报警队列每次取一条（设备上报的报警在 SIPServiceDirector 里排队，订阅 OnAlarmReceived 入队）；队列为空时返回空对象（has_alarm=false）；队列上限 200 条（超出丢弃最旧），重启即清空。</para>
        /// <para>入参：无。</para>
        /// <para>返回：AlarmNotifyReply；has_alarm 是否取到、alarm 报警内容、pending 队列剩余数量。</para>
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

        /// <summary>
        /// <para>接口：<c>DeviceEvent/VoiceBroadcastNotify</c> —— 拉取一条语音广播通知（REST: POST /v1/DeviceEvent/VoiceBroadcastNotify）</para>
        /// <para>作用：从服务端内存语音广播队列每次取一条；队列为空时返回空对象（has_item=false）；队列上限 200 条（超出丢弃最旧），重启即清空。</para>
        /// <para>入参：无。</para>
        /// <para>返回：VoiceBroadcastNotifyReply；has_item 是否取到、SourceID/TargetID、pending 队列剩余数量。</para>
        /// </summary>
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

        /// <summary>
        /// <para>接口：<c>DeviceEvent/MobilePositionNotify</c> —— 拉取一条移动位置上报（REST: POST /v1/DeviceEvent/MobilePositionNotify）</para>
        /// <para>作用：从服务端内存移动位置队列每次取一条（设备按订阅周期上报）；队列为空时返回空对象（has_item=false）；队列上限 200 条（超出丢弃最旧），重启即清空。</para>
        /// <para>入参：无。</para>
        /// <para>返回：MobilePositionNotifyReply；has_item 是否取到、位置字段、pending 队列剩余数量。</para>
        /// </summary>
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
