using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace GB28181.Simulator
{
    /// <summary>平台侧接入信息</summary>
    public class PlatformOptions
    {
        public string Host { get; set; } = "127.0.0.1";
        public int Port { get; set; } = 5061;
        public string Id { get; set; } = "34020000002000000001";
    }

    public class MediaOptions
    {
        /// <summary>应答 SDP 里声明的本机媒体地址（通常填模拟器所在主机地址）</summary>
        public string Ip { get; set; } = "127.0.0.1";
        public int Port { get; set; } = 9000;
        public int RtpPayloadType { get; set; } = 96;
    }

    public class StreamOptions
    {
        /// <summary>是否发流；false = 只跑信令</summary>
        public bool Enabled { get; set; } = true;
        /// <summary>MPEG-PS 码流文件；留空则只跑信令</summary>
        public string PsFile { get; set; } = "";
        /// <summary>码流文件对应时长（秒），用于推算发送码率</summary>
        public double DurationSeconds { get; set; } = 3;
    }

    public class TsPushOptions
    {
        public bool Enabled { get; set; }
        public string Host { get; set; } = "";
        public int Port { get; set; }
        public string File { get; set; } = "";
        public double DurationSeconds { get; set; } = 3;
    }

    public class AlarmOptions
    {
        /// <summary>&gt;0 时按该周期自动上报报警；0 表示只在键盘按 a 时上报</summary>
        public int AutoIntervalSeconds { get; set; }
    }

    public class ChannelOptions
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }

    /// <summary>一台被模拟的设备（摄像机或 NVR）</summary>
    public class DeviceOptions
    {
        public string DeviceId { get; set; } = "";
        public string Name { get; set; } = "燕子模拟设备";
        /// <summary>本机 SIP 监听端口：每台设备一个端口，互不冲突</summary>
        public int LocalPort { get; set; } = 5062;
        /// <summary>SSRC（十进制字符串）。流媒体服务器用它的十六进制当流名，固定后播放地址才稳定</summary>
        public string Ssrc { get; set; } = "0100000001";
        public string Address { get; set; } = "测试安装地址";
        public string Manufacturer { get; set; } = "SwallowSim";
        public string Model { get; set; } = "SW-SIM-IPC";
        public string Firmware { get; set; } = "2.0.0";
        public List<ChannelOptions> Channels { get; set; } = new List<ChannelOptions>();
    }

    /// <summary>模拟器完整配置（simulator.json + 命令行覆盖）</summary>
    public class SimulatorOptions
    {
        public PlatformOptions Platform { get; set; } = new PlatformOptions();
        public string LocalIp { get; set; } = "127.0.0.1";
        /// <summary>报文编码：gb2312（默认，与平台 MsgEncode 一致）/ utf-8</summary>
        public string Encoding { get; set; } = "gb2312";
        /// <summary>
        /// 是否跟随平台来源端点变化。默认 false：只认配置的平台地址，避免同机多个模拟器互相带偏；
        /// 平台经 NAT / 代理换端口回包时打开。
        /// </summary>
        public bool AllowSourceChange { get; set; }
        public int RegisterIntervalSeconds { get; set; } = 60;
        public int ExpiresSeconds { get; set; } = 3600;
        public int KeepaliveIntervalSeconds { get; set; } = 5;
        public MediaOptions Media { get; set; } = new MediaOptions();
        public StreamOptions Stream { get; set; } = new StreamOptions();
        public TsPushOptions TsPush { get; set; } = new TsPushOptions();
        public AlarmOptions Alarm { get; set; } = new AlarmOptions();
        public List<DeviceOptions> Devices { get; set; } = new List<DeviceOptions>();

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        /// <summary>从 JSON 文件读取配置；文件不存在时返回默认配置</summary>
        public static SimulatorOptions LoadFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return new SimulatorOptions();
            }
            var json = File.ReadAllText(path);
            var options = JsonSerializer.Deserialize<SimulatorOptions>(json, JsonOptions);
            return options ?? new SimulatorOptions();
        }
    }
}
