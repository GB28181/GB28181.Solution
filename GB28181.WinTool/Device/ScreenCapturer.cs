using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;

namespace GB28181.WinTool.Device
{
    /// <summary>
    /// GDI 屏幕采集：按帧率截取主屏，缩放到目标分辨率，输出 BGRA 字节流。
    /// 纯托管实现（System.Drawing），无外部依赖。
    /// </summary>
    public sealed class ScreenCapturer : ICaptureSource, IDisposable
    {
        private readonly Action<byte[]> _onFrame;
        private readonly int _width;
        private readonly int _height;
        private readonly int _fps;
        private Thread _thread;
        private volatile bool _running;

        public int Width => _width;
        public int Height => _height;

        public ScreenCapturer(int width, int height, int fps, Action<byte[]> onFrame)
        {
            _width = width;
            _height = height;
            _fps = fps;
            _onFrame = onFrame;
        }

        public bool IsRunning => _running;

        public void Start()
        {
            if (_running)
            {
                return;
            }
            _running = true;
            _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "screen-capture" };
            _thread.Start();
        }

        public void Stop()
        {
            _running = false;
            try
            {
                _thread?.Join(800);
            }
            catch
            {
                // 忽略
            }
            _thread = null;
        }

        private void CaptureLoop()
        {
            int interval = 1000 / Math.Max(1, _fps);
            var bounds = Screen.PrimaryScreen.Bounds;
            var last = Environment.TickCount64;

            using (var bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb))
            using (var target = new Bitmap(_width, _height, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            {
                while (_running)
                {
                    long now = Environment.TickCount64;
                    long elapsed = now - last;
                    if (elapsed < interval)
                    {
                        Thread.Sleep((int)(interval - elapsed));
                        continue;
                    }
                    last = Environment.TickCount64;

                    try
                    {
                        g.CopyFromScreen(bounds.X, bounds.Y, 0, 0, bounds.Size);

                        using (var tg = Graphics.FromImage(target))
                        {
                            tg.InterpolationMode = InterpolationMode.Bilinear;
                            tg.CompositingMode = CompositingMode.SourceCopy;
                            tg.DrawImage(bmp, 0, 0, _width, _height);
                        }

                        var data = target.LockBits(new Rectangle(0, 0, _width, _height),
                            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                        var bytes = new byte[data.Stride * _height];
                        Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
                        target.UnlockBits(data);

                        _onFrame?.Invoke(bytes);
                    }
                    catch (Exception)
                    {
                        // 桌面不可用（锁屏/会话切换）时跳过本帧，下一帧重试
                    }
                }
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
