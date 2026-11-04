using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace GB28181.WinTool.Device
{
    /// <summary>
    /// 基于 ffmpeg（libx264）子进程的实时 H.264 编码器：
    /// 输入 BGRA 原始帧（stdin），输出 Annex-B H.264 码流片段（stdout 按块回调）。
    /// 码流片段是连续 NAL 流的分块，与内置流媒体 H264FrameAssembler 的累积切帧兼容。
    /// </summary>
    public sealed class FfmpegVideoEncoder : IDisposable
    {
        /// <summary>单块输出上限（与 PES 载荷上限一致，避免 PES_packet_length 溢出）</summary>
        private const int ChunkMax = 30000;

        private readonly object _bufGate = new object();
        private readonly List<byte> _buf = new List<byte>(64 * 1024);

        private Process _proc;
        private Stream _stdin;
        private Thread _readThread;
        private volatile bool _running;

        private readonly string _ffmpegPath;
        private readonly int _width;
        private readonly int _height;
        private readonly int _fps;
        private readonly int _bitrateKbps;
        private readonly int _gop;

        /// <summary>事件：产出一块 H.264 码流（Annex-B，可能跨帧边界，无需自行切帧）</summary>
        public event Action<byte[]> OnData;

        /// <summary>事件：错误/退出（message 非空为错误）</summary>
        public event Action<string> OnError;

        public FfmpegVideoEncoder(string ffmpegPath, int width, int height, int fps, int bitrateKbps, int gop)
        {
            _ffmpegPath = ffmpegPath;
            _width = width;
            _height = height;
            _fps = fps;
            _bitrateKbps = bitrateKbps;
            _gop = gop;
        }

        public bool IsRunning => _running;

        public bool Start()
        {
            if (_running)
            {
                return true;
            }

            if (!File.Exists(_ffmpegPath))
            {
                OnError?.Invoke("FFmpeg 不存在：" + _ffmpegPath + "（可在界面配置 FFmpeg 路径）");
                return false;
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = _ffmpegPath,
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("-hide_banner");
                psi.ArgumentList.Add("-loglevel");
                psi.ArgumentList.Add("error");
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("rawvideo");
                psi.ArgumentList.Add("-pixel_format");
                psi.ArgumentList.Add("bgra");
                psi.ArgumentList.Add("-video_size");
                psi.ArgumentList.Add(_width + "x" + _height);
                psi.ArgumentList.Add("-framerate");
                psi.ArgumentList.Add(_fps.ToString());
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add("pipe:0");
                psi.ArgumentList.Add("-c:v");
                psi.ArgumentList.Add("libx264");
                psi.ArgumentList.Add("-preset");
                psi.ArgumentList.Add("veryfast");
                psi.ArgumentList.Add("-tune");
                psi.ArgumentList.Add("zerolatency");
                psi.ArgumentList.Add("-b:v");
                psi.ArgumentList.Add(_bitrateKbps + "k");
                psi.ArgumentList.Add("-maxrate");
                psi.ArgumentList.Add(_bitrateKbps + "k");
                psi.ArgumentList.Add("-bufsize");
                psi.ArgumentList.Add((_bitrateKbps * 2) + "k");
                psi.ArgumentList.Add("-g");
                psi.ArgumentList.Add(_gop.ToString());
                psi.ArgumentList.Add("-pix_fmt");
                psi.ArgumentList.Add("yuv420p");
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("h264");
                psi.ArgumentList.Add("pipe:1");

                _proc = Process.Start(psi);
                if (_proc == null)
                {
                    OnError?.Invoke("无法启动 FFmpeg 进程");
                    return false;
                }

                _stdin = _proc.StandardInput.BaseStream;
                _running = true;
                _readThread = new Thread(ReadLoop) { IsBackground = true, Name = "ffmpeg-read" };
                _readThread.Start();
                return true;
            }
            catch (Exception ex)
            {
                OnError?.Invoke("FFmpeg 启动失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>喂入一帧 BGRA 原始图像（宽高与启动参数一致）</summary>
        public void FeedFrame(byte[] bgra)
        {
            if (!_running || _stdin == null || bgra == null || bgra.Length == 0)
            {
                return;
            }
            try
            {
                _stdin.Write(bgra, 0, bgra.Length);
            }
            catch (IOException)
            {
                // ffmpeg 已退出
            }
            catch (ObjectDisposedException)
            {
                // 已停止
            }
        }

        private void ReadLoop()
        {
            var buffer = new byte[64 * 1024];
            try
            {
                while (_running)
                {
                    int n = _proc.StandardOutput.BaseStream.Read(buffer, 0, buffer.Length);
                    if (n <= 0)
                    {
                        break;
                    }
                    lock (_bufGate)
                    {
                        for (int i = 0; i < n; i++)
                        {
                            _buf.Add(buffer[i]);
                        }
                        while (_buf.Count >= ChunkMax)
                        {
                            var chunk = new byte[ChunkMax];
                            _buf.CopyTo(0, chunk, 0, ChunkMax);
                            _buf.RemoveRange(0, ChunkMax);
                            OnData?.Invoke(chunk);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (_running)
                {
                    OnError?.Invoke("读取 FFmpeg 输出异常：" + ex.Message);
                }
            }
            finally
            {
                lock (_bufGate)
                {
                    if (_buf.Count > 0)
                    {
                        var tail = _buf.ToArray();
                        _buf.Clear();
                        OnData?.Invoke(tail);
                    }
                }
            }
        }

        public void Stop()
        {
            _running = false;
            try
            {
                _proc?.StandardInput.BaseStream.Close();
            }
            catch
            {
                // 忽略
            }
            try
            {
                _proc?.Kill(entireProcessTree: true);
            }
            catch
            {
                // 忽略
            }
            try
            {
                _readThread?.Join(800);
            }
            catch
            {
                // 忽略
            }
            _readThread = null;
            _stdin = null;
            _proc = null;
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
