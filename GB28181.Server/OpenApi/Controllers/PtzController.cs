using System;
using System.Collections.Generic;
using System.Threading;
using GB28181.Server.OpenApi.Models;
using GB28181.Servers;
using GB28181.Servers.SIPMonitor;
using GB28181.Sys.XML;
using Microsoft.AspNetCore.Mvc;

namespace GB28181.Server.OpenApi.Controllers
{
    /// <summary>
    /// 云台控制 RESTful 接口（/open/api/ptz/*）。
    /// 对应 gRPC 服务 PtzControl（PtzControlImpl）：方向/变倍、字符串命令、预置位查询、看守位、拉框缩放、关键帧。
    /// 业务逻辑与 PtzControlImpl 保持一致：门面 ISIPServiceDirector 取设备监控实例 ISIPMonitorCore 下发指令。
    /// </summary>
    [ApiController]
    [Route("open/api/ptz")]
    public class PtzController : ControllerBase
    {
        /// <summary>异步上报类查询（预置位查询）的等待上限（秒）</summary>
        private const int QueryWaitSeconds = 10;

        private readonly ISIPServiceDirector _sipServiceDirector;

        public PtzController(ISIPServiceDirector sipServiceDirector)
        {
            _sipServiceDirector = sipServiceDirector;
        }

        /// <summary>方向/变倍控制（xyz 分量）：Y=+4 上、Y=-4 下、X=+4 左、X=-4 右、Z=+4 变倍放大、Z=-4 变倍缩小，其余组合按停止。</summary>
        [HttpPost("direct")]
        public RespResultData Direct([FromBody] PtzDirectRequestDto req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
                {
                    return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
                }
                // 未注册的设备无法下发指令
                RespResultData error;
                if (GetOnlineMonitor(req.Deviceid, out error) == null)
                {
                    return error;
                }
                if (req.Xyz == null)
                {
                    return RespResult.Faild("缺少 xyz 参数", ResponseCode.DATA_ERROR);
                }

                if (req.Xyz.X == 0 && req.Xyz.Y == 4 && req.Xyz.Z == 0)
                {
                    _sipServiceDirector.PtzControl(PTZCommand.Up, req.Speed * 50, req.Deviceid);
                }
                else if (req.Xyz.X == 0 && req.Xyz.Y == -4 && req.Xyz.Z == 0)
                {
                    _sipServiceDirector.PtzControl(PTZCommand.Down, req.Speed * 50, req.Deviceid);
                }
                else if (req.Xyz.X == 4 && req.Xyz.Y == 0 && req.Xyz.Z == 0)
                {
                    _sipServiceDirector.PtzControl(PTZCommand.Left, req.Speed * 50, req.Deviceid);
                }
                else if (req.Xyz.X == -4 && req.Xyz.Y == 0 && req.Xyz.Z == 0)
                {
                    _sipServiceDirector.PtzControl(PTZCommand.Right, req.Speed * 50, req.Deviceid);
                }
                else if (req.Xyz.X == 0 && req.Xyz.Y == 0 && req.Xyz.Z == 4)
                {
                    _sipServiceDirector.PtzControl(PTZCommand.Zoom1, 2, req.Deviceid);
                }
                else if (req.Xyz.X == 0 && req.Xyz.Y == 0 && req.Xyz.Z == -4)
                {
                    _sipServiceDirector.PtzControl(PTZCommand.Zoom2, 2, req.Deviceid);
                }
                else
                {
                    _sipServiceDirector.PtzControl(PTZCommand.Stop, req.Speed * 50, req.Deviceid);
                }
                return RespResult.Sucess(new { message = "OK" });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>云台命令（字符串命令名）：方向/变倍/聚焦/光圈/预置位设置·调用·删除/停止。</summary>
        [HttpPost("command")]
        public RespResultData Command([FromBody] PtzCommandRequestDto req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
                {
                    return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
                }
                RespResultData error;
                if (GetOnlineMonitor(req.Deviceid, out error) == null)
                {
                    return error;
                }

                PTZCommand command;
                if (!TryMapCommand(req.Command, out command))
                {
                    return RespResult.Faild("不支持的命令类型: " + req.Command, ResponseCode.DATA_ERROR);
                }

                int speed = req.Speed <= 0 ? 3 : req.Speed;
                int arg;
                switch (command)
                {
                    case PTZCommand.SetPreset:
                    case PTZCommand.GetPreset:
                    case PTZCommand.RemovePreset:
                        if (req.Preset <= 0)
                        {
                            return RespResult.Faild("预置位编号必须大于 0", ResponseCode.DATA_ERROR);
                        }
                        arg = req.Preset;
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

                _sipServiceDirector.PtzControl(command, arg, req.Deviceid);
                return RespResult.Sucess(new { success = true, message = "OK" });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>预置位查询：先清掉旧缓存再下发查询，并等待设备异步上报结果（最多 10 秒）。</summary>
        [HttpPost("preset-query")]
        public RespResultData PresetQuery([FromBody] PtzDeviceRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
                {
                    return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
                }
                RespResultData error;
                var monitor = GetOnlineMonitor(req.Deviceid, out error);
                if (monitor == null)
                {
                    return error;
                }

                // 清除旧缓存，等待设备本次查询的异步上报结果
                _sipServiceDirector.RemovePresetInfo(req.Deviceid);
                monitor.DevicePresetQuery(req.Deviceid);

                PresetInfo presetInfo = null;
                DateTime deadline = DateTime.Now.AddSeconds(QueryWaitSeconds);
                while (presetInfo == null && DateTime.Now < deadline)
                {
                    _sipServiceDirector.TryGetPresetInfo(req.Deviceid, out presetInfo);
                    if (presetInfo == null)
                    {
                        Thread.Sleep(500);
                    }
                }

                if (presetInfo == null)
                {
                    return RespResult.Faild("等待设备返回预置位超时", "408");
                }

                var presets = new List<object>();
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
                            presets.Add(new
                            {
                                presetId = item.PresetID ?? string.Empty,
                                presetName = item.PresetName ?? string.Empty
                            });
                        }
                    }
                }
                return RespResult.Sucess(new { success = true, message = "OK", presets });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>看守位开关：enabled=true 开，false 关。</summary>
        [HttpPost("home-position")]
        public RespResultData HomePosition([FromBody] PtzHomePositionRequest req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
            {
                return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
            }
            return RunOnMonitor(req.Deviceid, "HomePosition", monitor => monitor.HomePositionControl(req.Enabled, req.Deviceid));
        }

        /// <summary>拉框放大/缩小：把画面上的矩形框（中心点 + 长宽）下发给设备。</summary>
        [HttpPost("drag-zoom")]
        public RespResultData DragZoom([FromBody] PtzDragZoomRequest req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
            {
                return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
            }
            var zoom = new DragZoomSet
            {
                Length = req.Length,
                Width = req.Width,
                MidPointX = req.MidPointX,
                MidPointY = req.MidPointY,
                LengthX = req.LengthX,
                LengthY = req.LengthY
            };
            return RunOnMonitor(req.Deviceid, "DragZoom", monitor => monitor.DragZoomContrl(zoom, req.ZoomIn, req.Deviceid));
        }

        /// <summary>关键帧请求：请求设备立即产生一个关键帧（I 帧）。</summary>
        [HttpPost("key-frame")]
        public RespResultData KeyFrame([FromBody] PtzDeviceRequest req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
            {
                return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
            }
            return RunOnMonitor(req.Deviceid, "KeyFrame", monitor => monitor.MakeKeyFrameRequest(req.Deviceid));
        }

        /// <summary>统一的“取设备监控实例 → 下发指令”包装，含未注册/离线校验与异常兜底。</summary>
        private RespResultData RunOnMonitor(string deviceid, string operation, Action<ISIPMonitorCore> action)
        {
            try
            {
                RespResultData error;
                var monitor = GetOnlineMonitor(deviceid, out error);
                if (monitor == null)
                {
                    return error;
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
        /// 取设备监控实例，并确认该设备当前在线。
        /// NodeMonitorService 会一直保留注册过的节点，设备掉线后节点依然存在，
        /// 只判「是否注册过」会把指令发给已掉线设备（接口返回 OK，但设备根本收不到）。
        /// </summary>
        private ISIPMonitorCore GetOnlineMonitor(string deviceid, out RespResultData error)
        {
            error = null;
            var monitor = _sipServiceDirector.GetTargetMonitorService(deviceid);
            if (monitor == null)
            {
                error = RespResult.Faild("设备未注册或不可寻址: " + deviceid, ResponseCode.NOT_FOUND);
                return null;
            }
            if (!_sipServiceDirector.IsDeviceOnline(deviceid))
            {
                error = RespResult.Faild("设备离线，无法下发云台指令: " + deviceid, ResponseCode.UNAVAILABLE);
                return null;
            }
            return monitor;
        }

        /// <summary>
        /// 命令名 → 后端 PTZCommand 枚举。
        /// 支持 "PtzUp" / "Up" / "up" 三种写法（大小写不敏感，可省略 Ptz 前缀），也兼容直接传枚举数字（如 "2"）。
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

    // ============================================================ 请求 DTO

    /// <summary>方向/变倍控制请求（xyz 分量，字段沿用 proto PtzDirectRequest）。</summary>
    public class PtzDirectRequestDto
    {
        public PtzXyzDto Xyz { get; set; }
        public int Speed { get; set; }
        public string Deviceid { get; set; }
    }

    /// <summary>xyz 分量。</summary>
    public class PtzXyzDto
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Z { get; set; }
    }

    /// <summary>云台字符串命令请求（command 大小写不敏感、可省略 Ptz 前缀）。</summary>
    public class PtzCommandRequestDto
    {
        public string Deviceid { get; set; }
        public string Command { get; set; }
        public int Speed { get; set; }
        public int Preset { get; set; }
    }

    /// <summary>仅含设备编码的通用云台请求（预置位查询 / 关键帧）。</summary>
    public class PtzDeviceRequest
    {
        public string Deviceid { get; set; }
    }

    /// <summary>看守位请求。</summary>
    public class PtzHomePositionRequest
    {
        public string Deviceid { get; set; }
        public bool Enabled { get; set; }
    }

    /// <summary>拉框放大/缩小请求（字段沿用 proto DragZoomRequest）。</summary>
    public class PtzDragZoomRequest
    {
        public string Deviceid { get; set; }
        public bool ZoomIn { get; set; }
        public int Length { get; set; }
        public int Width { get; set; }
        public int MidPointX { get; set; }
        public int MidPointY { get; set; }
        public int LengthX { get; set; }
        public int LengthY { get; set; }
    }
}
