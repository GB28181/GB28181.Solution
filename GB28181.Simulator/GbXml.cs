using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GB28181.Simulator
{
    /// <summary>
    /// 国标 MANSCDP / MANSRTSP 报文构造。
    /// 所有方法只返回字符串，编码由调用方按配置决定（utf-8 / gb2312）。
    /// </summary>
    internal static class GbXml
    {
        public static string Head(string encodingName)
        {
            return "<?xml version=\"1.0\" encoding=\"" + (encodingName ?? "utf-8").ToUpperInvariant() + "\"?>\n";
        }

        /// <summary>目录响应（Catalog）：一台设备下的全部通道</summary>
        public static string Catalog(DeviceOptions device, string sn, string encodingName)
        {
            // 有配置安装坐标才下发，平台会把 Longitude/Latitude 落到通道表，供「设备位置」地图打点
            string coord = device.Longitude.HasValue && device.Latitude.HasValue
                ? "    <Longitude>" + device.Longitude.Value.ToString("F6", CultureInfo.InvariantCulture) + "</Longitude>\n" +
                  "    <Latitude>" + device.Latitude.Value.ToString("F6", CultureInfo.InvariantCulture) + "</Latitude>\n"
                : "";

            var items = new StringBuilder();
            foreach (var channel in device.Channels)
            {
                items.Append(
                    "  <Item>\n" +
                    "    <DeviceID>" + Esc(channel.Id) + "</DeviceID>\n" +
                    "    <Name>" + Esc(channel.Name) + "</Name>\n" +
                    "    <Manufacturer>" + Esc(device.Manufacturer) + "</Manufacturer>\n" +
                    "    <Model>" + Esc(device.Model) + "</Model>\n" +
                    "    <Owner>SwallowSim</Owner>\n" +
                    "    <CivilCode>340200</CivilCode>\n" +
                    "    <Address>" + Esc(device.Address) + "</Address>\n" +
                    "    <Parental>0</Parental>\n" +
                    "    <ParentID>" + Esc(device.DeviceId) + "</ParentID>\n" +
                    "    <RegisterWay>1</RegisterWay>\n" +
                    "    <Secrecy>0</Secrecy>\n" +
                    "    <Status>ON</Status>\n" +
                    coord +
                    "  </Item>\n");
            }

            return Head(encodingName) +
                   "<Response>\n" +
                   "  <CmdType>Catalog</CmdType>\n" +
                   "  <SN>" + sn + "</SN>\n" +
                   "  <DeviceID>" + Esc(device.DeviceId) + "</DeviceID>\n" +
                   "  <SumNum>" + device.Channels.Count + "</SumNum>\n" +
                   "  <DeviceList Num=\"" + device.Channels.Count + "\">\n" +
                   items +
                   "  </DeviceList>\n" +
                   "</Response>";
        }

        /// <summary>设备状态响应（DeviceStatus）</summary>
        public static string DeviceStatus(string deviceId, string sn, string encodingName)
        {
            return Head(encodingName) +
                   "<Response>\n" +
                   "  <CmdType>DeviceStatus</CmdType>\n" +
                   "  <SN>" + sn + "</SN>\n" +
                   "  <DeviceID>" + Esc(deviceId) + "</DeviceID>\n" +
                   "  <Result>OK</Result>\n" +
                   "  <Online>ONLINE</Online>\n" +
                   "  <Status>OK</Status>\n" +
                   "  <Encode>ON</Encode>\n" +
                   "  <Record>OFF</Record>\n" +
                   "  <DeviceTime>" + DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss") + "</DeviceTime>\n" +
                   "</Response>";
        }

        /// <summary>设备信息响应（DeviceInfo）</summary>
        public static string DeviceInfo(DeviceOptions device, string sn, string encodingName, string responseDeviceId = null)
        {
            var id = string.IsNullOrEmpty(responseDeviceId) ? device.DeviceId : responseDeviceId;
            return Head(encodingName) +
                   "<Response>\n" +
                   "  <CmdType>DeviceInfo</CmdType>\n" +
                   "  <SN>" + sn + "</SN>\n" +
                   "  <DeviceID>" + Esc(id) + "</DeviceID>\n" +
                   "  <Result>OK</Result>\n" +
                   "  <DeviceName>" + Esc(device.Name) + "</DeviceName>\n" +
                   "  <Manufacturer>" + Esc(device.Manufacturer) + "</Manufacturer>\n" +
                   "  <Model>" + Esc(device.Model) + "</Model>\n" +
                   "  <Firmware>" + Esc(device.Firmware) + "</Firmware>\n" +
                   "  <Channel>" + device.Channels.Count + "</Channel>\n" +
                   "</Response>";
        }

        /// <summary>配置下载响应（ConfigDownload / BasicParam）</summary>
        public static string ConfigDownload(DeviceOptions device, string sn, string encodingName, int expiresSeconds, int keepaliveSeconds, string responseDeviceId = null)
        {
            var id = string.IsNullOrEmpty(responseDeviceId) ? device.DeviceId : responseDeviceId;
            return Head(encodingName) +
                   "<Response>\n" +
                   "  <CmdType>ConfigDownload</CmdType>\n" +
                   "  <SN>" + sn + "</SN>\n" +
                   "  <DeviceID>" + Esc(id) + "</DeviceID>\n" +
                   "  <Result>OK</Result>\n" +
                   "  <BasicParam>\n" +
                   "    <Name>" + Esc(device.Name) + "</Name>\n" +
                   "    <Expiration>" + expiresSeconds + "</Expiration>\n" +
                   "    <HeartBeatInterval>" + keepaliveSeconds + "</HeartBeatInterval>\n" +
                   "    <HeartBeatCount>3</HeartBeatCount>\n" +
                   "  </BasicParam>\n" +
                   "</Response>";
        }

        /// <summary>预置位查询响应（PresetQuery）：固定返回 3 个模拟预置位</summary>
        public static string PresetQuery(DeviceOptions device, string sn, string encodingName, string responseDeviceId = null)
        {
            var id = string.IsNullOrEmpty(responseDeviceId) ? device.DeviceId : responseDeviceId;
            var items = new StringBuilder();
            for (int i = 1; i <= 3; i++)
            {
                items.Append(
                    "  <Item>\n" +
                    "    <PresetID>" + i + "</PresetID>\n" +
                    "    <PresetName>预置位 " + i + "</PresetName>\n" +
                    "  </Item>\n");
            }

            return Head(encodingName) +
                   "<Response>\n" +
                   "  <CmdType>PresetQuery</CmdType>\n" +
                   "  <SN>" + sn + "</SN>\n" +
                   "  <DeviceID>" + Esc(id) + "</DeviceID>\n" +
                   "  <SumNum>3</SumNum>\n" +
                   "  <PresetList Num=\"3\">\n" +
                   items +
                   "  </PresetList>\n" +
                   "</Response>";
        }

        /// <summary>录像文件检索响应（RecordInfo）：固定返回两条近一小时的模拟录像</summary>
        public static string RecordInfo(DeviceOptions device, string sn, string encodingName, string responseDeviceId = null)
        {
            var id = string.IsNullOrEmpty(responseDeviceId) ? device.DeviceId : responseDeviceId;
            var now = DateTime.Now;
            var items = new StringBuilder();
            for (int i = 0; i < 2; i++)
            {
                var begin = now.AddHours(-(i + 1));
                var end = begin.AddMinutes(30);
                items.Append(
                    "  <Item>\n" +
                    "    <DeviceID>" + Esc(id) + "</DeviceID>\n" +
                    "    <Name>模拟录像" + (i + 1) + "</Name>\n" +
                    "    <FilePath>sim://" + Esc(id) + "/" + (i + 1) + "</FilePath>\n" +
                    "    <Address>" + Esc(device.Address) + "</Address>\n" +
                    "    <StartTime>" + begin.ToString("yyyy-MM-ddTHH:mm:ss") + "</StartTime>\n" +
                    "    <EndTime>" + end.ToString("yyyy-MM-ddTHH:mm:ss") + "</EndTime>\n" +
                    "    <Secrecy>0</Secrecy>\n" +
                    "    <Type>time</Type>\n" +
                    "  </Item>\n");
            }

            return Head(encodingName) +
                   "<Response>\n" +
                   "  <CmdType>RecordInfo</CmdType>\n" +
                   "  <SN>" + sn + "</SN>\n" +
                   "  <DeviceID>" + Esc(device.DeviceId) + "</DeviceID>\n" +
                   "  <Name>" + Esc(device.Name) + "</Name>\n" +
                   "  <SumNum>2</SumNum>\n" +
                   "  <RecordList Num=\"2\">\n" +
                   items +
                   "  </RecordList>\n" +
                   "</Response>";
        }

        /// <summary>心跳（Notify / Keepalive）</summary>
        public static string Keepalive(string deviceId, int sn, string encodingName)
        {
            return Head(encodingName) +
                   "<Notify>\n" +
                   "  <CmdType>Keepalive</CmdType>\n" +
                   "  <SN>" + sn + "</SN>\n" +
                   "  <DeviceID>" + Esc(deviceId) + "</DeviceID>\n" +
                   "  <Status>OK</Status>\n" +
                   "</Notify>";
        }

        /// <summary>
        /// 报警/事件上报（Notify / Alarm）。
        /// eventType 为 GB28181 报警事件类型：1=视频信号丢失 2=视频遮挡/设备离线 3=存储介质故障
        /// 4=动态检测（移动侦测）5=外部报警；传 0 时不输出 EventType 元素（兼容旧报文）。
        /// </summary>
        public static string Alarm(DeviceOptions device, int sn, string encodingName, int priority, string description, int eventType = 0)
        {
            var eventTypeLine = eventType > 0
                ? "  <EventType>" + eventType + "</EventType>\n"
                : "";
            return Head(encodingName) +
                   "<Notify>\n" +
                   "  <CmdType>Alarm</CmdType>\n" +
                   "  <SN>" + sn + "</SN>\n" +
                   "  <DeviceID>" + Esc(device.DeviceId) + "</DeviceID>\n" +
                   eventTypeLine +
                   "  <AlarmPriority>" + priority + "</AlarmPriority>\n" +
                   "  <AlarmMethod>5</AlarmMethod>\n" +
                   "  <AlarmTime>" + DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss") + "</AlarmTime>\n" +
                   "  <AlarmDescription>" + Esc(description) + "</AlarmDescription>\n" +
                   "</Notify>";
        }

        /// <summary>移动位置上报（Notify / MobilePosition）</summary>
        public static string MobilePosition(DeviceOptions device, int sn, string encodingName,
            double longitude, double latitude, double speed, double direction, double altitude)
        {
            return Head(encodingName) +
                   "<Notify>\n" +
                   "  <CmdType>MobilePosition</CmdType>\n" +
                   "  <SN>" + sn + "</SN>\n" +
                   "  <DeviceID>" + Esc(device.DeviceId) + "</DeviceID>\n" +
                   "  <Time>" + DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss") + "</Time>\n" +
                   "  <Longitude>" + longitude.ToString("F6") + "</Longitude>\n" +
                   "  <Latitude>" + latitude.ToString("F6") + "</Latitude>\n" +
                   "  <Speed>" + speed.ToString("F1") + "</Speed>\n" +
                   "  <Direction>" + direction.ToString("F0") + "</Direction>\n" +
                   "  <Altitude>" + altitude.ToString("F1") + "</Altitude>\n" +
                   "</Notify>";
        }

        /// <summary>目录变更通知（Notify / Catalog），订阅后主动推一次</summary>
        public static string CatalogNotify(DeviceOptions device, int sn, string encodingName)
        {
            var body = Catalog(device, sn.ToString(), encodingName);
            // Catalog() 生成的是 <Response>，NOTIFY 里需要 <Notify> 包一层 Catalog 体
            int start = body.IndexOf("<Response>", StringComparison.Ordinal);
            int end = body.LastIndexOf("</Response>", StringComparison.Ordinal);
            var inner = start >= 0 && end > start
                ? body.Substring(start + "<Response>".Length, end - start - "<Response>".Length)
                : "";

            return Head(encodingName) + "<Notify>" + inner + "</Notify>";
        }

        private static string Esc(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "";
            }
            return value
                .Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("\"", "&quot;")
                .Replace("'", "&apos;");
        }
    }
}
