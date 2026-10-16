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

        public override Task<RecordFileQueryReply> RecordFileQuery(RecordFileQueryRequest request, ServerCallContext context)
        {
            RecordInfo _RecordInfo = null;
            Instance instance = null;
            try
            {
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
                    return Task.FromResult(new RecordFileQueryReply());
                }

                _sipServiceDirector.RecordFileQuery(request.Deviceid, begin, end, request.Type);
                DateTime recordDeadline = DateTime.Now.AddSeconds(RecordWaitSeconds);
                while (_RecordInfo == null && DateTime.Now < recordDeadline)
                {
                    foreach (RecordInfo obj in _sipServiceDirector.RecordInfoes.Values)
                    {
                        if (request.Deviceid.Equals(obj.DeviceID))
                        {
                            _RecordInfo = obj;
                            break;
                        }
                    }
                    if (_RecordInfo == null)
                    {
                        System.Threading.Thread.Sleep(500);
                    }
                }

                if (_RecordInfo == null)
                {
                    logger.Warn("RecordFileQuery 超时，未获取到录像列表: " + request.Deviceid);
                    return Task.FromResult(new RecordFileQueryReply());
                }

                var recordItems = _RecordInfo.RecordItems;
                if (recordItems == null || recordItems.Items == null)
                {
                    logger.Warn("RecordFileQuery: 录像明细为空: " + request.Deviceid);
                    return Task.FromResult(new RecordFileQueryReply());
                }

                List<RecordInfo.Item> lstItems = recordItems.Items;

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
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC RecordFileQuery: " + ex.Message);
            }
            return Task.FromResult(new RecordFileQueryReply { RecordInfo = instance });
        }
    }
}
