using System;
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
        /// <summary>本次点播下发给设备的媒体接收 IP（平台侧流媒体地址，用于复用前校验）。</summary>
        public string RecvIp;
        /// <summary>本次点播下发给设备的媒体接收端口（平台侧流媒体收流端口，用于复用前校验）。</summary>
        public int RecvPort;
    }

    /// <summary>
    /// 一路点播会话的保活快照（供心跳超时清扫判断该不该主动停流）。
    /// </summary>
    public sealed class KeepAliveInfo
    {
        /// <summary>保活键：设备/通道编码 + "," + 会话标识</summary>
        public string Key;
        /// <summary>最后一次心跳时间</summary>
        public DateTime LastSeen;
        /// <summary>业务类型：0=实时 1=回放 2=下载</summary>
        public int BusinessType;
        /// <summary>
        /// 是否收到过 KeepAlive。只有心跳过的会话才参与超时停流，
        /// 避免误停「不调用保活接口」的第三方接口调用方发起的点播。
        /// </summary>
        public bool HeartbeatSeen;
    }

    public interface ISIPServiceDirector
    {
        Queue<NotifyCatalog.Item> NotifyCatalogItem { get; }
        ISIPMonitorCore GetTargetMonitorService(string gbid);

        /// <summary>
        /// 通道编码 → 所属设备编码 的兜底解析器。
        /// 目录缓存（SIP 上报）在服务重启后是空的，此时按通道编码点播/控制会解析不到设备；
        /// 服务端启动时把「从持久化数据查通道归属」的实现注入进来，缓存未命中时用它兜底。
        /// </summary>
        void SetChannelDeviceResolver(Func<string, string> resolver);

        // ---- 设备异步上报结果缓存（AppCache：滑动过期自动清理，无需外部移除）----

        /// <summary>目录查询响应缓存读取（key=设备编码）</summary>
        bool TryGetCatalog(string deviceId, out Catalog catalog);

        /// <summary>设备状态缓存读取（key=设备编码）</summary>
        bool TryGetDeviceStatus(string deviceId, out DeviceStatus status);

        /// <summary>录像检索响应缓存读取（key=设备编码）</summary>
        bool TryGetRecordInfo(string deviceId, out RecordInfo info);

        /// <summary>设备信息查询响应缓存读取/清除（key=设备编码）</summary>
        bool TryGetDeviceInfo(string deviceId, out DeviceInfo info);
        void RemoveDeviceInfo(string deviceId);

        /// <summary>预置位查询响应缓存读取/清除（key=设备编码）</summary>
        bool TryGetPresetInfo(string deviceId, out PresetInfo info);
        void RemovePresetInfo(string deviceId);

        /// <summary>设备配置查询（ConfigDownload）响应缓存读取/清除（key=设备编码）</summary>
        bool TryGetDeviceConfig(string deviceId, out DeviceConfigDownload config);
        void RemoveDeviceConfig(string deviceId);

        // ---- 点播会话保活表（key = 设备编码 + "," + CallId，滑动过期自动清理）----

        /// <summary>刷新保活（KeepAlive 接口调用），同时标记该会话「客户端有心跳」</summary>
        void SetKeepAlive(string key);

        /// <summary>登记/刷新保活，并记录业务类型（0=实时 1=回放 2=下载）</summary>
        void SetKeepAlive(string key, int businessType);

        /// <summary>保活表快照（含业务类型、是否收到过心跳；供心跳超时清扫）</summary>
        IEnumerable<KeepAliveInfo> GetAllKeepAliveInfo();

        /// <summary>保活记录是否存在且未过期</summary>
        bool ContainsKeepAlive(string key);

        /// <summary>摘除保活记录（Stop/BYE/会话收尾）；返回是否存在（供判断会话是否曾被跟踪）</summary>
        bool RemoveKeepAlive(string key);

        /// <summary>按设备批量摘除保活记录（设备整体会话结束）</summary>
        void RemoveKeepAliveByDevice(string deviceId);

        /// <summary>保活表全量快照（key 已去掉组前缀；供清扫/测试用）</summary>
        IEnumerable<KeyValuePair<string, DateTime>> GetAllKeepAlive();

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
        /// 清空实时点播会话复用缓存（流媒体服务器切换、或当前服务器从离线恢复时调用）。
        /// sendBye=true 时会向设备补发 BYE，避免设备侧会话一直占着并发路数。
        /// </summary>
        void ClearLiveSessions(bool sendBye);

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

        /// <summary>
        /// 判断一次录像检索是否已完成（所有目标通道都已响应 / 已超时）。
        /// 多通道（NVR）查询时接口用它确认聚合完成，避免拿到第一条响应就提前返回。
        /// </summary>
        bool RecordQueryDone(string deviceId);

        /// <summary>
        /// 注入「设备编码 → 通道编码列表」解析器（持久化通道表兜底），
        /// 供录像检索按「查 NVR 编码 = 查其所有通道」展开查询目标。
        /// </summary>
        void SetDeviceChannelResolver(Func<string, List<string>> resolver);
        Task<Tuple<string, int, GB28181.SIPHeader, ProtocolType>> VideoDownloadReq(DateTime beginTime, DateTime endTime, string gbid, int[] mediaPort, string receiveIP);
        bool BackVideoStopPlayingControlReq(string gbid, string sessionid);
        bool BackVideoPlaySpeedControlReq(string gbid, string sessionid, float scale);
        bool BackVideoPauseControlReq(string gbid, string sessionid);
        bool BackVideoContinuePlayingControlReq(string gbid, string sessionid);
        bool BackVideoPlayPositionControlReq(string gbid, string sessionid, long time);
    }
}
