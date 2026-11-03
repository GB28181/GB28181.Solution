using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GB28181.Logger4Net;

namespace GB28181.BuiltInMedia
{
    /// <summary>
    /// 截图器：把一路流的最近 H.264 关键帧（Annex-B，自带 SPS/PPS）经 ffmpeg 解码成 JPEG。
    /// 与 HevcToH264Transcoder 共用同一套 ffmpeg 路径解析（GB28181_FFMPEG_PATH 可覆盖）。
    /// 关键帧来自 BuiltInStream 的缓存（H264FrameAssembler 在关键帧前自动补 SPS/PPS），
    /// 因此单帧即可完成解码，无需保留完整 GOP。
    /// </summary>
    internal static class SnapshotCapturer
    {
        /// <summary>限制并发 ffmpeg 截图进程数，避免截图风暴拖垮收流线程。</summary>
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(2, 2);

        /// <summary>
        /// 解码一个 H.264 Annex-B 关键帧为 JPEG。
        /// 失败（无关键帧 / ffmpeg 不可用 / 超时 / 解码错误）返回 null。
        /// </summary>
        public static byte[] Capture(byte[] keyFrame, ILog log, int timeoutMs)
        {
            if (keyFrame == null || keyFrame.Length == 0)
            {
                return null;
            }
            if (!Gate.Wait(0))
            {
                log?.Warn("内置流媒体：截图并发过多，丢弃本次请求");
                return null;
            }
            try
            {
                return RunFfmpeg(keyFrame, log, Math.Max(1000, Math.Min(timeoutMs, 10000)));
            }
            finally
            {
                Gate.Release();
            }
        }

        private static byte[] RunFfmpeg(byte[] keyFrame, ILog log, int timeoutMs)
        {
            string ffmpegPath = ResolveFfmpegPath();
            Process proc = null;
            try
            {
                var psi = new ProcessStartInfo(ffmpegPath)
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
                proc = Process.Start(psi);
                if (proc == null)
                {
                    log?.Warn("内置流媒体：截图启动 ffmpeg 失败（" + ffmpegPath + "）");
                    return null;
                }

                var output = new MemoryStream();
                var copyTask = proc.StandardOutput.BaseStream.CopyToAsync(output);
                var drainTask = Task.Run(() =>
                {
                    // 排空 stderr，防止管道缓冲满导致 ffmpeg 阻塞死锁
                    try
                    {
                        string line;
                        while ((line = proc.StandardError.ReadLine()) != null)
                        {
                            log?.Warn("内置流媒体：截图 stderr：" + line);
                        }
                    }
                    catch
                    {
                        // 进程已退出，管道断开
                    }
                });

                var runTask = Task.Run(() =>
                {
                    // 写完关键帧后关闭 stdin，ffmpeg 输出一帧 JPEG 后自行退出
                    var stdin = proc.StandardInput.BaseStream;
                    stdin.Write(keyFrame, 0, keyFrame.Length);
                    stdin.Flush();
                    stdin.Close();
                    copyTask.GetAwaiter().GetResult();
                });

                if (!runTask.Wait(timeoutMs))
                {
                    log?.Warn("内置流媒体：截图超时（" + timeoutMs + "ms），强制结束 ffmpeg");
                    Kill(proc);
                    return null;
                }

                // 超时重试一次可能仍失败，这里直接取结果；解码失败时输出为空
                if (output.Length == 0)
                {
                    log?.Warn("内置流媒体：截图失败（ffmpeg 未产出 JPEG）");
                    return null;
                }

                log?.Debug("内置流媒体：截图成功，JPEG " + output.Length + " 字节");
                return output.ToArray();
            }
            catch (Exception ex)
            {
                log?.Warn("内置流媒体：截图异常 " + ex.Message);
                return null;
            }
            finally
            {
                if (proc != null)
                {
                    try
                    {
                        if (!proc.HasExited)
                        {
                            proc.WaitForExit(1000);
                        }
                    }
                    catch
                    {
                        // ignore
                    }
                    proc.Dispose();
                }
            }
        }

        private static string[] BuildArgs()
        {
            return new[]
            {
                "-hide_banner", "-loglevel", "error",
                "-f", "h264", "-i", "pipe:0",
                "-frames:v", "1",
                "-q:v", "4",
                "-f", "image2pipe",
                "-vcodec", "mjpeg",
                "pipe:1"
            };
        }

        private static string ResolveFfmpegPath()
        {
            var env = Environment.GetEnvironmentVariable("GB28181_FFMPEG_PATH");
            return string.IsNullOrWhiteSpace(env) ? "ffmpeg" : env.Trim();
        }

        private static void Kill(Process proc)
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // ignore
            }
        }
    }
}
