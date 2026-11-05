using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using GB28181.Server.OpenApi.Models;
using GB28181.Server.Utils;
using GB28181.Servers;
using GB28181.Sys.XML;
using Microsoft.AspNetCore.Mvc;

namespace GB28181.Server.OpenApi.Controllers
{
    /// <summary>
    /// 录像检索 RESTful 接口（/open/api/record/*）。
    /// 对应 gRPC 服务 VideoOnDemand（VideoOnDemandImpl）：按设备与时间段检索设备侧录像文件列表。
    /// 业务逻辑与 VideoOnDemandImpl 保持一致：门面 ISIPServiceDirector 下发 RecordInfo 查询并轮询等待异步上报结果（最多 10 秒）。
    /// </summary>
    [ApiController]
    [Route("open/api/record")]
    public class RecordController : ControllerBase
    {
        /// <summary>录像查询等待上限（秒）。设备检索结果是异步上报的，超时即返回失败，避免请求被永久挂住。
        /// 海康等 NVR 检索大时间段时索引扫描慢，实测约 30 秒才上报，10 秒会误判「设备未响应」。</summary>
        private const int RecordWaitSeconds = 45;

        private readonly ISIPServiceDirector _sipServiceDirector;

        public RecordController(ISIPServiceDirector sipServiceDirector)
        {
            _sipServiceDirector = sipServiceDirector;
        }

        /// <summary>录像文件查询：向设备下发录像文件查询，并在超时窗口内等待设备异步上报的录像列表。</summary>
        [HttpPost("query")]
        public async Task<RespResultData> Query([FromBody] RecordQueryRequestDto req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
                {
                    return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
                }

                // 设备未注册时直接给出原因，避免调用方等满 10 秒后拿到空结果（不能假回成功）
                if (_sipServiceDirector.GetTargetMonitorService(req.Deviceid) == null)
                {
                    return RespResult.Faild("设备未注册或不可寻址: " + req.Deviceid, ResponseCode.NOT_FOUND);
                }

                // 时间参数统一解析：既接受日期时间字符串，也接受 Unix 秒
                DateTime begin, end;
                try
                {
                    begin = GbTimeHelper.ToLocalDateTime(req.StartTime);
                    end = GbTimeHelper.ToLocalDateTime(req.EndTime);
                }
                catch (FormatException ex)
                {
                    return RespResult.Faild(ex.Message, ResponseCode.DATA_ERROR);
                }

                _sipServiceDirector.RecordFileQuery(req.Deviceid, begin, end, req.Type ?? "");
                RecordInfo recordInfo = null;
                DateTime recordDeadline = DateTime.Now.AddSeconds(RecordWaitSeconds);
                while (recordInfo == null && DateTime.Now < recordDeadline)
                {
                    _sipServiceDirector.TryGetRecordInfo(req.Deviceid, out recordInfo);
                    if (recordInfo == null)
                    {
                        await Task.Delay(500);
                    }
                }

                if (recordInfo == null)
                {
                    return RespResult.Faild("等待设备返回录像列表超时: " + req.Deviceid, "408");
                }
                if (recordInfo.RecordItems == null || recordInfo.RecordItems.Items == null)
                {
                    return RespResult.Faild("录像明细为空: " + req.Deviceid, ResponseCode.NOT_FOUND);
                }

                var items = new List<object>();
                foreach (var item in recordInfo.RecordItems.Items)
                {
                    if (item == null)
                    {
                        continue;
                    }
                    // 设备可能忽略查询时间段、返回范围外的当前录像文件，这里按时间段过滤
                    if (!GbTimeHelper.IsRangeOverlap(item.StartTime, item.EndTime, begin, end))
                    {
                        continue;
                    }
                    items.Add(new
                    {
                        deviceId = item.DeviceID ?? string.Empty,
                        name = item.Name ?? string.Empty,
                        filePath = item.FilePath ?? string.Empty,
                        address = item.Address ?? string.Empty,
                        startTime = item.StartTime ?? string.Empty,
                        endTime = item.EndTime ?? string.Empty,
                        secrecy = item.Secrecy,
                        type = item.Type ?? string.Empty,
                        recorderId = item.RecorderID ?? string.Empty
                    });
                }
                return RespResult.Sucess(new
                {
                    cmdType = recordInfo.CmdType.ToString(),
                    sn = recordInfo.SN,
                    deviceId = recordInfo.DeviceID ?? string.Empty,
                    name = recordInfo.Name ?? string.Empty,
                    // 以过滤后的实际条数为准，避免「总数 N、明细 0」的自相矛盾
                    sumNum = items.Count,
                    recordItems = items
                });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }
    }

    // ============================================================ 请求 DTO

    /// <summary>录像文件查询请求（字段沿用 proto RecordFileQueryRequest：deviceid/start_time/end_time/type）。</summary>
    public class RecordQueryRequestDto
    {
        public string Deviceid { get; set; }
        public string StartTime { get; set; }
        public string EndTime { get; set; }
        public string Type { get; set; }
    }
}
