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
        /// <summary>单次写出的最大字节数：多帧/多 tag 合并成一次 socket 写，避免小包风暴</summary>
        private const int MaxBatchBytes = 256 * 1024;

        private static readonly byte[] CrLf = { 13, 10 };

        private readonly Guid _id = Guid.NewGuid();
        private readonly BuiltInStream _stream;
        private readonly Stream _output;
        private readonly ILog _log;
        private readonly Channel<MediaFrame> _frames;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly FlvMuxer _muxer;
        /// <summary>写批缓冲：把若干个 chunk（tag）拼好后一次写出，减少 Write/Flush 次数</summary>
        private readonly MemoryStream _batch = new MemoryStream(64 * 1024);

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

        public void EnqueueVideo(byte[] frame, long pts90k)
        {
            if (Volatile.Read(ref _disposed) != 0 || frame == null)
            {
                return;
            }
            _frames.Writer.TryWrite(MediaFrame.Video(frame, pts90k));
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
                    // 等首个关键帧（最多 3 秒）再写 FLV 头：新点播的流在首包 RTP 到达时就被拉流，
                    // 此刻画面尺寸/帧率/音轨都还没确定。先等 IDR，可让首个视频 tag 直接是可解码关键帧，
                    // 且 header flags 与 onMetaData 的音轨信息与后续音频 tag 保持一致（避免 flv.js 卡在元数据阶段）。
                    for (int i = 0; i < 150 && !_stream.VideoReady && !linked.IsCancellationRequested; i++)
                    {
                        await Task.Delay(20, linked.Token).ConfigureAwait(false);
                    }
                    bool hasAudio = _stream.AudioFormat != 0;
                    AppendChunk(FlvMuxer.BuildHeader(hasAudio));
                    // flv.js 必须收到 onMetaData 才会创建 MSE（否则解析完 AVC 配置后一直不出图）
                    AppendChunk(FlvMuxer.BuildMetadataTag(_stream.VideoWidth, _stream.VideoHeight,
                        _stream.SpsFps > 0 ? _stream.SpsFps : _stream.MeasuredFps,
                        hasAudio));
                    await FlushBatchAsync(linked.Token).ConfigureAwait(false);

                    // 秒开：先补发最近一帧 AAC（开播即有声），再整体补发 GOP 缓存
                    // （自最近一个完整可信关键帧起的全部视频帧），浏览器拿到即可立刻解码出画面，
                    // 不必等设备的下一个 I 帧（GOP 常 3~12 秒）。
                    var lastAac = _stream.GetLastAudioAacChunk();
                    if (lastAac != null)
                    {
                        AppendAudioAac(lastAac.Data);
                    }

                    // 先取 GOP 快照，再清空积压队列：快照与清空之间入队的帧会被丢弃（最多 1 帧），
                    // 避免同一帧既出现在 GOP 快照里又在队列里被重复发送。
                    var gop = _stream.GetGopCache();
                    while (_frames.Reader.TryRead(out _))
                    {
                    }
                    for (int i = 0; i < gop.Count; i++)
                    {
                        AppendVideo(gop[i].Data, gop[i].Pts90k);
                        if (_batch.Length >= MaxBatchBytes)
                        {
                            await FlushBatchAsync(linked.Token).ConfigureAwait(false);
                        }
                    }
                    await FlushBatchAsync(linked.Token).ConfigureAwait(false);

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

                        AppendFrame(frame);
                        // 队列里已积压的后续帧一并打包：音视频近乎同时到达时只需一次写出
                        while (_batch.Length < MaxBatchBytes && _frames.Reader.TryRead(out var next))
                        {
                            AppendFrame(next);
                        }
                        await FlushBatchAsync(linked.Token).ConfigureAwait(false);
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

        /// <summary>把一帧（视频/AAC）追加进写批缓冲，不立即写出。</summary>
        private void AppendFrame(MediaFrame frame)
        {
            if (frame.IsVideo)
            {
                AppendVideo(frame.Data, frame.Pts90k);
            }
            else
            {
                AppendAudioAac(frame.Data);
            }
        }

        private void AppendVideo(byte[] annexB, long pts90k)
        {
            // 时间戳优先按源 PTS 差分推进（帧间隔就是源上真实间隔）；
            // PTS 缺失时回退到按流实测帧率换算的步长，整段 GOP 补发也不会被压扁时间轴
            _muxer.VideoStepMs = _stream.GetVideoStepMs();
            var tags = _muxer.BuildFrame(annexB, pts90k);
            for (int i = 0; i < tags.Count; i++)
            {
                AppendChunk(tags[i]);
            }
        }

        /// <summary>追加一帧 AAC：首个 raw 帧前先发一次 sequence header（播放器靠它识别 AAC）。</summary>
        private void AppendAudioAac(byte[] adts)
        {
            if (!_aacConfigSent)
            {
                var cfg = _muxer.BuildAacSequenceHeaderTag(adts);
                if (cfg != null)
                {
                    AppendChunk(cfg);
                    _aacConfigSent = true;
                }
            }
            var tag = _muxer.BuildAacAudioTag(adts);
            if (tag != null)
            {
                AppendChunk(tag);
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

        /// <summary>把一段 FLV 数据包成 HTTP chunk 追加到写批缓冲（不分配额外数组）。</summary>
        private void AppendChunk(byte[] data)
        {
            Span<byte> header = stackalloc byte[16];
            int n = 0;
            uint v = (uint)data.Length;
            int digits = 1;
            for (uint t = v >> 4; t != 0; t >>= 4)
            {
                digits++;
            }
            for (int i = digits - 1; i >= 0; i--)
            {
                int d = (int)(v >> (i * 4)) & 0xF;
                header[n++] = (byte)(d < 10 ? '0' + d : 'a' + d - 10);
            }
            header[n++] = 13;
            header[n++] = 10;
            _batch.Write(header.Slice(0, n));
            _batch.Write(data, 0, data.Length);
            _batch.Write(CrLf, 0, CrLf.Length);
        }

        /// <summary>一次写出整批 chunk（单次 Write + 单次 Flush）。</summary>
        private async Task FlushBatchAsync(CancellationToken ct)
        {
            if (_batch.Length == 0)
            {
                return;
            }
            var buffer = _batch.GetBuffer();
            int length = (int)_batch.Length;
            _batch.SetLength(0);
            await _output.WriteAsync(buffer, 0, length, ct).ConfigureAwait(false);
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
