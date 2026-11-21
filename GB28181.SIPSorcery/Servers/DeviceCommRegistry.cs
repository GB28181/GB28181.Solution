using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using GB28181.Protocol;

namespace GB28181.Servers
{
    /// <summary>
    /// 一条设备通讯日志。
    /// </summary>
    public sealed class DeviceCommEntry
    {
        public string Time { get; set; }
        /// <summary>IN = 设备→平台，OUT = 平台→设备</summary>
        public string Direction { get; set; }
        public string Method { get; set; }
        public string CmdType { get; set; }
        public string Summary { get; set; }
    }

    /// <summary>跨设备的通讯记录（带设备编码，供「通讯记录」页统一展示）。</summary>
    public sealed class DeviceCommRecord
    {
        public string DeviceId { get; set; }
        public string Time { get; set; }
        public string Direction { get; set; }
        public string Method { get; set; }
        public string CmdType { get; set; }
        public string Summary { get; set; }
    }

    /// <summary>
    /// 已注册设备的运行信息（供控制台「设备管理」列表使用）。
    /// </summary>
    public sealed class DeviceRuntimeInfo
    {
        public string DeviceId { get; set; }
        public string RemoteEP { get; set; }
        public bool Online { get; set; }
        public string LastRegister { get; set; }
        public string LastKeepalive { get; set; }
        public string LastMessage { get; set; }
        /// <summary>最近一次「离线后重新上线」的时间</summary>
        public string OnlineSince { get; set; }
        public int LogCount { get; set; }
        /// <summary>设备最近一次 REGISTER 声明的 X-GB-Ver 原始值（如 3.0）</summary>
        public string ReportedVersion { get; set; }
        /// <summary>解析后的有效协议版本（2016 / 2022）</summary>
        public string EffectiveVersion { get; set; }
        /// <summary>有效版本来源：override / register / history / platform / default</summary>
        public string EffectiveVersionSource { get; set; }
    }

    /// <summary>
    /// 设备注册表 + 设备通讯日志（进程内内存，重启即清空）。
    ///
    /// 为什么放在 SIP 层：注册/心跳/MESSAGE/INVITE 的收发都经过 SIPMessageCore，
    /// 在这里集中记录，接口层只读，避免各业务实现各自打点。
    ///
    /// 约束：
    ///  - 每台设备最多保留 <see cref="MaxEntriesPerDevice"/> 条，超出丢最旧；
    ///  - 心跳默认 5~60 秒一次，日志里最多每 60 秒记一条，避免刷屏；
    ///  - 出站请求按「远端地址」反查设备编码（INVITE 的目标是通道编码，不能直接当设备编码）。
    /// </summary>
    public static class DeviceCommRegistry
    {
        private const int MaxEntriesPerDevice = 300;
        /// <summary>跨设备汇总记录上限，「通讯记录」页从这里取数</summary>
        private const int MaxRecentEntries = 2000;
        private const int KeepaliveLogIntervalSeconds = 60;

        /// <summary>
        /// 自适应离线判定参数（可用环境变量覆盖，便于现场调整）：
        /// GB28181_OFFLINE_ADAPTIVE / GB28181_OFFLINE_SAMPLE_COUNT / GB28181_OFFLINE_GRACE_SECONDS
        /// / GB28181_OFFLINE_MIN_SECONDS / GB28181_OFFLINE_MAX_SECONDS / GB28181_OFFLINE_DEFAULT_SECONDS
        /// </summary>
        public static bool AdaptiveOfflineEnabled { get; set; } = true;
        public static int OfflineSampleCount { get; set; } = 3;
        public static int OfflineGraceSeconds { get; set; } = 10;
        public static int OfflineMinSeconds { get; set; } = 15;
        public static int OfflineMaxSeconds { get; set; } = 300;
        public static int OfflineDefaultSeconds { get; set; } = 180;

        static DeviceCommRegistry()
        {
            AdaptiveOfflineEnabled = ReadBoolEnv("GB28181_OFFLINE_ADAPTIVE", true);
            OfflineSampleCount = ReadIntEnv("GB28181_OFFLINE_SAMPLE_COUNT", 3);
            OfflineGraceSeconds = ReadIntEnv("GB28181_OFFLINE_GRACE_SECONDS", 10);
            OfflineMinSeconds = ReadIntEnv("GB28181_OFFLINE_MIN_SECONDS", 15);
            OfflineMaxSeconds = ReadIntEnv("GB28181_OFFLINE_MAX_SECONDS", 300);
            OfflineDefaultSeconds = ReadIntEnv("GB28181_OFFLINE_DEFAULT_SECONDS", 180);
        }

        /// <summary>
        /// 注册结果通知（设备编码，远端地址，是否注销，设备上报版本，有效版本，有效版本来源）。
        /// 上层（GB28181.Server 的设备持久化）订阅后写库；回调里只做入队，
        /// 不要在这里做耗时操作，异常也会被吞掉，不影响注册流程。
        /// </summary>
        public static event Action<string, string, bool, string, string, string> RegistrationChanged;

        /// <summary>
        /// 每条设备通讯日志写入内存后触发（设备编码，远端地址，日志条目），供上层落库做信令追溯。
        /// 同样只允许做入队之类的轻量操作，异常会被吞掉。
        /// </summary>
        public static event Action<string, string, DeviceCommEntry> CommEntryAdded;

        private static readonly object _sync = new object();
        /// <summary>跨设备通讯记录（新的在后），与 per-device 日志同步写入</summary>
        private static readonly object _recentSync = new object();
        private static readonly List<DeviceCommRecord> _recent = new List<DeviceCommRecord>();
        private static readonly Dictionary<string, DeviceRuntime> _devices =
            new Dictionary<string, DeviceRuntime>(StringComparer.OrdinalIgnoreCase);
        /// <summary>远端地址(ip:port) → 设备编码，用于给平台主动下发的请求归户</summary>
        private static readonly Dictionary<string, string> _byEndpoint =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static readonly Regex _cmdTypeRegex =
            new Regex(@"<CmdType>\s*([A-Za-z]+)\s*</CmdType>", RegexOptions.Compiled);
        private static readonly Regex _deviceIdRegex =
            new Regex(@"<DeviceID>\s*([^<\s]+)\s*</DeviceID>", RegexOptions.Compiled);
        private static readonly Regex _sumNumRegex =
            new Regex(@"<SumNum>\s*(\d+)\s*</SumNum>", RegexOptions.Compiled);

        private sealed class DeviceRuntime
        {
            public readonly object Lock = new object();
            public readonly List<DeviceCommEntry> Entries = new List<DeviceCommEntry>();
            public string RemoteEP = "";
            public DateTime LastRegister = DateTime.MinValue;
            public DateTime LastKeepalive = DateTime.MinValue;
            public DateTime LastMessage = DateTime.MinValue;
            public DateTime LastKeepaliveLog = DateTime.MinValue;
            /// <summary>最近一次从离线变为在线的时间（用于控制台“上线时间”）</summary>
            public DateTime OnlineSince = DateTime.MinValue;
            /// <summary>最近一次「离线→在线」跃变时间（首次上线也算），供注册回调判断是否重跑上线流程</summary>
            public DateTime LastReconnectAt = DateTime.MinValue;
            /// <summary>上一次登记注册间隔样本的时间（与 LastRegister 分开，避免被 RecordInbound 覆盖）</summary>
            public DateTime LastRegisterSample = DateTime.MinValue;
            /// <summary>最近几次心跳间隔（秒），用于自适应离线判定</summary>
            public readonly Queue<double> HeartbeatIntervals = new Queue<double>();
            /// <summary>最近几次注册间隔（秒），没有心跳的设备用它兜底</summary>
            public readonly Queue<double> RegisterIntervals = new Queue<double>();
            /// <summary>设备主动注销（REGISTER expires=0）后置位，直到再次注册/心跳才恢复</summary>
            public bool ForcedOffline;
            /// <summary>设备最近一次 REGISTER 声明的 X-GB-Ver 原始值</summary>
            public string ReportedVersion = "";
            /// <summary>解析后的有效协议版本（2016 / 2022）</summary>
            public string EffectiveVersion = "";
            /// <summary>有效版本来源：override / register / history / platform / default</summary>
            public string EffectiveVersionSource = "";
        }

        // ------------------------------------------------------------ 写入

        /// <summary>
        /// 记录一条「设备→平台」的消息（REGISTER / MESSAGE / INVITE / BYE 等）。
        /// </summary>
        /// <param name="remoteEP">设备远端地址 ip:port</param>
        /// <param name="method">SIP 方法</param>
        /// <param name="body">报文体（REGISTER 为空，MESSAGE 为 XML，INVITE 为 SDP）</param>
        /// <param name="fallbackDeviceId">报文里没有 DeviceID 时使用（REGISTER 用 From 头的用户部分）</param>
        public static void RecordInbound(string remoteEP, string method, string body, string fallbackDeviceId)
        {
            string cmdType = Match(_cmdTypeRegex, body);
            string xmlDeviceId = Match(_deviceIdRegex, body);
            bool isRegister = string.Equals(method, "REGISTER", StringComparison.OrdinalIgnoreCase);
            bool isKeepalive = string.Equals(cmdType, "Keepalive", StringComparison.OrdinalIgnoreCase);

            // 只有 REGISTER / Keepalive 才创建“设备”条目。
            // 其它 MESSAGE（目录应答、状态应答…）先按远端地址归到已注册设备，
            // 否则通道编码（131 开头）会被当成一台新设备出现在列表里。
            string deviceId;
            if (isRegister || isKeepalive)
            {
                deviceId = string.IsNullOrEmpty(xmlDeviceId) ? (fallbackDeviceId ?? "") : xmlDeviceId;
            }
            else
            {
                deviceId = ResolveByEndpoint(remoteEP);
                if (string.IsNullOrEmpty(deviceId) && !string.IsNullOrEmpty(xmlDeviceId) && Find(xmlDeviceId) != null)
                {
                    deviceId = xmlDeviceId;
                }
            }

            if (string.IsNullOrEmpty(deviceId))
            {
                return;
            }

            DateTime now = DateTime.Now;
            DeviceRuntime rt = GetOrCreate(deviceId);
            DeviceCommEntry entry = null;

            lock (rt.Lock)
            {
                UpdateOnlineSince(rt, now);
                rt.RemoteEP = remoteEP ?? "";
                // 收到任何上报都说明设备回来了，解除注销标记
                rt.ForcedOffline = false;
                // 服务重启后第一次看到该设备（心跳/注册），把时间补到「最后注册」，
                // 否则页面上这列会一直是空的，看起来像没注册过。
                if (rt.LastRegister == DateTime.MinValue)
                {
                    rt.LastRegister = now;
                }
                if (string.Equals(method, "REGISTER", StringComparison.OrdinalIgnoreCase))
                {
                    rt.LastRegister = now;
                }
                if (isKeepalive)
                {
                    AddInterval(rt.HeartbeatIntervals, rt.LastKeepalive, now);
                    rt.LastKeepalive = now;
                }
                else
                {
                    rt.LastMessage = now;
                }

                // 心跳刷屏：最多 60 秒记一条
                if (isKeepalive && (now - rt.LastKeepaliveLog).TotalSeconds < KeepaliveLogIntervalSeconds)
                {
                    return;
                }
                if (isKeepalive)
                {
                    rt.LastKeepaliveLog = now;
                }

                entry = new DeviceCommEntry
                {
                    Time = now.ToString("yyyy-MM-dd HH:mm:ss"),
                    Direction = "IN",
                    Method = method ?? "",
                    CmdType = cmdType,
                    Summary = BuildSummary(method, cmdType, body)
                };
                Add(rt, entry);
            }

            AddRecent(deviceId, entry);

            // 交给上层（持久化）落库；只做入队，不在 SIP 线程写磁盘
            RaiseCommEntryAdded(deviceId, remoteEP, entry);

            if (!string.IsNullOrEmpty(rt.RemoteEP))
            {
                lock (_sync)
                {
                    _byEndpoint[rt.RemoteEP] = deviceId;
                }
            }
        }

        /// <summary>记录一条「平台→设备」的消息；按远端地址反查设备编码</summary>
        public static void RecordOutbound(string remoteEP, string method, string body)
        {
            string deviceId = ResolveByEndpoint(remoteEP);
            if (string.IsNullOrEmpty(deviceId))
            {
                return;
            }
            string cmdType = Match(_cmdTypeRegex, body);
            DeviceRuntime rt = GetOrCreate(deviceId);
            DateTime now = DateTime.Now;
            DeviceCommEntry outEntry;
            lock (rt.Lock)
            {
                outEntry = new DeviceCommEntry
                {
                    Time = now.ToString("yyyy-MM-dd HH:mm:ss"),
                    Direction = "OUT",
                    Method = method ?? "",
                    CmdType = cmdType,
                    Summary = string.IsNullOrEmpty(cmdType) ? (method ?? "") : ("下发 " + cmdType)
                };
                Add(rt, outEntry);
            }
            AddRecent(deviceId, outEntry);
            RaiseCommEntryAdded(deviceId, remoteEP, outEntry);
        }

        /// <summary>
        /// 设备注册成功后显式登记（REGISTER 报文里没有 DeviceID 元素时兜底）。
        /// resolution 为注册时解析出的协议版本决策；为空表示本次注册未携带版本信息（沿用现有值）。
        /// </summary>
        public static void TouchDevice(string deviceId, string remoteEP, GbProtocol.Resolution resolution = null)
        {
            if (string.IsNullOrEmpty(deviceId))
            {
                return;
            }
            DeviceRuntime rt = GetOrCreate(deviceId);
            string reported = "";
            string effective = "";
            string source = "";
            DateTime now = DateTime.Now;
            lock (rt.Lock)
            {
                UpdateOnlineSince(rt, now);
                AddInterval(rt.RegisterIntervals, rt.LastRegisterSample, now);
                rt.LastRegisterSample = now;
                rt.LastRegister = now;
                rt.RemoteEP = remoteEP ?? rt.RemoteEP;
                rt.ForcedOffline = false;
                if (resolution != null)
                {
                    reported = resolution.RawRegisterVersion ?? "";
                    effective = resolution.Profile != null ? resolution.Profile.Version : "";
                    source = resolution.Source ?? "";
                    rt.ReportedVersion = reported;
                    rt.EffectiveVersion = effective;
                    rt.EffectiveVersionSource = source;
                }
                else
                {
                    reported = rt.ReportedVersion ?? "";
                    effective = rt.EffectiveVersion ?? "";
                    source = rt.EffectiveVersionSource ?? "";
                }
            }
            if (!string.IsNullOrEmpty(remoteEP))
            {
                lock (_sync)
                {
                    _byEndpoint[remoteEP] = deviceId;
                }
            }
            RaiseRegistrationChanged(deviceId, remoteEP, false, reported, effective, source);
        }

        /// <summary>
        /// 启动时用持久化数据回填内存：只补「还没有值」的字段，
        /// 若设备在回填前已经发来消息，以实时值为准。在线状态不在这里置位。
        /// </summary>
        public static void Restore(string deviceId, string remoteEP, DateTime lastRegister, DateTime lastKeepalive, DateTime lastMessage,
            string reportedVersion = "", string effectiveVersion = "", string effectiveVersionSource = "",
            DateTime onlineSince = default(DateTime))
        {
            if (string.IsNullOrEmpty(deviceId))
            {
                return;
            }
            DeviceRuntime rt = GetOrCreate(deviceId);
            lock (rt.Lock)
            {
                if (rt.LastRegister == DateTime.MinValue) { rt.LastRegister = lastRegister; }
                if (rt.LastKeepalive == DateTime.MinValue) { rt.LastKeepalive = lastKeepalive; }
                if (rt.LastMessage == DateTime.MinValue) { rt.LastMessage = lastMessage; }
                if (rt.OnlineSince == DateTime.MinValue) { rt.OnlineSince = onlineSince; }
                if (string.IsNullOrEmpty(rt.RemoteEP)) { rt.RemoteEP = remoteEP ?? ""; }
                if (string.IsNullOrEmpty(rt.ReportedVersion)) { rt.ReportedVersion = reportedVersion ?? ""; }
                if (string.IsNullOrEmpty(rt.EffectiveVersion)) { rt.EffectiveVersion = effectiveVersion ?? ""; }
                if (string.IsNullOrEmpty(rt.EffectiveVersionSource)) { rt.EffectiveVersionSource = effectiveVersionSource ?? ""; }
            }
            if (!string.IsNullOrEmpty(remoteEP))
            {
                lock (_sync)
                {
                    // 已有映射不覆盖：实时注册过的设备优先级更高
                    if (!_byEndpoint.ContainsKey(remoteEP))
                    {
                        _byEndpoint[remoteEP] = deviceId;
                    }
                }
            }
        }

        // ------------------------------------------------------------ 读取

        /// <summary>
        /// 设备主动注销（REGISTER expires=0）时调用：立即置为离线，
        /// 不必等 180 秒在线窗口自然过期。
        /// </summary>
        public static void MarkOffline(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId))
            {
                return;
            }
            string remoteEP = "";
            string reported = "";
            string effective = "";
            string source = "";
            DeviceRuntime rt = Find(deviceId);
            if (rt != null)
            {
                lock (rt.Lock)
                {
                    rt.ForcedOffline = true;
                    remoteEP = rt.RemoteEP ?? "";
                    reported = rt.ReportedVersion ?? "";
                    effective = rt.EffectiveVersion ?? "";
                    source = rt.EffectiveVersionSource ?? "";
                }
            }
            // 即使内存里没有这台设备（例如服务重启后才收到注销），注销记录也要落库
            RaiseRegistrationChanged(deviceId, remoteEP, true, reported, effective, source);
        }

        /// <summary>读取某台设备当前解析出的有效协议版本（未记录返回空串）。供注册解析时作为历史值。</summary>
        public static string EffectiveVersionOf(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId))
            {
                return "";
            }
            DeviceRuntime rt = Find(deviceId);
            if (rt == null)
            {
                return "";
            }
            lock (rt.Lock)
            {
                return rt.EffectiveVersion ?? "";
            }
        }

        /// <summary>已注册设备列表（按设备编码排序）</summary>
        public static List<DeviceRuntimeInfo> Snapshot()
        {
            List<KeyValuePair<string, DeviceRuntime>> all;
            lock (_sync)
            {
                all = _devices.ToList();
            }

            DateTime now = DateTime.Now;
            var list = new List<DeviceRuntimeInfo>(all.Count);
            foreach (var kv in all)
            {
                var rt = kv.Value;
                lock (rt.Lock)
                {
                    list.Add(new DeviceRuntimeInfo
                    {
                        DeviceId = kv.Key,
                        RemoteEP = rt.RemoteEP ?? "",
                        Online = IsOnlineCore(rt, now),
                        LastRegister = Fmt(rt.LastRegister),
                        LastKeepalive = Fmt(rt.LastKeepalive),
                        LastMessage = Fmt(rt.LastMessage),
                        OnlineSince = Fmt(rt.OnlineSince),
                        LogCount = rt.Entries.Count,
                        ReportedVersion = rt.ReportedVersion ?? "",
                        EffectiveVersion = rt.EffectiveVersion ?? "",
                        EffectiveVersionSource = rt.EffectiveVersionSource ?? ""
                    });
                }
            }
            list.Sort((a, b) => string.CompareOrdinal(a.DeviceId, b.DeviceId));
            return list;
        }

        /// <summary>
        /// 设备当前是否在线：最近一次注册 / 心跳 / 消息在离线阈值内，且没有被主动注销。
        /// 与「设备管理」列表的 Online 判定完全一致（同一套自适应阈值）。
        /// 注意：SIP 层的 NodeMonitorService 会保留所有注册过的节点，节点存在不代表设备在线，
        /// 需要判断「现在能不能收到指令」时必须用本方法。
        /// </summary>
        public static bool IsOnline(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId))
            {
                return false;
            }
            DeviceRuntime rt = Find(deviceId);
            if (rt == null)
            {
                return false;
            }
            DateTime now = DateTime.Now;
            lock (rt.Lock)
            {
                return IsOnlineCore(rt, now);
            }
        }

        /// <summary>在线的核心判定；调用方需持有 rt.Lock</summary>
        private static bool IsOnlineCore(DeviceRuntime rt, DateTime now)
        {
            DateTime lastSeen = rt.LastMessage;
            if (rt.LastKeepalive > lastSeen) { lastSeen = rt.LastKeepalive; }
            if (rt.LastRegister > lastSeen) { lastSeen = rt.LastRegister; }
            return !rt.ForcedOffline && (now - lastSeen).TotalSeconds <= ComputeOfflineThreshold(rt);
        }

        /// <summary>
        /// 从内存注册表移除一台设备（控制台「删除设备」使用）。
        /// 清掉设备条目与远端地址映射；设备若仍在线并继续心跳/注册，会作为新设备重新出现。
        /// </summary>
        public static bool Remove(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId)) { return false; }
            lock (_sync)
            {
                if (!_devices.Remove(deviceId)) { return false; }
                var stale = _byEndpoint
                    .Where(kv => string.Equals(kv.Value, deviceId, StringComparison.OrdinalIgnoreCase))
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (string key in stale)
                {
                    _byEndpoint.Remove(key);
                }
                return true;
            }
        }

        /// <summary>某台设备最近的通讯日志（新的在前）</summary>
        public static List<DeviceCommEntry> Query(string deviceId, int limit)
        {
            if (limit <= 0 || limit > MaxEntriesPerDevice) { limit = 100; }
            var rt = Find(deviceId);
            if (rt == null)
            {
                return new List<DeviceCommEntry>();
            }
            lock (rt.Lock)
            {
                int skip = Math.Max(0, rt.Entries.Count - limit);
                var list = rt.Entries.Skip(skip).ToList();
                list.Reverse();
                return list;
            }
        }

        public static int CountOf(string deviceId)
        {
            var rt = Find(deviceId);
            if (rt == null) { return 0; }
            lock (rt.Lock) { return rt.Entries.Count; }
        }

        /// <summary>跨设备通讯记录（新的在前）</summary>
        public static List<DeviceCommRecord> QueryAll(int limit)
        {
            if (limit <= 0 || limit > MaxRecentEntries) { limit = 200; }
            lock (_recentSync)
            {
                int skip = Math.Max(0, _recent.Count - limit);
                var list = _recent.GetRange(skip, _recent.Count - skip);
                list.Reverse();
                return list;
            }
        }

        /// <summary>按远端地址反查设备编码（平台主动下发时用）</summary>
        public static string ResolveByEndpoint(string remoteEP)
        {
            if (string.IsNullOrEmpty(remoteEP))
            {
                return "";
            }
            lock (_sync)
            {
                string id;
                return _byEndpoint.TryGetValue(remoteEP, out id) ? id : "";
            }
        }

        // ------------------------------------------------------------ 内部

        /// <summary>派发注册结果；上层（持久化）出错不能影响 SIP 注册流程</summary>
        private static void RaiseRegistrationChanged(string deviceId, string remoteEP, bool unregistered,
            string reportedVersion, string effectiveVersion, string effectiveVersionSource)
        {
            Action<string, string, bool, string, string, string> handler = RegistrationChanged;
            if (handler == null)
            {
                return;
            }
            try
            {
                handler(deviceId, remoteEP, unregistered, reportedVersion ?? "", effectiveVersion ?? "", effectiveVersionSource ?? "");
            }
            catch
            {
                // 忽略：持久化失败时注册/注销仍要正常完成
            }
        }

        /// <summary>派发通讯日志；上层（持久化）出错不能影响 SIP 收发</summary>
        private static void RaiseCommEntryAdded(string deviceId, string remoteEP, DeviceCommEntry entry)
        {
            Action<string, string, DeviceCommEntry> handler = CommEntryAdded;
            if (handler == null || entry == null)
            {
                return;
            }
            try
            {
                handler(deviceId, remoteEP ?? "", entry);
            }
            catch
            {
                // 忽略：落库失败时 SIP 消息照常处理
            }
        }

        private static DeviceRuntime GetOrCreate(string deviceId)
        {
            lock (_sync)
            {
                DeviceRuntime rt;
                if (!_devices.TryGetValue(deviceId, out rt))
                {
                    rt = new DeviceRuntime();
                    _devices[deviceId] = rt;
                }
                return rt;
            }
        }

        private static DeviceRuntime Find(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId)) { return null; }
            lock (_sync)
            {
                DeviceRuntime rt;
                return _devices.TryGetValue(deviceId, out rt) ? rt : null;
            }
        }

        /// <summary>调用方需持有 rt.Lock</summary>
        private static void Add(DeviceRuntime rt, DeviceCommEntry entry)
        {
            rt.Entries.Add(entry);
            if (rt.Entries.Count > MaxEntriesPerDevice)
            {
                rt.Entries.RemoveRange(0, rt.Entries.Count - MaxEntriesPerDevice);
            }
        }

        /// <summary>写入跨设备汇总缓冲，超出上限丢最旧</summary>
        private static void AddRecent(string deviceId, DeviceCommEntry entry)
        {
            if (entry == null) { return; }
            var record = new DeviceCommRecord
            {
                DeviceId = deviceId ?? "",
                Time = entry.Time,
                Direction = entry.Direction,
                Method = entry.Method,
                CmdType = entry.CmdType,
                Summary = entry.Summary
            };
            lock (_recentSync)
            {
                _recent.Add(record);
                if (_recent.Count > MaxRecentEntries)
                {
                    _recent.RemoveRange(0, _recent.Count - MaxRecentEntries);
                }
            }
        }

        /// <summary>
        /// 收到消息时更新“上线时间”：如果本次消息之前设备已离线（或从未上线），
        /// 当前时间就是一次新的上线；在线期间不覆盖，保留首次上线时间。
        /// 另外，历史上从来没记过上线时间（持久化里为空）的设备，收到第一条消息时补记为当前时间，
        /// 避免控制台「上线时间」一直空白。
        /// 调用方需持有 rt.Lock。
        /// </summary>
        private static void UpdateOnlineSince(DeviceRuntime rt, DateTime now)
        {
            DateTime lastSeen = rt.LastMessage;
            if (rt.LastKeepalive > lastSeen) { lastSeen = rt.LastKeepalive; }
            if (rt.LastRegister > lastSeen) { lastSeen = rt.LastRegister; }

            bool wasOnline = !rt.ForcedOffline && lastSeen != DateTime.MinValue
                             && (now - lastSeen).TotalSeconds <= ComputeOfflineThreshold(rt);
            if (!wasOnline || rt.OnlineSince == DateTime.MinValue)
            {
                rt.OnlineSince = now;
                // 离开线状态就是一次新的上线（首次上线同样算），
                // 注册回调据此决定要不要重跑目录查询等上线流程。
                rt.LastReconnectAt = now;
            }
        }

        /// <summary>
        /// 设备是否刚刚从离线变为在线（<paramref name="within"/> 时间窗内发生过跃变）。
        /// 注意：要在本次 REGISTER 已被记录之后调用——记录时才发现跃变。
        /// </summary>
        public static bool JustCameOnline(string deviceId, TimeSpan within)
        {
            if (string.IsNullOrEmpty(deviceId)) { return false; }
            DeviceRuntime rt = Find(deviceId);
            if (rt == null) { return false; }
            lock (rt.Lock)
            {
                return rt.LastReconnectAt != DateTime.MinValue
                       && (DateTime.Now - rt.LastReconnectAt) <= within;
            }
        }

        /// <summary>记录一次间隔样本（只保留最近 OfflineSampleCount 个）。</summary>
        private static void AddInterval(Queue<double> intervals, DateTime previous, DateTime now)
        {
            if (intervals == null || previous == DateTime.MinValue) { return; }
            double seconds = (now - previous).TotalSeconds;
            if (seconds <= 0 || seconds > 86400) { return; }

            int limit = Math.Max(1, OfflineSampleCount);
            intervals.Enqueue(seconds);
            while (intervals.Count > limit)
            {
                intervals.Dequeue();
            }
        }

        private static double? Average(Queue<double> intervals)
        {
            if (intervals == null || intervals.Count == 0) { return null; }
            double sum = 0;
            foreach (double value in intervals)
            {
                sum += value;
            }
            return sum / intervals.Count;
        }

        /// <summary>
        /// 离线阈值：心跳样本优先 → 注册样本兜底 → 固定默认值。
        /// 调用方需持有 rt.Lock。
        /// </summary>
        private static int ComputeOfflineThreshold(DeviceRuntime rt)
        {
            if (!AdaptiveOfflineEnabled) { return OfflineDefaultSeconds; }

            double? average = null;
            if (rt.HeartbeatIntervals.Count >= 2)
            {
                average = Average(rt.HeartbeatIntervals);
            }
            else if (rt.RegisterIntervals.Count >= 2)
            {
                average = Average(rt.RegisterIntervals);
            }

            if (!average.HasValue) { return OfflineDefaultSeconds; }

            double threshold = average.Value + OfflineGraceSeconds;
            return (int)Math.Ceiling(Math.Max(OfflineMinSeconds, Math.Min(OfflineMaxSeconds, threshold)));
        }

        private static int ReadIntEnv(string name, int fallback)
        {
            string value = Environment.GetEnvironmentVariable(name);
            return int.TryParse(value, out int parsed) && parsed > 0 ? parsed : fallback;
        }

        private static bool ReadBoolEnv(string name, bool fallback)
        {
            string value = Environment.GetEnvironmentVariable(name);
            return bool.TryParse(value, out bool parsed) ? parsed : fallback;
        }

        private static string Fmt(DateTime t)
        {
            return t == DateTime.MinValue ? "" : t.ToString("yyyy-MM-dd HH:mm:ss");
        }

        private static string Match(Regex re, string text)
        {
            if (string.IsNullOrEmpty(text)) { return ""; }
            var m = re.Match(text);
            return m.Success ? m.Groups[1].Value : "";
        }

        private static string BuildSummary(string method, string cmdType, string body)
        {
            if (string.Equals(method, "REGISTER", StringComparison.OrdinalIgnoreCase))
            {
                return "注册 / 刷新";
            }
            if (string.Equals(cmdType, "Keepalive", StringComparison.OrdinalIgnoreCase))
            {
                return "心跳";
            }
            if (string.Equals(cmdType, "Catalog", StringComparison.OrdinalIgnoreCase))
            {
                string sum = Match(_sumNumRegex, body);
                return string.IsNullOrEmpty(sum) ? "目录应答" : ("目录应答，通道数 " + sum);
            }
            if (string.Equals(cmdType, "DeviceStatus", StringComparison.OrdinalIgnoreCase))
            {
                return "设备状态应答";
            }
            if (!string.IsNullOrEmpty(cmdType))
            {
                return "上报 " + cmdType;
            }
            return method ?? "";
        }
    }
}
