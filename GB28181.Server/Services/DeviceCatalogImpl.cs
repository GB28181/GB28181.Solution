using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Servers;
using GB28181.Sys.XML;
using Grpc.Core;
using Newtonsoft.Json;

namespace GB28181.Service.Protos.DeviceCatalog
{
    public class DeviceCatalogImpl : DeviceCatalog.DeviceCatalogBase
    {
        private static ILog logger = LogManager.GetLogger("RpcServer");
        private ISIPServiceDirector _sipServiceDirector = null;

        /// <summary>目录等待上限（秒）。设备目录是异步上报的，超时即返回空结果，避免请求被永久挂住</summary>
        private const int CatalogWaitSeconds = 10;

        public DeviceCatalogImpl(ISIPServiceDirector sipServiceDirector)
        {
            _sipServiceDirector = sipServiceDirector;
        }

        public override Task<DeviceCatalogQueryReply> DeviceCatalogQuery(DeviceCatalogQueryRequest request, ServerCallContext context)
        {
            Instance instance = null;
            Catalog _Catalog = null;
            try
            {
                _sipServiceDirector.DeviceCatalogQuery(request.Deviceid);
                DateTime catalogDeadline = DateTime.Now.AddSeconds(CatalogWaitSeconds);
                while (_Catalog == null && DateTime.Now < catalogDeadline)
                {
                    foreach (Catalog obj in _sipServiceDirector.Catalogs.Values)
                    {
                        if (request.Deviceid.Equals(obj.DeviceID))
                        {
                            _Catalog = obj;
                            break;
                        }
                    }
                    if (_Catalog == null)
                    {
                        System.Threading.Thread.Sleep(500);
                    }
                }

                if (_Catalog == null)
                {
                    logger.Warn("DeviceCatalogQuery 超时，未获取到目录: " + request.Deviceid);
                    return Task.FromResult(new DeviceCatalogQueryReply());
                }

                List<Catalog.Item> lstCatalogItems = _Catalog.DeviceList.Items;
                string jsonCatalog = JsonConvert.SerializeObject(_Catalog)
                    .Replace("\"Certifiable\":null", "\"Certifiable\":0")
                    .Replace("\"ErrCode\":null", "\"ErrCode\":0")
                    .Replace("\"Secrecy\":null", "\"Secrecy\":0")
                    .Replace("\"Longitude\":null", "\"Longitude\":0")
                    .Replace("\"Latitude\":null", "\"Latitude\":0")
                    .Replace("\"Parental\":null", "\"Parental\":0")
                    .Replace("\"SafetyWay\":null", "\"SafetyWay\":0")
                    .Replace("\"RegisterWay\":null", "\"RegisterWay\":0")
                    .Replace("\"Port\":null", "\"Port\":0")
                    .Replace(":null", ":\"null\"")
                    .Replace(",\"InfList\":\"null\"", "");//delete InfList
                instance = JsonConvert.DeserializeObject<Instance>(jsonCatalog);
                foreach (Catalog.Item cataLogItem in lstCatalogItems)
                {
                    foreach (Item instanceItem in instance.DeviceList.Items)
                    {
                        if (cataLogItem.DeviceID == instanceItem.DeviceID)
                        {
                            string jsonInfList = JsonConvert.SerializeObject(cataLogItem.InfList)
                                .Replace(":null", ":\"null\"");
                            Info instanceInfo = JsonConvert.DeserializeObject<Info>(jsonInfList);
                            instanceItem.InfList = instanceInfo;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC DeviceCatalogQuery: " + ex.Message);
            }
            return Task.FromResult(new DeviceCatalogQueryReply { Catalog = instance });
        }

        public override Task<DeviceCatalogSubscribeReply> DeviceCatalogSubscribe(DeviceCatalogSubscribeRequest request, ServerCallContext context)
        {
            string msg = "OK";
            try
            {
                // 未注册的设备不该回 OK：底层是按 _remoteTransEPs 匹配的，
                // 匹配不到时静默什么都不做，调用方会以为订阅成功。
                if (_sipServiceDirector.GetTargetMonitorService(request.Deviceid) == null)
                {
                    logger.Warn("DeviceCatalogSubscribe: 设备未注册或不可寻址: " + request.Deviceid);
                    return Task.FromResult(new DeviceCatalogSubscribeReply
                    {
                        Message = "设备未注册或不可寻址: " + request.Deviceid
                    });
                }

                _sipServiceDirector.DeviceCatalogSubscribe(request.Deviceid);
            }
            catch (Exception ex)
            {
                msg = ex.Message;
            }
            return Task.FromResult(new DeviceCatalogSubscribeReply { Message = msg });
        }

        public override Task<DeviceCatalogNotifyReply> DeviceCatalogNotify(DeviceCatalogNotifyRequest request, ServerCallContext context)
        {
            string msg = "OK";
            NotifyCatalog.Item _NotifyCatalogItem = null;
            Item instance = null;
            try
            {
                // 每次只取一条通知。
                // 原实现用 while 抽干整个队列、只返回最后一条，其余通知被静默丢弃。
                if (_sipServiceDirector.NotifyCatalogItem.Count > 0)
                {
                    lock (_sipServiceDirector.NotifyCatalogItem)
                    {
                        if (_sipServiceDirector.NotifyCatalogItem.Count > 0)
                        {
                            _NotifyCatalogItem = _sipServiceDirector.NotifyCatalogItem.Dequeue();
                        }
                    }
                }
                string jsonObj = JsonConvert.SerializeObject(_NotifyCatalogItem)
                .Replace("\"Block\":null", "\"Block\":\"null\"")
                .Replace("\"ParentID\":null", "\"ParentID\":\"null\"")
                .Replace("\"BusinessGroupID\":null", "\"BusinessGroupID\":\"null\"")
                .Replace("\"CertNum\":null", "\"CertNum\":\"null\"")
                .Replace("\"Certifiable\":null", "\"Certifiable\":0")
                .Replace("\"ErrCode\":null", "\"ErrCode\":0")
                .Replace("\"EndTime\":null", "\"EndTime\":\"null\"")
                .Replace("\"Secrecy\":null", "\"Secrecy\":0")
                .Replace("\"Password\":null", "\"Password\":\"null\"")
                .Replace("\"Longitude\":null", "\"Longitude\":0")
                .Replace("\"Latitude\":null", "\"Latitude\":0")
                .Replace("\"Parental\":null", "\"Parental\":0")
                .Replace("\"SafetyWay\":null", "\"SafetyWay\":0")
                .Replace("\"RegisterWay\":null", "\"RegisterWay\":0")
                .Replace("\"Port\":null", "\"Port\":0")
                .Replace(":null", ":\"null\"")
                .Replace(",\"InfList\":\"null\"", "");//delete InfList
                instance = JsonConvert.DeserializeObject<Item>(jsonObj);
            }
            catch (Exception ex)
            {
                msg = ex.Message;
            }
            return Task.FromResult(new DeviceCatalogNotifyReply { Item = instance });
        }
    }
}
