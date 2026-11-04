using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using GB28181.Logger4Net;

namespace GB28181.BuiltInMedia
{
    /// <summary>
    /// 一路 HTTP-FLV 播放会话：把内置流的 H.264 帧（Annex-B）与 G.711 音频转成 FLV tag，
    /// 按 HTTP chunked 持续写给 flv.js / ffmpeg 等播放器。
    /// </summary>
    internal sealed class HttpFlvSession : IDisposable
    {
        private const int IdleTimeoutSeconds = 60;
        private const int MaxQueuedFrames = 240;

        private static readonly byte[] CrLf = { 13, 10 };

        private readonly Guid _id = Guid.NewGuid();
        private readonly BuiltInStream _stream;
        private readonly Stream _output;
        private readonly ILog _log;
        private readonly Channel<MediaFrame> _frames;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly FlvMuxer _muxer;

        private int _disposed;
        private bool _aacConfigSent;

        public Guid Id => _id;

        public HttpFlvSession(BuiltInStream stream, Stream output, ILog log)
        {
            _stream = stream;
            _output = output;
            _log = log;
            _frames = Channel.CreateBounded<MediaFrame>(new BoundedChannelOptions(MaxQueuedFrames)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleWriter = false,
                SingleReader = true
            });

            byte[] sps, pps;
            stream.GetParameterSets(out sps, out pps);
            _muxer = new FlvMuxer(sps, pps);
        }

        public void EnqueueVideo(byte[] frame)
        {
            if (Volatile.Read(ref _disposed) != 0 || frame == null)
            {
                return;
            }
            _frames.Writer.TryWrite(MediaFrame.Video(frame));
        }

        /// <summary>音频统一为 AAC ADTS 帧（由流注册表转码后分发）。</summary>
        public void EnqueueAudioAac(byte[] adts)
        {
            if (Volatile.Read(ref _disposed) != 0 || adts == null)
            {
                return;
            }
            _frames.Writer.TryWrite(MediaFrame.Audio(adts, PsVideoDemuxer.CodecAac));
        }

        public async Task RunAsync(CancellationToken ct)
        {
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token))
            {
                try
                {
                    await WriteChunkAsync(FlvMuxer.BuildHeader(), linked.Token).ConfigureAwait(false);

                    // 先补发最近关键帧与最近音频，播放器无需等待下一个 GOP
                    var keyFrame = _stream.GetLastKeyFrame();
                    if (keyFrame != null)
                    {
                        await WriteVideoFrameAsync(keyFrame, linked.Token).ConfigureAwait(false);
                    }
                    var lastAac = _stream.GetLastAudioAacChunk();
                    if (lastAac != null)
                    {
                        await WriteAudioAacAsync(lastAac.Data, linked.Token).ConfigureAwait(false);
                    }

                    while (!linked.IsCancellationRequested)
                    {
                        MediaFrame frame;
                        using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(linked.Token))
                        {
                            readCts.CancelAfter(TimeSpan.FromSeconds(IdleTimeoutSeconds));
                            try
                            {
                                frame = await _frames.Reader.ReadAsync(readCts.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (!linked.IsCancellationRequested)
                            {
                                _log.Info("内置流媒体：FLV 会话 " + _id.ToString("N") + " "
                                          + IdleTimeoutSeconds + " 秒没有数据，关闭");
                                return;
                            }
                        }

                        if (frame.IsVideo)
                        {
                            await WriteVideoFrameAsync(frame.Data, linked.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            await WriteAudioAacAsync(frame.Data, linked.Token).ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // 客户端断开或服务停止
                }
                catch (IOException)
                {
                    // 客户端断开
                }
                catch (ObjectDisposedException)
                {
                    // 服务停止
                }
                catch (ChannelClosedException)
                {
                    // 流被关闭（切换/停止流媒体）
                }
                catch (Exception ex)
                {
                    _log.Warn("内置流媒体：FLV 推流失败 " + ex.Message);
                }
            }
        }

        private async Task WriteVideoFrameAsync(byte[] annexB, CancellationToken ct)
        {
            var tags = _muxer.BuildFrame(annexB);
            for (int i = 0; i < tags.Count; i++)
            {
                await WriteChunkAsync(tags[i], ct).ConfigureAwait(false);
            }
        }

        /// <summary>写一帧 AAC：首个 raw 帧前先发一次 sequence header（播放器靠它识别 AAC）。</summary>
        private async Task WriteAudioAacAsync(byte[] adts, CancellationToken ct)
        {
            if (!_aacConfigSent)
            {
                var cfg = _muxer.BuildAacSequenceHeaderTag(adts);
                if (cfg != null)
                {
                    await WriteChunkAsync(cfg, ct).ConfigureAwait(false);
                    _aacConfigSent = true;
                }
            }
            var tag = _muxer.BuildAacAudioTag(adts);
            if (tag != null)
            {
                await WriteChunkAsync(tag, ct).ConfigureAwait(false);
            }
        }

        /// <summary>以 chunked 的终止块结束响应（客户端断开时写失败可忽略）。</summary>
        public async Task WriteTrailerAsync()
        {
            try
            {
                var tail = Encoding.ASCII.GetBytes("0\r\n\r\n");
                await _output.WriteAsync(tail, 0, tail.Length).ConfigureAwait(false);
                await _output.FlushAsync().ConfigureAwait(false);
            }
            catch
            {
                // 客户端已断开
            }
        }

        private async Task WriteChunkAsync(byte[] data, CancellationToken ct)
        {
            var size = Encoding.ASCII.GetBytes(data.Length.ToString("x") + "\r\n");
            await _output.WriteAsync(size, 0, size.Length, ct).ConfigureAwait(false);
            await _output.WriteAsync(data, 0, data.Length, ct).ConfigureAwait(false);
            await _output.WriteAsync(CrLf, 0, CrLf.Length, ct).ConfigureAwait(false);
            await _output.FlushAsync(ct).ConfigureAwait(false);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            try { _cts.Cancel(); } catch { }
            _stream.RemoveFlvSession(_id);
            _frames.Writer.TryComplete();
            _log.Info("内置流媒体：FLV 会话关闭 " + _id.ToString("N"));
        }
    }
}
