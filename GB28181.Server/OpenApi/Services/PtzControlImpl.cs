using System;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Servers;
using GB28181.Servers.SIPMonitor;
using GB28181.Sys.XML;
using Grpc.Core;

namespace GB28181.Service.Protos.Ptz
{
    /// <summary>
    /// <para>实现接口：<c>PtzControl</c> 全部 6 个 RPC —— PtzDirect、PtzCommand、PresetQuery、HomePosition、DragZoom、KeyFrame（REST: POST /v1/PtzControl/{Method}）。</para>
    /// <para>依赖门面：<c>ISIPServiceDirector</c>（构造注入），通过它取设备监控实例 <c>ISIPMonitorCore</c> 并下发云台指令。</para>
    /// <para>共同实现：HomePosition / DragZoom / KeyFrame 共用私有辅助方法 <c>RunOnMonitor</c>（含未注册校验、异常兜底与统一失败返回）；PtzDirect / PtzCommand / PresetQuery 各自实现自己的参数校验与换算。</para>
    /// </summary>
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

        /// <summary>
        /// <para>接口：<c>PtzControl/PtzDirect</c> —— 方向 / 变倍控制（xyz 分量，兼容既有调用方）(REST: POST /v1/PtzControl/PtzDirect)</para>
        /// <para>作用：按 xyz 分量下发云台指令：Y=+4 上、Y=-4 下、X=+4 左、X=-4 右、Z=+4 变倍放大、Z=-4 变倍缩小，其余组合按停止（Stop）处理。</para>
        /// <para>入参：deviceid 设备 / 通道编码；xyz 分量对象（不可为空）；speed 速度（方向类后端 ×50，变倍类固定用 2）。</para>
        /// <para>返回：PtzDirectReply —— message=OK 表示已下发；设备未注册或缺少 xyz 参数时返回对应错误说明（message 非 OK）。</para>
        /// </summary>
        public override Task<PtzDirectReply> PtzDirect(PtzDirectRequest request, ServerCallContext context)
        {
            string msg = "OK";
            try
            {
                // 未注册的设备无法下发指令：原实现会静默返回 OK，调用方无法察觉失败
                string error;
                if (GetOnlineMonitor(request.Deviceid, "PtzDirect", out error) == null)
                {
                    return Task.FromResult(new PtzDirectReply { Message = error });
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
        /// <para>接口：<c>PtzControl/PtzCommand</c> —— 云台命令（字符串命令名）(REST: POST /v1/PtzControl/PtzCommand)</para>
        /// <para>作用：按字符串命令名下发方向 / 变倍 / 聚焦 / 光圈 / 预置位设置·调用·删除 / 停止等指定动作。
        /// 与 PtzDirect 的区别：PtzDirect 用 xyz 分量表达（兼容既有调用方），本接口改用字符串命令名以支持更全的动作集；
        /// command 用 string 是因为当前 GrpcHttpApi 转码器无法解析本服务自定义枚举名，传枚举名会直接 400。</para>
        /// <para>入参：deviceid 设备 / 通道编码；command 命令名（大小写不敏感、可省略 Ptz 前缀，也兼容枚举数字）；speed 速度（≤0 时默认 3）；preset 预置位编号（设置 / 调用 / 删除时必须 >0）。</para>
        /// <para>返回：PtzCommandReply —— success 表示指令是否已下发；设备未注册 / 命令不支持 / 预置位编号非法时 success=false。</para>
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
                string error;
                if (GetOnlineMonitor(request.Deviceid, "PtzCommand", out error) == null)
                {
                    return Task.FromResult(Fail(error));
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
        /// <para>接口：<c>PtzControl/PresetQuery</c> —— 预置位查询 (REST: POST /v1/PtzControl/PresetQuery)</para>
        /// <para>作用：先清掉旧缓存再下发查询，并等待设备异步上报结果，返回预置位编号与名称列表。</para>
        /// <para>入参：deviceid 设备 / 通道编码。</para>
        /// <para>返回：PresetQueryReply —— success=true 时 presets 为预置位列表；设备未注册或等待超时（服务端最多等 10 秒）时 success=false。</para>
        /// 预置位查询：设备是异步上报结果的（OnPresetQueryReceived），
        /// 这里先清掉旧缓存再下发查询，并在超时内等待本次结果。
        /// </summary>
        public override Task<PresetQueryReply> PresetQuery(PresetQueryRequest request, ServerCallContext context)
        {
            try
            {
                string error;
                var monitor = GetOnlineMonitor(request.Deviceid, "PresetQuery", out error);
                if (monitor == null)
                {
                    return Task.FromResult(new PresetQueryReply { Success = false, Message = error });
                }

                // 清除旧缓存，等待设备本次查询的异步上报结果（AppCache 线程安全，无需加锁）
                _sipServiceDirector.RemovePresetInfo(request.Deviceid);

                monitor.DevicePresetQuery(request.Deviceid);

                PresetInfo presetInfo = null;
                DateTime deadline = DateTime.Now.AddSeconds(QueryWaitSeconds);
                while (presetInfo == null && DateTime.Now < deadline)
                {
                    _sipServiceDirector.TryGetPresetInfo(request.Deviceid, out presetInfo);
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

        /// <summary>
        /// <para>接口：<c>PtzControl/HomePosition</c> —— 看守位开关（REST: POST /v1/PtzControl/HomePosition）</para>
        /// <para>作用：开 / 关设备看守位，向设备下发 XML 控制报文体。</para>
        /// <para>入参：deviceid 设备 / 通道编码；enabled true=开，false=关。</para>
        /// <para>返回：PtzCommandReply；设备未注册时 success=false。</para>
        /// 看守位开 / 关
        /// </summary>
        public override Task<PtzCommandReply> HomePosition(HomePositionRequest request, ServerCallContext context)
        {
            return RunOnMonitor(request.Deviceid, "HomePosition", monitor => monitor.HomePositionControl(request.Enabled, request.Deviceid));
        }

        /// <summary>
        /// <para>接口：<c>PtzControl/DragZoom</c> —— 拉框放大 / 缩小（REST: POST /v1/PtzControl/DragZoom）</para>
        /// <para>作用：把画面上的矩形框（中心点 + 长宽）组装成 DragZoomSet 后下发给设备，执行拉框放大 / 缩小。</para>
        /// <para>入参：deviceid 设备 / 通道编码；zoom_in true=拉框放大，false=拉框缩小；length / width 框尺寸；mid_point_x / mid_point_y 框中心；length_x / length_y 横向 / 纵向长度。</para>
        /// <para>返回：PtzCommandReply；设备未注册时 success=false。</para>
        /// 拉框放大 / 缩小
        /// </summary>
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
            return RunOnMonitor(request.Deviceid, "DragZoom", monitor => monitor.DragZoomContrl(zoom, request.ZoomIn, request.Deviceid));
        }

        /// <summary>
        /// <para>接口：<c>PtzControl/KeyFrame</c> —— 关键帧请求（REST: POST /v1/PtzControl/KeyFrame）</para>
        /// <para>作用：请求设备立即产生一个关键帧（I 帧），用于快速出图 / 恢复画面。</para>
        /// <para>入参：deviceid 设备 / 通道编码。</para>
        /// <para>返回：PtzCommandReply；设备未注册时 success=false。</para>
        /// 关键帧请求
        /// </summary>
        public override Task<PtzCommandReply> KeyFrame(KeyFrameRequest request, ServerCallContext context)
        {
            return RunOnMonitor(request.Deviceid, "KeyFrame", monitor => monitor.MakeKeyFrameRequest(request.Deviceid));
        }

        /// <summary>统一的“取设备监控实例 → 下发指令”包装，含未注册/离线校验与异常兜底</summary>
        private Task<PtzCommandReply> RunOnMonitor(string deviceid, string operation, Action<ISIPMonitorCore> action)
        {
            try
            {
                string error;
                var monitor = GetOnlineMonitor(deviceid, operation, out error);
                if (monitor == null)
                {
                    return Task.FromResult(Fail(error));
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

        /// <summary>
        /// 取设备监控实例，并确认该设备当前在线。
        /// NodeMonitorService 会一直保留注册过的节点，设备掉线后节点依然存在，
        /// 只判「是否注册过」会把指令发给已掉线设备（接口返回 OK，但设备根本收不到）。
        /// </summary>
        private ISIPMonitorCore GetOnlineMonitor(string deviceid, string operation, out string error)
        {
            error = null;
            var monitor = _sipServiceDirector.GetTargetMonitorService(deviceid);
            if (monitor == null)
            {
                error = "设备未注册或不可寻址: " + deviceid;
            }
            else if (!_sipServiceDirector.IsDeviceOnline(deviceid))
            {
                error = "设备离线，无法下发云台指令: " + deviceid;
            }
            else
            {
                return monitor;
            }
            logger.Warn(operation + ": " + error);
            return null;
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
