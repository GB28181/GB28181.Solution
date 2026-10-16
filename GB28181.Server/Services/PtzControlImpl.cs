using System;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Servers;
using GB28181.Servers.SIPMonitor;
using GB28181.Sys.XML;
using Grpc.Core;

namespace GB28181.Service.Protos.Ptz
{
    public class PtzControlImpl : PtzControl.PtzControlBase
    {
        private static ILog logger = LogManager.GetLogger("RpcServer");
        private ISIPServiceDirector _sipServiceDirector = null;

        /// <summary>异步上报类查询（预置位查询）的等待上限（秒）</summary>
        private const int QueryWaitSeconds = 10;

        public PtzControlImpl(ISIPServiceDirector sipServiceDirector)
        {
            _sipServiceDirector = sipServiceDirector;
        }

        public override Task<PtzDirectReply> PtzDirect(PtzDirectRequest request, ServerCallContext context)
        {
            string msg = "OK";
            try
            {
                // 未注册的设备无法下发指令：原实现会静默返回 OK，调用方无法察觉失败
                if (_sipServiceDirector.GetTargetMonitorService(request.Deviceid) == null)
                {
                    logger.Warn("PtzDirect: 设备未注册或不可寻址: " + request.Deviceid);
                    return Task.FromResult(new PtzDirectReply
                    {
                        Message = "设备未注册或不可寻址: " + request.Deviceid
                    });
                }

                // protobuf 的 message 字段可能为 null（调用方未传 xyz）
                if (request.Xyz == null)
                {
                    logger.Warn("PtzDirect: 缺少 xyz 参数");
                    return Task.FromResult(new PtzDirectReply { Message = "缺少 xyz 参数" });
                }

                if (request.Xyz.X == 0 && request.Xyz.Y == 4 && request.Xyz.Z == 0)
                {
                    logger.Debug("PtzDirect: Up");
                    _sipServiceDirector.PtzControl(PTZCommand.Up, request.Speed * 50, request.Deviceid);
                }
                else if (request.Xyz.X == 0 && request.Xyz.Y == -4 && request.Xyz.Z == 0)
                {
                    logger.Debug("PtzDirect: Down");
                    _sipServiceDirector.PtzControl(PTZCommand.Down, request.Speed * 50, request.Deviceid);
                }
                else if (request.Xyz.X == 4 && request.Xyz.Y == 0 && request.Xyz.Z == 0)
                {
                    logger.Debug("PtzDirect: Left");
                    _sipServiceDirector.PtzControl(PTZCommand.Left, request.Speed * 50, request.Deviceid);
                }
                else if (request.Xyz.X == -4 && request.Xyz.Y == 0 && request.Xyz.Z == 0)
                {
                    logger.Debug("PtzDirect: Right");
                    _sipServiceDirector.PtzControl(PTZCommand.Right, request.Speed * 50, request.Deviceid);
                }
                else if (request.Xyz.X == 0 && request.Xyz.Y == 0 && request.Xyz.Z == 4)
                {
                    logger.Debug("PtzDirect: Zoom1");
                    _sipServiceDirector.PtzControl(PTZCommand.Zoom1, 2, request.Deviceid);
                }
                else if (request.Xyz.X == 0 && request.Xyz.Y == 0 && request.Xyz.Z == -4)
                {
                    logger.Debug("PtzDirect: Zoom2");
                    _sipServiceDirector.PtzControl(PTZCommand.Zoom2, 2, request.Deviceid);
                }
                else
                {
                    logger.Debug("PtzDirect: Stop");
                    _sipServiceDirector.PtzControl(PTZCommand.Stop, request.Speed * 50, request.Deviceid);
                }
            }
            catch (Exception ex)
            {
                msg = ex.Message;
                logger.Error("Exception GRPC PtzDirect: " + ex.Message);
            }
            return Task.FromResult(new PtzDirectReply { Message = msg });
        }

        /// <summary>
        /// 云台命令：方向 / 变倍 / 聚焦 / 光圈 / 预置位设置调用删除 / 停止。
        /// 说明：服务端 PTZMonitorCore 把第二个参数当作设备命令码里的“速度位”使用
        /// （见 SIPMonitorCore 的 PTZ 命令码拼装），因此这里按命令类型分别换算：
        ///  - 方向类：speed * 50（与 PtzDirect 保持一致）
        ///  - 变倍类：speed（后端会 &lt;&lt; 4，取值 1~15）
        ///  - 聚焦/光圈类：speed 原值
        ///  - 预置位类：使用 preset 编号（后端原样写入命令码）
        /// </summary>
        public override Task<PtzCommandReply> PtzCommand(PtzCommandRequest request, ServerCallContext context)
        {
            try
            {
                if (_sipServiceDirector.GetTargetMonitorService(request.Deviceid) == null)
                {
                    logger.Warn("PtzCommand: 设备未注册或不可寻址: " + request.Deviceid);
                    return Task.FromResult(Fail("设备未注册或不可寻址: " + request.Deviceid));
                }

                PTZCommand command;
                if (!TryMapCommand(request.Command, out command))
                {
                    logger.Warn("PtzCommand: 不支持的命令类型: " + request.Command);
                    return Task.FromResult(Fail("不支持的命令类型: " + request.Command));
                }

                int speed = request.Speed <= 0 ? 3 : request.Speed;
                int arg;
                switch (command)
                {
                    case PTZCommand.SetPreset:
                    case PTZCommand.GetPreset:
                    case PTZCommand.RemovePreset:
                        if (request.Preset <= 0)
                        {
                            return Task.FromResult(Fail("预置位编号必须大于 0"));
                        }
                        arg = request.Preset;
                        break;
                    case PTZCommand.Zoom1:
                    case PTZCommand.Zoom2:
                        // 后端把该值左移 4 位写入命令码，必须落在 1~15
                        arg = speed > 15 ? 15 : speed;
                        break;
                    case PTZCommand.Focus1:
                    case PTZCommand.Focus2:
                    case PTZCommand.Iris1:
                    case PTZCommand.Iris2:
                        arg = speed;
                        break;
                    default:
                        arg = speed * 50;
                        break;
                }

                logger.Debug("PtzCommand: " + command + ", device=" + request.Deviceid + ", arg=" + arg);
                _sipServiceDirector.PtzControl(command, arg, request.Deviceid);
                return Task.FromResult(new PtzCommandReply { Success = true, Message = "OK" });
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC PtzCommand: " + ex.Message);
                return Task.FromResult(Fail(ex.Message));
            }
        }

        /// <summary>
        /// 预置位查询：设备是异步上报结果的（OnPresetQueryReceived），
        /// 这里先清掉旧缓存再下发查询，并在超时内等待本次结果。
        /// </summary>
        public override Task<PresetQueryReply> PresetQuery(PresetQueryRequest request, ServerCallContext context)
        {
            try
            {
                var monitor = _sipServiceDirector.GetTargetMonitorService(request.Deviceid);
                if (monitor == null)
                {
                    logger.Warn("PresetQuery: 设备未注册或不可寻址: " + request.Deviceid);
                    return Task.FromResult(new PresetQueryReply { Success = false, Message = "设备未注册或不可寻址: " + request.Deviceid });
                }

                // 与 SIPServiceDirector 的写入使用同一把锁，避免清缓存时与其写入竞争
                lock (_sipServiceDirector.PresetInfos)
                {
                    _sipServiceDirector.PresetInfos.Remove(request.Deviceid);
                }

                monitor.DevicePresetQuery();

                PresetInfo presetInfo = null;
                DateTime deadline = DateTime.Now.AddSeconds(QueryWaitSeconds);
                while (presetInfo == null && DateTime.Now < deadline)
                {
                    lock (_sipServiceDirector.PresetInfos)
                    {
                        _sipServiceDirector.PresetInfos.TryGetValue(request.Deviceid, out presetInfo);
                    }
                    if (presetInfo == null)
                    {
                        System.Threading.Thread.Sleep(500);
                    }
                }

                if (presetInfo == null)
                {
                    logger.Warn("PresetQuery 超时，未获取到预置位: " + request.Deviceid);
                    return Task.FromResult(new PresetQueryReply { Success = false, Message = "等待设备返回预置位超时" });
                }

                var reply = new PresetQueryReply { Success = true, Message = "OK" };
                if (presetInfo.PresetList != null)
                {
                    foreach (var value in presetInfo.PresetList)
                    {
                        if (value == null || value.Items == null)
                        {
                            continue;
                        }
                        foreach (var item in value.Items)
                        {
                            if (item == null)
                            {
                                continue;
                            }
                            reply.Presets.Add(new PresetItem
                            {
                                PresetId = item.PresetID ?? string.Empty,
                                PresetName = item.PresetName ?? string.Empty
                            });
                        }
                    }
                }
                return Task.FromResult(reply);
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC PresetQuery: " + ex.Message);
                return Task.FromResult(new PresetQueryReply { Success = false, Message = ex.Message });
            }
        }

        /// <summary>看守位开 / 关</summary>
        public override Task<PtzCommandReply> HomePosition(HomePositionRequest request, ServerCallContext context)
        {
            return RunOnMonitor(request.Deviceid, "HomePosition", monitor => monitor.HomePositionControl(request.Enabled));
        }

        /// <summary>拉框放大 / 缩小</summary>
        public override Task<PtzCommandReply> DragZoom(DragZoomRequest request, ServerCallContext context)
        {
            var zoom = new DragZoomSet
            {
                Length = request.Length,
                Width = request.Width,
                MidPointX = request.MidPointX,
                MidPointY = request.MidPointY,
                LengthX = request.LengthX,
                LengthY = request.LengthY
            };
            return RunOnMonitor(request.Deviceid, "DragZoom", monitor => monitor.DragZoomContrl(zoom, request.ZoomIn));
        }

        /// <summary>关键帧请求</summary>
        public override Task<PtzCommandReply> KeyFrame(KeyFrameRequest request, ServerCallContext context)
        {
            return RunOnMonitor(request.Deviceid, "KeyFrame", monitor => monitor.MakeKeyFrameRequest());
        }

        /// <summary>统一的“取设备监控实例 → 下发指令”包装，含未注册校验与异常兜底</summary>
        private Task<PtzCommandReply> RunOnMonitor(string deviceid, string operation, Action<ISIPMonitorCore> action)
        {
            try
            {
                var monitor = _sipServiceDirector.GetTargetMonitorService(deviceid);
                if (monitor == null)
                {
                    logger.Warn(operation + ": 设备未注册或不可寻址: " + deviceid);
                    return Task.FromResult(Fail("设备未注册或不可寻址: " + deviceid));
                }

                action(monitor);
                logger.Debug(operation + ": 指令已下发，device=" + deviceid);
                return Task.FromResult(new PtzCommandReply { Success = true, Message = "OK" });
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC " + operation + ": " + ex.Message);
                return Task.FromResult(Fail(ex.Message));
            }
        }

        private static PtzCommandReply Fail(string message)
        {
            return new PtzCommandReply { Success = false, Message = message };
        }

        /// <summary>
        /// 命令名 → 后端 PTZCommand 枚举。
        /// 支持 "PtzUp" / "Up" / "up" 三种写法（大小写不敏感，可省略 Ptz 前缀），
        /// 也兼容直接传枚举数字（如 "2"）。
        /// </summary>
        private static bool TryMapCommand(string name, out PTZCommand command)
        {
            command = PTZCommand.Stop;
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            string key = name.Trim();
            if (key.StartsWith("Ptz", StringComparison.OrdinalIgnoreCase))
            {
                key = key.Substring(3);
            }

            switch (key.ToLowerInvariant())
            {
                case "stop": command = PTZCommand.Stop; return true;
                case "up": command = PTZCommand.Up; return true;
                case "upleft": command = PTZCommand.UpLeft; return true;
                case "upright": command = PTZCommand.UpRight; return true;
                case "down": command = PTZCommand.Down; return true;
                case "downleft": command = PTZCommand.DownLeft; return true;
                case "downright": command = PTZCommand.DownRight; return true;
                case "left": command = PTZCommand.Left; return true;
                case "right": command = PTZCommand.Right; return true;
                case "focus1":
                case "focusnear": command = PTZCommand.Focus1; return true;
                case "focus2":
                case "focusfar": command = PTZCommand.Focus2; return true;
                case "zoom1":
                case "zoomin": command = PTZCommand.Zoom1; return true;
                case "zoom2":
                case "zoomout": command = PTZCommand.Zoom2; return true;
                case "iris1":
                case "irisopen": command = PTZCommand.Iris1; return true;
                case "iris2":
                case "irisclose": command = PTZCommand.Iris2; return true;
                case "setpreset": command = PTZCommand.SetPreset; return true;
                case "getpreset":
                case "callpreset": command = PTZCommand.GetPreset; return true;
                case "removepreset":
                case "deletepreset": command = PTZCommand.RemovePreset; return true;
                default:
                    int num;
                    if (int.TryParse(key, out num) && Enum.IsDefined(typeof(PTZCommand), num))
                    {
                        command = (PTZCommand)num;
                        return true;
                    }
                    return false;
            }
        }
    }
}
