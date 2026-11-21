using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using GB28181.Net;
using GB28181.Servers.SIPMonitor;
using GB28181.Sys.XML;
using SIPSorcery.SIP;

namespace GB28181.Servers.SIPMessages
{
    public interface ISipMessageCore
    {

        SIPEndPoint LocalEP { get; set; }

        string LocalSIPId { get; set; }

        ISIPTransport Transport { get; }

        ConcurrentDictionary<string, ISIPMonitorCore> NodeMonitorService { get; }

        void Start();
        void Stop();

        int[] SetMediaPort();

        void SendReliableRequest(SIPEndPoint remoteEP, SIPRequest request);

        void SendRequest(SIPEndPoint remoteEP, SIPRequest request);

        string GetReceiveIP(string content);

        int GetReceivePort(string content, SDPMediaTypesEnum sDPMediaTypes);

        /// <summary>从 SDP 的 y= 行取 SSRC（没有则返回 0）</summary>
        uint GetSSRC(string content);

        /// <summary>从 SDP 取媒体源描述 f= 行（GB/T 28181 下载/回放 SDP；没有则返回 null）</summary>
        string GetMediaSource(string content);

        /// <summary>从 SDP 的 m= 行解析媒体格式 payload 列表（如 [96,98,99]；取第一个媒体行）</summary>
        List<int> GetMediaFormats(string content);

        void AddMessageRequest(SIPEndPoint localEP, SIPEndPoint remoteEP, SIPRequest request);

        void AddMessageResponse(SIPEndPoint localEP, SIPEndPoint remoteEP, SIPResponse response);

        void PtzControl(PTZCommand ptzcmd, int dwSpeed, string deviceId);
        void DeviceStateQuery(string deviceId);

        void DeviceCatalogQuery();
        void DeviceCatalogQuery(string deviceId);
        void DeviceCatalogSubscribe(string deviceId);

        /// <summary>
        /// 目录订阅 / 取消订阅（expires=0 表示退订，见 RFC3265）
        /// </summary>
        void DeviceCatalogSubscribe(SIPEndPoint remoteEP, string remoteID, int expires);
        int RecordFileQuery(string deviceId, DateTime startTime, DateTime endTime, string type);


        #region 事件
        /// <summary>
        /// sip服务状态
        /// </summary>
        event Action<string, ServiceStatus> OnServiceChanged;

        /// <summary>
        /// 录像文件接收
        /// </summary>
        event Action<RecordInfo> OnRecordInfoReceived;

        /// <summary>
        /// 设备目录接收
        /// </summary>
        event Action<Catalog> OnCatalogReceived;

        /// <summary>
        /// 设备目录通知
        /// </summary>
        event Action<NotifyCatalog> OnNotifyCatalogReceived;

        /// <summary>
        /// 语音广播通知
        /// </summary>
        event Action<VoiceBroadcastNotify> OnVoiceBroadcaseReceived;

        /// <summary>
        /// 报警通知
        /// </summary>
        event Action<Alarm> OnAlarmReceived;

        /// <summary>
        /// 平台之间心跳接收
        /// </summary>
        event Action<SIPEndPoint, KeepAlive, string> OnKeepaliveReceived;
        /// <summary>
        /// 设备状态查询接收
        /// </summary>
        event Action<SIPEndPoint, DeviceStatus> OnDeviceStatusReceived;
        /// <summary>
        /// 设备信息查询接收
        /// </summary>
        event Action<SIPEndPoint, DeviceInfo> OnDeviceInfoReceived;

        /// <summary>
        /// 设备配置查询接收
        /// </summary>
        event Action<SIPEndPoint, DeviceConfigDownload> OnDeviceConfigDownloadReceived;
        /// <summary>
        /// 历史媒体发送结束接收
        /// </summary>
        event Action<SIPEndPoint, MediaStatus> OnMediaStatusReceived;

        /// <summary>
        /// 设备侧媒体会话已结束（收到 MediaStatus 结束通知 / 设备主动 BYE）。
        /// 参数：设备编码 + CallId；CallId 为空表示该设备所有实时会话均已结束。
        /// </summary>
        event Action<string, string> OnLiveSessionClosed;

        /// <summary>
        /// 设备离线后重新上线（REGISTER / 心跳触发的离线→在线跃变）。
        /// 参数：设备编码。上层据此清理该设备所有通道的实时会话复用缓存并补发 BYE：
        /// 摄像头重启后设备侧会话已经不存在，而平台缓存仍认为可复用，会让新点播拿到死流名。
        /// </summary>
        event Action<string> OnDeviceReconnected;

        /// <summary>
        /// 响应状态码接收
        /// </summary>
        event Action<SIPResponseStatusCodesEnum, string, SIPEndPoint> OnResponseCodeReceived;

        /// <summary>
        /// 预置位查询接收
        /// </summary>
        event Action<SIPEndPoint, PresetInfo> OnPresetQueryReceived;

        /// <summary>
        /// 移动设备位置数据上报接收
        /// </summary>
        event Action<SIPEndPoint, MobilePositionNotify> OnMobilePositionReceived;

        #endregion



    }
}
