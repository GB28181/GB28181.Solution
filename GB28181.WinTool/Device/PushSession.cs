using System;
using System.Net;
using System.Windows.Forms;

namespace GB28181.WinTool.Device
{
    /// <summary>
    /// 采集推流会话：组合「采集源（屏幕/摄像头）→ ffmpeg 编码 → PS/RTP 推流」。
    /// 采集与推流可独立启停：平台点播时开始推流，BYE 时停止推流（采集可保持）。
    /// </summary>
    public sealed class PushSession : IDisposable
    {
        private readonly object _gate = new object();
        private readonly StopwatchClock _clock = new StopwatchClock();

        private ICaptureSource _capturer;
        private FfmpegVideoEncoder _encoder;
        private PsRtpPusher _pusher;
        private MicSource _mic;

        public event Action<string> OnLog;
        public event Action<string> OnError;
        /// <summary>统计回调（包数、字节、码率 kbps）</summary>
        public event Action<long, long, int> OnStats;

        public bool Capturing => _capturer != null && _capturer.IsRunning;
        public bool AudioCapturing => _mic != null && _mic.IsRunning;
        public bool Pushing => _pusher != null;
        /// <summary>当前推流器（用于界面统计；可能为 null）</summary>
        public PsRtpPusher Pusher
        {
            get
            {
                lock (_gate)
                {
                    return _pusher;
                }
            }
        }
        public string FfmpegPath { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }

        /// <summary>启动采集与编码（源类型：Screen=屏幕，Camera=摄像头；micIndex=-1 表示不采集音频）</summary>
        public bool StartCapture(bool screenSource, int cameraIndex, int micIndex, string ffmpegPath,
            int width, int height, int fps, int bitrateKbps, int gop)
        {
            lock (_gate)
            {
                // 正在推流时重启采集=热切换：只重建采集/编码链路，RTP 推流会话保持不变
                bool hotSwitch = _pusher != null;
                StopCaptureLocked(hotSwitch);

                FfmpegPath = ffmpegPath;

                try
                {
                    if (screenSource)
                    {
                        if (width <= 0 || height <= 0)
                        {
                            // 原始分辨率：直接按主屏分辨率输出，不缩放
                            var bounds = Screen.PrimaryScreen.Bounds;
                            width = bounds.Width;
                            height = bounds.Height;
                        }
                        _capturer = new ScreenCapturer(width, height, fps, FeedFrame);
                    }
                    else
                    {
                        var names = CameraSource.EnumerateCameras();
                        if (names.Length == 0)
                        {
                            OnError?.Invoke("未检测到本机摄像头");
                            StopPushLocked();
                            return false;
                        }
                        if (cameraIndex < 0 || cameraIndex >= names.Length)
                        {
                            OnError?.Invoke("摄像头序号无效：" + cameraIndex + "（共 " + names.Length + " 个）");
                            StopPushLocked();
                            return false;
                        }
                        // width/height <= 0 表示原始分辨率，由设备能力决定实际尺寸
                        var camera = new CameraSource(cameraIndex, width, height, FeedFrame);
                        width = camera.Width;
                        height = camera.Height;
                        _capturer = camera;
                    }

                    Width = width;
                    Height = height;
                    _encoder = new FfmpegVideoEncoder(ffmpegPath, width, height, fps, bitrateKbps, gop);
                    _encoder.OnData += OnEncoded;
                    _encoder.OnError += msg => OnError?.Invoke(msg);

                    if (!_encoder.Start())
                    {
                        _capturer.Dispose();
                        _capturer = null;
                        _encoder = null;
                        StopPushLocked();
                        return false;
                    }

                    _capturer.Start();

                    // 麦克风：采集 8kHz 16bit 单声道 PCM → G.711 A-law，随视频一起推
                    if (micIndex >= 0)
                    {
                        try
                        {
                            var mics = MicSource.EnumerateMics();
                            if (micIndex >= mics.Length)
                            {
                                OnError?.Invoke("麦克风序号无效：" + micIndex + "（共 " + mics.Length + " 个）");
                            }
                            else
                            {
                                _mic = new MicSource(micIndex, 8000, OnAudioAlaw);
                                _mic.Start();
                            }
                        }
                        catch (Exception ex)
                        {
                            OnError?.Invoke("麦克风启动失败（继续采集视频）：" + ex.Message);
                            _mic = null;
                        }
                    }

                    if (!hotSwitch)
                    {
                        // 热切换时保持计时连续，避免 RTP 时间戳回跳
                        _clock.Restart();
                    }
                    OnLog?.Invoke((hotSwitch ? "已热切换（推流不中断）：" : "采集已启动：")
                        + (screenSource ? "屏幕" : "摄像头") + " "
                        + width + "x" + height + " @" + fps + "fps " + bitrateKbps + "kbps"
                        + (_mic != null ? " + 麦克风(G.711)" : "（无音频）"));
                    return true;
                }
                catch (Exception ex)
                {
                    OnError?.Invoke("采集启动失败：" + ex.Message);
                    StopCaptureLocked();
                    return false;
                }
            }
        }

        /// <summary>停止采集与编码（推流也随之停止）</summary>
        public void StopCapture()
        {
            lock (_gate)
            {
                StopCaptureLocked();
            }
        }

        private void StopCaptureLocked(bool keepPusher = false)
        {
            if (!keepPusher)
            {
                StopPushLocked();
            }
            try
            {
                _capturer?.Stop();
            }
            catch
            {
                // 忽略
            }
            try
            {
                if (_encoder != null)
                {
                    // 先摘回调，避免旧编码器的残留数据继续写入推流会话
                    _encoder.OnData -= OnEncoded;
                    _encoder.Stop();
                }
            }
            catch
            {
                // 忽略
            }
            try
            {
                _mic?.Stop();
            }
            catch
            {
                // 忽略
            }
            _capturer?.Dispose();
            _mic?.Dispose();
            _capturer = null;
            _encoder = null;
            _mic = null;
        }

        /// <summary>开始推流到平台收流地址（须先启动采集）</summary>
        public bool StartPush(IPEndPoint destination, uint ssrc, int bindPort = 0)
        {
            lock (_gate)
            {
                StopPushLocked();

                if (_capturer == null || _encoder == null)
                {
                    OnError?.Invoke("推流前需要先启动采集");
                    return false;
                }

                _pusher = new PsRtpPusher(destination, ssrc, bindPort);
                _pusher.Start();
                _clock.Restart();
                OnLog?.Invoke("开始推流：目标 " + destination + "，SSRC=" + ssrc);
                return true;
            }
        }

        /// <summary>停止推流（采集保持）</summary>
        public void StopPush()
        {
            lock (_gate)
            {
                StopPushLocked();
            }
        }

        private void StopPushLocked()
        {
            if (_pusher != null)
            {
                _pusher.Dispose();
                _pusher = null;
                OnLog?.Invoke("推流已停止");
            }
        }

        /// <summary>采集线程回调：喂编码器</summary>
        private void FeedFrame(byte[] bgra)
        {
            _encoder?.FeedFrame(bgra);
        }

        /// <summary>编码器回调：PS 打包并 RTP 发送</summary>
        private void OnEncoded(byte[] chunk)
        {
            var pusher = _pusher;
            if (pusher == null)
            {
                return;
            }

            long pts = PsRtpPusher.MillisTo90k(_clock.ElapsedMillis);
            pusher.SendFrame(chunk, pts);

            var sentPackets = pusher.SentPackets;
            var sentBytes = pusher.SentBytes;
            double seconds = pusher.ElapsedSeconds;
            int kbps = seconds > 0 ? (int)(sentBytes * 8 / 1024.0 / seconds) : 0;
            OnStats?.Invoke(sentPackets, sentBytes, kbps);
        }

        /// <summary>麦克风回调：G.711 A-law → PS 打包并 RTP 发送</summary>
        private void OnAudioAlaw(byte[] alaw)
        {
            var pusher = _pusher;
            if (pusher == null)
            {
                return;
            }
            long pts = PsRtpPusher.MillisTo90k(_clock.ElapsedMillis);
            pusher.SendAudioFrame(alaw, pts);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                StopCaptureLocked();
            }
        }
    }

    /// <summary>采集源抽象（屏幕 / 摄像头）</summary>
    public interface ICaptureSource : IDisposable
    {
        bool IsRunning { get; }
        void Start();
        void Stop();
    }
}
