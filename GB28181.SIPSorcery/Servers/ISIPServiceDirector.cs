using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading.Tasks;
using GB28181.Sys.XML;

namespace GB28181.Servers
{
    /// <summary>
    /// 一路实时点播会话的复用信息（点播成功后登记，供后续同通道点播复用，避免向设备重复要流）。
    /// </summary>
    public sealed class LiveSessionInfo
    {
        public string SessionId;
        public string Ipaddr;
        public int Port;
        public uint Ssrc;
        public int Sequence;
        public DateTime LastUsed;
    }

    public interface ISIPServiceDirector
    {
        Dictionary<string, Catalog> Catalogs { get; }
        Queue<NotifyCatalog.Item> NotifyCatalogItem { get; }
        ISIPMonitorCore GetTargetMonitorService(string gbid);
        Dictionary<string, DeviceStatus> DeviceStatuses { get; }
        Dictionary<string, RecordInfo> RecordInfoes { get; }
        /// <summary>
        /// 点播会话保活表：key = 设备编码 + "," + CallId，value = 最近一次保活时间。
        /// 用并发字典而不是 List&lt;Dictionary&gt;：gRPC 线程会同时增删/遍历，
        /// List 既可能抛 InvalidOperationException，Stop 后又没有清理点（只增不减）。
        /// </summary>
        ConcurrentDictionary<string, DateTime> VideoSessionAlive { get; }

        /// <summary>
        /// 设备信息查询响应缓存（key=设备编码），设备异步上报后由业务层读取
        /// </summary>
        Dictionary<string, DeviceInfo> DeviceInfos { get; }

        /// <summary>
        /// 预置位查询响应缓存（key=设备编码）
        /// </summary>
        Dictionary<string, PresetInfo> PresetInfos { get; }

        /// <summary>
        /// 设备配置查询（ConfigDownload）响应缓存（key=设备编码）
        /// </summary>
        Dictionary<string, DeviceConfigDownload> DeviceConfigs { get; }

        /// <summary>
        /// 设备主动上报的报警队列（队列式，供接口逐条拉取）
        /// </summary>
        Queue<Alarm> Alarms { get; }

        /// <summary>
        /// 语音广播通知队列（队列式，供接口逐条拉取）
        /// </summary>
        Queue<VoiceBroadcastNotify> VoiceBroadcasts { get; }

        /// <summary>
        /// 移动设备位置数据上报队列（队列式，供接口逐条拉取）
        /// </summary>
        Queue<MobilePositionNotify> MobilePositions { get; }

        //ip/port/protocol/ 
        Task<Tuple<string, int, GB28181.SIPHeader, ProtocolType>> RealVideoReq(string gbid, int[] mediaPort, string receiveIP);
        Task<Tuple<string, int, GB28181.SIPHeader, ProtocolType>> BackVideoReq(string gbid, int[] mediaPort, string receiveIP, ulong beginTime, ulong endTime);

        /// <summary>
        /// 取最近一次点播时设备在 200 OK SDP 里回的 SSRC（y=）；没有则 0。
        /// ZLM 用它的十六进制作为流名，控制台据此拼播放地址。
        /// </summary>
        uint GetSessionSsrc(string gbid);

        //Stop 
        bool Stop(string gbid, string sessionid);

        /// <summary>
        /// 实时点播会话复用：登记（点播成功后调用）。
        /// </summary>
        void MarkLiveSession(string gbid, LiveSessionInfo info);

        /// <summary>
        /// 实时点播会话复用：检查并占位（StartLive 进入协商前调用）。
        /// 返回可复用会话时 canNegotiate=false，调用方直接复用；返回 null 且
        /// canNegotiate=true 表示调用方已拿到占位、可以继续发 INVITE；返回 null 且
        /// canNegotiate=false 表示同通道另有请求正在协商（等待超时），调用方应直接失败。
        /// </summary>
        LiveSessionInfo ReserveLiveSession(string gbid, out bool canNegotiate);

        /// <summary>实时点播会话复用：协商成功，把占位替换为真实会话信息。</summary>
        void CompleteLiveSession(string gbid, LiveSessionInfo info);

        /// <summary>实时点播会话复用：协商失败/取消，清除占位。</summary>
        void AbortLiveSession(string gbid);

        /// <summary>实时点播会话复用：停止会话后清理缓存（匹配 sessionId）。</summary>
        void RemoveLiveSession(string gbid, string sessionId);

        /// <summary>
        /// Device Catalog Query
        /// </summary>
        /// <param name="deviceId"></param>
        void DeviceCatalogQuery(string deviceId);
        /// <summary>
        /// Device Catalog Subscribe
        /// </summary>
        /// <param name="deviceId"></param>
        void DeviceCatalogSubscribe(string deviceId);
        /// <summary>
        /// PTZ Control
        /// </summary>
        /// <param name="ptzCommand"></param>
        /// <param name="speed"></param>
        /// <param name="deviceid"></param>
        void PtzControl(SIPMonitor.PTZCommand ptzCommand, int speed, string deviceid);
        void DeviceStateQuery(string deviceid);
        int RecordFileQuery(string deviceId, DateTime startTime, DateTime endTime, string type);
        Task<Tuple<string, int, GB28181.SIPHeader, ProtocolType>> VideoDownloadReq(DateTime beginTime, DateTime endTime, string gbid, int[] mediaPort, string receiveIP);
        bool BackVideoStopPlayingControlReq(string gbid, string sessionid);
        bool BackVideoPlaySpeedControlReq(string gbid, string sessionid, float scale);
        bool BackVideoPauseControlReq(string gbid, string sessionid);
        bool BackVideoContinuePlayingControlReq(string gbid, string sessionid);
        bool BackVideoPlayPositionControlReq(string gbid, string sessionid, long time);
    }
}
