using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using GB28181.Logger4Net;

namespace GB28181.BuiltInMedia
{
    /// <summary>
    /// 一路流的录像落盘：把 H.264 视频 + G.711 音频封装成 MPEG-TS 流式写入文件。
    /// 从收到首帧关键帧开始建文件（保证文件以可解码的关键帧开头），
    /// 流被回收（60 秒无 RTP 或服务停止）时封文件。
    /// 文件名：{SSRC十六进制}_{yyyyMMdd_HHmmss}.ts，目录由配置 RecordDir 决定。
    /// </summary>
    internal sealed class RecordSession : IDisposable
    {
        private const int MaxQueuedFrames = 900;      // 音视频合计（音频约 50 块/秒，6 秒量级）
        private const int MaxBufferBytes = 4 * 1024 * 1024;

        private readonly BuiltInStream _stream;
        private readonly ILog _log;
        private readonly Func<string> _dirResolver;
        private readonly Channel<MediaFrame> _frames;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly List<BufferedFrame> _pending = new List<BufferedFrame>(64);

        private volatile bool _running;
        private int _disposed;
        private long _videoTicksBase = -1;
        private long _audioTicksBase = -1;
        private byte _audioFormat;
        private bool _started;

        public RecordSession(BuiltInStream stream, ILog log, Func<string> dirResolver)
        {
            _stream = stream;
            _log = log;
            _dirResolver = dirResolver;
            _frames = Channel.CreateBounded<MediaFrame>(new BoundedChannelOptions(MaxQueuedFrames)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleWriter = false,
                SingleReader = true
            });
        }

        public void Start()
        {
            _running = true;
            _ = Task.Run(WriteLoopAsync);
        }

        /// <summary>喂入视频帧（Annex-B）；是否关键帧由内部扫描判定。</summary>
        public void EnqueueVideo(byte[] frame)
        {
            if (!_running || frame == null)
            {
                return;
            }
            _frames.Writer.TryWrite(MediaFrame.Video(frame));
        }

        /// <summary>喂入音频块（G.711 PCM）。</summary>
        public void EnqueueAudio(byte[] pcm, byte codec)
        {
            if (!_running || pcm == null)
            {
                return;
            }
            _frames.Writer.TryWrite(MediaFrame.Audio(pcm, codec));
        }

        private async Task WriteLoopAsync()
        {
            FileStream file = null;
            MpegTsMuxer muxer = null;
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    MediaFrame frame;
                    try
                    {
                        frame = await _frames.Reader.ReadAsync(_cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    lock (_pending)
                    {
                        if (!_started)
                        {
                            // 未到首关键帧：先缓冲（含音频与视频），首关键帧到达后再一起落盘
                            if (!frame.IsVideo && _audioFormat == 0)
                            {
                                _audioFormat = frame.Codec;
                            }
                            if (frame.IsVideo && IsKeyFrame(frame.Data))
                            {
                                _started = true;
                                file = OpenFile();
                                if (file == null)
                                {
                                    _pending.Clear();
                                    break;
                                }
                                muxer = new MpegTsMuxer(_audioFormat != 0 ? _audioFormat : (byte?)null);
                                muxer.WritePatPmt(file);
                                WriteBuffered(muxer, file);
                                WriteOne(muxer, file, frame, true);
                            }
                            else
                            {
                                _pending.Add(new BufferedFrame(frame, frame.IsVideo, Environment.TickCount64));
                                TrimBuffer();
                            }
                            continue;
                        }
                    }

                    WriteOne(muxer, file, frame, false);
                }
            }
            catch (ChannelClosedException)
            {
                // 流被关闭
            }
            catch (Exception ex)
            {
                _log.Warn("内置流媒体：录像写入失败 " + ex.Message);
            }
            finally
            {
                CloseFile(file);
            }
        }

        private void WriteBuffered(MpegTsMuxer muxer, FileStream file)
        {
            foreach (var b in _pending)
            {
                WriteOneAt(muxer, file, b.Frame, b.IsVideo, b.Ticks);
            }
            _pending.Clear();
        }

        private void WriteOne(MpegTsMuxer muxer, FileStream file, MediaFrame frame, bool isVideo)
        {
            WriteOneAt(muxer, file, frame, isVideo, Environment.TickCount64);
        }

        /// <summary>按给定到达时刻（ticks）写一帧：视频/音频各自从首个锚点起算相对时间。</summary>
        private void WriteOneAt(MpegTsMuxer muxer, FileStream file, MediaFrame frame, bool isVideo, long ticks)
        {
            if (muxer == null || file == null)
            {
                return;
            }
            if (isVideo)
            {
                if (_videoTicksBase < 0)
                {
                    _videoTicksBase = ticks;
                }
                muxer.WriteFrame(file, frame.Data, (ticks - _videoTicksBase) * 90);
            }
            else
            {
                if (_audioTicksBase < 0)
                {
                    _audioTicksBase = ticks;
                }
                muxer.WriteAudioFrame(file, frame.Data, (ticks - _audioTicksBase) * 90);
            }
            // 实时落盘：不等 64KB 缓冲（长时间低码率流会一直停在缓冲里，文件看不到增长）
            try { file.Flush(); } catch { }
        }

        private void TrimBuffer()
        {
            int total = 0;
            foreach (var b in _pending)
            {
                total += b.Frame.Data.Length;
            }
            while (_pending.Count > 0 && total > MaxBufferBytes)
            {
                total -= _pending[0].Frame.Data.Length;
                _pending.RemoveAt(0);
            }
        }

        private FileStream OpenFile()
        {
            try
            {
                string dir = _dirResolver();
                if (string.IsNullOrWhiteSpace(dir))
                {
                    dir = Path.Combine(AppContext.BaseDirectory, "recordings");
                }
                else if (!Path.IsPathRooted(dir))
                {
                    // 相对路径统一解析到应用目录下，避免随工作目录漂移
                    dir = Path.Combine(AppContext.BaseDirectory, dir);
                }
                Directory.CreateDirectory(dir);

                string name = _stream.Name + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".ts";
                var path = Path.Combine(dir, name);
                var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read,
                    bufferSize: 64 * 1024, useAsync: true);
                _log.Info("内置流媒体：录像开始 " + path + "，stream=" + _stream.Name
                          + (_audioFormat != 0 ? "（含音频）" : "（纯视频）"));
                return fs;
            }
            catch (Exception ex)
            {
                _log.Warn("内置流媒体：录像文件打开失败 " + ex.Message);
                return null;
            }
        }

        private void CloseFile(FileStream file)
        {
            try
            {
                if (file != null)
                {
                    file.Flush();
                    file.Dispose();
                    _log.Info("内置流媒体：录像结束 " + file.Name);
                }
            }
            catch (Exception ex)
            {
                _log.Warn("内置流媒体：录像文件关闭失败 " + ex.Message);
            }
        }

        private static bool IsKeyFrame(byte[] data)
        {
            int i = 0;
            while (i + 3 < data.Length)
            {
                int prefix;
                if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
                {
                    prefix = 3;
                }
                else if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1)
                {
                    prefix = 4;
                }
                else
                {
                    i++;
                    continue;
                }

                int nalStart = i + prefix;
                if (nalStart >= data.Length)
                {
                    return false;
                }
                if ((data[nalStart] & 0x1F) == 5)
                {
                    return true;
                }
                i = nalStart;
            }
            return false;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            _running = false;
            try { _cts.Cancel(); } catch { }
            _frames.Writer.TryComplete();
        }

        private sealed class BufferedFrame
        {
            public MediaFrame Frame { get; }
            public bool IsVideo { get; }
            public long Ticks { get; }

            public BufferedFrame(MediaFrame frame, bool isVideo, long ticks)
            {
                Frame = frame;
                IsVideo = isVideo;
                Ticks = ticks;
            }
        }
    }
}
