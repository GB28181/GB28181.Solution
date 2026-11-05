using System;
using System.Collections.Generic;
using GB28181.App;
using GB28181.Server.Data;
using GB28181.Server.OpenApi.Core;
using GB28181.Sys;
using SIPSorcery.SIP;

namespace GB28181.Server.Services
{
    /// <summary>
    /// 设备级联运行态：为每个启用的上级平台维护一个 SIP REGISTER 用户代理。
    /// 本平台以「本平台 ID」作为 SIP 用户注册到上级平台，注册结果回写数据库供页面展示。
    /// 只负责注册绑定本身；目录/订阅/点播转发需上级平台按 GB/T 28181 对接后再开通。
    /// </summary>
    internal static class CascadeService
    {
        private sealed class AgentEntry
        {
            public long Id;
            public CascadePlatformRecord Record;
            public SIPRegistrationUserAgent Agent;
        }

        private static readonly object Sync = new object();
        private static readonly Dictionary<long, AgentEntry> Agents = new Dictionary<long, AgentEntry>();
        private static SIPTransport _transport;
        private static bool _started;

        /// <summary>SIP 服务启动、通道绑定完成后调用</summary>
        internal static void Start(ISIPTransport transport)
        {
            var sipTransport = transport as SIPTransport;
            if (sipTransport == null)
            {
                return;
            }

            lock (Sync)
            {
                _transport = sipTransport;
                _started = true;
            }
            Reload();
        }

        internal static void StopAll()
        {
            lock (Sync)
            {
                foreach (AgentEntry entry in Agents.Values)
                {
                    try { entry.Agent.Stop(); } catch { }
                }
                Agents.Clear();
                _started = false;
            }
        }

        /// <summary>重新按数据库中的配置启停全部注册代理（保存/删除/启停后调用）</summary>
        internal static void Reload()
        {
            lock (Sync)
            {
                if (!_started || _transport == null)
                {
                    return;
                }

                List<CascadePlatformRecord> records;
                try { records = CascadePlatformRepository.LoadAll(); }
                catch { return; }

                var wanted = new HashSet<long>();
                foreach (CascadePlatformRecord record in records)
                {
                    if (!record.Enabled) { continue; }
                    wanted.Add(record.Id);

                    AgentEntry existing;
                    if (Agents.TryGetValue(record.Id, out existing) && SameBinding(existing.Record, record))
                    {
                        continue;
                    }
                    if (existing != null)
                    {
                        StopEntry(existing);
                    }
                    AgentEntry entry = CreateEntry(record);
                    if (entry != null)
                    {
                        Agents[record.Id] = entry;
                    }
                }

                var stale = new List<long>();
                foreach (long id in Agents.Keys)
                {
                    if (!wanted.Contains(id)) { stale.Add(id); }
                }
                foreach (long id in stale)
                {
                    StopEntry(Agents[id]);
                    Agents.Remove(id);
                }
            }
        }

        /// <summary>手动重试某个上级平台的注册</summary>
        internal static void Restart(long id)
        {
            lock (Sync)
            {
                AgentEntry existing;
                if (Agents.TryGetValue(id, out existing))
                {
                    StopEntry(existing);
                    Agents.Remove(id);
                }

                if (!_started || _transport == null) { return; }

                CascadePlatformRecord record = CascadePlatformRepository.Load(id);
                if (record == null || !record.Enabled) { return; }

                AgentEntry entry = CreateEntry(record);
                if (entry != null) { Agents[id] = entry; }
            }
        }

        private static bool SameBinding(CascadePlatformRecord a, CascadePlatformRecord b)
        {
            if (a == null || b == null) { return false; }
            return a.UpperId == b.UpperId
                && a.UpperDomain == b.UpperDomain
                && a.UpperAddr == b.UpperAddr
                && a.UpperPort == b.UpperPort
                && a.Transport == b.Transport
                && a.AuthUser == b.AuthUser
                && a.AuthPassword == b.AuthPassword
                && a.LocalId == b.LocalId
                && a.LocalIp == b.LocalIp
                && a.LocalPort == b.LocalPort
                && a.RegisterExpiry == b.RegisterExpiry;
        }

        private static void StopEntry(AgentEntry entry)
        {
            try { entry.Agent.Stop(); } catch { }
            CascadePlatformRepository.UpdateState(entry.Id, "已停用", "", null);
        }

        private static AgentEntry CreateEntry(CascadePlatformRecord record)
        {
            PlatformConfigData local = PlatformConfigStore.Load();
            string localId = FirstNonEmpty(record.LocalId, local?.LocalId);
            string localIp = FirstNonEmpty(record.LocalIp, local?.LocalIp);
            int localPort = record.LocalPort > 0 ? record.LocalPort : (local?.LocalPort ?? 0);

            if (string.IsNullOrWhiteSpace(localId) || string.IsNullOrWhiteSpace(localIp) || localPort <= 0)
            {
                CascadePlatformRepository.UpdateState(record.Id, "注册失败", "本平台 SIP 身份不完整，请先在「平台配置」填写本机 SIP ID / IP / 端口", null);
                return null;
            }

            string protocol = string.Equals(record.Transport, "TCP", StringComparison.OrdinalIgnoreCase) ? "tcp" : "udp";
            SIPEndPoint remoteEp;
            SIPEndPoint localEp;
            try
            {
                remoteEp = SIPEndPoint.ParseSIPEndPoint(protocol + ":" + record.UpperAddr.Trim() + ":" + record.UpperPort);
                localEp = SIPEndPoint.ParseSIPEndPoint(protocol + ":" + localIp.Trim() + ":" + localPort);
            }
            catch (Exception ex)
            {
                CascadePlatformRepository.UpdateState(record.Id, "注册失败", "上级地址或本机地址格式错误：" + ex.Message, null);
                return null;
            }

            // SIP 用户名使用上级平台下发给本平台的编码（本平台 ID），域名取上级域
            string aorHost = string.IsNullOrWhiteSpace(record.UpperDomain) ? record.UpperAddr.Trim() : record.UpperDomain.Trim();
            SIPURI aor;
            SIPURI contact;
            try
            {
                aor = SIPURI.ParseSIPURI("sip:" + localId.Trim() + "@" + aorHost);
                contact = SIPURI.ParseSIPURI("sip:" + localId.Trim() + "@" + localIp.Trim() + ":" + localPort);
            }
            catch (Exception ex)
            {
                CascadePlatformRepository.UpdateState(record.Id, "注册失败", "SIP 标识格式错误：" + ex.Message, null);
                return null;
            }

            string authUser = string.IsNullOrWhiteSpace(record.AuthUser) ? localId.Trim() : record.AuthUser.Trim();
            var entry = new AgentEntry { Id = record.Id, Record = record };

            entry.Agent = new SIPRegistrationUserAgent(
                _transport,
                remoteEp,
                localEp,
                aor,
                authUser,
                record.AuthPassword ?? "",
                aorHost,
                "sip:" + record.UpperAddr.Trim() + ":" + record.UpperPort,
                contact,
                record.RegisterExpiry > 0 ? record.RegisterExpiry : 3600,
                "cascade",
                "",
                LogMonitor);

            entry.Agent.RegistrationSuccessful += uri =>
            {
                CascadePlatformRepository.UpdateState(entry.Id, "已注册", "", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            };
            entry.Agent.RegistrationFailed += (uri, reason) =>
            {
                CascadePlatformRepository.UpdateState(entry.Id, "注册失败", Shorten(reason), null);
            };
            entry.Agent.RegistrationTemporaryFailure += (uri, reason) =>
            {
                CascadePlatformRepository.UpdateState(entry.Id, "等待注册", Shorten(reason), null);
            };

            CascadePlatformRepository.UpdateState(record.Id, "注册中", "", null);
            try
            {
                entry.Agent.Start();
            }
            catch (Exception ex)
            {
                CascadePlatformRepository.UpdateState(record.Id, "注册失败", Shorten(ex.Message), null);
                return null;
            }
            return entry;
        }

        private static void LogMonitor(SIPMonitorEvent monitorEvent)
        {
            // 注册事件已单独回写数据库，这里不再重复打点
        }

        private static string FirstNonEmpty(string value, string fallback)
        {
            return string.IsNullOrWhiteSpace(value) ? (fallback ?? "") : value.Trim();
        }

        private static string Shorten(string text)
        {
            if (string.IsNullOrEmpty(text)) { return ""; }
            return text.Length <= 200 ? text : text.Substring(0, 200);
        }
    }
}
