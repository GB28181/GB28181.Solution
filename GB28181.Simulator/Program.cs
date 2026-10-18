using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;

namespace GB28181.Simulator
{
    /// <summary>
    /// 燕子摄像头/NVR 模拟器 —— 入口。
    ///
    /// 用途：在不接真实设备的情况下，把「注册 → 目录 → 点播 → 出流」整条链路跑通，
    /// 用于平台联调、Web 控制台演示与回归测试。
    /// </summary>
    internal static class Program
    {
        private static readonly List<SimulatedDevice> Devices = new List<SimulatedDevice>();
        private static volatile bool _running = true;

        private static int Main(string[] args)
        {
            try
            {
                Console.OutputEncoding = Encoding.UTF8;
            }
            catch
            {
                // 控制台被重定向或宿主不支持时忽略
            }

            // GB2312 / GBK 需要注册代码页提供程序
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

            var options = OptionParser.Parse(args, out var error);
            if (options == null)
            {
                if (!string.IsNullOrEmpty(error))
                {
                    Log.Error("cfg", error);
                    Console.WriteLine("用 --help 查看参数说明。");
                    return 1;
                }
                // --help
                return 0;
            }

            Encoding encoding;
            try
            {
                encoding = Encoding.GetEncoding(options.Encoding);
            }
            catch
            {
                Log.Warn("cfg", "不支持的编码 " + options.Encoding + "，改用 utf-8");
                options.Encoding = "utf-8";
                encoding = Encoding.UTF8;
            }

            if (!TryResolveIp(options.LocalIp, out var localIp))
            {
                Log.Error("cfg", "本机地址无效：" + options.LocalIp);
                return 1;
            }
            options.LocalIp = localIp;

            if (!TryResolveIp(options.Platform.Host, out var platformHost))
            {
                Log.Error("cfg", "平台地址无法解析：" + options.Platform.Host);
                return 1;
            }
            options.Platform.Host = platformHost;

            if (!TryResolveIp(options.Media.Ip, out var mediaIp))
            {
                Log.Error("cfg", "媒体地址无效：" + options.Media.Ip);
                return 1;
            }
            options.Media.Ip = mediaIp;

            PrintBanner(options, encoding);

            foreach (var device in options.Devices)
            {
                try
                {
                    var simulator = new SimulatedDevice(options, device, encoding);
                    simulator.Start();
                    Devices.Add(simulator);
                }
                catch (Exception ex)
                {
                    Log.Error("cfg", "设备 " + device.DeviceId + " 启动失败：" + ex.Message);
                }
            }

            if (Devices.Count == 0)
            {
                Log.Error("cfg", "没有任何设备启动成功（端口被占用？检查 localPort 设置）");
                return 1;
            }

            var tsPush = StartTsPush(options);

            Console.CancelKeyPress += (s, e) =>
            {
                e.Cancel = true;
                _running = false;
            };

            while (_running)
            {
                try
                {
                    if (Console.KeyAvailable)
                    {
                        var key = char.ToLowerInvariant(Console.ReadKey(true).KeyChar);
                        switch (key)
                        {
                            case 'a':
                                foreach (var device in Devices)
                                {
                                    device.TriggerAlarm();
                                }
                                break;

                            case 'p':
                                foreach (var device in Devices)
                                {
                                    var on = device.TogglePosition();
                                    Log.Info("ui", device.DeviceId + " 位置上报=" + (on ? "开" : "关"));
                                }
                                break;

                            case 's':
                                Console.WriteLine();
                                foreach (var device in Devices)
                                {
                                    Log.Info("状态", device.StatusLine());
                                }
                                Console.WriteLine();
                                break;

                            case 'q':
                                _running = false;
                                break;
                        }
                    }
                }
                catch (InvalidOperationException)
                {
                    // 控制台输入被重定向（例如在服务里跑），忽略按键
                }

                Thread.Sleep(200);
            }

            Log.Info("ui", "正在停止…");
            foreach (var device in Devices)
            {
                device.Stop();
            }
            tsPush?.Stop();
            Thread.Sleep(300);
            Log.Info("ui", "已停止");
            return 0;
        }

        private static TsUdpStreamer StartTsPush(SimulatorOptions options)
        {
            if (!options.TsPush.Enabled || options.TsPush.Port <= 0)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(options.TsPush.File))
            {
                Log.Warn("ts", "已启用 TS 推流但未配置 tsPush.file，跳过");
                return null;
            }

            var path = Path.IsPathRooted(options.TsPush.File)
                ? options.TsPush.File
                : Path.Combine(AppContext.BaseDirectory, options.TsPush.File);

            if (!File.Exists(path))
            {
                Log.Warn("ts", "TS 码流文件不存在：" + path + "，跳过");
                return null;
            }

            var host = string.IsNullOrWhiteSpace(options.TsPush.Host) ? "127.0.0.1" : options.TsPush.Host;
            try
            {
                var streamer = new TsUdpStreamer(path, new IPEndPoint(IPAddress.Parse(host), options.TsPush.Port),
                    options.TsPush.DurationSeconds);
                streamer.Start();
                Log.Info("ts", ">>> TS/UDP 推流已启动：目标 " + host + ":" + options.TsPush.Port
                                + "，文件 " + path + "（" + streamer.FileBytes + " 字节）");
                return streamer;
            }
            catch (Exception ex)
            {
                Log.Error("ts", "TS 推流启动失败：" + ex.Message);
                return null;
            }
        }

        private static void PrintBanner(SimulatorOptions options, Encoding encoding)
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            var versionText = version == null ? "2.0.0" : version.ToString(3);

            Console.WriteLine();
            Console.WriteLine("======================================================================");
            Console.WriteLine("  燕子摄像头/NVR 模拟器  v" + versionText);
            Console.WriteLine("----------------------------------------------------------------------");
            Console.WriteLine("  平台      : " + options.Platform.Host + ":" + options.Platform.Port + " (SIP " + options.Platform.Id + ")");
            Console.WriteLine("  本机      : " + options.LocalIp);
            Console.WriteLine("  报文编码  : " + (encoding.WebName == "gb2312" ? "gb2312" : "utf-8"));
            Console.WriteLine("  媒体应答  : " + options.Media.Ip + ":" + options.Media.Port + "，RTP 载荷 " + options.Media.RtpPayloadType);
            Console.WriteLine("  媒体发流  : " + DescribeStream(options.Stream));
            Console.WriteLine("  注册/心跳 : 每 " + options.RegisterIntervalSeconds + "s 刷新注册，每 " + options.KeepaliveIntervalSeconds + "s 心跳");
            Console.WriteLine("  模拟设备  : " + options.Devices.Count + " 台");
            foreach (var device in options.Devices)
            {
                Console.WriteLine("    - " + device.DeviceId + "  " + device.Name
                                  + "  端口 " + device.LocalPort
                                  + "  通道 " + device.Channels.Count
                                  + "  SSRC " + device.Ssrc);
            }
            if (options.Alarm.AutoIntervalSeconds > 0)
            {
                Console.WriteLine("  自动报警  : 每 " + options.Alarm.AutoIntervalSeconds + "s 上报一次");
            }
            Console.WriteLine("----------------------------------------------------------------------");
            Console.WriteLine("  运行中按键：a=触发报警  p=切换位置上报  s=打印状态  q=退出");
            Console.WriteLine("======================================================================");
            Console.WriteLine();
        }

        private static string DescribeStream(StreamOptions stream)
        {
            if (!stream.Enabled)
            {
                return "已关闭（--no-stream），只跑信令";
            }
            if (string.IsNullOrWhiteSpace(stream.PsFile))
            {
                return "只跑信令（未配置 PS 码流文件）";
            }
            return "PS 码流 " + stream.PsFile + "（约 " + stream.DurationSeconds + "s，循环发送）";
        }

        private static bool TryResolveIp(string host, out string ip)
        {
            ip = null;
            if (string.IsNullOrWhiteSpace(host))
            {
                return false;
            }

            if (IPAddress.TryParse(host, out var address))
            {
                ip = address.ToString();
                return true;
            }

            try
            {
                foreach (var candidate in Dns.GetHostAddresses(host))
                {
                    if (candidate.AddressFamily == AddressFamily.InterNetwork)
                    {
                        ip = candidate.ToString();
                        return true;
                    }
                }
            }
            catch (SocketException)
            {
                return false;
            }

            return false;
        }
    }
}
