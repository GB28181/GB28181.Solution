using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using GB28181.Logger4Net;

namespace GB28181.Server.BuiltIn
{
    /// <summary>
    /// 一路 HTTP-FLV 播放会话：把内置流的 H.264 帧（Annex-B）转成 FLV 视频 tag，
    /// 按 HTTP chunked 持续写给 flv.js / ffmpeg 等播放器。
    /// </summary>
    internal sealed class HttpFlvSession : IDisposable
    {
        private const int IdleTimeoutSeconds = 60;
        private const int MaxQueuedFrames = 120;

        private static readonly byte[] CrLf = { 13, 10 };

        private readonly Guid _id = Guid.NewGuid();
        private readonly BuiltInStream _stream;
        private readonly Stream _output;
        private readonly ILog _log;
        private readonly Channel<byte[]> _frames;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly long _startTicks = Environment.TickCount64;

        private byte[] _sps;
        private byte[] _pps;
        private bool _configSent;
        private uint _lastTimestamp;
        private int _disposed;

        public Guid Id => _id;

        public HttpFlvSession(BuiltInStream stream, Stream output, ILog log)
        {
            _stream = stream;
            _output = output;
            _log = log;
            _frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(MaxQueuedFrames)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleWriter = false,
                SingleReader = true
            });
        }

        public void Enqueue(byte[] frame)
        {
            if (Volatile.Read(ref _disposed) != 0 || frame == null)
            {
                return;
            }
            _frames.Writer.TryWrite(frame);
        }

        public async Task RunAsync(CancellationToken ct)
        {
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token))
            {
                try
                {
                    await WriteFlvHeaderAsync(linked.Token).ConfigureAwait(false);

                    _stream.GetParameterSets(out _sps, out _pps);

                    // 先补发最近关键帧，播放器无需等待下一个 GOP
                    var keyFrame = _stream.GetLastKeyFrame();
                    if (keyFrame != null)
                    {
                        await WriteFrameAsync(keyFrame, linked.Token).ConfigureAwait(false);
                    }

                    while (!linked.IsCancellationRequested)
                    {
                        byte[] frame;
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
                                          + IdleTimeoutSeconds + " 秒没有视频帧，关闭");
                                return;
                            }
                        }
                        await WriteFrameAsync(frame, linked.Token).ConfigureAwait(false);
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

        private async Task WriteFlvHeaderAsync(CancellationToken ct)
        {
            // FLV header：版本 1，仅视频标记 0x01，数据偏移 9，然后 PreviousTagSize0
            var header = new byte[13];
            header[0] = (byte)'F';
            header[1] = (byte)'L';
            header[2] = (byte)'V';
            header[3] = 0x01;
            header[4] = 0x01;
            header[5] = 0;
            header[6] = 0;
            header[7] = 0;
            header[8] = 9;
            await WriteChunkAsync(header, ct).ConfigureAwait(false);
        }

        private async Task WriteFrameAsync(byte[] annexB, CancellationToken ct)
        {
            var nals = new List<byte[]>(8);
            SplitAnnexB(annexB, nals);
            if (nals.Count == 0)
            {
                return;
            }

            bool keyFrame = false;

            for (int i = 0; i < nals.Count; i++)
            {
                int type = nals[i][0] & 0x1F;
                if (type == 7)
                {
                    if (_sps == null)
                    {
                        _sps = nals[i];
                    }
                }
                else if (type == 8)
                {
                    if (_pps == null)
                    {
                        _pps = nals[i];
                    }
                }
                else if (type >= 1 && type <= 5)
                {
                    if (type == 5)
                    {
                        keyFrame = true;
                    }
                }
            }

            if (!_configSent)
            {
                if (_sps == null || _pps == null)
                {
                    return;
                }
                await WriteAvcConfigAsync(ct).ConfigureAwait(false);
                if (!_configSent)
                {
                    // SPS/PPS 不合法，等下一帧再试；此时不能先发视频 tag
                    return;
                }
            }

            // FLV 的 AVC 视频 tag 只放 VCL（SPS/PPS 已在解码配置里），顺带保留 SEI
            int bodyLen = 5;
            for (int i = 0; i < nals.Count; i++)
            {
                int type = nals[i][0] & 0x1F;
                if (type == 7 || type == 8 || type == 9)
                {
                    continue;
                }
                bodyLen += 4 + nals[i].Length;
            }
            if (bodyLen == 5)
            {
                // 本帧只有参数集，没有可显示的图像数据
                return;
            }

            var body = new byte[bodyLen];
            body[0] = (byte)(keyFrame ? 0x17 : 0x27);   // FrameType | CodecID(AVC)
            body[1] = 0x01;                              // AVCPacketType = NALU
            body[2] = 0;
            body[3] = 0;
            body[4] = 0;                                 // CompositionTime

            int offset = 5;
            for (int i = 0; i < nals.Count; i++)
            {
                int type = nals[i][0] & 0x1F;
                if (type == 7 || type == 8 || type == 9)
                {
                    continue;
                }
                var nal = nals[i];
                body[offset] = (byte)(nal.Length >> 24);
                body[offset + 1] = (byte)(nal.Length >> 16);
                body[offset + 2] = (byte)(nal.Length >> 8);
                body[offset + 3] = (byte)nal.Length;
                Buffer.BlockCopy(nal, 0, body, offset + 4, nal.Length);
                offset += 4 + nal.Length;
            }

            await WriteVideoTagAsync(body, ct).ConfigureAwait(false);
        }

        private async Task WriteAvcConfigAsync(CancellationToken ct)
        {
            var sps = StripStartCode(_sps);
            var pps = StripStartCode(_pps);
            if (sps.Length < 4 || pps.Length < 2)
            {
                return;
            }

            // 5 字节视频包头 + 5 字节 AVC 配置字段 + 2(长度)+SPS + 1+2(长度)+PPS
            int bodyLen = 5 + 8 + sps.Length + 3 + pps.Length;
            var body = new byte[bodyLen];
            body[0] = 0x17;          // 关键帧 + AVC
            body[1] = 0x00;          // AVCPacketType = sequence header
            body[2] = 0;
            body[3] = 0;
            body[4] = 0;
            body[5] = 0x01;          // configurationVersion
            body[6] = sps[1];        // AVCProfileIndication
            body[7] = sps[2];        // profile_compatibility
            body[8] = sps[3];        // AVCLevelIndication
            body[9] = 0xFF;          // lengthSizeMinusOne = 3
            body[10] = 0xE1;         // numOfSequenceParameterSets = 1
            body[11] = (byte)(sps.Length >> 8);
            body[12] = (byte)sps.Length;
            Buffer.BlockCopy(sps, 0, body, 13, sps.Length);

            int pos = 13 + sps.Length;
            body[pos] = 0x01;        // numOfPictureParameterSets = 1
            body[pos + 1] = (byte)(pps.Length >> 8);
            body[pos + 2] = (byte)pps.Length;
            Buffer.BlockCopy(pps, 0, body, pos + 3, pps.Length);

            _configSent = true;
            await WriteVideoTagAsync(body, ct).ConfigureAwait(false);
        }

        private async Task WriteVideoTagAsync(byte[] body, CancellationToken ct)
        {
            uint timestamp = (uint)(Environment.TickCount64 - _startTicks);
            if (timestamp <= _lastTimestamp)
            {
                timestamp = _lastTimestamp + 1;
            }
            _lastTimestamp = timestamp;

            var tag = new byte[11 + body.Length + 4];
            tag[0] = 9;                                  // TagType = video
            tag[1] = (byte)(body.Length >> 16);
            tag[2] = (byte)(body.Length >> 8);
            tag[3] = (byte)body.Length;
            tag[4] = (byte)(timestamp >> 16);
            tag[5] = (byte)(timestamp >> 8);
            tag[6] = (byte)timestamp;
            tag[7] = (byte)(timestamp >> 24);            // TimestampExtended
            tag[8] = 0;
            tag[9] = 0;
            tag[10] = 0;                                 // StreamID
            Buffer.BlockCopy(body, 0, tag, 11, body.Length);

            int prevSizePos = 11 + body.Length;
            int prevSize = 11 + body.Length;
            tag[prevSizePos] = (byte)(prevSize >> 24);
            tag[prevSizePos + 1] = (byte)(prevSize >> 16);
            tag[prevSizePos + 2] = (byte)(prevSize >> 8);
            tag[prevSizePos + 3] = (byte)prevSize;

            await WriteChunkAsync(tag, ct).ConfigureAwait(false);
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

        private static void SplitAnnexB(byte[] data, List<byte[]> nals)
        {
            int i = 0;
            int nalStart = -1;
            while (i + 3 < data.Length)
            {
                if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
                {
                    if (nalStart >= 0 && i > nalStart)
                    {
                        var nal = new byte[i - nalStart];
                        Buffer.BlockCopy(data, nalStart, nal, 0, nal.Length);
                        nals.Add(nal);
                    }
                    i += 3;
                    nalStart = i;
                    continue;
                }
                if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && i + 3 < data.Length && data[i + 3] == 1)
                {
                    if (nalStart >= 0 && i > nalStart)
                    {
                        var nal = new byte[i - nalStart];
                        Buffer.BlockCopy(data, nalStart, nal, 0, nal.Length);
                        nals.Add(nal);
                    }
                    i += 4;
                    nalStart = i;
                    continue;
                }
                i++;
            }

            if (nalStart >= 0 && nalStart < data.Length)
            {
                var tail = new byte[data.Length - nalStart];
                Buffer.BlockCopy(data, nalStart, tail, 0, tail.Length);
                nals.Add(tail);
            }
        }

        private static byte[] StripStartCode(byte[] nal)
        {
            if (nal == null)
            {
                return Array.Empty<byte>();
            }
            if (nal.Length > 4 && nal[0] == 0 && nal[1] == 0 && nal[2] == 0 && nal[3] == 1)
            {
                var raw = new byte[nal.Length - 4];
                Buffer.BlockCopy(nal, 4, raw, 0, raw.Length);
                return raw;
            }
            if (nal.Length > 3 && nal[0] == 0 && nal[1] == 0 && nal[2] == 1)
            {
                var raw = new byte[nal.Length - 3];
                Buffer.BlockCopy(nal, 3, raw, 0, raw.Length);
                return raw;
            }
            return nal;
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
