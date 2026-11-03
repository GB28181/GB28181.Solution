using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using GB28181.Server.Data;
using GB28181.Server.OpenApi.Models;
using GB28181.Servers;
using GB28181.Sys.XML;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GB28181.Server.OpenApi.Controllers
{
    /// <summary>
    /// 设备目录 RESTful 接口（/open/api/catalog/* + GET /open/api/channels）。
    /// 对应 gRPC 服务 DeviceCatalog（DeviceCatalogImpl）：目录查询、目录订阅、目录变更通知拉取、已落库通道列表。
    /// 业务逻辑与 DeviceCatalogImpl 保持一致：门面 ISIPServiceDirector 下发 SIP 指令 + 轮询异步上报缓存 + 超时兜底。
    /// </summary>
    [ApiController]
    [Route("open/api/catalog")]
    public class CatalogController : ControllerBase
    {
        /// <summary>目录等待上限（秒）。设备目录是异步上报的，超时即返回失败，避免请求被永久挂住</summary>
        private const int CatalogWaitSeconds = 10;

        private readonly ISIPServiceDirector _sipServiceDirector;

        public CatalogController(ISIPServiceDirector sipServiceDirector)
        {
            _sipServiceDirector = sipServiceDirector;
        }

        /// <summary>查询指定设备的目录：发起 Catalog 查询并轮询缓存等待设备异步上报目录（最多 10 秒）。</summary>
        [HttpPost("query")]
        public async Task<RespResultData> Query([FromBody] CatalogDeviceRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
                {
                    return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
                }

                _sipServiceDirector.DeviceCatalogQuery(req.Deviceid);
                Catalog catalog = null;
                DateTime catalogDeadline = DateTime.Now.AddSeconds(CatalogWaitSeconds);
                while (catalog == null && DateTime.Now < catalogDeadline)
                {
                    _sipServiceDirector.TryGetCatalog(req.Deviceid, out catalog);
                    if (catalog == null)
                    {
                        await Task.Delay(500);
                    }
                }

                if (catalog == null)
                {
                    return RespResult.Faild("等待设备返回目录超时: " + req.Deviceid, "408");
                }

                // 序列化并对 null 字段做兜底替换（与 gRPC 实现一致），返回 JSON 对象
                string jsonCatalog = JsonConvert.SerializeObject(catalog)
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
                return RespResult.Sucess(JObject.Parse(jsonCatalog));
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>订阅设备目录：先校验设备是否已注册/可寻址，未注册直接返回原因。</summary>
        [HttpPost("subscribe")]
        public RespResultData Subscribe([FromBody] CatalogDeviceRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Deviceid))
                {
                    return RespResult.Faild("缺少 deviceid", ResponseCode.DATA_ERROR);
                }
                // 未注册的设备不该回 OK：底层是按 _remoteTransEPs 匹配的，匹配不到时静默什么都不做
                if (_sipServiceDirector.GetTargetMonitorService(req.Deviceid) == null)
                {
                    return RespResult.Faild("设备未注册或不可寻址: " + req.Deviceid, ResponseCode.NOT_FOUND);
                }

                _sipServiceDirector.DeviceCatalogSubscribe(req.Deviceid);
                return RespResult.Sucess(new { message = "OK" });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>拉取一条目录变更通知：从通知队列出队一条目录项并返回；队列为空返回空数据。</summary>
        [HttpPost("notify")]
        public RespResultData Notify()
        {
            try
            {
                NotifyCatalog.Item item = null;
                // 每次只取一条通知（与 gRPC 实现一致，不抽干整个队列）
                if (_sipServiceDirector.NotifyCatalogItem.Count > 0)
                {
                    lock (_sipServiceDirector.NotifyCatalogItem)
                    {
                        if (_sipServiceDirector.NotifyCatalogItem.Count > 0)
                        {
                            item = _sipServiceDirector.NotifyCatalogItem.Dequeue();
                        }
                    }
                }
                if (item == null)
                {
                    return RespResult.Sucess(null);
                }

                string jsonObj = JsonConvert.SerializeObject(item)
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
                return RespResult.Sucess(JObject.Parse(jsonObj));
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>通道列表（GET /open/api/channels）：直接查询已落库的 gb_channel 表，不向设备发 SIP 指令。</summary>
        [HttpGet("/open/api/channels")]
        public RespResultData Channels([FromQuery] string deviceid = "")
        {
            try
            {
                var list = new List<object>();
                string updatedAt = "";
                foreach (PersistedChannel c in DeviceRepository.LoadChannels(deviceid ?? ""))
                {
                    list.Add(new
                    {
                        channelId = c.ChannelId ?? "",
                        deviceId = c.DeviceId ?? "",
                        name = c.Name ?? "",
                        manufacturer = c.Manufacturer ?? "",
                        model = c.Model ?? "",
                        owner = c.Owner ?? "",
                        civilCode = c.CivilCode ?? "",
                        address = c.Address ?? "",
                        parentId = c.ParentId ?? "",
                        status = c.Status ?? "",
                        longitude = c.Longitude,
                        latitude = c.Latitude,
                        updatedAt = c.UpdatedAt ?? ""
                    });
                    // 列表按设备/名称排序，不是按时间，这里单独取最大值
                    if (string.CompareOrdinal(c.UpdatedAt, updatedAt) > 0)
                    {
                        updatedAt = c.UpdatedAt;
                    }
                }
                return RespResult.Sucess(new { channels = list, total = list.Count, updatedAt });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }
    }

    // ============================================================ 请求 DTO

    /// <summary>目录相关请求（仅设备编码）。</summary>
    public class CatalogDeviceRequest
    {
        public string Deviceid { get; set; }
    }
}
