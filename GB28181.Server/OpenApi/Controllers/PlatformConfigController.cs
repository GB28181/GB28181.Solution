using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using GB28181.Server.OpenApi.Core;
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
                    PlatformConfigData data = PlatformConfigStore.Load() ?? PlatformConfigStore.ImportFromXml();
                    if (data == null)
                    {
                        return RespResult.Faild("平台配置不存在：数据库中无记录，且配置文件不存在或缺少 <sipaccount> 节点（" + ConfigFilePath + "）",
                            ResponseCode.NOT_FOUND);
                    }

                    string localId = data.LocalId ?? "";
                    bool restartRequired = IsRestartRequired();
                    return RespResult.Sucess(new
                    {
                        success = true,
                        message = restartRequired ? "配置比当前进程启动时间新：改动尚未生效，请重启服务端" : "已读取当前配置",
                        localId,
                        localIp = data.LocalIp,
                        localPort = data.LocalPort,
                        remotePort = data.RemotePort,
                        authentication = data.Authentication,
                        sipUsername = data.SipUsername,
                        sipPassword = data.SipPassword,
                        msgProtocol = data.MsgProtocol,
                        streamProtocol = data.StreamProtocol,
                        msgEncode = data.MsgEncode,
                        keepaliveInterval = data.KeepaliveInterval,
                        keepaliveNumber = data.KeepaliveNumber,
                        mediaIp = data.MediaIp,
                        mediaPort = data.MediaPort,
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

                    return RespResult.Sucess(new
                    {
                        success = true,
                        message = "已保存到数据库（platform_config），并回写到 " + ConfigFilePath +
                                   (string.IsNullOrEmpty(backupPath) ? "" : "（备份：" + Path.GetFileName(backupPath) + "）") +
                                   "。SIP 通道在服务端启动时绑定，请重启服务端后生效。",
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

        private static string Normalize(string value, string fallback)
        {
            if (string.IsNullOrEmpty(value))
            {
                return fallback;
            }
            return value.Trim();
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
