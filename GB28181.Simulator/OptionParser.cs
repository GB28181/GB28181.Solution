using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace GB28181.Simulator
{
    /// <summary>
    /// 命令行参数解析：配置文件（simulator.json）为底，命令行覆盖。
    /// 单独抽出来，避免把参数处理混进主流程。
    /// </summary>
    internal static class OptionParser
    {
        public const string DefaultConfigFile = "simulator.json";

        /// <summary>解析成功返回配置；--help 或参数错误返回 null（错误信息写入 error）</summary>
        public static SimulatorOptions Parse(string[] args, out string error)
        {
            error = null;

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--help" || args[i] == "-h" || args[i] == "/?")
                {
                    PrintHelp();
                    return null;
                }
            }

            var configPath = DefaultConfigFile;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "--config")
                {
                    configPath = args[i + 1];
                }
            }

            var options = File.Exists(configPath)
                ? SimulatorOptions.LoadFile(configPath)
                : new SimulatorOptions();

            if (!File.Exists(configPath))
            {
                Log.Warn("cfg", "配置文件不存在：" + Path.GetFullPath(configPath) + "，使用内置默认值");
            }

            if (options.Devices == null)
            {
                options.Devices = new List<DeviceOptions>();
            }

            int deviceCount = 1;

            for (int i = 0; i < args.Length; i++)
            {
                var key = args[i];
                string Value()
                {
                    if (i + 1 >= args.Length)
                    {
                        throw new ArgumentException("参数 " + key + " 缺少取值");
                    }
                    return args[++i];
                }

                try
                {
                    switch (key)
                    {
                        case "--config":
                            Value(); // 已在前面读取
                            break;
                        case "--platform-host":
                            options.Platform.Host = Value();
                            break;
                        case "--platform-port":
                            options.Platform.Port = int.Parse(Value(), CultureInfo.InvariantCulture);
                            break;
                        case "--platform-id":
                            options.Platform.Id = Value();
                            break;
                        case "--local-ip":
                            options.LocalIp = Value();
                            break;
                        case "--local-port":
                            EnsureFirstDevice(options).LocalPort = int.Parse(Value(), CultureInfo.InvariantCulture);
                            break;
                        case "--device-id":
                            EnsureFirstDevice(options).DeviceId = Value();
                            break;
                        case "--device-name":
                            EnsureFirstDevice(options).Name = Value();
                            break;
                        case "--channels":
                            EnsureFirstDevice(options).Channels = ParseChannels(Value());
                            break;
                        case "--device-count":
                            deviceCount = int.Parse(Value(), CultureInfo.InvariantCulture);
                            break;
                        case "--media-ip":
                            options.Media.Ip = Value();
                            break;
                        case "--media-port":
                            options.Media.Port = int.Parse(Value(), CultureInfo.InvariantCulture);
                            break;
                        case "--rtp-payload":
                            options.Media.RtpPayloadType = int.Parse(Value(), CultureInfo.InvariantCulture);
                            break;
                        case "--stream-file":
                            options.Stream.PsFile = Value();
                            break;
                        case "--stream-duration":
                            options.Stream.DurationSeconds = double.Parse(Value(), CultureInfo.InvariantCulture);
                            break;
                        case "--no-stream":
                            options.Stream.Enabled = false;
                            break;
                        case "--keepalive-interval":
                            options.KeepaliveIntervalSeconds = int.Parse(Value(), CultureInfo.InvariantCulture);
                            break;
                        case "--register-interval":
                            options.RegisterIntervalSeconds = int.Parse(Value(), CultureInfo.InvariantCulture);
                            break;
                        case "--expires":
                            options.ExpiresSeconds = int.Parse(Value(), CultureInfo.InvariantCulture);
                            break;
                        case "--encoding":
                            options.Encoding = Value();
                            break;
                        case "--allow-source-change":
                            options.AllowSourceChange = true;
                            break;
                        case "--ts-host":
                            options.TsPush.Host = Value();
                            options.TsPush.Enabled = true;
                            break;
                        case "--ts-port":
                            options.TsPush.Port = int.Parse(Value(), CultureInfo.InvariantCulture);
                            options.TsPush.Enabled = options.TsPush.Port > 0;
                            break;
                        case "--ts-file":
                            options.TsPush.File = Value();
                            break;
                        case "--ts-duration":
                            options.TsPush.DurationSeconds = double.Parse(Value(), CultureInfo.InvariantCulture);
                            break;
                        case "--alarm-interval":
                            options.Alarm.AutoIntervalSeconds = int.Parse(Value(), CultureInfo.InvariantCulture);
                            break;
                        default:
                            throw new ArgumentException("未知参数：" + key + "（用 --help 查看可用参数）");
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return null;
                }
            }

            if (options.Devices.Count == 0)
            {
                options.Devices.Add(new DeviceOptions());
            }

            if (deviceCount > 1)
            {
                options.Devices = ExpandDevices(options.Devices[0], deviceCount);
            }

            error = Validate(options);
            return error == null ? options : null;
        }

        public static void PrintHelp()
        {
            Console.WriteLine();
            Console.WriteLine("燕子摄像头/NVR 模拟器 —— GB28181 设备模拟");
            Console.WriteLine();
            Console.WriteLine("用法：GB28181.Simulator [选项]");
            Console.WriteLine();
            Console.WriteLine("  --config <file>            配置文件，默认 " + DefaultConfigFile);
            Console.WriteLine("  --platform-host <ip>       平台地址（默认 127.0.0.1）");
            Console.WriteLine("  --platform-port <n>        平台 SIP 端口（默认 5061）");
            Console.WriteLine("  --platform-id <id>         平台 SIP 编码（20 位）");
            Console.WriteLine("  --local-ip <ip>            模拟器本机地址");
            Console.WriteLine("  --local-port <n>           第一台设备的 SIP 端口（默认 5062）");
            Console.WriteLine("  --device-id <id>           第一台设备编码（20 位）");
            Console.WriteLine("  --device-name <name>       第一台设备名称");
            Console.WriteLine("  --channels <id:name,...>   第一台设备的通道列表");
            Console.WriteLine("  --device-count <n>         按第一台复制出 n 台（编码末两位 / 端口 / SSRC 递增）");
            Console.WriteLine("  --media-ip <ip>            应答 SDP 中声明的媒体地址");
            Console.WriteLine("  --media-port <n>           应答 SDP 中声明的媒体端口");
            Console.WriteLine("  --rtp-payload <n>          RTP 载荷类型（默认 96）");
            Console.WriteLine("  --stream-file <path>       MPEG-PS 码流文件；留空 = 只跑信令");
            Console.WriteLine("  --stream-duration <sec>    码流文件对应时长，用于推算发送码率");
            Console.WriteLine("  --no-stream                关闭媒体发流");
            Console.WriteLine("  --keepalive-interval <sec> 心跳间隔（默认 5）");
            Console.WriteLine("  --register-interval <sec>  注册刷新间隔（默认 60）");
            Console.WriteLine("  --expires <sec>            注册有效期（默认 3600）");
            Console.WriteLine("  --encoding <gb2312|utf-8>  报文编码（默认 gb2312，需与平台 MsgEncode 一致）");
            Console.WriteLine("  --allow-source-change      允许跟随平台来源端点变化（NAT/代理场景才需要）");
            Console.WriteLine("  --ts-host / --ts-port      可选：把 TS 裸流以 UDP 推给 SRS 收流口");
            Console.WriteLine("  --ts-file / --ts-duration  可选：TS 码流文件与时长");
            Console.WriteLine("  --alarm-interval <sec>     可选：按周期自动上报报警；0 = 只在按 a 时上报");
            Console.WriteLine("  --help                     显示本帮助");
            Console.WriteLine();
            Console.WriteLine("运行中按键：a=触发报警  p=切换位置上报  s=打印状态  q=退出");
            Console.WriteLine();
        }

        private static DeviceOptions EnsureFirstDevice(SimulatorOptions options)
        {
            if (options.Devices.Count == 0)
            {
                options.Devices.Add(new DeviceOptions());
            }
            return options.Devices[0];
        }

        private static List<ChannelOptions> ParseChannels(string value)
        {
            var channels = new List<ChannelOptions>();
            if (string.IsNullOrWhiteSpace(value))
            {
                return channels;
            }

            int index = 0;
            foreach (var item in value.Split(','))
            {
                var text = item.Trim();
                if (text.Length == 0)
                {
                    continue;
                }
                index++;

                var colon = text.IndexOf(':');
                if (colon > 0)
                {
                    channels.Add(new ChannelOptions
                    {
                        Id = text.Substring(0, colon).Trim(),
                        Name = text.Substring(colon + 1).Trim()
                    });
                }
                else
                {
                    channels.Add(new ChannelOptions { Id = text, Name = "模拟通道" + index });
                }
            }

            return channels;
        }

        /// <summary>把第一台设备复制成 count 台：编码末两位、端口、SSRC 依次递增</summary>
        private static List<DeviceOptions> ExpandDevices(DeviceOptions seed, int count)
        {
            var list = new List<DeviceOptions>();

            for (int i = 0; i < count; i++)
            {
                var deviceId = ShiftId(seed.DeviceId, i);
                long ssrc = long.TryParse(seed.Ssrc, out var parsed) ? parsed + i : parsed;

                var device = new DeviceOptions
                {
                    DeviceId = deviceId,
                    Name = i == 0 ? seed.Name : seed.Name + " #" + (i + 1),
                    LocalPort = seed.LocalPort + i,
                    Ssrc = ssrc.ToString(CultureInfo.InvariantCulture),
                    Address = seed.Address,
                    Longitude = seed.Longitude,
                    Latitude = seed.Latitude,
                    Manufacturer = seed.Manufacturer,
                    Model = seed.Model,
                    Firmware = seed.Firmware,
                    Channels = i == 0 && seed.Channels.Count > 0
                        ? seed.Channels
                        : new List<ChannelOptions> { new ChannelOptions { Id = deviceId, Name = seed.Name + " 通道" } }
                };

                list.Add(device);
            }

            return list;
        }

        /// <summary>把 20 位编码的末两位按 index 递增（不足两位补零）</summary>
        private static string ShiftId(string deviceId, int index)
        {
            if (string.IsNullOrEmpty(deviceId) || deviceId.Length < 4 || index == 0)
            {
                return deviceId;
            }

            var head = deviceId.Substring(0, deviceId.Length - 2);
            var tail = deviceId.Substring(deviceId.Length - 2);
            if (!int.TryParse(tail, out var value))
            {
                return deviceId;
            }

            var next = value + index;
            return next >= 0 && next <= 99 ? head + next.ToString("D2") : deviceId;
        }

        private static string Validate(SimulatorOptions options)
        {
            if (options.Devices == null || options.Devices.Count == 0)
            {
                return "配置中没有设备（devices 为空）";
            }

            var ports = new HashSet<int>();
            foreach (var device in options.Devices)
            {
                if (string.IsNullOrWhiteSpace(device.DeviceId) || device.DeviceId.Length != 20 || !device.DeviceId.All(char.IsDigit))
                {
                    return "设备编码必须是 20 位数字：" + (device.DeviceId ?? "(空)");
                }
                if (device.LocalPort < 1 || device.LocalPort > 65535)
                {
                    return "设备 " + device.DeviceId + " 的本地端口非法：" + device.LocalPort;
                }
                if (!ports.Add(device.LocalPort))
                {
                    return "本地端口重复：" + device.LocalPort + "（每台设备需要独立端口）";
                }
                if (device.Channels == null || device.Channels.Count == 0)
                {
                    device.Channels = new List<ChannelOptions> { new ChannelOptions { Id = device.DeviceId, Name = device.Name } };
                }
            }

            if (options.Platform.Port < 1 || options.Platform.Port > 65535)
            {
                return "平台 SIP 端口非法：" + options.Platform.Port;
            }
            if (options.Media.Port < 1 || options.Media.Port > 65535)
            {
                return "媒体端口非法：" + options.Media.Port;
            }
            if (options.KeepaliveIntervalSeconds < 1)
            {
                return "心跳间隔必须大于 0 秒";
            }
            if (options.RegisterIntervalSeconds < 5)
            {
                return "注册刷新间隔建议不小于 5 秒";
            }

            return null;
        }
    }
}
