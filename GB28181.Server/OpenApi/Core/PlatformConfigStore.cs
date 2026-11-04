using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;
using GB28181.Logger4Net;
using GB28181.Server.Data;
using Newtonsoft.Json;

namespace GB28181.Server.OpenApi.Core
{
    /// <summary>平台自身接入配置（SIP 编码 / IP / 端口 / 鉴权 / 心跳 / 媒体地址）</summary>
    public sealed class PlatformConfigData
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
        public string UpdatedAt { get; set; }
    }

    /// <summary>
    /// 平台接入配置的持久化：**权威数据在 SQLite**（gb_system_config 的 platform_config，state 挂载卷，
    /// 重新发布/重建容器都不会丢），<c>Config/gb28181.xml</c> 只作为运行期镜像 ——
    /// SIP 初始化仍按原逻辑读这个文件，所以保存时（以及服务启动时）会把库里的值回写到文件。
    ///
    /// 升级兼容：库里没有记录时，首次读取会把现有 xml 的内容导入库，之后一律以库为准。
    /// </summary>
    public static class PlatformConfigStore
    {
        internal const string ConfigKey = "platform_config";
        private static readonly ILog logger = LogManager.GetLogger("RpcServer");
        private static readonly object _lock = new object();

        /// <summary>运行期镜像文件（SIP 初始化读取它）</summary>
        public static string XmlPath
        {
            get { return Path.Combine(AppContext.BaseDirectory, "Config", "gb28181.xml"); }
        }

        /// <summary>从数据库读配置；没有记录返回 null</summary>
        public static PlatformConfigData Load()
        {
            try
            {
                string json = DeviceRepository.GetConfig(ConfigKey, "");
                if (string.IsNullOrWhiteSpace(json)) { return null; }
                return JsonConvert.DeserializeObject<PlatformConfigData>(json);
            }
            catch (Exception ex)
            {
                logger.Warn("读取数据库中的平台配置失败: " + ex.Message);
                return null;
            }
        }

        /// <summary>只写库（用于把既有 xml 迁移进库）</summary>
        public static void SaveToDb(PlatformConfigData data)
        {
            if (data == null) { return; }
            data.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            DeviceRepository.SetConfig(ConfigKey,
                JsonConvert.SerializeObject(data, Newtonsoft.Json.Formatting.Indented));
        }

        /// <summary>
        /// 保存配置：先写 xml 镜像（写前备份，失败即中止、数据库不动），成功后再落库。
        /// 返回备份文件路径；没有旧文件时返回空串。
        /// </summary>
        public static string Save(PlatformConfigData data)
        {
            lock (_lock)
            {
                // 先写文件：xml 写失败说明磁盘/文件有问题，此时数据库不应被改动（保持一致）
                PlatformConfigData previous = Load();
                string backup = WriteXml(data);
                try
                {
                    SaveToDb(data);
                }
                catch (Exception ex)
                {
                    // 库写失败：用库里的旧值把 xml 还原，避免下次启动时旧库值覆盖本次修改
                    try
                    {
                        if (previous != null) { WriteXml(previous, false); }
                    }
                    catch
                    {
                    }
                    throw;
                }
                return backup;
            }
        }

        /// <summary>
        /// 进程启动时调用：如果库里有配置，就把值回写到 xml，保证 SIP 初始化读到的是库里保存的那份。
        /// 返回是否发生了回写。
        /// </summary>
        public static bool ApplyToFile()
        {
            lock (_lock)
            {
                try
                {
                    PlatformConfigData data = Load();
                    if (data == null) { return false; }
                    WriteXml(data, false);
                    logger.Info("平台配置已从数据库回写到 " + XmlPath);
                    return true;
                }
                catch (Exception ex)
                {
                    logger.Warn("平台配置回写 xml 失败: " + ex.Message);
                    return false;
                }
            }
        }

        /// <summary>
        /// 配置是否比进程启动时间新 —— 即「改过但还没重启」。
        /// 以数据库里的 UpdatedAt 为准：启动时会把库里的值回写 xml，文件的修改时间必然晚于进程启动，
        /// 用文件时间判断会永远返回 true。
        /// </summary>
        public static bool IsRestartRequired()
        {
            try
            {
                PlatformConfigData data = Load();
                if (data == null || string.IsNullOrWhiteSpace(data.UpdatedAt))
                {
                    return false;
                }
                DateTime updated;
                if (!DateTime.TryParse(data.UpdatedAt, CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out updated))
                {
                    return false;
                }
                using (var process = Process.GetCurrentProcess())
                {
                    return updated > process.StartTime;
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>把 xml 里的现有值导入数据库（只在库里没有记录时调用一次）</summary>
        public static PlatformConfigData ImportFromXml()
        {
            try
            {
                if (!File.Exists(XmlPath)) { return null; }
                var doc = new XmlDocument();
                doc.Load(XmlPath);
                XmlNode node = FirstAccount(doc);
                if (node == null) { return null; }

                var data = new PlatformConfigData
                {
                    LocalId = Text(node, "LocalID"),
                    LocalIp = Text(node, "LocalIP"),
                    LocalPort = IntValue(node, "LocalPort", 5061),
                    RemotePort = IntValue(node, "RemotePort", 5060),
                    Authentication = BoolValue(node, "Authentication", false),
                    SipUsername = Text(node, "SIPUsername"),
                    SipPassword = Text(node, "SIPPassword"),
                    MsgProtocol = Text(node, "MsgProtocol"),
                    StreamProtocol = Text(node, "StreamProtocol"),
                    MsgEncode = Text(node, "MsgEncode"),
                    KeepaliveInterval = IntValue(node, "KeepaliveInterval", 5000),
                    KeepaliveNumber = IntValue(node, "KeepaliveNumber", 3),
                    MediaIp = Text(node, "MediaIP"),
                    MediaPort = IntValue(node, "MediaPort", 0)
                };

                if (string.IsNullOrEmpty(data.LocalId)) { return null; }
                SaveToDb(data);
                logger.Info("已将 " + XmlPath + " 的平台配置导入数据库");
                return data;
            }
            catch (Exception ex)
            {
                logger.Warn("导入平台配置到数据库失败: " + ex.Message);
                return null;
            }
        }

        /* ---------------- xml 读写（与原有实现保持一致：备份 + 缩进 + UTF-8 BOM） ---------------- */

        private static string WriteXml(PlatformConfigData data, bool backup = true)
        {
            if (data == null) { throw new ArgumentNullException(nameof(data)); }

            string dir = Path.GetDirectoryName(XmlPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) { Directory.CreateDirectory(dir); }

            XmlDocument doc;
            string backupPath = "";
            if (File.Exists(XmlPath))
            {
                doc = new XmlDocument();
                doc.Load(XmlPath);
                if (backup)
                {
                    backupPath = XmlPath + "." + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".bak";
                    try { File.Copy(XmlPath, backupPath, true); }
                    catch (Exception ex) { logger.Warn("备份 gb28181.xml 失败: " + ex.Message); }
                }
            }
            else
            {
                doc = new XmlDocument();
                doc.AppendChild(doc.CreateXmlDeclaration("1.0", "utf-8", null));
                XmlElement root = doc.CreateElement("sipaccounts");
                doc.AppendChild(root);
                root.AppendChild(doc.CreateElement("sipaccount"));
            }

            XmlNode node = FirstAccount(doc);
            if (node == null)
            {
                XmlElement root = doc.DocumentElement;
                node = doc.CreateElement("sipaccount");
                root.AppendChild(node);
            }

            SetValue(doc, node, "LocalID", data.LocalId);
            SetValue(doc, node, "LocalIP", data.LocalIp);
            SetValue(doc, node, "LocalPort", data.LocalPort.ToString(CultureInfo.InvariantCulture));
            SetValue(doc, node, "RemotePort", data.RemotePort.ToString(CultureInfo.InvariantCulture));
            SetValue(doc, node, "Authentication", data.Authentication ? "true" : "false");
            SetValue(doc, node, "SIPUsername", data.SipUsername ?? "");
            SetValue(doc, node, "SIPPassword", data.SipPassword ?? "");
            SetValue(doc, node, "MsgProtocol", Normalize(data.MsgProtocol, "UDP"));
            SetValue(doc, node, "StreamProtocol", Normalize(data.StreamProtocol, "UDP"));
            SetValue(doc, node, "MsgEncode", Normalize(data.MsgEncode, "GB2312"));
            SetValue(doc, node, "KeepaliveInterval", data.KeepaliveInterval.ToString(CultureInfo.InvariantCulture));
            SetValue(doc, node, "KeepaliveNumber", data.KeepaliveNumber.ToString(CultureInfo.InvariantCulture));
            SetValue(doc, node, "MediaIP", data.MediaIp ?? "");
            SetValue(doc, node, "MediaPort", data.MediaPort.ToString(CultureInfo.InvariantCulture));

            var settings = new XmlWriterSettings
            {
                Indent = true,
                IndentChars = "  ",
                Encoding = new UTF8Encoding(true),
                OmitXmlDeclaration = true
            };
            using (var writer = XmlWriter.Create(XmlPath, settings))
            {
                doc.Save(writer);
            }
            return backupPath;
        }

        private static XmlNode FirstAccount(XmlDocument doc)
        {
            XmlNode node = doc.SelectSingleNode("/sipaccounts/sipaccount");
            if (node != null) { return node; }
            return doc.DocumentElement != null ? doc.DocumentElement.FirstChild : null;
        }

        private static string Text(XmlNode parent, string name)
        {
            XmlNode el = parent.SelectSingleNode(name);
            return el == null || el.InnerText == null ? "" : el.InnerText.Trim();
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
            return string.IsNullOrEmpty(value) ? fallback : value.Trim();
        }

        private static void SetValue(XmlDocument doc, XmlNode parent, string name, string value)
        {
            XmlNode el = parent.SelectSingleNode(name);
            if (el == null)
            {
                el = doc.CreateElement(name);
                parent.AppendChild(el);
            }
            el.InnerText = value ?? "";
        }
    }
}
