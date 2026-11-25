using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using GB28181.Logger4Net;

namespace GB28181.BuiltInMedia
{
    /// <summary>
    /// HEVC（H.265）→ H.264 软转码器：把 PS 解出的 HEVC Annex-B ES 喂给 ffmpeg
    /// （libx264，ultrafast + zerolatency），转出的 H.264 Annex-B 复用 H264FrameAssembler
    /// 组帧后回填既有分发链路，下游 WebRTC/FLV/HLS/录像零改动。
    /// H.264 输入不经过本组件（BuiltInStream 只对 HEVC 流创建实例）。
    /// </summary>
    internal sealed class HevcToH264Transcoder : IDisposable
    {
        private const int MaxQueueBlocks = 64;
        private const int MaxRestartBackoffSeconds = 10;

        private readonly ILog _log;
        private readonly string _streamName;
        private readonly H264FrameAssembler _assembler;
        private readonly Action<byte[], bool, long> _onFrame;
        private readonly string _ffmpegPath;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();

        private Process _proc;
        private Channel<byte[]> _queue;
        private int _restartCount;
        private int _disposed;

        public HevcToH264Transcoder(ILog log, string streamName, H264FrameAssembler assembler,
            Action<byte[], bool, long> onFrame)
        {
            _log = log;
            _streamName = streamName;
            _assembler = assembler;
            _onFrame = onFrame;
            _ffmpegPath = ResolveFfmpegPath();
            Start();
        }

        private static string ResolveFfmpegPath()
        {
            // 可用环境变量 GB28181_FFMPEG_PATH 覆盖（容器内 ffmpeg 已随镜像安装）
            var env = Environment.GetEnvironmentVariable("GB28181_FFMPEG_PATH");
            return string.IsNullOrWhiteSpace(env) ? "ffmpeg" : env.Trim();
        }

        /// <summary>非阻塞喂入一段 HEVC ES；ffmpeg 消费慢时丢弃最旧数据（丢帧但不阻塞 RTP 收流）。</summary>
        public void Feed(byte[] hevcEs)
        {
            if (Volatile.Read(ref _disposed) != 0 || hevcEs == null || hevcEs.Length == 0)
            {
                return;
            }
            _queue?.Writer.TryWrite(hevcEs);
        }

        private void Start()
        {
            _queue = CreateQueue();

            try
            {
                _proc = Spawn();
            }
            catch (Exception ex)
            {
                _log.Warn("内置流媒体：HEVC 转码启动失败（流 " + _streamName + "）：" + ex.Message
                          + "，请确认已安装 ffmpeg");
                return;
            }

            _ = Task.Run(() => WriterLoopAsync(_proc));
            _ = Task.Run(() => ReaderLoopAsync(_proc));
            _ = Task.Run(() => DrainStderrAsync(_proc));
            _ = Task.Run(WatchLoopAsync);
            _log.Info("内置流媒体：HEVC 转码已启动（流 " + _streamName + "，ffmpeg=" + _ffmpegPath + "）");
        }

        private static Channel<byte[]> CreateQueue()
        {
            return Channel.CreateBounded<byte[]>(new BoundedChannelOptions(MaxQueueBlocks)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleWriter = true,
                SingleReader = true
            });
        }

        private Process Spawn()
        {
            var psi = new ProcessStartInfo(_ffmpegPath)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in BuildArgs())
            {
                psi.ArgumentList.Add(arg);
            }
            return Process.Start(psi);
        }

        private static string[] BuildArgs()
        {
            return new[]
            {
                "-hide_banner", "-loglevel", "error",
                "-f", "hevc", "-i", "pipe:0",
                "-c:v", "libx264",
                "-preset", "ultrafast",
                "-tune", "zerolatency",
                "-profile:v", "baseline",
                "-pix_fmt", "yuv420p",
                "-g", "25", "-keyint_min", "25", "-sc_threshold", "0",
                "-an",
                "-f", "h264", "pipe:1"
            };
        }

        /// <summary>写 stdin：从队列取 HEVC ES 写入管道；进程死掉管道断裂时退出，等待监视任务重启。</summary>
        private async Task WriterLoopAsync(Process proc)
        {
            var stdin = proc.StandardInput.BaseStream;
            try
            {
                await foreach (var chunk in _queue.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
                {
                    try
                    {
                        await stdin.WriteAsync(chunk, _cts.Token).ConfigureAwait(false);
                        await stdin.FlushAsync(_cts.Token).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        break; // 管道已断（进程退出），等 WatchLoop 重启
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 正常关闭
            }
            catch (Exception ex)
            {
                _log.Warn("内置流媒体：HEVC 转码写入失败（流 " + _streamName + "）：" + ex.Message);
            }
        }

        /// <summary>读 stdout：转出的 H.264 Annex-B 直接回填组帧器，走既有 OnFrame 分发。</summary>
        private async Task ReaderLoopAsync(Process proc)
        {
            var stdout = proc.StandardOutput.BaseStream;
            var buf = new byte[64 * 1024];
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    int n;
                    try
                    {
                        n = await stdout.ReadAsync(buf, _cts.Token).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        break;
                    }
                    if (n <= 0)
                    {
                        break; // EOF：进程退出
                    }
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        break;
                    }
                    var es = new byte[n];
                    Buffer.BlockCopy(buf, 0, es, 0, n);
                    // 转码后的帧没有可用的源 PTS（-1），下游按实测帧率兜底生成时间戳
                    _assembler.Feed(es, -1, _onFrame);
                }
            }
            catch (OperationCanceledException)
            {
                // 正常关闭
            }
            catch (Exception ex)
            {
                _log.Warn("内置流媒体：HEVC 转码读取失败（流 " + _streamName + "）：" + ex.Message);
            }
        }

        /// <summary>排空 stderr，防止管道缓冲满导致 ffmpeg 阻塞死锁；错误信息写入日志便于排查。</summary>
        private async Task DrainStderrAsync(Process proc)
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var line = await proc.StandardError.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                    if (line == null)
                    {
                        break;
                    }
                    _log.Warn("内置流媒体：HEVC 转码 stderr（流 " + _streamName + "）：" + line);
                }
            }
            catch (OperationCanceledException)
            {
                // 正常关闭
            }
            catch (Exception)
            {
                // 进程已退出，管道断开
            }
        }

        /// <summary>监视进程：退出后按指数退避自动重启（崩溃风暴保护），重启后丢弃积压输入。</summary>
        private async Task WatchLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await _proc.WaitForExitAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (InvalidOperationException)
                {
                    return;
                }

                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                _restartCount++;
                int delaySec = Math.Min(MaxRestartBackoffSeconds, _restartCount);
                _log.Warn("内置流媒体：HEVC 转码进程退出（流 " + _streamName + "），"
                          + delaySec + " 秒后重启");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(delaySec), _cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                // 让旧 writer 结束（SingleReader channel 不允许两个 reader 并存），
                // 换新 channel，避免把旧码流喂给新进程；新进程首帧 IDR 自带 SPS/PPS，
                // 观看端会等新关键帧，画面短暂中断后自动恢复。
                try
                {
                    _queue.Writer.TryComplete();
                }
                catch
                {
                    // ignore
                }
                _queue = CreateQueue();

                try
                {
                    _proc = Spawn();
                }
                catch (Exception ex)
                {
                    _log.Warn("内置流媒体：HEVC 转码重启失败（流 " + _streamName + "）：" + ex.Message);
                    return;
                }

                _ = Task.Run(() => WriterLoopAsync(_proc));
                _ = Task.Run(() => ReaderLoopAsync(_proc));
                _ = Task.Run(() => DrainStderrAsync(_proc));
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            try
            {
                _cts.Cancel();
            }
            catch
            {
                // ignore
            }
            Kill(_proc);
            try
            {
                _queue?.Writer.TryComplete();
            }
            catch
            {
                // ignore
            }
        }

        private static void Kill(Process proc)
        {
            if (proc == null)
            {
                return;
            }
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // ignore
            }
            try
            {
                proc.Dispose();
            }
            catch
            {
                // ignore
            }
        }
    }
}
