using System;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows.Forms;
using GB28181.WinTool.Device;

namespace GB28181.WinTool
{
    /// <summary>
    /// GB28181 采集推流客户端主窗体。
    /// 角色：向平台注册为设备，采集本地屏幕/摄像头，经 ffmpeg 编码后
    /// 在平台点播（INVITE）时以 PS/RTP 推流上服务器，由服务端内置流媒体播放。
    /// </summary>
    public partial class WinTool : Form
    {
        private readonly object _logGate = new object();
        private SipDevice _sip;
        private PushSession _push;
        private System.Windows.Forms.Timer _uiTimer;
        private bool _connecting;

        public WinTool()
        {
            InitializeComponent();
        }

        // ============================================================ 初始化

        private void WinTool_Load(object sender, EventArgs e)
        {
            try
            {
                Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            }
            catch
            {
                // 忽略
            }

            txtMediaIp.Text = GetLocalIpv4() ?? "127.0.0.1";
            comboResolution.SelectedIndex = 1; // 640x480
            // 通道编码默认随设备编码（单通道设备约定）
            if (string.IsNullOrWhiteSpace(txtChannelId.Text))
            {
                txtChannelId.Text = txtDeviceId.Text.Trim();
            }
            RefreshCameras();
            RefreshMics();

            _push = new PushSession();
            _push.OnLog += s => AppendLog(s);
            _push.OnError += s => AppendLog("[错误] " + s);

            _uiTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _uiTimer.Tick += (s2, e2) => RefreshUi();
            _uiTimer.Start();
        }

        /// <summary>枚举本机摄像头并填充下拉列表</summary>
        private void RefreshCameras()
        {
            try
            {
                var names = CameraSource.EnumerateCameras();
                comboCameras.Items.Clear();
                foreach (var name in names)
                {
                    comboCameras.Items.Add(name);
                }
                if (comboCameras.Items.Count > 0)
                {
                    comboCameras.SelectedIndex = 0;
                }
                else
                {
                    comboCameras.Items.Add("（未检测到摄像头）");
                    comboCameras.SelectedIndex = 0;
                }
            }
            catch (Exception ex)
            {
                comboCameras.Items.Add("（枚举失败：" + ex.Message + "）");
                comboCameras.SelectedIndex = 0;
            }
        }

        /// <summary>枚举本机麦克风并填充下拉列表（首项为"不采集音频"）</summary>
        private void RefreshMics()
        {
            try
            {
                var names = MicSource.EnumerateMics();
                for (int i = 0; i < names.Length; i++)
                {
                    comboMics.Items.Add(names[i]);
                }
            }
            catch (Exception ex)
            {
                comboMics.Items.Add("（枚举失败：" + ex.Message + "）");
            }
            comboMics.SelectedIndex = 0;
        }

        /// <summary>内置 ffmpeg.exe 路径（随程序输出，见 csproj CopyToOutputDirectory）</summary>
        private static string BuiltinFfmpegPath()
        {
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe");
        }

        /// <summary>取本机第一个非回环 IPv4 地址</summary>
        private static string GetLocalIpv4()
        {
            try
            {
                foreach (var addr in Dns.GetHostAddresses(Dns.GetHostName()))
                {
                    if (addr.AddressFamily == AddressFamily.InterNetwork
                        && !IPAddress.IsLoopback(addr))
                    {
                        return addr.ToString();
                    }
                }
            }
            catch
            {
                // 忽略
            }
            return null;
        }

        // ============================================================ 平台连接

        private void btnConnect_Click(object sender, EventArgs e)
        {
            if (_connecting)
            {
                return;
            }

            var sip = new SipDevice
            {
                DeviceId = txtDeviceId.Text.Trim(),
                ChannelId = txtChannelId.Text.Trim(),
                PlatformId = txtPlatformId.Text.Trim(),
                PlatformHost = txtPlatformIp.Text.Trim(),
                LocalIp = txtMediaIp.Text.Trim() == "" ? GetLocalIpv4() ?? "127.0.0.1" : txtMediaIp.Text.Trim(),
                MediaIp = txtMediaIp.Text.Trim(),
                MediaPort = ParsePort(txtMediaPort.Text, 20000),
                LocalPort = ParsePort(txtLocalPort.Text, 5061),
                KeepaliveInterval = ParseInt(txtKeepalive.Text, 5),
                BodyEncodingName = "GB2312",
            };

            if (string.IsNullOrEmpty(sip.PlatformHost))
            {
                AppendLog("[错误] 请填写平台地址");
                return;
            }
            if (sip.DeviceId.Length < 8)
            {
                AppendLog("[错误] 设备编码无效：" + sip.DeviceId);
                return;
            }
            if (!int.TryParse(txtPlatformPort.Text, out int platformPort) || platformPort <= 0)
            {
                AppendLog("[错误] 平台端口无效");
                return;
            }
            sip.PlatformPort = platformPort;

            if (!uint.TryParse(txtSsrc.Text.Trim(), out uint ssrc) || ssrc == 0)
            {
                ssrc = 0; // 自动生成
            }
            sip.Ssrc = ssrc;

            sip.OnLog += s => AppendLog(s);
            sip.OnRegisterChanged += registered => SetRegState(registered);
            sip.OnInviteStart += OnInviteStart;
            sip.OnInviteStop += OnInviteStop;

            _connecting = true;
            btnConnect.Enabled = false;
            AppendLog("正在连接平台 " + sip.PlatformHost + ":" + platformPort + " ...");

            try
            {
                bool ok = sip.Start();
                if (ok)
                {
                    _sip = sip;
                    SetRegState(false);
                }
                else
                {
                    AppendLog("[错误] 连接平台失败");
                }
            }
            finally
            {
                _connecting = false;
                btnConnect.Enabled = _sip == null;
            }
        }

        private void btnDisconnect_Click(object sender, EventArgs e)
        {
            if (_sip == null)
            {
                return;
            }
            var sip = _sip;
            _sip = null;
            sip.OnInviteStart -= OnInviteStart;
            sip.OnInviteStop -= OnInviteStop;
            sip.Stop();
            sip.Dispose();

            // 断开后停止推流（采集保持由用户控制）
            _push?.StopPush();
            SetInviteState(false, null, 0);
            SetRegState(false);
            btnConnect.Enabled = true;
        }

        private void SetRegState(bool registered)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<bool>(SetRegState), registered);
                return;
            }
            if (_sip == null)
            {
                lblRegState.Text = "注册状态：未注册";
                lblRegState.ForeColor = Color.Red;
                return;
            }
            lblRegState.Text = "注册状态：" + (registered
                ? "已注册（注册 " + _sip.RegisterCount + " 次 / 心跳 " + _sip.KeepaliveCount + " 次）"
                : "未注册");
            lblRegState.ForeColor = registered ? Color.Green : Color.Red;
        }

        // ============================================================ 采集

        private void rbCamera_CheckedChanged(object sender, EventArgs e)
        {
            comboCameras.Enabled = rbCamera.Checked;
        }

        private void btnCaptureStart_Click(object sender, EventArgs e)
        {
            StartCaptureFromUi();
        }

        private void btnCaptureStop_Click(object sender, EventArgs e)
        {
            _push?.StopCapture();
            lblCaptureState.Text = "采集状态：已停止";
            lblCaptureState.ForeColor = Color.Red;
        }

        /// <summary>按界面配置启动采集与编码；成功返回 true</summary>
        private bool StartCaptureFromUi()
        {
            if (_push == null)
            {
                return false;
            }

            bool screen = rbScreen.Checked;
            int cameraIndex = rbCamera.Checked ? comboCameras.SelectedIndex : 0;
            // 麦克风下拉首项为"（不采集音频）"，选中项索引-1 才是实际设备序号
            int micIndex = comboMics.SelectedIndex > 0 ? comboMics.SelectedIndex - 1 : -1;
            var size = (comboResolution.SelectedItem as string) ?? "640x480";
            int width = 0;
            int height = 0;
            // 0x0 表示按采集源原始分辨率输出（屏幕=主屏分辨率，摄像头=设备最大采集格式）
            if (!size.StartsWith("原始"))
            {
                var parts = size.Split('x');
                if (parts.Length != 2
                    || !int.TryParse(parts[0], out width)
                    || !int.TryParse(parts[1], out height)
                    || width <= 0 || height <= 0)
                {
                    AppendLog("[错误] 分辨率无效：" + size);
                    return false;
                }
            }

            int fps = (int)numFps.Value;
            int bitrate = (int)numBitrate.Value;

            // ffmpeg 已内置（随程序输出目录）
            string ffmpeg = BuiltinFfmpegPath();
            if (!File.Exists(ffmpeg))
            {
                AppendLog("[错误] 未找到内置 FFmpeg（" + ffmpeg + "），请确认程序目录包含 ffmpeg.exe");
                return false;
            }

            bool ok = _push.StartCapture(screen, cameraIndex, micIndex, ffmpeg, width, height, fps, bitrate, Math.Max(fps * 2, 10));
            if (ok)
            {
                // 原始分辨率模式下 size 只是下拉文案，这里显示实际生效的分辨率
                lblCaptureState.Text = "采集状态：采集中（" + _push.Width + "x" + _push.Height + " @" + fps + "fps"
                    + (_push.AudioCapturing ? " + 音频" : "）");
                lblCaptureState.ForeColor = Color.Green;
            }
            else
            {
                lblCaptureState.Text = "采集状态：启动失败";
                lblCaptureState.ForeColor = Color.Red;
            }
            return ok;
        }

        // ============================================================ 推流（平台点播驱动）

        /// <summary>平台点播开始：自动启动采集（如未启动）并推流到平台收流地址</summary>
        private void OnInviteStart(IPEndPoint destination, uint ssrc)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<IPEndPoint, uint>(OnInviteStart), destination, ssrc);
                return;
            }
            AppendLog("收到点播：平台收流 " + destination + "，SSRC=" + ssrc);

            if (!_push.Capturing)
            {
                AppendLog("尚未采集，自动启动采集");
                if (!StartCaptureFromUi())
                {
                    SetInviteState(false, destination, ssrc);
                    AppendLog("[错误] 自动启动采集失败，无法推流");
                    return;
                }
            }

            int mediaPort = ParsePort(txtMediaPort.Text, 20000);
            bool ok = _push.StartPush(destination, ssrc, mediaPort);
            if (ok)
            {
                SetInviteState(true, destination, ssrc);
            }
            else
            {
                SetInviteState(false, destination, ssrc);
            }
        }

        /// <summary>平台 BYE：停止推流（采集保持）</summary>
        private void OnInviteStop()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(OnInviteStop));
                return;
            }
            AppendLog("收到 BYE，停止推流");
            _push?.StopPush();
            SetInviteState(false, null, 0);
        }

        private void SetInviteState(bool pushing, IPEndPoint destination, uint ssrc)
        {
            if (pushing)
            {
                lblInvite.Text = "点播中：推流至 " + destination + "  SSRC=" + ssrc;
                lblInvite.ForeColor = Color.Green;
            }
            else
            {
                lblInvite.Text = "点播：等待平台点播";
                lblInvite.ForeColor = Color.Gray;
            }
        }

        // ============================================================ UI 刷新 / 日志

        private void RefreshUi()
        {
            if (_sip != null && _sip.Running)
            {
                lblRegState.Text = "注册状态：在线（注册 " + _sip.RegisterCount
                    + " 次 / 心跳 " + _sip.KeepaliveCount
                    + " 次 / 收到请求 " + _sip.RequestCount
                    + " 次 / 点播 " + _sip.InviteCount + " 次）";
                lblRegState.ForeColor = Color.Green;
            }

            if (_push != null && _push.Pushing)
            {
                var pusher = _push.Pusher;
                if (pusher != null)
                {
                    lblStats.Text = "已发：" + pusher.SentPackets + " 包 / "
                        + (pusher.SentBytes / 1024) + " KB / "
                        + CalcKbps(pusher) + " kbps";
                }
            }
        }

        private int CalcKbps(PsRtpPusher pusher)
        {
            double seconds = pusher.ElapsedSeconds;
            if (seconds <= 0)
            {
                return 0;
            }
            return (int)(pusher.SentBytes * 8 / 1024.0 / seconds);
        }

        private void AppendLog(string message)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string>(AppendLog), message);
                return;
            }
            lock (_logGate)
            {
                string line = DateTime.Now.ToString("HH:mm:ss") + "  " + message;
                if (txtLog.Lines.Length > 1000)
                {
                    // 裁剪历史行，避免控件无限增长
                    var lines = txtLog.Lines;
                    var keep = new string[lines.Length - 200];
                    Array.Copy(lines, 200, keep, 0, keep.Length);
                    txtLog.Lines = keep;
                }
                txtLog.AppendText(line + "\r\n");
            }
        }

        private void WinTool_FormClosing(object sender, FormClosingEventArgs e)
        {
            _uiTimer?.Stop();
            try
            {
                _push?.Dispose();
            }
            catch
            {
                // 忽略
            }
            try
            {
                _sip?.Dispose();
            }
            catch
            {
                // 忽略
            }
        }

        // ============================================================ 工具

        private static int ParsePort(string text, int fallback)
        {
            return int.TryParse(text.Trim(), out int v) && v > 0 ? v : fallback;
        }

        private static int ParseInt(string text, int fallback)
        {
            return int.TryParse(text.Trim(), out int v) ? v : fallback;
        }
    }
}
