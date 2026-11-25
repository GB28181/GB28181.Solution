using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using GB28181.App;
using GB28181.Logger4Net;
using GB28181.Servers;
using GB28181.Servers.SIPMessages;
using GB28181.Service.Protos.AsClient.DeviceManagement;
using GB28181.Sys;
using GB28181.Sys.XML;
using Google.Protobuf;
using Grpc.Net.Client;
using NATS.Client;
using Newtonsoft.Json;
using SIPSorcery.SIP;
namespace GB28181.Server.Main
{
    public class MessageHub
    {
        private static readonly ILog logger = AppState.logger;
        private DateTime _keepaliveTime;
        private readonly Queue<HeartBeatEndPoint> _keepAliveQueue = new Queue<HeartBeatEndPoint>();
        private readonly Queue<Catalog> _catalogQueue = new Queue<Catalog>();
        private readonly List<string> _deviceAlarmSubscribed = new List<string>();

        /// <summary>同一设备最近一次目录查询时间（重复注册时节流用）</summary>
        private readonly ConcurrentDictionary<string, DateTime> _lastCatalogQuery =
            new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        /// <summary>目录查询最小间隔：设备通常每 60 秒注册一次，没必要每次都拉全量目录</summary>
        private static readonly TimeSpan CatalogQueryInterval = TimeSpan.FromMinutes(10);
        private ISipMessageCore _sipCoreMessageService;
        private ISIPMonitorCore _sIPMonitorCore;
        private ISIPRegistrarCore _registrarCore;

        public Dictionary<string, DeviceStatus> DeviceStatuses { get; } = new Dictionary<string, DeviceStatus>();

        public ConcurrentDictionary<string, Catalog> Catalogs { get; } = new ConcurrentDictionary<string, Catalog>();
        // 注册事件、目录响应在 SIP 线程并发到达，普通 Dictionary 的 Remove+Add 会相互踩踏
        public ConcurrentDictionary<string, SIPTransaction> GBSIPTransactions { get; } = new ConcurrentDictionary<string, SIPTransaction>();

        private SIPAccount _SIPAccount;

        /// <summary>
        /// 取 DMS（devicemanagementservice）地址。该服务是本项目预留的外部微服务，
        /// 正式部署里并不存在；未配置环境变量时返回 false，调用方直接跳过。
        /// 注意：gRPC 要求 http/https 前缀，历史配置常写成 host:port，
        /// 直接传给 GrpcChannel.ForAddress 会被当成 scheme 解析而抛
        /// "No address resolver configured for the scheme 'devicemanagementservice'"。
        /// </summary>
        private static bool TryGetDmsAddress(out string address)
        {
            address = EnvironmentVariables.DeviceManagementServiceAddress;
            if (string.IsNullOrWhiteSpace(address))
            {
                return false;
            }
            if (!address.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                && !address.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                address = "http://" + address;
            }
            return true;
        }

        public MessageHub(ISipMessageCore sipCoreMessageService, ISIPMonitorCore sIPMonitorCore, ISIPRegistrarCore sipRegistrarCore)
        {
            _sipCoreMessageService = sipCoreMessageService;
            _sIPMonitorCore = sIPMonitorCore;
            _registrarCore = sipRegistrarCore;
            _registrarCore.DeviceAlarmSubscribe += OnDeviceAlarmSubscribeReceived;
            _registrarCore.RPCDmsRegisterReceived += _sipRegistrarCore_RPCDmsRegisterReceived;
        }

        public void OnCatalogReceived(Catalog obj)
        {
            if (Catalogs.TryAdd(obj.DeviceID, obj))
            {
                logger.Debug("OnCatalogReceived: " + JsonConvert.SerializeObject(obj));
            }
            if (GBSIPTransactions.TryGetValue(obj.DeviceID, out SIPTransaction _SIPTransaction))
            {
                // DMS 未配置时下面整段（DMS 建档 + NATS 设备事件）都无事可做：
                // 目录里有几个通道就会抛几次 "No address resolver configured..."，
                // 一次目录上报能刷十几条日志，直接跳过。
                if (!TryGetDmsAddress(out string _))
                {
                    return;
                }
                try
                {
                    obj.DeviceList.Items.FindAll(item => item != null).ForEach(catalogItem =>
                    {
                        var devCata = DevType.GetCataType(catalogItem.DeviceID);
                        if (devCata == DevCataType.Device)
                        {
                            _SIPTransaction.TransactionRequestFrom.URI.User = catalogItem.DeviceID;
                            string gbname = "GB_" + catalogItem.Name;
                            //string gbname = "gb" + _SIPTransaction.TransactionRequest.RemoteSIPEndPoint.Address.ToString();
                            if (!string.IsNullOrEmpty(catalogItem.ParentID) && !obj.DeviceID.Equals(catalogItem.DeviceID))
                            {
                                gbname = "GB_" + catalogItem.Name;
                            }
                            logger.Debug("OnCatalogReceived.DeviceDmsRegister: catalogItem=" + JsonConvert.SerializeObject(catalogItem));

                            //query device info from db
                            string edit = IsDeviceExisted(catalogItem.DeviceID) ? "updated" : "added";

                            //Device Dms Register
                            DeviceDmsRegister(_SIPTransaction, gbname);

                            //Device Edit Event
                            DeviceEditEvent(catalogItem.DeviceID, edit);
                        }
                    });
                }
                catch (Exception ex)
                {
                    // DMS(devicemanagementservice) 是预留的外部服务，本部署没有。
                    // 这里不能让它抛出去：目录事件是组播的，一旦抛出，后面
                    // SIPServiceDirector 的处理器就不会执行，Catalogs 缓存永远为空，
                    // DeviceCatalogQuery 必然 10 秒超时（只会应答查询、不主动上报的设备必现）。
                    logger.Warn("OnCatalogReceived: DMS 同步失败（不影响目录缓存）: " + ex.Message);
                }
            }
        }

        public void OnDeviceStatusReceived(SIPEndPoint arg1, DeviceStatus arg2)
        {
            // 写入来自 SIP 回调线程，读取来自 DeviceStatusReport 的后台线程，
            // Dictionary 非线程安全：两侧都锁同一个对象。
            lock (DeviceStatuses)
            {
                DeviceStatuses.Remove(arg2.DeviceID);
                DeviceStatuses.Add(arg2.DeviceID, arg2);
            }
        }

        internal void OnKeepaliveReceived(SIPEndPoint remoteEP, KeepAlive keapalive, string devId)
        {
            _keepaliveTime = DateTime.Now;
            var hbPoint = new HeartBeatEndPoint()
            {
                RemoteEP = remoteEP,
                Heart = keapalive,
                KeepaliveTime = _keepaliveTime
            };
            _keepAliveQueue.Enqueue(hbPoint);

            //HeartBeatStatuses.Remove(devId);
            //HeartBeatStatuses.Add(devId, hbPoint);
        }

        internal void OnServiceChanged(string msg, ServiceStatus state)
        {
            SetSIPService(msg, state);
        }

        /// <summary>同一设备最近一次上报的 SIP 服务状态（心跳每次都报 Complete，只在变化时打日志）</summary>
        private readonly ConcurrentDictionary<string, ServiceStatus> _lastSipServiceState =
            new ConcurrentDictionary<string, ServiceStatus>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 设置sip服务状态
        /// </summary>
        /// <param name="state">sip状态</param>
        private void SetSIPService(string msg, ServiceStatus state)
        {
            // 设备每 60 秒心跳一次，状态基本恒为 Complete：去重后避免心跳刷屏
            if (_lastSipServiceState.TryGetValue(msg, out ServiceStatus last) && last == state)
            {
                return;
            }
            _lastSipServiceState[msg] = state;
            logger.Debug("SIP Service Status: " + msg + "," + state);
        }

        ///// <summary>
        ///// 目录查询回调
        ///// </summary>
        ///// <param name="cata"></param>
        //public void OnCatalogReceived(Catalog cata)
        //{
        //    _catalogQueue.Enqueue(cata);
        //}

        //设备信息查询回调函数
        private void DeviceInfoReceived(SIPEndPoint remoteEP, DeviceInfo device)
        {
        }

        //设备状态查询回调函数
        private void DeviceStatusReceived(SIPEndPoint remoteEP, DeviceStatus device)
        {
        }

        ///// <summary>
        ///// 录像查询回调
        ///// </summary>
        ///// <param name="record"></param>
        //internal void OnRecordInfoReceived(RecordInfo record)
        //{
        //    SetRecord(record);
        //}

        //private void SetRecord(RecordInfo record)
        //{
        //    foreach (var item in record.RecordItems.Items)
        //    {
        //    }
        //}

        //internal void OnNotifyCatalogReceived(NotifyCatalog notify)
        //{
        //    if (notify.DeviceList == null)
        //    {
        //        return;
        //    }
        //    new Action(() =>
        //    {
        //        foreach (var item in notify.DeviceList.Items)
        //        {
        //        }
        //    }).BeginInvoke(null, null);
        //}

        /// <summary>
        /// 报警订阅
        /// </summary>
        /// <param name="sIPTransaction"></param>
        /// <param name="sIPAccount"></param>
        internal void OnDeviceAlarmSubscribeReceived(SIPTransaction sIPTransaction)
        {
            try
            {
                string keyDeviceAlarmSubscribe = sIPTransaction.RemoteEndPoint.ToString() + " - " + sIPTransaction.TransactionRequestFrom.URI.User;
                //if (!_deviceAlarmSubscribed.Contains(keyDeviceAlarmSubscribe))
                //{
                //_sIPMonitorCore.DeviceControlResetAlarm(sIPTransaction.RemoteEndPoint, sIPTransaction.TransactionRequestFrom.URI.User);
                //logger.Debug("Device Alarm Reset: " + keyDeviceAlarmSubscribe);
                //_sIPMonitorCore.DeviceAlarmSubscribe(sIPTransaction.RemoteEndPoint, sIPTransaction.TransactionRequestFrom.URI.User);
                //logger.Debug("Device Alarm Subscribe: " + keyDeviceAlarmSubscribe);
                //_deviceAlarmSubscribed.Add(keyDeviceAlarmSubscribe);
                //}
            }
            catch (Exception ex)
            {
                logger.Error("OnDeviceAlarmSubscribeReceived: " + ex.Message);
            }
        }
        /// <summary>
        /// 设备报警
        /// </summary>
        /// <param name="alarm"></param>
        internal void OnAlarmReceived(Alarm alarm)
        {
            try
            {
                //logger.Debug("OnAlarmReceived started.");
                Event.Alarm alm = new Event.Alarm();
                alm.AlarmType = alm.AlarmType = Event.Alarm.Types.AlarmType.CrossingLine;
                //switch (alarm.AlarmMethod)
                //{
                //    case "1":
                //        break;
                //    case "2":
                //        alm.AlarmType = Event.Alarm.Types.AlarmType.AlarmOutput;
                //        break;
                //}
                alm.Detail = alarm.AlarmDescription ?? string.Empty;
                //alm.DeviceID = alarm.DeviceID;//dms deviceid
                //alm.DeviceName = alarm.DeviceID;//dms name

                //devicemanagementservice 是预留的服务标识(暂命名为设备管理服务).目前没有这个服务.
                //需要你的微服务架构中实现一个设备资产以及一个配置管理服务(或者二合一的资源管服务)
                //以达到两个目的：1、用来为当前GB服务提供启动配置，2、为GB收到注册的设备/平台信息，提供全平台的统一的存储服务.
                //未配置时整段跳过：DMS 查询与历史 NATS 转发都依赖它，继续执行只会每条报警抛一次异常。
                if (TryGetDmsAddress(out string dmsAddress))
                {
                    logger.Debug("Device Management Service Address: " + dmsAddress);
                    var channel = GrpcChannel.ForAddress(dmsAddress);
                    var client = new DevicesManager.DevicesManagerClient(channel);
                    var _rep = new QueryGBDeviceByGBIDsResponse();
                    var req = new QueryGBDeviceByGBIDsRequest();
                    logger.Debug("OnAlarmReceived Alarm: " + JsonConvert.SerializeObject(alarm));
                    req.GbIds.Add(alarm.DeviceID);
                    // 加超时：DMS 不可达时不能把 SIP 消息分发线程长时间阻塞在这里
                    _rep = client.QueryGBDeviceByGBIDs(req, deadline: DateTime.UtcNow.AddSeconds(2));
                    if (_rep.Devices != null && _rep.Devices.Count > 0)
                    {
                        alm.DeviceID = _rep.Devices[0].GBID;
                        alm.DeviceName = _rep.Devices[0].Name;
                        logger.Debug("QueryGBDeviceByGBIDsRequest-Alarm .Devices: " + _rep.Devices[0].ToString());
                    }
                    else
                    {
                        // 原来这里在 if 之外又取了一次 _rep.Devices[0]：
                        // DMS 里查不到该设备（很常见）会抛 IndexOutOfRange，导致后面的 NATS 发布与报警回执都被跳过
                        logger.Debug("QueryGBDeviceByGBIDsResponse Devices.Count: " + (_rep.Devices == null ? 0 : _rep.Devices.Count));
                    }
                    UInt64 timeStamp = (UInt64)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, 0)).TotalSeconds;
                    alm.EndTime = timeStamp;
                    alm.StartTime = timeStamp;

                    Message message = new Message();
                    Dictionary<string, string> dic = new Dictionary<string, string>
                    {
                        { "Content-Type", "application/octet-stream" }
                    };
                    message.Header = dic;
                    message.Body = alm.ToByteArray();

                    byte[] payload = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(message));
                    string subject = Event.AlarmTopic.OriginalAlarmTopic.ToString();//"OriginalAlarmTopic"
                    #region
                    Options opts = ConnectionFactory.GetDefaultOptions();
                    opts.Url = EnvironmentVariables.GBNatsChannelAddress ?? Defaults.Url;
                    logger.Debug("GB Nats Channel Address: " + opts.Url);
                    using (IConnection c = new ConnectionFactory().CreateConnection(opts))
                    {
                        c.Publish(subject, payload);
                        c.Flush();
                        logger.Debug("Device alarm created connection and published.");
                    }
                    #endregion
                }

                new Action(() =>
                {
                    logger.Debug("OnAlarmReceived AlarmResponse: " + alm.ToString());

                    // 报警可能来自未纳管的设备：直接索引字典会抛 KeyNotFoundException
                    ISIPMonitorCore monitor;
                    if (_sipCoreMessageService.NodeMonitorService.TryGetValue(alarm.DeviceID, out monitor)
                        && monitor != null)
                    {
                        monitor.AlarmResponse(alarm);
                    }
                    else
                    {
                        logger.Warn("收到未纳管设备的报警，未回执：DeviceID=" + alarm.DeviceID);
                    }
                }).Invoke();
            }
            catch (Exception ex)
            {
                logger.Error("OnAlarmReceived Exception: " + ex.Message);
            }
        }

        /// <summary>
        /// 设备状态上报（NATS 微服务体系用）。
        /// 说明：控制台的在线判定走 DeviceCommRegistry，这里只服务于历史的外部消息总线；
        /// 本方法现在可被 CancellationToken 打断，避免 Stop 后线程永久驻留。
        /// </summary>
        internal void DeviceStatusReport(CancellationToken token)
        {
            //logger.Debug("DeviceStatusReport started.");
            // var pre = new TimeSpan(DateTime.Now.Ticks);
            // DMS 未配置（正式部署没有该服务）时整个循环无事可做：直接返回，
            // 避免每 8 秒抛一次 "No address resolver configured..." 把日志刷满。
            if (!TryGetDmsAddress(out string dmsAddress))
            {
                logger.Debug("DeviceStatusReport: 未配置 DMS 地址，跳过设备状态上报线程");
                return;
            }
            while (!token.IsCancellationRequested)
            {
                //report status every 8 seconds（可被 Stop 打断）
                if (token.WaitHandle.WaitOne(8000))
                {
                    break;
                }
                try
                {
                    foreach (string deviceid in _sipCoreMessageService.NodeMonitorService.Keys)
                    {
                        //if not device then skip
                        if (!DevType.GetCataType(deviceid).Equals(DevCataType.Device)) continue;

                        Event.Status stat = new Event.Status
                        {
                            Status_ = false,
                            OccurredTime = (UInt64)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, 0)).TotalSeconds
                        };
                        #region waiting DeviceStatuses add in for 500 Milliseconds
                        _sipCoreMessageService.DeviceStateQuery(deviceid);
                        // 用 Stopwatch 计总时长：原实现用 TimeSpan.Milliseconds 只取毫秒分量，
                        // 超过 1 秒后分量会回绕，判断不可靠。
                        Stopwatch waitStatus = Stopwatch.StartNew();
                        while (true)
                        {
                            lock (DeviceStatuses)
                            {
                                if (DeviceStatuses.ContainsKey(deviceid))
                                {
                                    //on line
                                    stat.Status_ = DeviceStatuses[deviceid].Status.Equals("ON");
                                    //logger.Debug("Device status of [" + deviceid + "]: " + DeviceStatuses[deviceid].Status);
                                    DeviceStatuses.Remove(deviceid);
                                    break;
                                }
                            }
                            if (waitStatus.ElapsedMilliseconds > 500)
                            {
                                //off line
                                //logger.Debug("Device status of [" + deviceid + "]: OFF");
                                break;
                            }
                            if (token.WaitHandle.WaitOne(100))
                            {
                                return;
                            }
                        }
                        #endregion
                        //devicemanagementservice 是预留的服务标识(暂命名为设备管理服务).目前没有这个服务.
                        //需要你的微服务架构中实现一个设备资产以及一个配置管理服务(或者二合一的资源管服务)
                        //以达到两个目的：1、用来为当前GB服务提供启动配置，2、为GB收到注册的设备/平台信息，提供全平台的统一的存储服务.
                        var channel = GrpcChannel.ForAddress(dmsAddress);
                        var client = new DevicesManager.DevicesManagerClient(channel);
                        QueryGBDeviceByGBIDsResponse rep = new QueryGBDeviceByGBIDsResponse();
                        QueryGBDeviceByGBIDsRequest req = new QueryGBDeviceByGBIDsRequest();
                        req.GbIds.Add(deviceid);
                        rep = client.QueryGBDeviceByGBIDs(req);
                        if (rep.Devices != null && rep.Devices.Count > 0)
                        {
                            stat.DeviceID = rep.Devices[0].Guid;
                            stat.DeviceName = rep.Devices[0].Name;

                            Message message = new Message();
                            Dictionary<string, string> dic = new Dictionary<string, string>
                            {
                                { "Content-Type", "application/octet-stream" }
                            };
                            message.Header = dic;
                            message.Body = stat.ToByteArray();
                            byte[] payload = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(message));
                            string subject = Event.StatusTopic.OriginalStatusTopic.ToString();
                            #region
                            Options opts = ConnectionFactory.GetDefaultOptions();
                            opts.Url = EnvironmentVariables.GBNatsChannelAddress ?? Defaults.Url;
                            using IConnection c = new ConnectionFactory().CreateConnection(opts);
                            c.Publish(subject, payload);
                            c.Flush();
                            #endregion
                        }
                        else
                        {
                            logger.Debug("QueryGBDeviceByGBIDsRequest: Devices[" + deviceid + "] can't be found in database");
                            continue;
                        }
                        //logger.Debug("QueryGBDeviceByGBIDsRequest-Status .Devices: " + rep.Devices[0].ToString());
                    }
                }
                catch (Exception ex)
                {
                    logger.Error("DeviceStatusReport Exception: " + ex.Message);
                }
            }
        }

        /// <summary>
        /// 设备注册事件
        /// </summary>
        /// <param name="sipTransaction"></param>
        /// <param name="sIPAccount"></param>
        private void _sipRegistrarCore_RPCDmsRegisterReceived(SIPTransaction sipTransaction, GB28181.App.SIPAccount sIPAccount)
        {
            try
            {
                _SIPAccount = sIPAccount;
                string deviceid = sipTransaction.TransactionRequestFrom.URI.User;

                //GB SIPTransactions Dictionary
                GBSIPTransactions.TryRemove(deviceid, out _);
                GBSIPTransactions[deviceid] = sipTransaction;

                //Device Catalog Query
                // 设备通常每 60 秒重注册一次，没必要每次都拉全量目录：
                // 只有「离线→在线」跃变（首次上线、掉线重连）或超过节流间隔时才查询。
                if (ShouldQueryCatalog(deviceid))
                {
                    _sipCoreMessageService.DeviceCatalogQuery(deviceid);
                    // 发送成功后才记时间：查询抛异常（如 SIP 栈异常）时下次注册还能重试
                    _lastCatalogQuery[deviceid] = DateTime.Now;
                }

                ////query device info from db
                //string edit = IsDeviceExisted(deviceid) ? "updated" : "added";

                ////Device Dms Register
                //DeviceDmsRegister(sipTransaction,"gb");

                ////Device Edit Event
                //DeviceEditEvent(deviceid, edit);
            }
            catch (Exception ex)
            {
                logger.Error("_sipRegistrarCore_RPCDmsRegisterReceived Exception: " + ex.Message);
            }
        }
        /// <summary>
        /// 是否需要重新查询目录：离线→在线跃变（首次上线、掉线重连）必查；
        /// 其余重复注册按 <see cref="CatalogQueryInterval"/> 节流，避免每分钟全量拉一次目录。
        /// </summary>
        private bool ShouldQueryCatalog(string deviceId)
        {
            if (DeviceCommRegistry.JustCameOnline(deviceId, TimeSpan.FromSeconds(30))) { return true; }
            return !_lastCatalogQuery.TryGetValue(deviceId, out DateTime last)
                   || DateTime.Now - last >= CatalogQueryInterval;
        }

        private void DeviceDmsRegister(SIPTransaction sipTransaction, string gbname)
        {
            try
            {
                //Device insert into database
                Device _device = new Device();
                SIPRequest sipRequest = sipTransaction.TransactionRequest;
                _device.Guid = Guid.NewGuid().ToString();
                _device.IP = sipTransaction.TransactionRequest.RemoteSIPEndPoint.Address.ToString();//IPC
                _device.Name = gbname;
                _device.LoginUser.Add(new LoginUser() { LoginName = _SIPAccount.SIPUsername ?? "admin", LoginPwd = _SIPAccount.SIPPassword ?? "123456" });//same to GB config service
                _device.Port = Convert.ToUInt32(sipTransaction.TransactionRequest.RemoteSIPEndPoint.Port);//5060
                _device.GBID = sipTransaction.TransactionRequestFrom.URI.User;//42010000001180000184
                _device.PtzType = 0;
                _device.ProtocolType = 0;
                _device.ShapeType = ShapeType.Dome;
                //var options = new List<ChannelOption> { new ChannelOption(ChannelOptions.MaxMessageLength, int.MaxValue) };

                //devicemanagementservice 是预留的服务标识(暂命名为设备管理服务).目前没有这个服务.
                //未配置时直接返回：原来用不带 http:// 的兜底地址，GrpcChannel.ForAddress 会把它当 scheme 抛异常
                if (!TryGetDmsAddress(out string dmsAddress))
                {
                    return;
                }
                logger.Debug("Device Management Service Address: " + dmsAddress);
                var channel = GrpcChannel.ForAddress(dmsAddress);
                var client = new DevicesManager.DevicesManagerClient(channel);
                //if (!_sipCoreMessageService.NodeMonitorService.ContainsKey(_device.GBID))
                //{
                //    AddDeviceRequest _AddDeviceRequest = new AddDeviceRequest();
                //    _AddDeviceRequest.Device.Add(_device);
                //    _AddDeviceRequest.LoginRoleId = "XXXX";
                //    var reply = client.AddDevice(_AddDeviceRequest);
                //    if (reply.Status == OP_RESULT_STATUS.OpSuccess)
                //    {
                //        logger.Debug("Device[" + sipTransaction.TransactionRequest.RemoteSIPEndPoint + "] have added registering DMS service.");
                //        DeviceEditEvent(_device.GBID, "add");
                //    }
                //    else
                //    {
                //        logger.Error("_sipRegistrarCore_RPCDmsRegisterReceived.AddDevice: " + reply.Status.ToString());
                //    }
                //}
                //else
                //{
                //    UpdateDeviceRequest _UpdateDeviceRequest = new UpdateDeviceRequest();
                //    _UpdateDeviceRequest.DeviceItem.Add(_device);
                //    _UpdateDeviceRequest.LoginRoleId = "XXXX";
                //    var reply = client.UpdateDevice(_UpdateDeviceRequest);
                //    if (reply.Status == OP_RESULT_STATUS.OpSuccess)
                //    {
                //        logger.Debug("Device[" + sipTransaction.TransactionRequest.RemoteSIPEndPoint + "] have updated registering DMS service.");
                //    }
                //    else
                //    {
                //        logger.Error("_sipRegistrarCore_RPCDmsRegisterReceived.UpdateDevice: " + reply.Status.ToString());
                //    }
                //}

                //add & update device
                AddDeviceRequest _AddDeviceRequest = new AddDeviceRequest();
                _AddDeviceRequest.Device.Add(_device);
                _AddDeviceRequest.LoginRoleId = "XXXX";
                var reply = client.AddDevice(_AddDeviceRequest);
                if (reply.Status == OP_RESULT_STATUS.OpSuccess)
                {
                    logger.Debug("Device added into DMS service: " + JsonConvert.SerializeObject(_device));
                }
                else
                {
                    logger.Warn("DeviceDmsRegister.AddDevice: " + reply.Status.ToString());
                }
            }
            catch (Exception ex)
            {
                logger.Error("DeviceDmsRegister Exception: " + ex.Message);
            }
        }
        /// <summary>
        /// query device info from db
        /// </summary>
        /// <param name="deviceid"></param>
        /// <returns></returns>
        private bool IsDeviceExisted(string deviceid)
        {
            bool tf = false;
            // DMS 未配置时视为「库里没有该设备」，避免每次目录刷新都抛异常
            if (!TryGetDmsAddress(out string dmsAddress))
            {
                return false;
            }
            logger.Debug("Device Management Service Address: " + dmsAddress);
            var channel = GrpcChannel.ForAddress(dmsAddress);
            var client = new DevicesManager.DevicesManagerClient(channel);
            QueryGBDeviceByGBIDsResponse rep = new QueryGBDeviceByGBIDsResponse();
            QueryGBDeviceByGBIDsRequest req = new QueryGBDeviceByGBIDsRequest();
            req.GbIds.Add(deviceid);
            rep = client.QueryGBDeviceByGBIDs(req);
            tf = rep.Devices.Count > 0;
            return tf;
        }

        /// <summary>
        /// 设备编辑事件
        /// </summary>
        internal void DeviceEditEvent(string DeviceID, string edittype)
        {
            try
            {
                Event.Event evt = new Event.Event
                {
                    EventType = Event.Event.Types.EventType.MediaConfigurationChanged,
                    Detail = "DeviceEditEvent: " + edittype + " " + DeviceID,
                    OccurredTime = (UInt64)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, 0)).TotalSeconds
                };

                //devicemanagementservice 是预留的服务标识(暂命名为设备管理服务).目前没有这个服务.
                //未配置时直接返回，避免 GrpcChannel.ForAddress 把 host:port 当 scheme 抛异常
                if (!TryGetDmsAddress(out string dmsAddress))
                {
                    return;
                }
                var channel = GrpcChannel.ForAddress(dmsAddress);
                var client = new DevicesManager.DevicesManagerClient(channel);
                QueryGBDeviceByGBIDsResponse rep = new QueryGBDeviceByGBIDsResponse();
                QueryGBDeviceByGBIDsRequest req = new QueryGBDeviceByGBIDsRequest();
                req.GbIds.Add(DeviceID);
                rep = client.QueryGBDeviceByGBIDs(req);
                if (rep.Devices.Count > 0)
                {
                    evt.DeviceID = rep.Devices[0].Guid;
                    evt.DeviceName = rep.Devices[0].Name;
                    logger.Debug("DeviceEditEvent: " + edittype + " " + rep.Devices[0].ToString());
                }
                else
                {
                    logger.Warn("DeviceEditEvent: Devices[" + DeviceID + "] can't be found in database");
                    return;
                }

                Message message = new Message();
                Dictionary<string, string> dic = new Dictionary<string, string>
                {
                    { "Content-Type", "application/octet-stream" }
                };
                message.Header = dic;
                message.Body = evt.ToByteArray();
                byte[] payload = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(message));
                string subject = Event.EventTopic.OriginalEventTopic.ToString();//"OriginalEventTopic"
                #region
                Options opts = ConnectionFactory.GetDefaultOptions();
                opts.Url = EnvironmentVariables.GBNatsChannelAddress ?? Defaults.Url;
                using IConnection c = new ConnectionFactory().CreateConnection(opts);
                c.Publish(subject, payload);
                c.Flush();
                logger.Debug("Device add/update event published.");
                #endregion
            }
            catch (Exception ex)
            {
                logger.Error("DeviceEditEvent Exception: " + ex.Message);
            }
        }

        //internal void OnDeviceStatusReceived(SIPEndPoint remoteEP, DeviceStatus device)
        //{
        //    var msg = "DeviceID:" + device.DeviceID +
        //         "\r\nResult:" + device.Result +
        //         "\r\nOnline:" + device.Online +
        //         "\r\nState:" + device.Status;
        //    new Action(() =>
        //    {
        //    }).Invoke();
        //}

        /// <summary>
        /// 设备信息查询响应。
        /// 说明：这几个处理器被挂在 SIP 消息分发链路上（见 MainProcess），原先直接 throw
        /// NotImplementedException —— 设备只要回一次 DeviceInfo/PresetQuery/MediaStatus/
        /// ConfigDownload 响应，异常就会抛回分发线程。这里改为只记录日志，
        /// 响应数据由 SIPServiceDirector 缓存后经 REST 对外提供。
        /// </summary>
        internal void OnDeviceInfoReceived(SIPEndPoint arg1, DeviceInfo arg2)
        {
            try
            {
                logger.Debug("OnDeviceInfoReceived: " + (arg2 == null ? "null" : arg2.DeviceID));
            }
            catch (Exception ex)
            {
                logger.Error("OnDeviceInfoReceived Exception: " + ex.Message);
            }
        }

        internal void OnMediaStatusReceived(SIPEndPoint arg1, MediaStatus arg2)
        {
            try
            {
                logger.Debug("OnMediaStatusReceived: " + (arg2 == null ? "null" : arg2.DeviceID));
            }
            catch (Exception ex)
            {
                logger.Error("OnMediaStatusReceived Exception: " + ex.Message);
            }
        }

        internal void OnPresetQueryReceived(SIPEndPoint arg1, PresetInfo arg2)
        {
            try
            {
                logger.Debug("OnPresetQueryReceived: " + (arg2 == null ? "null" : arg2.DeviceID));
            }
            catch (Exception ex)
            {
                logger.Error("OnPresetQueryReceived Exception: " + ex.Message);
            }
        }

        internal void OnDeviceConfigDownloadReceived(SIPEndPoint arg1, DeviceConfigDownload arg2)
        {
            try
            {
                logger.Debug("OnDeviceConfigDownloadReceived: " + (arg2 == null ? "null" : arg2.DeviceID));
            }
            catch (Exception ex)
            {
                logger.Error("OnDeviceConfigDownloadReceived Exception: " + ex.Message);
            }
        }
        internal void OnResponseCodeReceived(SIPResponseStatusCodesEnum status, string msg, SIPEndPoint remoteEP)
        {
            logger.Debug("OnResponseCodeReceived: " + msg);
        }
    }

    /// <summary>
    /// 心跳
    /// </summary>
    public class HeartBeatEndPoint
    {
        /// <summary>
        /// 远程终结点
        /// </summary>
        public SIPEndPoint RemoteEP { get; set; }

        /// <summary>
        /// 心跳周期
        /// </summary>
        public KeepAlive Heart { get; set; }

        public DateTime KeepaliveTime { get; set; }
    }

    public class Message
    {
        public Dictionary<string, string> Header { get; set; }
        public byte[] Body { get; set; }
    }
}