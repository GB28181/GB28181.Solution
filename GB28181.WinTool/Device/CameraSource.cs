using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace GB28181.WinTool.Device
{
    /// <summary>
    /// 摄像头采集（AForge / DirectShow）：枚举本机摄像头，把帧缩放后输出 BGRA 字节流。
    /// AForge 为遗留 .NET Framework 库，在 .NET 10 下若加载失败会在 Start 时抛异常，由调用方提示。
    /// </summary>
    public sealed class CameraSource : ICaptureSource, IDisposable
    {
        private readonly Action<byte[]> _onFrame;
        private readonly int _width;
        private readonly int _height;
        private AForge.Video.DirectShow.VideoCaptureDevice _device;

        public CameraSource(int cameraIndex, int width, int height, Action<byte[]> onFrame)
        {
            _onFrame = onFrame;
            var devices = new AForge.Video.DirectShow.FilterInfoCollection(
                AForge.Video.DirectShow.FilterCategory.VideoInputDevice);
            if (cameraIndex < 0 || cameraIndex >= devices.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(cameraIndex),
                    "摄像头序号无效：" + cameraIndex + "（共 " + devices.Count + " 个）");
            }
            _device = new AForge.Video.DirectShow.VideoCaptureDevice(devices[cameraIndex].MonikerString);

            // width/height <= 0 表示原始分辨率：选设备支持的最大采集格式（不超过 1080p），不做缩放
            if (width <= 0 || height <= 0)
            {
                var native = SelectNativeResolution(_device.VideoCapabilities);
                if (native == null)
                {
                    throw new Exception("摄像头未提供可用的采集格式，无法按原始分辨率输出");
                }
                try
                {
                    _device.VideoResolution = native;
                }
                catch (Exception ex)
                {
                    throw new Exception("摄像头切换到原始分辨率 "
                        + native.FrameSize.Width + "x" + native.FrameSize.Height + " 失败：" + ex.Message);
                }
                width = native.FrameSize.Width;
                height = native.FrameSize.Height;
            }

            _width = width;
            _height = height;
        }

        /// <summary>实际输出分辨率（原始分辨率模式下由设备能力决定）</summary>
        public int Width => _width;
        public int Height => _height;

        /// <summary>在设备支持的采集格式中挑选原始分辨率：优先最大且不超过 1080p 的格式</summary>
        private static AForge.Video.DirectShow.VideoCapabilities SelectNativeResolution(
            System.Collections.IEnumerable capabilities)
        {
            AForge.Video.DirectShow.VideoCapabilities best = null;
            AForge.Video.DirectShow.VideoCapabilities largest = null;
            if (capabilities == null)
            {
                return null;
            }
            foreach (AForge.Video.DirectShow.VideoCapabilities item in capabilities)
            {
                var size = item.FrameSize;
                if (size.Width <= 0 || size.Height <= 0)
                {
                    continue;
                }
                long area = (long)size.Width * size.Height;
                if (largest == null || area > (long)largest.FrameSize.Width * largest.FrameSize.Height)
                {
                    largest = item;
                }
                if (area > 1920L * 1080L)
                {
                    // 超过 1080p 的格式多为拍照模式，实时推流不采用
                    continue;
                }
                if (best == null || area > (long)best.FrameSize.Width * best.FrameSize.Height)
                {
                    best = item;
                }
            }
            return best ?? largest;
        }

        /// <summary>枚举本机摄像头名称；失败返回空数组</summary>
        public static string[] EnumerateCameras()
        {
            try
            {
                var devices = new AForge.Video.DirectShow.FilterInfoCollection(
                    AForge.Video.DirectShow.FilterCategory.VideoInputDevice);
                var names = new string[devices.Count];
                for (int i = 0; i < devices.Count; i++)
                {
                    names[i] = devices[i].Name;
                }
                return names;
            }
            catch
            {
                return Array.Empty<string>();
            }
        }

        public bool IsRunning { get; private set; }

        public void Start()
        {
            if (IsRunning)
            {
                return;
            }
            _device.NewFrame += OnNewFrame;
            _device.Start();
            IsRunning = true;
        }

        private void OnNewFrame(object sender, AForge.Video.NewFrameEventArgs eventArgs)
        {
            using (var source = eventArgs.Frame)
            using (var target = new Bitmap(_width, _height, PixelFormat.Format32bppArgb))
            {
                using (var g = System.Drawing.Graphics.FromImage(target))
                {
                    g.DrawImage(source, 0, 0, _width, _height);
                }
                var data = target.LockBits(new Rectangle(0, 0, _width, _height),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                var bytes = new byte[data.Stride * _height];
                Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
                target.UnlockBits(data);
                _onFrame?.Invoke(bytes);
            }
        }

        public void Stop()
        {
            if (!IsRunning)
            {
                return;
            }
            IsRunning = false;
            try
            {
                _device.SignalToStop();
                _device.WaitForStop();
            }
            catch
            {
                // 忽略
            }
            _device.NewFrame -= OnNewFrame;
        }

        public void Dispose()
        {
            Stop();
            _device = null;
        }
    }
}
