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

        /// <summary>录像查询等待上限（秒）。设备检索结果是异步上报的，超时即返回空结果，避免请求被永久挂住</summary>
        private const int RecordWaitSeconds = 10;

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
                while (_RecordInfo == null && DateTime.Now < recordDeadline)
                {
                    // 录像检索结果按设备编码缓存（AppCache 线程安全，直接按 key 查）
                    _sipServiceDirector.TryGetRecordInfo(request.Deviceid, out _RecordInfo);
                    if (_RecordInfo == null)
                    {
                        // 原实现用 Thread.Sleep 占住线程池线程；改成可取消的异步等待。
                        await Task.Delay(500, context.CancellationToken).ConfigureAwait(false);
                    }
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
                try
                {
                    // 序列化时需临时摘掉明细；但 _RecordInfo 是 director 缓存中的同一个对象引用，
                    // 必须还原，否则下一次查询会因为 RecordItems 被置空而失败
                    _RecordInfo.RecordItems = null;
                    jsonRecordInfo = JsonConvert.SerializeObject(_RecordInfo)
                        .Replace("\"SN\":null", "\"SN\":0")
                        .Replace("\"SumNum\":null", "\"SumNum\":0")
                        .Replace(":null", ":\"null\"")
                        .Replace(",\"RecordItems\":\"null\"", "");//delete RecordItems
                }
                finally
                {
                    _RecordInfo.RecordItems = recordItems;
                }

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
