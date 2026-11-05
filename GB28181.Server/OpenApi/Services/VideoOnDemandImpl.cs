using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Servers;
using GB28181.Server.Utils;
using GB28181.Sys.XML;
using Grpc.Core;
using Newtonsoft.Json;

namespace GB28181.Service.Protos.VideoRecord
{
        /// <summary>
        /// <para>实现类：<c>VideoOnDemand</c> 服务（对应 HistoryRecord.proto），负责录像文件查询 RecordFileQuery。</para>
        /// <para>作用：承接录像查询请求，转交门面 <c>ISIPServiceDirector</c> 向设备下发 RecordInfo 查询并等待异步上报结果。</para>
        /// <para>依赖：<c>ISIPServiceDirector</c> 服务门面（下发 RecordFileQuery 并读取 RecordInfoes 结果缓存）。</para>
        /// </summary>
        public class VideoOnDemandImpl : VideoOnDemand.VideoOnDemandBase
    {
        private static ILog logger = LogManager.GetLogger("RpcServer");
        private ISIPServiceDirector _sipServiceDirector = null;

        /// <summary>录像查询等待上限（秒）。设备检索结果是异步上报的，超时即返回空结果，避免请求被永久挂住。
        /// 海康等 NVR 检索大时间段时索引扫描慢，实测约 30 秒才上报，10 秒会误判「设备未响应」。</summary>
        private const int RecordWaitSeconds = 45;

        public VideoOnDemandImpl(ISIPServiceDirector sipServiceDirector)
        {
            _sipServiceDirector = sipServiceDirector;
        }

        /// <summary>
        /// <para>接口：<c>VideoOnDemand/RecordFileQuery</c> —— 录像文件查询（REST: POST /v1/VideoOnDemand/RecordFileQuery）</para>
        /// <para>作用：向设备下发录像文件查询，并在上限内轮询等待设备异步上报的录像列表，再序列化/反序列化为返回结构。</para>
        /// <para>入参：deviceid 设备编码；start_time/end_time 查询时间段（支持日期时间字符串或 Unix 秒）；type 录像类型。</para>
        /// <para>返回：RecordFileQueryReply；success=false 时 message 给出原因（设备未注册/等待超时等）；
        /// 成功时 RecordInfo.RecordItems 只包含与查询区间有交集的录像（设备可能返回范围外的当前录像文件）。</para>
        /// </summary>
        public override async Task<RecordFileQueryReply> RecordFileQuery(RecordFileQueryRequest request, ServerCallContext context)
        {
            RecordInfo _RecordInfo = null;
            Instance instance = null;
            try
            {
                if (request == null || string.IsNullOrWhiteSpace(request.Deviceid))
                {
                    return new RecordFileQueryReply { Success = false, Message = "缺少 deviceid" };
                }

                // 设备未注册时不能假回成功：直接给出原因，避免调用方等满 10 秒后拿到空结果
                if (_sipServiceDirector.GetTargetMonitorService(request.Deviceid) == null)
                {
                    logger.Warn("RecordFileQuery: 设备未注册或不可寻址: " + request.Deviceid);
                    return new RecordFileQueryReply
                    {
                        Success = false,
                        Message = "设备未注册或不可寻址: " + request.Deviceid
                    };
                }

                // 时间参数统一解析：既接受日期时间字符串，也接受 Unix 秒
                DateTime begin, end;
                try
                {
                    begin = GbTimeHelper.ToLocalDateTime(request.StartTime);
                    end = GbTimeHelper.ToLocalDateTime(request.EndTime);
                }
                catch (FormatException ex)
                {
                    logger.Warn("RecordFileQuery: 时间参数不合法: " + ex.Message);
                    return new RecordFileQueryReply { Success = false, Message = "时间参数不合法: " + ex.Message };
                }

                _sipServiceDirector.RecordFileQuery(request.Deviceid, begin, end, request.Type);
                DateTime recordDeadline = DateTime.Now.AddSeconds(RecordWaitSeconds);
                while (DateTime.Now < recordDeadline)
                {
                    // 录像检索结果按设备编码缓存（AppCache 线程安全，直接按 key 查）。
                    // 多通道（NVR）查询会聚合多个异步响应：必须等所有目标通道都已响应
                    // （RecordQueryDone）才算完成，否则拿到第一条响应就返回会丢录像。
                    if (_sipServiceDirector.TryGetRecordInfo(request.Deviceid, out _RecordInfo)
                        && _sipServiceDirector.RecordQueryDone(request.Deviceid))
                    {
                        break;
                    }
                    _RecordInfo = null;
                    // 原实现用 Thread.Sleep 占住线程池线程；改成可取消的异步等待。
                    await Task.Delay(500, context.CancellationToken).ConfigureAwait(false);
                }

                // 兜底：超时但已聚合到部分通道的结果（个别通道无响应）也返回，避免全盘判失败
                if (_RecordInfo == null)
                {
                    _sipServiceDirector.TryGetRecordInfo(request.Deviceid, out _RecordInfo);
                }

                if (_RecordInfo == null)
                {
                    logger.Warn("RecordFileQuery 超时，未获取到录像列表: " + request.Deviceid);
                    return new RecordFileQueryReply
                    {
                        Success = false,
                        Message = "设备未响应录像检索（" + RecordWaitSeconds + " 秒超时）: " + request.Deviceid
                    };
                }

                var recordItems = _RecordInfo.RecordItems;
                if (recordItems == null || recordItems.Items == null)
                {
                    logger.Warn("RecordFileQuery: 录像明细为空: " + request.Deviceid);
                    return new RecordFileQueryReply { Success = false, Message = "设备返回的录像列表为空: " + request.Deviceid };
                }

                // 只保留与查询区间有交集的录像项：部分设备会忽略时间段，返回当前录像文件
                List<RecordInfo.Item> lstItems = new List<RecordInfo.Item>();
                foreach (RecordInfo.Item _it in recordItems.Items)
                {
                    if (_it == null)
                    {
                        continue;
                    }
                    if (!GbTimeHelper.IsRangeOverlap(_it.StartTime, _it.EndTime, begin, end))
                    {
                        continue;
                    }
                    lstItems.Add(_it);
                }

                string jsonRecordInfo;
                // 用副本序列化，不要改动缓存里的原对象：多通道（NVR）查询时多个异步响应会
                // 并发合并该对象，直接置空 RecordItems 再还原会产生竞态（合并可能读到 null）。
                var copy = new RecordInfo
                {
                    CmdType = _RecordInfo.CmdType,
                    SN = _RecordInfo.SN,
                    DeviceID = _RecordInfo.DeviceID,
                    Name = _RecordInfo.Name,
                    SumNum = _RecordInfo.SumNum,
                    RecordItems = null
                };
                jsonRecordInfo = JsonConvert.SerializeObject(copy)
                    .Replace("\"SN\":null", "\"SN\":0")
                    .Replace("\"SumNum\":null", "\"SumNum\":0")
                    .Replace(":null", ":\"null\"")
                    .Replace(",\"RecordItems\":\"null\"", "");//delete RecordItems

                instance = JsonConvert.DeserializeObject<Instance>(jsonRecordInfo);
                foreach (RecordInfo.Item _item in lstItems)
                {
                    string jsonRecordItems = JsonConvert.SerializeObject(_item)
                    .Replace(":null", ":\"null\"");
                    Item item = JsonConvert.DeserializeObject<Item>(jsonRecordItems);
                    instance.RecordItems.Add(item);
                }
                // SumNum 以过滤后的实际返回条数为准，避免「总数 2、明细 0」的自相矛盾
                instance.SumNum = instance.RecordItems.Count;
            }
            catch (OperationCanceledException)
            {
                // 客户端取消：交给 gRPC 继续传递，不当作业务失败记录
                throw;
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC RecordFileQuery: " + ex.Message);
                return new RecordFileQueryReply { Success = false, Message = "录像检索异常: " + ex.Message };
            }
            return new RecordFileQueryReply { RecordInfo = instance, Success = true };
        }
    }
}
