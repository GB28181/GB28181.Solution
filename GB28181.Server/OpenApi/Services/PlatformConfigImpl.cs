using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml;
using GB28181.Logger4Net;
using GB28181.Server.OpenApi.Core;
using Grpc.Core;

namespace GB28181.Service.Protos.PlatformConfig
{
    /// <summary>
    /// <para>实现接口：<c>PlatformConfig/GetPlatformConfig</c>、<c>PlatformConfig/SavePlatformConfig</c>（REST: POST /v1/PlatformConfig/{Method}）。</para>
    /// <para>依赖：不依赖 ISIPServiceDirector 等门面；数据以 SQLite 为准（gb_system_config.platform_config），
    /// 同时把值回写到 <c>Config/gb28181.xml</c> 供 SIP 初始化读取（详见 PlatformConfigStore）。</para>
    /// 平台自身接入配置服务：决定「本平台用哪个 SIP 编码、在哪个 IP 和端口上被设备注册」。
    ///
    /// 两点刻意设计：
    ///   1. 写前先备份（<c>gb28181.xml.yyyyMMddHHmmss.bak</c>），避免手滑把接入配置写坏；
    ///   2. 写入后不假称"已生效"：SIP 通道在启动时绑定 UDP 端口，热加载不会重建 socket，
    ///      因此返回 <c>restart_required = true</c> 并明确提示需要重启服务端。
    /// </summary>
    public class PlatformConfigImpl : PlatformConfig.PlatformConfigBase
    {
        private static ILog logger = LogManager.GetLogger("RpcServer");

        private static readonly object _lock = new object();

        /// <summary>GB/T 28181 编码：20 位数字</summary>
        private static readonly Regex _gbIdRegex = new Regex(@"^\d{20}$", RegexOptions.Compiled);

        /// <summary>运行期镜像文件（权威数据在数据库，见 PlatformConfigStore）</summary>
        private static string ConfigFilePath
        {
            get { return PlatformConfigStore.XmlPath; }
        }

        // ============================================================ 读

        /// <summary>
        /// <para>接口：<c>PlatformConfig/GetPlatformConfig</c> —— 读取平台接入配置（REST: POST /v1/PlatformConfig/GetPlatformConfig）</para>
        /// <para>作用：读取服务端 <c>Config/gb28181.xml</c> 的平台自身 SIP 接入配置；LocalPort / RemotePort / KeepaliveInterval / KeepaliveNumber / MediaPort 缺省值分别为 5061 / 5060 / 5000 / 3 / 0，sip_domain 取 LocalID 前 10 位。</para>
        /// <para>入参：空（PlatformConfigEmpty）。</para>
        /// <para>返回：PlatformConfigReply —— success=true 时返回各字段与 config_path；restart_required=true 表示配置文件修改时间晚于进程启动时间（改动尚未生效）；文件或 <sipaccount> 节点不存在、读取异常时 success=false。</para>
        /// </summary>
        public override Task<PlatformConfigReply> GetPlatformConfig(PlatformConfigEmpty request, ServerCallContext context)
        {
            var reply = new PlatformConfigReply { ConfigPath = ConfigFilePath };

            lock (_lock)
            {
                try
                {
                    /* 数据库为准；升级后第一次读取时把既有 xml 导入库 */
                    PlatformConfigData data = PlatformConfigStore.Load() ?? PlatformConfigStore.ImportFromXml();
                    if (data == null)
                    {
                        reply.Success = false;
                        reply.Message = "平台配置不存在：数据库中无记录，且配置文件不存在或缺少 <sipaccount> 节点（" + ConfigFilePath + "）";
                        return Task.FromResult(reply);
                    }

                    reply.LocalId = data.LocalId ?? "";
                    reply.LocalIp = data.LocalIp ?? "";
                    reply.LocalPort = data.LocalPort;
                    reply.RemotePort = data.RemotePort;
                    reply.Authentication = data.Authentication;
                    reply.SipUsername = data.SipUsername ?? "";
                    reply.SipPassword = data.SipPassword ?? "";
                    reply.MsgProtocol = data.MsgProtocol ?? "";
                    reply.StreamProtocol = data.StreamProtocol ?? "";
                    reply.MsgEncode = data.MsgEncode ?? "";
                    reply.KeepaliveInterval = data.KeepaliveInterval;
                    reply.KeepaliveNumber = data.KeepaliveNumber;
                    reply.MediaIp = data.MediaIp ?? "";
                    reply.MediaPort = data.MediaPort;
                    reply.SipDomain = reply.LocalId.Length >= 10 ? reply.LocalId.Substring(0, 10) : "";
                    reply.RestartRequired = IsRestartRequired();
                    reply.Success = true;
                    reply.Message = reply.RestartRequired
                        ? "配置比当前进程启动时间新：改动尚未生效，请重启服务端"
                        : "已读取当前配置";
                }
                catch (Exception ex)
                {
                    reply.Success = false;
                    reply.Message = "读取失败：" + ex.Message;
                    logger.Warn("GetPlatformConfig error: " + ex.Message);
                }
            }

            return Task.FromResult(reply);
        }

        // ============================================================ 写

        /// <summary>
        /// <para>接口：<c>PlatformConfig/SavePlatformConfig</c> —— 保存平台接入配置（REST: POST /v1/PlatformConfig/SavePlatformConfig）</para>
        /// <para>作用：校验通过后写回服务端 <c>Config/gb28181.xml</c>；写前自动备份为 <c>gb28181.xml.yyyyMMddHHmmss.bak</c>，并以缩进 + UTF-8 BOM 保留可读格式。保存后需重启服务端才生效（SIP 通道在服务端启动时绑定 UDP 端口）。</para>
        /// <para>入参：local_id（必须 20 位数字）、local_ip（非空）、local_port（1-65535）、remote_port（0-65535）、authentication、sip_username / sip_password、msg_protocol / stream_protocol / msg_encode（空则回退 UDP / UDP / GB2312）、keepalive_interval（1000-600000）、keepalive_number（1-255）、media_ip、media_port（0-65535）。</para>
        /// <para>返回：PlatformConfigOpReply —— success 表示是否保存成功；restart_required 恒为 true，backup_path 为写入前生成的备份文件路径；校验不通过 / 文件或 <sipaccount> 节点不存在 / 异常时 success=false。</para>
        /// </summary>
        public override Task<PlatformConfigOpReply> SavePlatformConfig(PlatformConfigSaveRequest request, ServerCallContext context)
        {
            var reply = new PlatformConfigOpReply();

            lock (_lock)
            {
                try
                {
                    var invalid = Validate(request);
                    if (invalid != null)
                    {
                        reply.Success = false;
                        reply.Message = invalid;
                        return Task.FromResult(reply);
                    }

                    /* 先落库（state 挂载卷，重建容器不丢），再把库里的值回写到 Config/gb28181.xml 供 SIP 初始化读取 */
                    var data = new PlatformConfigData
                    {
                        LocalId = request.LocalId.Trim(),
                        LocalIp = request.LocalIp.Trim(),
                        LocalPort = request.LocalPort,
                        RemotePort = request.RemotePort,
                        Authentication = request.Authentication,
                        SipUsername = request.SipUsername ?? "",
                        SipPassword = request.SipPassword ?? "",
                        MsgProtocol = Normalize(request.MsgProtocol, "UDP"),
                        StreamProtocol = Normalize(request.StreamProtocol, "UDP"),
                        MsgEncode = Normalize(request.MsgEncode, "GB2312"),
                        KeepaliveInterval = request.KeepaliveInterval,
                        KeepaliveNumber = request.KeepaliveNumber,
                        MediaIp = request.MediaIp ?? "",
                        MediaPort = request.MediaPort
                    };

                    string backupPath = PlatformConfigStore.Save(data);

                    reply.Success = true;
                    reply.RestartRequired = true;
                    reply.BackupPath = backupPath;
                    reply.Message = "已保存到数据库（platform_config），并回写到 " + ConfigFilePath +
                                    (string.IsNullOrEmpty(backupPath) ? "" : "（备份：" + Path.GetFileName(backupPath) + "）") +
                                    "。SIP 通道在服务端启动时绑定，请重启服务端后生效。";
                    logger.Info("SavePlatformConfig ok, backup=" + backupPath);
                }
                catch (Exception ex)
                {
                    reply.Success = false;
                    reply.Message = "保存失败：" + ex.Message;
                    logger.Warn("SavePlatformConfig error: " + ex.Message);
                }
            }

            return Task.FromResult(reply);
        }

        // ============================================================ 校验与工具

        /// <summary>校验必填与取值范围，返回 null 表示通过</summary>
        private static string Validate(PlatformConfigSaveRequest r)
        {
            if (r == null)
            {
                return "请求参数为空";
            }
            if (string.IsNullOrEmpty(r.LocalId) || !_gbIdRegex.IsMatch(r.LocalId.Trim()))
            {
                return "平台编码 LocalID 必须是 20 位数字，例如 34020000002000000001";
            }
            if (string.IsNullOrEmpty(r.LocalIp) || r.LocalIp.Trim().Length == 0)
            {
                return "平台 IP（LocalIP）不能为空";
            }
            if (r.LocalPort < 1 || r.LocalPort > 65535)
            {
                return "SIP 端口 LocalPort 必须在 1 - 65535 之间";
            }
            if (r.RemotePort < 0 || r.RemotePort > 65535)
            {
                return "RemotePort 必须在 0 - 65535 之间";
            }
            if (r.KeepaliveInterval < 1000 || r.KeepaliveInterval > 600000)
            {
                return "心跳间隔 KeepaliveInterval 建议在 1000 - 600000 毫秒之间";
            }
            if (r.KeepaliveNumber < 1 || r.KeepaliveNumber > 255)
            {
                return "心跳次数 KeepaliveNumber 必须在 1 - 255 之间";
            }
            if (r.MediaPort < 0 || r.MediaPort > 65535)
            {
                return "媒体端口 MediaPort 必须在 0 - 65535 之间";
            }
            return null;
        }

        private static string Normalize(string value, string fallback)
        {
            if (string.IsNullOrEmpty(value))
            {
                return fallback;
            }
            return value.Trim();
        }

        /// <summary>
        /// 配置文件是否比进程启动时间新 —— 即「改过但还没重启」。
        /// 用它比对比对运行态，不需要去碰 SipStorage（那个属性 getter 会发起 gRPC 调用）。
        /// </summary>
        private static bool IsRestartRequired()
        {
            try
            {
                if (!File.Exists(ConfigFilePath))
                {
                    return false;
                }
                using (var process = Process.GetCurrentProcess())
                {
                    return File.GetLastWriteTime(ConfigFilePath) > process.StartTime;
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
