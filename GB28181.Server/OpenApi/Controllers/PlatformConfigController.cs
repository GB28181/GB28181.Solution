using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using GB28181.Server.OpenApi.Models;
using Microsoft.AspNetCore.Mvc;

namespace GB28181.Server.OpenApi.Controllers
{
    /// <summary>
    /// 平台接入配置 RESTful 接口（/open/api/platform-config）。
    /// 对应 gRPC 服务 PlatformConfig（PlatformConfigImpl）：读写服务端 Config/gb28181.xml 的平台自身 SIP 接入配置。
    /// 业务逻辑与 PlatformConfigImpl 保持一致：不依赖门面，直接读写配置文件；两个接口共用同一把 _lock 串行化文件访问；
    /// 写前先备份，写入后返回 restart_required=true（SIP 通道在启动时绑定 UDP 端口，需重启服务端才生效）。
    /// </summary>
    [ApiController]
    [Route("open/api/platform-config")]
    public class PlatformConfigController : ControllerBase
    {
        private static readonly object _lock = new object();

        /// <summary>GB/T 28181 编码：20 位数字</summary>
        private static readonly Regex _gbIdRegex = new Regex(@"^\d{20}$", RegexOptions.Compiled);

        /// <summary>配置文件路径（与 Config/mediaServers.json 同级，随程序发布）</summary>
        private static string ConfigFilePath
        {
            get { return Path.Combine(AppContext.BaseDirectory, "Config", "gb28181.xml"); }
        }

        /// <summary>读取平台接入配置（LocalPort/RemotePort/KeepaliveInterval/KeepaliveNumber/MediaPort 缺省值分别为 5061/5060/5000/3/0）。</summary>
        [HttpGet]
        public RespResultData Get()
        {
            lock (_lock)
            {
                try
                {
                    if (!System.IO.File.Exists(ConfigFilePath))
                    {
                        return RespResult.Faild("配置文件不存在：" + ConfigFilePath, ResponseCode.NOT_FOUND);
                    }

                    var doc = new XmlDocument();
                    doc.Load(ConfigFilePath);

                    var node = FirstAccount(doc);
                    if (node == null)
                    {
                        return RespResult.Faild("配置文件里没有 <sipaccount> 节点：" + ConfigFilePath, ResponseCode.NOT_FOUND);
                    }

                    string localId = Text(node, "LocalID");
                    bool restartRequired = IsRestartRequired();
                    return RespResult.Sucess(new
                    {
                        success = true,
                        message = restartRequired ? "配置文件比当前进程启动时间新：改动尚未生效，请重启服务端" : "已读取当前配置",
                        localId,
                        localIp = Text(node, "LocalIP"),
                        localPort = IntValue(node, "LocalPort", 5061),
                        remotePort = IntValue(node, "RemotePort", 5060),
                        authentication = BoolValue(node, "Authentication", false),
                        sipUsername = Text(node, "SIPUsername"),
                        sipPassword = Text(node, "SIPPassword"),
                        msgProtocol = Text(node, "MsgProtocol"),
                        streamProtocol = Text(node, "StreamProtocol"),
                        msgEncode = Text(node, "MsgEncode"),
                        keepaliveInterval = IntValue(node, "KeepaliveInterval", 5000),
                        keepaliveNumber = IntValue(node, "KeepaliveNumber", 3),
                        mediaIp = Text(node, "MediaIP"),
                        mediaPort = IntValue(node, "MediaPort", 0),
                        sipDomain = localId.Length >= 10 ? localId.Substring(0, 10) : "",
                        configPath = ConfigFilePath,
                        restartRequired
                    });
                }
                catch (Exception ex)
                {
                    return RespResult.Faild("读取失败：" + ex.Message);
                }
            }
        }

        /// <summary>保存平台接入配置：校验通过后写回 Config/gb28181.xml，写前自动备份；保存后需重启服务端才生效。</summary>
        [HttpPost("save")]
        public RespResultData Save([FromBody] PlatformConfigSaveRequestDto request)
        {
            lock (_lock)
            {
                try
                {
                    var invalid = Validate(request);
                    if (invalid != null)
                    {
                        return RespResult.Faild(invalid, ResponseCode.DATA_ERROR);
                    }

                    if (!System.IO.File.Exists(ConfigFilePath))
                    {
                        return RespResult.Faild("配置文件不存在：" + ConfigFilePath, ResponseCode.NOT_FOUND);
                    }

                    var doc = new XmlDocument();
                    doc.Load(ConfigFilePath);

                    var node = FirstAccount(doc);
                    if (node == null)
                    {
                        return RespResult.Faild("配置文件里没有 <sipaccount> 节点：" + ConfigFilePath, ResponseCode.NOT_FOUND);
                    }

                    SetValue(doc, node, "LocalID", request.LocalId.Trim());
                    SetValue(doc, node, "LocalIP", request.LocalIp.Trim());
                    SetValue(doc, node, "LocalPort", request.LocalPort.ToString(CultureInfo.InvariantCulture));
                    SetValue(doc, node, "RemotePort", request.RemotePort.ToString(CultureInfo.InvariantCulture));
                    SetValue(doc, node, "Authentication", request.Authentication ? "true" : "false");
                    SetValue(doc, node, "SIPUsername", request.SipUsername ?? "");
                    SetValue(doc, node, "SIPPassword", request.SipPassword ?? "");
                    SetValue(doc, node, "MsgProtocol", Normalize(request.MsgProtocol, "UDP"));
                    SetValue(doc, node, "StreamProtocol", Normalize(request.StreamProtocol, "UDP"));
                    SetValue(doc, node, "MsgEncode", Normalize(request.MsgEncode, "GB2312"));
                    SetValue(doc, node, "KeepaliveInterval", request.KeepaliveInterval.ToString(CultureInfo.InvariantCulture));
                    SetValue(doc, node, "KeepaliveNumber", request.KeepaliveNumber.ToString(CultureInfo.InvariantCulture));
                    SetValue(doc, node, "MediaIP", request.MediaIp ?? "");
                    SetValue(doc, node, "MediaPort", request.MediaPort.ToString(CultureInfo.InvariantCulture));

                    // 备份后再写，格式保持可读（缩进 + UTF-8 BOM，与原文件一致）
                    var backupPath = ConfigFilePath + "." + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".bak";
                    System.IO.File.Copy(ConfigFilePath, backupPath, true);

                    var settings = new XmlWriterSettings
                    {
                        Indent = true,
                        IndentChars = "  ",
                        Encoding = new UTF8Encoding(true),
                        OmitXmlDeclaration = true
                    };
                    using (var writer = XmlWriter.Create(ConfigFilePath, settings))
                    {
                        doc.Save(writer);
                    }

                    return RespResult.Sucess(new
                    {
                        success = true,
                        message = "已保存到 " + ConfigFilePath + "（备份：" + Path.GetFileName(backupPath) +
                                   "）。SIP 通道在服务端启动时绑定，请重启服务端后生效。",
                        restartRequired = true,
                        backupPath
                    });
                }
                catch (Exception ex)
                {
                    return RespResult.Faild("保存失败：" + ex.Message);
                }
            }
        }

        // ============================================================ 校验与工具

        /// <summary>校验必填与取值范围，返回 null 表示通过</summary>
        private static string Validate(PlatformConfigSaveRequestDto r)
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

        /// <summary>第一个 sipaccount 节点（兼容 xml 结构微调）</summary>
        private static XmlNode FirstAccount(XmlDocument doc)
        {
            var node = doc.SelectSingleNode("/sipaccounts/sipaccount");
            if (node != null)
            {
                return node;
            }
            return doc.DocumentElement != null ? doc.DocumentElement.FirstChild : null;
        }

        private static string Text(XmlNode parent, string name)
        {
            var el = parent.SelectSingleNode(name);
            if (el == null || el.InnerText == null)
            {
                return "";
            }
            return el.InnerText.Trim();
        }

        private static int IntValue(XmlNode parent, string name, int fallback)
        {
            int v;
            return int.TryParse(Text(parent, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : fallback;
        }

        private static bool BoolValue(XmlNode parent, string name, bool fallback)
        {
            bool v;
            return bool.TryParse(Text(parent, name), out v) ? v : fallback;
        }

        private static string Normalize(string value, string fallback)
        {
            if (string.IsNullOrEmpty(value))
            {
                return fallback;
            }
            return value.Trim();
        }

        /// <summary>写入子元素；不存在则创建（保留文件里既有的注释节点）</summary>
        private static void SetValue(XmlDocument doc, XmlNode parent, string name, string value)
        {
            var el = parent.SelectSingleNode(name);
            if (el == null)
            {
                el = doc.CreateElement(name);
                parent.AppendChild(el);
            }
            el.InnerText = value ?? "";
        }

        /// <summary>配置文件是否比进程启动时间新 —— 即「改过但还没重启」。</summary>
        private static bool IsRestartRequired()
        {
            try
            {
                if (!System.IO.File.Exists(ConfigFilePath))
                {
                    return false;
                }
                using (var process = Process.GetCurrentProcess())
                {
                    return System.IO.File.GetLastWriteTime(ConfigFilePath) > process.StartTime;
                }
            }
            catch
            {
                return false;
            }
        }
    }

    // ============================================================ 请求 DTO

    /// <summary>平台配置保存请求（字段沿用 proto PlatformConfigSaveRequest）。</summary>
    public class PlatformConfigSaveRequestDto
    {
        public string LocalId { get; set; }
        public string LocalIp { get; set; }
        public int LocalPort { get; set; }
        public int RemotePort { get; set; }
        public bool Authentication { get; set; }
        public string SipUsername { get; set; }
        public string SipPassword { get; set; }
        public string MsgProtocol { get; set; }
        public string StreamProtocol { get; set; }
        public string MsgEncode { get; set; }
        public int KeepaliveInterval { get; set; }
        public int KeepaliveNumber { get; set; }
        public string MediaIp { get; set; }
        public int MediaPort { get; set; }
    }
}
