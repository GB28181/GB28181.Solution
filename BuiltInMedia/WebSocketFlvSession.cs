using System;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using GB28181.Logger4Net;

namespace GB28181.BuiltInMedia
{
    /// <summary>
    /// 一路 WebSocket-FLV 播放会话：FLV 封装与 HTTP-FLV 相同，
    /// 只是把 tag 以 WebSocket 二进制帧推给 mpegts.js 等播放器（延迟比 HLS 低）。
    /// </summary>
    internal sealed class WebSocketFlvSession : IDisposable
    {
        private const int IdleTimeoutSeconds = 60;
        private const int MaxQueuedFrames = 240;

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

        public WebSocketFlvSession(BuiltInStream stream, Stream output, ILog log)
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
                    // 同 HTTP-FLV：等首个关键帧（最多 3 秒）再写头，保证首个视频 tag 是可解码关键帧，
                    // 且音轨信息与实际推送的音频 tag 一致。
                    for (int i = 0; i < 150 && !_stream.VideoReady && !linked.IsCancellationRequested; i++)
                    {
                        await Task.Delay(20, linked.Token).ConfigureAwait(false);
                    }
                    bool hasAudio = _stream.AudioFormat != 0;
                    await WriteBinaryAsync(FlvMuxer.BuildHeader(hasAudio), linked.Token).ConfigureAwait(false);
                    // flv.js 必须收到 onMetaData 才会创建 MSE（否则解析完 AVC 配置后一直不出图）
                    await WriteBinaryAsync(FlvMuxer.BuildMetadataTag(_stream.VideoWidth, _stream.VideoHeight,
                        _stream.SpsFps > 0 ? _stream.SpsFps : _stream.MeasuredFps,
                        hasAudio), linked.Token).ConfigureAwait(false);

                    // 秒开：先补发最近一帧 AAC（开播即有声），再整体补发 GOP 缓存
                    // （自最近一个完整可信关键帧起的全部视频帧），立刻出画，不等设备的下一个 I 帧。
                    var lastAac = _stream.GetLastAudioAacChunk();
                    if (lastAac != null)
                    {
                        await WriteAudioAacAsync(lastAac.Data, linked.Token).ConfigureAwait(false);
                    }

                    // 先取 GOP 快照，再清空积压队列：之间入队的帧会被丢弃（最多 1 帧），避免重复发送。
                    var gop = _stream.GetGopCache();
                    while (_frames.Reader.TryRead(out _))
                    {
                    }
                    for (int i = 0; i < gop.Count; i++)
                    {
                        await WriteVideoFrameAsync(gop[i].Data, gop[i].Pts90k, linked.Token).ConfigureAwait(false);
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
                                _log.Info("内置流媒体：WS-FLV 会话 " + _id.ToString("N") + " "
                                          + IdleTimeoutSeconds + " 秒没有数据，关闭");
                                return;
                            }
                        }

                        if (frame.IsVideo)
                        {
                            await WriteVideoFrameAsync(frame.Data, frame.Pts90k, linked.Token).ConfigureAwait(false);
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
                    _log.Warn("内置流媒体：WS-FLV 推流失败 " + ex.Message);
                }
            }
        }

        private async Task WriteVideoFrameAsync(byte[] annexB, long pts90k, CancellationToken ct)
        {
            // 时间戳优先按源 PTS 差分推进（帧间隔就是源上真实间隔）；
            // PTS 缺失时回退到按流实测帧率换算的步长，整段 GOP 补发也不会被压扁时间轴
            _muxer.VideoStepMs = _stream.GetVideoStepMs();
            var tags = _muxer.BuildFrame(annexB, pts90k);
            for (int i = 0; i < tags.Count; i++)
            {
                await WriteBinaryAsync(tags[i], ct).ConfigureAwait(false);
            }
        }

        /// <summary>写一帧 AAC：首个 raw 帧前先发一次 sequence header。</summary>
        private async Task WriteAudioAacAsync(byte[] adts, CancellationToken ct)
        {
            if (!_aacConfigSent)
            {
                var cfg = _muxer.BuildAacSequenceHeaderTag(adts);
                if (cfg != null)
                {
                    await WriteBinaryAsync(cfg, ct).ConfigureAwait(false);
                    _aacConfigSent = true;
                }
            }
            var tag = _muxer.BuildAacAudioTag(adts);
            if (tag != null)
            {
                await WriteBinaryAsync(tag, ct).ConfigureAwait(false);
            }
        }

        /// <summary>发送一个 WebSocket 二进制帧（服务端发出的帧不加掩码）。</summary>
        private async Task WriteBinaryAsync(byte[] payload, CancellationToken ct)
        {
            int len = payload.Length;
            byte[] head;
            if (len < 126)
            {
                head = new byte[2];
                head[0] = 0x82;                 // FIN + opcode = binary
                head[1] = (byte)len;
            }
            else if (len < 65536)
            {
                head = new byte[4];
                head[0] = 0x82;
                head[1] = 126;
                head[2] = (byte)(len >> 8);
                head[3] = (byte)len;
            }
            else
            {
                head = new byte[10];
                head[0] = 0x82;
                head[1] = 127;
                head[2] = 0;
                head[3] = 0;
                head[4] = 0;
                head[5] = 0;
                head[6] = (byte)(len >> 24);
                head[7] = (byte)(len >> 16);
                head[8] = (byte)(len >> 8);
                head[9] = (byte)len;
            }

            await _output.WriteAsync(head, 0, head.Length, ct).ConfigureAwait(false);
            await _output.WriteAsync(payload, 0, payload.Length, ct).ConfigureAwait(false);
            await _output.FlushAsync(ct).ConfigureAwait(false);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            try { _cts.Cancel(); } catch { }
            _stream.RemoveWsSession(_id);
            _frames.Writer.TryComplete();
            _log.Info("内置流媒体：WS-FLV 会话关闭 " + _id.ToString("N"));
        }
    }
}
