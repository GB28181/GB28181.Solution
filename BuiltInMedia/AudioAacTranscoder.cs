using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using GB28181.Logger4Net;

namespace GB28181.BuiltInMedia
{
    /// <summary>
    /// 音频统一转 AAC（AAC-LC ADTS）：把 PS 解出的原始音频 ES（G.711A / G.711U / MP2）
    /// 喂给 ffmpeg 子进程转成 AAC-LC ADTS 流，按帧切分后回调给下游 FLV/HLS 封装。
    /// 与 HevcToH264Transcoder 同模式：进程崩溃自动按指数退避重启，转码慢时丢最旧输入。
    /// </summary>
    internal sealed class AudioAacTranscoder : IDisposable
    {
        private const int MaxQueueBlocks = 64;
        private const int MaxRestartBackoffSeconds = 10;
        private const int ReadBufferSize = 64 * 1024;

        private readonly ILog _log;
        private readonly string _streamName;
        private readonly byte _codec;
        private readonly Action<byte[], long> _onFrame;   // (AAC ADTS 帧, PTS90k)
        private readonly string _ffmpegPath;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();

        private Process _proc;
        private Channel<byte[]> _queue;
        private int _restartCount;
        private int _disposed;
        private long _lastPts90;

        /// <summary>上一条 stderr 的归一化内容（数字替换为 #，用于忽略递增的时间戳/序号）</summary>
        private string _lastStderrKey;
        /// <summary>相同 stderr 累计重复次数（未输出部分）</summary>
        private int _stderrRepeatCount;
        /// <summary>上次输出 stderr 的时间（用于每 60 秒最多汇总一次）</summary>
        private DateTime _lastStderrLogTime = DateTime.MinValue;

        /// <summary>每帧 AAC 的 PTS 步进（1024 采样 / 输出采样率 × 90000）。</summary>
        private readonly long _ptsStep;

        public AudioAacTranscoder(ILog log, string streamName, byte codec, Action<byte[], long> onFrame)
        {
            _log = log;
            _streamName = streamName;
            _codec = codec;
            _onFrame = onFrame;
            _ffmpegPath = ResolveFfmpegPath();
            // G.711 输出 8kHz、MP2 输出 44.1kHz（与 ffmpeg 参数一致）
            _ptsStep = codec == PsVideoDemuxer.CodecMp2
                ? 1024 * 90000 / 44100
                : 1024 * 90000 / 8000;
            Start();
        }

        private static string ResolveFfmpegPath()
        {
            var env = Environment.GetEnvironmentVariable("GB28181_FFMPEG_PATH");
            return string.IsNullOrWhiteSpace(env) ? "ffmpeg" : env.Trim();
        }

        /// <summary>非阻塞喂入一段原始音频 ES；ffmpeg 消费慢时丢弃最旧数据。</summary>
        public void Feed(byte[] es)
        {
            if (Volatile.Read(ref _disposed) != 0 || es == null || es.Length == 0)
            {
                return;
            }
            _queue?.Writer.TryWrite(es);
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
                _log.Warn("内置流媒体：AAC 转码启动失败（流 " + _streamName + "）：" + ex.Message
                          + "，请确认已安装 ffmpeg");
                return;
            }

            _ = Task.Run(() => WriterLoopAsync(_proc));
            _ = Task.Run(() => ReaderLoopAsync(_proc));
            _ = Task.Run(() => DrainStderrAsync(_proc));
            _ = Task.Run(WatchLoopAsync);
            _log.Info("内置流媒体：AAC 转码已启动（流 " + _streamName
                      + "，codec=" + _codec + "，ffmpeg=" + _ffmpegPath + "）");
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

        private string[] BuildArgs()
        {
            // 输入按原始编码类型：G.711A=alaw / G.711U=mulaw / MP2 用 ffmpeg 的 mp3 demuxer
            // （ffmpeg 没有 'mp2' demuxer，mp3 demuxer 兼容 MPEG Layer II/III）。
            // 注意：alaw/mulaw 需要显式采样率/声道；mp3 demuxer 不接受 -ar/-ac（帧头自带）。
            string input = _codec == PsVideoDemuxer.CodecG711U ? "mulaw"
                : _codec == PsVideoDemuxer.CodecG711A ? "alaw" : "mp3";
            int inRate = _codec == PsVideoDemuxer.CodecMp2 ? 44100 : 8000;

            var args = new List<string>
            {
                "-hide_banner", "-loglevel", "error",
                "-f", input
            };
            if (input != "mp3")
            {
                args.Add("-ar");
                args.Add(inRate.ToString());
                args.Add("-ac");
                args.Add("1");
            }
            args.Add("-i");
            args.Add("pipe:0");
            args.Add("-c:a");
            args.Add("aac");
            args.Add("-b:a");
            args.Add("96k");
            args.Add("-ac");
            args.Add("1");
            args.Add("-ar");
            args.Add(inRate.ToString());
            args.Add("-f");
            args.Add("adts");
            args.Add("pipe:1");
            return args.ToArray();
        }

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
                _log.Warn("内置流媒体：AAC 转码写入失败（流 " + _streamName + "）：" + ex.Message);
            }
        }

        /// <summary>读 stdout：按 ADTS 帧长切分，逐帧回调（PTS 按帧自增，保证单调）。</summary>
        private async Task ReaderLoopAsync(Process proc)
        {
            var stdout = proc.StandardOutput.BaseStream;
            var buf = new byte[ReadBufferSize];
            var pending = new byte[0];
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

                    if (pending.Length > 0)
                    {
                        var merged = new byte[pending.Length + n];
                        Buffer.BlockCopy(pending, 0, merged, 0, pending.Length);
                        Buffer.BlockCopy(buf, 0, merged, pending.Length, n);
                        pending = merged;
                    }
                    else
                    {
                        pending = new byte[n];
                        Buffer.BlockCopy(buf, 0, pending, 0, n);
                    }

                    int pos = 0;
                    while (pos + 7 <= pending.Length)
                    {
                        int len = AdtsFrameLength(pending, pos);
                        if (len <= 0)
                        {
                            pos++;
                            continue;
                        }
                        if (pos + len > pending.Length)
                        {
                            break; // 帧不完整，等下一次读取
                        }
                        var frame = new byte[len];
                        Buffer.BlockCopy(pending, pos, frame, 0, len);
                        _lastPts90 += _ptsStep;
                        _onFrame(frame, _lastPts90);
                        pos += len;
                    }

                    if (pos >= pending.Length)
                    {
                        pending = new byte[0];
                    }
                    else if (pos > 0)
                    {
                        var rest = new byte[pending.Length - pos];
                        Buffer.BlockCopy(pending, pos, rest, 0, rest.Length);
                        pending = rest;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 正常关闭
            }
            catch (Exception ex)
            {
                _log.Warn("内置流媒体：AAC 转码读取失败（流 " + _streamName + "）：" + ex.Message);
            }
        }

        /// <summary>ADTS 帧长（含头）；非合法 ADTS 头返回 0。</summary>
        private static int AdtsFrameLength(byte[] buf, int i)
        {
            if (buf[i] != 0xFF || (buf[i + 1] & 0xF6) != 0xF0)
            {
                return 0;
            }
            int len = ((buf[i + 3] & 0x03) << 11) | (buf[i + 4] << 3) | (buf[i + 5] >> 5);
            return len > 0 ? len : 0;
        }

        /// <summary>把 stderr 行中的数字统一替换为 #，便于识别"同一类"重复告警。</summary>
        private static string NormalizeStderrLine(string line)
        {
            if (string.IsNullOrEmpty(line))
            {
                return line;
            }
            var chars = line.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                if (char.IsDigit(chars[i]))
                {
                    chars[i] = '#';
                }
            }
            return new string(chars);
        }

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
                    // ffmpeg 会针对同一问题（如 dts 非单调）逐帧刷 stderr，直接输出会刷屏：
                    // 相同内容只记首条，之后每 60 秒最多汇总输出一次重复次数。
                    string key = NormalizeStderrLine(line);
                    if (key == _lastStderrKey)
                    {
                        _stderrRepeatCount++;
                        if ((DateTime.Now - _lastStderrLogTime).TotalSeconds >= 60)
                        {
                            _log.Warn("内置流媒体：AAC 转码 stderr（流 " + _streamName + "）：" + line
                                      + "（相同告警已重复 " + _stderrRepeatCount + " 次）");
                            _stderrRepeatCount = 0;
                            _lastStderrLogTime = DateTime.Now;
                        }
                        continue;
                    }
                    _lastStderrKey = key;
                    _stderrRepeatCount = 0;
                    _lastStderrLogTime = DateTime.Now;
                    _log.Warn("内置流媒体：AAC 转码 stderr（流 " + _streamName + "）：" + line);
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
                _log.Warn("内置流媒体：AAC 转码进程退出（流 " + _streamName + "），"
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
                    _log.Warn("内置流媒体：AAC 转码重启失败（流 " + _streamName + "）：" + ex.Message);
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
