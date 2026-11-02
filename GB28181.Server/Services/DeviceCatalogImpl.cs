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
    /// <summary>
    /// <para>设备目录服务实现：承载 DeviceCatalog/DeviceCatalogQuery、DeviceCatalogSubscribe、DeviceCatalogNotify、GetChannels 四个接口。</para>
    /// <para>数据来源：目录查询/订阅通过 ISIPServiceDirector 与 SIP 设备交互（读取 Catalogs 缓存与 NotifyCatalogItem 通知队列）；
    /// 已落库的通道由 DeviceRepository 直接读取，不再要求调用方自己缓存一份。</para>
    /// <para>关键实现：目录查询为设备异步上报，最多等待 10 秒（CatalogWaitSeconds）轮询 Catalogs，超时返回空；序列化用 Newtonsoft.Json 并对 null 字段做兜底替换。</para>
    /// </summary>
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

        /// <summary>
        /// <para>接口：<c>DeviceCatalog/DeviceCatalogQuery</c> —— 查询指定设备的目录（REST: POST /v1/DeviceCatalog/DeviceCatalogQuery）</para>
        /// <para>作用：调用 ISIPServiceDirector.DeviceCatalogQuery 发起 Catalog 查询，随后每 500ms 轮询 Catalogs 缓存等待设备异步上报目录，最多等待 10 秒。</para>
        /// <para>入参：request.Deviceid —— 设备编码。</para>
        /// <para>返回：DeviceCatalogQueryReply；超时或异常时 Catalog 为 null。</para>
        /// </summary>
        public override async Task<DeviceCatalogQueryReply> DeviceCatalogQuery(DeviceCatalogQueryRequest request, ServerCallContext context)
        {
            Instance instance = null;
            Catalog _Catalog = null;
            try
            {
                _sipServiceDirector.DeviceCatalogQuery(request.Deviceid);
                DateTime catalogDeadline = DateTime.Now.AddSeconds(CatalogWaitSeconds);
                while (_Catalog == null && DateTime.Now < catalogDeadline)
                {
                    // Catalogs 的 key 就是设备编码，直接按 key 查；
                    // 并与 SIP 回调线程的写入使用同一把锁，避免边写边遍历抛
                    // InvalidOperationException（原实现遍历 Values）。
                    lock (_sipServiceDirector.Catalogs)
                    {
                        _sipServiceDirector.Catalogs.TryGetValue(request.Deviceid, out _Catalog);
                    }
                    if (_Catalog == null)
                    {
                        // 原实现用 Thread.Sleep 占住线程池线程；改成可取消的异步等待，
                        // 客户端断开时立即返回，不再空转 10 秒。
                        await Task.Delay(500, context.CancellationToken).ConfigureAwait(false);
                    }
                }

                if (_Catalog == null)
                {
                    logger.Warn("DeviceCatalogQuery 超时，未获取到目录: " + request.Deviceid);
                    return new DeviceCatalogQueryReply();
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
            catch (OperationCanceledException)
            {
                // 客户端取消：交给 gRPC 继续传递，不当作业务失败记录
                throw;
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC DeviceCatalogQuery: " + ex.Message);
            }
            return new DeviceCatalogQueryReply { Catalog = instance };
        }

        /// <summary>
        /// <para>接口：<c>DeviceCatalog/DeviceCatalogSubscribe</c> —— 订阅设备目录（REST: POST /v1/DeviceCatalog/DeviceCatalogSubscribe）</para>
        /// <para>作用：先用 GetTargetMonitorService 校验设备是否已注册/可寻址，未注册直接返回原因；否则调用 ISIPServiceDirector.DeviceCatalogSubscribe 发起订阅。</para>
        /// <para>入参：request.Deviceid —— 设备编码。</para>
        /// <para>返回：DeviceCatalogSubscribeReply.message —— 成功为 "OK"，失败为具体原因。</para>
        /// </summary>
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

        /// <summary>
        /// <para>接口：<c>DeviceCatalog/DeviceCatalogNotify</c> —— 拉取一条目录变更通知（REST: POST /v1/DeviceCatalog/DeviceCatalogNotify）</para>
        /// <para>作用：加锁从 ISIPServiceDirector.NotifyCatalogItem 队列出队一条通知，反序列化为目录项 Item 返回；每次仅取一条，队列为空则返回 null。</para>
        /// <para>入参：无（DeviceCatalogNotifyRequest 为空）。</para>
        /// <para>返回：DeviceCatalogNotifyReply.item —— 单个目录项 Item；异常时 item 为 null。</para>
        /// </summary>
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

        /// <summary>
        /// <para>接口：<c>DeviceCatalog/GetChannels</c> —— 读取平台已落库的通道目录（REST: POST /v1/DeviceCatalog/GetChannels）</para>
        /// <para>作用：直接查询 gb_channel 表，不向设备发 SIP 指令；目录查询/订阅成功后由 DevicePersistenceService 写入。</para>
        /// <para>入参：request.Deviceid —— 设备编码，留空表示全部设备。</para>
        /// <para>返回：GetChannelsReply —— 通道列表、总数、最近更新时间；异常时返回空列表。</para>
        /// </summary>
        public override Task<GetChannelsReply> GetChannels(GetChannelsRequest request, ServerCallContext context)
        {
            var reply = new GetChannelsReply();
            try
            {
                foreach (GB28181.Server.Data.PersistedChannel c in
                         GB28181.Server.Data.DeviceRepository.LoadChannels(request.Deviceid))
                {
                    reply.Channels.Add(new ChannelItem
                    {
                        ChannelId = c.ChannelId ?? "",
                        DeviceId = c.DeviceId ?? "",
                        Name = c.Name ?? "",
                        Manufacturer = c.Manufacturer ?? "",
                        Model = c.Model ?? "",
                        Owner = c.Owner ?? "",
                        CivilCode = c.CivilCode ?? "",
                        Address = c.Address ?? "",
                        ParentId = c.ParentId ?? "",
                        Status = c.Status ?? "",
                        Longitude = c.Longitude,
                        Latitude = c.Latitude,
                        UpdatedAt = c.UpdatedAt ?? ""
                    });

                    // 列表按设备/名称排序，不是按时间，这里单独取最大值给控制台展示
                    if (string.CompareOrdinal(c.UpdatedAt, reply.UpdatedAt) > 0)
                    {
                        reply.UpdatedAt = c.UpdatedAt;
                    }
                }

                reply.Total = reply.Channels.Count;
            }
            catch (Exception ex)
            {
                logger.Error("Exception GRPC GetChannels: " + ex.Message);
            }
            return Task.FromResult(reply);
        }
    }
}
